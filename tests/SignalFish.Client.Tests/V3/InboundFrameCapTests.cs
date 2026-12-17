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
    using SignalFish.Client.Transport;
    using SignalFish.Client.V3;

    /// <summary>
    /// The inbound frame cap (#178). The server can relay frames up to
    /// <c>ProtocolInfo.max_outbound_message_size</c> (8 MiB by default),
    /// so after <c>ProtocolInfo</c> both clients accept frames up to the
    /// larger of that value and <c>MaxFrameBytes</c>. Before
    /// <c>ProtocolInfo</c>, and when it gives no value, the configured
    /// cap applies. A frame above the cap is a protocol violation.
    /// </summary>
    [TestFixture]
    public sealed class InboundFrameCapTests
    {
        private const string Own = "00000000-0000-0000-0000-00000000000a";
        private const string Peer = "00000000-0000-0000-0000-00000000000b";
        private const int CompactHeaderBytes = 3;
        private const int ServerDefaultCap = 8 * 1024 * 1024;

        private static readonly string[] CompactRequest =
        {
            SignalFishClientInfo.CompactGameDataCapability,
        };

        [TestCase(65_534, false, TestName = "Polling.Payload65534.Compact.Arrives")]
        [TestCase(65_534, true, TestName = "Polling.Payload65534.Codecs.Arrives")]
        [TestCase(200_000, false, TestName = "Polling.Payload200000.Compact.Arrives")]
        [TestCase(200_000, true, TestName = "Polling.Payload200000.Codecs.Arrives")]
        public async Task PollingClientWithDefaultOptionsReceivesLargeRelayedPayload(
            int payloadBytes,
            bool codecs
        )
        {
            (SignalFishPollingClient client, FakeTransport transport) = await PollingInRoomAsync(
                new PollingClientOptions(),
                ServerDefaultCap,
                codecs
            );
            byte[] payload = Payload(payloadBytes);

            transport.Enqueue(RelayedFrame(payload, seq: 1), isText: false);
            client.Poll();

            List<PollEvent> events = Drain(client);
            Assert.That(events, Has.Count.EqualTo(1));
            AssertGameData(events[0], payload);
        }

        [TestCase(65_534, false, TestName = "Async.Payload65534.Compact.Arrives")]
        [TestCase(65_534, true, TestName = "Async.Payload65534.Codecs.Arrives")]
        [TestCase(200_000, false, TestName = "Async.Payload200000.Compact.Arrives")]
        [TestCase(200_000, true, TestName = "Async.Payload200000.Codecs.Arrives")]
        public async Task AsyncClientWithDefaultOptionsReceivesLargeRelayedPayload(
            int payloadBytes,
            bool codecs
        )
        {
            (SignalFishClient client, FakeTransport transport) = await AsyncInRoomAsync(
                new SignalFishClientOptions(),
                ServerDefaultCap,
                codecs
            );
            byte[] payload = Payload(payloadBytes);

            transport.Enqueue(RelayedFrame(payload, seq: 1), isText: false);

            AssertGameData(await NextAsync(client), payload);
            await client.DisposeAsync();
        }

        [Test]
        public async Task PollingClientRefusesFrameAboveTheServerCap()
        {
            const int serverCap = 100_000;
            (SignalFishPollingClient client, FakeTransport transport) = await PollingInRoomAsync(
                new PollingClientOptions(),
                serverCap,
                codecs: false
            );
            byte[] fits = Payload(serverCap - CompactHeaderBytes);
            byte[] tooBig = Payload(serverCap - CompactHeaderBytes + 1);

            transport.Enqueue(RelayedFrame(fits, seq: 1), isText: false);
            transport.Enqueue(RelayedFrame(tooBig, seq: 2), isText: false);
            client.Poll();

            List<PollEvent> events = Drain(client);
            Assert.That(events, Has.Count.EqualTo(2));
            AssertGameData(events[0], fits);
            AssertFrameBoundViolation(events[1], serverCap + 1);
        }

        [Test]
        public async Task AsyncClientRefusesFrameAboveTheServerCap()
        {
            const int serverCap = 100_000;
            (SignalFishClient client, FakeTransport transport) = await AsyncInRoomAsync(
                new SignalFishClientOptions(),
                serverCap,
                codecs: false
            );
            byte[] fits = Payload(serverCap - CompactHeaderBytes);
            byte[] tooBig = Payload(serverCap - CompactHeaderBytes + 1);

            transport.Enqueue(RelayedFrame(fits, seq: 1), isText: false);
            transport.Enqueue(RelayedFrame(tooBig, seq: 2), isText: false);

            AssertGameData(await NextAsync(client), fits);
            AssertFrameBoundViolation(await NextAsync(client), serverCap + 1);
            await client.DisposeAsync();
        }

        [Test]
        public async Task ProtocolInfoWithoutServerCapKeepsTheConfiguredCap()
        {
            (SignalFishPollingClient client, FakeTransport transport) = await PollingInRoomAsync(
                new PollingClientOptions(),
                serverCap: null,
                codecs: false
            );
            int configuredCap = PollingClientOptions.DefaultMaxFrameBytes;
            byte[] fits = Payload(configuredCap - CompactHeaderBytes);
            byte[] tooBig = Payload(configuredCap - CompactHeaderBytes + 1);

            transport.Enqueue(RelayedFrame(fits, seq: 1), isText: false);
            transport.Enqueue(RelayedFrame(tooBig, seq: 2), isText: false);
            client.Poll();

            List<PollEvent> events = Drain(client);
            Assert.That(events, Has.Count.EqualTo(2));
            AssertGameData(events[0], fits);
            AssertFrameBoundViolation(events[1], configuredCap + 1);
        }

        [Test]
        public async Task ConfiguredCapBelowTheServerCapGivesWay()
        {
            (SignalFishPollingClient client, FakeTransport transport) = await PollingInRoomAsync(
                new PollingClientOptions(maxFrameBytes: 4 * 1024),
                ServerDefaultCap,
                codecs: false
            );
            byte[] payload = Payload(65_534);

            transport.Enqueue(RelayedFrame(payload, seq: 1), isText: false);
            client.Poll();

            List<PollEvent> events = Drain(client);
            Assert.That(events, Has.Count.EqualTo(1));
            AssertGameData(events[0], payload);
        }

        [Test]
        public async Task ConfiguredCapAboveTheServerCapStaysInForce()
        {
            (SignalFishPollingClient client, FakeTransport transport) = await PollingInRoomAsync(
                new PollingClientOptions(maxFrameBytes: 300_000),
                serverCap: 100_000,
                codecs: false
            );
            byte[] payload = Payload(200_000);

            transport.Enqueue(RelayedFrame(payload, seq: 1), isText: false);
            client.Poll();

            List<PollEvent> events = Drain(client);
            Assert.That(events, Has.Count.EqualTo(1));
            AssertGameData(events[0], payload);
        }

        [Test]
        public void ConfiguredCapAppliesUntilProtocolInfoOfEachConnection()
        {
            int configuredCap = PollingClientOptions.DefaultMaxFrameBytes;
            byte[] large = UnknownTextFrame(configuredCap + 1);
            byte[] negotiation = Encoding.UTF8.GetBytes(
                GoldenFixtures.ReadFirstLineOfType("v3-server-messages.jsonl", "ProtocolInfo")
            );
            DeliveryGate gate = new DeliveryGate(DeliveryViolationPolicy.Quarantine);

            Assert.That(
                Translate(gate, large, configuredCap).Event.Kind,
                Is.EqualTo(PollEventKind.ProtocolViolation),
                "before ProtocolInfo"
            );

            Assert.That(
                Translate(gate, negotiation, configuredCap).Event.Kind,
                Is.EqualTo(PollEventKind.ProtocolInfo)
            );
            Assert.That(
                Translate(gate, large, configuredCap).Event.Kind,
                Is.EqualTo(PollEventKind.UnknownMessage),
                "after ProtocolInfo gives 8 MiB"
            );

            gate.ObserveTerminal();
            Assert.That(
                Translate(gate, large, configuredCap).Event.Kind,
                Is.EqualTo(PollEventKind.ProtocolViolation),
                "after the connection ends"
            );
        }

        private static async Task<(SignalFishPollingClient, FakeTransport)> PollingInRoomAsync(
            PollingClientOptions options,
            int? serverCap,
            bool codecs
        )
        {
            FakeTransport transport = new FakeTransport();
            SignalFishPollingClient client = new SignalFishPollingClient(
                transport,
                new VirtualClock(),
                options
            );
            await client.ConnectAsync(new Uri("ws://localhost:8080/v2/client"));
            Assert.That(client.SendAuthenticate(Handshake()).Accepted, Is.True);
            EnqueueText(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v2-server-messages.jsonl", "Authenticated")
            );
            EnqueueText(transport, ProtocolInfoWire(serverCap, codecs));
            EnqueueText(transport, RoomJoinedWire(codecs));
            List<PollEvent> events = new List<PollEvent>();
            for (int poll = 0; poll < 5; poll++)
            {
                client.Poll();
                events.AddRange(Drain(client));
            }

            Assert.That(
                events[^1].Kind,
                Is.EqualTo(PollEventKind.RoomJoined),
                events[^1].Diagnostic
            );
            Assert.That(client.Snapshot.CompactGameData, Is.True);
            Assert.That(
                client.Snapshot.GameDataCodecs,
                Is.EqualTo(codecs ? GameDataCodecSet.All : GameDataCodecSet.Empty)
            );
            return (client, transport);
        }

        private static async Task<(SignalFishClient, FakeTransport)> AsyncInRoomAsync(
            SignalFishClientOptions options,
            int? serverCap,
            bool codecs
        )
        {
            FakeTransport transport = new FakeTransport();
            SignalFishClient client = new SignalFishClient(transport, new VirtualClock(), options);
            await client.ConnectAsync(new Uri("ws://localhost:8080/v2/client"));
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.TransportReady));
            Assert.That(client.SendAuthenticate(Handshake()).Accepted, Is.True);
            EnqueueText(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v2-server-messages.jsonl", "Authenticated")
            );
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.Authenticated));
            EnqueueText(transport, ProtocolInfoWire(serverCap, codecs));
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.ProtocolInfo));
            Assert.That(
                client
                    .SendJoinRoom(new JoinRoomMessage("test_game", "Alice", "ABC123", 4))
                    .Accepted,
                Is.True
            );
            EnqueueText(transport, RoomJoinedWire(codecs));
            PollEvent joined = await NextAsync(client);
            Assert.That(joined.Kind, Is.EqualTo(PollEventKind.RoomJoined), joined.Diagnostic);
            Assert.That(client.Snapshot.CompactGameData, Is.True);
            Assert.That(
                client.Snapshot.GameDataCodecs,
                Is.EqualTo(codecs ? GameDataCodecSet.All : GameDataCodecSet.Empty)
            );
            return (client, transport);
        }

        private static AuthenticateMessage Handshake()
        {
            return new AuthenticateMessage(
                appId: "frame-cap",
                gameDataFormat: "message_pack",
                protocolVersion: 3,
                requestedCapabilities: CompactRequest
            );
        }

        private static string ProtocolInfoWire(int? serverCap, bool codecs)
        {
            string capabilities =
                "[\"reconnection\", \"spectators\", \"authority\", \"room_operation_ids\", "
                + "\"compact_game_data\""
                + (codecs ? ", \"game_data_codecs\"]" : "]");
            string wire =
                "{\"type\": \"ProtocolInfo\", \"data\": {\"capabilities\": "
                + capabilities
                + ", \"game_data_formats\": [\"json\", \"message_pack\"], \"protocol_version\": 3, "
                + "\"min_protocol_version\": 2, \"max_protocol_version\": 3, "
                + "\"transports\": [\"websocket\"]";
            if (codecs)
            {
                wire += ", \"game_data_codecs\": [0, 1]";
            }

            if (serverCap.HasValue)
            {
                wire += ", \"max_outbound_message_size\": " + serverCap.GetValueOrDefault();
            }

            return wire + "}}";
        }

        private static string PlayerJson(string id, uint index, bool codecs)
        {
            string json =
                "{\"id\": \""
                + id
                + "\", \"name\": \"p\", \"is_authority\": false, "
                + "\"is_ready\": false, \"epoch\": 1, \"seq\": 0, \"sender_index\": "
                + index;
            if (codecs)
            {
                json += ", \"game_data_codecs\": [0, 1], \"game_data_format\": \"message_pack\"";
            }

            return json + "}";
        }

        private static string RoomJoinedWire(bool codecs)
        {
            return "{\"type\": \"RoomJoined\", \"data\": {\"room_id\": "
                + "\"11111111-1111-1111-1111-111111111111\", \"room_code\": \"ABC123\", "
                + "\"player_id\": \""
                + Own
                + "\", \"game_name\": \"test_game\", \"max_players\": 4, "
                + "\"supports_authority\": true, \"current_players\": ["
                + PlayerJson(Own, 0, codecs)
                + ", "
                + PlayerJson(Peer, 1, codecs)
                + "], \"is_authority\": true, \"lobby_state\": \"waiting\", \"ready_players\": [], "
                + "\"relay_type\": \"matchbox\", \"current_spectators\": []}}";
        }

        /// <summary>
        /// A compact frame as the server relays it: a reliable MessagePack
        /// header (one byte), the peer's sender index 1, and a one-byte
        /// <c>seq</c>, then the payload.
        /// </summary>
        private static byte[] RelayedFrame(byte[] payload, byte seq)
        {
            byte[] frame = new byte[CompactHeaderBytes + payload.Length];
            frame[0] = 0x04;
            frame[1] = 0x01;
            frame[2] = seq;
            Buffer.BlockCopy(payload, 0, frame, CompactHeaderBytes, payload.Length);
            return frame;
        }

        private static byte[] Payload(int length)
        {
            byte[] payload = new byte[length];
            for (int i = 0; i < length; i++)
            {
                payload[i] = (byte)((i * 31) + 7);
            }

            return payload;
        }

        /// <summary>An unknown-type text frame of exactly <paramref name="length"/> bytes.</summary>
        private static byte[] UnknownTextFrame(int length)
        {
            const string head = "{\"type\": \"FutureMessage\", \"data\": {\"pad\": \"";
            const string tail = "\"}}";
            return Encoding.UTF8.GetBytes(
                head + new string('a', length - head.Length - tail.Length) + tail
            );
        }

        private static FrameTranslation Translate(DeliveryGate gate, byte[] wire, int configuredCap)
        {
            FramePipeline.Translate(
                new TransportFrame(wire, isText: true),
                configuredCap,
                gate,
                new SignalFishStateMachine(),
                out FrameTranslation translated
            );
            Assert.That(translated.HasEvent, Is.True);
            return translated;
        }

        private static void AssertGameData(PollEvent pollEvent, byte[] payload)
        {
            Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.GameData), pollEvent.Diagnostic);
            Assert.That(pollEvent.GameData.FromPlayer, Is.EqualTo(new Guid(Peer)));
            Assert.That(pollEvent.GameData.Payload.ToArray(), Is.EqualTo(payload));
        }

        private static void AssertFrameBoundViolation(PollEvent pollEvent, int frameBytes)
        {
            Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.ProtocolViolation));
            Assert.That(pollEvent.Violation, Is.EqualTo(default(MessageKind)));
            Assert.That(pollEvent.Raw.Length, Is.EqualTo(frameBytes));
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
    }
}
