namespace SignalFish.Client.Tests.V3
{
    using System;
    using System.Collections.Generic;
    using SignalFish.Client.Protocol;
    using SignalFish.Client.V3;

    /// <summary>
    /// A scripted <see cref="IWebRtcDriver"/>: it records every call as one
    /// line and gives out the outputs a test queues. Like a real driver, a
    /// disconnect discards the queued output for that peer unless
    /// <see cref="KeepOutputOnDisconnect"/> is set (so a test can prove the
    /// controller's own fence).
    /// </summary>
    internal sealed class FakeWebRtcDriver : IWebRtcDriver
    {
        internal List<string> Calls { get; } = new List<string>();

        internal List<IReadOnlyList<IceServerInfo>> IceServerSets { get; } =
            new List<IReadOnlyList<IceServerInfo>>();

        internal List<byte[]> Sent { get; } = new List<byte[]>();

        internal int QueuedCount => _outputs.Count;

        internal bool KeepOutputOnDisconnect { get; set; }

        /// <summary>Gets the peers whose channel the fake reports closed on <see cref="Send"/>.</summary>
        internal HashSet<Guid> ClosedPaths { get; } = new HashSet<Guid>();

        private readonly List<WebRtcDriverEvent> _outputs = new List<WebRtcDriverEvent>();

        public void SetIceServers(IReadOnlyList<IceServerInfo> servers)
        {
            IceServerSets.Add(servers);
            Calls.Add("SetIceServers(" + servers.Count + ")");
        }

        public void Connect(Guid peer, string? generation, bool initiate)
        {
            Calls.Add("Connect(" + Name(peer) + ", " + generation + ", " + initiate + ")");
        }

        public void OnSignal(Guid peer, string? generation, PeerSignal signal)
        {
            Calls.Add(
                "OnSignal("
                    + Name(peer)
                    + ", "
                    + generation
                    + ", "
                    + signal.Kind
                    + ", "
                    + signal.Value
                    + ")"
            );
        }

        public bool Send(Guid peer, ReadOnlyMemory<byte> data)
        {
            Calls.Add("Send(" + Name(peer) + ", " + data.Length + ")");
            if (ClosedPaths.Contains(peer))
            {
                return false;
            }

            Sent.Add(data.ToArray());
            return true;
        }

        public void Disconnect(Guid peer)
        {
            Calls.Add("Disconnect(" + Name(peer) + ")");
            if (!KeepOutputOnDisconnect)
            {
                _outputs.RemoveAll(output => output.Peer == peer);
            }
        }

        public bool TryPoll(out WebRtcDriverEvent driverEvent)
        {
            if (_outputs.Count == 0)
            {
                driverEvent = default;
                return false;
            }

            driverEvent = _outputs[0];
            _outputs.RemoveAt(0);
            return true;
        }

        internal void Queue(WebRtcDriverEvent output)
        {
            _outputs.Add(output);
        }

        /// <summary>Names a test peer by the last hex digit of its id (…b becomes "b").</summary>
        internal static string Name(Guid peer)
        {
            string text = peer.ToString("D");
            return text.Substring(text.Length - 1);
        }
    }
}
