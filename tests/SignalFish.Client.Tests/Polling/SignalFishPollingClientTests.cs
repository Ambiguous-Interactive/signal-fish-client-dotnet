namespace SignalFish.Client.Tests.Polling
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using NUnit.Framework;
    using SignalFish.Client.Core;
    using SignalFish.Client.Polling;
    using SignalFish.Client.Protocol;
    using SignalFish.Client.Tests.Core;
    using SignalFish.Client.Tests.Transport;
    using SignalFish.Client.Tests.V3;
    using SignalFish.Client.Transport;
    using SignalFish.Client.V3;

    /// <summary>
    /// Red-green anchors for the M3.4 polling client: one golden frame per
    /// poll event kind, protocol violations, heartbeat liveness, budget
    /// backpressure, teardown exactly once, and the 0 B idle-poll gate.
    /// </summary>
    [TestFixture]
    public class SignalFishPollingClientTests
    {
        /// <summary>A transport whose disposal completes only when the test lets it.</summary>
        private sealed class SlowDisposeTransport : ITransport
        {
            internal TaskCompletionSource<bool> Disposal { get; } =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            internal int DisposeCount => Volatile.Read(ref _disposeCount);

            private readonly FakeTransport _inner = new FakeTransport();
            private int _disposeCount;

            public Task ConnectAsync(Uri uri, CancellationToken ct = default)
            {
                return _inner.ConnectAsync(uri, ct);
            }

            public ValueTask<int> SendAsync(
                ReadOnlyMemory<byte> frame,
                CancellationToken ct = default
            )
            {
                return _inner.SendAsync(frame, ct);
            }

            public ValueTask<int> SendBinaryAsync(
                ReadOnlyMemory<byte> frame,
                CancellationToken ct = default
            )
            {
                return _inner.SendBinaryAsync(frame, ct);
            }

            public ValueTask<TransportFrame> ReceiveAsync(CancellationToken ct = default)
            {
                return _inner.ReceiveAsync(ct);
            }

            public async ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref _disposeCount);
                await Disposal.Task.ConfigureAwait(false);
                await _inner.DisposeAsync().ConfigureAwait(false);
            }
        }

        private const string RoomCode = "ABC123";
        private const string PlanGeneration = "00000000-0000-0000-0000-00000000000c";
        private const string StaleGeneration = "99999999-9999-9999-9999-999999999999";

        private static readonly string[] ProtocolCapabilities =
        {
            "reconnection",
            "spectators",
            "authority",
        };
        private static readonly string[] ProtocolFormats = { "json", "message_pack" };
        private static readonly Guid PlayerId = new Guid("00000000-0000-0000-0000-00000000000a");
        private static readonly Guid RoomId = new Guid("11111111-1111-1111-1111-111111111111");

        [Test]
        public async Task ConnectEmitsTransportReadyOnce()
        {
            (SignalFishPollingClient client, FakeTransport _, VirtualClock _) = BuildTimed();

            await client.ConnectAsync(Endpoint());
            Assert.That(client.Phase, Is.EqualTo(ConnectionPhase.TransportReady));

            List<PollEvent> events = DrainAll(client);
            Assert.That(events, Has.Count.EqualTo(1));
            Assert.That(events[0].Kind, Is.EqualTo(PollEventKind.TransportReady));
            Assert.That(client.PendingEventCount, Is.EqualTo(0));
        }

        [Test]
        public async Task ConnectTwiceIsRejected()
        {
            (SignalFishPollingClient client, FakeTransport _, VirtualClock _) = BuildTimed();
            await client.ConnectAsync(Endpoint());
            await Assert.ThrowsAsync<InvalidOperationException>(
                (Func<Task>)(async () => await client.ConnectAsync(Endpoint()))
            );
        }

        [Test]
        public async Task GoldenLobbyFramesSurfaceTypedPayloadsInOrder()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndSettle(client);

            EnqueueGolden(
                transport,
                "Authenticated",
                "ProtocolInfo",
                "LobbyStateChanged",
                "PlayerJoined",
                "PlayerLeft",
                "PlayerReconnected",
                "AuthorityResponse",
                "AuthorityChanged"
            );

            Assert.That(client.Poll(), Is.EqualTo(8));
            List<PollEvent> events = DrainAll(client);
            Assert.That(events, Has.Count.EqualTo(8));

            Assert.That(events[0].Kind, Is.EqualTo(PollEventKind.Authenticated));
            Assert.That(events[0].Authenticated.AppName, Is.EqualTo("my-game"));
            Assert.That(events[0].Authenticated.Organization, Is.EqualTo("Ambiguous Interactive"));
            Assert.That(events[0].Authenticated.RateLimits.PerMinute, Is.EqualTo(60u));
            Assert.That(events[0].Authenticated.RateLimits.PerHour, Is.EqualTo(3600u));
            Assert.That(events[0].Authenticated.RateLimits.PerDay, Is.EqualTo(86400u));

            Assert.That(events[1].Kind, Is.EqualTo(PollEventKind.ProtocolInfo));
            Assert.That(events[1].ProtocolInfo.Capabilities, Is.EqualTo(ProtocolCapabilities));
            Assert.That(events[1].ProtocolInfo.GameDataFormats, Is.EqualTo(ProtocolFormats));

            Assert.That(events[2].Kind, Is.EqualTo(PollEventKind.LobbyStateChanged));
            Assert.That(events[2].Lobby.LobbyState, Is.EqualTo("lobby"));
            Assert.That(events[2].Lobby.AllReady, Is.False);
            Assert.That(events[2].Lobby.ReadyPlayers, Is.EqualTo(new[] { PlayerId }));

            Assert.That(events[3].Kind, Is.EqualTo(PollEventKind.PlayerJoined));
            Assert.That(
                events[3].PlayerJoined.Player.Id,
                Is.EqualTo(new Guid("00000000-0000-0000-0000-00000000000b"))
            );
            Assert.That(events[3].PlayerJoined.Player.Name, Is.EqualTo("Player 2"));
            Assert.That(events[3].PlayerJoined.Player.IsReady, Is.False);

            Assert.That(events[4].Kind, Is.EqualTo(PollEventKind.PlayerLeft));
            Assert.That(
                events[4].LeftPlayerId,
                Is.EqualTo(new Guid("00000000-0000-0000-0000-00000000000b"))
            );

            Assert.That(events[5].Kind, Is.EqualTo(PollEventKind.PlayerReconnected));
            Assert.That(
                events[5].LeftPlayerId,
                Is.EqualTo(new Guid("00000000-0000-0000-0000-00000000000b"))
            );

            Assert.That(events[6].Kind, Is.EqualTo(PollEventKind.AuthorityResponse));
            Assert.That(events[6].AuthorityResponse.Granted, Is.True);
            Assert.That(events[6].AuthorityResponse.Reason, Is.Null);

            Assert.That(events[7].Kind, Is.EqualTo(PollEventKind.AuthorityChanged));
            Assert.That(events[7].AuthorityChanged.AuthorityPlayer, Is.EqualTo(PlayerId));
            Assert.That(events[7].AuthorityChanged.YouAreAuthority, Is.False);
        }

        [Test]
        public async Task PlayerReconnectedCarriesCurrentRosterMetadata()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndAuthenticate(client, transport);

            string peer = "00000000-0000-0000-0000-00000000000b";
            EnqueueWire(
                transport,
                "{\"type\": \"PlayerReconnected\", \"data\": {\"player_id\": \""
                    + peer
                    + "\", \"player\": {\"id\": \""
                    + peer
                    + "\", \"name\": \"Current Name\", \"is_authority\": true, "
                    + "\"is_ready\": true}}}"
            );

            Assert.That(client.Poll(), Is.EqualTo(1));
            PollEvent reconnected = Single(client);
            Assert.That(reconnected.Kind, Is.EqualTo(PollEventKind.PlayerReconnected));
            Assert.That(reconnected.LeftPlayerId, Is.EqualTo(new Guid(peer)));
            Assert.That(reconnected.PlayerReconnected.Player.HasValue, Is.True);
            Assert.That(
                reconnected.PlayerReconnected.Player!.Value.Name,
                Is.EqualTo("Current Name")
            );
            Assert.That(reconnected.PlayerReconnected.Player.Value.IsAuthority, Is.True);
            Assert.That(reconnected.PlayerReconnected.Player.Value.IsReady, Is.True);
        }

        [Test]
        public async Task DuplicateV3PlayerReconnectedEmitsOneCallback()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await JoinV3Room(client, transport);

            string peer = "00000000-0000-0000-0000-00000000000b";
            string wire =
                "{\"type\": \"PlayerReconnected\", \"data\": {\"player_id\": \""
                + peer
                + "\", \"epoch\": 2, \"player\": {\"id\": \""
                + peer
                + "\", \"name\": \"Current Name\", \"is_authority\": false, "
                + "\"is_ready\": true, \"epoch\": 2, \"seq\": 0}}}";
            EnqueueWire(transport, wire);
            Assert.That(client.Poll(), Is.EqualTo(1));
            Assert.That(Single(client).Kind, Is.EqualTo(PollEventKind.PlayerReconnected));

            EnqueueWire(transport, wire);
            Assert.That(client.Poll(), Is.EqualTo(1), "the duplicate frame is consumed");
            Assert.That(
                client.PendingEventCount,
                Is.EqualTo(0),
                "the duplicate must not surface a second callback"
            );
        }

        [Test]
        public async Task RoomJoinedCarriesMembershipAndRoomSnapshot()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndAuthenticate(client, transport);

            /*
                The roster-bearing join runs against the v3 golden sample:
                the delivery gate refuses any non-empty roster on the v2
                floor (roster entries are delivery baselines there), so a
                populated snapshot needs the negotiated-v3 wire.
            */
            NegotiateV3(client, transport);
            EnqueueWire(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v3-server-messages.jsonl", "RoomJoined")
            );
            Assert.That(client.Poll(), Is.EqualTo(1));

            List<PollEvent> events = DrainAll(client);
            Assert.That(events, Has.Count.EqualTo(1));
            Assert.That(events[0].Kind, Is.EqualTo(PollEventKind.RoomJoined));
            Assert.That(
                events[0].Membership,
                Is.EqualTo(new RoomMembership(RoomRole.Player, PlayerId, RoomId, RoomCode))
            );
            Assert.That(client.Phase, Is.EqualTo(ConnectionPhase.InRoom));
            Assert.That(client.Membership.Role, Is.EqualTo(RoomRole.Player));

            RoomSnapshot snapshot = events[0].Snapshot;
            Assert.That(snapshot.GameName, Is.EqualTo("test_game"));
            Assert.That(snapshot.MaxPlayers, Is.EqualTo(4u));
            Assert.That(snapshot.SupportsAuthority, Is.True);
            Assert.That(snapshot.IsAuthority, Is.True);
            Assert.That(snapshot.LobbyState, Is.EqualTo("waiting"));
            Assert.That(snapshot.RelayType, Is.EqualTo("matchbox"));
            Assert.That(snapshot.ReadyPlayers, Is.Empty);
            Assert.That(snapshot.CurrentSpectators, Is.Empty);
            Assert.That(snapshot.CurrentPlayers, Has.Count.EqualTo(1));
            Assert.That(snapshot.CurrentPlayers![0].Id, Is.EqualTo(PlayerId));
            Assert.That(snapshot.CurrentPlayers[0].Name, Is.EqualTo("Alice"));
            Assert.That(snapshot.CurrentPlayers[0].IsAuthority, Is.True);
            Assert.That(snapshot.CurrentPlayers[0].Epoch, Is.EqualTo(1u));
            Assert.That(snapshot.CurrentPlayers[0].Seq, Is.EqualTo(0ul));

            EnqueueGolden(transport, "RoomLeft");
            Assert.That(client.Poll(), Is.EqualTo(1));
            PollEvent left = Single(client);
            Assert.That(left.Kind, Is.EqualTo(PollEventKind.RoomLeft));
            Assert.That(client.Membership.IsPresent, Is.False);
            Assert.That(client.Phase, Is.EqualTo(ConnectionPhase.Authenticated));
        }

        [Test]
        public async Task SnapshotTracksJoinedSessionAndClearsOnTerminal()
        {
            /*
                M3.5 end-to-end: the coherent snapshot mirrors the machine
                through a token-bearing join and clears whole at teardown —
                the game-loop read never observes a half-applied fact.
                The join is the golden v2 sample with a token injected.
            */
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndAuthenticate(client, transport);

            string joinedLine = GoldenFixtures.ReadFirstLineOfType(
                "v2-server-messages.jsonl",
                "RoomJoined"
            );
            string joinedWire = joinedLine.Insert(
                joinedLine.Length - 2,
                ",\"reconnection_token\":\"tok-e2e-1\""
            );
            EnqueueWire(transport, joinedWire);
            Assert.That(client.Poll(), Is.EqualTo(1));
            DrainAll(client);

            ClientSnapshot joined = client.Snapshot;
            Assert.That(joined.Connected, Is.True);
            Assert.That(joined.TransportReady, Is.True);
            Assert.That(joined.Authenticated, Is.True);
            Assert.That(joined.Role, Is.EqualTo(RoomRole.Player));
            Assert.That(joined.PlayerId, Is.EqualTo(PlayerId));
            Assert.That(joined.RoomId, Is.EqualTo(RoomId));
            Assert.That(joined.RoomCode, Is.EqualTo(RoomCode));
            Assert.That(joined.ReconnectionToken, Is.EqualTo("tok-e2e-1"));

            // Server close delivered as a frame: consumed by the next poll.
            transport.Abort(4000);
            Assert.That(client.Poll(), Is.EqualTo(1));
            DrainAll(client);
            Assert.That(client.Phase, Is.EqualTo(ConnectionPhase.Terminal));

            ClientSnapshot terminal = client.Snapshot;
            Assert.That(terminal.Connected, Is.False);
            Assert.That(terminal.Role, Is.Null);
            Assert.That(terminal.ReconnectionToken, Is.Null);
        }

        [Test]
        public async Task SpectatorJoinedCarriesSnapshotSubset()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndAuthenticate(client, transport);

            EnqueueGolden(transport, "SpectatorJoined");
            Assert.That(client.Poll(), Is.EqualTo(1));

            PollEvent pollEvent = Single(client);
            Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.SpectatorJoined));
            Assert.That(
                pollEvent.Membership,
                Is.EqualTo(
                    new RoomMembership(
                        RoomRole.Spectator,
                        new Guid("00000000-0000-0000-0000-00000000000c"),
                        RoomId,
                        RoomCode
                    )
                )
            );
            Assert.That(pollEvent.Snapshot.GameName, Is.EqualTo("my-game"));
            Assert.That(pollEvent.Snapshot.LobbyState, Is.EqualTo("lobby"));
            Assert.That(
                pollEvent.Snapshot.MaxPlayers,
                Is.EqualTo(0u),
                "fields the frame omits stay default"
            );
        }

        [Test]
        public async Task SpectatorLifecycleFramesSurfaceRosterPayloads()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndAuthenticate(client, transport);

            EnqueueGolden(
                transport,
                "SpectatorLeft",
                "NewSpectatorJoined",
                "SpectatorDisconnected"
            );
            Assert.That(client.Poll(), Is.EqualTo(3));

            List<PollEvent> events = DrainAll(client);
            Assert.That(events, Has.Count.EqualTo(3));
            Assert.That(events[0].Kind, Is.EqualTo(PollEventKind.SpectatorLeft));
            Assert.That(events[0].SpectatorLeft.RoomCode, Is.EqualTo(RoomCode));
            Assert.That(events[0].SpectatorLeft.Reason, Is.EqualTo("voluntary_leave"));
            Assert.That(events[0].SpectatorLeft.CurrentSpectators, Is.Empty);

            Assert.That(events[1].Kind, Is.EqualTo(PollEventKind.NewSpectatorJoined));
            Assert.That(events[1].NewSpectator.Spectator.Name, Is.EqualTo("Observer2"));
            Assert.That(events[1].NewSpectator.Reason, Is.EqualTo("joined"));

            Assert.That(events[2].Kind, Is.EqualTo(PollEventKind.SpectatorDisconnected));
            Assert.That(
                events[2].SpectatorDisconnected.SpectatorId,
                Is.EqualTo(new Guid("00000000-0000-0000-0000-00000000000c"))
            );
            Assert.That(events[2].SpectatorDisconnected.Reason, Is.EqualTo("disconnected"));
        }

        [Test]
        public async Task GameStartingCarriesPeerConnectionsWithOptionalEndpoint()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndAuthenticate(client, transport);

            EnqueueGolden(transport, "GameStarting");
            Assert.That(client.Poll(), Is.EqualTo(1));

            PollEvent pollEvent = Single(client);
            Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.GameStarting));
            Assert.That(pollEvent.GameStart.PeerConnections, Has.Count.EqualTo(2));

            PeerConnection authority = pollEvent.GameStart.PeerConnections[0];
            Assert.That(authority.PlayerId, Is.EqualTo(PlayerId));
            Assert.That(authority.PlayerName, Is.EqualTo("Player 1"));
            Assert.That(authority.IsAuthority, Is.True);
            Assert.That(authority.RelayType, Is.EqualTo("matchbox"));
            ConnectionEndpoint? endpoint = authority.ConnectionInfo;
            Assert.That(endpoint, Is.Not.Null);
            Assert.That(endpoint.Value.Type, Is.EqualTo("direct"));
            Assert.That(endpoint.Value.Host, Is.EqualTo("192.0.2.10"));
            Assert.That(endpoint.Value.Port, Is.EqualTo(7777u));

            PeerConnection peer = pollEvent.GameStart.PeerConnections[1];
            Assert.That(peer.ConnectionInfo, Is.Null, "connection_info is optional per element");
        }

        [Test]
        public async Task GameDataRelaysPayloadVerbatim()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndAuthenticate(client, transport);

            EnqueueGolden(transport, "GameData");
            Assert.That(client.Poll(), Is.EqualTo(1));

            PollEvent pollEvent = Single(client);
            Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.GameData));
            Assert.That(
                pollEvent.GameData.FromPlayer,
                Is.EqualTo(new Guid("00000000-0000-0000-0000-00000000000b"))
            );
            Assert.That(
                Encoding.UTF8.GetString(pollEvent.GameData.Payload.ToArray()),
                Is.EqualTo("{}")
            );
            Assert.That(
                pollEvent.GameData.Class,
                Is.EqualTo(GameDataClass.Reliable),
                "omitted delivery metadata means reliable"
            );
            Assert.That(pollEvent.GameData.Key, Is.EqualTo(0u));
        }

        [Test]
        public async Task ClassifiedGameDataSurfacesClassAndKey()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndAuthenticate(client, transport);

            /*
                Classified delivery is v3-only: negotiate, then baseline the
                golden GameData's sender (...b at seq 42, adjacent to the
                stamp 43) with the coherent two-sender join.
            */
            NegotiateV3(client, transport);
            EnqueueWire(transport, GoldenFixtures.V3JoinWithBothSenders);
            Assert.That(client.Poll(), Is.EqualTo(1));
            DrainAll(client);

            EnqueueWire(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v3-server-messages.jsonl", "GameData")
            );
            Assert.That(client.Poll(), Is.EqualTo(1));

            PollEvent pollEvent = Single(client);
            Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.GameData));
            Assert.That(pollEvent.GameData.Class, Is.EqualTo(GameDataClass.Latest));
            Assert.That(pollEvent.GameData.Key, Is.EqualTo(7u));
            Assert.That(
                Encoding.UTF8.GetString(pollEvent.GameData.Payload.ToArray()),
                Is.EqualTo("{\"position\": {\"x\": 12, \"y\": 34}}")
            );
        }

        [Test]
        public async Task SendSignalRefusedWithoutSessionPlan()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await JoinV3Room(client, transport);

            CommandSend refused = client.SendSignal(GoldenSignalMessage());
            Assert.That(refused.Accepted, Is.False);
            Assert.That(refused.Refusal, Is.EqualTo(AdmissionError.SessionPlanUnavailable));
            Assert.That(
                CountSentType(transport.SentText, "Signal"),
                Is.EqualTo(0),
                "a refused send never touches the wire"
            );
        }

        [Test]
        public async Task SendSignalWithStaleGenerationIsRefused()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await JoinV3Room(client, transport);
            EnqueueWire(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v3-server-messages.jsonl", "SessionPlan")
            );
            Assert.That(client.Poll(), Is.EqualTo(1));
            DrainAll(client);

            SignalMessage stale = new SignalMessage(
                PlayerId.ToString(),
                StaleGeneration,
                Encoding.UTF8.GetBytes("{\"Answer\": true}")
            );
            CommandSend refused = client.SendSignal(in stale);
            Assert.That(refused.Accepted, Is.False);
            Assert.That(refused.Refusal, Is.EqualTo(AdmissionError.StaleSessionGeneration));
            Assert.That(CountSentType(transport.SentText, "Signal"), Is.EqualTo(0));
        }

        [Test]
        public async Task SendSignalOnDirectTransportPlanIsRefused()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await JoinV3Room(client, transport);
            EnqueueWire(transport, GoldenFixtures.ReadLine("v3-server-messages.jsonl", 11));
            Assert.That(client.Poll(), Is.EqualTo(1));
            DrainAll(client);

            CommandSend refused = client.SendSignal(GoldenSignalMessage());
            Assert.That(refused.Accepted, Is.False);
            Assert.That(refused.Refusal, Is.EqualTo(AdmissionError.SessionPlanUnavailable));
            Assert.That(CountSentType(transport.SentText, "Signal"), Is.EqualTo(0));
        }

        [Test]
        public async Task SendSignalToNonPlanPeerIsRefused()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await JoinV3Room(client, transport);
            EnqueueWire(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v3-server-messages.jsonl", "SessionPlan")
            );
            Assert.That(client.Poll(), Is.EqualTo(1));
            DrainAll(client);

            SignalMessage stranger = new SignalMessage(
                "ffffffff-ffff-ffff-ffff-ffffffffffff",
                PlanGeneration,
                Encoding.UTF8.GetBytes("{\"Offer\": \"v=0\"}")
            );
            CommandSend refused = client.SendSignal(in stranger);
            Assert.That(refused.Accepted, Is.False);
            Assert.That(refused.Refusal, Is.EqualTo(AdmissionError.SessionPlanUnavailable));
            Assert.That(CountSentType(transport.SentText, "Signal"), Is.EqualTo(0));
        }

        [Test]
        public async Task SendSignalWithUppercaseTargetIsRefusedNotThrown()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await JoinV3Room(client, transport);
            EnqueueWire(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v3-server-messages.jsonl", "SessionPlan")
            );
            Assert.That(client.Poll(), Is.EqualTo(1));
            DrainAll(client);

            /*
                The target fence and the encoder must agree on the canonical
                UUID form: a non-canonical (uppercase) target is a refusal,
                never an encoder exception out of the send.
            */
            SignalMessage upper = new SignalMessage(
                "00000000-0000-0000-0000-00000000000B",
                PlanGeneration,
                Encoding.UTF8.GetBytes("{\"Offer\": \"v=0\"}")
            );
            CommandSend refused = client.SendSignal(in upper);
            Assert.That(refused.Accepted, Is.False);
            Assert.That(refused.Refusal, Is.EqualTo(AdmissionError.SessionPlanUnavailable));
            Assert.That(CountSentType(transport.SentText, "Signal"), Is.EqualTo(0));
        }

        [Test]
        public async Task SendSignalWithLegacyGenerationlessPlanIsAdmitted()
        {
            /*
                A Server-0.4 v3 plan carries no generation; the decode is
                tolerant and the generation fence stands down (nothing to
                supersede), so signaling to a plan peer still works.
            */
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await JoinV3Room(client, transport);
            EnqueueWire(
                transport,
                "{\"type\": \"SessionPlan\", \"data\": {\"topology\": \"mesh\", "
                    + "\"transport\": \"webrtc\", \"peers\": ["
                    + "{\"player_id\": \"00000000-0000-0000-0000-00000000000b\", "
                    + "\"player_name\": \"Bob\", \"is_authority\": false, "
                    + "\"initiate\": true}], \"fallback\": \"relay\"}}"
            );
            Assert.That(client.Poll(), Is.EqualTo(1));
            DrainAll(client);

            CommandSend sent = client.SendSignal(GoldenSignalMessage());
            Assert.That(sent.Accepted, Is.True);
            Assert.That(CountSentType(transport.SentText, "Signal"), Is.EqualTo(1));
        }

        [Test]
        public async Task SendSignalWithNonCanonicalGenerationIsRefused()
        {
            /*
                The generation fence and the encoder must agree on the
                canonical UUID form: an admitted send never throws out of
                the writer's backstop.
            */
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await JoinV3Room(client, transport);
            EnqueueWire(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v3-server-messages.jsonl", "SessionPlan")
            );
            Assert.That(client.Poll(), Is.EqualTo(1));
            DrainAll(client);

            SignalMessage upper = new SignalMessage(
                "00000000-0000-0000-0000-00000000000b",
                PlanGeneration.ToUpperInvariant(),
                Encoding.UTF8.GetBytes("{\"Offer\": \"v=0\"}")
            );
            CommandSend refused = client.SendSignal(in upper);
            Assert.That(refused.Accepted, Is.False);
            Assert.That(refused.Refusal, Is.EqualTo(AdmissionError.StaleSessionGeneration));
            Assert.That(CountSentType(transport.SentText, "Signal"), Is.EqualTo(0));
        }

        [Test]
        public async Task SendSignalAfterSessionPlanWritesGoldenWireBytes()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await JoinV3Room(client, transport);

            EnqueueWire(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v3-server-messages.jsonl", "SessionPlan")
            );
            Assert.That(client.Poll(), Is.EqualTo(1));
            DrainAll(client);

            CommandSend sent = client.SendSignal(GoldenSignalMessage());
            Assert.That(sent.Accepted, Is.True);
            Assert.That(
                transport.SentText[^1],
                Is.EqualTo(GoldenFixtures.ReadFirstLineOfType("v3-client-messages.jsonl", "Signal"))
            );
        }

        [Test]
        public async Task MeshControllerCarriesDriverSignalsAsGoldenWireBytes()
        {
            /*
                The controller over the real client: the golden plan connects
                the golden peer in its offerer role, the driver's offer,
                candidate, and first connection edge leave as the golden v3
                client lines, and the golden inbound answer reaches the driver.
            */
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await JoinV3Room(client, transport);
            FakeWebRtcDriver driver = new FakeWebRtcDriver();
            MeshController mesh = new MeshController(client, driver);
            Guid bob = new Guid("00000000-0000-0000-0000-00000000000b");

            EnqueueWire(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v3-server-messages.jsonl", "SessionPlan")
            );
            EnqueueWire(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v3-server-messages.jsonl", "Signal")
            );
            Assert.That(client.Poll(), Is.EqualTo(2));
            foreach (PollEvent pollEvent in DrainAll(client))
            {
                mesh.Apply(pollEvent);
            }

            Assert.That(driver.Calls, Does.Contain("Connect(b, " + PlanGeneration + ", True)"));
            Assert.That(
                driver.Calls,
                Does.Contain(
                    "OnSignal(b, "
                        + PlanGeneration
                        + ", Answer, v=0\r\no=- 0 0 IN IP4 0.0.0.0\r\n...)"
                )
            );

            driver.Queue(
                WebRtcDriverEvent.ForSignal(
                    bob,
                    PlanGeneration,
                    PeerSignal.Offer("v=0\r\no=- 0 0 IN IP4 0.0.0.0\r\n...")
                )
            );
            driver.Queue(
                WebRtcDriverEvent.ForSignal(
                    bob,
                    PlanGeneration,
                    PeerSignal.IceCandidate("candidate:1 1 UDP 2130706431 10.0.0.5 54321 typ host")
                )
            );
            driver.Queue(WebRtcDriverEvent.ForConnected(bob, PlanGeneration));
            int before = transport.SentText.Count;
            Assert.That(mesh.TryPoll(out MeshPeerEvent connected), Is.True);

            Assert.That(connected.Kind, Is.EqualTo(MeshPeerEventKind.Connected));
            Assert.That(
                transport.SentText.Count - before,
                Is.EqualTo(3),
                "offer, candidate, and transport status"
            );
            Assert.That(
                transport.SentText[before],
                Is.EqualTo(GoldenClientLine("Signal", "\"Offer\""))
            );
            Assert.That(
                transport.SentText[before + 1],
                Is.EqualTo(GoldenClientLine("Signal", "\"IceCandidate\""))
            );
            Assert.That(
                transport.SentText[before + 2],
                Is.EqualTo(GoldenClientLine("TransportStatus", "\"connected\": true"))
            );
        }

        [Test]
        public async Task SendTransportStatusIsGatedOnNegotiatedV3()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndAuthenticate(client, transport);
            EnqueueGolden(transport, "RoomJoined");
            Assert.That(client.Poll(), Is.EqualTo(1));
            DrainAll(client);
            Assert.That(client.Phase, Is.EqualTo(ConnectionPhase.InRoom));

            CommandSend refused = client.SendTransportStatus(
                new TransportStatusMessage("webrtc", true)
            );
            Assert.That(refused.Accepted, Is.False);
            Assert.That(refused.Refusal, Is.EqualTo(AdmissionError.ProtocolUnsupported));
            Assert.That(CountSentType(transport.SentText, "TransportStatus"), Is.EqualTo(0));

            NegotiateV3(client, transport);
            Assert.That(
                client.SendTransportStatus(new TransportStatusMessage("webrtc", true)).Accepted,
                Is.True
            );
            Assert.That(
                transport.SentText[^1],
                Is.EqualTo(
                    GoldenFixtures.ReadFirstLineOfType(
                        "v3-client-messages.jsonl",
                        "TransportStatus"
                    )
                )
            );
        }

        [Test]
        public async Task GameDataWithUnknownClassTokenSurfacesViolation()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndAuthenticate(client, transport);

            EnqueueWire(
                transport,
                "{\"type\": \"GameData\", \"data\": {\"from_player\": "
                    + "\"00000000-0000-0000-0000-00000000000b\", \"data\": {}, "
                    + "\"class\": \"eventual\"}}"
            );
            Assert.That(client.Poll(), Is.EqualTo(1));

            PollEvent pollEvent = Single(client);
            Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.ProtocolViolation));
        }

        [TestCase(
            "\"class\": \"latest\", \"key\": 7, \"class\": \"volatile\"",
            TestName = "Repeated.Class"
        )]
        [TestCase("\"key\": 7, \"class\": \"latest\", \"key\": 8", TestName = "Repeated.Key")]
        public async Task GameDataWithRepeatedDeliveryMetadataSurfacesViolation(string metadata)
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndAuthenticate(client, transport);

            EnqueueWire(
                transport,
                "{\"type\": \"GameData\", \"data\": {\"from_player\": "
                    + "\"00000000-0000-0000-0000-00000000000b\", \"data\": {}, "
                    + metadata
                    + "}}"
            );
            Assert.That(client.Poll(), Is.EqualTo(1));

            PollEvent pollEvent = Single(client);
            Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.ProtocolViolation));
        }

        [TestCase("5", TestName = "Number")]
        [TestCase("null", TestName = "Null")]
        [TestCase("true", TestName = "Bool")]
        [TestCase("[]", TestName = "Array")]
        [TestCase("\"\"", TestName = "Empty")]
        public async Task GameDataWithNonStringClassSurfacesViolation(string classValue)
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndAuthenticate(client, transport);

            EnqueueWire(
                transport,
                "{\"type\": \"GameData\", \"data\": {\"from_player\": "
                    + "\"00000000-0000-0000-0000-00000000000b\", \"data\": {}, "
                    + "\"class\": "
                    + classValue
                    + "}}"
            );
            Assert.That(client.Poll(), Is.EqualTo(1));

            PollEvent pollEvent = Single(client);
            Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.ProtocolViolation));
        }

        [Test]
        public async Task GameDataWithKeyOnNonLatestClassIsAViolation()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndAuthenticate(client, transport);

            /*
                The delivery contract (ValidateClassKey) refuses a coalescing
                key on a class that never carries one; only "latest" is
                keyed. The delivery gate surfaces the refusal instead of
                normalizing the key away.
            */
            NegotiateV3(client, transport);

            EnqueueWire(
                transport,
                "{\"type\": \"GameData\", \"data\": {\"from_player\": "
                    + "\"00000000-0000-0000-0000-00000000000b\", \"data\": {}, "
                    + "\"class\": \"volatile\", \"key\": 7}}"
            );
            Assert.That(client.Poll(), Is.EqualTo(1));

            PollEvent pollEvent = Single(client);
            Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.ProtocolViolation));
            Assert.That(pollEvent.Violation, Is.EqualTo(MessageKind.GameData));
        }

        [Test]
        public async Task DeliveryReportFrameSurfacesDeliveryReportEvent()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndAuthenticate(client, transport);

            /*
                Delivery accounting is v3-only: negotiate, then baseline the
                report's gap sender (...b one below the gap start) with the
                coherent join.
            */
            NegotiateV3(client, transport);
            EnqueueWire(transport, GoldenFixtures.V3JoinWithGapSender);
            Assert.That(client.Poll(), Is.EqualTo(1));
            DrainAll(client);

            EnqueueWire(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v3-server-messages.jsonl", "DeliveryReport")
            );
            Assert.That(client.Poll(), Is.EqualTo(1));

            PollEvent pollEvent = Single(client);
            Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.DeliveryReport));
            Assert.That(pollEvent.DeliveryReport.PerClass.Reliable.Delivered, Is.EqualTo(8ul));
            Assert.That(
                pollEvent.DeliveryReport.PerClass.Latest,
                Is.EqualTo(new LatestDeliveryCounters(12, 1, 0, 0, 0))
            );
            Assert.That(pollEvent.DeliveryReport.Gaps, Has.Count.EqualTo(1));
            Assert.That(
                pollEvent.DeliveryReport.Gaps[0].Reason,
                Is.EqualTo(DeliveryGapReason.LatestSuperseded)
            );
        }

        [Test]
        public async Task RelayStatsFrameSurfacesRelayStatsEvent()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndAuthenticate(client, transport);

            // RelayStats is a v3-only frame: negotiate first.
            NegotiateV3(client, transport);

            EnqueueWire(
                transport,
                "{\"type\": \"RelayStats\", \"data\": {\"interval_ms\": 1000, "
                    + "\"sent_to_you\": 120, \"dropped_for_you\": 3, "
                    + "\"backpressure_events\": 1}}"
            );
            Assert.That(client.Poll(), Is.EqualTo(1));

            PollEvent pollEvent = Single(client);
            Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.RelayStats));
            Assert.That(pollEvent.RelayStats.IntervalMs, Is.EqualTo(1000ul));
            Assert.That(pollEvent.RelayStats.SentToYou, Is.EqualTo(120ul));
            Assert.That(pollEvent.RelayStats.DroppedForYou, Is.EqualTo(3ul));
            Assert.That(pollEvent.RelayStats.BackpressureEvents, Is.EqualTo(1ul));
        }

        [Test]
        public async Task GoingAwayFrameSurfacesGoingAwayEvent()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndAuthenticate(client, transport);

            EnqueueWire(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v3-server-messages.jsonl", "GoingAway")
            );
            Assert.That(client.Poll(), Is.EqualTo(1));

            PollEvent pollEvent = Single(client);
            Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.GoingAway));
            Assert.That(pollEvent.GoingAway.DeadlineMs, Is.EqualTo(1700000000000ul));
            Assert.That(pollEvent.GoingAway.HasRetryAfterSecs, Is.True);
            Assert.That(pollEvent.GoingAway.RetryAfterSecs, Is.EqualTo(30ul));
        }

        [Test]
        public async Task GoingAwayFrameWithoutRetryHintSurfacesGoingAwayEvent()
        {
            /*
                The default graceful drain (server-connection.rs) omits
                retry_after_secs entirely; the advisory must still surface.
            */
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndAuthenticate(client, transport);

            EnqueueWire(
                transport,
                "{\"type\": \"GoingAway\", \"data\": {\"deadline_ms\": 1700000000000}}"
            );
            Assert.That(client.Poll(), Is.EqualTo(1));

            PollEvent pollEvent = Single(client);
            Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.GoingAway));
            Assert.That(pollEvent.GoingAway.DeadlineMs, Is.EqualTo(1700000000000ul));
            Assert.That(pollEvent.GoingAway.HasRetryAfterSecs, Is.False);
            Assert.That(pollEvent.GoingAway.RetryAfterSecs, Is.EqualTo(0ul));
        }

        [Test]
        public async Task MalformedDeliveryReportFrameSurfacesViolation()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndAuthenticate(client, transport);

            EnqueueWire(
                transport,
                "{\"type\": \"DeliveryReport\", \"data\": {\"per_class\": "
                    + "{\"reliable\": {\"delivered\": 8}, "
                    + "\"latest\": {\"delivered\": 0, \"superseded\": 0, "
                    + "\"dropped_full\": 0, \"abandoned\": 0, "
                    + "\"unsupported_format\": 0}, \"volatile\": "
                    + "{\"delivered\": 0, \"dropped\": 0, \"abandoned\": 0, "
                    + "\"unsupported_format\": 0}}}}"
            );
            Assert.That(client.Poll(), Is.EqualTo(1));

            PollEvent pollEvent = Single(client);
            Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.ProtocolViolation));
        }

        [Test]
        public async Task MalformedRelayStatsFrameSurfacesViolation()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndAuthenticate(client, transport);

            EnqueueWire(
                transport,
                "{\"type\": \"RelayStats\", \"data\": {\"interval_ms\": 1000, "
                    + "\"sent_to_you\": 120}}"
            );
            Assert.That(client.Poll(), Is.EqualTo(1));

            PollEvent pollEvent = Single(client);
            Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.ProtocolViolation));
        }

        [Test]
        public async Task MalformedGoingAwayFrameSurfacesViolation()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndAuthenticate(client, transport);

            EnqueueWire(
                transport,
                "{\"type\": \"GoingAway\", \"data\": {\"deadline_ms\": \"soon\", "
                    + "\"retry_after_secs\": 30}}"
            );
            Assert.That(client.Poll(), Is.EqualTo(1));

            PollEvent pollEvent = Single(client);
            Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.ProtocolViolation));
        }

        [Test]
        public async Task RoomJoinedV3SnapshotSurfacesRoomJoinedNotViolation()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndAuthenticate(client, transport);

            /*
                The live /v3 order: ProtocolInfo settles the negotiated
                version immediately after Authenticated, before any room
                frame. The v3 join then carries its epoch/seq baselines.
            */
            NegotiateV3(client, transport);

            /*
                The live /v3 RoomJoined: no connected_at (stripped server-
                side from every v3 snapshot), player epoch/seq baselines,
                and a room-level reconnection token. Regression for the
                session-stranding decode failure the conformance suite
                caught.
            */
            EnqueueWire(
                transport,
                "{\"type\": \"RoomJoined\", \"data\": {\"room_id\": "
                    + "\"11111111-1111-1111-1111-111111111111\", "
                    + "\"room_code\": \"ABC123\", \"player_id\": "
                    + "\"00000000-0000-0000-0000-00000000000a\", "
                    + "\"game_name\": \"my-game\", \"max_players\": 8, "
                    + "\"supports_authority\": true, \"current_players\": "
                    + "[{\"id\": \"00000000-0000-0000-0000-00000000000a\", "
                    + "\"name\": \"alice\", \"is_authority\": true, "
                    + "\"is_ready\": false, \"epoch\": 1, \"seq\": 0}], "
                    + "\"is_authority\": true, \"lobby_state\": \"waiting\", "
                    + "\"ready_players\": [], \"relay_type\": \"matchbox\", "
                    + "\"current_spectators\": [], "
                    + "\"reconnection_token\": \"tok-123\"}}"
            );
            Assert.That(client.Poll(), Is.EqualTo(1));

            PollEvent pollEvent = Single(client);
            Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.RoomJoined));
            Assert.That(pollEvent.Membership.RoomCode, Is.EqualTo("ABC123"));
        }

        [Test]
        public async Task FailureFramesCarryReasonAndErrorCode()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndAuthenticate(client, transport);

            EnqueueWire(
                transport,
                @"{""type"":""RoomJoinFailed"",""data"":{""reason"":""Room is full"",""error_code"":""ROOM_FULL""}}"
            );
            EnqueueGolden(
                transport,
                "Error",
                "AuthenticationError",
                "ReconnectionFailed",
                "SpectatorJoinFailed"
            );
            Assert.That(client.Poll(), Is.EqualTo(5));

            List<PollEvent> events = DrainAll(client);
            Assert.That(events, Has.Count.EqualTo(5));
            Assert.That(events[0].Kind, Is.EqualTo(PollEventKind.RoomJoinFailed));
            Assert.That(events[0].Failure.Reason, Is.EqualTo("Room is full"));
            Assert.That(events[0].Failure.ErrorCode, Is.EqualTo("ROOM_FULL"));

            Assert.That(events[1].Kind, Is.EqualTo(PollEventKind.ServerError));
            Assert.That(events[1].Failure.Reason, Is.EqualTo("Room is full"));
            Assert.That(events[1].Failure.ErrorCode, Is.EqualTo("ROOM_FULL"));

            Assert.That(events[2].Kind, Is.EqualTo(PollEventKind.ServerError));
            Assert.That(
                events[2].Failure.Reason,
                Is.EqualTo("Invalid app_id"),
                "the error alias maps to Reason"
            );
            Assert.That(events[2].Failure.ErrorCode, Is.EqualTo("INVALID_APP_ID"));

            Assert.That(events[3].Kind, Is.EqualTo(PollEventKind.ReconnectionFailed));
            Assert.That(events[3].Failure.Reason, Is.EqualTo("Invalid reconnection token"));
            Assert.That(events[3].Failure.ErrorCode, Is.EqualTo("RECONNECTION_TOKEN_INVALID"));

            Assert.That(events[4].Kind, Is.EqualTo(PollEventKind.SpectatorJoinFailed));
            Assert.That(events[4].Failure.Reason, Is.EqualTo("Room not found"));
            Assert.That(events[4].Failure.ErrorCode, Is.EqualTo("ROOM_NOT_FOUND"));
        }

        [Test]
        public async Task MalformedSessionCriticalFrameIsAProtocolViolation()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndSettle(client);

            EnqueueWire(
                transport,
                @"{""type"":""RoomJoined"",""data"":{""room_id"":""11111111-1111-1111-1111-111111111111"",""room_code"":""ABC123"",""player_id"":""not-a-uuid""}}"
            );
            Assert.That(client.Poll(), Is.EqualTo(1));

            PollEvent pollEvent = Single(client);
            Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.ProtocolViolation));
            Assert.That(pollEvent.Violation, Is.EqualTo(MessageKind.RoomJoined));
            Assert.That(
                client.Phase,
                Is.EqualTo(ConnectionPhase.TransportReady),
                "fail-closed: no membership applied"
            );
            Assert.That(client.Membership.IsPresent, Is.False);
        }

        [Test]
        public async Task MalformedAuthorityChangedIsAViolationAndTracksNothing()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndSettle(client);
            EnqueueGolden(transport, "Authenticated");
            EnqueueGolden(transport, "RoomJoined");
            Assert.That(client.Poll(), Is.EqualTo(2));
            DrainAll(client);
            Assert.That(client.Snapshot.IsAuthority, Is.True);

            // A wrong-typed authority_player is a violation, not a seat change.
            EnqueueWire(
                transport,
                @"{""type"":""AuthorityChanged"",""data"":{""authority_player"":7,""you_are_authority"":false}}"
            );
            Assert.That(client.Poll(), Is.EqualTo(1));

            PollEvent pollEvent = Single(client);
            Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.ProtocolViolation));
            Assert.That(pollEvent.Violation, Is.EqualTo(MessageKind.AuthorityChanged));
            Assert.That(
                client.Snapshot.IsAuthority,
                Is.True,
                "fail-closed: the tracked seat is untouched by a malformed broadcast"
            );
        }

        [Test]
        public async Task MalformedGameplayPayloadIsAProtocolViolation()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndSettle(client);

            EnqueueWire(
                transport,
                @"{""type"":""LobbyStateChanged"",""data"":{""lobby_state"":""lobby"",""ready_players"":[],""all_ready"":""yes""}}"
            );
            Assert.That(client.Poll(), Is.EqualTo(1));

            PollEvent pollEvent = Single(client);
            Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.ProtocolViolation));
            Assert.That(pollEvent.Violation, Is.EqualTo(MessageKind.LobbyStateChanged));
        }

        [Test]
        public async Task BinaryAndOversizedFramesAreProtocolViolations()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndSettle(client);

            transport.Enqueue(new byte[] { 0xde, 0xad }, isText: false);
            transport.Enqueue(Encoding.UTF8.GetBytes(new string(' ', 64 * 1024 + 1)), isText: true);
            Assert.That(client.Poll(), Is.EqualTo(2));

            List<PollEvent> events = DrainAll(client);
            Assert.That(events, Has.Count.EqualTo(2));
            foreach (PollEvent pollEvent in events)
            {
                Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.ProtocolViolation));
                Assert.That(pollEvent.Violation, Is.EqualTo(default(MessageKind)));
            }
        }

        [Test]
        public async Task UnknownTypeAndMalformedFramesSurfaceForwardCompatibleEvents()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndSettle(client);

            EnqueueWire(transport, @"{""type"":""Holospace"",""data"":{}}");
            EnqueueWire(transport, "{nope");
            Assert.That(client.Poll(), Is.EqualTo(2));

            List<PollEvent> events = DrainAll(client);
            Assert.That(events, Has.Count.EqualTo(2));
            Assert.That(events[0].Kind, Is.EqualTo(PollEventKind.UnknownMessage));
            Assert.That(events[0].TypeText, Is.EqualTo("Holospace"));

            Assert.That(events[1].Kind, Is.EqualTo(PollEventKind.DecodeFailed));
            Assert.That(events[1].Error, Is.Not.EqualTo(default(DecodeError)));
            Assert.That(events[1].ErrorOffset, Is.GreaterThan(0));
        }

        [Test]
        public async Task PongFramesRefreshLivenessWithoutEvents()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) = BuildTimed(
                new PollingClientOptions(heartbeatIntervalMilliseconds: 1_000)
            );
            await ConnectAndSettle(client);

            EnqueueGolden(transport, "Pong");
            Assert.That(client.Poll(), Is.EqualTo(1));
            Assert.That(DrainAll(client), Has.Count.EqualTo(0), "Pong has no event surface");
            Assert.That(client.Phase, Is.EqualTo(ConnectionPhase.TransportReady));
        }

        [Test]
        public async Task HeartbeatPingsOnTheCadence()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock clock) =
                BuildTimed();
            await ConnectAndSettle(client);

            clock.Advance(29_999);
            Assert.That(client.Poll(), Is.EqualTo(0));
            Assert.That(CountPings(transport), Is.EqualTo(0), "no ping before the cadence elapses");

            clock.Advance(1);
            Assert.That(client.Poll(), Is.EqualTo(0));
            Assert.That(CountPings(transport), Is.EqualTo(1), "one ping at 30 s");

            EnqueueGolden(transport, "Pong");
            Assert.That(client.Poll(), Is.EqualTo(1), "pong refreshes liveness");

            clock.Advance(29_999);
            Assert.That(client.Poll(), Is.EqualTo(0));
            Assert.That(
                CountPings(transport),
                Is.EqualTo(1),
                "cadence runs from the last ping, not traffic"
            );

            clock.Advance(1);
            Assert.That(client.Poll(), Is.EqualTo(0));
            Assert.That(CountPings(transport), Is.EqualTo(2), "second ping at 60 s");
        }

        [Test]
        public async Task HeartbeatSilenceBeyondTimeoutTearsDownTerminal()
        {
            (SignalFishPollingClient client, FakeTransport _, VirtualClock clock) = BuildTimed();
            await ConnectAndSettle(client);

            clock.Advance(59_999);
            Assert.That(client.Poll(), Is.EqualTo(0));
            Assert.That(client.Phase, Is.EqualTo(ConnectionPhase.TransportReady));

            clock.Advance(1);
            Assert.That(client.Poll(), Is.EqualTo(0));
            Assert.That(client.Phase, Is.EqualTo(ConnectionPhase.Terminal));

            PollEvent pollEvent = Single(client);
            Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.Disconnected));
            Assert.That(pollEvent.Close.Code, Is.EqualTo(1006));

            Assert.That(client.Poll(), Is.EqualTo(0));
            Assert.That(client.PendingEventCount, Is.EqualTo(0), "terminal polls are inert");
        }

        [Test]
        public async Task CloseFrameTearsDownOnceWithTheWireCode()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndSettle(client);

            transport.Abort(4003);
            Assert.That(client.Poll(), Is.GreaterThanOrEqualTo(1));

            Assert.That(client.Phase, Is.EqualTo(ConnectionPhase.Terminal));
            PollEvent pollEvent = Single(client);
            Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.Disconnected));
            Assert.That(pollEvent.Close.Code, Is.EqualTo(4003));
            Assert.That(pollEvent.Close.Kind, Is.EqualTo(TransportCloseKind.ActivityTimeout));

            Assert.That(client.Poll(), Is.EqualTo(0));
            Assert.That(
                client.PendingEventCount,
                Is.EqualTo(0),
                "disconnected is delivered exactly once"
            );
        }

        [Test]
        public async Task FaultedReceiveTearsDownWithTheCloseCode()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndSettle(client);

            transport.FailPendingReceive(4002);
            Assert.That(client.Poll(), Is.EqualTo(0));

            Assert.That(client.Phase, Is.EqualTo(ConnectionPhase.Terminal));
            PollEvent pollEvent = Single(client);
            Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.Disconnected));
            Assert.That(pollEvent.Close.Kind, Is.EqualTo(TransportCloseKind.SlowConsumer));
        }

        [Test]
        public async Task FrameBudgetStopsPollAndNextPollResumes()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) = BuildTimed(
                new PollingClientOptions(maxFramesPerPoll: 8)
            );
            await ConnectAndSettle(client);

            for (int i = 0; i < 10; i++)
            {
                EnqueueGolden(transport, "Pong");
            }

            Assert.That(client.Poll(), Is.EqualTo(8), "first poll stops at the budget");
            Assert.That(client.Poll(), Is.EqualTo(2), "remaining frames wait in the transport");
            Assert.That(client.Phase, Is.EqualTo(ConnectionPhase.TransportReady));
        }

        [Test]
        public async Task FullRingBackpressuresWithoutFrameLoss()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) = BuildTimed(
                new PollingClientOptions(maxFramesPerPoll: 8, eventCapacity: 4)
            );
            await ConnectAndSettle(client);

            for (int i = 0; i < 5; i++)
            {
                EnqueueGolden(transport, "LobbyStateChanged");
            }

            /*
                Capacity 4 reserves two slots — the terminal event plus the
                margin a two-event frame (a delivery violation plus its
                payload) consumes — so at most 2 regular events queue
                before backpressure.
            */
            Assert.That(client.Poll(), Is.EqualTo(2), "stops when the regular capacity fills");
            Assert.That(client.PendingEventCount, Is.EqualTo(2));

            Assert.That(DrainAll(client), Has.Count.EqualTo(2));
            Assert.That(
                client.Poll(),
                Is.EqualTo(2),
                "backpressured frames are consumed next poll"
            );
            Assert.That(DrainAll(client), Has.Count.EqualTo(2));
            Assert.That(client.Poll(), Is.EqualTo(1));
            Assert.That(DrainAll(client), Has.Count.EqualTo(1));
        }

        [Test]
        public async Task IdlePollAllocatesNothing()
        {
            (SignalFishPollingClient client, FakeTransport _, VirtualClock _) = BuildTimed();
            await ConnectAndSettle(client);

            long minDelta = long.MaxValue;
            for (int pass = 0; pass < 4; pass++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int iteration = 0; iteration < 100; iteration++)
                {
                    client.Poll();
                    DrainToNothing(client);
                }

                long after = GC.GetAllocatedBytesForCurrentThread();
                minDelta = Math.Min(minDelta, after - before);
            }

            Assert.That(
                minDelta,
                Is.EqualTo(0),
                "Idle polls (no inbound traffic, no heartbeat due) must not allocate."
            );
        }

        [Test]
        public async Task TeardownOnFullRingStillDeliversDisconnected()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock clock) =
                BuildTimed(new PollingClientOptions(eventCapacity: 4));
            await ConnectAndAuthenticate(client, transport);

            /*
                Two slots of capacity 4 are reserved — the terminal event
                plus the margin a two-event frame consumes — so the regular
                cap is 2: the third frame backpressures, and the teardown's
                Disconnected still fits.
            */
            EnqueueGolden(transport, "LobbyStateChanged", "LobbyStateChanged", "LobbyStateChanged");
            Assert.That(client.Poll(), Is.EqualTo(2), "reserved slot stops frame consumption");
            Assert.That(client.PendingEventCount, Is.EqualTo(2));

            clock.Advance(60_000);
            Assert.That(client.Poll(), Is.EqualTo(0));

            List<PollEvent> events = DrainAll(client);
            Assert.That(events, Has.Count.EqualTo(3));
            Assert.That(events[2].Kind, Is.EqualTo(PollEventKind.Disconnected));
            Assert.That(events[2].Close.Code, Is.EqualTo(1006));
        }

        [Test]
        public async Task PingSendFailureFoldsIntoTheNextPoll()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock clock) =
                BuildTimed(new PollingClientOptions(heartbeatIntervalMilliseconds: 1_000));
            await ConnectAndAuthenticate(client, transport);

            /*
                EnqueueClose marks the fake closed without resolving the
                pending receive, so no close frame arrives; the ping send
                then throws synchronously (FakeTransport throws before
                recording) and the failure folds into the next poll.
            */
            transport.EnqueueClose(4000);
            clock.Advance(1_000);
            Assert.That(client.Poll(), Is.EqualTo(0));
            Assert.That(CountPings(transport), Is.EqualTo(0));

            Assert.That(client.Poll(), Is.EqualTo(0));
            Assert.That(client.Phase, Is.EqualTo(ConnectionPhase.Terminal));
            PollEvent pollEvent = Single(client);
            Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.Disconnected));
            Assert.That(pollEvent.Close.Code, Is.EqualTo(1006));
        }

        [Test]
        public async Task DisposeAsyncCompletesWhenTheTransportDisposalCompletes()
        {
            SlowDisposeTransport transport = new SlowDisposeTransport();
            SignalFishPollingClient client = new SignalFishPollingClient(
                transport,
                new VirtualClock()
            );
            await ConnectAndSettle(client);

            ValueTask dispose = client.DisposeAsync();
            Assert.That(client.Phase, Is.EqualTo(ConnectionPhase.Terminal));
            Assert.That(dispose.IsCompleted, Is.False, "the transport is still closing");
            ValueTask again = client.DisposeAsync();
            Assert.That(again.IsCompleted, Is.False, "a second dispose waits for the same close");

            transport.Disposal.SetResult(true);
            await dispose;
            await again;
            Assert.That(transport.DisposeCount, Is.EqualTo(1));
            Assert.That(Single(client).Kind, Is.EqualTo(PollEventKind.Disconnected));
        }

        [Test]
        public async Task DisposeTearsDownIdempotently()
        {
            (SignalFishPollingClient client, FakeTransport transport, VirtualClock _) =
                BuildTimed();
            await ConnectAndSettle(client);

            await client.DisposeAsync();
            Assert.That(client.Phase, Is.EqualTo(ConnectionPhase.Terminal));
            Assert.That(Single(client).Kind, Is.EqualTo(PollEventKind.Disconnected));

            await client.DisposeAsync();
            Assert.That(client.Poll(), Is.EqualTo(0));
            Assert.That(client.PendingEventCount, Is.EqualTo(0));
            Assert.That(transport.IsConnected, Is.False);
        }

        /// <summary>
        /// Drains without allocating: no list, and the ref-struct walk is
        /// contained in a non-async method.
        /// </summary>
        private static void DrainToNothing(SignalFishPollingClient client)
        {
            foreach (PollEvent pollEvent in client.DrainEvents())
            {
                throw new InvalidOperationException("An idle wire must not produce events.");
            }
        }

        private static (
            SignalFishPollingClient Client,
            FakeTransport Transport,
            VirtualClock Clock
        ) BuildTimed(PollingClientOptions? options = null)
        {
            FakeTransport transport = new FakeTransport();
            VirtualClock clock = new VirtualClock();
            SignalFishPollingClient client = new SignalFishPollingClient(transport, clock, options);
            return (client, transport, clock);
        }

        private static Uri Endpoint()
        {
            return new Uri("ws://localhost:8080/v2/client");
        }

        /// <summary>Connects and consumes the transport-ready event.</summary>
        private static async Task ConnectAndSettle(SignalFishPollingClient client)
        {
            await client.ConnectAsync(Endpoint());
            DrainAll(client);
        }

        /// <summary>Connects, then completes the golden handshake so membership facts can apply.</summary>
        private static async Task ConnectAndAuthenticate(
            SignalFishPollingClient client,
            FakeTransport transport
        )
        {
            await ConnectAndSettle(client);
            EnqueueGolden(transport, "Authenticated");
            Assert.That(client.Poll(), Is.EqualTo(1));
            DrainAll(client);
            Assert.That(client.Phase, Is.EqualTo(ConnectionPhase.Authenticated));
        }

        private static void EnqueueGolden(FakeTransport transport, params string[] wireTypes)
        {
            foreach (string wireType in wireTypes)
            {
                EnqueueWire(
                    transport,
                    GoldenFixtures.ReadFirstLineOfType("v2-server-messages.jsonl", wireType)
                );
            }
        }

        /// <summary>
        /// Feeds the golden v3 ProtocolInfo so the machine negotiates v3 —
        /// the live wire order is Authenticated, ProtocolInfo, then any
        /// room frame.
        /// </summary>
        private static void NegotiateV3(SignalFishPollingClient client, FakeTransport transport)
        {
            EnqueueWire(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v3-server-messages.jsonl", "ProtocolInfo")
            );
            Assert.That(client.Poll(), Is.EqualTo(1));
            DrainAll(client);
        }

        private static void EnqueueWire(FakeTransport transport, string wire)
        {
            transport.Enqueue(Encoding.UTF8.GetBytes(wire), isText: true);
        }

        /// <summary>
        /// The golden v3 Signal payload (an SDP offer) verbatim: targeting
        /// the golden plan peer (...b) at the golden plan generation (...c),
        /// so the sent frame must equal the golden v3 client line.
        /// </summary>
        private static SignalMessage GoldenSignalMessage()
        {
            return new SignalMessage(
                "00000000-0000-0000-0000-00000000000b",
                PlanGeneration,
                Encoding.UTF8.GetBytes("{\"Offer\": \"v=0\\r\\no=- 0 0 IN IP4 0.0.0.0\\r\\n...\"}")
            );
        }

        /// <summary>The golden v3 client line of a wire type that contains a marker.</summary>
        private static string GoldenClientLine(string wireType, string marker)
        {
            string prefix = "{\"type\": \"" + wireType + "\"";
            foreach (
                string line in File.ReadAllLines(
                    Path.Combine(GoldenFixtures.GoldenDirectory, "v3-client-messages.jsonl")
                )
            )
            {
                if (
                    line.StartsWith(prefix, StringComparison.Ordinal)
                    && line.Contains(marker, StringComparison.Ordinal)
                )
                {
                    return line;
                }
            }

            Assert.Fail("no golden " + wireType + " line contains " + marker);
            return string.Empty;
        }

        private static int CountSentType(IReadOnlyList<string> lines, string wireType)
        {
            string prefix = "{\"type\": \"" + wireType + "\"";
            int count = 0;
            foreach (string sent in lines)
            {
                if (sent.StartsWith(prefix, StringComparison.Ordinal))
                {
                    count++;
                }
            }

            return count;
        }

        /// <summary>
        /// Drives the golden handshake, the v3 negotiation, and the golden
        /// v3 join so the machine holds a confirmed player membership on
        /// the negotiated-v3 wire.
        /// </summary>
        private static async Task JoinV3Room(
            SignalFishPollingClient client,
            FakeTransport transport
        )
        {
            await ConnectAndAuthenticate(client, transport);
            NegotiateV3(client, transport);
            EnqueueWire(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v3-server-messages.jsonl", "RoomJoined")
            );
            Assert.That(client.Poll(), Is.EqualTo(1));
            DrainAll(client);
            Assert.That(client.Phase, Is.EqualTo(ConnectionPhase.InRoom));
        }

        private static List<PollEvent> DrainAll(SignalFishPollingClient client)
        {
            List<PollEvent> events = new List<PollEvent>();
            foreach (PollEvent pollEvent in client.DrainEvents())
            {
                events.Add(pollEvent);
            }

            return events;
        }

        private static PollEvent Single(SignalFishPollingClient client)
        {
            List<PollEvent> events = DrainAll(client);
            Assert.That(events, Has.Count.EqualTo(1), "exactly one event expected");
            return events[0];
        }

        private static int CountPings(FakeTransport transport)
        {
            int pings = 0;
            foreach (string sent in transport.SentText)
            {
                if (sent == @"{""type"": ""Ping""}")
                {
                    pings++;
                }
            }

            return pings;
        }
    }
}
