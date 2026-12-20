#nullable enable
namespace SignalFish.Client.V3
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using SignalFish.Client.Protocol;

    /// <summary>
    /// An <see cref="IWebRtcDriver"/> for a W3C-style WebRTC stack (an
    /// <c>RTCPeerConnection</c> with data channels) that implements the
    /// <see cref="IRtcSessionFactory"/> port. It runs the offer and answer
    /// steps, holds ICE candidates until each side's description is set,
    /// and reports a peer connected and disconnected.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each peer gets two in-band data channels that the offerer creates:
    /// <c>reliable</c> (ordered) and <c>unreliable</c> (unordered, no
    /// retransmissions), the layout of the other Signal Fish SDKs. A peer is
    /// connected when both channels first open. Closing the reliable channel
    /// reports the peer disconnected; after it opens again, the peer is
    /// connected when the reliable channel is open. If both sides open a
    /// channel of the same label at once, the offerer's channel stays.
    /// </para>
    /// <para>
    /// A peer that does not connect before the connect timeout is reported
    /// disconnected, and the game sends through the server relay. Use the
    /// driver from one thread: the thread that calls the port's callbacks.
    /// </para>
    /// </remarks>
    public sealed class RtcSessionDriver : IWebRtcDriver, IDisposable
    {
        private enum Phase : byte
        {
            [Obsolete("The enum default (0) is not a phase; every peer gets one when it starts.")]
            None = 0,
            AwaitingOffer = 1,
            CreatingOffer,
            SettingLocalOffer,
            AwaitingAnswer,
            SettingRemoteAnswer,
            SettingRemoteOffer,
            CreatingAnswer,
            SettingLocalAnswer,
            Negotiated,
        }

        private sealed class ChannelSlot
        {
            internal IRtcDataChannel? Current { get; set; }

            internal bool Open { get; set; }

            // Whether this side created Current (not yet adopted from the remote side).
            internal bool Local { get; set; }

            /*
                Whether OpenChannel created Current and the remote side has
                not used it yet: the remote side may be opening the same
                label at once.
            */
            internal bool Reopened { get; set; }
        }

        private sealed class PeerState : IRtcSessionEvents
        {
            internal Guid Id { get; }

            internal string? Generation { get; }

            internal bool Initiate { get; }

            internal TimeSpan Deadline { get; }

            internal IRtcSession Session { get; set; } = NullSession.Instance;

            internal Phase Phase { get; set; }

            internal IRtcOperation? Pending { get; set; }

            internal string LocalSdp { get; set; } = string.Empty;

            internal bool LocalDescriptionSent { get; set; }

            internal bool RemoteDescriptionSet { get; set; }

            internal List<IceCandidateInit> LocalCandidates { get; } = new List<IceCandidateInit>();

            internal List<IceCandidateInit> RemoteCandidates { get; } =
                new List<IceCandidateInit>();

            internal ChannelSlot Reliable { get; } = new ChannelSlot();

            internal ChannelSlot Unreliable { get; } = new ChannelSlot();

            // Channels closed by a simultaneous open: their late data still counts, their close does not.
            internal List<IRtcDataChannel> Discarded { get; } = new List<IRtcDataChannel>();

            internal bool Connected { get; set; }

            internal bool EverConnected { get; set; }

            internal bool Closed { get; set; }

            // An offer that arrived while this side waited for its own answer: a role flip may follow.
            internal string? HeldOffer { get; set; }

            // The sequence number of this peer's latest queued down edge.
            internal long DownSequence { get; set; }

            private readonly RtcSessionDriver _owner;

            internal PeerState(
                RtcSessionDriver owner,
                Guid id,
                string? generation,
                bool initiate,
                TimeSpan deadline
            )
            {
                _owner = owner;
                Id = id;
                Generation = generation;
                Initiate = initiate;
                Deadline = deadline;
            }

            public void OnIceCandidate(in IceCandidateInit candidate) =>
                _owner.OnLocalCandidate(this, candidate);

            public void OnDataChannel(IRtcDataChannel channel) =>
                RtcSessionDriver.OnDataChannel(this, channel);

            public void OnChannelOpen(IRtcDataChannel channel) =>
                _owner.OnChannelOpen(this, channel);

            public void OnChannelClosed(IRtcDataChannel channel) =>
                _owner.OnChannelClosed(this, channel);

            public void OnMessage(IRtcDataChannel channel, ReadOnlyMemory<byte> data) =>
                _owner.OnMessage(this, channel, data);

            public void OnFailed()
            {
                if (!Closed)
                {
                    _owner.Fail(this);
                }
            }
        }

        // Stands in until the factory returns, so a callback raised during Create meets no null session.
        private sealed class NullSession : IRtcSession
        {
            internal static readonly NullSession Instance = new NullSession();

            public IRtcDescriptionOperation CreateOffer() => throw new InvalidOperationException();

            public IRtcDescriptionOperation CreateAnswer() => throw new InvalidOperationException();

            public IRtcOperation SetLocalDescription(RtcDescriptionKind kind, string sdp) =>
                throw new InvalidOperationException();

            public IRtcOperation SetRemoteDescription(RtcDescriptionKind kind, string sdp) =>
                throw new InvalidOperationException();

            public bool AddIceCandidate(in IceCandidateInit candidate) => false;

            public IRtcDataChannel CreateDataChannel(
                string label,
                bool ordered,
                int? maxRetransmits
            ) => throw new InvalidOperationException();

            public void Close() { }

            public void Dispose() { }
        }

        /// <summary>The label of the ordered, reliable channel.</summary>
        public const string ReliableLabel = "reliable";

        /// <summary>The label of the unordered channel without retransmissions.</summary>
        public const string UnreliableLabel = "unreliable";

        // The most ICE candidates held for a peer before its description is set.
        private const int CandidateLimit = 64;

        /// <summary>The default connect timeout: 10 seconds, as in the Rust driver.</summary>
        public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(10);

        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        private readonly IRtcSessionFactory _factory;
        private readonly TimeSpan _connectTimeout;
        private readonly Func<TimeSpan> _clock;
        private readonly Dictionary<Guid, PeerState> _peers = new Dictionary<Guid, PeerState>();
        private readonly List<PeerState> _scratch = new List<PeerState>();

        // Each queued event carries its sequence number, so Send can tell whether a peer's down edge is still queued.
        private readonly Queue<(long Sequence, WebRtcDriverEvent Event)> _events =
            new Queue<(long Sequence, WebRtcDriverEvent Event)>();
        private IceServerInfo[] _iceServers = Array.Empty<IceServerInfo>();
        private bool _disposed;
        private long _queued;
        private long _polled;

        /// <summary>
        /// Initializes a driver with the <see cref="DefaultConnectTimeout"/>.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="factory"/> is <see langword="null"/>.</exception>
        public RtcSessionDriver(IRtcSessionFactory factory)
            : this(factory, DefaultConnectTimeout, null) { }

        /// <summary>Initializes a driver.</summary>
        /// <param name="factory">The WebRTC stack's port.</param>
        /// <param name="connectTimeout">How long a peer may take to connect.</param>
        /// <param name="clock">The monotonic time, or <see langword="null"/> for a stopwatch.</param>
        /// <exception cref="ArgumentNullException"><paramref name="factory"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="connectTimeout"/> is not positive.</exception>
        public RtcSessionDriver(
            IRtcSessionFactory factory,
            TimeSpan connectTimeout,
            Func<TimeSpan>? clock
        )
        {
            if (connectTimeout <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(connectTimeout));
            }

            _factory = factory ?? throw new ArgumentNullException(nameof(factory));
            _connectTimeout = connectTimeout;
            _clock = clock ?? (() => Clock.Elapsed);
        }

        /// <inheritdoc />
        public void SetIceServers(IReadOnlyList<IceServerInfo> servers)
        {
            if (servers is null)
            {
                throw new ArgumentNullException(nameof(servers));
            }

            IceServerInfo[] copy = new IceServerInfo[servers.Count];
            for (int i = 0; i < copy.Length; i++)
            {
                copy[i] = servers[i];
            }

            _iceServers = copy;
        }

        /// <inheritdoc />
        public void Connect(Guid peer, string? generation, bool initiate)
        {
            if (_disposed)
            {
                return;
            }

            string? held = null;
            if (_peers.TryGetValue(peer, out PeerState? existing))
            {
                // A flip to answerer in the same generation answers the offer held during glare.
                if (
                    !initiate
                    && string.Equals(existing.Generation, generation, StringComparison.Ordinal)
                )
                {
                    held = existing.HeldOffer;
                }

                Remove(existing);
            }

            // A failed connection leaves its down edge queued after it is gone; it belongs to the old round too.
            Purge(peer);
            Start(peer, generation, initiate);
            if (held is not null && _peers.TryGetValue(peer, out PeerState? started))
            {
                OnRemoteOffer(started, held);
            }
        }

        /// <inheritdoc />
        public void OnSignal(Guid peer, string? generation, PeerSignal signal)
        {
            if (
                _disposed
                || !_peers.TryGetValue(peer, out PeerState? state)
                || !string.Equals(state.Generation, generation, StringComparison.Ordinal)
            )
            {
                return;
            }

            switch (signal.Kind)
            {
                case PeerSignalKind.Offer:
                    OnRemoteOffer(state, signal.Value);
                    break;
                case PeerSignalKind.Answer:
                    if (state.Initiate && state.Phase == Phase.AwaitingAnswer)
                    {
                        // The remote side answered this side's offer, so an offer it sent during glare is obsolete.
                        state.HeldOffer = null;
                        state.Phase = Phase.SettingRemoteAnswer;
                        state.Pending = state.Session.SetRemoteDescription(
                            RtcDescriptionKind.Answer,
                            signal.Value
                        );
                    }

                    break;
                case PeerSignalKind.IceCandidate:
                    OnRemoteCandidate(state, signal.Value);
                    break;
                default:
                    break;
            }
        }

        /// <summary>
        /// Sends <paramref name="data"/> to <paramref name="peer"/> on the
        /// reliable channel. Returns <see langword="false"/> when that
        /// channel is not open.
        /// </summary>
        public bool Send(Guid peer, ReadOnlyMemory<byte> data) =>
            Send(peer, WebRtcChannel.Reliable, data);

        /// <summary>
        /// Sends <paramref name="data"/> to <paramref name="peer"/> on
        /// <paramref name="channel"/>. Returns <see langword="false"/> when
        /// that channel is not open. Copy <paramref name="data"/> if it is
        /// kept after the call returns.
        /// </summary>
        public bool Send(Guid peer, WebRtcChannel channel, ReadOnlyMemory<byte> data)
        {
            if (
                _disposed
                || !_peers.TryGetValue(peer, out PeerState? state)
                || !(SlotFor(state, channel) is ChannelSlot slot)
                || !slot.Open
                || slot.Current is null
                || state.DownSequence > _polled
            )
            {
                return false;
            }

            return slot.Current.Send(data);
        }

        /// <summary>Returns whether <paramref name="channel"/> to <paramref name="peer"/> is open.</summary>
        public bool IsOpen(Guid peer, WebRtcChannel channel) =>
            !_disposed
            && _peers.TryGetValue(peer, out PeerState? state)
            && SlotFor(state, channel) is ChannelSlot slot
            && slot.Open;

        /// <summary>
        /// Closes <paramref name="channel"/> to <paramref name="peer"/>.
        /// Closing the reliable channel reports the peer disconnected.
        /// Returns <see langword="false"/> when the channel is not there.
        /// </summary>
        public bool CloseChannel(Guid peer, WebRtcChannel channel)
        {
            if (
                _disposed
                || !_peers.TryGetValue(peer, out PeerState? state)
                || !(SlotFor(state, channel) is ChannelSlot slot)
                || !(slot.Current is IRtcDataChannel current)
            )
            {
                return false;
            }

            ClearSlot(state, slot);
            current.Close();
            return true;
        }

        /// <summary>
        /// Opens <paramref name="channel"/> to <paramref name="peer"/> again
        /// after it closed. Returns <see langword="false"/> when the channel
        /// is still there or the peer never connected.
        /// </summary>
        public bool OpenChannel(Guid peer, WebRtcChannel channel)
        {
            if (
                _disposed
                || !_peers.TryGetValue(peer, out PeerState? state)
                || !state.EverConnected
                || !(SlotFor(state, channel) is ChannelSlot slot)
                || slot.Current is not null
            )
            {
                return false;
            }

            slot.Current = CreateChannel(state.Session, channel);
            slot.Local = true;
            slot.Reopened = true;
            return true;
        }

        /// <inheritdoc />
        public void Disconnect(Guid peer)
        {
            if (_peers.TryGetValue(peer, out PeerState? state))
            {
                Remove(state);
            }

            Purge(peer);
        }

        /// <inheritdoc />
        public bool TryPoll(out WebRtcDriverEvent driverEvent)
        {
            // Pump on every call, so queued data of a busy peer cannot stall another peer's handshake or deadline.
            Pump();
            if (_events.Count > 0)
            {
                (long sequence, WebRtcDriverEvent queued) = _events.Dequeue();
                _polled = sequence;
                driverEvent = queued;
                return true;
            }

            driverEvent = default;
            return false;
        }

        /// <summary>
        /// Closes every connection and drops queued output. Later calls do
        /// nothing, and <see cref="TryPoll"/> returns <see langword="false"/>.
        /// </summary>
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _scratch.Clear();
            _scratch.AddRange(_peers.Values);
            foreach (PeerState state in _scratch)
            {
                Remove(state);
            }

            _scratch.Clear();
            _events.Clear();
        }

        private static bool IsOrderedAndReliable(IRtcDataChannel channel) =>
            channel.Ordered && channel.MaxRetransmits is null && channel.MaxPacketLifeTime is null;

        private static IRtcDataChannel CreateChannel(IRtcSession session, WebRtcChannel channel) =>
            channel == WebRtcChannel.Reliable
                ? session.CreateDataChannel(ReliableLabel, true, null)
                : session.CreateDataChannel(UnreliableLabel, false, 0);

        private static ChannelSlot? SlotFor(PeerState state, WebRtcChannel channel) =>
            channel switch
            {
                WebRtcChannel.Reliable => state.Reliable,
                WebRtcChannel.Unreliable => state.Unreliable,
                _ => null,
            };

        private static ChannelSlot? SlotForLabel(PeerState state, string label) =>
            label switch
            {
                ReliableLabel => state.Reliable,
                UnreliableLabel => state.Unreliable,
                _ => null,
            };

        private static ChannelSlot? SlotOf(PeerState state, IRtcDataChannel channel)
        {
            if (ReferenceEquals(state.Reliable.Current, channel))
            {
                return state.Reliable;
            }

            return ReferenceEquals(state.Unreliable.Current, channel) ? state.Unreliable : null;
        }

        private void Start(Guid peer, string? generation, bool initiate)
        {
            PeerState state = new PeerState(
                this,
                peer,
                generation,
                initiate,
                _clock() + _connectTimeout
            );
            _peers[peer] = state;
            state.Session = _factory.Create(_iceServers, state);
            if (!initiate)
            {
                state.Phase = Phase.AwaitingOffer;
                return;
            }

            // The offerer creates both channels before the offer, so the offer carries the data section.
            state.Reliable.Current = CreateChannel(state.Session, WebRtcChannel.Reliable);
            state.Reliable.Local = true;
            state.Unreliable.Current = CreateChannel(state.Session, WebRtcChannel.Unreliable);
            state.Unreliable.Local = true;
            state.Phase = Phase.CreatingOffer;
            state.Pending = state.Session.CreateOffer();
        }

        private void OnRemoteOffer(PeerState state, string sdp)
        {
            if (state.Initiate)
            {
                /*
                    The server made this side the offerer; the SDK runs no
                    rollback. While this side waits for its answer, the offer
                    can race a role flip: hold it, so a flip to answerer in
                    Connect answers it.
                */
                if (
                    state.Phase
                    is Phase.CreatingOffer
                        or Phase.SettingLocalOffer
                        or Phase.AwaitingAnswer
                )
                {
                    state.HeldOffer = sdp;
                }

                return;
            }

            if (state.Phase != Phase.AwaitingOffer)
            {
                /*
                    The remote side started a new connection in the same
                    generation: report the down edge of the old one, then
                    answer on a new connection.
                */
                // A down edge that is queued and not yet polled is owed too: the purge drops it.
                bool owesDown = state.Connected || state.DownSequence > _polled;
                Remove(state);
                // Signals and data still queued belong to the old connection.
                Purge(state.Id);
                if (owesDown)
                {
                    QueueDown(state);
                }

                Start(state.Id, state.Generation, false);
                state = _peers[state.Id];
            }

            state.Phase = Phase.SettingRemoteOffer;
            state.Pending = state.Session.SetRemoteDescription(RtcDescriptionKind.Offer, sdp);
        }

        private static void OnRemoteCandidate(PeerState state, string json)
        {
            if (
                !IceCandidateInit.TryParse(json, out IceCandidateInit candidate)
                || candidate.IsEndOfCandidates
            )
            {
                return;
            }

            if (state.RemoteDescriptionSet)
            {
                state.Session.AddIceCandidate(candidate);
            }
            else if (state.RemoteCandidates.Count < CandidateLimit)
            {
                state.RemoteCandidates.Add(candidate);
            }
        }

        private void Pump()
        {
            if (_peers.Count == 0)
            {
                return;
            }

            TimeSpan now = _clock();
            _scratch.Clear();
            _scratch.AddRange(_peers.Values);
            foreach (PeerState state in _scratch)
            {
                Advance(state);
                if (!state.Closed && !state.EverConnected && now >= state.Deadline)
                {
                    Fail(state);
                }
            }

            _scratch.Clear();
        }

        private void Advance(PeerState state)
        {
            while (!state.Closed && state.Pending is IRtcOperation operation && operation.IsDone)
            {
                state.Pending = null;
                if (operation.ErrorMessage is not null)
                {
                    Fail(state);
                    return;
                }

                switch (state.Phase)
                {
                    case Phase.CreatingOffer:
                        state.LocalSdp = ((IRtcDescriptionOperation)operation).Sdp;
                        state.Phase = Phase.SettingLocalOffer;
                        state.Pending = state.Session.SetLocalDescription(
                            RtcDescriptionKind.Offer,
                            state.LocalSdp
                        );
                        break;
                    case Phase.SettingLocalOffer:
                        SendLocalDescription(state, PeerSignal.Offer(state.LocalSdp));
                        state.Phase = Phase.AwaitingAnswer;
                        break;
                    case Phase.SettingRemoteAnswer:
                        ApplyRemoteCandidates(state);
                        state.Phase = Phase.Negotiated;
                        break;
                    case Phase.SettingRemoteOffer:
                        ApplyRemoteCandidates(state);
                        state.Phase = Phase.CreatingAnswer;
                        state.Pending = state.Session.CreateAnswer();
                        break;
                    case Phase.CreatingAnswer:
                        state.LocalSdp = ((IRtcDescriptionOperation)operation).Sdp;
                        state.Phase = Phase.SettingLocalAnswer;
                        state.Pending = state.Session.SetLocalDescription(
                            RtcDescriptionKind.Answer,
                            state.LocalSdp
                        );
                        break;
                    case Phase.SettingLocalAnswer:
                        SendLocalDescription(state, PeerSignal.Answer(state.LocalSdp));
                        state.Phase = Phase.Negotiated;
                        break;
                    default:
                        break;
                }
            }
        }

        // The remote side drops a candidate that arrives before the description, so hold local candidates until it is sent.
        private void SendLocalDescription(PeerState state, PeerSignal description)
        {
            Queue(WebRtcDriverEvent.ForSignal(state.Id, state.Generation, description));
            state.LocalDescriptionSent = true;
            foreach (IceCandidateInit candidate in state.LocalCandidates)
            {
                SendCandidate(state, candidate);
            }

            state.LocalCandidates.Clear();
        }

        private void SendCandidate(PeerState state, in IceCandidateInit candidate) =>
            Queue(
                WebRtcDriverEvent.ForSignal(
                    state.Id,
                    state.Generation,
                    PeerSignal.IceCandidate(candidate.ToJson())
                )
            );

        private static void ApplyRemoteCandidates(PeerState state)
        {
            state.RemoteDescriptionSet = true;
            foreach (IceCandidateInit candidate in state.RemoteCandidates)
            {
                state.Session.AddIceCandidate(candidate);
            }

            state.RemoteCandidates.Clear();
        }

        private void OnLocalCandidate(PeerState state, in IceCandidateInit candidate)
        {
            if (state.Closed || candidate.IsEndOfCandidates)
            {
                return;
            }

            if (state.LocalDescriptionSent)
            {
                SendCandidate(state, candidate);
            }
            else if (state.LocalCandidates.Count < CandidateLimit)
            {
                state.LocalCandidates.Add(candidate);
            }
        }

        private static void OnDataChannel(PeerState state, IRtcDataChannel channel)
        {
            if (state.Closed || !(SlotForLabel(state, channel.Label) is ChannelSlot slot))
            {
                return;
            }

            if (ReferenceEquals(slot, state.Reliable) && !IsOrderedAndReliable(channel))
            {
                /*
                    Send relies on the reliable channel, so a remote one that
                    can drop or reorder messages never counts. It stays
                    untracked, so its data is dropped. The unreliable channel
                    promises nothing, so any mode serves there.
                */
                channel.Close();
                return;
            }

            if (slot.Current is IRtcDataChannel current && !ReferenceEquals(current, channel))
            {
                /*
                    A local channel that is not open yet, or that this side
                    reopened and the remote side has not used, races the
                    remote side opening the same label. A local channel the
                    remote side uses was replaced: its close is still on the
                    way, as libwebrtc reports a close only after its own
                    stream reset.
                */
                bool contested = slot.Local && (!slot.Open || slot.Reopened);
                slot.Reopened = false;
                if (contested)
                {
                    // Both sides opened this label at once: both keep the offerer's channel.
                    IRtcDataChannel loser = state.Initiate ? channel : current;
                    state.Discarded.Add(loser);
                    loser.Close();
                    if (ReferenceEquals(loser, channel))
                    {
                        return;
                    }
                }
                else
                {
                    // The remote side replaced the old channel before its close arrived: data still on the way counts.
                    state.Discarded.Add(current);
                }
            }

            slot.Current = channel;
            slot.Local = false;
            slot.Open = false;
        }

        private void OnChannelOpen(PeerState state, IRtcDataChannel channel)
        {
            if (state.Closed || !(SlotOf(state, channel) is ChannelSlot slot) || slot.Open)
            {
                return;
            }

            slot.Open = true;
            if (
                !state.Connected
                && state.Reliable.Open
                && (state.EverConnected || state.Unreliable.Open)
            )
            {
                state.Connected = true;
                state.EverConnected = true;
                Queue(WebRtcDriverEvent.ForConnected(state.Id, state.Generation));
            }
        }

        private void OnChannelClosed(PeerState state, IRtcDataChannel channel)
        {
            if (state.Closed || state.Discarded.Remove(channel))
            {
                return;
            }

            if (SlotOf(state, channel) is ChannelSlot slot)
            {
                ClearSlot(state, slot);
            }
        }

        private void OnMessage(PeerState state, IRtcDataChannel channel, ReadOnlyMemory<byte> data)
        {
            ChannelSlot? slot = SlotOf(state, channel);
            if (state.Closed || (slot is null && !state.Discarded.Contains(channel)))
            {
                return;
            }

            if (slot is not null)
            {
                // The remote side uses this channel, so its reopen is settled.
                slot.Reopened = false;
            }

            Queue(WebRtcDriverEvent.ForData(state.Id, state.Generation, data));
        }

        private void ClearSlot(PeerState state, ChannelSlot slot)
        {
            slot.Current = null;
            slot.Open = false;
            slot.Local = false;
            slot.Reopened = false;
            if (ReferenceEquals(slot, state.Reliable) && state.Connected)
            {
                state.Connected = false;
                QueueDown(state);
            }
        }

        private void Fail(PeerState state)
        {
            if (state.Closed)
            {
                return;
            }

            // A peer whose down edge was already reported (its reliable channel closed) gets no second one.
            bool report = state.Connected || !state.EverConnected;
            Remove(state);
            if (report)
            {
                QueueDown(state);
            }
        }

        // Marks the peer closed before closing the session, so callbacks raised by the close are ignored.
        private void Remove(PeerState state)
        {
            state.Closed = true;
            state.Pending = null;
            if (
                _peers.TryGetValue(state.Id, out PeerState? current)
                && ReferenceEquals(current, state)
            )
            {
                _peers.Remove(state.Id);
            }

            state.Session.Close();
            state.Session.Dispose();
        }

        private void Purge(Guid peer)
        {
            for (int count = _events.Count; count > 0; count--)
            {
                (long Sequence, WebRtcDriverEvent Event) queued = _events.Dequeue();
                if (queued.Event.Peer != peer)
                {
                    _events.Enqueue(queued);
                }
            }
        }

        private void Queue(in WebRtcDriverEvent driverEvent)
        {
            _queued++;
            _events.Enqueue((_queued, driverEvent));
        }

        // Send refuses the peer until this event is polled, as IWebRtcDriver.Send requires.
        private void QueueDown(PeerState state)
        {
            Queue(WebRtcDriverEvent.ForDisconnected(state.Id, state.Generation));
            state.DownSequence = _queued;
        }
    }
}
