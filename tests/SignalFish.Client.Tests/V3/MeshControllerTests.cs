namespace SignalFish.Client.Tests.V3
{
    using System;
    using System.Collections.Generic;
    using System.Text;
    using NUnit.Framework;
    using SignalFish.Client.Core;
    using SignalFish.Client.Polling;
    using SignalFish.Client.Protocol;
    using SignalFish.Client.Transport;
    using SignalFish.Client.V3;

    /// <summary>
    /// The mesh controller with a scripted driver (port of the Rust
    /// MeshController choreography): planned peers connect in the server's
    /// role, signals relay both ways inside the current generation only,
    /// plan changes restart or close handshakes, transport status reports
    /// the first and the last connection edge, and a refused signal keeps
    /// its place.
    /// </summary>
    [TestFixture]
    public sealed class MeshControllerTests
    {
        private const string GenerationOne = "00000000-0000-0000-0000-000000000001";
        private const string GenerationTwo = "00000000-0000-0000-0000-000000000002";

        private static readonly Guid B = Id('b');
        private static readonly Guid C = Id('c');
        private static readonly Guid D = Id('d');

        [Test]
        public void PlanConnectsEachPeerInTheServerRole()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling _) = Build();

            Assert.That(mesh.Apply(Plan(GenerationOne, (B, true), (C, false))), Is.True);

            Assert.That(
                driver.Calls,
                Is.EqualTo(
                    Expected(
                        "SetIceServers(1)",
                        "Connect(b, " + GenerationOne + ", True)",
                        "Connect(c, " + GenerationOne + ", False)"
                    )
                )
            );
            Assert.That(
                mesh.Session.Peers.Count,
                Is.EqualTo(2),
                "the controller folds its own view"
            );
        }

        [Test]
        public void ReplayedPlanKeepsLiveConnections()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling _) = Build();
            mesh.Apply(Plan(GenerationOne, (B, true)));
            driver.Calls.Clear();

            mesh.Apply(Plan(GenerationOne, (B, true)));

            Assert.That(driver.Calls, Is.EqualTo(Expected("SetIceServers(1)")));
        }

        [Test]
        public void DriverSignalIsRelayedForTheCurrentGeneration()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling signaling) = Build();
            mesh.Apply(Plan(GenerationOne, (B, true)));
            driver.Queue(
                WebRtcDriverEvent.ForSignal(B, GenerationOne, PeerSignal.Offer("v=0\r\n"))
            );

            Assert.That(mesh.TryPoll(out MeshPeerEvent _), Is.False, "a signal surfaces nothing");

            Assert.That(
                signaling.Signals,
                Is.EqualTo(Expected("b " + GenerationOne + " {\"Offer\": \"v=0\\r\\n\"}"))
            );
        }

        [Test]
        public void RemoteSignalReachesTheDriverOnlyInsideTheCurrentPlan()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling _) = Build();
            mesh.Apply(Plan(GenerationOne, (B, false)));
            driver.Calls.Clear();

            mesh.Apply(Signal(B, GenerationOne, "{\"Answer\": \"sdp\"}"));
            mesh.Apply(Signal(B, GenerationTwo, "{\"Answer\": \"stale\"}"));
            mesh.Apply(Signal(D, GenerationOne, "{\"Answer\": \"stranger\"}"));
            mesh.Apply(Signal(B, GenerationOne, "{\"Renegotiate\": \"x\"}"));

            Assert.That(
                driver.Calls,
                Is.EqualTo(Expected("OnSignal(b, " + GenerationOne + ", Answer, sdp)"))
            );
        }

        [Test]
        public void RemoteSignalOnARelayPlanIsDropped()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling _) = Build();
            mesh.Apply(Plan(GenerationOne, SessionTransport.Relay, (B, true)));

            mesh.Apply(Signal(B, GenerationOne, "{\"Offer\": \"sdp\"}"));

            Assert.That(driver.Calls, Is.Empty, "a relay plan connects no peer");
        }

        [Test]
        public void TransportStatusReportsOnlyTheFirstAndTheLastEdge()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling signaling) = Build();
            mesh.Apply(Plan(GenerationOne, (B, true), (C, true)));
            driver.Queue(WebRtcDriverEvent.ForConnected(B, GenerationOne));
            driver.Queue(WebRtcDriverEvent.ForConnected(C, GenerationOne));
            driver.Queue(WebRtcDriverEvent.ForDisconnected(B, GenerationOne));
            driver.Queue(WebRtcDriverEvent.ForDisconnected(C, GenerationOne));

            List<string> surfaced = DrainNames(mesh);

            Assert.That(
                surfaced,
                Is.EqualTo(
                    Expected("Connected(b)", "Connected(c)", "Disconnected(b)", "Disconnected(c)")
                )
            );
            Assert.That(signaling.Statuses, Is.EqualTo(Expected(true, false)));
            Assert.That(mesh.ConnectedPeers, Is.Empty);
        }

        [Test]
        public void DataSurfacesAndSendUsesOnlyAnOpenPath()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling _) = Build();
            mesh.Apply(Plan(GenerationOne, (B, true)));
            byte[] payload = { 1, 2, 3 };

            Assert.That(mesh.Send(B, payload), Is.False, "not connected yet: use the relay");
            driver.Queue(WebRtcDriverEvent.ForConnected(B, GenerationOne));
            driver.Queue(WebRtcDriverEvent.ForData(B, GenerationOne, payload));
            Assert.That(mesh.TryPoll(out MeshPeerEvent connected), Is.True);
            Assert.That(connected.Kind, Is.EqualTo(MeshPeerEventKind.Connected));
            Assert.That(mesh.TryPoll(out MeshPeerEvent data), Is.True);

            Assert.That(data.Kind, Is.EqualTo(MeshPeerEventKind.Data));
            Assert.That(data.Peer, Is.EqualTo(B));
            Assert.That(data.Data.ToArray(), Is.EqualTo(payload));
            Assert.That(mesh.IsConnected(B), Is.True);
            Assert.That(mesh.Send(B, payload), Is.True);
            Assert.That(driver.Sent, Has.Count.EqualTo(1));
            Assert.That(mesh.Send(C, payload), Is.False, "an unknown peer has no path");
        }

        [Test]
        public void AnOffererRoleChangeRestartsTheHandshake()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling signaling) = Build();
            mesh.Apply(Plan(GenerationOne, (B, true)));
            Connect(mesh, driver, B);
            driver.Calls.Clear();

            mesh.Apply(NewPeer(B, youInitiate: true));
            Assert.That(driver.Calls, Is.Empty, "the same role keeps the connection");
            mesh.Apply(NewPeer(B, youInitiate: false));

            Assert.That(
                driver.Calls,
                Is.EqualTo(Expected("Disconnect(b)", "Connect(b, " + GenerationOne + ", False)"))
            );
            Assert.That(
                signaling.Statuses,
                Is.EqualTo(Expected(true, false)),
                "the restart is a real flap"
            );
        }

        [Test]
        public void NewPeerJoinsTheCurrentGeneration()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling _) = Build();
            mesh.Apply(Plan(GenerationOne, (B, true)));
            driver.Calls.Clear();

            mesh.Apply(NewPeer(C, youInitiate: false));

            Assert.That(
                driver.Calls,
                Is.EqualTo(Expected("Connect(c, " + GenerationOne + ", False)"))
            );
        }

        [Test]
        public void NewPeerOnARelayPlanIsIgnored()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling _) = Build();
            mesh.Apply(Plan(GenerationOne, SessionTransport.Relay));

            mesh.Apply(NewPeer(C, youInitiate: true));

            Assert.That(driver.Calls, Is.Empty);
        }

        [Test]
        public void ANewGenerationRestartsSurvivorsAndClosesRemovedPeers()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling _) = Build();
            mesh.Apply(Plan(GenerationOne, (B, true), (C, true)));
            driver.Calls.Clear();

            mesh.Apply(Plan(GenerationTwo, (B, true)));

            Assert.That(
                driver.Calls,
                Is.EqualTo(
                    Expected(
                        "SetIceServers(1)",
                        "Disconnect(c)",
                        "Disconnect(b)",
                        "Connect(b, " + GenerationTwo + ", True)"
                    )
                )
            );
        }

        [Test]
        public void DriverOutputOutsideTheCurrentPlanIsDiscarded()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling signaling) = Build();
            driver.KeepOutputOnDisconnect = true;
            mesh.Apply(Plan(GenerationOne, (B, true)));
            driver.Queue(WebRtcDriverEvent.ForSignal(B, GenerationOne, PeerSignal.Offer("old")));
            driver.Queue(WebRtcDriverEvent.ForConnected(B, GenerationOne));
            driver.Queue(WebRtcDriverEvent.ForData(D, GenerationTwo, new byte[] { 9 }));
            mesh.Apply(Plan(GenerationTwo, (B, true)));
            driver.Queue(WebRtcDriverEvent.ForConnected(B, GenerationTwo));

            List<string> surfaced = DrainNames(mesh);

            Assert.That(surfaced, Is.EqualTo(Expected("Connected(b)")));
            Assert.That(signaling.Signals, Is.Empty, "the old generation's offer is never relayed");
            Assert.That(driver.QueuedCount, Is.Zero, "the drain made progress past stale output");
        }

        [Test]
        public void ATransientRefusalKeepsTheSignalAndItsOrder()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling signaling) = Build();
            mesh.Apply(Plan(GenerationOne, (B, true)));
            driver.Queue(WebRtcDriverEvent.ForSignal(B, GenerationOne, PeerSignal.Offer("sdp")));
            driver.Queue(WebRtcDriverEvent.ForConnected(B, GenerationOne));
            signaling.Refusal = AdmissionError.SendBufferFull;

            Assert.That(mesh.TryPoll(out MeshPeerEvent _), Is.False);
            Assert.That(mesh.TryPoll(out MeshPeerEvent _), Is.False);
            Assert.That(driver.QueuedCount, Is.EqualTo(1), "no output passes the held signal");

            signaling.Refusal = null;
            Assert.That(mesh.TryPoll(out MeshPeerEvent connected), Is.True);

            Assert.That(connected.Kind, Is.EqualTo(MeshPeerEventKind.Connected));
            Assert.That(signaling.Signals, Has.Count.EqualTo(1));
            Assert.That(signaling.Statuses, Is.EqualTo(Expected(true)));
        }

        [Test]
        public void ATransientStatusRefusalRetriesOnTheNextPoll()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling signaling) = Build();
            mesh.Apply(Plan(GenerationOne, (B, true)));
            driver.Queue(WebRtcDriverEvent.ForConnected(B, GenerationOne));
            signaling.Refusal = AdmissionError.RoomOperationPending;
            Assert.That(mesh.TryPoll(out MeshPeerEvent _), Is.True);
            Assert.That(signaling.Statuses, Is.Empty);

            signaling.Refusal = null;
            Assert.That(mesh.TryPoll(out MeshPeerEvent _), Is.False);

            Assert.That(signaling.Statuses, Is.EqualTo(Expected(true)));
        }

        [Test]
        public void APermanentRefusalDropsTheSignal()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling signaling) = Build();
            mesh.Apply(Plan(GenerationOne, (B, true)));
            driver.Queue(WebRtcDriverEvent.ForSignal(B, GenerationOne, PeerSignal.Offer("sdp")));
            driver.Queue(WebRtcDriverEvent.ForConnected(B, GenerationOne));
            signaling.Refusal = AdmissionError.SessionPlanUnavailable;

            Assert.That(mesh.TryPoll(out MeshPeerEvent connected), Is.True);

            Assert.That(connected.Kind, Is.EqualTo(MeshPeerEventKind.Connected));
            signaling.Refusal = null;
            Assert.That(mesh.TryPoll(out MeshPeerEvent _), Is.False);
            Assert.That(signaling.Signals, Is.Empty, "the dropped signal is not retried");
        }

        [Test]
        public void AGenerationlessPlanConnectsButRelaysNoSignal()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling signaling) = Build();
            mesh.Apply(Plan(null, (B, true)));
            driver.Queue(WebRtcDriverEvent.ForSignal(B, null, PeerSignal.Offer("sdp")));

            Assert.That(mesh.TryPoll(out MeshPeerEvent _), Is.False);

            Assert.That(driver.Calls, Does.Contain("Connect(b, , True)"));
            Assert.That(signaling.Signals, Is.Empty);
        }

        [Test]
        public void ARelayPlanClosesEveryPeer()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling signaling) = Build();
            mesh.Apply(Plan(GenerationOne, (B, true), (C, true)));
            Connect(mesh, driver, B);
            driver.Calls.Clear();

            mesh.Apply(Plan(GenerationTwo, SessionTransport.Relay));

            Assert.That(driver.Calls, Is.EqualTo(Expected("Disconnect(b)", "Disconnect(c)")));
            Assert.That(signaling.Statuses, Is.EqualTo(Expected(true, false)));
            Assert.That(mesh.Send(B, new byte[] { 1 }), Is.False);
        }

        [Test]
        public void PlayerLeftClosesOnlyThatPeer()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling _) = Build();
            mesh.Apply(Plan(GenerationOne, (B, true), (C, true)));
            driver.Calls.Clear();

            mesh.Apply(PollEvent.FromPlayerLeft(B, ReadOnlyMemory<byte>.Empty));
            mesh.Apply(Signal(B, GenerationOne, "{\"Answer\": \"late\"}"));

            Assert.That(driver.Calls, Is.EqualTo(Expected("Disconnect(b)")));
        }

        [Test]
        public void LeavingTheRoomClosesEveryPeerWithoutAStatusReport()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling signaling) = Build();
            mesh.Apply(Plan(GenerationOne, (B, true)));
            Connect(mesh, driver, B);
            driver.Calls.Clear();

            mesh.Apply(PollEvent.From(PollEventKind.RoomLeft));

            Assert.That(driver.Calls, Is.EqualTo(Expected("Disconnect(b)")));
            Assert.That(
                signaling.Statuses,
                Is.EqualTo(Expected(true)),
                "no false edge after the room ended"
            );
            Assert.That(mesh.ConnectedPeers, Is.Empty);
        }

        [Test]
        public void SendReportsAPathTheDriverClosedBehindAHeldSignal()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling signaling) = Build();
            mesh.Apply(Plan(GenerationOne, (B, true)));
            Connect(mesh, driver, B);
            driver.Queue(WebRtcDriverEvent.ForSignal(B, GenerationOne, PeerSignal.Offer("sdp")));
            driver.Queue(WebRtcDriverEvent.ForDisconnected(B, GenerationOne));
            signaling.Refusal = AdmissionError.SendBufferFull;
            Assert.That(
                mesh.TryPoll(out MeshPeerEvent _),
                Is.False,
                "the held signal blocks the queue"
            );

            driver.ClosedPaths.Add(B);

            Assert.That(mesh.IsConnected(B), Is.True, "the disconnect event is not polled yet");
            Assert.That(mesh.Send(B, new byte[] { 1 }), Is.False, "the driver's state decides");
            Assert.That(driver.Sent, Is.Empty);
        }

        [Test]
        public void AnotherSpectatorLeavesTheMeshAlone()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling signaling) = Build();
            mesh.Apply(Plan(GenerationOne, (B, true)));
            Connect(mesh, driver, B);
            driver.Calls.Clear();

            mesh.Apply(
                PollEvent.FromNewSpectator(
                    new NewSpectatorJoinedMessage(
                        new SpectatorInfo(D, "Watcher", null),
                        Array.Empty<SpectatorInfo>(),
                        "joined"
                    ),
                    ReadOnlyMemory<byte>.Empty
                )
            );

            Assert.That(driver.Calls, Is.Empty);
            Assert.That(mesh.IsConnected(B), Is.True);
            Assert.That(signaling.Statuses, Is.EqualTo(Expected(true)));
        }

        [Test]
        public void ConnectedPeersCannotChangeTheControllerState()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling _) = Build();
            mesh.Apply(Plan(GenerationOne, (B, true)));
            Connect(mesh, driver, B);

            Assert.That(mesh.ConnectedPeers, Is.Not.InstanceOf<List<Guid>>());
            Assert.That(mesh.ConnectedPeers, Is.EqualTo(Expected(B)));
        }

        [Test]
        public void ADisconnectClearsTheDataPlaneAndTheHeldSignal()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling signaling) = Build();
            mesh.Apply(Plan(GenerationOne, (B, true)));
            Connect(mesh, driver, B);
            driver.KeepOutputOnDisconnect = true;
            driver.Queue(WebRtcDriverEvent.ForSignal(B, GenerationOne, PeerSignal.Offer("sdp")));
            signaling.Refusal = AdmissionError.SendBufferFull;
            Assert.That(mesh.TryPoll(out MeshPeerEvent _), Is.False);
            driver.Calls.Clear();

            mesh.Apply(PollEvent.Disconnected(new TransportClose(1006)));
            signaling.Refusal = null;
            Assert.That(mesh.TryPoll(out MeshPeerEvent _), Is.False);

            Assert.That(driver.Calls, Is.EqualTo(Expected("Disconnect(b)")));
            Assert.That(signaling.Signals, Is.Empty, "the held signal died with the connection");
            Assert.That(signaling.Statuses, Is.EqualTo(Expected(true)));
            Assert.That(mesh.Session.Peers, Is.Empty);
        }

        [Test]
        public void ReconnectClosesPeersAndAppliesThePreGatherIce()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling _) = Build();
            mesh.Apply(Plan(GenerationOne, (B, true)));
            driver.Calls.Clear();

            mesh.Apply(Membership(PollEventKind.Reconnected, Ice("stun:a"), Ice("stun:b")));
            mesh.Apply(Signal(B, GenerationOne, "{\"Answer\": \"old\"}"));

            Assert.That(driver.Calls, Is.EqualTo(Expected("Disconnect(b)", "SetIceServers(2)")));
        }

        [Test]
        public void JoinPreGatherSetsIceOnlyWhenTheServerSendsSome()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling _) = Build();

            mesh.Apply(Membership(PollEventKind.RoomJoined));
            mesh.Apply(Membership(PollEventKind.RoomJoined, Ice("stun:a")));

            Assert.That(driver.Calls, Is.EqualTo(Expected("SetIceServers(1)")));
        }

        [Test]
        public void ShutdownClosesEveryPeerAndMakesTheControllerInert()
        {
            (MeshController mesh, FakeWebRtcDriver driver, FakeMeshSignaling signaling) = Build();
            mesh.Apply(Plan(GenerationOne, (B, true)));
            Connect(mesh, driver, B);
            driver.Calls.Clear();

            mesh.Shutdown();
            mesh.Shutdown();
            driver.Queue(WebRtcDriverEvent.ForData(B, GenerationOne, new byte[] { 1 }));

            Assert.That(driver.Calls, Is.EqualTo(Expected("Disconnect(b)")));
            Assert.That(mesh.TryPoll(out MeshPeerEvent _), Is.False);
            Assert.That(mesh.Send(B, new byte[] { 1 }), Is.False);
            Assert.That(mesh.Apply(Plan(GenerationTwo, (C, true))), Is.False);
            Assert.That(driver.Calls, Is.EqualTo(Expected("Disconnect(b)")));
            Assert.That(signaling.Statuses, Is.EqualTo(Expected(true)));
        }

        [Test]
        public void ConstructorRejectsNullArguments()
        {
            Assert.Throws<ArgumentNullException>(() =>
                _ = new MeshController(null!, new FakeWebRtcDriver())
            );
            Assert.Throws<ArgumentNullException>(() =>
                _ = new MeshController(new FakeMeshSignaling(), null!)
            );
        }

        // A params array keeps each expectation inline without a constant-array argument.
        private static T[] Expected<T>(params T[] items)
        {
            return items;
        }

        private static (
            MeshController Mesh,
            FakeWebRtcDriver Driver,
            FakeMeshSignaling Signaling
        ) Build()
        {
            FakeWebRtcDriver driver = new FakeWebRtcDriver();
            FakeMeshSignaling signaling = new FakeMeshSignaling();
            return (new MeshController(signaling, driver), driver, signaling);
        }

        private static void Connect(MeshController mesh, FakeWebRtcDriver driver, Guid peer)
        {
            driver.Queue(WebRtcDriverEvent.ForConnected(peer, mesh.Session.Generation));
            Assert.That(mesh.TryPoll(out MeshPeerEvent connected), Is.True);
            Assert.That(connected.Kind, Is.EqualTo(MeshPeerEventKind.Connected));
        }

        private static List<string> DrainNames(MeshController mesh)
        {
            List<string> names = new List<string>();
            while (mesh.TryPoll(out MeshPeerEvent peerEvent))
            {
                names.Add(peerEvent.Kind + "(" + FakeWebRtcDriver.Name(peerEvent.Peer) + ")");
            }

            return names;
        }

        private static Guid Id(char last)
        {
            return new Guid("00000000-0000-0000-0000-00000000000" + last);
        }

        private static IceServerInfo Ice(string url)
        {
            return new IceServerInfo(new[] { url }, null, null);
        }

        private static PollEvent Plan(string? generation, params (Guid Peer, bool Initiate)[] peers)
        {
            return Plan(generation, SessionTransport.WebRtc, peers);
        }

        private static PollEvent Plan(
            string? generation,
            SessionTransport transport,
            params (Guid Peer, bool Initiate)[] peers
        )
        {
            SessionPeerInfo[] planned = new SessionPeerInfo[peers.Length];
            for (int i = 0; i < peers.Length; i++)
            {
                planned[i] = new SessionPeerInfo(peers[i].Peer, "P", false, peers[i].Initiate);
            }

            return PollEvent.FromSessionPlan(
                new SessionPlanMessage(
                    generation!,
                    transport == SessionTransport.WebRtc
                        ? SessionTopology.Mesh
                        : SessionTopology.Relay,
                    transport,
                    null,
                    null,
                    planned,
                    new[] { Ice("stun:plan") },
                    SessionTransport.Relay
                ),
                ReadOnlyMemory<byte>.Empty
            );
        }

        private static PollEvent NewPeer(Guid peer, bool youInitiate)
        {
            return PollEvent.FromNewPeer(
                new NewPeerMessage(peer, youInitiate),
                ReadOnlyMemory<byte>.Empty
            );
        }

        private static PollEvent Signal(Guid from, string generation, string json)
        {
            return PollEvent.FromSignal(
                new IncomingSignalMessage(from, generation, Encoding.UTF8.GetBytes(json)),
                ReadOnlyMemory<byte>.Empty
            );
        }

        private static PollEvent Membership(PollEventKind kind, params IceServerInfo[] iceServers)
        {
            return PollEvent.FromMembership(
                kind,
                new RoomMembership(RoomRole.Player, Id('a'), Id('e'), "R"),
                new RoomSnapshot(
                    "g",
                    4u,
                    false,
                    false,
                    "waiting",
                    null,
                    null,
                    Array.Empty<PlayerInfo>(),
                    Array.Empty<SpectatorInfo>(),
                    iceServers
                ),
                ReadOnlyMemory<byte>.Empty
            );
        }
    }
}
