#nullable enable
namespace SignalFish.Client.V3
{
    using System;
    using System.Collections.Generic;
    using System.Collections.ObjectModel;
    using SignalFish.Client.Core;
    using SignalFish.Client.Polling;
    using SignalFish.Client.Protocol;

    /// <summary>
    /// Drives an <see cref="IWebRtcDriver"/> from the server's session plan:
    /// it connects the planned peers in the server's offerer role, relays
    /// signals both ways, restarts a handshake when the plan changes, and
    /// reports <c>TransportStatus</c> when the first peer connects and when
    /// the last one disconnects.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The controller is frame driven and has no threads. Give it every
    /// polled event, in order, then drain it:
    /// </para>
    /// <code>
    /// client.Poll();
    /// foreach (PollEvent ev in client.DrainEvents())
    /// {
    ///     mesh.Apply(ev);
    /// }
    ///
    /// while (mesh.TryPoll(out MeshPeerEvent peerEvent))
    /// {
    ///     // Connected, Disconnected, or Data from a peer.
    /// }
    /// </code>
    /// <para>
    /// The controller folds its own <see cref="Session"/>; do not keep a
    /// second <see cref="MeshSession"/> for the same events. Call every
    /// member from one thread.
    /// </para>
    /// </remarks>
    public sealed class MeshController
    {
        private readonly struct KnownPeer
        {
            internal Guid Id { get; }

            internal string? Generation { get; }

            internal bool Initiate { get; }

            internal KnownPeer(Guid id, string? generation, bool initiate)
            {
                Id = id;
                Generation = generation;
                Initiate = initiate;
            }
        }

        private readonly struct PendingSignal
        {
            internal Guid Peer { get; }

            internal string? Generation { get; }

            internal PeerSignal Signal { get; }

            internal PendingSignal(Guid peer, string? generation, PeerSignal signal)
            {
                Peer = peer;
                Generation = generation;
                Signal = signal;
            }
        }

        private const string WebRtcTransport = "webrtc";

        /// <summary>Gets the session view the controller folds from the applied events.</summary>
        public MeshSession Session => _session;

        /// <summary>
        /// Gets the peers whose direct data path the controller saw open, in
        /// connect order (a read-only view).
        /// </summary>
        public IReadOnlyList<Guid> ConnectedPeers => _connectedView;

        private readonly IMeshSignaling _signaling;
        private readonly IWebRtcDriver _driver;
        private readonly MeshSession _session = new MeshSession();
        private readonly List<KnownPeer> _known = new List<KnownPeer>();
        private readonly List<Guid> _connected = new List<Guid>();
        private readonly ReadOnlyCollection<Guid> _connectedView;
        private PendingSignal? _pendingSignal;
        private bool? _pendingStatus;
        private bool _shutDown;

        /// <summary>Initializes a controller over a client and a driver.</summary>
        /// <param name="signaling">The client that relays signals and reports status.</param>
        /// <param name="driver">The WebRTC stack.</param>
        public MeshController(IMeshSignaling signaling, IWebRtcDriver driver)
        {
            _signaling = signaling ?? throw new ArgumentNullException(nameof(signaling));
            _driver = driver ?? throw new ArgumentNullException(nameof(driver));
            _connectedView = _connected.AsReadOnly();
        }

        /// <summary>
        /// Folds one polled event into <see cref="Session"/> and drives the
        /// driver for it. Returns the result of
        /// <see cref="MeshSession.Apply"/>. Inert after
        /// <see cref="Shutdown"/>.
        /// </summary>
        public bool Apply(in PollEvent pollEvent)
        {
            if (_shutDown)
            {
                return false;
            }

            bool changed = _session.Apply(pollEvent);
            Choreograph(pollEvent);
            return changed;
        }

        /// <summary>
        /// Relays the driver's signals, reports transport status, and takes
        /// the next peer event. Returns <see langword="false"/> when there is
        /// none for now: the driver is idle, or the client refused a signal
        /// for now (the controller keeps it, and keeps its order, for the
        /// next call). Call it every frame until it returns
        /// <see langword="false"/>.
        /// </summary>
        public bool TryPoll(out MeshPeerEvent peerEvent)
        {
            peerEvent = default;
            if (_shutDown)
            {
                return false;
            }

            while (true)
            {
                if (!RelayPendingSignal())
                {
                    return false;
                }

                RetryPendingStatus();
                if (!_driver.TryPoll(out WebRtcDriverEvent driverEvent))
                {
                    return false;
                }

                if (!IsCurrent(driverEvent.Peer, driverEvent.Generation))
                {
                    // Output of a torn-down or replaced handshake.
                    continue;
                }

                switch (driverEvent.Kind)
                {
                    case WebRtcDriverEventKind.Signal:
                        _pendingSignal = new PendingSignal(
                            driverEvent.Peer,
                            driverEvent.Generation,
                            driverEvent.Signal
                        );
                        break;
                    case WebRtcDriverEventKind.Connected:
                        MarkConnected(driverEvent.Peer);
                        peerEvent = new MeshPeerEvent(
                            MeshPeerEventKind.Connected,
                            driverEvent.Peer,
                            default
                        );
                        return true;
                    case WebRtcDriverEventKind.Disconnected:
                        MarkDisconnected(driverEvent.Peer);
                        peerEvent = new MeshPeerEvent(
                            MeshPeerEventKind.Disconnected,
                            driverEvent.Peer,
                            default
                        );
                        return true;
                    case WebRtcDriverEventKind.Data:
                        peerEvent = new MeshPeerEvent(
                            MeshPeerEventKind.Data,
                            driverEvent.Peer,
                            driverEvent.Data
                        );
                        return true;
                    default:
                        break;
                }
            }
        }

        /// <summary>Returns <see langword="true"/> when the direct data path to <paramref name="peer"/> is open.</summary>
        public bool IsConnected(Guid peer) => _connected.Contains(peer);

        /// <summary>
        /// Sends bytes to <paramref name="peer"/> on the direct data path.
        /// Returns <see langword="false"/> when that path is not open (the
        /// controller has not seen it open, or the driver reports it closed
        /// before its disconnect event is polled): send through the server
        /// relay instead.
        /// </summary>
        public bool Send(Guid peer, ReadOnlyMemory<byte> data)
        {
            if (_shutDown || !_connected.Contains(peer))
            {
                return false;
            }

            return _driver.Send(peer, data);
        }

        /// <summary>
        /// Closes every peer connection and makes the controller inert. Sends
        /// no transport status: call it when the session ends, before the
        /// client is disposed. Idempotent.
        /// </summary>
        public void Shutdown()
        {
            if (_shutDown)
            {
                return;
            }

            _shutDown = true;
            ClearDataPlane();
        }

        private void Choreograph(in PollEvent pollEvent)
        {
            switch (pollEvent.Kind)
            {
                case PollEventKind.SessionPlan:
                    ApplyPlan(pollEvent.SessionPlan);
                    break;
                case PollEventKind.NewPeer:
                    if (_session.Transport == SessionTransport.WebRtc)
                    {
                        EnsurePeer(
                            pollEvent.NewPeer.PeerId,
                            _session.Generation,
                            pollEvent.NewPeer.YouInitiate
                        );
                    }

                    break;
                case PollEventKind.Signal:
                    OnRemoteSignal(pollEvent.Signal);
                    break;
                case PollEventKind.PlayerLeft:
                    DisconnectPeer(pollEvent.LeftPlayerId);
                    RemoveKnown(pollEvent.LeftPlayerId);
                    break;
                case PollEventKind.RoomLeft:
                case PollEventKind.SpectatorJoined:
                case PollEventKind.SpectatorLeft:
                    /*
                        This client left the player role: it left the room,
                        or its own spectator membership began or ended
                        (another spectator is NewSpectatorJoined or
                        SpectatorDisconnected, which change nothing here).
                        The role is already gone, so a TransportStatus
                        report would be refused or stale: drop it and close
                        every peer without a new report.
                    */
                    _pendingStatus = null;
                    _connected.Clear();
                    DisconnectAllKnown();
                    break;
                case PollEventKind.Disconnected:
                    ClearDataPlane();
                    break;
                case PollEventKind.RoomJoined:
                    if (pollEvent.Snapshot.IceServers.Count > 0)
                    {
                        _driver.SetIceServers(pollEvent.Snapshot.IceServers);
                    }

                    break;
                case PollEventKind.Reconnected:
                    /*
                        Reconnect is a hard plan boundary: no peer or queued
                        signal stays valid until the server sends a new plan
                        with a new generation.
                    */
                    DisconnectAllKnown();
                    _driver.SetIceServers(pollEvent.Snapshot.IceServers);
                    break;
                default:
                    break;
            }
        }

        private void ApplyPlan(in SessionPlanMessage plan)
        {
            // The plan is authoritative even when it names no peer (a relay reset).
            if (plan.Transport != SessionTransport.WebRtc)
            {
                DisconnectAllKnown();
                return;
            }

            _driver.SetIceServers(plan.IceServers);
            for (int i = _known.Count - 1; i >= 0; i--)
            {
                Guid id = _known[i].Id;
                if (!PlanNames(plan, id))
                {
                    DisconnectPeer(id);
                    _known.RemoveAt(i);
                }
            }

            for (int i = 0; i < plan.Peers.Count; i++)
            {
                SessionPeerInfo peer = plan.Peers[i];
                EnsurePeer(peer.PlayerId, plan.Generation, peer.Initiate);
            }
        }

        /*
            Makes the driver hold the server's current role for the peer. A
            new peer connects. A known peer restarts when the generation or
            the offerer role changed: the SDK obeys the server and runs no
            rollback, so a stale role would glare or stall. Otherwise the
            live connection stays.
        */
        private void EnsurePeer(Guid peer, string? generation, bool initiate)
        {
            int index = IndexOfKnown(peer);
            if (index < 0)
            {
                _driver.Connect(peer, generation, initiate);
                _known.Add(new KnownPeer(peer, generation, initiate));
                return;
            }

            KnownPeer known = _known[index];
            if (SameGeneration(known.Generation, generation) && known.Initiate == initiate)
            {
                return;
            }

            DisconnectPeer(peer);
            _driver.Connect(peer, generation, initiate);
            _known[index] = new KnownPeer(peer, generation, initiate);
        }

        private void OnRemoteSignal(in IncomingSignalMessage signal)
        {
            if (
                _session.Transport != SessionTransport.WebRtc
                || !SameGeneration(signal.Generation, _session.Generation)
                || !IsCurrent(signal.From, signal.Generation)
            )
            {
                return;
            }

            if (PeerSignal.TryParse(signal.Signal.Span, out PeerSignal parsed))
            {
                _driver.OnSignal(signal.From, signal.Generation, parsed);
            }
        }

        /*
            Relays the buffered signal. Returns true when the buffer is clear:
            relayed, nothing to relay, stale, or refused for good. Returns
            false when the client refused it for now (a full send buffer or a
            pending room operation): a lost offer, answer, or candidate stalls
            the handshake, so the signal stays, and no later driver output
            passes it.
        */
        private bool RelayPendingSignal()
        {
            if (!_pendingSignal.HasValue)
            {
                return true;
            }

            PendingSignal pending = _pendingSignal.GetValueOrDefault();
            _pendingSignal = null;

            /*
                A plan without a generation (Server 0.4) cannot finish a
                handshake: an inbound Signal needs a generation to decode, and
                the client refuses an outbound one without a canonical UUID.
                The peer stays on the relay; no generation is invented here.
            */
            if (
                pending.Generation is null
                || !SameGeneration(pending.Generation, _session.Generation)
                || !IsCurrent(pending.Peer, pending.Generation)
            )
            {
                return true;
            }

            CommandSend sent = _signaling.SendSignal(
                new SignalMessage(
                    pending.Peer.ToString("D"),
                    pending.Generation,
                    pending.Signal.ToJson()
                )
            );
            if (IsTransient(sent))
            {
                _pendingSignal = pending;
                return false;
            }

            return true;
        }

        private void RetryPendingStatus()
        {
            if (!_pendingStatus.HasValue)
            {
                return;
            }

            bool connected = _pendingStatus.GetValueOrDefault();
            _pendingStatus = null;
            CommandSend sent = _signaling.SendTransportStatus(
                new TransportStatusMessage(WebRtcTransport, connected)
            );
            if (IsTransient(sent))
            {
                _pendingStatus = connected;
            }
        }

        private void MarkConnected(Guid peer)
        {
            if (_connected.Contains(peer))
            {
                return;
            }

            _connected.Add(peer);
            if (_connected.Count == 1)
            {
                QueueStatus(true);
            }
        }

        private void MarkDisconnected(Guid peer)
        {
            if (_connected.Remove(peer) && _connected.Count == 0)
            {
                QueueStatus(false);
            }
        }

        private void QueueStatus(bool connected)
        {
            // Only the latest state matters; a queued report it replaces is dropped.
            _pendingStatus = connected;
            RetryPendingStatus();
        }

        /*
            Closes the driver connection and drops a buffered signal for the
            peer: it belongs to the abandoned handshake. A driver-reported
            disconnect does not come here; its handshake context is still
            live.
        */
        private void DisconnectPeer(Guid peer)
        {
            _driver.Disconnect(peer);
            if (_pendingSignal.HasValue && _pendingSignal.GetValueOrDefault().Peer == peer)
            {
                _pendingSignal = null;
            }

            MarkDisconnected(peer);
        }

        private void DisconnectAllKnown()
        {
            for (int i = 0; i < _known.Count; i++)
            {
                DisconnectPeer(_known[i].Id);
            }

            _known.Clear();
        }

        // The connection ended: close every peer and drop fenced work; send nothing.
        private void ClearDataPlane()
        {
            _pendingSignal = null;
            _pendingStatus = null;
            _connected.Clear();
            for (int i = 0; i < _known.Count; i++)
            {
                _driver.Disconnect(_known[i].Id);
            }

            _known.Clear();
        }

        private bool IsCurrent(Guid peer, string? generation)
        {
            if (!SameGeneration(generation, _session.Generation))
            {
                return false;
            }

            int index = IndexOfKnown(peer);
            return index >= 0 && SameGeneration(_known[index].Generation, generation);
        }

        private int IndexOfKnown(Guid peer)
        {
            for (int i = 0; i < _known.Count; i++)
            {
                if (_known[i].Id == peer)
                {
                    return i;
                }
            }

            return -1;
        }

        private void RemoveKnown(Guid peer)
        {
            int index = IndexOfKnown(peer);
            if (index >= 0)
            {
                _known.RemoveAt(index);
            }
        }

        private static bool PlanNames(in SessionPlanMessage plan, Guid peer)
        {
            for (int i = 0; i < plan.Peers.Count; i++)
            {
                if (plan.Peers[i].PlayerId == peer)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool SameGeneration(string? left, string? right) =>
            string.Equals(left, right, StringComparison.Ordinal);

        private static bool IsTransient(CommandSend sent) =>
            !sent.Accepted
            && (
                sent.Refusal == AdmissionError.SendBufferFull
                || sent.Refusal == AdmissionError.RoomOperationPending
            );
    }
}
