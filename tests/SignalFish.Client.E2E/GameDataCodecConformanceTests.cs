namespace SignalFish.Client.E2E
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Linq;
    using System.Text;
    using System.Threading.Tasks;
    using NUnit.Framework;
    using SignalFish.Client.Async;
    using SignalFish.Client.Core;
    using SignalFish.Client.Polling;
    using SignalFish.Client.Protocol;

    /// <summary>
    /// Compact game-data frames (#173, signal-fish-server#2049) and
    /// game-data codecs (#174, signal-fish-server#2057) against a live
    /// server that turns on <c>protocol.enable_compact_game_data</c> and
    /// <c>protocol.enable_game_data_codecs</c> (0.16.3 or later). The
    /// fixture runs only when <c>SIGNALFISH_E2E_GAME_DATA_CODECS=1</c>
    /// (<c>scripts/run-e2e.ps1 -GameDataCodecs</c>). Then a missing echo
    /// fails the scenario, so a server with the switches off cannot pass
    /// as green. Every client negotiates MessagePack: codecs need the
    /// same game-data format on every member.
    /// </summary>
    [TestFixture]
    [Parallelizable(ParallelScope.All)]
    public class GameDataCodecConformanceTests
    {
        private const string Format = "message_pack";

        private const int SnapshotBytes = 660;

        /// <summary>The wire id of the <c>zstd_stream</c> codec.</summary>
        private const int ZstdStreamCodecId = 1;

        private const int InputBytes = 60;

        private static readonly string[] CompactRequest =
        {
            SignalFishClientInfo.CompactGameDataCapability,
        };

        [OneTimeSetUp]
        public void RequireCodecServer()
        {
            if (!E2EEnvironment.IsConfigured || !E2EEnvironment.GameDataCodecsEnabled)
            {
                Assert.Ignore(
                    "SIGNALFISH_E2E_URL or SIGNALFISH_E2E_GAME_DATA_CODECS=1 is not set; the "
                        + "codec scenarios need a server with compact frames and codecs on "
                        + "(scripts/run-e2e.ps1 -GameDataCodecs)."
                );
            }
        }

        /// <summary>
        /// Compact frames without codecs, in a room of two compact clients
        /// and one plain v3 MessagePack client: binary data in every class
        /// and text data reach both kinds of recipient with the exact
        /// payload, and a compact recipient keeps the class and key. A
        /// plain recipient gets classified binary data as reliable (its
        /// frame has no class field).
        /// </summary>
        [Test]
        public async Task CompactFramesCarryEveryClassBetweenCompactAndPlainClients()
        {
            (SignalFishPollingClient alice, _) = await ConnectPollingAsync(compact: true, false);
            (SignalFishPollingClient bob, _) = await ConnectPollingAsync(compact: true, false);
            (SignalFishPollingClient carol, _) = await ConnectPollingAsync(compact: false, false);
            try
            {
                AssertNegotiated(alice, compact: true, GameDataCodecSet.Empty);
                AssertNegotiated(bob, compact: true, GameDataCodecSet.Empty);
                AssertNegotiated(carol, compact: false, GameDataCodecSet.Empty);

                string gameName = E2EHarness.GameName();
                RoomMembership aliceSeat = await E2EHarness.JoinRoomAsync(alice, gameName, "alice");
                RoomMembership bobSeat = await E2EHarness.JoinRoomAsync(
                    bob,
                    gameName,
                    "bob",
                    aliceSeat.RoomCode
                );
                RoomMembership carolSeat = await E2EHarness.JoinRoomAsync(
                    carol,
                    gameName,
                    "carol",
                    aliceSeat.RoomCode
                );
                await E2EHarness.WaitForEventsAsync(
                    alice,
                    e => e.Kind == PollEventKind.PlayerJoined,
                    2
                );
                await E2EHarness.WaitForEventAsync(bob, e => e.Kind == PollEventKind.PlayerJoined);

                byte[] reliable = Snapshot(1);
                byte[] latest = Input(2);
                byte[] volatileInput = Input(3);
                const string Json = @"{""n"": 4}";
                Assert.That(alice.SendBinaryGameData(reliable).Accepted, Is.True);
                Assert.That(
                    alice.SendBinaryGameData(latest, GameDataClass.Latest, key: 7).Accepted,
                    Is.True
                );
                Assert.That(
                    alice.SendBinaryGameData(volatileInput, GameDataClass.Volatile).Accepted,
                    Is.True
                );
                Assert.That(E2EHarness.SendRelayPayload(alice, Json).Accepted, Is.True);

                List<IncomingGameData> atBob = await ReceiveGameDataAsync(bob, 4);
                Assert.That(atBob.Select(d => d.FromPlayer), Is.All.EqualTo(aliceSeat.PlayerId));
                AssertStamped(atBob);
                IncomingGameData bobReliable = OnlyPayload(atBob, reliable);
                Assert.That(bobReliable.Class, Is.EqualTo(GameDataClass.Reliable));
                IncomingGameData bobLatest = OnlyPayload(atBob, latest);
                Assert.That(bobLatest.Class, Is.EqualTo(GameDataClass.Latest));
                Assert.That(bobLatest.Key, Is.EqualTo(7u));
                IncomingGameData bobVolatile = OnlyPayload(atBob, volatileInput);
                Assert.That(bobVolatile.Class, Is.EqualTo(GameDataClass.Volatile));
                Assert.That(
                    atBob.Count(d => IsJsonPayload(d, Json)),
                    Is.EqualTo(1),
                    "the text payload must reach the compact recipient as JSON"
                );

                List<IncomingGameData> atCarol = await ReceiveGameDataAsync(carol, 4);
                Assert.That(atCarol.Select(d => d.FromPlayer), Is.All.EqualTo(aliceSeat.PlayerId));
                AssertStamped(atCarol);
                foreach (byte[] binary in new[] { reliable, latest, volatileInput })
                {
                    Assert.That(
                        OnlyPayload(atCarol, binary).Class,
                        Is.EqualTo(GameDataClass.Reliable),
                        "a binary-map recipient gets classified binary data as reliable"
                    );
                }

                Assert.That(atCarol.Count(d => IsJsonPayload(d, Json)), Is.EqualTo(1));

                // The other way: a plain sender and a compact latest sender reach compact recipients.
                byte[] fromCarol = Snapshot(5);
                byte[] fromBob = Input(6);
                Assert.That(carol.SendBinaryGameData(fromCarol).Accepted, Is.True);
                Assert.That(
                    bob.SendBinaryGameData(fromBob, GameDataClass.Latest, key: 9).Accepted,
                    Is.True
                );
                List<IncomingGameData> atAlice = await ReceiveGameDataAsync(alice, 2);
                IncomingGameData aliceFromCarol = OnlyPayload(atAlice, fromCarol);
                Assert.That(aliceFromCarol.FromPlayer, Is.EqualTo(carolSeat.PlayerId));
                Assert.That(aliceFromCarol.Class, Is.EqualTo(GameDataClass.Reliable));
                IncomingGameData aliceFromBob = OnlyPayload(atAlice, fromBob);
                Assert.That(aliceFromBob.FromPlayer, Is.EqualTo(bobSeat.PlayerId));
                Assert.That(aliceFromBob.Class, Is.EqualTo(GameDataClass.Latest));
                Assert.That(aliceFromBob.Key, Is.EqualTo(9u));

                List<IncomingGameData> bobFromCarol = await ReceiveGameDataAsync(bob, 1);
                Assert.That(bobFromCarol[0].FromPlayer, Is.EqualTo(carolSeat.PlayerId));
                Assert.That(bobFromCarol[0].Payload.ToArray(), Is.EqualTo(fromCarol));

                Assert.That(alice.Snapshot.Quarantined, Is.False);
                Assert.That(bob.Snapshot.Quarantined, Is.False);
            }
            finally
            {
                await DisposeAllAsync(alice, bob, carol);
            }
        }

        /// <summary>
        /// Codecs between two codec clients: both negotiate zstd and
        /// zstd_stream, reliable snapshots arrive in order with exact
        /// payloads and continuous <c>seq</c> both ways, a latest frame
        /// keeps its key, and the sender puts less than half of the
        /// payload bytes on the wire.
        /// </summary>
        [Test]
        public async Task CodecsCompressGameDataBetweenCodecClients()
        {
            (SignalFishPollingClient alice, CountingTransport aliceWire) =
                await ConnectPollingAsync(compact: true, codecs: true);
            (SignalFishPollingClient bob, CountingTransport bobWire) = await ConnectPollingAsync(
                compact: true,
                codecs: true
            );
            try
            {
                AssertNegotiated(alice, compact: true, GameDataCodecSet.All);
                AssertNegotiated(bob, compact: true, GameDataCodecSet.All);
                (_, RoomMembership aliceSeat, RoomMembership bobSeat) = await JoinPairAsync(
                    alice,
                    bob
                );

                List<byte[]> fromAlice = Snapshots(0, 100);
                long aliceBytes = SendAll(alice, aliceWire, fromAlice);
                List<IncomingGameData> atBob = await ReceiveGameDataAsync(bob, fromAlice.Count);
                AssertInOrder(atBob, aliceSeat.PlayerId, fromAlice);
                AssertCompressed(aliceBytes, fromAlice);

                List<byte[]> fromBob = Snapshots(1000, 100);
                long bobBytes = SendAll(bob, bobWire, fromBob);
                List<IncomingGameData> atAlice = await ReceiveGameDataAsync(alice, fromBob.Count);
                AssertInOrder(atAlice, bobSeat.PlayerId, fromBob);
                AssertCompressed(bobBytes, fromBob);

                byte[] latest = Snapshot(5000);
                Assert.That(
                    alice.SendBinaryGameData(latest, GameDataClass.Latest, key: 3).Accepted,
                    Is.True
                );
                List<IncomingGameData> latestAtBob = await ReceiveGameDataAsync(bob, 1);
                Assert.That(latestAtBob[0].Class, Is.EqualTo(GameDataClass.Latest));
                Assert.That(latestAtBob[0].Key, Is.EqualTo(3u));
                Assert.That(latestAtBob[0].Payload.ToArray(), Is.EqualTo(latest));
            }
            finally
            {
                await DisposeAllAsync(alice, bob);
            }
        }

        /// <summary>
        /// The codec choice follows the room: while a compact member
        /// without codecs is present, a codec sender sends plain frames
        /// that every member decodes. After that member leaves, the
        /// sender resets its stream and compresses again.
        /// </summary>
        [Test]
        public async Task CodecsWaitForEveryMemberToDecodeThem()
        {
            (SignalFishPollingClient alice, CountingTransport aliceWire) =
                await ConnectPollingAsync(compact: true, codecs: true);
            (SignalFishPollingClient bob, _) = await ConnectPollingAsync(compact: true, true);
            (SignalFishPollingClient dave, _) = await ConnectPollingAsync(compact: true, false);
            try
            {
                AssertNegotiated(dave, compact: true, GameDataCodecSet.Empty);
                (string gameName, RoomMembership aliceSeat, _) = await JoinPairAsync(alice, bob);
                await E2EHarness.JoinRoomAsync(dave, gameName, "dave", aliceSeat.RoomCode);
                await E2EHarness.WaitForEventAsync(alice, e =>
                    e.Kind == PollEventKind.PlayerJoined
                );

                List<byte[]> mixed = Snapshots(0, 20);
                long plainBytes = SendAll(alice, aliceWire, mixed);
                AssertInOrder(await ReceiveGameDataAsync(bob, 20), aliceSeat.PlayerId, mixed);
                AssertInOrder(await ReceiveGameDataAsync(dave, 20), aliceSeat.PlayerId, mixed);
                Assert.That(
                    plainBytes,
                    Is.GreaterThanOrEqualTo(TotalBytes(mixed)),
                    "a member without codecs must get plain frames"
                );

                CommandSend leave = dave.SendLeaveRoom();
                Assert.That(leave.Accepted, Is.True);
                await E2EHarness.WaitForEventAsync(dave, e => e.Kind == PollEventKind.RoomLeft);
                await E2EHarness.WaitForEventAsync(alice, e => e.Kind == PollEventKind.PlayerLeft);

                List<byte[]> codecOnly = Snapshots(100, 20);
                long codecBytes = SendAll(alice, aliceWire, codecOnly);
                AssertInOrder(await ReceiveGameDataAsync(bob, 20), aliceSeat.PlayerId, codecOnly);
                AssertCompressed(codecBytes, codecOnly);
            }
            finally
            {
                await DisposeAllAsync(alice, bob, dave);
            }
        }

        /// <summary>
        /// A codec client that joins a room whose sender already holds a
        /// <c>zstd_stream</c> decodes every frame from its first one: the
        /// sender resets its stream on <c>PlayerJoined</c>, and the old
        /// member keeps decoding across the reset.
        /// </summary>
        [Test]
        public async Task LateJoinerDecodesTheStreamFromItsFirstFrame()
        {
            (SignalFishPollingClient alice, CountingTransport aliceWire) =
                await ConnectPollingAsync(compact: true, codecs: true);
            (SignalFishPollingClient bob, _) = await ConnectPollingAsync(compact: true, true);
            (SignalFishPollingClient carol, _) = await ConnectPollingAsync(compact: true, true);
            try
            {
                (string gameName, RoomMembership aliceSeat, _) = await JoinPairAsync(alice, bob);
                aliceWire.TakeBroadcastCodecs();
                List<byte[]> before = Snapshots(0, 20);
                SendAll(alice, aliceWire, before);
                AssertInOrder(await ReceiveGameDataAsync(bob, 20), aliceSeat.PlayerId, before);
                AssertOneStream(aliceWire.TakeBroadcastCodecs(), before.Count, "before the join");

                await E2EHarness.JoinRoomAsync(carol, gameName, "carol", aliceSeat.RoomCode);
                await E2EHarness.WaitForEventAsync(alice, e =>
                    e.Kind == PollEventKind.PlayerJoined
                );

                List<byte[]> after = Snapshots(100, 20);
                long afterBytes = SendAll(alice, aliceWire, after);
                AssertInOrder(await ReceiveGameDataAsync(carol, 20), aliceSeat.PlayerId, after);
                AssertInOrder(await ReceiveGameDataAsync(bob, 20), aliceSeat.PlayerId, after);
                AssertCompressed(afterBytes, after);
                // The PlayerJoined reset starts a new stream that carol can decode.
                AssertOneStream(aliceWire.TakeBroadcastCodecs(), after.Count, "after the join");
            }
            finally
            {
                await DisposeAllAsync(alice, bob, carol);
            }
        }

        /// <summary>
        /// Per-tick batching on a codec connection: five held inputs leave
        /// as one frame at the flush, and the receiver gets the five
        /// messages in order, each with the frame's sender and
        /// <c>seq</c>.
        /// </summary>
        [Test]
        public async Task BatchedInputsArriveInOrderFromOneFrame()
        {
            (SignalFishPollingClient alice, CountingTransport aliceWire) =
                await ConnectPollingAsync(compact: true, codecs: true, GameDataBatching.PerTick);
            (SignalFishPollingClient bob, _) = await ConnectPollingAsync(compact: true, true);
            try
            {
                (_, RoomMembership aliceSeat, _) = await JoinPairAsync(alice, bob);
                List<byte[]> inputs = Enumerable.Range(0, 5).Select(Input).ToList();
                long framesBefore = aliceWire.BinaryFramesSent;
                foreach (byte[] input in inputs)
                {
                    Assert.That(alice.SendBinaryGameData(input).Accepted, Is.True);
                }

                Assert.That(aliceWire.BinaryFramesSent, Is.EqualTo(framesBefore));
                Assert.That(alice.FlushGameData().Accepted, Is.True);
                Assert.That(aliceWire.BinaryFramesSent - framesBefore, Is.EqualTo(1));

                List<IncomingGameData> atBob = await ReceiveGameDataAsync(bob, inputs.Count);
                Assert.That(atBob.Select(d => d.FromPlayer), Is.All.EqualTo(aliceSeat.PlayerId));
                Assert.That(atBob.Select(d => d.Payload.ToArray()), Is.EqualTo(inputs));
                Assert.That(atBob[0].Seq, Is.Not.Null);
                Assert.That(atBob.Select(d => d.Seq), Is.All.EqualTo(atBob[0].Seq));
            }
            finally
            {
                await DisposeAllAsync(alice, bob);
            }
        }

        /// <summary>
        /// The async client negotiates compact frames and codecs from its
        /// options, and a pair of async clients relays compressed snapshots
        /// in order both ways.
        /// </summary>
        [Test]
        public async Task AsyncClientsRelayCompressedSnapshotsBothWays()
        {
            (SignalFishClient alice, CountingTransport aliceWire) = await ConnectAsyncAsync();
            (SignalFishClient bob, CountingTransport bobWire) = await ConnectAsyncAsync();
            try
            {
                Assert.That(alice.Snapshot.CompactGameData, Is.True);
                Assert.That(alice.Snapshot.GameDataCodecs, Is.EqualTo(GameDataCodecSet.All));
                Assert.That(bob.Snapshot.GameDataCodecs, Is.EqualTo(GameDataCodecSet.All));

                string gameName = E2EHarness.GameName();
                RoomMembership aliceSeat = await E2EHarness.JoinRoomAsync(alice, gameName, "alice");
                RoomMembership bobSeat = await E2EHarness.JoinRoomAsync(
                    bob,
                    gameName,
                    "bob",
                    aliceSeat.RoomCode
                );
                await E2EHarness.WaitForEventAsync(alice, e =>
                    e.Kind == PollEventKind.PlayerJoined
                );

                List<byte[]> fromAlice = Snapshots(0, 50);
                long aliceBytes = await SendAllAsync(alice, aliceWire, fromAlice);
                AssertInOrder(
                    await ReceiveGameDataAsync(bob, fromAlice.Count),
                    aliceSeat.PlayerId,
                    fromAlice
                );
                AssertCompressed(aliceBytes, fromAlice);

                List<byte[]> fromBob = Snapshots(1000, 50);
                long bobBytes = await SendAllAsync(bob, bobWire, fromBob);
                AssertInOrder(
                    await ReceiveGameDataAsync(alice, fromBob.Count),
                    bobSeat.PlayerId,
                    fromBob
                );
                AssertCompressed(bobBytes, fromBob);
            }
            finally
            {
                await alice.DisposeAsync();
                await bob.DisposeAsync();
            }
        }

        private static async Task<(
            SignalFishPollingClient Client,
            CountingTransport Wire
        )> ConnectPollingAsync(bool compact, bool codecs, GameDataBatching batching = default)
        {
            CountingTransport wire = new CountingTransport();
            PollingClientOptions options = new PollingClientOptions()
                .WithGameDataCodecs(codecs)
                .WithGameDataBatching(batching);
            SignalFishPollingClient client = new SignalFishPollingClient(
                wire,
                SystemClock.Instance,
                options
            );
            try
            {
                await client.ConnectAsync(E2EEnvironment.V3Endpoint());
                CommandSend send = client.SendAuthenticate(Handshake(compact));
                Assert.That(send.Accepted, Is.True, $"Authenticate refused: {send.Refusal}");
                await E2EHarness.WaitForEventAsync(client, e =>
                    e.Kind == PollEventKind.Authenticated
                );
                await E2EHarness.WaitForEventAsync(client, e =>
                    e.Kind == PollEventKind.ProtocolInfo
                );
                return (client, wire);
            }
            catch
            {
                await client.DisposeAsync();
                throw;
            }
        }

        private static async Task<(
            SignalFishClient Client,
            CountingTransport Wire
        )> ConnectAsyncAsync()
        {
            CountingTransport wire = new CountingTransport();
            SignalFishClient client = new SignalFishClient(
                wire,
                SystemClock.Instance,
                new SignalFishClientOptions(
                    appId: "e2e-dotnet-app",
                    protocolVersion: 3,
                    requestedCapabilities: CompactRequest,
                    gameDataFormat: Format
                )
            );
            try
            {
                await client.ConnectAsync(E2EEnvironment.V3Endpoint());
                CommandSend send = client.SendAuthenticate(Handshake(compact: true));
                Assert.That(send.Accepted, Is.True, $"Authenticate refused: {send.Refusal}");
                await E2EHarness.WaitForEventAsync(client, e =>
                    e.Kind == PollEventKind.Authenticated
                );
                await E2EHarness.WaitForEventAsync(client, e =>
                    e.Kind == PollEventKind.ProtocolInfo
                );
                return (client, wire);
            }
            catch
            {
                await client.DisposeAsync();
                throw;
            }
        }

        /// <summary>
        /// A compact client names v3 and lists the token. A plain client
        /// omits the version: the /v3/ws endpoint default is v3, and a
        /// handshake without a version gets no SDK-added compact request.
        /// </summary>
        private static AuthenticateMessage Handshake(bool compact)
        {
            return new AuthenticateMessage(
                appId: "e2e-dotnet-app",
                gameDataFormat: Format,
                protocolVersion: compact ? 3u : null,
                requestedCapabilities: compact ? CompactRequest : null
            );
        }

        /// <summary>
        /// Fails with the server's own words when a switch is off: the
        /// fixture runs only against a server that claims both.
        /// </summary>
        private static void AssertNegotiated(
            SignalFishPollingClient client,
            bool compact,
            GameDataCodecSet codecs
        )
        {
            Assert.That(client.Snapshot.NegotiatedProtocolVersion, Is.EqualTo(3u));
            Assert.That(
                client.Snapshot.CompactGameData,
                Is.EqualTo(compact),
                "compact_game_data echo (protocol.enable_compact_game_data)"
            );
            Assert.That(
                client.Snapshot.GameDataCodecs,
                Is.EqualTo(codecs),
                "game_data_codecs echo (protocol.enable_game_data_codecs)"
            );
        }

        /// <summary>
        /// Joins alice (creating the room) and then bob, and waits until
        /// alice has seen bob join: a codec sender picks its codec from the
        /// members it knows.
        /// </summary>
        private static async Task<(
            string GameName,
            RoomMembership Alice,
            RoomMembership Bob
        )> JoinPairAsync(SignalFishPollingClient alice, SignalFishPollingClient bob)
        {
            string gameName = E2EHarness.GameName();
            RoomMembership aliceSeat = await E2EHarness.JoinRoomAsync(alice, gameName, "alice");
            RoomMembership bobSeat = await E2EHarness.JoinRoomAsync(
                bob,
                gameName,
                "bob",
                aliceSeat.RoomCode
            );
            await E2EHarness.WaitForEventAsync(alice, e => e.Kind == PollEventKind.PlayerJoined);
            return (gameName, aliceSeat, bobSeat);
        }

        private static long SendAll(
            SignalFishPollingClient client,
            CountingTransport wire,
            List<byte[]> payloads
        )
        {
            long before = wire.BinaryBytesSent;
            foreach (byte[] payload in payloads)
            {
                CommandSend send = client.SendBinaryGameData(payload);
                Assert.That(send.Accepted, Is.True, $"SendBinaryGameData refused: {send.Refusal}");
            }

            return wire.BinaryBytesSent - before;
        }

        /// <summary>
        /// The async client sends from its own loop, so the count settles
        /// once the loop has written every queued frame.
        /// </summary>
        private static async Task<long> SendAllAsync(
            SignalFishClient client,
            CountingTransport wire,
            List<byte[]> payloads
        )
        {
            long before = wire.BinaryBytesSent;
            long framesBefore = wire.BinaryFramesSent;
            foreach (byte[] payload in payloads)
            {
                CommandSend send = client.SendBinaryGameData(payload);
                Assert.That(send.Accepted, Is.True, $"SendBinaryGameData refused: {send.Refusal}");
            }

            Stopwatch clock = Stopwatch.StartNew();
            while (
                wire.BinaryFramesSent - framesBefore < payloads.Count
                && clock.Elapsed < E2EHarness.DefaultEventTimeout
            )
            {
                await Task.Delay(10);
            }

            Assert.That(wire.BinaryFramesSent - framesBefore, Is.EqualTo(payloads.Count));
            return wire.BinaryBytesSent - before;
        }

        private static async Task<List<IncomingGameData>> ReceiveGameDataAsync(
            SignalFishPollingClient client,
            int count
        )
        {
            List<PollEvent> events = await E2EHarness.WaitForEventsAsync(
                client,
                IsGameDataOrFault,
                count
            );
            return GameDataOf(events);
        }

        private static async Task<List<IncomingGameData>> ReceiveGameDataAsync(
            SignalFishClient client,
            int count
        )
        {
            List<PollEvent> events = new List<PollEvent>();
            Stopwatch clock = Stopwatch.StartNew();
            while (events.Count < count && clock.Elapsed < E2EHarness.DefaultEventTimeout)
            {
                PollEvent? matched = E2EHarness.TakeMatching(client, IsGameDataOrFault);
                if (matched is null)
                {
                    await Task.Delay(10);
                    continue;
                }

                events.Add(matched.GetValueOrDefault());
            }

            Assert.That(events.Count, Is.EqualTo(count), "game-data events within the timeout");
            return GameDataOf(events);
        }

        private static bool IsGameDataOrFault(PollEvent pollEvent)
        {
            return pollEvent.Kind == PollEventKind.GameData
                || pollEvent.Kind == PollEventKind.ProtocolViolation
                || pollEvent.Kind == PollEventKind.DecodeFailed
                || pollEvent.Kind == PollEventKind.ServerError;
        }

        private static List<IncomingGameData> GameDataOf(List<PollEvent> events)
        {
            List<IncomingGameData> data = new List<IncomingGameData>(events.Count);
            foreach (PollEvent pollEvent in events)
            {
                if (pollEvent.Kind != PollEventKind.GameData)
                {
                    Assert.Fail(
                        $"{pollEvent.Kind} instead of game data: violation {pollEvent.Violation}, "
                            + $"decode error {pollEvent.Error}, error code "
                            + $"{pollEvent.Failure.ErrorCode}, {pollEvent.Diagnostic}"
                    );
                }

                data.Add(pollEvent.GameData);
            }

            return data;
        }

        private static void AssertStamped(List<IncomingGameData> received)
        {
            foreach (IncomingGameData data in received)
            {
                Assert.That(data.Seq, Is.Not.Null);
                Assert.That(data.Seq!.Value, Is.GreaterThan(0ul));
            }
        }

        /// <summary>
        /// Exact payloads in send order from one sender, with a
        /// <c>seq</c> that steps by one: no frame was lost, split or
        /// reordered.
        /// </summary>
        private static void AssertInOrder(
            List<IncomingGameData> received,
            Guid sender,
            List<byte[]> sent
        )
        {
            Assert.That(received.Select(d => d.FromPlayer), Is.All.EqualTo(sender));
            Assert.That(received.Select(d => d.Payload.ToArray()), Is.EqualTo(sent));
            AssertStamped(received);
            for (int i = 1; i < received.Count; i++)
            {
                Assert.That(
                    received[i].Seq,
                    Is.EqualTo(received[i - 1].Seq + 1),
                    $"seq continuity at message {i}"
                );
            }
        }

        /// <summary>
        /// Asserts that <paramref name="sections"/> is one
        /// <c>zstd_stream</c> stream: <paramref name="count"/> frames, all
        /// <c>zstd_stream</c>, a reset first and no reset after it.
        /// </summary>
        private static void AssertOneStream(
            List<(int Codec, bool Reset)> sections,
            int count,
            string when
        )
        {
            Assert.That(sections, Has.Count.EqualTo(count), $"broadcast frames {when}");
            Assert.That(
                sections.Select(section => section.Codec),
                Is.All.EqualTo(ZstdStreamCodecId),
                $"every frame {when} uses zstd_stream"
            );
            Assert.That(
                sections.Select(section => section.Reset),
                Is.EqualTo(Enumerable.Range(0, count).Select(index => index == 0)),
                $"the stream {when} resets on its first frame only"
            );
        }

        private static void AssertCompressed(long wireBytes, List<byte[]> payloads)
        {
            long total = TotalBytes(payloads);
            TestContext.Out.WriteLine(
                $"{wireBytes} wire bytes for {total} payload bytes ({(double)wireBytes / total:P1})"
            );
            Assert.That(
                wireBytes,
                Is.LessThan(total / 2),
                "a codec connection must compress repetitive snapshots"
            );
        }

        private static IncomingGameData OnlyPayload(List<IncomingGameData> received, byte[] payload)
        {
            List<IncomingGameData> matches = received
                .Where(d => d.Payload.Span.SequenceEqual(payload))
                .ToList();
            Assert.That(matches, Has.Count.EqualTo(1), "one delivery of each payload");
            return matches[0];
        }

        /// <summary>Whether a payload is the given JSON value; a MessagePack payload is not.</summary>
        private static bool IsJsonPayload(IncomingGameData data, string json)
        {
            return data.Payload.Length > 0
                && data.Payload.Span[0] == (byte)'{'
                && E2EHarness.PayloadJsonEquals(data.Payload.Span, json);
        }

        private static long TotalBytes(List<byte[]> payloads)
        {
            return payloads.Sum(p => (long)p.Length);
        }

        private static List<byte[]> Snapshots(int first, int count)
        {
            return Enumerable.Range(first, count).Select(Snapshot).ToList();
        }

        /// <summary>
        /// A MessagePack <c>bin 16</c> value of <see cref="SnapshotBytes"/>
        /// bytes in all: a repetitive game-state shape that changes a
        /// little with <paramref name="n"/>, as a host snapshot does.
        /// </summary>
        private static byte[] Snapshot(int n)
        {
            byte[] payload = new byte[SnapshotBytes];
            int body = SnapshotBytes - 3;
            payload[0] = 0xc5;
            payload[1] = (byte)(body >> 8);
            payload[2] = (byte)body;
            for (int i = 3; i < payload.Length; i++)
            {
                payload[i] = (byte)((i / 12) + n);
            }

            return payload;
        }

        /// <summary>A MessagePack <c>bin 8</c> value of <see cref="InputBytes"/> bytes in all.</summary>
        private static byte[] Input(int n)
        {
            byte[] payload = new byte[InputBytes];
            payload[0] = 0xc4;
            payload[1] = InputBytes - 2;
            Encoding.ASCII.GetBytes("input-" + n).CopyTo(payload, 2);
            return payload;
        }

        private static async Task DisposeAllAsync(params SignalFishPollingClient[] clients)
        {
            foreach (SignalFishPollingClient client in clients)
            {
                await client.DisposeAsync();
            }
        }
    }
}
