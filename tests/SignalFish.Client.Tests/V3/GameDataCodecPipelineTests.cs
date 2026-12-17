namespace SignalFish.Client.Tests.V3
{
    using System;
    using System.Buffers;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using NUnit.Framework;
    using SignalFish.Client.Async;
    using SignalFish.Client.Core;
    using SignalFish.Client.Polling;
    using SignalFish.Client.Protocol;
    using SignalFish.Client.Reconnection;
    using SignalFish.Client.Tests.Core;
    using SignalFish.Client.Tests.Transport;
    using SignalFish.Client.Transport;
    using SignalFish.Client.V3;

    /// <summary>
    /// Game-data codecs (#174) through the delivery gate, the shared frame
    /// pipeline, and both public clients: the negotiation rules, the
    /// codec fields of the room messages, inbound codec frames (bodies,
    /// batches, refusals, replays, recoveries), the resync messages, and
    /// codec sends framed when the transport takes them.
    /// </summary>
    [TestFixture]
    public sealed class GameDataCodecPipelineTests
    {
        /// <summary>
        /// A gate and a machine fed through the frame pipeline as a client
        /// would: a v3 codec connection (unless <c>codecs</c> is false) in a
        /// room with B (index 1, codecs and message_pack) besides this
        /// client A (index 0).
        /// </summary>
        private sealed class Pipeline
        {
            internal DeliveryGate Gate { get; }

            private readonly SignalFishStateMachine _machine = new SignalFishStateMachine();

            internal Pipeline(
                bool codecs = true,
                GameDataCodecSet? accepted = null,
                DeliveryViolationPolicy policy = DeliveryViolationPolicy.Quarantine,
                bool join = true,
                uint? maxOutbound = null
            )
            {
                Gate = new DeliveryGate(policy);
                Gate.NoteRequestedFormat("message_pack");
                Gate.NoteRequestedCapabilities(codecs ? CodecRequest : CompactRequest);
                _machine.Apply(SessionEvent.From(SessionEventKind.TransportReady));
                FeedText(
                    GoldenFixtures.ReadFirstLineOfType("v2-server-messages.jsonl", "Authenticated")
                );
                string ids = accepted.HasValue
                    ? (accepted.GetValueOrDefault().Contains(GameDataCodec.Zstd) ? "[0]" : "[1]")
                    : "[0, 1]";
                FrameTranslation info = FeedText(
                    ProtocolInfoWire(codecs ? ids : null, maxOutbound)
                );
                Assert.That(
                    info.Event.Kind,
                    Is.EqualTo(PollEventKind.ProtocolInfo),
                    info.Event.Diagnostic
                );
                if (join)
                {
                    FrameTranslation joined = FeedText(RoomJoinedWire());
                    Assert.That(
                        joined.Event.Kind,
                        Is.EqualTo(PollEventKind.RoomJoined),
                        joined.Event.Diagnostic
                    );
                }
            }

            internal FrameTranslation Feed(byte[] frame, bool text = false)
            {
                FramePipeline.Translate(
                    new TransportFrame(frame, isText: text),
                    1 << 20,
                    Gate,
                    _machine,
                    out FrameTranslation translated
                );
                if (translated.HasFact)
                {
                    _machine.Apply(translated.Fact);
                }

                return translated;
            }

            internal FrameTranslation FeedText(string wire)
            {
                return Feed(Encoding.UTF8.GetBytes(wire), text: true);
            }
        }

        private const string Own = "00000000-0000-0000-0000-00000000000a";
        private const string Peer = "00000000-0000-0000-0000-00000000000b";
        private const string Watcher = "00000000-0000-0000-0000-000000000009";

        private const string CodecCapabilities =
            "[\"reconnection\", \"spectators\", \"authority\", \"room_operation_ids\", "
            + "\"compact_game_data\", \"game_data_codecs\"]";

        private static readonly Guid PlayerB = new Guid(Peer);
        private static readonly string[] CanonicalFormats = { "json", "message_pack" };
        private static readonly string[] CodecRequest =
        {
            SignalFishClientInfo.CompactGameDataCapability,
            SignalFishClientInfo.GameDataCodecsCapability,
        };
        private static readonly string[] CompactRequest =
        {
            SignalFishClientInfo.CompactGameDataCapability,
        };
        private static readonly string[] CodecEcho =
        {
            "reconnection",
            "compact_game_data",
            "game_data_codecs",
        };
        private static readonly string[] CompactEcho = { "reconnection", "compact_game_data" };
        private static readonly string[] CodecsWithoutCompactEcho = { "game_data_codecs" };

        /*
            ------------------------------------------------------------------
            Negotiation
            ------------------------------------------------------------------
        */

        [Test]
        public void CodecsNegotiateOnAnEchoOfTheRequestBesideCompactFrames()
        {
            using DeliveryGate gate = RequestingGate();
            Assert.That(
                gate.OnProtocolInfo(
                    3,
                    CanonicalFormats,
                    CodecEcho,
                    GameDataCodecSet.All,
                    65536,
                    out string? refusal
                ),
                Is.True,
                refusal
            );
            Assert.That(gate.IsGameDataCodecsNegotiated, Is.True);
            Assert.That(gate.AcceptedGameDataCodecs, Is.EqualTo(GameDataCodecSet.All));
            Assert.That(gate.CodecDecodeCap, Is.EqualTo(65536));

            // Without a server cap the decode cap is 8 MiB.
            using DeliveryGate uncapped = RequestingGate();
            Assert.That(
                uncapped.OnProtocolInfo(
                    3,
                    CanonicalFormats,
                    CodecEcho,
                    Only(GameDataCodec.ZstdStream),
                    null,
                    out _
                ),
                Is.True
            );
            Assert.That(uncapped.CodecDecodeCap, Is.EqualTo(8 * 1024 * 1024));
            Assert.That(
                uncapped.AcceptedGameDataCodecs,
                Is.EqualTo(Only(GameDataCodec.ZstdStream))
            );

            // No echo, no codecs; the end of the connection clears them.
            using DeliveryGate plain = RequestingGate();
            Assert.That(
                plain.OnProtocolInfo(3, CanonicalFormats, CompactEcho, null, null, out _),
                Is.True
            );
            Assert.That(plain.IsGameDataCodecsNegotiated, Is.False);
            gate.ObserveTerminal();
            Assert.That(gate.IsGameDataCodecsNegotiated, Is.False);
            Assert.That(gate.CodecDecodeCap, Is.EqualTo(GameDataCodecs.DefaultDecodeCap));
        }

        [Test]
        public void TheStreamBodyLimitFollowsTheServerAndClientCaps()
        {
            using DeliveryGate gate = RequestingGate();
            Assert.That(gate.CodecBodyLimit, Is.EqualTo(65_123), "64 KiB without a server cap");
            GameDataLimit[] limits =
            {
                new GameDataLimit("json", 1024),
                new GameDataLimit("message_pack", 2048),
            };
            Assert.That(
                gate.OnProtocolInfo(
                    3,
                    CanonicalFormats,
                    CodecEcho,
                    GameDataCodecSet.All,
                    65536,
                    limits,
                    out string? refusal
                ),
                Is.True,
                refusal
            );
            Assert.That(gate.CodecBodyLimit, Is.EqualTo(2048 - (8 + 128)), "the format's entry");
            gate.SetClientFrameCap(1000);
            Assert.That(
                gate.CodecBodyLimit,
                Is.EqualTo(972 - (3 + 128)),
                "the smaller cap, less the frame overhead"
            );
            gate.SetClientFrameCap(int.MaxValue);
            gate.ObserveTerminal();
            Assert.That(
                gate.CodecBodyLimit,
                Is.EqualTo(65_123),
                "the connection's cap ends with it"
            );
            using DeliveryGate raised = RequestingGate();
            Assert.That(
                raised.OnProtocolInfo(
                    3,
                    CanonicalFormats,
                    CodecEcho,
                    GameDataCodecSet.All,
                    65536,
                    new[] { new GameDataLimit("message_pack", 1 << 20) },
                    out refusal
                ),
                Is.True,
                refusal
            );
            Assert.That(
                raised.CodecBodyLimit,
                Is.EqualTo(65_123),
                "a raised server cap does not pass the 65,534-byte frame bound"
            );
        }

        [TestCase(0u, false)]
        [TestCase(1u, true)]
        [TestCase(67_108_864u, true)]
        [TestCase(67_108_865u, false)]
        [TestCase(uint.MaxValue, false)]
        public void TheMaxOutboundMessageSizeMustBeWithinItsBounds(uint size, bool valid)
        {
            using DeliveryGate gate = RequestingGate();
            Assert.That(
                gate.OnProtocolInfo(
                    3,
                    CanonicalFormats,
                    CodecEcho,
                    GameDataCodecSet.All,
                    size,
                    out string? refusal
                ),
                Is.EqualTo(valid),
                refusal
            );
            if (valid)
            {
                Assert.That(gate.CodecDecodeCap, Is.EqualTo((int)size));
                return;
            }

            Assert.That(
                refusal,
                Is.EqualTo(
                    "lifecycle violation: ProtocolInfo max_outbound_message_size "
                        + size.ToString(CultureInfo.InvariantCulture)
                        + " violates the vendored authority bounds 1..=67108864"
                )
            );
            Assert.That(gate.IsGameDataCodecsNegotiated, Is.False);
            Assert.That(gate.CodecDecodeCap, Is.EqualTo(GameDataCodecs.DefaultDecodeCap));

            // Through the pipeline the frame is a violation, and the session never applies it.
            SignalFishStateMachine machine = new SignalFishStateMachine();
            using DeliveryGate fed = RequestingGate();
            FramePipeline.Translate(
                new TransportFrame(
                    Encoding.UTF8.GetBytes(ProtocolInfoWire("[0, 1]", size)),
                    isText: true
                ),
                1 << 20,
                fed,
                machine,
                out FrameTranslation translated
            );
            Assert.That(translated.Event.Kind, Is.EqualTo(PollEventKind.ProtocolViolation));
            Assert.That(translated.HasFact, Is.False);
        }

        [Test]
        public void ACraftedLengthAtTheLargestDecodeCapSurfacesDecodeFailed()
        {
            Pipeline pipeline = new Pipeline(maxOutbound: 67_108_864);
            Assert.That(pipeline.Gate.CodecDecodeCap, Is.EqualTo(67_108_864));
            byte[] body =
            {
                0xff,
                0xff,
                0xff,
                0xff,
                0x07,
                0x28,
                0xb5,
                0x2f,
                0xfd,
                0x00,
                0x48,
                0x01,
                0x00,
                0x00,
            };
            ulong seq = 43;
            foreach (bool batch in new[] { false, true })
            {
                FrameTranslation translated = default;
                byte[] frame = ServerFrame(
                    GameDataFormatToken.MessagePack,
                    GameDataClass.Reliable,
                    0,
                    seq++,
                    CompactCodecSection.Plain(GameDataCodec.Zstd, batch),
                    body
                );
                Assert.That(() => translated = pipeline.Feed(frame), Throws.Nothing);
                Assert.That(translated.Event.Kind, Is.EqualTo(PollEventKind.DecodeFailed));
                Assert.That(translated.Event.Error, Is.EqualTo(DecodeError.CodecBody));
                Assert.That(translated.Event.ErrorOffset, Is.EqualTo(frame.Length - body.Length));
            }
        }

        [TestCase(
            "unrequested",
            "lifecycle violation: ProtocolInfo enabled unrequested game_data_codecs"
        )]
        [TestCase(
            "list-without-echo",
            "lifecycle violation: ProtocolInfo listed game_data_codecs [0, 1] without the game_data_codecs capability"
        )]
        [TestCase(
            "echo-without-compact",
            "lifecycle violation: ProtocolInfo enabled game_data_codecs without compact_game_data"
        )]
        [TestCase(
            "echo-without-list",
            "lifecycle violation: ProtocolInfo enabled game_data_codecs without listing the accepted codec ids"
        )]
        [TestCase(
            "empty-list",
            "lifecycle violation: ProtocolInfo accepted no codec among the requested [0, 1]"
        )]
        public void EveryBrokenCodecEchoIsALifecycleViolation(string shape, string expected)
        {
            using DeliveryGate gate = new DeliveryGate(DeliveryViolationPolicy.Quarantine);
            gate.NoteRequestedFormat("message_pack");
            gate.NoteRequestedCapabilities(shape == "unrequested" ? CompactRequest : CodecRequest);
            IReadOnlyList<string> echo = shape switch
            {
                "list-without-echo" => CompactEcho,
                "echo-without-compact" => CodecsWithoutCompactEcho,
                _ => CodecEcho,
            };
            GameDataCodecSet? listed = shape switch
            {
                "echo-without-list" => null,
                "empty-list" => GameDataCodecSet.Empty,
                _ => GameDataCodecSet.All,
            };
            Assert.That(
                gate.OnProtocolInfo(3, CanonicalFormats, echo, listed, null, out string? refusal),
                Is.False
            );
            Assert.That(refusal, Is.EqualTo(expected));
            Assert.That(gate.IsGameDataCodecsNegotiated, Is.False);
        }

        [Test]
        public void ARepeatedProtocolInfoMayNotChangeTheCodecs()
        {
            using DeliveryGate gate = RequestingGate();
            Assert.That(
                gate.OnProtocolInfo(
                    3,
                    CanonicalFormats,
                    CodecEcho,
                    GameDataCodecSet.All,
                    null,
                    out _
                ),
                Is.True
            );
            Assert.That(
                gate.OnProtocolInfo(
                    3,
                    CanonicalFormats,
                    CodecEcho,
                    GameDataCodecSet.All,
                    null,
                    out string? same
                ),
                Is.True,
                same
            );
            Assert.That(
                gate.OnProtocolInfo(
                    3,
                    CanonicalFormats,
                    CodecEcho,
                    Only(GameDataCodec.Zstd),
                    null,
                    out string? changed
                ),
                Is.False
            );
            Assert.That(
                changed,
                Is.EqualTo("lifecycle violation: a repeated ProtocolInfo changed game_data_codecs")
            );
            Assert.That(gate.AcceptedGameDataCodecs, Is.EqualTo(GameDataCodecSet.All));
        }

        [Test]
        public void TheRoomMessagesCarryTheCodecFields()
        {
            byte[] info = Encoding.UTF8.GetBytes(ProtocolInfoData("[0, 1, 5]", 4096));
            Assert.That(
                ProtocolInfoMessage.TryDecode(info, out ProtocolInfoMessage protocolInfo),
                Is.True
            );
            Assert.That(
                protocolInfo.GameDataCodecs,
                Is.EqualTo(GameDataCodecSet.All),
                "unknown ids are dropped"
            );
            Assert.That(protocolInfo.MaxOutboundMessageSize, Is.EqualTo(4096u));
            Assert.That(
                ProtocolInfoMessage.TryDecode(
                    Encoding.UTF8.GetBytes(ProtocolInfoData("null", null)),
                    out protocolInfo
                ),
                Is.True
            );
            Assert.That(protocolInfo.GameDataCodecs, Is.Null);
            Assert.That(
                ProtocolInfoMessage.TryDecode(
                    Encoding.UTF8.GetBytes(ProtocolInfoData("[\"zstd\"]", null)),
                    out _
                ),
                Is.False
            );

            Assert.That(
                PlayerInfo.TryDecode(
                    Encoding.UTF8.GetBytes(PlayerJson(Own, 0, "[1]")),
                    out PlayerInfo player
                ),
                Is.True
            );
            Assert.That(player.GameDataCodecs, Is.EqualTo(Only(GameDataCodec.ZstdStream)));
            Assert.That(player.GameDataFormat, Is.EqualTo("message_pack"));
            Assert.That(
                PlayerInfo.TryDecode(Encoding.UTF8.GetBytes(PlayerJson(Own, 0, null)), out player),
                Is.True
            );
            Assert.That(player.GameDataCodecs, Is.Null);
            Assert.That(player.GameDataFormat, Is.Null);
            Assert.That(
                PlayerInfo.TryDecode(
                    Encoding.UTF8.GetBytes(PlayerJson(Own, 0, "[0], \"game_data_codecs\": [1]")),
                    out _
                ),
                Is.False,
                "a repeated key is refused"
            );
            Assert.That(
                PlayerInfo.TryDecode(Encoding.UTF8.GetBytes(PlayerJson(Own, 0, "[-1]")), out _),
                Is.False
            );
            Assert.That(
                PlayerInfo.TryDecode(Encoding.UTF8.GetBytes(PlayerJson(Own, 0, "[256]")), out _),
                Is.False
            );

            Assert.That(
                SpectatorInfo.TryDecode(
                    Encoding.UTF8.GetBytes(
                        "{\"id\": \""
                            + Peer
                            + "\", \"name\": \"s\", \"sender_index\": 4, "
                            + "\"game_data_codecs\": [0, 1], \"game_data_format\": \"message_pack\"}"
                    ),
                    out SpectatorInfo spectator
                ),
                Is.True
            );
            Assert.That(spectator.SenderIndex, Is.EqualTo(4u));
            Assert.That(spectator.GameDataCodecs, Is.EqualTo(GameDataCodecSet.All));
            Assert.That(spectator.GameDataFormat, Is.EqualTo("message_pack"));
            Assert.That(spectator, Is.Not.EqualTo(new SpectatorInfo(PlayerB, "s", null)));
        }

        /*
            ------------------------------------------------------------------
            Inbound codec frames
            ------------------------------------------------------------------
        */

        [Test]
        public void EscapedCodecKeysReadAsTheirDecodedNames()
        {
            string json =
                "{\"id\": \""
                + Own
                + "\", \"name\": \"p\", \"is_authority\": false, \"is_ready\": false, "
                + "\"epoch\": 1, \"seq\": 0, \""
                + Escaped("sender_index")
                + "\": 5, \""
                + Escaped("game_data_codecs")
                + "\": [0, 1], \""
                + Escaped("game_data_format")
                + "\": \"message_pack\"}";
            Assert.That(
                PlayerInfo.TryDecode(Encoding.UTF8.GetBytes(json), out PlayerInfo player),
                Is.True
            );
            Assert.That(player.SenderIndex, Is.EqualTo(5u));
            Assert.That(player.GameDataCodecs, Is.EqualTo(GameDataCodecSet.All));
            Assert.That(player.GameDataFormat, Is.EqualTo("message_pack"));

            // An escaped key that decodes to a longer name is another key.
            string longer = json.Replace(
                Escaped("game_data_codecs"),
                Escaped("game_data_codecsX"),
                StringComparison.Ordinal
            );
            Assert.That(PlayerInfo.TryDecode(Encoding.UTF8.GetBytes(longer), out player), Is.True);
            Assert.That(player.GameDataCodecs, Is.Null);
        }

        [Test]
        public void AZstdFrameDecodesIntoGameDataWithTheFrameSeq()
        {
            Pipeline pipeline = new Pipeline();
            byte[] payload = Repetitive(200);
            byte[] frame = ServerFrame(
                GameDataFormatToken.MessagePack,
                GameDataClass.Latest,
                7,
                43,
                CompactCodecSection.Plain(GameDataCodec.Zstd),
                ZstdBody(payload)
            );
            FrameTranslation translated = pipeline.Feed(frame);
            Assert.That(translated.HasViolation, Is.False, translated.Violation.Diagnostic);
            Assert.That(translated.Event.Kind, Is.EqualTo(PollEventKind.GameData));
            Assert.That(translated.Event.GameData.FromPlayer, Is.EqualTo(PlayerB));
            Assert.That(translated.Event.GameData.Seq, Is.EqualTo(43ul));
            Assert.That(translated.Event.GameData.Class, Is.EqualTo(GameDataClass.Latest));
            Assert.That(translated.Event.GameData.Key, Is.EqualTo(7u));
            Assert.That(translated.Event.GameData.Payload.ToArray(), Is.EqualTo(payload));
            Assert.That(translated.MoreEvents, Is.Null);
        }

        [Test]
        public void ABatchSurfacesEachMessageAsItsOwnEventWithTheFrameSeq()
        {
            Pipeline pipeline = new Pipeline();
            byte[] batch = Batch(
                Encoding.ASCII.GetBytes("{\"a\":1}"),
                Encoding.ASCII.GetBytes("[]"),
                Encoding.ASCII.GetBytes(" 3 ")
            );
            List<byte[]> bodies = StreamBodies(batch);
            byte[] frame = ServerFrame(
                GameDataFormatToken.Json,
                GameDataClass.Reliable,
                0,
                43,
                CompactCodecSection.Reset(GameDataCodec.ZstdStream, 1, batch: true),
                bodies[0]
            );
            FrameTranslation translated = pipeline.Feed(frame);
            Assert.That(translated.HasViolation, Is.False, translated.Violation.Diagnostic);
            List<PollEvent> events = Events(translated);
            Assert.That(events, Has.Count.EqualTo(3));
            Assert.That(Text(events[0]), Is.EqualTo("{\"a\":1}"));
            Assert.That(Text(events[1]), Is.EqualTo("[]"));
            Assert.That(Text(events[2]), Is.EqualTo(" 3 "));
            foreach (PollEvent pollEvent in events)
            {
                Assert.That(pollEvent.Kind, Is.EqualTo(PollEventKind.GameData));
                Assert.That(pollEvent.GameData.Seq, Is.EqualTo(43ul));
                Assert.That(pollEvent.GameData.FromPlayer, Is.EqualTo(PlayerB));
            }

            // The stamp counted once: the next frame is seq 44.
            Assert.That(
                pipeline
                    .Feed(
                        ServerFrame(
                            GameDataFormatToken.Json,
                            GameDataClass.Reliable,
                            0,
                            44,
                            null,
                            Encoding.ASCII.GetBytes("1")
                        )
                    )
                    .HasViolation,
                Is.False
            );
        }

        [Test]
        public void AnyCodecFrameWithoutNegotiatedCodecsIsARepresentationViolation()
        {
            Pipeline pipeline = new Pipeline(codecs: false);
            byte[] frame = ServerFrame(
                GameDataFormatToken.MessagePack,
                GameDataClass.Reliable,
                0,
                43,
                CompactCodecSection.Plain(GameDataCodec.Zstd),
                ZstdBody(Repetitive(100))
            );
            FrameTranslation translated = pipeline.Feed(frame);
            Assert.That(
                translated.Violation.Diagnostic,
                Is.EqualTo(
                    "delivery accountability violation: compact frame representation carried a codec section, but game_data_codecs was not negotiated"
                )
            );
            Assert.That(translated.HasEvent, Is.False);

            // So is a missing codec byte: the X bit names a codec section.
            Assert.That(
                pipeline.Feed(new byte[] { 0x84, 0x01, 0x2b }).Violation.Diagnostic,
                Does.EndWith("an invalid codec section (compact frame has no codec)")
            );
        }

        [Test]
        public void ACodecThisConnectionDidNotAcceptIsARepresentationViolation()
        {
            Pipeline pipeline = new Pipeline(accepted: Only(GameDataCodec.ZstdStream));
            byte[] frame = ServerFrame(
                GameDataFormatToken.MessagePack,
                GameDataClass.Reliable,
                0,
                43,
                CompactCodecSection.Plain(GameDataCodec.Zstd),
                ZstdBody(Repetitive(100))
            );
            Assert.That(
                pipeline.Feed(frame).Violation.Diagnostic,
                Does.EndWith("codec id 0, which this connection did not negotiate")
            );
        }

        [Test]
        public void AnInvalidCodecSectionIsAViolationThatTheDisconnectPolicyEnforces()
        {
            byte[] streamOnLatest = { 0x85, 0x01, 0x2b, 0x07, 0x20, 0x00 };
            Pipeline observe = new Pipeline(policy: DeliveryViolationPolicy.Observe);
            FrameTranslation translated = observe.Feed(streamOnLatest);
            Assert.That(
                translated.Violation.Diagnostic,
                Is.EqualTo(
                    "delivery accountability violation: compact frame representation carried an invalid codec section (a stateful codec needs a reliable broadcast frame)"
                )
            );
            Assert.That(
                translated.HasEvent,
                Is.False,
                "the payload never surfaces, under every policy"
            );
            Assert.That(translated.IsClose, Is.False);

            Pipeline disconnect = new Pipeline(policy: DeliveryViolationPolicy.Disconnect);
            Assert.That(disconnect.Feed(streamOnLatest).IsClose, Is.True);
        }

        [Test]
        public void ACorruptBodySurfacesDecodeFailedAndStillCountsItsSeq()
        {
            Pipeline pipeline = new Pipeline();
            byte[] body = { 0x28, 0xb5, 0x2f, 0xfd, 0x00, 0x01 };
            byte[] frame = ServerFrame(
                GameDataFormatToken.MessagePack,
                GameDataClass.Reliable,
                0,
                43,
                CompactCodecSection.Plain(GameDataCodec.Zstd),
                body
            );
            FrameTranslation translated = pipeline.Feed(frame);
            Assert.That(translated.HasViolation, Is.False);
            Assert.That(translated.Event.Kind, Is.EqualTo(PollEventKind.DecodeFailed));
            Assert.That(translated.Event.Error, Is.EqualTo(DecodeError.CodecBody));
            Assert.That(translated.Event.ErrorOffset, Is.EqualTo(frame.Length - body.Length));
            Assert.That(
                pipeline.Gate.TryTakeCodecResync(0, out _),
                Is.False,
                "a zstd failure starts no recovery"
            );

            // The failed frame's seq is spent: a replay is a duplicate.
            Assert.That(
                pipeline.Feed(frame).Violation.Diagnostic,
                Does.Contain("duplicate/backward")
            );

            // A JSON frame whose decoded message is not JSON names the JSON reason.
            byte[] notJson = ServerFrame(
                GameDataFormatToken.Json,
                GameDataClass.Reliable,
                0,
                44,
                CompactCodecSection.Plain(GameDataCodec.Zstd),
                ZstdBody(Encoding.ASCII.GetBytes("{\"x\":}"))
            );
            FrameTranslation json = pipeline.Feed(notJson);
            Assert.That(json.Event.Kind, Is.EqualTo(PollEventKind.DecodeFailed));
            Assert.That(json.Event.Error, Is.EqualTo(DecodeError.InvalidToken));
        }

        [Test]
        public void AFailedStreamBodyRecoversThroughAResyncAndTheSendersNextReset()
        {
            Pipeline pipeline = new Pipeline();
            List<byte[]> bodies = StreamBodies(Repetitive(100), Repetitive(90), Repetitive(80));
            Assert.That(
                pipeline.Feed(StreamFrame(43, 1, bodies[0])).Event.Kind,
                Is.EqualTo(PollEventKind.GameData)
            );

            // A corrupt continuation (a reserved zstd block type) cannot decode.
            FrameTranslation failed = pipeline.Feed(
                StreamFrame(44, null, new byte[] { 0xff, 0xff, 0xff, 0xff })
            );
            Assert.That(
                failed.Event.Kind,
                Is.EqualTo(PollEventKind.DecodeFailed),
                failed.Violation.Diagnostic
            );
            Assert.That(failed.Event.Error, Is.EqualTo(DecodeError.CodecBody));
            Assert.That(pipeline.Gate.TryTakeCodecResync(1000, out uint index), Is.True);
            Assert.That(index, Is.EqualTo(1u));
            Assert.That(pipeline.Gate.NextCodecDeadline(), Is.EqualTo(2000));

            // Until the sender resets, its stream frames surface nothing, and their stamps still count.
            FrameTranslation ignored = pipeline.Feed(StreamFrame(45, null, bodies[1]));
            Assert.That(ignored.HasEvent || ignored.HasViolation, Is.False);
            Assert.That(pipeline.Gate.TryTakeCodecResync(1999, out _), Is.False);
            Assert.That(
                pipeline.Gate.TryTakeCodecResync(2000, out index),
                Is.True,
                "the request repeats after a second"
            );

            List<byte[]> fresh = StreamBodies(Repetitive(70));
            FrameTranslation reset = pipeline.Feed(StreamFrame(46, 1, fresh[0]));
            Assert.That(
                reset.Event.Kind,
                Is.EqualTo(PollEventKind.GameData),
                reset.Violation.Diagnostic
            );
            Assert.That(reset.Event.GameData.Payload.ToArray(), Is.EqualTo(Repetitive(70)));
            Assert.That(pipeline.Gate.NextCodecDeadline(), Is.Null);
        }

        [Test]
        public void AReplayedStreamFrameNeverReachesTheDecoder()
        {
            Pipeline pipeline = new Pipeline(policy: DeliveryViolationPolicy.Observe);
            List<byte[]> bodies = StreamBodies(Repetitive(100), Repetitive(90));
            byte[] first = StreamFrame(43, 1, bodies[0]);
            Assert.That(pipeline.Feed(first).Event.Kind, Is.EqualTo(PollEventKind.GameData));

            FrameTranslation replay = pipeline.Feed(first);
            Assert.That(replay.Violation.Diagnostic, Does.Contain("duplicate/backward"));
            Assert.That(replay.HasEvent, Is.False);

            // The stream survived the replay.
            FrameTranslation next = pipeline.Feed(StreamFrame(44, null, bodies[1]));
            Assert.That(
                next.Event.Kind,
                Is.EqualTo(PollEventKind.GameData),
                next.Violation.Diagnostic
            );
            Assert.That(next.Event.GameData.Payload.ToArray(), Is.EqualTo(Repetitive(90)));
            Assert.That(pipeline.Gate.TryTakeCodecResync(0, out _), Is.False);
        }

        [Test]
        public void OnlyAnUnsupportedFormatGapStartsAStreamRecovery()
        {
            Pipeline pipeline = new Pipeline();
            List<byte[]> bodies = StreamBodies(Repetitive(100));
            Assert.That(
                pipeline.Feed(StreamFrame(43, 1, bodies[0])).Event.Kind,
                Is.EqualTo(PollEventKind.GameData)
            );

            FrameTranslation volatileGap = pipeline.FeedText(
                GapReport(44, 44, "volatile_dropped", volatileDropped: 1)
            );
            Assert.That(volatileGap.HasViolation, Is.False, volatileGap.Violation.Diagnostic);
            Assert.That(pipeline.Gate.TryTakeCodecResync(0, out _), Is.False);

            FrameTranslation withheld = pipeline.FeedText(
                GapReport(45, 45, "unsupported_format", volatileDropped: 1, reliableUnsupported: 1)
            );
            Assert.That(
                withheld.HasViolation,
                Is.False,
                withheld.Violation.Diagnostic + withheld.Event.Diagnostic
            );
            Assert.That(pipeline.Gate.TryTakeCodecResync(0, out uint index), Is.True);
            Assert.That(index, Is.EqualTo(1u));
        }

        [Test]
        public void ARefusedDeliveryReportStartsNoStreamRecovery()
        {
            Pipeline pipeline = new Pipeline(policy: DeliveryViolationPolicy.Observe);
            List<byte[]> bodies = StreamBodies(Repetitive(100));
            Assert.That(
                pipeline.Feed(StreamFrame(43, 1, bodies[0])).Event.Kind,
                Is.EqualTo(PollEventKind.GameData)
            );

            // An inverted gap range: the engine refuses the report, and Observe keeps going.
            FrameTranslation refused = pipeline.FeedText(
                GapReport(46, 45, "unsupported_format", reliableUnsupported: 1)
            );
            Assert.That(refused.HasViolation, Is.True);
            Assert.That(refused.IsClose, Is.False);
            Assert.That(pipeline.Gate.TryTakeCodecResync(0, out _), Is.False);
            Assert.That(pipeline.Gate.Codecs.InRecovery(1), Is.False);

            // The same gap in an accepted report starts the recovery.
            FrameTranslation accepted = pipeline.FeedText(
                GapReport(45, 46, "unsupported_format", reliableUnsupported: 2)
            );
            Assert.That(accepted.HasViolation, Is.False, accepted.Violation.Diagnostic);
            Assert.That(pipeline.Gate.TryTakeCodecResync(0, out uint index), Is.True);
            Assert.That(index, Is.EqualTo(1u));
        }

        [Test]
        public void AStaleLeaveKeepsTheLivePlayerInTheCodecSelection()
        {
            Pipeline pipeline = new Pipeline(policy: DeliveryViolationPolicy.Observe);
            byte[] payload = Repetitive(200);
            pipeline.FeedText(
                "{\"type\": \"PlayerJoined\", \"data\": {\"player\": "
                    + PlayerJson("00000000-0000-0000-0000-00000000000c", 2, "[0, 1]")
                    + "}}"
            );

            // The peer reconnects as a new incarnation (index 3) without codecs: no codec fits the room.
            string reconnected =
                "{\"id\": \""
                + Peer
                + "\", \"name\": \"p\", \"is_authority\": false, \"is_ready\": false, "
                + "\"epoch\": 2, \"seq\": 0, \"sender_index\": 3}";
            FrameTranslation back = pipeline.FeedText(
                "{\"type\": \"PlayerReconnected\", \"data\": {\"player_id\": \""
                    + Peer
                    + "\", \"epoch\": 2, \"sender_index\": 3, \"player\": "
                    + reconnected
                    + "}}"
            );
            Assert.That(back.HasViolation, Is.False, back.Violation.Diagnostic);
            Assert.That(
                Header(pipeline.Gate.FrameBinaryGameData(payload, GameDataClass.Reliable, 0)),
                Is.EqualTo("04")
            );

            // A leave of the old incarnation (index 1) keeps the live peer (index 3) in the selection.
            FrameTranslation old = pipeline.FeedText(LeftWire(1, 42));
            Assert.That(old.HasViolation, Is.False, old.Violation.Diagnostic);
            Assert.That(
                Header(pipeline.Gate.FrameBinaryGameData(payload, GameDataClass.Reliable, 0)),
                Is.EqualTo("04"),
                "the live peer decodes no codec"
            );

            // Once the new incarnation sends, a late repeat of that leave is refused; the peer still counts.
            CompactGameDataFrame fromNew = CompactGameDataFrame.ServerBroadcast(
                GameDataFormatToken.MessagePack,
                GameDataClass.Reliable,
                0,
                3,
                1,
                new byte[] { 0x90 }
            );
            ArrayBufferWriter<byte> wire = new ArrayBufferWriter<byte>();
            Assert.That(fromNew.TryEncodeServer(wire, out _), Is.True);
            FrameTranslation sent = pipeline.Feed(wire.WrittenSpan.ToArray());
            Assert.That(sent.HasViolation, Is.False, sent.Violation.Diagnostic);
            FrameTranslation stale = pipeline.FeedText(LeftWire(1, 42));
            Assert.That(stale.HasViolation, Is.True, "the engine refuses the stale leave");
            Assert.That(stale.IsClose, Is.False);
            Assert.That(
                Header(pipeline.Gate.FrameBinaryGameData(payload, GameDataClass.Reliable, 0)),
                Is.EqualTo("04"),
                "the live peer still decodes no codec"
            );
        }

        [Test]
        public void ARefusedStaleAnnouncementKeepsTheLiveIncarnation()
        {
            Pipeline pipeline = new Pipeline(policy: DeliveryViolationPolicy.Observe);
            byte[] payload = Repetitive(200);

            // The peer reconnects as index 3 without codecs and sends: epoch 1 is now stale.
            FrameTranslation back = pipeline.FeedText(ReconnectedWire(2, 3, null));
            Assert.That(back.HasViolation, Is.False, back.Violation.Diagnostic);
            FrameTranslation sent = pipeline.Feed(PlainFrame(3, 1));
            Assert.That(sent.HasViolation, Is.False, sent.Violation.Diagnostic);
            Assert.That(
                Header(pipeline.Gate.FrameBinaryGameData(payload, GameDataClass.Reliable, 0)),
                Is.EqualTo("04")
            );

            // A stale join and a stale reconnect of epoch 1 with codecs: the engine refuses both.
            FrameTranslation joined = pipeline.FeedText(
                "{\"type\": \"PlayerJoined\", \"data\": {\"player\": "
                    + PlayerJson(Peer, 5, "[0, 1]")
                    + "}}"
            );
            Assert.That(joined.HasViolation, Is.True, "the engine refuses the stale join");
            Assert.That(joined.Event.Kind, Is.EqualTo(PollEventKind.PlayerJoined));
            FrameTranslation reconnected = pipeline.FeedText(ReconnectedWire(1, 6, "[0, 1]"));
            Assert.That(
                reconnected.HasViolation,
                Is.True,
                "the engine refuses the stale reconnect"
            );
            Assert.That(reconnected.Event.Kind, Is.EqualTo(PollEventKind.PlayerReconnected));

            // Observe surfaces them, but neither changes the table or the codec state.
            Assert.That(pipeline.Gate.SenderIndexes.LiveIndex(PlayerB), Is.EqualTo(3u));
            Assert.That(pipeline.Gate.SenderIndexes.Contains(5), Is.False);
            Assert.That(pipeline.Gate.SenderIndexes.Contains(6), Is.False);
            Assert.That(
                Header(pipeline.Gate.FrameBinaryGameData(payload, GameDataClass.Reliable, 0)),
                Is.EqualTo("04"),
                "the live peer decodes no codec"
            );
            FrameTranslation next = pipeline.Feed(PlainFrame(3, 2));
            Assert.That(next.HasViolation, Is.False, next.Violation.Diagnostic);
            Assert.That(next.Event.Kind, Is.EqualTo(PollEventKind.GameData));
        }

        [Test]
        public void AnAcceptedNewIncarnationUpdatesTheTableAndTheCodecs()
        {
            Pipeline pipeline = new Pipeline(policy: DeliveryViolationPolicy.Observe);
            byte[] payload = Repetitive(200);

            // A reconnect without codecs supersedes index 1, and no codec fits the room.
            FrameTranslation first = pipeline.FeedText(ReconnectedWire(2, 3, null));
            Assert.That(first.HasViolation, Is.False, first.Violation.Diagnostic);
            Assert.That(pipeline.Gate.SenderIndexes.LiveIndex(PlayerB), Is.EqualTo(3u));
            Assert.That(
                pipeline.Gate.SenderIndexes.StatusOf(1),
                Is.EqualTo(SenderIndexStatus.Superseded)
            );
            Assert.That(
                Header(pipeline.Gate.FrameBinaryGameData(payload, GameDataClass.Reliable, 0)),
                Is.EqualTo("04")
            );

            // A new codec player joins, and the peer reconnects again with codecs: the stream resets.
            FrameTranslation joined = pipeline.FeedText(
                "{\"type\": \"PlayerJoined\", \"data\": {\"player\": "
                    + PlayerJson("00000000-0000-0000-0000-00000000000c", 4, "[0, 1]")
                    + "}}"
            );
            Assert.That(joined.HasViolation, Is.False, joined.Violation.Diagnostic);
            FrameTranslation second = pipeline.FeedText(ReconnectedWire(3, 5, "[0, 1]"));
            Assert.That(second.HasViolation, Is.False, second.Violation.Diagnostic);
            Assert.That(
                pipeline.Gate.SenderIndexes.StatusOf(4),
                Is.EqualTo(SenderIndexStatus.Live)
            );
            Assert.That(pipeline.Gate.SenderIndexes.LiveIndex(PlayerB), Is.EqualTo(5u));
            Assert.That(
                pipeline.Gate.SenderIndexes.StatusOf(3),
                Is.EqualTo(SenderIndexStatus.Superseded)
            );
            Assert.That(
                Header(pipeline.Gate.FrameBinaryGameData(payload, GameDataClass.Reliable, 0)),
                Is.EqualTo("8430")
            );
        }

        [Test]
        public void ARefusedLeaveKeepsTheLiveIncarnation()
        {
            Pipeline pipeline = new Pipeline(policy: DeliveryViolationPolicy.Observe);
            List<byte[]> bodies = StreamBodies(Repetitive(100), Repetitive(100));
            Assert.That(
                pipeline.Feed(StreamFrame(43, 1, bodies[0])).Event.Kind,
                Is.EqualTo(PollEventKind.GameData)
            );

            // A leave of the live epoch whose final_seq moved backward: the engine refuses it.
            FrameTranslation refused = pipeline.FeedText(LeftWire(1, 40));
            Assert.That(refused.HasViolation, Is.True, "the engine refuses the leave");
            Assert.That(refused.IsClose, Is.False);
            Assert.That(refused.Event.Kind, Is.EqualTo(PollEventKind.PlayerLeft));
            Assert.That(
                pipeline.Gate.SenderIndexes.StatusOf(1),
                Is.EqualTo(SenderIndexStatus.Live)
            );

            // The live incarnation's next stream frame still resolves and decodes.
            FrameTranslation next = pipeline.Feed(StreamFrame(44, null, bodies[1]));
            Assert.That(next.HasViolation, Is.False, next.Violation.Diagnostic);
            Assert.That(next.Event.Kind, Is.EqualTo(PollEventKind.GameData));

            // Its stream can still recover: an accepted unsupported_format gap starts a recovery.
            FrameTranslation gap = pipeline.FeedText(
                GapReport(45, 46, "unsupported_format", reliableUnsupported: 2)
            );
            Assert.That(gap.HasViolation, Is.False, gap.Violation.Diagnostic);
            Assert.That(pipeline.Gate.TryTakeCodecResync(0, out uint index), Is.True);
            Assert.That(index, Is.EqualTo(1u));
        }

        [Test]
        public void APlainFrameThatRetiresAnIndexDropsItsCodecState()
        {
            Pipeline pipeline = new Pipeline();
            List<byte[]> bodies = StreamBodies(Repetitive(100));
            Assert.That(
                pipeline.Feed(StreamFrame(43, 1, bodies[0])).Event.Kind,
                Is.EqualTo(PollEventKind.GameData)
            );
            Assert.That(pipeline.Gate.Codecs.TrackedSenders, Is.EqualTo(1));

            // The peer leaves with one frame still on the way: its index waits for it.
            FrameTranslation left = pipeline.FeedText(LeftWire(1, 44));
            Assert.That(left.HasViolation, Is.False, left.Violation.Diagnostic);
            Assert.That(pipeline.Gate.Codecs.TrackedSenders, Is.EqualTo(1));

            // The last frame is plain: it retires the index, and the codec state goes with it.
            FrameTranslation last = pipeline.Feed(
                ServerFrame(
                    GameDataFormatToken.MessagePack,
                    GameDataClass.Reliable,
                    0,
                    44,
                    null,
                    new byte[] { 0x90 }
                )
            );
            Assert.That(last.HasViolation, Is.False, last.Violation.Diagnostic);
            Assert.That(pipeline.Gate.SenderIndexes.Contains(1), Is.False);
            Assert.That(pipeline.Gate.Codecs.TrackedSenders, Is.Zero);
        }

        [Test]
        public void AResyncRequestRaisesTheNextResetsBasis()
        {
            Pipeline pipeline = new Pipeline();
            Assert.That(
                pipeline
                    .FeedText("{\"type\": \"GameDataCodecResyncRequested\", \"data\": {\"by\": 9}}")
                    .HasEvent,
                Is.False
            );
            Assert.That(pipeline.Gate.Codecs.CurrentResetBasis, Is.EqualTo(9u));
            Assert.That(pipeline.Gate.Codecs.StreamNeedsReset, Is.True);

            FrameTranslation malformed = pipeline.FeedText(
                "{\"type\": \"GameDataCodecResyncRequested\", \"data\": {}}"
            );
            Assert.That(malformed.Event.Kind, Is.EqualTo(PollEventKind.ProtocolViolation));

            Pipeline plain = new Pipeline(codecs: false);
            FrameTranslation unnegotiated = plain.FeedText(
                "{\"type\": \"GameDataCodecResyncRequested\", \"data\": {\"by\": 1}}"
            );
            Assert.That(
                unnegotiated.Event.Diagnostic,
                Is.EqualTo(
                    "lifecycle violation: GameDataCodecResyncRequested arrived without negotiated game_data_codecs"
                )
            );

            Pipeline roomless = new Pipeline(join: false);
            FrameTranslation outside = roomless.FeedText(
                "{\"type\": \"GameDataCodecResyncRequested\", \"data\": {\"by\": 1}}"
            );
            Assert.That(outside.Event.Diagnostic, Does.Contain("outside a player membership"));
        }

        [Test]
        public void AServerErrorResetsTheStream()
        {
            Pipeline pipeline = new Pipeline();
            Assert.That(
                pipeline.Gate.FrameBinaryGameData(Repetitive(100), GameDataClass.Reliable, 0)[1],
                Is.EqualTo(0x30)
            );
            Assert.That(pipeline.Gate.Codecs.StreamNeedsReset, Is.False);
            pipeline.FeedText(
                "{\"type\": \"Error\", \"data\": {\"message\": \"refused\", \"error_code\": \"INVALID_INPUT\"}}"
            );
            Assert.That(pipeline.Gate.Codecs.StreamNeedsReset, Is.True);
        }

        [Test]
        public void TheRoomViewFollowsTheMembershipMessages()
        {
            Pipeline pipeline = new Pipeline();
            byte[] payload = Repetitive(200);
            Assert.That(
                Header(pipeline.Gate.FrameBinaryGameData(payload, GameDataClass.Reliable, 0)),
                Is.EqualTo("8430")
            );

            // A spectator without codecs pauses every codec; its leave brings the stream back with a reset.
            FrameTranslation watched = pipeline.FeedText(NewSpectatorWire(null));
            Assert.That(
                watched.Event.Kind,
                Is.EqualTo(PollEventKind.NewSpectatorJoined),
                watched.Event.Diagnostic
            );
            Assert.That(
                Header(pipeline.Gate.FrameBinaryGameData(payload, GameDataClass.Reliable, 0)),
                Is.EqualTo("04")
            );
            FrameTranslation left = pipeline.FeedText(
                "{\"type\": \"SpectatorDisconnected\", \"data\": {\"spectator_id\": \""
                    + Watcher
                    + "\", \"reason\": \"left\", \"current_spectators\": []}}"
            );
            Assert.That(
                left.Event.Kind,
                Is.EqualTo(PollEventKind.SpectatorDisconnected),
                left.Event.Diagnostic
            );
            Assert.That(
                Header(pipeline.Gate.FrameBinaryGameData(payload, GameDataClass.Reliable, 0)),
                Is.EqualTo("8430")
            );

            // A codec player's join resets with its index as the basis.
            pipeline.FeedText(
                "{\"type\": \"PlayerJoined\", \"data\": {\"player\": "
                    + PlayerJson("00000000-0000-0000-0000-00000000000c", 6, "[0, 1]")
                    + "}}"
            );
            byte[] joined = pipeline.Gate.FrameBinaryGameData(payload, GameDataClass.Reliable, 0);
            Assert.That(Convert.ToHexString(joined, 0, 3), Is.EqualTo("843006"));

            // Leaving the room clears the view: no other member, no codec.
            pipeline.FeedText("{\"type\": \"RoomLeft\", \"data\": null}");
            Assert.That(
                Header(pipeline.Gate.FrameBinaryGameData(payload, GameDataClass.Reliable, 0)),
                Is.EqualTo("04")
            );
        }

        [Test]
        public void OutboundCodecFramesDecodeOnTheOtherSide()
        {
            Pipeline sender = new Pipeline();
            using GameDataCodecs receiver = new GameDataCodecs();
            receiver.Negotiate(GameDataCodecSet.All);
            ulong seq = 1;
            foreach (
                (int length, GameDataClass classification) in new[]
                {
                    (100, GameDataClass.Reliable),
                    (300, GameDataClass.Reliable),
                    (200, GameDataClass.Latest),
                    (10, GameDataClass.Reliable),
                    (1000, GameDataClass.Reliable),
                }
            )
            {
                byte[] payload = Repetitive(length);
                byte[] wire = sender.Gate.FrameBinaryGameData(payload, classification, 3);
                Assert.That(
                    CompactGameDataFrame.TryDecodeClient(
                        wire,
                        out CompactGameDataFrame frame,
                        out CompactFrameRefusal refusal
                    ),
                    Is.True,
                    refusal.ToString()
                );

                // The relay stamps every frame, plain or not: codec frames need not have consecutive seqs.
                ulong frameSeq = seq++;
                if (!frame.HasCodec)
                {
                    Assert.That(frame.Payload.ToArray(), Is.EqualTo(payload));
                    continue;
                }

                Assert.That(wire.Length, Is.LessThan(payload.Length));
                List<ReadOnlyMemory<byte>> messages = new List<ReadOnlyMemory<byte>>();
                Assert.That(
                    receiver.Decode(
                        0,
                        frameSeq,
                        frame.Codec,
                        frame.Payload,
                        GameDataCodecs.DefaultDecodeCap,
                        messages,
                        out CodecFailure failure,
                        out _
                    ),
                    Is.EqualTo(CodecDecodeOutcome.Messages),
                    failure.ToString()
                );
                Assert.That(messages[0].ToArray(), Is.EqualTo(payload));
            }
        }

        /*
            ------------------------------------------------------------------
            Clients
            ------------------------------------------------------------------
        */

        [Test]
        public async Task PollingClientRequestsCodecsAndCompressesItsSends()
        {
            (SignalFishPollingClient client, FakeTransport transport) = await CodecPollingAsync(
                new PollingClientOptions()
            );
            Assert.That(transport.SentText[0], Does.Contain("\"game_data_codecs\": [0, 1]"));
            Assert.That(client.Snapshot.GameDataCodecs, Is.EqualTo(GameDataCodecSet.All));

            byte[] payload = Repetitive(500);
            Assert.That(client.SendBinaryGameData(payload).Accepted, Is.True);
            Assert.That(client.SendBinaryGameData(payload).Accepted, Is.True);
            Assert.That(Header(transport.SentBinary[0]), Is.EqualTo("8430"));
            Assert.That(Header(transport.SentBinary[1]), Is.EqualTo("8420"));
            Assert.That(transport.SentBinary[1].Length, Is.LessThan(30));

            // Off: the handshake asks for none.
            (SignalFishPollingClient off, FakeTransport offTransport) = await CodecPollingAsync(
                new PollingClientOptions().WithGameDataCodecs(false),
                echoCodecs: false
            );
            Assert.That(offTransport.SentText[0], Does.Not.Contain("game_data_codecs"));
            Assert.That(off.Snapshot.GameDataCodecs.IsEmpty, Is.True);
            Assert.That(off.SendBinaryGameData(payload).Accepted, Is.True);
            Assert.That(Header(offTransport.SentBinary[0]), Is.EqualTo("04"));
        }

        [Test]
        public async Task PollingClientKeepsANearLimitIncompressibleSendWithinTheFrameCap()
        {
            (SignalFishPollingClient client, FakeTransport transport) = await CodecPollingAsync(
                new PollingClientOptions(),
                outboundCap: WebSocketTransport.DefaultOutboundCapBytes
            );
            Assert.That(client.SendBinaryGameData(Repetitive(100)).Accepted, Is.True);
            Assert.That(Header(transport.SentBinary[0]), Is.EqualTo("8430"));

            // Without codecs, this payload fits the 64 KiB cap exactly; a stream body would not.
            byte[] payload = Noise(65535);
            Assert.That(client.SendBinaryGameData(payload).Accepted, Is.True);
            Assert.That(client.SendBinaryGameData(Repetitive(100)).Accepted, Is.True);
            for (int poll = 0; poll < 3; poll++)
            {
                client.Poll();
                foreach (PollEvent pollEvent in Drain(client))
                {
                    Assert.That(
                        pollEvent.Kind,
                        Is.Not.EqualTo(PollEventKind.Disconnected),
                        pollEvent.Diagnostic
                    );
                }
            }

            Assert.That(transport.IsConnected, Is.True);
            Assert.That(transport.SentBinary, Has.Count.EqualTo(3));
            Assert.That(transport.SentBinary[1], Has.Length.EqualTo(65536));
            Assert.That(Header(transport.SentBinary[1]), Is.EqualTo("04"));
            Assert.That(transport.SentBinary[1].AsSpan(1).SequenceEqual(payload), Is.True);
            Assert.That(
                Header(transport.SentBinary[2]),
                Is.EqualTo("8430"),
                "the stream resets after a reliable send that skipped it"
            );
        }

        [Test]
        public async Task PollingClientKeepsASendWithinASmallerTransportCap()
        {
            /*
                The client reads the cap from the transport. A 16 KiB cap
                gives a codec body limit of 16,165 bytes; the portable frame
                bound alone gives 65,123.
            */
            const int Cap = 16 * 1024;
            (SignalFishPollingClient client, FakeTransport transport) = await CodecPollingAsync(
                new PollingClientOptions(),
                outboundCap: Cap
            );
            Assert.That(client.SendBinaryGameData(Repetitive(100)).Accepted, Is.True);
            Assert.That(Header(transport.SentBinary[0]), Is.EqualTo("8430"));

            // Without codecs, this payload fits the cap exactly; a stream body would not.
            byte[] payload = Noise(Cap - 1);
            Assert.That(client.SendBinaryGameData(payload).Accepted, Is.True);
            for (int poll = 0; poll < 3; poll++)
            {
                client.Poll();
                foreach (PollEvent pollEvent in Drain(client))
                {
                    Assert.That(
                        pollEvent.Kind,
                        Is.Not.EqualTo(PollEventKind.Disconnected),
                        pollEvent.Diagnostic
                    );
                }
            }

            Assert.That(transport.IsConnected, Is.True);
            Assert.That(transport.SentBinary, Has.Count.EqualTo(2));
            Assert.That(transport.SentBinary[1], Has.Length.EqualTo(Cap));
            Assert.That(Header(transport.SentBinary[1]), Is.EqualTo("04"));
            Assert.That(transport.SentBinary[1].AsSpan(1).SequenceEqual(payload), Is.True);
        }

        [Test]
        public async Task PollingClientSurfacesABatchInOrderAcrossPolls()
        {
            (SignalFishPollingClient client, FakeTransport transport) = await CodecPollingAsync(
                new PollingClientOptions(eventCapacity: 4)
            );
            byte[][] messages = new byte[7][];
            for (int i = 0; i < messages.Length; i++)
            {
                messages[i] = new byte[] { 0x90, (byte)i };
            }

            transport.Enqueue(
                ServerFrame(
                    GameDataFormatToken.MessagePack,
                    GameDataClass.Reliable,
                    0,
                    43,
                    CompactCodecSection.Plain(GameDataCodec.Zstd, batch: true),
                    ZstdBody(Batch(messages))
                ),
                isText: false
            );
            transport.Enqueue(
                ServerFrame(
                    GameDataFormatToken.MessagePack,
                    GameDataClass.Reliable,
                    0,
                    44,
                    null,
                    new byte[] { 0x90, 0x63 }
                ),
                isText: false
            );
            List<byte[]> seen = new List<byte[]>();
            Assert.That(client.Poll(), Is.EqualTo(1), "the batch blocks the next frame");
            Assert.That(client.PendingEventCount, Is.EqualTo(7), "the ring and the backlog");
            for (int poll = 0; poll < 3 && seen.Count < 8; poll++)
            {
                foreach (PollEvent pollEvent in Drain(client))
                {
                    Assert.That(
                        pollEvent.Kind,
                        Is.EqualTo(PollEventKind.GameData),
                        pollEvent.Diagnostic
                    );
                    seen.Add(pollEvent.GameData.Payload.ToArray());
                }

                Assert.That(
                    seen,
                    Has.Count.EqualTo(poll == 0 ? 7 : 8),
                    "one drain takes the batch"
                );
                client.Poll();
            }

            Assert.That(seen, Has.Count.EqualTo(8));
            for (int i = 0; i < messages.Length; i++)
            {
                Assert.That(seen[i], Is.EqualTo(messages[i]));
            }

            Assert.That(
                seen[7],
                Is.EqualTo(new byte[] { 0x90, 0x63 }),
                "the next frame waits for the batch"
            );

            // A teardown behind a backlog queues Disconnected last.
            transport.Enqueue(
                ServerFrame(
                    GameDataFormatToken.MessagePack,
                    GameDataClass.Reliable,
                    0,
                    45,
                    CompactCodecSection.Plain(GameDataCodec.Zstd, batch: true),
                    ZstdBody(Batch(messages))
                ),
                isText: false
            );
            client.Poll();
            await client.DisposeAsync();
            Assert.That(client.PendingEventCount, Is.EqualTo(8));

            // One drain after the dispose, with no poll, gives the batch and then Disconnected.
            List<PollEventKind> kinds = new List<PollEventKind>();
            foreach (PollEvent pollEvent in Drain(client))
            {
                kinds.Add(pollEvent.Kind);
            }

            Assert.That(kinds, Has.Count.EqualTo(8));
            Assert.That(kinds.GetRange(0, 7), Is.All.EqualTo(PollEventKind.GameData));
            Assert.That(kinds[7], Is.EqualTo(PollEventKind.Disconnected));
            Assert.That(client.PendingEventCount, Is.Zero);
        }

        [Test]
        public async Task ABatchBacklogDoesNotCountAsServerSilence()
        {
            VirtualClock clock = new VirtualClock();
            (SignalFishPollingClient client, FakeTransport transport) = await CodecPollingAsync(
                new PollingClientOptions(eventCapacity: 4),
                clock: clock
            );
            byte[][] messages = new byte[7][];
            for (int i = 0; i < messages.Length; i++)
            {
                messages[i] = new byte[] { 0x90, (byte)i };
            }

            byte[] batch = ServerFrame(
                GameDataFormatToken.MessagePack,
                GameDataClass.Reliable,
                0,
                43,
                CompactCodecSection.Plain(GameDataCodec.Zstd, batch: true),
                ZstdBody(Batch(messages))
            );
            transport.Enqueue(batch, isText: false);
            transport.Enqueue(
                ServerFrame(
                    GameDataFormatToken.MessagePack,
                    GameDataClass.Reliable,
                    0,
                    44,
                    null,
                    new byte[] { 0x90, 0x63 }
                ),
                isText: false
            );

            // The game does not drain; a frame waits behind the backlog past the liveness window.
            Assert.That(client.Poll(), Is.EqualTo(1));
            clock.Advance(60_000);
            Assert.That(client.Poll(), Is.Zero);
            Assert.That(client.IsConnected, Is.True, "a waiting frame is not server silence");
            List<PollEvent> events = Drain(client);
            client.Poll();
            events.AddRange(Drain(client));
            Assert.That(events, Has.Count.EqualTo(8));
            Assert.That(
                events[7].GameData.Payload.ToArray(),
                Is.EqualTo(new byte[] { 0x90, 0x63 })
            );

            // With no frame waiting, the backlog does not stop the timeout.
            transport.Enqueue(
                ServerFrame(
                    GameDataFormatToken.MessagePack,
                    GameDataClass.Reliable,
                    0,
                    45,
                    CompactCodecSection.Plain(GameDataCodec.Zstd, batch: true),
                    ZstdBody(Batch(messages))
                ),
                isText: false
            );
            Assert.That(client.Poll(), Is.EqualTo(1));
            clock.Advance(60_000);
            client.Poll();
            Assert.That(client.IsConnected, Is.False);
            List<PollEvent> last = Drain(client);
            Assert.That(last, Has.Count.EqualTo(8));
            Assert.That(last[7].Kind, Is.EqualTo(PollEventKind.Disconnected));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task AConnectionEndBehindABatchBacklogEndsTheSessionAfterTheBatch(
            bool closeFrame
        )
        {
            VirtualClock clock = new VirtualClock();
            (SignalFishPollingClient client, FakeTransport transport) = await CodecPollingAsync(
                new PollingClientOptions(eventCapacity: 4),
                clock: clock
            );
            byte[][] messages = new byte[7][];
            for (int i = 0; i < messages.Length; i++)
            {
                messages[i] = new byte[] { 0x90, (byte)i };
            }

            transport.Enqueue(
                ServerFrame(
                    GameDataFormatToken.MessagePack,
                    GameDataClass.Reliable,
                    0,
                    43,
                    CompactCodecSection.Plain(GameDataCodec.Zstd, batch: true),
                    ZstdBody(Batch(messages))
                ),
                isText: false
            );
            Assert.That(client.Poll(), Is.EqualTo(1));

            // The game does not drain, and the receive behind the backlog completes with a close or fails.
            if (closeFrame)
            {
                transport.Abort(4003);
            }
            else
            {
                transport.FailPendingReceive(4003);
            }

            /*
                The end of the connection is no server activity: the next
                poll ends the session with the close's own code, and no
                liveness window applies.
            */
            Assert.That(client.Poll(), Is.Zero);
            Assert.That(client.IsConnected, Is.False);
            Assert.That(client.Phase, Is.EqualTo(ConnectionPhase.Terminal));

            // The drain emits the whole batch first, then Disconnected.
            List<PollEvent> events = Drain(client);
            Assert.That(events, Has.Count.EqualTo(8));
            for (int i = 0; i < messages.Length; i++)
            {
                Assert.That(events[i].Kind, Is.EqualTo(PollEventKind.GameData));
                Assert.That(events[i].GameData.Payload.ToArray(), Is.EqualTo(messages[i]));
            }

            Assert.That(events[7].Kind, Is.EqualTo(PollEventKind.Disconnected));
            Assert.That(events[7].Close.Code, Is.EqualTo(4003));

            // After the drain the client stays terminal, and nothing more surfaces.
            clock.Advance(60_000);
            Assert.That(client.Poll(), Is.Zero);
            Assert.That(Drain(client), Is.Empty);
            Assert.That(client.IsConnected, Is.False);
        }

        [Test]
        public async Task PollingClientSendsAResyncAndRepeatsItEverySecond()
        {
            VirtualClock clock = new VirtualClock();
            (SignalFishPollingClient client, FakeTransport transport) = await CodecPollingAsync(
                new PollingClientOptions(),
                clock: clock
            );
            int textBefore = transport.SentText.Count;
            List<byte[]> bodies = StreamBodies(Repetitive(100), Repetitive(90));
            transport.Enqueue(StreamFrame(43, null, bodies[1]), isText: false);
            client.Poll();
            List<PollEvent> events = Drain(client);
            Assert.That(events[0].Error, Is.EqualTo(DecodeError.CodecBody));
            Assert.That(transport.SentText, Has.Count.EqualTo(textBefore + 1));
            Assert.That(
                transport.SentText[textBefore],
                Is.EqualTo("{\"type\": \"GameDataCodecResync\", \"data\": {\"sender_index\": 1}}")
            );

            clock.Advance(999);
            client.Poll();
            Assert.That(transport.SentText, Has.Count.EqualTo(textBefore + 1));
            clock.Advance(1);
            client.Poll();
            Assert.That(
                transport.SentText,
                Has.Count.EqualTo(textBefore + 2),
                "the request repeats after a second"
            );
        }

        [Test]
        public async Task AsyncClientFramesCodecSendsAtTransferAndSendsResyncs()
        {
            VirtualClock clock = new VirtualClock();
            FakeTransport transport = new FakeTransport();
            SignalFishClient client = new SignalFishClient(transport, clock);
            await client.ConnectAsync(new Uri("ws://localhost:8080/v2/client"));
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.TransportReady));
            Assert.That(client.SendAuthenticate(Handshake()).Accepted, Is.True);
            EnqueueText(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v2-server-messages.jsonl", "Authenticated")
            );
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.Authenticated));
            EnqueueText(transport, ProtocolInfoWire("[0, 1]", null));
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.ProtocolInfo));
            Assert.That(
                client
                    .SendJoinRoom(new JoinRoomMessage("test_game", "Alice", "ABC123", 4))
                    .Accepted,
                Is.True
            );
            EnqueueText(transport, RoomJoinedWire());
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.RoomJoined));
            Assert.That(client.Snapshot.GameDataCodecs, Is.EqualTo(GameDataCodecSet.All));
            Assert.That(transport.SentText[0], Does.Contain("\"game_data_codecs\": [0, 1]"));

            byte[] payload = Repetitive(500);
            Assert.That(client.SendBinaryGameData(payload).Accepted, Is.True);
            Assert.That(client.SendBinaryGameData(payload).Accepted, Is.True);
            using CancellationTokenSource deadline = new CancellationTokenSource(
                TimeSpan.FromSeconds(60)
            );
            Assert.That(await transport.WaitSentBinaryAsync(2, deadline.Token), Is.True);
            Assert.That(Header(transport.SentBinary[0]), Is.EqualTo("8430"));
            Assert.That(Header(transport.SentBinary[1]), Is.EqualTo("8420"));

            // A batch arrives as one event per message; a broken stream asks for a resync.
            transport.Enqueue(
                ServerFrame(
                    GameDataFormatToken.MessagePack,
                    GameDataClass.Reliable,
                    0,
                    43,
                    CompactCodecSection.Plain(GameDataCodec.Zstd, batch: true),
                    ZstdBody(Batch(new byte[] { 1 }, new byte[] { 2 }))
                ),
                isText: false
            );
            Assert.That(
                (await NextAsync(client)).GameData.Payload.ToArray(),
                Is.EqualTo(new byte[] { 1 })
            );
            Assert.That(
                (await NextAsync(client)).GameData.Payload.ToArray(),
                Is.EqualTo(new byte[] { 2 })
            );
            // SentText lists every frame; the wait counts text frames only.
            int framesBefore = transport.SentText.Count;
            int textBefore = framesBefore - transport.SentBinary.Count;
            transport.Enqueue(
                StreamFrame(44, null, StreamBodies(Repetitive(100), Repetitive(90))[1]),
                isText: false
            );
            Assert.That((await NextAsync(client)).Error, Is.EqualTo(DecodeError.CodecBody));
            Assert.That(await transport.WaitSentTextAsync(textBefore + 1, deadline.Token), Is.True);
            Assert.That(
                transport.SentText[framesBefore],
                Is.EqualTo("{\"type\": \"GameDataCodecResync\", \"data\": {\"sender_index\": 1}}")
            );

            await client.DisposeAsync();
        }

        [TestCase(int.MaxValue, 16 * 1024, "04")]
        [TestCase(16 * 1024, int.MaxValue, "8430")]
        public async Task AsyncClientReadsTheFrameCapOfEachReconnectTransport(
            int firstCap,
            int secondCap,
            string expected
        )
        {
            VirtualClock clock = new VirtualClock();
            FakeTransport first = new FakeTransport { OutboundCapBytes = firstCap };
            FakeTransport second = new FakeTransport { OutboundCapBytes = secondCap };
            SignalFishClient client = new SignalFishClient(
                first,
                clock,
                new SignalFishClientOptions(
                    shutdownTimeoutMilliseconds: 0,
                    reconnectPolicy: new ReconnectPolicy(
                        () => second,
                        initialBackoffMilliseconds: 0,
                        maxBackoffMilliseconds: 0
                    ),
                    appId: "codecs",
                    protocolVersion: 3,
                    requestedCapabilities: CompactRequest,
                    gameDataFormat: "message_pack"
                )
            );
            await client.ConnectAsync(new Uri("ws://localhost:8080/v2/client"));
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.TransportReady));
            Assert.That(client.SendAuthenticate(Handshake()).Accepted, Is.True);
            await JoinCodecRoomAsync(client, first);

            // The first transport dies, and the policy installs the second one.
            first.FailPendingReceive(4003);
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.Disconnected));
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.Reconnecting));
            Stopwatch elapsed = Stopwatch.StartNew();
            while (!second.IsConnected && elapsed.ElapsedMilliseconds < 60_000)
            {
                clock.Advance(1);
                await Task.Delay(1);
            }

            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.TransportReady));
            using CancellationTokenSource deadline = new CancellationTokenSource(
                TimeSpan.FromSeconds(60)
            );
            Assert.That(await second.WaitSentTextAsync(1, deadline.Token), Is.True);
            await JoinCodecRoomAsync(client, second);

            // The payload fits the smaller cap without a codec; only the larger cap fits its stream body.
            Assert.That(client.SendBinaryGameData(Noise((16 * 1024) - 1)).Accepted, Is.True);
            Assert.That(await second.WaitSentBinaryAsync(1, deadline.Token), Is.True);
            Assert.That(Header(second.SentBinary[0]), Is.EqualTo(expected));
            Assert.That(second.IsConnected, Is.True);
            await client.DisposeAsync();
        }

        private static DeliveryGate RequestingGate()
        {
            DeliveryGate gate = new DeliveryGate(DeliveryViolationPolicy.Quarantine);
            gate.NoteRequestedFormat("message_pack");
            gate.NoteRequestedCapabilities(CodecRequest);
            return gate;
        }

        private static GameDataCodecSet Only(GameDataCodec codec)
        {
            return GameDataCodecSet.Empty.With(codec);
        }

        private static AuthenticateMessage Handshake()
        {
            return new AuthenticateMessage(
                appId: "codecs",
                gameDataFormat: "message_pack",
                protocolVersion: 3,
                requestedCapabilities: CompactRequest
            );
        }

        private static async Task<(SignalFishPollingClient, FakeTransport)> CodecPollingAsync(
            PollingClientOptions options,
            bool echoCodecs = true,
            VirtualClock? clock = null,
            int outboundCap = int.MaxValue
        )
        {
            FakeTransport transport = new FakeTransport { OutboundCapBytes = outboundCap };
            SignalFishPollingClient client = new SignalFishPollingClient(
                transport,
                clock ?? new VirtualClock(),
                options
            );
            await client.ConnectAsync(new Uri("ws://localhost:8080/v2/client"));
            Drain(client);
            Assert.That(client.SendAuthenticate(Handshake()).Accepted, Is.True);
            EnqueueText(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v2-server-messages.jsonl", "Authenticated")
            );
            EnqueueText(
                transport,
                echoCodecs ? ProtocolInfoWire("[0, 1]", null) : ProtocolInfoWire(null, null)
            );
            EnqueueText(transport, RoomJoinedWire());
            List<PollEvent> events = new List<PollEvent>();
            for (int poll = 0; poll < 5; poll++)
            {
                client.Poll();
                events.AddRange(Drain(client));
            }

            Assert.That(
                events,
                Has.Count.EqualTo(3),
                events.Count > 0 ? events[^1].Diagnostic : null
            );
            Assert.That(events[2].Kind, Is.EqualTo(PollEventKind.RoomJoined));
            return (client, transport);
        }

        private static async Task JoinCodecRoomAsync(
            SignalFishClient client,
            FakeTransport transport
        )
        {
            EnqueueText(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v2-server-messages.jsonl", "Authenticated")
            );
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.Authenticated));
            EnqueueText(transport, ProtocolInfoWire("[0, 1]", null));
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.ProtocolInfo));
            Assert.That(
                client
                    .SendJoinRoom(new JoinRoomMessage("test_game", "Alice", "ABC123", 4))
                    .Accepted,
                Is.True
            );
            EnqueueText(transport, RoomJoinedWire());
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.RoomJoined));
            Assert.That(client.Snapshot.GameDataCodecs, Is.EqualTo(GameDataCodecSet.All));
        }

        private static string ProtocolInfoWire(string? codecs, uint? maxOutbound)
        {
            return "{\"type\": \"ProtocolInfo\", \"data\": "
                + ProtocolInfoData(codecs, maxOutbound)
                + "}";
        }

        private static string ProtocolInfoData(string? codecs, uint? maxOutbound)
        {
            string capabilities = codecs is null
                ? "[\"reconnection\", \"compact_game_data\"]"
                : CodecCapabilities;
            string wire =
                "{\"capabilities\": "
                + capabilities
                + ", \"game_data_formats\": [\"json\", \"message_pack\"], \"protocol_version\": 3, "
                + "\"min_protocol_version\": 2, \"max_protocol_version\": 3, "
                + "\"transports\": [\"websocket\"]";
            if (codecs is not null)
            {
                wire += ", \"game_data_codecs\": " + codecs;
            }

            if (maxOutbound.HasValue)
            {
                wire += ", \"max_outbound_message_size\": " + maxOutbound.GetValueOrDefault();
            }

            return wire + "}";
        }

        private static string PlayerJson(string id, uint index, string? codecs, ulong seq = 0)
        {
            string json =
                "{\"id\": \""
                + id
                + "\", \"name\": \"p\", \"is_authority\": false, "
                + "\"is_ready\": false, \"epoch\": 1, \"seq\": "
                + seq
                + ", \"sender_index\": "
                + index;
            if (codecs is not null)
            {
                json +=
                    ", \"game_data_codecs\": "
                    + codecs
                    + ", \"game_data_format\": \"message_pack\"";
            }

            return json + "}";
        }

        private static string LeftWire(uint epoch, ulong finalSeq)
        {
            return "{\"type\": \"PlayerLeft\", \"data\": {\"player_id\": \""
                + Peer
                + "\", \"epoch\": "
                + epoch
                + ", \"final_seq\": "
                + finalSeq
                + "}}";
        }

        private static string ReconnectedWire(uint epoch, uint index, string? codecs)
        {
            string player =
                "{\"id\": \""
                + Peer
                + "\", \"name\": \"p\", \"is_authority\": false, \"is_ready\": false, "
                + "\"epoch\": "
                + epoch
                + ", \"seq\": 0, \"sender_index\": "
                + index;
            if (codecs is not null)
            {
                player +=
                    ", \"game_data_codecs\": "
                    + codecs
                    + ", \"game_data_format\": \"message_pack\"";
            }

            return "{\"type\": \"PlayerReconnected\", \"data\": {\"player_id\": \""
                + Peer
                + "\", \"epoch\": "
                + epoch
                + ", \"sender_index\": "
                + index
                + ", \"player\": "
                + player
                + "}}}";
        }

        private static byte[] PlainFrame(uint index, ulong seq)
        {
            CompactGameDataFrame frame = CompactGameDataFrame.ServerBroadcast(
                GameDataFormatToken.MessagePack,
                GameDataClass.Reliable,
                0,
                index,
                seq,
                new byte[] { 0x90 }
            );
            ArrayBufferWriter<byte> output = new ArrayBufferWriter<byte>();
            Assert.That(frame.TryEncodeServer(output, out _), Is.True);
            return output.WrittenSpan.ToArray();
        }

        private static string RoomJoinedWire()
        {
            return "{\"type\": \"RoomJoined\", \"data\": {\"room_id\": "
                + "\"11111111-1111-1111-1111-111111111111\", \"room_code\": \"ABC123\", "
                + "\"player_id\": \""
                + Own
                + "\", "
                + "\"game_name\": \"test_game\", \"max_players\": 4, \"supports_authority\": true, "
                + "\"current_players\": ["
                + PlayerJson(Own, 0, "[0, 1]")
                + ", "
                + PlayerJson(Peer, 1, "[0, 1]", seq: 42)
                + "], \"is_authority\": true, \"lobby_state\": \"waiting\", \"ready_players\": [], "
                + "\"relay_type\": \"matchbox\", \"current_spectators\": []}}";
        }

        private static string NewSpectatorWire(string? codecs)
        {
            string spectator = "{\"id\": \"" + Watcher + "\", \"name\": \"s\"";
            if (codecs is not null)
            {
                spectator +=
                    ", \"sender_index\": 9, \"game_data_codecs\": "
                    + codecs
                    + ", \"game_data_format\": \"message_pack\"";
            }

            spectator += "}";
            return "{\"type\": \"NewSpectatorJoined\", \"data\": {\"spectator\": "
                + spectator
                + ", \"current_spectators\": ["
                + spectator
                + "]}}";
        }

        private static string GapReport(
            ulong fromSeq,
            ulong toSeq,
            string reason,
            int volatileDropped = 0,
            int reliableUnsupported = 0
        )
        {
            return "{\"type\": \"DeliveryReport\", \"data\": {\"per_class\": {"
                + "\"reliable\": {\"delivered\": 0, \"abandoned\": 0, \"unsupported_format\": "
                + reliableUnsupported
                + "}, "
                + "\"latest\": {\"delivered\": 0, \"superseded\": 0, \"dropped_full\": 0, \"abandoned\": 0, \"unsupported_format\": 0}, "
                + "\"volatile\": {\"delivered\": 0, \"dropped\": "
                + volatileDropped
                + ", \"abandoned\": 0, \"unsupported_format\": 0}}, "
                + "\"gaps\": [{\"from_player\": \""
                + Peer
                + "\", \"epoch\": 1, \"from_seq\": "
                + fromSeq
                + ", \"to_seq\": "
                + toSeq
                + ", \"reason\": \""
                + reason
                + "\"}]}}";
        }

        private static byte[] ServerFrame(
            GameDataFormatToken encoding,
            GameDataClass classification,
            uint key,
            ulong seq,
            CompactCodecSection? section,
            byte[] body
        )
        {
            CompactGameDataFrame frame = CompactGameDataFrame.ServerBroadcast(
                encoding,
                classification,
                key,
                1,
                seq,
                body
            );
            if (section.HasValue)
            {
                frame = frame.WithCodec(section.GetValueOrDefault(), body);
            }

            ArrayBufferWriter<byte> output = new ArrayBufferWriter<byte>();
            Assert.That(frame.TryEncodeServer(output, out _), Is.True);
            return output.WrittenSpan.ToArray();
        }

        private static byte[] StreamFrame(ulong seq, uint? basis, byte[] body)
        {
            CompactCodecSection section = basis.HasValue
                ? CompactCodecSection.Reset(GameDataCodec.ZstdStream, basis.GetValueOrDefault())
                : CompactCodecSection.Plain(GameDataCodec.ZstdStream);
            return ServerFrame(
                GameDataFormatToken.MessagePack,
                GameDataClass.Reliable,
                0,
                seq,
                section,
                body
            );
        }

        private static List<byte[]> StreamBodies(params byte[][] payloads)
        {
            using ZstdStreamEncoder encoder = new ZstdStreamEncoder();
            List<byte[]> bodies = new List<byte[]>();
            for (int i = 0; i < payloads.Length; i++)
            {
                Assert.That(
                    encoder.TryEncode(payloads[i], i == 0, out byte[] body, out _),
                    Is.True
                );
                bodies.Add(body);
            }

            return bodies;
        }

        private static byte[] ZstdBody(byte[] payload)
        {
            using ZstdBodyEncoder encoder = new ZstdBodyEncoder();
            Assert.That(encoder.TryEncode(payload, out byte[] body, out _), Is.True);
            return body;
        }

        private static byte[] Batch(params byte[][] messages)
        {
            ArrayBufferWriter<byte> body = new ArrayBufferWriter<byte>();
            foreach (byte[] message in messages)
            {
                GameDataBatch.Append(body, message);
            }

            return body.WrittenSpan.ToArray();
        }

        private static byte[] Repetitive(int length)
        {
            byte[] pattern = Encoding.ASCII.GetBytes("{\"tick\":1,\"x\":0.5,\"y\":-3.0}");
            byte[] payload = new byte[length];
            for (int i = 0; i < length; i++)
            {
                payload[i] = pattern[i % pattern.Length];
            }

            return payload;
        }

        /// <summary>A payload of <paramref name="length"/> bytes that zstd cannot shrink.</summary>
        private static byte[] Noise(int length)
        {
            uint state = 0x2545_f491;
            byte[] payload = new byte[length];
            for (int i = 0; i < length; i++)
            {
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;
                payload[i] = (byte)state;
            }

            return payload;
        }

        /// <summary>Every character of <paramref name="name"/> as a JSON <c>\\u</c> escape.</summary>
        private static string Escaped(string name)
        {
            StringBuilder escaped = new StringBuilder(name.Length * 6);
            foreach (char c in name)
            {
                escaped.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            }

            return escaped.ToString();
        }

        private static string Header(byte[] wire)
        {
            return (wire[0] & 0x80) != 0
                ? Convert.ToHexString(wire, 0, 2)
                : Convert.ToHexString(wire, 0, 1);
        }

        private static List<PollEvent> Events(in FrameTranslation translated)
        {
            List<PollEvent> events = new List<PollEvent>();
            if (translated.HasEvent)
            {
                events.Add(translated.Event);
            }

            if (translated.MoreEvents is not null)
            {
                events.AddRange(translated.MoreEvents);
            }

            return events;
        }

        private static string Text(in PollEvent pollEvent)
        {
            return Encoding.ASCII.GetString(pollEvent.GameData.Payload.Span);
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
