namespace SignalFish.Client.Tests.V3
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using SignalFish.Client.Protocol;
    using SignalFish.Client.V3;

    /// <summary>
    /// A scripted <see cref="IRtcSessionFactory"/>: each session records its
    /// calls as lines, and its operations complete at once (with
    /// <see cref="AutoComplete"/>) or when a test completes them.
    /// </summary>
    internal sealed class FakeRtcFactory : IRtcSessionFactory
    {
        internal List<FakeRtcSession> Sessions { get; } = new List<FakeRtcSession>();

        internal bool AutoComplete { get; set; } = true;

        internal FakeRtcSession Last => Sessions[Sessions.Count - 1];

        public IRtcSession Create(IReadOnlyList<IceServerInfo> iceServers, IRtcSessionEvents events)
        {
            FakeRtcSession session = new FakeRtcSession(events, iceServers.Count, AutoComplete);
            Sessions.Add(session);
            return session;
        }
    }

    /// <summary>One scripted peer connection of <see cref="FakeRtcFactory"/>.</summary>
    internal sealed class FakeRtcSession : IRtcSession
    {
        internal IRtcSessionEvents Events { get; }

        internal int IceServerCount { get; }

        internal List<string> Calls { get; } = new List<string>();

        internal List<FakeRtcOperation> Operations { get; } = new List<FakeRtcOperation>();

        internal List<FakeRtcChannel> Channels { get; } = new List<FakeRtcChannel>();

        internal List<IceCandidateInit> Candidates { get; } = new List<IceCandidateInit>();

        internal bool Closed { get; private set; }

        internal bool Disposed { get; private set; }

        internal FakeRtcOperation LastOperation => Operations[Operations.Count - 1];

        private readonly bool _autoComplete;

        internal FakeRtcSession(IRtcSessionEvents events, int iceServerCount, bool autoComplete)
        {
            Events = events;
            IceServerCount = iceServerCount;
            _autoComplete = autoComplete;
        }

        public IRtcDescriptionOperation CreateOffer() => Track("CreateOffer", "offer-sdp");

        public IRtcDescriptionOperation CreateAnswer() => Track("CreateAnswer", "answer-sdp");

        public IRtcOperation SetLocalDescription(RtcDescriptionKind kind, string sdp) =>
            Track("SetLocal(" + kind + ", " + sdp + ")", string.Empty);

        public IRtcOperation SetRemoteDescription(RtcDescriptionKind kind, string sdp) =>
            Track("SetRemote(" + kind + ", " + sdp + ")", string.Empty);

        public bool AddIceCandidate(in IceCandidateInit candidate)
        {
            Candidates.Add(candidate);
            return true;
        }

        public IRtcDataChannel CreateDataChannel(string label, bool ordered, int? maxRetransmits)
        {
            Calls.Add(
                "CreateDataChannel("
                    + label
                    + ", "
                    + ordered
                    + ", "
                    + (maxRetransmits?.ToString(CultureInfo.InvariantCulture) ?? "null")
                    + ")"
            );
            FakeRtcChannel channel = new FakeRtcChannel(this, label, ordered, maxRetransmits, null);
            Channels.Add(channel);
            return channel;
        }

        public void Close() => Closed = true;

        public void Dispose() => Disposed = true;

        /// <summary>Creates a channel as if the remote side opened it, and reports it.</summary>
        internal FakeRtcChannel Announce(
            string label,
            bool ordered = true,
            int? maxRetransmits = null,
            int? maxPacketLifeTime = null
        )
        {
            FakeRtcChannel channel = new FakeRtcChannel(
                this,
                label,
                ordered,
                maxRetransmits,
                maxPacketLifeTime
            );
            Channels.Add(channel);
            Events.OnDataChannel(channel);
            return channel;
        }

        internal FakeRtcChannel Channel(string label)
        {
            for (int i = Channels.Count - 1; i >= 0; i--)
            {
                if (Channels[i].Label == label)
                {
                    return Channels[i];
                }
            }

            throw new InvalidOperationException("no channel " + label);
        }

        private FakeRtcOperation Track(string call, string sdp)
        {
            Calls.Add(call);
            FakeRtcOperation operation = new FakeRtcOperation(sdp) { IsDone = _autoComplete };
            Operations.Add(operation);
            return operation;
        }
    }

    /// <summary>A scripted operation: a test sets it done, with or without an error.</summary>
    internal sealed class FakeRtcOperation : IRtcDescriptionOperation
    {
        public bool IsDone { get; set; }

        public string? ErrorMessage { get; set; }

        public string Sdp { get; }

        internal FakeRtcOperation(string sdp)
        {
            Sdp = sdp;
        }
    }

    /// <summary>A scripted data channel: it records sends while open, and its events go to its session.</summary>
    internal sealed class FakeRtcChannel : IRtcDataChannel
    {
        public string Label { get; }

        public bool Ordered { get; }

        public int? MaxRetransmits { get; }

        public int? MaxPacketLifeTime { get; }

        internal bool IsOpen { get; private set; }

        internal bool Closed { get; private set; }

        internal List<byte[]> Sent { get; } = new List<byte[]>();

        /// <summary>Gets or sets the other end: a send while open reaches it as a received message.</summary>
        internal FakeRtcChannel? Partner { get; set; }

        private readonly FakeRtcSession _session;

        internal FakeRtcChannel(
            FakeRtcSession session,
            string label,
            bool ordered,
            int? maxRetransmits,
            int? maxPacketLifeTime
        )
        {
            _session = session;
            Label = label;
            Ordered = ordered;
            MaxRetransmits = maxRetransmits;
            MaxPacketLifeTime = maxPacketLifeTime;
        }

        public bool Send(ReadOnlyMemory<byte> data)
        {
            if (!IsOpen)
            {
                return false;
            }

            Sent.Add(data.ToArray());
            Partner?.Receive(data.ToArray());
            return true;
        }

        public void Close()
        {
            Closed = true;
            IsOpen = false;
        }

        internal void Open()
        {
            IsOpen = true;
            _session.Events.OnChannelOpen(this);
        }

        internal void RemoteClose()
        {
            Close();
            _session.Events.OnChannelClosed(this);
        }

        internal void Receive(params byte[] data) => _session.Events.OnMessage(this, data);
    }

    /// <summary>A clock that a test moves.</summary>
    internal sealed class FakeClock
    {
        internal TimeSpan Now { get; set; }

        internal TimeSpan Read() => Now;
    }
}
