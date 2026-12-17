namespace SignalFish.Client.Tests.V3
{
    using System;
    using System.Buffers;
    using System.Collections.Generic;
    using System.Text;
    using NUnit.Framework;
    using SignalFish.Client.Core;
    using SignalFish.Client.Polling;
    using SignalFish.Client.Protocol;
    using SignalFish.Client.Transport;
    using SignalFish.Client.V3;

    /// <summary>
    /// Compact game-data frames (#173) through the delivery gate and the
    /// shared frame pipeline: the capability negotiation, the sender-index
    /// lifecycle (snapshot replace, join, departure until
    /// <c>final_seq</c> is covered, reconnect retirement, room change,
    /// bound), the inbound mapping onto <see cref="IncomingGameData"/>,
    /// and every refusal (decode, shape, encoding, unknown index,
    /// lifecycle) under each violation policy.
    /// </summary>
    [TestFixture]
    public sealed class CompactGameDataTests
    {
        private static readonly Guid PlayerA = new Guid("00000000-0000-0000-0000-00000000000a");
        private static readonly Guid PlayerB = new Guid("00000000-0000-0000-0000-00000000000b");
        private static readonly Guid PlayerC = new Guid("00000000-0000-0000-0000-00000000000c");
        private static readonly string[] CanonicalFormats = { "json", "message_pack" };
        private static readonly string[] CompactRequest = { "compact_game_data" };
        private static readonly string[] CompactEcho =
        {
            "reconnection",
            "spectators",
            "authority",
            "compact_game_data",
        };
        private static readonly byte[] MessagePackPayload = { 0x81, 0xa1, 0x78, 0x01 };
        private static readonly byte[] JsonPayload = Encoding.ASCII.GetBytes("{\"x\":1}");

        /*
            ------------------------------------------------------------------
            Negotiation
            ------------------------------------------------------------------
        */

        [Test]
        public void CompactNegotiatesOnlyOnAV3EchoOfARequest()
        {
            DeliveryGate gate = CompactGate();
            Assert.That(gate.IsCompactGameDataNegotiated, Is.True);

            DeliveryGate notEchoed = new DeliveryGate(DeliveryViolationPolicy.Quarantine);
            notEchoed.NoteRequestedCapabilities(CompactRequest);
            Assert.That(notEchoed.OnProtocolInfo(3, CanonicalFormats, null, out _), Is.True);
            Assert.That(notEchoed.IsCompactGameDataNegotiated, Is.False);

            gate.ObserveTerminal();
            Assert.That(gate.IsCompactGameDataNegotiated, Is.False);
            Assert.That(gate.SenderIndexes.Count, Is.EqualTo(0));
        }

        [Test]
        public void UnrequestedEchoIsALifecycleViolation()
        {
            DeliveryGate gate = new DeliveryGate(DeliveryViolationPolicy.Quarantine);
            Assert.That(
                gate.OnProtocolInfo(3, CanonicalFormats, CompactEcho, out string? refusal),
                Is.False
            );
            Assert.That(
                refusal,
                Is.EqualTo(
                    "lifecycle violation: ProtocolInfo enabled unrequested compact_game_data"
                )
            );
            Assert.That(gate.IsCompactGameDataNegotiated, Is.False);
        }

        [Test]
        public void EchoBelowV3IsALifecycleViolation()
        {
            DeliveryGate gate = new DeliveryGate(DeliveryViolationPolicy.Quarantine);
            gate.NoteRequestedCapabilities(CompactRequest);
            Assert.That(
                gate.OnProtocolInfo(2, CanonicalFormats, CompactEcho, out string? refusal),
                Is.False
            );
            Assert.That(refusal, Does.Contain("compact_game_data below protocol v3"));
        }

        [Test]
        public void UnrequestedEchoFrameNeverApplies()
        {
            DeliveryGate gate = new DeliveryGate(DeliveryViolationPolicy.Observe);
            string wire =
                "{\"type\":\"ProtocolInfo\",\"data\":{\"capabilities\":[\"compact_game_data\"],"
                + "\"game_data_formats\":[\"json\",\"message_pack\"],\"protocol_version\":3,"
                + "\"min_protocol_version\":2,\"max_protocol_version\":3,"
                + "\"transports\":[\"websocket\"]}}";
            FrameTranslation translated = Feed(gate, Encoding.UTF8.GetBytes(wire), text: true);
            Assert.That(translated.HasFact, Is.False);
            Assert.That(translated.Event.Kind, Is.EqualTo(PollEventKind.ProtocolViolation));
            Assert.That(translated.Event.Diagnostic, Does.Contain("unrequested compact_game_data"));
        }

        [Test]
        public void RepeatedProtocolInfoRevalidatesTheCompactEcho()
        {
            DeliveryGate gate = CompactGate();
            byte[] frame = Server(
                GameDataFormatToken.Json,
                GameDataClass.Reliable,
                0,
                1,
                43,
                JsonPayload
            );
            Assert.That(Feed(gate, frame).HasViolation, Is.False);

            Assert.That(
                gate.OnProtocolInfo(3, CanonicalFormats, CompactEcho, out string? repeat),
                Is.True,
                repeat
            );
            Assert.That(gate.SenderIndexes.Count, Is.EqualTo(2), "the table survived the repeat");
            Assert.That(
                Feed(gate, frame).Violation.Diagnostic,
                Does.Contain("duplicate/backward"),
                "the engine kept its cursors"
            );

            Assert.That(
                gate.OnProtocolInfo(3, CanonicalFormats, null, out string? dropped),
                Is.False
            );
            Assert.That(dropped, Does.Contain("changed compact_game_data"));
            Assert.That(gate.IsCompactGameDataNegotiated, Is.True);

            DeliveryGate plain = new DeliveryGate(DeliveryViolationPolicy.Quarantine);
            Assert.That(plain.OnProtocolInfo(3, CanonicalFormats, null, out _), Is.True);
            Assert.That(
                plain.OnProtocolInfo(3, CanonicalFormats, CompactEcho, out string? unrequested),
                Is.False
            );
            Assert.That(unrequested, Does.Contain("unrequested compact_game_data"));
            Assert.That(plain.IsCompactGameDataNegotiated, Is.False);

            DeliveryGate v2 = new DeliveryGate(DeliveryViolationPolicy.Quarantine);
            v2.NoteRequestedCapabilities(CompactRequest);
            Assert.That(v2.OnProtocolInfo(2, CanonicalFormats, null, out _), Is.True);
            Assert.That(
                v2.OnProtocolInfo(2, CanonicalFormats, CompactEcho, out string? below),
                Is.False
            );
            Assert.That(below, Does.Contain("below protocol v3"));
            Assert.That(v2.IsCompactGameDataNegotiated, Is.False);
        }

        [Test]
        public void RequestAfterNegotiationIsIgnored()
        {
            DeliveryGate gate = new DeliveryGate(DeliveryViolationPolicy.Quarantine);
            Assert.That(gate.OnProtocolInfo(3, CanonicalFormats, null, out _), Is.True);
            gate.NoteRequestedCapabilities(CompactRequest);
            Assert.That(gate.IsCompactGameDataNegotiated, Is.False);

            /* A later ProtocolInfo with another version settles negotiation
               again; the late note must not count as a request then. */
            Assert.That(gate.OnProtocolInfo(2, CanonicalFormats, null, out _), Is.True);
            Assert.That(
                gate.OnProtocolInfo(3, CanonicalFormats, CompactEcho, out string? refusal),
                Is.False
            );
            Assert.That(refusal, Does.Contain("unrequested compact_game_data"));
            Assert.That(gate.IsCompactGameDataNegotiated, Is.False);
        }

        /*
            ------------------------------------------------------------------
            Inbound mapping
            ------------------------------------------------------------------
        */

        [Test]
        public void JsonFrameSurfacesAsReliableGameData()
        {
            DeliveryGate gate = CompactGate();
            FrameTranslation translated = Feed(
                gate,
                Server(GameDataFormatToken.Json, GameDataClass.Reliable, 0, 1, 43, JsonPayload)
            );

            Assert.That(translated.HasViolation, Is.False, translated.Violation.Diagnostic);
            Assert.That(translated.Event.Kind, Is.EqualTo(PollEventKind.GameData));
            IncomingGameData data = translated.Event.GameData;
            Assert.That(data.FromPlayer, Is.EqualTo(PlayerB));
            Assert.That(data.Payload.ToArray(), Is.EqualTo(JsonPayload));
            Assert.That(data.Class, Is.EqualTo(GameDataClass.Reliable));
            Assert.That(data.WireClass, Is.Null, "reliable maps to no class, like the text lane");
            Assert.That(data.WireKey, Is.Null);
            Assert.That(data.Seq, Is.EqualTo(43uL));
            Assert.That(data.Epoch, Is.EqualTo(1u));
        }

        [Test]
        public void BinaryFrameKeepsItsClassAndKey()
        {
            DeliveryGate gate = CompactGate();
            FrameTranslation latest = Feed(
                gate,
                Server(
                    GameDataFormatToken.MessagePack,
                    GameDataClass.Latest,
                    7,
                    1,
                    43,
                    MessagePackPayload
                )
            );
            Assert.That(latest.HasViolation, Is.False, latest.Violation.Diagnostic);
            Assert.That(latest.Event.GameData.Class, Is.EqualTo(GameDataClass.Latest));
            Assert.That(latest.Event.GameData.Key, Is.EqualTo(7u));
            Assert.That(latest.Event.GameData.WireKey, Is.EqualTo(7u));
            Assert.That(latest.Event.GameData.Payload.ToArray(), Is.EqualTo(MessagePackPayload));

            FrameTranslation volatileFrame = Feed(
                gate,
                Server(
                    GameDataFormatToken.MessagePack,
                    GameDataClass.Volatile,
                    0,
                    1,
                    44,
                    MessagePackPayload
                )
            );
            Assert.That(volatileFrame.HasViolation, Is.False, volatileFrame.Violation.Diagnostic);
            Assert.That(volatileFrame.Event.GameData.Class, Is.EqualTo(GameDataClass.Volatile));
            Assert.That(volatileFrame.Event.GameData.WireKey, Is.Null);
        }

        [Test]
        public void CompactAndTextFramesShareOneSeqStream()
        {
            DeliveryGate gate = CompactGate();
            FrameTranslation text = Feed(
                gate,
                Encoding.UTF8.GetBytes(TextGameData(PlayerB, 43)),
                text: true
            );
            Assert.That(text.HasViolation, Is.False, text.Violation.Diagnostic);

            byte[] compact = Server(
                GameDataFormatToken.Json,
                GameDataClass.Reliable,
                0,
                1,
                44,
                JsonPayload
            );
            Assert.That(Feed(gate, compact).HasViolation, Is.False);

            FrameTranslation replay = Feed(gate, compact);
            Assert.That(replay.HasViolation, Is.True);
            Assert.That(replay.Violation.Diagnostic, Does.Contain("duplicate/backward"));
            Assert.That(replay.HasEvent, Is.False);
        }

        [Test]
        public void MalformedFrameSurfacesBoundedDecodeFailed()
        {
            DeliveryGate gate = CompactGate(DeliveryViolationPolicy.Disconnect);
            // Class 11 is a reserved class: a header refusal, never a codec-section one.
            FrameTranslation translated = Feed(gate, new byte[] { 0x03, 0x01, 0x2b });

            Assert.That(translated.IsClose, Is.False, "a decode failure is never a teardown");
            Assert.That(translated.Event.Kind, Is.EqualTo(PollEventKind.DecodeFailed));
            Assert.That(translated.Event.Error, Is.EqualTo(DecodeError.RefusedHeader));
            Assert.That(translated.Event.ErrorOffset, Is.EqualTo(0));
        }

        [Test]
        public void InvalidJsonPayloadSurfacesDecodeFailedAtItsOffset()
        {
            DeliveryGate gate = CompactGate();
            byte[] frame = Server(
                GameDataFormatToken.Json,
                GameDataClass.Reliable,
                0,
                1,
                43,
                Encoding.ASCII.GetBytes("{\"x\":}")
            );
            FrameTranslation translated = Feed(gate, frame);
            Assert.That(translated.Event.Kind, Is.EqualTo(PollEventKind.DecodeFailed));
            Assert.That(translated.Event.Error, Is.EqualTo(DecodeError.InvalidToken));
            Assert.That(translated.Event.ErrorOffset, Is.EqualTo(3 + 5));

            FrameTranslation empty = Feed(
                gate,
                Server(
                    GameDataFormatToken.Json,
                    GameDataClass.Reliable,
                    0,
                    1,
                    43,
                    Array.Empty<byte>()
                )
            );
            Assert.That(empty.Event.Error, Is.EqualTo(DecodeError.Truncated));

            FrameTranslation trailing = Feed(
                gate,
                Server(
                    GameDataFormatToken.Json,
                    GameDataClass.Reliable,
                    0,
                    1,
                    43,
                    Encoding.ASCII.GetBytes(" 1 2 ")
                )
            );
            Assert.That(trailing.Event.Error, Is.EqualTo(DecodeError.TrailingContent));

            FrameTranslation accepted = Feed(
                gate,
                Server(GameDataFormatToken.Json, GameDataClass.Reliable, 0, 1, 43, JsonPayload)
            );
            Assert.That(
                accepted.Event.Kind,
                Is.EqualTo(PollEventKind.GameData),
                "a refused payload never moved the cursor"
            );
        }

        [TestCase(DeliveryViolationPolicy.Quarantine)]
        [TestCase(DeliveryViolationPolicy.Observe)]
        public void AddressedFrameIsARepresentationViolation(DeliveryViolationPolicy policy)
        {
            DeliveryGate gate = CompactGate(policy);
            FrameTranslation translated = Feed(
                gate,
                Encode(
                    CompactGameDataFrame.ServerAddressed(
                        GameDataFormatToken.MessagePack,
                        1,
                        9,
                        MessagePackPayload
                    )
                )
            );
            Assert.That(translated.HasViolation, Is.True);
            Assert.That(
                translated.Violation.Diagnostic,
                Is.EqualTo(
                    "delivery accountability violation: compact frame representation carried"
                        + " an addressed frame, but addressed_binary_game_data was not negotiated"
                )
            );
            Assert.That(translated.HasEvent, Is.False, "the payload never surfaces");
        }

        [Test]
        public void EncodingOutsideTheNegotiationIsARepresentationViolation()
        {
            DeliveryGate gate = CompactGate(DeliveryViolationPolicy.Observe);
            FrameTranslation rkyv = Feed(
                gate,
                Server(GameDataFormatToken.Rkyv, GameDataClass.Reliable, 0, 1, 43, new byte[] { 1 })
            );
            Assert.That(
                rkyv.Violation.Diagnostic,
                Does.EndWith(
                    "enc rkyv, which is neither json nor the negotiated message_pack encoding"
                )
            );
            Assert.That(rkyv.HasEvent, Is.False);

            DeliveryGate jsonOnly = CompactGate(DeliveryViolationPolicy.Observe, format: null);
            FrameTranslation messagePack = Feed(
                jsonOnly,
                Server(
                    GameDataFormatToken.MessagePack,
                    GameDataClass.Reliable,
                    0,
                    1,
                    43,
                    MessagePackPayload
                )
            );
            Assert.That(messagePack.Violation.Diagnostic, Does.Contain("enc message_pack"));
            Assert.That(messagePack.HasEvent, Is.False);

            FrameTranslation json = Feed(
                jsonOnly,
                Server(GameDataFormatToken.Json, GameDataClass.Reliable, 0, 1, 43, JsonPayload)
            );
            Assert.That(
                json.Event.Kind,
                Is.EqualTo(PollEventKind.GameData),
                "a JSON-only compact connection still takes enc=json frames"
            );
        }

        [TestCase(DeliveryViolationPolicy.Quarantine)]
        [TestCase(DeliveryViolationPolicy.Observe)]
        public void UnknownIndexIsAViolationUnderEveryPolicy(DeliveryViolationPolicy policy)
        {
            DeliveryGate gate = CompactGate(policy);
            FrameTranslation translated = Feed(
                gate,
                Server(GameDataFormatToken.Json, GameDataClass.Reliable, 0, 9, 43, JsonPayload)
            );
            Assert.That(
                translated.Violation.Diagnostic,
                Is.EqualTo("lifecycle violation: compact frame names unknown sender_index 9")
            );
            Assert.That(translated.HasEvent, Is.False);
            Assert.That(gate.Quarantined, Is.EqualTo(policy == DeliveryViolationPolicy.Quarantine));
        }

        [Test]
        public void DisconnectPolicyTearsDownOnAnUnknownIndex()
        {
            DeliveryGate gate = CompactGate(DeliveryViolationPolicy.Disconnect);
            FrameTranslation translated = Feed(
                gate,
                Server(GameDataFormatToken.Json, GameDataClass.Reliable, 0, 9, 43, JsonPayload)
            );
            Assert.That(translated.IsClose, Is.True);
            Assert.That(translated.PolicyTeardown, Is.True);
        }

        [Test]
        public void QuarantineSuppressesCompactDataLikeTextData()
        {
            DeliveryGate gate = CompactGate();
            FrameTranslation gap = Feed(
                gate,
                Server(GameDataFormatToken.Json, GameDataClass.Reliable, 0, 1, 45, JsonPayload)
            );
            Assert.That(gap.HasViolation, Is.True);
            Assert.That(gate.Quarantined, Is.True);

            /*
                Seq 43 is the next one after the baseline (42): the refused
                45 moved nothing, so only the quarantine keeps it hidden.
            */
            FrameTranslation healthy = Feed(
                gate,
                Server(GameDataFormatToken.Json, GameDataClass.Reliable, 0, 1, 43, JsonPayload)
            );
            Assert.That(healthy.HasViolation, Is.False, healthy.Violation.Diagnostic);
            Assert.That(healthy.HasEvent, Is.False, "quarantine suppresses later room data");
        }

        [Test]
        public void BinaryBeforeNegotiationStaysALifecycleViolation()
        {
            DeliveryGate gate = new DeliveryGate(DeliveryViolationPolicy.Quarantine);
            gate.NoteRequestedCapabilities(CompactRequest);
            FrameTranslation translated = Feed(
                gate,
                Server(GameDataFormatToken.Json, GameDataClass.Reliable, 0, 1, 43, JsonPayload)
            );
            Assert.That(
                translated.Violation.Diagnostic,
                Does.StartWith("lifecycle violation: binary game data arrived before")
            );
        }

        [Test]
        public void CompactHotPathAllocatesNothing()
        {
            DeliveryGate gate = CompactGate();
            SignalFishStateMachine machine = new SignalFishStateMachine();
            byte[][] frames = new byte[400][];
            for (int i = 0; i < frames.Length; i++)
            {
                frames[i] =
                    i % 2 == 0
                        ? Server(
                            GameDataFormatToken.MessagePack,
                            GameDataClass.Latest,
                            7,
                            1,
                            (ulong)(43 + i),
                            MessagePackPayload
                        )
                        : Server(
                            GameDataFormatToken.Json,
                            GameDataClass.Reliable,
                            0,
                            1,
                            (ulong)(43 + i),
                            JsonPayload
                        );
            }

            long minDelta = long.MaxValue;
            int surfaced = 0;
            for (int pass = 0; pass < 4; pass++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int iteration = 0; iteration < 100; iteration++)
                {
                    byte[] frame = frames[(pass * 100) + iteration];
                    FramePipeline.Translate(
                        new TransportFrame(frame, isText: false),
                        frame.Length,
                        gate,
                        machine,
                        out FrameTranslation translated
                    );
                    if (translated.HasEvent)
                    {
                        surfaced++;
                    }
                }

                long after = GC.GetAllocatedBytesForCurrentThread();
                minDelta = Math.Min(minDelta, after - before);
            }

            Assert.That(surfaced, Is.EqualTo(frames.Length));
            Assert.That(
                minDelta,
                Is.EqualTo(0),
                "compact frames must decode, resolve, and gate without allocating"
            );
        }

        /*
            ------------------------------------------------------------------
            Sender-index lifecycle
            ------------------------------------------------------------------
        */

        [Test]
        public void SnapshotReplacesTheWholeTable()
        {
            DeliveryGate gate = CompactGate(DeliveryViolationPolicy.Observe);
            Assert.That(gate.SenderIndexes.StatusOf(1), Is.EqualTo(SenderIndexStatus.Live));

            GateVerdict verdict = gate.RebaselineSnapshot(
                new List<PlayerInfo> { Player(PlayerA, 1, 0, 10), Player(PlayerC, 1, 0, 11) },
                "SpectatorJoined"
            );
            Assert.That(verdict.Diagnostic, Is.Null);
            Assert.That(gate.SenderIndexes.Count, Is.EqualTo(2));
            Assert.That(gate.SenderIndexes.StatusOf(1), Is.EqualTo(default(SenderIndexStatus)));

            FrameTranslation old = Feed(
                gate,
                Server(GameDataFormatToken.Json, GameDataClass.Reliable, 0, 1, 43, JsonPayload)
            );
            Assert.That(old.Violation.Diagnostic, Does.Contain("unknown sender_index 1"));
            FrameTranslation fresh = Feed(
                gate,
                Server(GameDataFormatToken.Json, GameDataClass.Reliable, 0, 11, 1, JsonPayload)
            );
            Assert.That(fresh.Event.GameData.FromPlayer, Is.EqualTo(PlayerC));
        }

        [Test]
        public void SnapshotWithoutUniqueIndexesNeverApplies()
        {
            DeliveryGate gate = CompactGate(DeliveryViolationPolicy.Observe);
            GateVerdict missing = gate.RebaselineSnapshot(
                new List<PlayerInfo> { Player(PlayerA, 1, 0, 0), Player(PlayerB, 1, 0, null) }
            );
            Assert.That(
                missing.Suppress,
                Is.True,
                "a broken baseline is suppressed even under Observe"
            );
            Assert.That(
                missing.Diagnostic,
                Is.EqualTo(
                    "lifecycle violation: compact RoomJoined player "
                        + PlayerB
                        + " omitted its sender_index"
                )
            );

            GateVerdict shared = gate.RebaselineSnapshot(
                new List<PlayerInfo> { Player(PlayerA, 1, 0, 4), Player(PlayerB, 1, 0, 4) },
                "SpectatorJoined"
            );
            Assert.That(
                shared.Diagnostic,
                Is.EqualTo(
                    "lifecycle violation: compact SpectatorJoined assigns sender_index 4 to more than one player"
                )
            );
            Assert.That(
                gate.SenderIndexes.StatusOf(1),
                Is.EqualTo(SenderIndexStatus.Live),
                "the table kept its baseline"
            );
        }

        [Test]
        public void ObservedSnapshotTheEngineRefusedStillReplacesTheTable()
        {
            /* The engine refuses a snapshot that lists one player twice. Under
               Observe the snapshot still applies, so its indexes resolve, as in
               the Rust SDK; a suppressed snapshot never applies. */
            DeliveryGate observe = CompactGate(DeliveryViolationPolicy.Observe);
            GateVerdict observed = observe.RebaselineSnapshot(
                new List<PlayerInfo> { Player(PlayerB, 1, 0, 10), Player(PlayerB, 1, 0, 11) },
                "SpectatorJoined"
            );
            Assert.That(observed.Diagnostic, Is.Not.Null);
            Assert.That(observed.Suppress, Is.False);
            Assert.That(
                observe.SenderIndexes.StatusOf(10),
                Is.Not.EqualTo(default(SenderIndexStatus))
            );
            FrameTranslation frame = Feed(
                observe,
                Server(GameDataFormatToken.Json, GameDataClass.Reliable, 0, 11, 1, JsonPayload)
            );
            Assert.That(
                frame.Violation.Diagnostic ?? string.Empty,
                Does.Not.Contain("unknown sender_index")
            );
            Assert.That(frame.Event.GameData.FromPlayer, Is.EqualTo(PlayerB));

            DeliveryGate quarantine = CompactGate(DeliveryViolationPolicy.Quarantine);
            GateVerdict suppressed = quarantine.RebaselineSnapshot(
                new List<PlayerInfo> { Player(PlayerB, 1, 0, 10), Player(PlayerB, 1, 0, 11) },
                "SpectatorJoined"
            );
            Assert.That(suppressed.Suppress, Is.True);
            Assert.That(quarantine.SenderIndexes.Count, Is.EqualTo(0));
        }

        [Test]
        public void FrameFromANewerIncarnationRetiresEveryOlderIndex()
        {
            /*
                The engine refuses a snapshot that lists one player at two
                epochs, but under Observe it still applies, so both indexes
                are live. As in Rust's resolve(), the first frame from the
                newer incarnation retires the older index whatever its
                status.
            */
            DeliveryGate gate = CompactGate(DeliveryViolationPolicy.Observe);
            GateVerdict observed = gate.RebaselineSnapshot(
                new List<PlayerInfo> { Player(PlayerB, 1, 0, 10), Player(PlayerB, 2, 0, 11) },
                "SpectatorJoined"
            );
            Assert.That(observed.Suppress, Is.False);
            Assert.That(gate.SenderIndexes.StatusOf(10), Is.EqualTo(SenderIndexStatus.Live));
            Assert.That(gate.SenderIndexes.StatusOf(11), Is.EqualTo(SenderIndexStatus.Live));

            FrameTranslation newer = Feed(
                gate,
                Server(GameDataFormatToken.Json, GameDataClass.Reliable, 0, 11, 1, JsonPayload)
            );
            Assert.That(
                newer.Violation.Diagnostic ?? string.Empty,
                Does.Not.Contain("sender_index")
            );
            Assert.That(
                gate.SenderIndexes.StatusOf(10),
                Is.EqualTo(default(SenderIndexStatus)),
                "the older incarnation's index retired"
            );
            Assert.That(gate.SenderIndexes.StatusOf(11), Is.EqualTo(SenderIndexStatus.Live));

            FrameTranslation older = Feed(
                gate,
                Server(GameDataFormatToken.Json, GameDataClass.Reliable, 0, 10, 1, JsonPayload)
            );
            Assert.That(older.Violation.Diagnostic, Does.Contain("unknown sender_index 10"));
            Assert.That(older.HasEvent, Is.False);
        }

        [Test]
        public void JoinAddsAnIndexAndRefusesReuse()
        {
            DeliveryGate gate = CompactGate(DeliveryViolationPolicy.Observe);
            FrameTranslation joined = Feed(gate, JoinedWire(PlayerC, 1, 5), text: true);
            Assert.That(joined.HasViolation, Is.False, joined.Violation.Diagnostic);
            Assert.That(joined.Event.Kind, Is.EqualTo(PollEventKind.PlayerJoined));
            Assert.That(joined.Event.PlayerJoined.Player.SenderIndex, Is.EqualTo(5u));
            Assert.That(gate.SenderIndexes.StatusOf(5), Is.EqualTo(SenderIndexStatus.Live));

            FrameTranslation repeat = Feed(gate, JoinedWire(PlayerC, 1, 5), text: true);
            Assert.That(
                repeat.Violation.Diagnostic ?? string.Empty,
                Does.Not.Contain("sender_index")
            );

            Guid stranger = new Guid("00000000-0000-0000-0000-00000000000d");
            FrameTranslation reused = Feed(gate, JoinedWire(stranger, 1, 5), text: true);
            Assert.That(
                reused.Violation.Diagnostic,
                Is.EqualTo(
                    "lifecycle violation: compact sender_index 5 already names another incarnation"
                )
            );
            Assert.That(reused.HasEvent, Is.False);

            FrameTranslation missing = Feed(gate, JoinedWire(stranger, 1, null), text: true);
            Assert.That(
                missing.Violation.Diagnostic,
                Does.Contain("PlayerJoined player " + stranger + " omitted its sender_index")
            );
            Assert.That(missing.HasEvent, Is.False);
        }

        [Test]
        public void DepartedIndexResolvesUntilFinalSeqIsCovered()
        {
            DeliveryGate gate = CompactGate();
            Assert.That(
                Feed(
                    gate,
                    Server(GameDataFormatToken.Json, GameDataClass.Reliable, 0, 1, 43, JsonPayload)
                ).HasViolation,
                Is.False
            );
            FrameTranslation left = Feed(gate, LeftWire(PlayerB, 1, 44), text: true);
            Assert.That(left.HasViolation, Is.False, left.Violation.Diagnostic);
            Assert.That(gate.SenderIndexes.StatusOf(1), Is.EqualTo(SenderIndexStatus.Departed));

            FrameTranslation tail = Feed(
                gate,
                Server(GameDataFormatToken.Json, GameDataClass.Reliable, 0, 1, 44, JsonPayload)
            );
            Assert.That(tail.HasViolation, Is.False, tail.Violation.Diagnostic);
            Assert.That(
                tail.HasEvent,
                Is.False,
                "trailing data of a departed incarnation is consumed, not applied"
            );
            Assert.That(
                gate.SenderIndexes.StatusOf(1),
                Is.EqualTo(default(SenderIndexStatus)),
                "the final frame retired the index"
            );

            FrameTranslation after = Feed(
                gate,
                Server(GameDataFormatToken.Json, GameDataClass.Reliable, 0, 1, 45, JsonPayload)
            );
            Assert.That(after.Violation.Diagnostic, Does.Contain("unknown sender_index 1"));
        }

        [Test]
        public void CoveredDepartureRetiresTheIndexAtOnce()
        {
            DeliveryGate gate = CompactGate();
            FrameTranslation left = Feed(gate, LeftWire(PlayerB, 1, 42), text: true);
            Assert.That(left.HasViolation, Is.False, left.Violation.Diagnostic);
            Assert.That(gate.SenderIndexes.StatusOf(1), Is.EqualTo(default(SenderIndexStatus)));
        }

        [Test]
        public void GapReportRetiresADepartedIndex()
        {
            DeliveryGate gate = CompactGate();
            Assert.That(Feed(gate, LeftWire(PlayerB, 1, 44), text: true).HasViolation, Is.False);
            Assert.That(gate.SenderIndexes.StatusOf(1), Is.EqualTo(SenderIndexStatus.Departed));

            FrameTranslation report = Feed(gate, VolatileGapReport(PlayerB, 1, 43, 44), text: true);
            Assert.That(report.HasViolation, Is.False, report.Violation.Diagnostic);
            Assert.That(gate.SenderIndexes.StatusOf(1), Is.EqualTo(default(SenderIndexStatus)));
        }

        [Test]
        public void ReconnectRetiresTheOldIndexAtTheFirstNewIndexFrame()
        {
            DeliveryGate gate = CompactGate();
            FrameTranslation reconnected = Feed(
                gate,
                ReconnectedWire(PlayerB, 2, 7, 7),
                text: true
            );
            Assert.That(reconnected.HasViolation, Is.False, reconnected.Violation.Diagnostic);
            Assert.That(reconnected.Event.PlayerReconnected.SenderIndex, Is.EqualTo(7u));
            Assert.That(gate.SenderIndexes.StatusOf(1), Is.EqualTo(SenderIndexStatus.Superseded));
            Assert.That(gate.SenderIndexes.StatusOf(7), Is.EqualTo(SenderIndexStatus.Live));

            FrameTranslation old = Feed(
                gate,
                Server(GameDataFormatToken.Json, GameDataClass.Reliable, 0, 1, 43, JsonPayload)
            );
            Assert.That(old.HasViolation, Is.False, "the old incarnation keeps its old index");
            Assert.That(
                old.HasEvent,
                Is.False,
                "trailing data of a superseded incarnation is stale"
            );

            FrameTranslation fresh = Feed(
                gate,
                Server(GameDataFormatToken.Json, GameDataClass.Reliable, 0, 7, 1, JsonPayload)
            );
            Assert.That(fresh.HasViolation, Is.False, fresh.Violation.Diagnostic);
            Assert.That(fresh.Event.GameData.FromPlayer, Is.EqualTo(PlayerB));
            Assert.That(fresh.Event.GameData.Epoch, Is.EqualTo(2u));
            Assert.That(gate.SenderIndexes.StatusOf(1), Is.EqualTo(default(SenderIndexStatus)));

            FrameTranslation retired = Feed(
                gate,
                Server(GameDataFormatToken.Json, GameDataClass.Reliable, 0, 1, 44, JsonPayload)
            );
            Assert.That(retired.Violation.Diagnostic, Does.Contain("unknown sender_index 1"));
        }

        [Test]
        public void ReconnectMustNameItsIndex()
        {
            DeliveryGate gate = CompactGate(DeliveryViolationPolicy.Observe);
            FrameTranslation missing = Feed(
                gate,
                ReconnectedWire(PlayerB, 2, null, null),
                text: true
            );
            Assert.That(
                missing.Violation.Diagnostic,
                Is.EqualTo(
                    "lifecycle violation: compact PlayerReconnected for "
                        + PlayerB
                        + " omitted its sender_index"
                )
            );
            Assert.That(missing.HasEvent, Is.False);

            FrameTranslation mismatch = Feed(gate, ReconnectedWire(PlayerB, 2, 7, 8), text: true);
            Assert.That(
                mismatch.Violation.Diagnostic,
                Is.EqualTo(
                    "lifecycle violation: compact PlayerReconnected for "
                        + PlayerB
                        + " carries sender_index 7 but its player snapshot carries 8"
                )
            );
            Assert.That(mismatch.HasEvent, Is.False);

            FrameTranslation reused = Feed(gate, ReconnectedWire(PlayerB, 2, 0, 0), text: true);
            Assert.That(
                reused.Violation.Diagnostic,
                Does.Contain("sender_index 0 already names another incarnation")
            );
            Assert.That(
                gate.SenderIndexes.StatusOf(1),
                Is.EqualTo(SenderIndexStatus.Live),
                "no refused reconnect applied"
            );
        }

        [Test]
        public void RoomExitClearsTheTable()
        {
            DeliveryGate gate = CompactGate();
            FrameTranslation left = Feed(
                gate,
                Encoding.UTF8.GetBytes("{\"type\":\"RoomLeft\"}"),
                text: true
            );
            Assert.That(left.HasFact, Is.True);
            Assert.That(gate.SenderIndexes.Count, Is.EqualTo(0));
            Assert.That(
                gate.IsCompactGameDataNegotiated,
                Is.True,
                "the capability outlives the room"
            );
        }

        [Test]
        public void ReconnectedSnapshotReplacesTheTable()
        {
            DeliveryGate gate = CompactGate();
            List<PlayerInfo> roster = new List<PlayerInfo>
            {
                Player(PlayerA, 2, 0, 20),
                Player(PlayerB, 1, 42, 1),
            };
            GateVerdict verdict = gate.RebaselineReconnected(
                roster,
                new List<SenderWatermark>
                {
                    new SenderWatermark(PlayerA, 2, 0),
                    new SenderWatermark(PlayerB, 1, 42),
                }
            );
            Assert.That(verdict.Diagnostic, Is.Null);
            Assert.That(gate.SenderIndexes.Count, Is.EqualTo(2));
            Assert.That(gate.SenderIndexes.StatusOf(0), Is.EqualTo(default(SenderIndexStatus)));
            Assert.That(gate.SenderIndexes.StatusOf(20), Is.EqualTo(SenderIndexStatus.Live));

            GateVerdict missing = gate.RebaselineReconnected(
                new List<PlayerInfo> { Player(PlayerA, 2, 0, null) },
                new List<SenderWatermark> { new SenderWatermark(PlayerA, 2, 0) }
            );
            Assert.That(missing.Diagnostic, Does.Contain("compact Reconnected player"));
        }

        [Test]
        public void TableEvictsDepartedThenSupersededThenTheLowestIndex()
        {
            Guid superseded = PlayerId(1000);
            Guid departed = PlayerId(1001);
            DeliveryAccountability engine = new DeliveryAccountability(true);
            Assert.That(
                engine.RebaselineSnapshot(
                    new List<SenderBaseline>
                    {
                        new SenderBaseline(superseded, 1, 0),
                        new SenderBaseline(departed, 1, 0),
                    },
                    out string? diagnostic
                ),
                Is.True,
                diagnostic
            );
            Assert.That(engine.NotePlayerLeft(departed, 1, 5, out diagnostic), Is.True, diagnostic);

            SenderIndexTable table = new SenderIndexTable();
            table.Replace(
                new List<PlayerInfo> { Player(superseded, 1, 0, 0), Player(departed, 1, 0, 1) }
            );
            table.Reconnect(superseded, 2, 2, engine);
            table.Leave(departed, 1, engine);
            Assert.That(table.StatusOf(0), Is.EqualTo(SenderIndexStatus.Superseded));
            Assert.That(table.StatusOf(1), Is.EqualTo(SenderIndexStatus.Departed));

            for (uint index = 3; index < SenderIndexTable.MaxEntries; index++)
            {
                table.Join(Player(PlayerId((int)index), 1, 0, index), engine);
            }

            Assert.That(table.Count, Is.EqualTo(SenderIndexTable.MaxEntries));
            table.Join(Player(PlayerId(2000), 1, 0, 600), engine);
            Assert.That(table.Count, Is.EqualTo(SenderIndexTable.MaxEntries));
            Assert.That(
                table.StatusOf(1),
                Is.EqualTo(default(SenderIndexStatus)),
                "departed goes first"
            );
            Assert.That(table.StatusOf(0), Is.EqualTo(SenderIndexStatus.Superseded));

            table.Join(Player(PlayerId(2001), 1, 0, 601), engine);
            Assert.That(
                table.StatusOf(0),
                Is.EqualTo(default(SenderIndexStatus)),
                "superseded goes next"
            );

            table.Join(Player(PlayerId(2002), 1, 0, 602), engine);
            Assert.That(
                table.StatusOf(2),
                Is.EqualTo(default(SenderIndexStatus)),
                "then the lowest index"
            );
            Assert.That(table.StatusOf(602), Is.EqualTo(SenderIndexStatus.Live));
            Assert.That(table.Count, Is.EqualTo(SenderIndexTable.MaxEntries));
        }

        [Test]
        public void SupersededIndexIsDroppedOnceTheSenderIsNoLongerTracked()
        {
            DeliveryAccountability engine = new DeliveryAccountability(true);
            SenderIndexTable table = new SenderIndexTable();
            table.Replace(new List<PlayerInfo> { Player(PlayerB, 1, 0, 1) });
            table.Reconnect(PlayerB, 2, 2, engine);
            Assert.That(table.StatusOf(1), Is.EqualTo(SenderIndexStatus.Superseded));

            Assert.That(
                table.TryResolve(1, engine, out _, out _, out string? diagnostic),
                Is.False
            );
            Assert.That(
                diagnostic,
                Is.EqualTo("lifecycle violation: compact frame names retired sender_index 1")
            );
            Assert.That(table.StatusOf(1), Is.EqualTo(default(SenderIndexStatus)));
        }

        /*
            ------------------------------------------------------------------
            Wire decode
            ------------------------------------------------------------------
        */

        [Test]
        public void SenderIndexDecodesOnPlayerInfoAndPlayerReconnected()
        {
            Assert.That(
                PlayerInfo.TryDecode(
                    Encoding.UTF8.GetBytes(PlayerJson(PlayerB, 2, 0, 4294967295u)),
                    out PlayerInfo player
                ),
                Is.True
            );
            Assert.That(player.SenderIndex, Is.EqualTo(uint.MaxValue));
            Assert.That(
                PlayerInfo.TryDecode(
                    Encoding.UTF8.GetBytes(PlayerJson(PlayerB, 2, 0, null)),
                    out player
                ),
                Is.True
            );
            Assert.That(player.SenderIndex, Is.Null);

            string withNull =
                "{\"id\":\""
                + PlayerB
                + "\",\"name\":\"n\",\"is_authority\":false,\"is_ready\":false,\"sender_index\":null}";
            Assert.That(
                PlayerInfo.TryDecode(Encoding.UTF8.GetBytes(withNull), out player),
                Is.True
            );
            Assert.That(player.SenderIndex, Is.Null);

            string negative = withNull.Replace("null", "-1", StringComparison.Ordinal);
            Assert.That(PlayerInfo.TryDecode(Encoding.UTF8.GetBytes(negative), out _), Is.False);
            string wide = withNull.Replace("null", "4294967296", StringComparison.Ordinal);
            Assert.That(PlayerInfo.TryDecode(Encoding.UTF8.GetBytes(wide), out _), Is.False);
            string repeated = withNull.Replace(
                "null",
                "1,\"sender_index\":2",
                StringComparison.Ordinal
            );
            Assert.That(PlayerInfo.TryDecode(Encoding.UTF8.GetBytes(repeated), out _), Is.False);

            string reconnected =
                "{\"player_id\":\"" + PlayerB + "\",\"epoch\":2,\"sender_index\":9}";
            Assert.That(
                PlayerReconnectedMessage.TryDecode(
                    Encoding.UTF8.GetBytes(reconnected),
                    out PlayerReconnectedMessage message
                ),
                Is.True
            );
            Assert.That(message.SenderIndex, Is.EqualTo(9u));
            Assert.That(message, Is.Not.EqualTo(new PlayerReconnectedMessage(PlayerB, 2)));
            Assert.That(message, Is.EqualTo(new PlayerReconnectedMessage(PlayerB, 2, null, 9)));
        }

        [Test]
        public void SenderIndexTakesPartInEquality()
        {
            PlayerInfo plain = new PlayerInfo(PlayerB, "n", false, false, null, 1, 0);
            PlayerInfo indexed = new PlayerInfo(PlayerB, "n", false, false, null, 1, 0, 3);
            Assert.That(plain.SenderIndex, Is.Null);
            Assert.That(indexed, Is.Not.EqualTo(plain));
            Assert.That(
                indexed,
                Is.EqualTo(new PlayerInfo(PlayerB, "n", false, false, null, 1, 0, 3))
            );
            Assert.That(
                indexed.GetHashCode(),
                Is.EqualTo(new PlayerInfo(PlayerB, "n", false, false, null, 1, 0, 3).GetHashCode())
            );
        }

        /*
            ------------------------------------------------------------------
            Helpers
            ------------------------------------------------------------------
        */

        /// <summary>
        /// A v3 gate that requested and negotiated compact frames (with
        /// message_pack unless <paramref name="format"/> is null) and
        /// baselined A (index 0, seq 0) and B (index 1, seq 42).
        /// </summary>
        private static DeliveryGate CompactGate(
            DeliveryViolationPolicy policy = DeliveryViolationPolicy.Quarantine,
            string? format = "message_pack"
        )
        {
            DeliveryGate gate = new DeliveryGate(policy);
            gate.NoteRequestedFormat(format);
            gate.NoteRequestedCapabilities(CompactRequest);
            Assert.That(
                gate.OnProtocolInfo(3, CanonicalFormats, CompactEcho, out string? refusal),
                Is.True,
                refusal
            );
            GateVerdict baseline = gate.RebaselineSnapshot(
                new List<PlayerInfo> { Player(PlayerA, 1, 0, 0), Player(PlayerB, 1, 42, 1) }
            );
            Assert.That(baseline.Diagnostic, Is.Null);
            return gate;
        }

        private static PlayerInfo Player(Guid id, uint epoch, ulong seq, uint? index)
        {
            return new PlayerInfo(id, "p", false, false, null, epoch, seq, index);
        }

        private static Guid PlayerId(int index)
        {
            return new Guid(
                "00000000-0000-0000-0000-"
                    + index.ToString("D12", System.Globalization.CultureInfo.InvariantCulture)
            );
        }

        private static FrameTranslation Feed(DeliveryGate gate, byte[] frame, bool text = false)
        {
            FramePipeline.Translate(
                new TransportFrame(frame, isText: text),
                frame.Length,
                gate,
                new SignalFishStateMachine(),
                out FrameTranslation translated
            );
            return translated;
        }

        private static FrameTranslation Feed(DeliveryGate gate, string wire, bool text)
        {
            return Feed(gate, Encoding.UTF8.GetBytes(wire), text);
        }

        private static byte[] Server(
            GameDataFormatToken encoding,
            GameDataClass classification,
            uint key,
            uint index,
            ulong seq,
            byte[] payload
        )
        {
            return Encode(
                CompactGameDataFrame.ServerBroadcast(
                    encoding,
                    classification,
                    key,
                    index,
                    seq,
                    payload
                )
            );
        }

        private static byte[] Encode(CompactGameDataFrame frame)
        {
            ArrayBufferWriter<byte> output = new ArrayBufferWriter<byte>();
            Assert.That(frame.TryEncodeServer(output, out _), Is.True);
            return output.WrittenSpan.ToArray();
        }

        private static string PlayerJson(Guid id, uint epoch, ulong seq, uint? index)
        {
            string json =
                "{\"id\":\""
                + id
                + "\",\"name\":\"p\",\"is_authority\":false,\"is_ready\":false,"
                + "\"epoch\":"
                + epoch
                + ",\"seq\":"
                + seq;
            if (index.HasValue)
            {
                json += ",\"sender_index\":" + index.GetValueOrDefault();
            }

            return json + "}";
        }

        private static string JoinedWire(Guid id, uint epoch, uint? index)
        {
            return "{\"type\":\"PlayerJoined\",\"data\":{\"player\":"
                + PlayerJson(id, epoch, 0, index)
                + "}}";
        }

        private static string LeftWire(Guid id, uint epoch, ulong finalSeq)
        {
            return "{\"type\":\"PlayerLeft\",\"data\":{\"player_id\":\""
                + id
                + "\",\"epoch\":"
                + epoch
                + ",\"final_seq\":"
                + finalSeq
                + "}}";
        }

        private static string ReconnectedWire(Guid id, uint epoch, uint? index, uint? snapshotIndex)
        {
            string data = "{\"player_id\":\"" + id + "\",\"epoch\":" + epoch;
            if (index.HasValue)
            {
                data += ",\"sender_index\":" + index.GetValueOrDefault();
            }

            data += ",\"player\":" + PlayerJson(id, epoch, 0, snapshotIndex);
            return "{\"type\":\"PlayerReconnected\",\"data\":" + data + "}}";
        }

        private static string TextGameData(Guid from, ulong seq)
        {
            return "{\"type\":\"GameData\",\"data\":{\"from_player\":\""
                + from
                + "\",\"data\":{\"x\":1},\"seq\":"
                + seq
                + ",\"epoch\":1}}";
        }

        private static string VolatileGapReport(Guid from, uint epoch, ulong fromSeq, ulong toSeq)
        {
            ulong dropped = toSeq - fromSeq + 1;
            return "{\"type\":\"DeliveryReport\",\"data\":{\"per_class\":{"
                + "\"reliable\":{\"delivered\":0,\"abandoned\":0,\"unsupported_format\":0},"
                + "\"latest\":{\"delivered\":0,\"superseded\":0,\"dropped_full\":0,\"abandoned\":0,\"unsupported_format\":0},"
                + "\"volatile\":{\"delivered\":0,\"dropped\":"
                + dropped
                + ",\"abandoned\":0,\"unsupported_format\":0}},"
                + "\"gaps\":[{\"from_player\":\""
                + from
                + "\",\"epoch\":"
                + epoch
                + ",\"from_seq\":"
                + fromSeq
                + ",\"to_seq\":"
                + toSeq
                + ",\"reason\":\"volatile_dropped\"}]}}";
        }
    }
}
