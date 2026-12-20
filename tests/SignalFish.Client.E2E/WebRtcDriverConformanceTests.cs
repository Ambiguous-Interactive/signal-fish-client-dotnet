namespace SignalFish.Client.E2E
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Text;
    using System.Threading.Tasks;
    using NUnit.Framework;
    using SignalFish.Client.Core;
    using SignalFish.Client.Polling;
    using SignalFish.Client.Protocol;
    using SignalFish.Client.V3;

    /// <summary>
    /// <see cref="RtcSessionDriver"/> under <see cref="MeshController"/>
    /// through the real server, on libwebrtc: each player's sessions are
    /// <c>RTCPeerConnection</c>s in headless Chromium
    /// (<see cref="BrowserRtcHost"/>), the stack that com.unity.webrtc
    /// wraps. The scenarios are the real-wire controls of issue #188: both
    /// offer roles, the ordered reliable and the unordered unreliable
    /// channel, a reliable channel that closes and opens again, and the
    /// relay floor when ICE fails. The Unity bridge itself, IL2CPP, iOS and
    /// Android stay unverified until a Unity player runs the drill in
    /// <c>docs/unity-validation.md</c>.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class WebRtcDriverConformanceTests
    {
        /// <summary>One client with its driver and controller, and everything they reported.</summary>
        private sealed class Player
        {
            internal SignalFishPollingClient Client { get; }

            internal RtcSessionDriver Driver { get; }

            internal MeshController Mesh { get; }

            internal BrowserRtcFactory Factory { get; }

            internal RoomMembership? Membership { get; private set; }

            internal Guid Id => Membership.GetValueOrDefault().PlayerId;

            internal string? RoomCode => Membership.GetValueOrDefault().RoomCode;

            internal bool AllReady { get; private set; }

            internal List<string> RelayPayloads { get; } = new List<string>();

            private readonly List<MeshPeerEvent> _peerEvents = new List<MeshPeerEvent>();
            private readonly List<PeerTransportStatusMessage> _statuses =
                new List<PeerTransportStatusMessage>();

            internal Player(
                SignalFishPollingClient client,
                RtcSessionDriver driver,
                BrowserRtcFactory factory
            )
            {
                Client = client;
                Driver = driver;
                Factory = factory;
                Mesh = new MeshController(client, driver);
            }

            internal void Pump()
            {
                Client.Poll();
                foreach (PollEvent ev in Client.DrainEvents())
                {
                    Mesh.Apply(ev);
                    switch (ev.Kind)
                    {
                        case PollEventKind.RoomJoined:
                            Membership = ev.Membership;
                            break;
                        case PollEventKind.LobbyStateChanged:
                            AllReady = ev.Lobby.AllReady;
                            break;
                        case PollEventKind.GameData:
                            RelayPayloads.Add(Encoding.UTF8.GetString(ev.GameData.Payload.Span));
                            break;
                        case PollEventKind.PeerTransportStatus:
                            _statuses.Add(ev.PeerTransportStatus);
                            break;
                        default:
                            break;
                    }
                }

                while (Mesh.TryPoll(out MeshPeerEvent peerEvent))
                {
                    _peerEvents.Add(peerEvent);
                }
            }

            internal BrowserRtcSession LastSession() =>
                Factory.Sessions[Factory.Sessions.Count - 1];

            internal int Count(MeshPeerEventKind kind)
            {
                int count = 0;
                foreach (MeshPeerEvent peerEvent in _peerEvents)
                {
                    if (peerEvent.Kind == kind)
                    {
                        count++;
                    }
                }

                return count;
            }

            internal bool ReceivedFrom(Guid peer, string text)
            {
                foreach (MeshPeerEvent peerEvent in _peerEvents)
                {
                    if (
                        peerEvent.Kind == MeshPeerEventKind.Data
                        && peerEvent.Peer == peer
                        && Encoding.UTF8.GetString(peerEvent.Data.Span) == text
                    )
                    {
                        return true;
                    }
                }

                return false;
            }

            internal bool SawStatus(Player peer, bool connected)
            {
                foreach (PeerTransportStatusMessage status in _statuses)
                {
                    if (status.PeerId == peer.Id && status.Connected == connected)
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        private static readonly string[] WebrtcTransports = { "relay", "direct", "webrtc" };
        private static readonly string[] MeshTopologies = { "relay", "host", "mesh" };
        private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

        private BrowserRtcHost Host => _host!;

        private string GameName { get; } = E2EHarness.GameName();

        private BrowserRtcHost? _host;
        private readonly List<Player> _players = new List<Player>();

        [OneTimeSetUp]
        public void RequireLiveServerAndBrowser()
        {
            if (!E2EEnvironment.IsConfigured)
            {
                Assert.Ignore(
                    "SIGNALFISH_E2E_URL is not set; the WebRTC driver scenarios need a live server "
                        + "(scripts/run-e2e.ps1)."
                );
            }

            if (!BrowserRtcHost.IsConfigured)
            {
                if (BrowserRtcHost.IsRequired)
                {
                    Assert.Fail(
                        BrowserRtcHost.RequireVariable
                            + " is set, but "
                            + BrowserRtcHost.PeerVariable
                            + " is not: the WebRTC driver lane must not skip."
                    );
                }

                Assert.Ignore(
                    BrowserRtcHost.PeerVariable
                        + " is not set; the WebRTC driver scenarios need Node.js, Playwright and "
                        + "Chromium (see Browser/rtc-port-peer.mjs)."
                );
            }
        }

        [SetUp]
        public void StartBrowser()
        {
            _host = new BrowserRtcHost();
        }

        [TearDown]
        public async Task StopPlayersAndBrowser()
        {
            foreach (Player player in _players)
            {
                player.Mesh.Shutdown();
                player.Driver.Dispose();
                await player.Client.DisposeAsync();
            }

            _players.Clear();
            _host?.Dispose();
            _host = null;
        }

        /// <summary>
        /// Two drivers connect in the server's offer roles, and each channel
        /// carries data both ways with the mode the design promises: the
        /// answerer's announced channels are ordered and reliable, and
        /// unordered with no retransmissions. Each side reports the direct
        /// path to the server.
        /// </summary>
        [Test]
        public async Task TwoDriversConnectInBothRolesAndCarryDataOnBothChannels()
        {
            (Player offerer, Player answerer) = await StartMeshAsync(
                Host.Factory(),
                Host.Factory()
            );

            Assert.That(offerer.LastSession().Channels, Has.All.Matches<BrowserRtcChannel>(Local));
            Assert.That(
                answerer.LastSession().Channels,
                Has.None.Matches<BrowserRtcChannel>(Local)
            );
            AssertModes(answerer.LastSession());

            await ExchangeAsync(offerer, answerer, WebRtcChannel.Reliable, "reliable");
            await ExchangeAsync(offerer, answerer, WebRtcChannel.Unreliable, "unreliable");

            await UntilAsync(
                () => offerer.SawStatus(answerer, true) && answerer.SawStatus(offerer, true),
                "each side to see the other's direct path"
            );
            Assert.That(Host.Errors, Is.Empty);
        }

        /// <summary>
        /// The offerer closes its reliable channel: both sides report the
        /// peer down. Either side then opens it again on the same
        /// connection, and both report the peer up.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task AClosedReliableChannelOpensAgainFromEitherSide(bool offererReopens)
        {
            (Player offerer, Player answerer) = await StartMeshAsync(
                Host.Factory(),
                Host.Factory()
            );
            int sessions = offerer.Factory.Sessions.Count;

            Assert.That(offerer.Driver.CloseChannel(answerer.Id, WebRtcChannel.Reliable), Is.True);
            await UntilAsync(
                () =>
                    offerer.Count(MeshPeerEventKind.Disconnected) == 1
                    && answerer.Count(MeshPeerEventKind.Disconnected) == 1,
                "both sides to report the closed channel"
            );

            Player reopener = offererReopens ? offerer : answerer;
            Player other = offererReopens ? answerer : offerer;
            await UntilAsync(
                () => reopener.Driver.OpenChannel(other.Id, WebRtcChannel.Reliable),
                "the closed slot to take a new channel"
            );
            await UntilAsync(
                () =>
                    offerer.Count(MeshPeerEventKind.Connected) == 2
                    && answerer.Count(MeshPeerEventKind.Connected) == 2,
                "both sides to report the reopened channel"
            );

            Assert.That(offerer.Factory.Sessions.Count, Is.EqualTo(sessions), "same connection");
            await ExchangeAsync(offerer, answerer, WebRtcChannel.Reliable, "reopened");
            Assert.That(Host.Errors, Is.Empty);
        }

        /// <summary>
        /// One side closes its reliable channel and opens a new one at once.
        /// libwebrtc ends the old channel only after its stream reset, so the
        /// other side can meet the new channel before the old one's close;
        /// it must take the new one and keep the peer connected.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task AnImmediateReopenReplacesTheClosingChannel(bool offererReopens)
        {
            (Player offerer, Player answerer) = await StartMeshAsync(
                Host.Factory(),
                Host.Factory()
            );
            Player reopener = offererReopens ? offerer : answerer;
            Player other = offererReopens ? answerer : offerer;

            Assert.That(reopener.Driver.CloseChannel(other.Id, WebRtcChannel.Reliable), Is.True);
            Assert.That(reopener.Driver.OpenChannel(other.Id, WebRtcChannel.Reliable), Is.True);

            await UntilAsync(
                () =>
                    offerer.Driver.IsOpen(answerer.Id, WebRtcChannel.Reliable)
                    && answerer.Driver.IsOpen(offerer.Id, WebRtcChannel.Reliable)
                    && offerer.Count(MeshPeerEventKind.Connected)
                        == offerer.Count(MeshPeerEventKind.Disconnected) + 1
                    && answerer.Count(MeshPeerEventKind.Connected)
                        == answerer.Count(MeshPeerEventKind.Disconnected) + 1,
                "both sides to settle on the new channel"
            );
            await ExchangeAsync(offerer, answerer, WebRtcChannel.Reliable, "replaced");
            Assert.That(Host.Errors, Is.Empty);
        }

        /// <summary>
        /// Both sides open the closed reliable channel in the same frame.
        /// libwebrtc opens each side's own channel before the other side's
        /// announcement arrives, so both sides must still settle on one
        /// stream, the offerer's, and close the other.
        /// </summary>
        [Test]
        public async Task ASimultaneousReopenSettlesOnOneChannel()
        {
            (Player offerer, Player answerer) = await StartMeshAsync(
                Host.Factory(),
                Host.Factory()
            );
            Assert.That(offerer.Driver.CloseChannel(answerer.Id, WebRtcChannel.Reliable), Is.True);
            await UntilAsync(
                () =>
                    offerer.Count(MeshPeerEventKind.Disconnected) == 1
                    && answerer.Count(MeshPeerEventKind.Disconnected) == 1,
                "both sides to report the closed channel"
            );

            Assert.That(offerer.Driver.OpenChannel(answerer.Id, WebRtcChannel.Reliable), Is.True);
            Assert.That(answerer.Driver.OpenChannel(offerer.Id, WebRtcChannel.Reliable), Is.True);

            await UntilAsync(
                () =>
                    offerer.Count(MeshPeerEventKind.Connected) == 2
                    && answerer.Count(MeshPeerEventKind.Connected) == 2
                    && OpenReliable(offerer.LastSession()) == 1
                    && OpenReliable(answerer.LastSession()) == 1,
                "one open reliable stream on each side"
            );
            await ExchangeAsync(offerer, answerer, WebRtcChannel.Reliable, "settled");
            Assert.That(offerer.Count(MeshPeerEventKind.Disconnected), Is.EqualTo(1));
            Assert.That(answerer.Count(MeshPeerEventKind.Disconnected), Is.EqualTo(1));
            Assert.That(Host.Errors, Is.Empty);
        }

        /// <summary>
        /// One player's ICE gathers no candidate, so the pair never
        /// connects: both drivers report the peer down at the connect
        /// deadline, and game data still crosses the server relay.
        /// </summary>
        [Test]
        public async Task APairWhoseIceFailsKeepsTheRelay()
        {
            TimeSpan deadline = TimeSpan.FromSeconds(3);
            Player alice = await JoinAsync("alice", Host.RelayOnlyFactory(), deadline, null);
            Player bob = await JoinAsync("bob", Host.Factory(), deadline, alice.RoomCode);
            await StartGameAsync(alice, bob);

            await UntilAsync(
                () =>
                    alice.Count(MeshPeerEventKind.Disconnected) == 1
                    && bob.Count(MeshPeerEventKind.Disconnected) == 1,
                "the connect deadline on both sides"
            );
            Assert.That(alice.Count(MeshPeerEventKind.Connected), Is.Zero);
            Assert.That(bob.Count(MeshPeerEventKind.Connected), Is.Zero);
            Assert.That(alice.Mesh.Send(bob.Id, new byte[] { 1 }), Is.False);

            byte[] payload = Encoding.UTF8.GetBytes("{\"via\":\"relay\"}");
            Assert.That(alice.Client.SendGameData(new GameDataMessage(payload)).Accepted, Is.True);
            await UntilAsync(() => bob.RelayPayloads.Contains("{\"via\":\"relay\"}"), "relay data");
            Assert.That(Host.Errors, Is.Empty);
        }

        private static bool Local(BrowserRtcChannel? channel) =>
            channel is not null && channel.Id.StartsWith('l');

        private static int OpenReliable(BrowserRtcSession session)
        {
            int open = 0;
            foreach (BrowserRtcChannel channel in session.Channels)
            {
                if (channel.Label == RtcSessionDriver.ReliableLabel && channel.IsOpen)
                {
                    open++;
                }
            }

            return open;
        }

        private static void AssertModes(BrowserRtcSession session)
        {
            BrowserRtcChannel? reliable = null;
            BrowserRtcChannel? unreliable = null;
            foreach (BrowserRtcChannel channel in session.Channels)
            {
                if (channel.Label == RtcSessionDriver.ReliableLabel)
                {
                    reliable = channel;
                }
                else if (channel.Label == RtcSessionDriver.UnreliableLabel)
                {
                    unreliable = channel;
                }
            }

            Assert.That(reliable, Is.Not.Null);
            Assert.That(reliable!.Ordered, Is.True);
            Assert.That(reliable.MaxRetransmits, Is.Null);
            Assert.That(reliable.MaxPacketLifeTime, Is.Null);
            Assert.That(unreliable, Is.Not.Null);
            Assert.That(unreliable!.Ordered, Is.False);
            Assert.That(unreliable.MaxRetransmits, Is.EqualTo(0));
            Assert.That(unreliable.MaxPacketLifeTime, Is.Null);
        }

        private async Task<(Player Offerer, Player Answerer)> StartMeshAsync(
            BrowserRtcFactory aliceFactory,
            BrowserRtcFactory bobFactory
        )
        {
            Player alice = await JoinAsync(
                "alice",
                aliceFactory,
                RtcSessionDriver.DefaultConnectTimeout,
                null
            );
            Player bob = await JoinAsync(
                "bob",
                bobFactory,
                RtcSessionDriver.DefaultConnectTimeout,
                alice.RoomCode
            );
            await StartGameAsync(alice, bob);
            await UntilAsync(
                () =>
                    alice.Count(MeshPeerEventKind.Connected) == 1
                    && bob.Count(MeshPeerEventKind.Connected) == 1,
                "both drivers to connect"
            );

            // The offerer created both channels; the answerer took them from the offer.
            bool aliceOffered =
                alice.LastSession().Channels.Count > 0 && Local(alice.LastSession().Channels[0]);
            return aliceOffered ? (alice, bob) : (bob, alice);
        }

        private async Task<Player> JoinAsync(
            string name,
            BrowserRtcFactory factory,
            TimeSpan connectTimeout,
            string? roomCode
        )
        {
            SignalFishPollingClient client = await E2EHarness.ConnectV3ClientAsync(
                WebrtcTransports,
                MeshTopologies
            );
            RtcSessionDriver driver = new RtcSessionDriver(factory, connectTimeout, null);
            Player player = new Player(client, driver, factory);
            _players.Add(player);

            CommandSend join = client.SendJoinRoom(
                new JoinRoomMessage(roomCode is null ? GameName : GameName, name, roomCode)
            );
            Assert.That(join.Accepted, Is.True, $"{name} join: {join.Refusal}");
            await UntilAsync(() => player.Membership.HasValue, $"{name} to join");
            return player;
        }

        private async Task StartGameAsync(Player authority, Player other)
        {
            Assert.That(authority.Client.SendPlayerReady().Accepted, Is.True);
            Assert.That(other.Client.SendPlayerReady().Accepted, Is.True);
            await UntilAsync(
                () => authority.AllReady && other.AllReady,
                "both players to be ready"
            );
            Assert.That(authority.Client.SendStartGame().Accepted, Is.True);
        }

        private async Task ExchangeAsync(
            Player offerer,
            Player answerer,
            WebRtcChannel channel,
            string tag
        )
        {
            foreach ((Player from, Player to) in new[] { (offerer, answerer), (answerer, offerer) })
            {
                string text = tag + " from " + from.Id;
                byte[] payload = Encoding.UTF8.GetBytes(text);
                Stopwatch resend = Stopwatch.StartNew();
                Assert.That(from.Driver.Send(to.Id, channel, payload), Is.True, text);
                await UntilAsync(
                    () =>
                    {
                        // The unreliable channel may lose a message: send it again.
                        if (
                            channel == WebRtcChannel.Unreliable
                            && resend.Elapsed.TotalMilliseconds > 200
                        )
                        {
                            resend.Restart();
                            from.Driver.Send(to.Id, channel, payload);
                        }

                        return to.ReceivedFrom(from.Id, text);
                    },
                    text
                );
            }
        }

        private async Task UntilAsync(Func<bool> condition, string what)
        {
            Stopwatch clock = Stopwatch.StartNew();
            while (true)
            {
                Host.Dispatch();
                foreach (Player player in _players)
                {
                    player.Pump();
                }

                if (condition())
                {
                    return;
                }

                if (clock.Elapsed > Budget)
                {
                    Assert.Fail(
                        $"Timed out after {Budget.TotalSeconds:F0}s waiting for {what}; "
                            + $"browser errors: [{string.Join("; ", Host.Errors)}]"
                    );
                }

                await Task.Delay(5);
            }
        }
    }
}
