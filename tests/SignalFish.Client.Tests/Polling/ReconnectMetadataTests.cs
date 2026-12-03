namespace SignalFish.Client.Tests.Polling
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
    /// Reconnect roster-metadata anchors: the optional current player info
    /// rides the <c>PlayerReconnected</c> event for v2 and v3, malformed
    /// identity/epoch/sequence frames stay protocol violations, duplicate v3
    /// reconnects never surface a second callback, and a delayed duplicate for
    /// a terminal incarnation cannot resurrect the roster entry.
    /// </summary>
    [TestFixture]
    public sealed class ReconnectMetadataTests
    {
        private static readonly Guid Peer = new Guid("00000000-0000-0000-0000-00000000000b");
        private static readonly Guid Other = new Guid("00000000-0000-0000-0000-00000000000c");
        private static readonly string[] JsonFormats = { "json" };

        [Test]
        public void DecodeLegacyFrameWithoutMetadataLeavesPlayerNull()
        {
            Assert.That(
                PlayerReconnectedMessage.TryDecode(
                    Bytes("{\"player_id\":\"" + Peer + "\"}"),
                    out PlayerReconnectedMessage message
                ),
                Is.True
            );
            Assert.That(message.PlayerId, Is.EqualTo(Peer));
            Assert.That(message.Player, Is.Null);
        }

        [Test]
        public void DecodeMetadataCarriesCurrentValues()
        {
            string metadata = PlayerJson(
                Peer,
                "current name",
                authority: true,
                ready: true,
                epoch: 2,
                seq: 0
            );
            Assert.That(
                PlayerReconnectedMessage.TryDecode(
                    Bytes(
                        "{\"player_id\":\"" + Peer + "\",\"epoch\":2,\"player\":" + metadata + "}"
                    ),
                    out PlayerReconnectedMessage message
                ),
                Is.True
            );
            Assert.That(message.Epoch, Is.EqualTo(2u));
            Assert.That(message.Player.HasValue, Is.True);
            Assert.That(message.Player!.Value.Id, Is.EqualTo(Peer));
            Assert.That(message.Player.Value.Name, Is.EqualTo("current name"));
            Assert.That(message.Player.Value.IsAuthority, Is.True);
            Assert.That(message.Player.Value.IsReady, Is.True);
            Assert.That(message.Player.Value.Epoch, Is.EqualTo(2u));
            Assert.That(message.Player.Value.Seq, Is.EqualTo(0ul));
        }

        [Test]
        public void DecodeExplicitNullMetadataTreatsItAsAbsent()
        {
            Assert.That(
                PlayerReconnectedMessage.TryDecode(
                    Bytes("{\"player_id\":\"" + Peer + "\",\"player\":null}"),
                    out PlayerReconnectedMessage message
                ),
                Is.True
            );
            Assert.That(message.Player, Is.Null);
        }

        [Test]
        public void DecodeRepeatedMetadataIsRejected()
        {
            Assert.That(
                PlayerReconnectedMessage.TryDecode(
                    Bytes("{\"player_id\":\"" + Peer + "\",\"player\":null,\"player\":null}"),
                    out _
                ),
                Is.False
            );
        }

        [Test]
        public void DecodeWrongTypedMetadataIsRejected()
        {
            Assert.That(
                PlayerReconnectedMessage.TryDecode(
                    Bytes("{\"player_id\":\"" + Peer + "\",\"player\":\"nope\"}"),
                    out _
                ),
                Is.False
            );
            Assert.That(
                PlayerReconnectedMessage.TryDecode(
                    Bytes(
                        "{\"player_id\":\""
                            + Peer
                            + "\",\"player\":{\"id\":\""
                            + Peer
                            + "\",\"name\":7,\"is_authority\":false,\"is_ready\":false}}"
                    ),
                    out _
                ),
                Is.False
            );
        }

        [Test]
        public void V2LegacyFrameWithoutMetadataPreservesTheCallback()
        {
            DeliveryGate gate = new DeliveryGate(DeliveryViolationPolicy.Observe);
            FrameTranslation translated = Translate(
                ReconnectedWire(Peer, epoch: null, playerJson: null),
                gate,
                new SignalFishStateMachine()
            );

            Assert.That(translated.HasEvent, Is.True);
            Assert.That(translated.Event.Kind, Is.EqualTo(PollEventKind.PlayerReconnected));
            Assert.That(translated.Event.LeftPlayerId, Is.EqualTo(Peer));
            Assert.That(translated.Event.PlayerReconnected.Player, Is.Null);
        }

        [Test]
        public void V2MetadataCarriesCurrentValuesWithoutVersionFields()
        {
            DeliveryGate gate = new DeliveryGate(DeliveryViolationPolicy.Observe);
            string metadata = PlayerJson(
                Peer,
                "current name",
                authority: true,
                ready: true,
                epoch: null,
                seq: null
            );
            FrameTranslation translated = Translate(
                ReconnectedWire(Peer, epoch: null, playerJson: metadata),
                gate,
                new SignalFishStateMachine()
            );

            Assert.That(translated.HasEvent, Is.True);
            Assert.That(translated.Event.Kind, Is.EqualTo(PollEventKind.PlayerReconnected));
            PlayerInfo? player = translated.Event.PlayerReconnected.Player;
            Assert.That(player.HasValue, Is.True);
            Assert.That(player!.Value.Id, Is.EqualTo(Peer));
            Assert.That(player.Value.Name, Is.EqualTo("current name"));
            Assert.That(player.Value.IsAuthority, Is.True);
            Assert.That(player.Value.IsReady, Is.True);
            Assert.That(player.Value.Epoch, Is.Null);
            Assert.That(player.Value.Seq, Is.Null);
        }

        [Test]
        public void V2MetadataWithVersionFieldsIsAProtocolViolation()
        {
            DeliveryGate gate = new DeliveryGate(DeliveryViolationPolicy.Observe);
            string metadata = PlayerJson(
                Peer,
                "current name",
                authority: true,
                ready: true,
                epoch: 2,
                seq: 0
            );
            FrameTranslation translated = Translate(
                ReconnectedWire(Peer, epoch: null, playerJson: metadata),
                gate,
                new SignalFishStateMachine()
            );

            Assert.That(translated.HasEvent, Is.True);
            Assert.That(translated.Event.Kind, Is.EqualTo(PollEventKind.ProtocolViolation));
            Assert.That(translated.Event.Diagnostic, Does.Contain("v2 PlayerReconnected metadata"));
        }

        [Test]
        public void V3MetadataCarriesCurrentValuesAndExposesTheEvent()
        {
            (DeliveryGate gate, SignalFishStateMachine machine) = V3Baseline();
            string metadata = PlayerJson(
                Peer,
                "current name",
                authority: true,
                ready: true,
                epoch: 2,
                seq: 0
            );
            FrameTranslation translated = Translate(
                ReconnectedWire(Peer, epoch: 2, playerJson: metadata),
                gate,
                machine
            );

            Assert.That(translated.HasEvent, Is.True);
            Assert.That(translated.Event.Kind, Is.EqualTo(PollEventKind.PlayerReconnected));
            Assert.That(translated.Event.PlayerReconnected.Epoch, Is.EqualTo(2u));
            PlayerInfo? player = translated.Event.PlayerReconnected.Player;
            Assert.That(player.HasValue, Is.True);
            Assert.That(player!.Value.Id, Is.EqualTo(Peer));
            Assert.That(player.Value.Name, Is.EqualTo("current name"));
            Assert.That(player.Value.IsAuthority, Is.True);
            Assert.That(player.Value.IsReady, Is.True);
            Assert.That(player.Value.Epoch, Is.EqualTo(2u));
            Assert.That(player.Value.Seq, Is.EqualTo(0ul));
        }

        [Test]
        public void V3MetadataWithMismatchedIdIsAProtocolViolation()
        {
            (DeliveryGate gate, SignalFishStateMachine machine) = V3Baseline();
            string metadata = PlayerJson(
                Other,
                "wrong id",
                authority: false,
                ready: false,
                epoch: 2,
                seq: 0
            );
            FrameTranslation translated = Translate(
                ReconnectedWire(Peer, epoch: 2, playerJson: metadata),
                gate,
                machine
            );

            Assert.That(translated.HasEvent, Is.True);
            Assert.That(translated.Event.Kind, Is.EqualTo(PollEventKind.ProtocolViolation));
            Assert.That(translated.Event.Diagnostic, Does.Contain("metadata names"));
        }

        [Test]
        public void V3MetadataWithMismatchedEpochIsAProtocolViolation()
        {
            (DeliveryGate gate, SignalFishStateMachine machine) = V3Baseline();
            string metadata = PlayerJson(
                Peer,
                "current name",
                authority: false,
                ready: false,
                epoch: 3,
                seq: 0
            );
            FrameTranslation translated = Translate(
                ReconnectedWire(Peer, epoch: 2, playerJson: metadata),
                gate,
                machine
            );

            Assert.That(translated.HasEvent, Is.True);
            Assert.That(translated.Event.Kind, Is.EqualTo(PollEventKind.ProtocolViolation));
            Assert.That(translated.Event.Diagnostic, Does.Contain("epoch/seq"));
        }

        [Test]
        public void V3MetadataWithNonZeroSequenceIsAProtocolViolation()
        {
            (DeliveryGate gate, SignalFishStateMachine machine) = V3Baseline();
            string metadata = PlayerJson(
                Peer,
                "current name",
                authority: false,
                ready: false,
                epoch: 2,
                seq: 1
            );
            FrameTranslation translated = Translate(
                ReconnectedWire(Peer, epoch: 2, playerJson: metadata),
                gate,
                machine
            );

            Assert.That(translated.HasEvent, Is.True);
            Assert.That(translated.Event.Kind, Is.EqualTo(PollEventKind.ProtocolViolation));
            Assert.That(translated.Event.Diagnostic, Does.Contain("epoch/seq"));
        }

        [Test]
        public void V3DuplicateReconnectDoesNotEmitASecondCallback()
        {
            (DeliveryGate gate, SignalFishStateMachine machine) = V3Baseline();
            string metadata = PlayerJson(
                Peer,
                "current name",
                authority: false,
                ready: true,
                epoch: 2,
                seq: 0
            );
            string wire = ReconnectedWire(Peer, epoch: 2, playerJson: metadata);

            FrameTranslation first = Translate(wire, gate, machine);
            Assert.That(first.HasEvent, Is.True);
            Assert.That(first.Event.Kind, Is.EqualTo(PollEventKind.PlayerReconnected));

            FrameTranslation duplicate = Translate(wire, gate, machine);
            Assert.That(duplicate.HasEvent, Is.False);
            Assert.That(duplicate.HasViolation, Is.False);
        }

        [Test]
        public void V3ReconnectAfterTerminalLeaveIsDiscarded()
        {
            (DeliveryGate gate, SignalFishStateMachine machine) = V3Baseline();
            string metadata = PlayerJson(
                Peer,
                "current name",
                authority: false,
                ready: true,
                epoch: 2,
                seq: 0
            );
            string reconnect = ReconnectedWire(Peer, epoch: 2, playerJson: metadata);

            Assert.That(Translate(reconnect, gate, machine).HasEvent, Is.True);
            Assert.That(
                Translate(LeftWire(Peer, epoch: 2, finalSeq: 0), gate, machine).HasEvent,
                Is.True
            );
            Assert.That(gate.IsRetiredReconnect(Peer, 2), Is.True);

            FrameTranslation delayed = Translate(reconnect, gate, machine);
            Assert.That(delayed.HasEvent, Is.False);
            Assert.That(delayed.HasViolation, Is.False);
        }

        [Test]
        public void V3RoomResetClearsTheRetiredFence()
        {
            (DeliveryGate gate, SignalFishStateMachine machine) = V3Baseline();
            Assert.That(
                Translate(LeftWire(Peer, epoch: 1, finalSeq: 0), gate, machine).HasEvent,
                Is.True
            );
            Assert.That(gate.IsRetiredReconnect(Peer, 1), Is.True);

            gate.ResetRoom();
            Assert.That(gate.IsRetiredReconnect(Peer, 1), Is.False);
        }

        [Test]
        public void V3FreshJoinClearsTheRetiredFenceForAReusedPlayerId()
        {
            (DeliveryGate gate, SignalFishStateMachine machine) = V3Baseline();
            Assert.That(
                Translate(
                    ReconnectedWire(
                        Peer,
                        epoch: 2,
                        playerJson: PlayerJson(Peer, "old", false, false, 2, 0)
                    ),
                    gate,
                    machine
                ).HasEvent,
                Is.True
            );
            Assert.That(
                Translate(LeftWire(Peer, epoch: 2, finalSeq: 0), gate, machine).HasEvent,
                Is.True
            );
            Assert.That(gate.IsRetiredReconnect(Peer, 2), Is.True);

            GateVerdict join = gate.NotePlayerJoined(
                new PlayerInfo(
                    Peer,
                    "fresh",
                    isAuthority: false,
                    isReady: false,
                    connectedAt: null,
                    epoch: 3,
                    seq: 0
                )
            );
            Assert.That(join.Diagnostic, Is.Null);
            Assert.That(
                gate.IsRetiredReconnect(Peer, 2),
                Is.False,
                "a fresh join starts a new incarnation for a reused id"
            );
        }

        [Test]
        public void V3ManyDepartedPlayersDoNotEvictAnEarlierTerminalFence()
        {
            DeliveryGate gate = new DeliveryGate(DeliveryViolationPolicy.Observe);
            Assert.That(gate.OnProtocolInfo(3, JsonFormats, out _), Is.True);

            List<PlayerInfo> players = new List<PlayerInfo>();
            for (int index = 0; index < 65; index++)
            {
                players.Add(
                    new PlayerInfo(
                        PlayerId(index + 1),
                        "player",
                        isAuthority: false,
                        isReady: false,
                        connectedAt: null,
                        epoch: 1,
                        seq: 0
                    )
                );
            }

            Assert.That(gate.RebaselineSnapshot(players).Diagnostic, Is.Null);
            foreach (PlayerInfo player in players)
            {
                GateVerdict left = gate.NotePlayerLeft(player.Id, 1, 0);
                Assert.That(left.Diagnostic, Is.Null);
            }

            Assert.That(
                gate.IsRetiredReconnect(players[0].Id, 1),
                Is.True,
                "65 later departures must not evict an earlier terminal incarnation"
            );
        }

        [Test]
        public void V3RepeatedReuseKeepsTheRetiredOrderInStep()
        {
            DeliveryAccountability engine = new DeliveryAccountability(true);
            Assert.That(
                engine.RebaselineSnapshot(new[] { new SenderBaseline(Peer, 1, 0) }, out _),
                Is.True
            );

            for (uint epoch = 2; epoch < 7; epoch++)
            {
                Assert.That(engine.NotePlayerReconnected(Peer, epoch, out _), Is.True);
                Assert.That(engine.NotePlayerLeft(Peer, epoch, 0, out _), Is.True);
                Assert.That(engine.RetiredReconnectCount, Is.EqualTo(1));
                Assert.That(engine.RetiredReconnectOrderCount, Is.EqualTo(1));

                Assert.That(
                    engine.NotePlayerJoined(new SenderBaseline(Peer, epoch + 1, 0), out _),
                    Is.True
                );
                Assert.That(engine.RetiredReconnectCount, Is.EqualTo(0));
                Assert.That(
                    engine.RetiredReconnectOrderCount,
                    Is.EqualTo(0),
                    "a fresh join must remove the retired order entry with the watermark"
                );
            }
        }

        [Test]
        public void V3RetiredFenceOverflowFailsClosedUntilBaseline()
        {
            int capacity = DeliveryAccountability.MaxRetiredReconnectPlayers;
            List<SenderBaseline> players = new List<SenderBaseline>();
            for (int index = 0; index <= capacity; index++)
            {
                players.Add(new SenderBaseline(PlayerId(index + 1), 1, 0));
            }

            DeliveryAccountability engine = new DeliveryAccountability(true);
            Assert.That(engine.RebaselineSnapshot(players, out _), Is.True);
            for (int index = 0; index < capacity; index++)
            {
                Assert.That(engine.NotePlayerLeft(players[index].PlayerId, 1, 0, out _), Is.True);
            }

            Assert.That(engine.RetiredReconnectCount, Is.EqualTo(capacity));
            Assert.That(engine.RetiredReconnectOverflowed, Is.False);

            Assert.That(engine.NotePlayerLeft(players[capacity].PlayerId, 1, 0, out _), Is.True);
            Assert.That(engine.RetiredReconnectOverflowed, Is.True);
            Assert.That(engine.RetiredReconnectCount, Is.EqualTo(0));
            Assert.That(
                engine.IsRetiredReconnect(players[0].PlayerId, 1),
                Is.True,
                "overflow must suppress reconnects instead of evicting a watermark"
            );
            Assert.That(
                engine.IsRetiredReconnect(PlayerId(65_535), 1),
                Is.True,
                "overflow also suppresses a reconnect for a player never seen joining"
            );

            Assert.That(
                engine.RebaselineSnapshot(new[] { new SenderBaseline(Peer, 1, 0) }, out _),
                Is.True
            );
            Assert.That(engine.RetiredReconnectOverflowed, Is.False);
            Assert.That(engine.IsRetiredReconnect(players[0].PlayerId, 1), Is.False);
        }

        [Test]
        public void V3DelayedDuplicateAfterANewerAnnouncementEmitsNoViolation()
        {
            (DeliveryGate gate, SignalFishStateMachine machine) = V3Baseline();
            string epochTwo = ReconnectedWire(
                Peer,
                epoch: 2,
                playerJson: PlayerJson(Peer, "two", false, false, 2, 0)
            );
            Assert.That(Translate(epochTwo, gate, machine).HasEvent, Is.True);

            string data =
                "{\"type\":\"GameData\",\"data\":{\"from_player\":\""
                + Peer
                + "\",\"data\":{\"tick\":1},\"seq\":1,\"epoch\":2}}";
            FrameTranslation dataFrame = Translate(data, gate, machine);
            Assert.That(dataFrame.HasEvent, Is.True);
            Assert.That(dataFrame.Event.Kind, Is.EqualTo(PollEventKind.GameData));

            string epochThree = ReconnectedWire(
                Peer,
                epoch: 3,
                playerJson: PlayerJson(Peer, "three", false, false, 3, 0)
            );
            Assert.That(Translate(epochThree, gate, machine).HasEvent, Is.True);

            FrameTranslation delayed = Translate(epochTwo, gate, machine);
            Assert.That(delayed.HasEvent, Is.False);
            Assert.That(
                delayed.HasViolation,
                Is.False,
                "a delayed duplicate must not quarantine the room"
            );
        }

        [Test]
        public void V3AuthoritativeBaselineClearsTheRetiredFence()
        {
            (DeliveryGate gate, SignalFishStateMachine machine) = V3Baseline();
            Assert.That(
                Translate(LeftWire(Peer, epoch: 1, finalSeq: 0), gate, machine).HasEvent,
                Is.True
            );
            Assert.That(gate.IsRetiredReconnect(Peer, 1), Is.True);

            GateVerdict rebaseline = gate.RebaselineSnapshot(
                new[]
                {
                    new PlayerInfo(
                        Peer,
                        "fresh room",
                        isAuthority: false,
                        isReady: false,
                        connectedAt: null,
                        epoch: 1,
                        seq: 0
                    ),
                }
            );
            Assert.That(rebaseline.Diagnostic, Is.Null);
            Assert.That(
                gate.IsRetiredReconnect(Peer, 1),
                Is.False,
                "a fresh authoritative room baseline clears the terminal fence"
            );
        }

        [Test]
        public void V3DuplicateIsInertForTheAuthoritativeBaseline()
        {
            (DeliveryGate gate, SignalFishStateMachine machine) = V3Baseline();
            string metadata = PlayerJson(
                Peer,
                "current name",
                authority: false,
                ready: true,
                epoch: 2,
                seq: 0
            );
            string wire = ReconnectedWire(Peer, epoch: 2, playerJson: metadata);

            Assert.That(Translate(wire, gate, machine).HasEvent, Is.True);
            Assert.That(gate.IsDuplicateReconnect(Peer, 2), Is.True);

            /*
                A duplicate frame must not advance the gate again: the
                current sender epoch stays at the baseline until data arrives.
            */
            FrameTranslation duplicate = Translate(wire, gate, machine);
            Assert.That(duplicate.HasEvent, Is.False);
            Assert.That(gate.IsDuplicateReconnect(Peer, 2), Is.True);
        }

        private static (DeliveryGate Gate, SignalFishStateMachine Machine) V3Baseline()
        {
            DeliveryGate gate = new DeliveryGate(DeliveryViolationPolicy.Observe);
            Assert.That(gate.OnProtocolInfo(3, JsonFormats, out _), Is.True);
            GateVerdict verdict = gate.RebaselineSnapshot(
                new[]
                {
                    new PlayerInfo(
                        Peer,
                        "baseline",
                        isAuthority: false,
                        isReady: false,
                        connectedAt: null,
                        epoch: 1,
                        seq: 0
                    ),
                }
            );
            Assert.That(verdict.Diagnostic, Is.Null);
            return (gate, new SignalFishStateMachine());
        }

        private static Guid PlayerId(int index)
        {
            return new Guid(
                "00000000-0000-0000-0000-"
                    + index.ToString("D12", System.Globalization.CultureInfo.InvariantCulture)
            );
        }

        private static ReadOnlyMemory<byte> Bytes(string value)
        {
            return Encoding.UTF8.GetBytes(value);
        }

        private static FrameTranslation Translate(
            string wire,
            DeliveryGate gate,
            SignalFishStateMachine machine
        )
        {
            byte[] payload = Encoding.UTF8.GetBytes(wire);
            FramePipeline.Translate(
                new TransportFrame(payload, isText: true),
                payload.Length,
                gate,
                machine,
                out FrameTranslation translated
            );
            return translated;
        }

        private static string ReconnectedWire(Guid playerId, uint? epoch, string? playerJson)
        {
            string data = "{\"player_id\":\"" + playerId + "\"";
            if (epoch.HasValue)
            {
                data += ",\"epoch\":" + epoch.GetValueOrDefault();
            }

            if (playerJson != null)
            {
                data += ",\"player\":" + playerJson;
            }

            return "{\"type\":\"PlayerReconnected\",\"data\":" + data + "}}";
        }

        private static string LeftWire(Guid playerId, uint epoch, ulong finalSeq)
        {
            return "{\"type\":\"PlayerLeft\",\"data\":{\"player_id\":\""
                + playerId
                + "\",\"epoch\":"
                + epoch
                + ",\"final_seq\":"
                + finalSeq
                + "}}";
        }

        private static string PlayerJson(
            Guid id,
            string name,
            bool authority,
            bool ready,
            uint? epoch,
            ulong? seq
        )
        {
            string json =
                "{\"id\":\""
                + id
                + "\",\"name\":\""
                + name
                + "\",\"is_authority\":"
                + (authority ? "true" : "false")
                + ",\"is_ready\":"
                + (ready ? "true" : "false");
            if (epoch.HasValue)
            {
                json += ",\"epoch\":" + epoch.GetValueOrDefault();
            }

            if (seq.HasValue)
            {
                json += ",\"seq\":" + seq.GetValueOrDefault();
            }

            return json + "}";
        }
    }
}
