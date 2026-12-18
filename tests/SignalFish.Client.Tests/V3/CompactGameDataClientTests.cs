namespace SignalFish.Client.Tests.V3
{
    using System;
    using System.Collections.Generic;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using NUnit.Framework;
    using SignalFish.Client.Async;
    using SignalFish.Client.Core;
    using SignalFish.Client.Polling;
    using SignalFish.Client.Protocol;
    using SignalFish.Client.Tests.Core;
    using SignalFish.Client.Tests.Transport;

    /// <summary>
    /// Compact game data (#173) through both public clients: the opt-in
    /// rides the outgoing <c>Authenticate</c>, binary sends become compact
    /// client frames in the negotiated encoding, classified binary sends
    /// are refused without compact frames, JSON sends stay on the text
    /// lane, and inbound compact frames surface as game data.
    /// </summary>
    [TestFixture]
    public sealed class CompactGameDataClientTests
    {
        private const string CompactProtocolInfo =
            "{\"type\": \"ProtocolInfo\", \"data\": {\"capabilities\": [\"reconnection\", "
            + "\"spectators\", \"authority\", \"room_operation_ids\", \"compact_game_data\"], "
            + "\"game_data_formats\": [\"json\", \"message_pack\"], \"protocol_version\": 3, "
            + "\"min_protocol_version\": 2, \"max_protocol_version\": 3, "
            + "\"transports\": [\"websocket\"]}}";

        private const string CompactRoomJoined =
            "{\"type\": \"RoomJoined\", \"data\": {\"room_id\": "
            + "\"11111111-1111-1111-1111-111111111111\", \"room_code\": \"ABC123\", "
            + "\"player_id\": \"00000000-0000-0000-0000-00000000000a\", "
            + "\"game_name\": \"test_game\", \"max_players\": 4, \"supports_authority\": true, "
            + "\"current_players\": ["
            + "{\"id\": \"00000000-0000-0000-0000-00000000000a\", \"name\": \"Alice\", "
            + "\"is_authority\": true, \"is_ready\": false, \"epoch\": 1, \"seq\": 0, "
            + "\"sender_index\": 0}, "
            + "{\"id\": \"00000000-0000-0000-0000-00000000000b\", \"name\": \"Bob\", "
            + "\"is_authority\": false, \"is_ready\": false, \"epoch\": 1, \"seq\": 42, "
            + "\"sender_index\": 1}], "
            + "\"is_authority\": true, \"lobby_state\": \"waiting\", \"ready_players\": [], "
            + "\"relay_type\": \"matchbox\", \"current_spectators\": []}}";

        private static readonly Guid PlayerB = new Guid("00000000-0000-0000-0000-00000000000b");
        private static readonly string[] CompactRequest =
        {
            SignalFishClientInfo.CompactGameDataCapability,
        };
        private static readonly byte[] MessagePackPayload = { 0x81, 0xa1, 0x78, 0x01 };

        [Test]
        public async Task PollingClientFramesBinarySendsAsCompactFrames()
        {
            (SignalFishPollingClient client, FakeTransport transport) = await CompactPollingAsync();
            Assert.That(client.Snapshot.CompactGameData, Is.True);

            Assert.That(client.SendBinaryGameData(MessagePackPayload).Accepted, Is.True);
            Assert.That(
                client
                    .SendBinaryGameData(MessagePackPayload, GameDataClass.Latest, key: 130)
                    .Accepted,
                Is.True
            );
            Assert.That(
                client.SendBinaryGameData(MessagePackPayload, GameDataClass.Volatile).Accepted,
                Is.True
            );

            Assert.That(transport.SentBinary, Has.Count.EqualTo(3));
            Assert.That(Hex(transport.SentBinary[0]), Is.EqualTo("0481A17801"));
            Assert.That(Hex(transport.SentBinary[1]), Is.EqualTo("05820181A17801"));
            Assert.That(Hex(transport.SentBinary[2]), Is.EqualTo("0681A17801"));
        }

        [Test]
        public async Task PollingClientKeepsJsonSendsOnTheTextLane()
        {
            (SignalFishPollingClient client, FakeTransport transport) = await CompactPollingAsync();
            int textBefore = transport.SentText.Count;
            Assert.That(
                client
                    .SendGameData(
                        new GameDataMessage(
                            Encoding.UTF8.GetBytes("{\"x\":1}"),
                            GameDataClass.Latest,
                            7
                        )
                    )
                    .Accepted,
                Is.True
            );
            Assert.That(transport.SentText, Has.Count.EqualTo(textBefore + 1));
            Assert.That(transport.SentBinary, Is.Empty);
            Assert.That(transport.SentText[textBefore], Does.Contain("\"GameData\""));
        }

        [Test]
        public async Task PollingClientSurfacesInboundCompactFrames()
        {
            (SignalFishPollingClient client, FakeTransport transport) = await CompactPollingAsync();
            transport.Enqueue(
                new byte[] { 0x05, 0x01, 0x2b, 0x07, 0x81, 0xa1, 0x78, 0x01 },
                isText: false
            );
            transport.Enqueue(
                new byte[] { 0x00, 0x01, 0x2c, 0x7b, 0x22, 0x78, 0x22, 0x3a, 0x31, 0x7d },
                isText: false
            );
            client.Poll();
            List<PollEvent> events = Drain(client);
            Assert.That(events, Has.Count.EqualTo(2));
            IncomingGameData binary = events[0].GameData;
            Assert.That(events[0].Kind, Is.EqualTo(PollEventKind.GameData));
            Assert.That(binary.FromPlayer, Is.EqualTo(PlayerB));
            Assert.That(binary.Class, Is.EqualTo(GameDataClass.Latest));
            Assert.That(binary.Key, Is.EqualTo(7u));
            Assert.That(binary.Seq, Is.EqualTo(43ul));
            Assert.That(binary.Payload.ToArray(), Is.EqualTo(MessagePackPayload));
            IncomingGameData json = events[1].GameData;
            Assert.That(json.Class, Is.EqualTo(GameDataClass.Reliable));
            Assert.That(json.Seq, Is.EqualTo(44ul));
            Assert.That(Encoding.UTF8.GetString(json.Payload.Span), Is.EqualTo("{\"x\":1}"));
        }

        [Test]
        public async Task PollingClientRefusesClassifiedBinaryWithoutCompact()
        {
            FakeTransport transport = new FakeTransport();
            SignalFishPollingClient client = new SignalFishPollingClient(
                transport,
                new VirtualClock()
            );
            await AuthenticateAsync(client, transport, requested: null);
            transport.Enqueue(
                Encoding.UTF8.GetBytes(
                    GoldenFixtures.ReadFirstLineOfType("v3-server-messages.jsonl", "ProtocolInfo")
                ),
                isText: true
            );
            transport.Enqueue(
                Encoding.UTF8.GetBytes(
                    GoldenFixtures.ReadFirstLineOfType("v3-server-messages.jsonl", "RoomJoined")
                ),
                isText: true
            );
            client.Poll();
            Drain(client);
            Assert.That(client.Snapshot.CompactGameData, Is.False);

            CommandSend latest = client.SendBinaryGameData(
                MessagePackPayload,
                GameDataClass.Latest,
                key: 1
            );
            Assert.That(latest.Refusal, Is.EqualTo(AdmissionError.CompactGameDataNotNegotiated));
            CommandSend volatileSend = client.SendBinaryGameData(
                MessagePackPayload,
                GameDataClass.Volatile
            );
            Assert.That(
                volatileSend.Refusal,
                Is.EqualTo(AdmissionError.CompactGameDataNotNegotiated)
            );
            Assert.That(transport.SentBinary, Is.Empty);

            Assert.That(
                client.SendBinaryGameData(MessagePackPayload, GameDataClass.Reliable).Accepted,
                Is.True
            );
            Assert.That(
                transport.SentBinary[0],
                Is.EqualTo(MessagePackPayload),
                "legacy binary stays the raw payload"
            );
            Assert.That(
                () => client.SendBinaryGameData(MessagePackPayload, default(GameDataClass)),
                Throws.TypeOf<ArgumentOutOfRangeException>()
            );
        }

        [Test]
        public async Task RefusedHandshakeKeepsTheQueuedHandshakesRequest()
        {
            FakeTransport transport = new FakeTransport();
            SignalFishClient client = new SignalFishClient(
                transport,
                new VirtualClock(),
                new SignalFishClientOptions(commandCapacity: 1)
            );
            await client.ConnectAsync(new Uri("ws://localhost:8080/v2/client"));
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.TransportReady));

            /*
                Park the first compact handshake mid-send and fill the one
                queue slot with a second one. A third handshake without the
                request (no protocol version, so no default request) is
                refused, and must not replace what the queued handshakes
                asked for.
            */
            TaskCompletionSource<bool> wire = new TaskCompletionSource<bool>();
            transport.HoldSendsUntil(wire);
            AuthenticateMessage compact = new AuthenticateMessage(
                appId: "compact",
                gameDataFormat: "message_pack",
                protocolVersion: 3,
                requestedCapabilities: CompactRequest
            );
            Assert.That(client.SendAuthenticate(compact).Accepted, Is.True);
            using CancellationTokenSource deadline = new CancellationTokenSource(
                TimeSpan.FromSeconds(60)
            );
            Assert.That(
                await transport.WaitSentTextAsync(1, deadline.Token),
                Is.True,
                "the first handshake is on the wire"
            );
            Assert.That(client.SendAuthenticate(compact).Accepted, Is.True);
            CommandSend refused = client.SendAuthenticate(new AuthenticateMessage(appId: "plain"));
            Assert.That(refused.Refusal, Is.EqualTo(AdmissionError.SendBufferFull));

            wire.TrySetResult(true);
            EnqueueText(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v2-server-messages.jsonl", "Authenticated")
            );
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.Authenticated));
            EnqueueText(transport, CompactProtocolInfo);
            PollEvent info = await NextAsync(client);
            Assert.That(info.Kind, Is.EqualTo(PollEventKind.ProtocolInfo), info.Diagnostic);
            Assert.That(client.Snapshot.CompactGameData, Is.True);

            await client.DisposeAsync();
        }

        [Test]
        public async Task AsyncClientFramesBinarySendsAsCompactFrames()
        {
            FakeTransport transport = new FakeTransport();
            SignalFishClient client = new SignalFishClient(transport, new VirtualClock());
            await client.ConnectAsync(new Uri("ws://localhost:8080/v2/client"));
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.TransportReady));
            Assert.That(
                client
                    .SendAuthenticate(
                        new AuthenticateMessage(
                            appId: "compact",
                            gameDataFormat: "message_pack",
                            protocolVersion: 3,
                            requestedCapabilities: CompactRequest
                        )
                    )
                    .Accepted,
                Is.True
            );
            EnqueueText(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v2-server-messages.jsonl", "Authenticated")
            );
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.Authenticated));
            EnqueueText(transport, CompactProtocolInfo);
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.ProtocolInfo));
            Assert.That(
                client
                    .SendJoinRoom(new JoinRoomMessage("test_game", "Alice", "ABC123", 4))
                    .Accepted,
                Is.True
            );
            EnqueueText(transport, CompactRoomJoined);
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.RoomJoined));
            Assert.That(client.Snapshot.CompactGameData, Is.True);

            Assert.That(
                client.SendBinaryGameData(MessagePackPayload, GameDataClass.Latest, 7).Accepted,
                Is.True
            );
            using CancellationTokenSource deadline = new CancellationTokenSource(
                TimeSpan.FromSeconds(60)
            );
            Assert.That(
                await transport.WaitSentBinaryAsync(1, deadline.Token),
                Is.True,
                "compact frame on the wire"
            );
            Assert.That(Hex(transport.SentBinary[0]), Is.EqualTo("050781A17801"));

            transport.Enqueue(new byte[] { 0x06, 0x01, 0x2b, 0x01 }, isText: false);
            PollEvent inbound = await NextAsync(client);
            Assert.That(inbound.Kind, Is.EqualTo(PollEventKind.GameData));
            Assert.That(inbound.GameData.FromPlayer, Is.EqualTo(PlayerB));
            Assert.That(inbound.GameData.Class, Is.EqualTo(GameDataClass.Volatile));
            Assert.That(inbound.GameData.Payload.ToArray(), Is.EqualTo(new byte[] { 0x01 }));

            await client.DisposeAsync();
        }

        private static async Task<(SignalFishPollingClient, FakeTransport)> CompactPollingAsync()
        {
            FakeTransport transport = new FakeTransport();
            SignalFishPollingClient client = new SignalFishPollingClient(
                transport,
                new VirtualClock()
            );
            await AuthenticateAsync(client, transport, CompactRequest);
            EnqueueText(transport, CompactProtocolInfo);
            EnqueueText(transport, CompactRoomJoined);
            client.Poll();
            List<PollEvent> events = Drain(client);
            Assert.That(events, Has.Count.EqualTo(2));
            Assert.That(events[1].Kind, Is.EqualTo(PollEventKind.RoomJoined));
            return (client, transport);
        }

        private static async Task AuthenticateAsync(
            SignalFishPollingClient client,
            FakeTransport transport,
            IReadOnlyList<string>? requested
        )
        {
            await client.ConnectAsync(new Uri("ws://localhost:8080/v2/client"));
            Drain(client);
            Assert.That(
                client
                    .SendAuthenticate(
                        new AuthenticateMessage(
                            appId: "compact",
                            gameDataFormat: "message_pack",
                            protocolVersion: 3,
                            requestedCapabilities: requested
                        )
                    )
                    .Accepted,
                Is.True
            );
            EnqueueText(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v2-server-messages.jsonl", "Authenticated")
            );
            client.Poll();
            Drain(client);
            Assert.That(client.Phase, Is.EqualTo(ConnectionPhase.Authenticated));
        }

        private static void EnqueueText(FakeTransport transport, string wire)
        {
            transport.Enqueue(Encoding.UTF8.GetBytes(wire), isText: true);
        }

        private static List<PollEvent> Drain(SignalFishPollingClient client)
        {
            List<PollEvent> events = new List<PollEvent>();
            foreach (PollEvent pollEvent in client.DrainEvents())
            {
                events.Add(pollEvent);
            }

            return events;
        }

        private static async Task<PollEvent> NextAsync(SignalFishClient client)
        {
            using CancellationTokenSource timeout = new CancellationTokenSource(
                TimeSpan.FromSeconds(60)
            );
            PollEvent? pollEvent = await client.DequeueEventAsync(timeout.Token);
            Assert.That(pollEvent, Is.Not.Null, "expected an event before the 60 s timeout");
            return pollEvent.GetValueOrDefault();
        }

        private static string Hex(byte[] bytes)
        {
            return Convert.ToHexString(bytes);
        }
    }
}
