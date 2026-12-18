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
    /// The <c>compact_game_data</c> request (#182) on both clients: a v3
    /// handshake asks for compact frames by default, a handshake without
    /// a protocol version keeps the v2 floor bytes, and a server that
    /// does not echo the request (the switch is off, or the server is
    /// older than the capability) leaves the client on its v3 frames with
    /// no error.
    /// </summary>
    [TestFixture]
    public sealed class CompactGameDataRequestTests
    {
        private const string DefaultRequest =
            "\"requested_capabilities\": [\"compact_game_data\", \"game_data_codecs\"], "
            + "\"game_data_codecs\": [0, 1]";

        /// <summary>The v3 handshake of these tests without the closing braces.</summary>
        private const string PlainV3Handshake =
            "{\"type\": \"Authenticate\", \"data\": {\"app_id\": \"compact\", "
            + "\"game_data_format\": \"message_pack\", \"protocol_version\": 3";

        /// <summary>The 0.16.3 answer to a compact request with the switch off.</summary>
        private const string SwitchOffProtocolInfo =
            "{\"type\":\"ProtocolInfo\",\"data\":{\"capabilities\":[\"reconnection\","
            + "\"spectator-mode\",\"rate-limits-v2\",\"spectator_relay\"],"
            + "\"game_data_formats\":[\"json\",\"message_pack\"],\"player_name_rules\":"
            + "{\"max_length\":32,\"min_length\":1,\"allow_unicode_alphanumeric\":true,"
            + "\"allow_spaces\":true,\"allow_leading_trailing_whitespace\":false,"
            + "\"allowed_symbols\":[\"-\",\"_\"]},\"protocol_version\":3,"
            + "\"min_protocol_version\":2,\"max_protocol_version\":3,"
            + "\"transports\":[\"websocket\"],\"max_outbound_message_size\":8388608,"
            + "\"implementation_version\":\"0.16.3\"}}";

        private const string CompactProtocolInfo =
            "{\"type\": \"ProtocolInfo\", \"data\": {\"capabilities\": [\"reconnection\", "
            + "\"compact_game_data\", \"game_data_codecs\"], "
            + "\"game_data_formats\": [\"json\", \"message_pack\"], \"protocol_version\": 3, "
            + "\"min_protocol_version\": 2, \"max_protocol_version\": 3, "
            + "\"transports\": [\"websocket\"], \"game_data_codecs\": [0, 1]}}";

        /// <summary>A v3 room of Alice (this client) and Bob, without sender indexes.</summary>
        private const string V3RoomJoined =
            "{\"type\": \"RoomJoined\", \"data\": {\"room_id\": "
            + "\"11111111-1111-1111-1111-111111111111\", \"room_code\": \"ABC123\", "
            + "\"player_id\": \"00000000-0000-0000-0000-00000000000a\", "
            + "\"game_name\": \"test_game\", \"max_players\": 4, \"supports_authority\": true, "
            + "\"current_players\": ["
            + "{\"id\": \"00000000-0000-0000-0000-00000000000a\", \"name\": \"Alice\", "
            + "\"is_authority\": true, \"is_ready\": false, \"epoch\": 1, \"seq\": 0}, "
            + "{\"id\": \"00000000-0000-0000-0000-00000000000b\", \"name\": \"Bob\", "
            + "\"is_authority\": false, \"is_ready\": false, \"epoch\": 1, \"seq\": 42}], "
            + "\"is_authority\": true, \"lobby_state\": \"waiting\", \"ready_players\": [], "
            + "\"relay_type\": \"matchbox\", \"current_spectators\": []}}";

        private static readonly Guid PlayerB = new Guid("00000000-0000-0000-0000-00000000000b");
        private static readonly string[] CompactRequest =
        {
            SignalFishClientInfo.CompactGameDataCapability,
        };
        private static readonly string[] ListedTokens =
        {
            SignalFishClientInfo.CompactGameDataCapability,
            "room_operation_ids",
            SignalFishClientInfo.GameDataCodecsCapability,
        };
        private static readonly byte[] MessagePackPayload = { 0x81, 0xa1, 0x78, 0x01 };

        /// <summary>
        /// An unechoed request on the polling client: <c>ProtocolInfo</c>
        /// applies as v3 without compact frames, text and binary-map game
        /// data surface with their stamps, a binary send stays the raw
        /// payload, and a classified binary send is refused locally.
        /// Nothing raises a violation.
        /// </summary>
        [TestCase(true, "switch-off", TestName = "Fallback.Polling.ExplicitRequest.SwitchOff")]
        [TestCase(true, "older", TestName = "Fallback.Polling.ExplicitRequest.OlderServer")]
        [TestCase(false, "switch-off", TestName = "Fallback.Polling.DefaultRequest.SwitchOff")]
        [TestCase(false, "older", TestName = "Fallback.Polling.DefaultRequest.OlderServer")]
        public async Task PollingClientKeepsV3FramesWhenTheRequestIsNotEchoed(
            bool explicitRequest,
            string server
        )
        {
            FakeTransport transport = new FakeTransport();
            SignalFishPollingClient client = new SignalFishPollingClient(
                transport,
                new VirtualClock()
            );
            await client.ConnectAsync(new Uri("ws://localhost:8080/v3/ws"));
            Drain(client);
            Assert.That(
                client
                    .SendAuthenticate(V3Handshake(explicitRequest ? CompactRequest : null))
                    .Accepted,
                Is.True
            );
            Assert.That(
                transport.SentText[0],
                Does.Contain(DefaultRequest),
                "a v3 handshake asks for compact frames (and so for codecs)"
            );

            EnqueueText(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v2-server-messages.jsonl", "Authenticated")
            );
            EnqueueText(transport, UnechoedProtocolInfo(server));
            client.Poll();
            List<PollEvent> handshake = Drain(client);
            Assert.That(
                Kinds(handshake),
                Is.EqualTo(new[] { PollEventKind.Authenticated, PollEventKind.ProtocolInfo })
            );
            AssertPlainV3(client.Snapshot);

            Assert.That(
                client
                    .SendJoinRoom(new JoinRoomMessage("test_game", "Alice", "ABC123", 4))
                    .Accepted,
                Is.True
            );
            EnqueueText(transport, V3RoomJoined);
            EnqueueText(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v3-server-messages.jsonl", "GameData")
            );
            transport.Enqueue(BinaryMapFrame(seq: 44), isText: false);
            client.Poll();
            List<PollEvent> room = Drain(client);
            Assert.That(
                Kinds(room),
                Is.EqualTo(
                    new[]
                    {
                        PollEventKind.RoomJoined,
                        PollEventKind.GameData,
                        PollEventKind.GameData,
                    }
                ),
                Describe(room)
            );
            AssertTextAndBinaryMapData(room[1].GameData, room[2].GameData);

            Assert.That(client.SendBinaryGameData(MessagePackPayload).Accepted, Is.True);
            Assert.That(
                transport.SentBinary[0],
                Is.EqualTo(MessagePackPayload),
                "binary sends stay the raw payload, not a compact frame"
            );
            Assert.That(
                client.SendBinaryGameData(MessagePackPayload, GameDataClass.Latest, key: 1).Refusal,
                Is.EqualTo(AdmissionError.CompactGameDataNotNegotiated)
            );
            Assert.That(transport.SentBinary, Has.Count.EqualTo(1));
            AssertPlainV3(client.Snapshot);
            await client.DisposeAsync();
        }

        /// <summary>The async twin of the polling fallback.</summary>
        [TestCase(true, "switch-off", TestName = "Fallback.Async.ExplicitRequest.SwitchOff")]
        [TestCase(true, "older", TestName = "Fallback.Async.ExplicitRequest.OlderServer")]
        [TestCase(false, "switch-off", TestName = "Fallback.Async.DefaultRequest.SwitchOff")]
        [TestCase(false, "older", TestName = "Fallback.Async.DefaultRequest.OlderServer")]
        public async Task AsyncClientKeepsV3FramesWhenTheRequestIsNotEchoed(
            bool explicitRequest,
            string server
        )
        {
            FakeTransport transport = new FakeTransport();
            SignalFishClient client = new SignalFishClient(transport, new VirtualClock());
            await client.ConnectAsync(new Uri("ws://localhost:8080/v3/ws"));
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.TransportReady));
            Assert.That(
                client
                    .SendAuthenticate(V3Handshake(explicitRequest ? CompactRequest : null))
                    .Accepted,
                Is.True
            );
            using CancellationTokenSource deadline = new CancellationTokenSource(
                TimeSpan.FromSeconds(60)
            );
            Assert.That(await transport.WaitSentTextAsync(1, deadline.Token), Is.True);
            Assert.That(transport.SentText[0], Does.Contain(DefaultRequest));

            EnqueueText(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v2-server-messages.jsonl", "Authenticated")
            );
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.Authenticated));
            EnqueueText(transport, UnechoedProtocolInfo(server));
            PollEvent info = await NextAsync(client);
            Assert.That(info.Kind, Is.EqualTo(PollEventKind.ProtocolInfo), info.Diagnostic);
            AssertPlainV3(client.Snapshot);

            Assert.That(
                client
                    .SendJoinRoom(new JoinRoomMessage("test_game", "Alice", "ABC123", 4))
                    .Accepted,
                Is.True
            );
            EnqueueText(transport, V3RoomJoined);
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.RoomJoined));
            EnqueueText(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v3-server-messages.jsonl", "GameData")
            );
            transport.Enqueue(BinaryMapFrame(seq: 44), isText: false);
            PollEvent text = await NextAsync(client);
            PollEvent binary = await NextAsync(client);
            Assert.That(text.Kind, Is.EqualTo(PollEventKind.GameData), text.Diagnostic);
            Assert.That(binary.Kind, Is.EqualTo(PollEventKind.GameData), binary.Diagnostic);
            AssertTextAndBinaryMapData(text.GameData, binary.GameData);

            Assert.That(client.SendBinaryGameData(MessagePackPayload).Accepted, Is.True);
            Assert.That(await transport.WaitSentBinaryAsync(1, deadline.Token), Is.True);
            Assert.That(transport.SentBinary[0], Is.EqualTo(MessagePackPayload));
            Assert.That(
                client.SendBinaryGameData(MessagePackPayload, GameDataClass.Volatile).Refusal,
                Is.EqualTo(AdmissionError.CompactGameDataNotNegotiated)
            );
            Assert.That(
                client.TryDequeueEvent(out PollEvent extra),
                Is.False,
                extra.Kind.ToString()
            );
            AssertPlainV3(client.Snapshot);
            await client.DisposeAsync();
        }

        /// <summary>
        /// With the default options a v3 handshake asks for compact frames
        /// and codecs, and the echo applies: compact frames are negotiated
        /// without the app listing the token.
        /// </summary>
        [Test]
        public async Task DefaultV3HandshakeRequestsCompactFramesAndAcceptsTheEcho()
        {
            FakeTransport transport = new FakeTransport();
            SignalFishPollingClient client = new SignalFishPollingClient(
                transport,
                new VirtualClock()
            );
            await client.ConnectAsync(new Uri("ws://localhost:8080/v3/ws"));
            Drain(client);
            Assert.That(client.SendAuthenticate(V3Handshake(null)).Accepted, Is.True);
            Assert.That(transport.SentText[0], Does.EndWith(DefaultRequest + "}}"));

            EnqueueText(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v2-server-messages.jsonl", "Authenticated")
            );
            EnqueueText(transport, CompactProtocolInfo);
            client.Poll();
            List<PollEvent> events = Drain(client);
            Assert.That(
                Kinds(events),
                Is.EqualTo(new[] { PollEventKind.Authenticated, PollEventKind.ProtocolInfo }),
                Describe(events)
            );
            Assert.That(client.Snapshot.CompactGameData, Is.True);
            Assert.That(client.Snapshot.GameDataCodecs, Is.EqualTo(GameDataCodecSet.All));
            await client.DisposeAsync();
        }

        /// <summary>
        /// The request is for v3 handshakes only: a handshake without a
        /// protocol version (the v2 floor default) or with version 2 keeps
        /// its bytes, so the v2 relay floor never changes.
        /// </summary>
        [TestCase(null, TestName = "Request.Unversioned.KeepsTheFloorBytes")]
        [TestCase(2u, TestName = "Request.V2.KeepsTheFloorBytes")]
        public async Task HandshakeBelowV3KeepsItsBytes(uint? protocolVersion)
        {
            FakeTransport transport = new FakeTransport();
            SignalFishPollingClient client = new SignalFishPollingClient(
                transport,
                new VirtualClock()
            );
            await client.ConnectAsync(new Uri("ws://localhost:8080/v2/ws"));
            AuthenticateMessage handshake = new AuthenticateMessage(
                appId: "mb_app_abc123",
                protocolVersion: protocolVersion
            );
            Assert.That(client.SendAuthenticate(handshake).Accepted, Is.True);
            Assert.That(transport.SentText[0], Does.Not.Contain("requested_capabilities"));
            Assert.That(transport.SentText[0], Does.Not.Contain("game_data_codecs"));
            await client.DisposeAsync();
        }

        /// <summary>
        /// With <c>WithCompactGameData(false)</c> the polling client never
        /// asks: a v3 handshake keeps its bytes, a listed token is removed
        /// (codecs with it, the app's other tokens stay), and an echo is
        /// then an unrequested one.
        /// </summary>
        [Test]
        public async Task PollingClientWithCompactGameDataOffNeverAsks()
        {
            FakeTransport transport = new FakeTransport();
            SignalFishPollingClient client = new SignalFishPollingClient(
                transport,
                new VirtualClock(),
                new PollingClientOptions().WithCompactGameData(false)
            );
            await client.ConnectAsync(new Uri("ws://localhost:8080/v3/ws"));
            Drain(client);
            Assert.That(client.SendAuthenticate(V3Handshake(null)).Accepted, Is.True);
            Assert.That(transport.SentText[0], Is.EqualTo(PlainV3Handshake + "}}"));

            Assert.That(client.SendAuthenticate(V3Handshake(ListedTokens)).Accepted, Is.True);
            Assert.That(
                transport.SentText[1],
                Is.EqualTo(
                    PlainV3Handshake + ", \"requested_capabilities\": [\"room_operation_ids\"]}}"
                )
            );

            EnqueueText(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v2-server-messages.jsonl", "Authenticated")
            );
            EnqueueText(transport, CompactProtocolInfo);
            client.Poll();
            List<PollEvent> events = Drain(client);
            Assert.That(
                Kinds(events),
                Is.EqualTo(new[] { PollEventKind.Authenticated, PollEventKind.ProtocolViolation })
            );
            Assert.That(events[1].Diagnostic, Does.Contain("unrequested compact_game_data"));
            Assert.That(client.Snapshot.CompactGameData, Is.False);
            await client.DisposeAsync();
        }

        /// <summary>
        /// With <c>WithCompactGameData(false)</c> the async client never
        /// asks, on its explicit handshake as on its reconnect handshakes
        /// (built from the same options).
        /// </summary>
        [Test]
        public async Task AsyncClientWithCompactGameDataOffNeverAsks()
        {
            FakeTransport transport = new FakeTransport();
            SignalFishClient client = new SignalFishClient(
                transport,
                new VirtualClock(),
                new SignalFishClientOptions().WithCompactGameData(false)
            );
            await client.ConnectAsync(new Uri("ws://localhost:8080/v3/ws"));
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.TransportReady));
            Assert.That(client.SendAuthenticate(V3Handshake(ListedTokens)).Accepted, Is.True);
            using CancellationTokenSource deadline = new CancellationTokenSource(
                TimeSpan.FromSeconds(60)
            );
            Assert.That(await transport.WaitSentTextAsync(1, deadline.Token), Is.True);
            Assert.That(
                transport.SentText[0],
                Is.EqualTo(
                    PlainV3Handshake + ", \"requested_capabilities\": [\"room_operation_ids\"]}}"
                )
            );
            await client.DisposeAsync();
        }

        [Test]
        public void OptionsRequestCompactGameDataByDefaultAndCopyOnChange()
        {
            PollingClientOptions polling = new PollingClientOptions(maxFramesPerPoll: 8)
                .WithGameDataCodecs(false)
                .WithGameDataBatching(GameDataBatching.PerTick);
            Assert.That(new PollingClientOptions().CompactGameData, Is.True);
            PollingClientOptions pollingOff = polling.WithCompactGameData(false);
            Assert.That(pollingOff, Is.Not.SameAs(polling));
            Assert.That(pollingOff.CompactGameData, Is.False);
            Assert.That(polling.CompactGameData, Is.True, "the original is unchanged");
            Assert.That(pollingOff.MaxFramesPerPoll, Is.EqualTo(8));
            Assert.That(pollingOff.GameDataCodecs, Is.False);
            Assert.That(pollingOff.GameDataBatching, Is.EqualTo(GameDataBatching.PerTick));
            Assert.That(pollingOff.WithCompactGameData(true).CompactGameData, Is.True);

            SignalFishClientOptions async = new SignalFishClientOptions(appId: "app");
            Assert.That(async.CompactGameData, Is.True);
            Assert.That(async.ToString(), Does.Contain("CompactGameData=True"));
            SignalFishClientOptions asyncOff = async.WithCompactGameData(false);
            Assert.That(asyncOff, Is.Not.SameAs(async));
            Assert.That(asyncOff.CompactGameData, Is.False);
            Assert.That(async.CompactGameData, Is.True, "the original is unchanged");
            Assert.That(asyncOff.AppId, Is.EqualTo("app"));
            Assert.That(asyncOff.GameDataCodecs, Is.True);
            Assert.That(asyncOff.ToString(), Does.Contain("CompactGameData=False"));
        }

        private static AuthenticateMessage V3Handshake(IReadOnlyList<string>? requested)
        {
            return new AuthenticateMessage(
                appId: "compact",
                gameDataFormat: "message_pack",
                protocolVersion: 3,
                requestedCapabilities: requested
            );
        }

        private static string UnechoedProtocolInfo(string server)
        {
            return server == "older"
                ? GoldenFixtures.ReadFirstLineOfType("v3-server-messages.jsonl", "ProtocolInfo")
                : SwitchOffProtocolInfo;
        }

        private static void AssertPlainV3(ClientSnapshot snapshot)
        {
            Assert.That(snapshot.NegotiatedProtocolVersion, Is.EqualTo(3u));
            Assert.That(snapshot.CompactGameData, Is.False);
            Assert.That(snapshot.GameDataCodecs, Is.EqualTo(GameDataCodecSet.Empty));
            Assert.That(snapshot.Quarantined, Is.False);
        }

        private static void AssertTextAndBinaryMapData(
            IncomingGameData text,
            IncomingGameData binary
        )
        {
            Assert.That(text.FromPlayer, Is.EqualTo(PlayerB));
            Assert.That(text.Class, Is.EqualTo(GameDataClass.Latest));
            Assert.That(text.Key, Is.EqualTo(7u));
            Assert.That(text.Seq, Is.EqualTo(43ul));
            Assert.That(
                Encoding.UTF8.GetString(text.Payload.Span),
                Is.EqualTo("{\"position\": {\"x\": 12, \"y\": 34}}")
            );
            Assert.That(binary.FromPlayer, Is.EqualTo(PlayerB));
            Assert.That(binary.Class, Is.EqualTo(GameDataClass.Reliable));
            Assert.That(binary.Seq, Is.EqualTo(44ul));
            Assert.That(binary.Payload.ToArray(), Is.EqualTo(MessagePackPayload));
        }

        /// <summary>A v3 binary-map game-data frame from Bob (the MessagePack lane).</summary>
        private static byte[] BinaryMapFrame(byte seq)
        {
            List<byte> frame = new List<byte> { 0x85 };
            AddString(frame, "from_player");
            frame.Add(0xc4);
            frame.Add(16);
            frame.AddRange(PlayerB.ToNetworkOrderBytes());
            AddString(frame, "encoding");
            AddString(frame, "message_pack");
            AddString(frame, "payload");
            frame.Add(0xc4);
            frame.Add((byte)MessagePackPayload.Length);
            frame.AddRange(MessagePackPayload);
            AddString(frame, "seq");
            frame.Add(seq);
            AddString(frame, "epoch");
            frame.Add(1);
            return frame.ToArray();
        }

        private static void AddString(List<byte> frame, string value)
        {
            frame.Add((byte)(0xa0 | value.Length));
            frame.AddRange(Encoding.ASCII.GetBytes(value));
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

        private static List<PollEventKind> Kinds(List<PollEvent> events)
        {
            List<PollEventKind> kinds = new List<PollEventKind>(events.Count);
            foreach (PollEvent pollEvent in events)
            {
                kinds.Add(pollEvent.Kind);
            }

            return kinds;
        }

        private static string Describe(List<PollEvent> events)
        {
            StringBuilder text = new StringBuilder();
            foreach (PollEvent pollEvent in events)
            {
                text.Append(pollEvent.Kind).Append(": ").Append(pollEvent.Diagnostic).Append("; ");
            }

            return text.ToString();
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
    }
}
