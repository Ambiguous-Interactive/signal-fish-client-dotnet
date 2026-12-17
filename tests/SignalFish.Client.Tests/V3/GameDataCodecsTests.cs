namespace SignalFish.Client.Tests.V3
{
    using System;
    using System.Buffers;
    using System.Collections.Generic;
    using System.Text;
    using NUnit.Framework;
    using SignalFish.Client.Protocol;
    using SignalFish.Client.V3;

    /// <summary>
    /// The connection codec state (#174), mirroring the Rust SDK's
    /// <c>game_data_codecs</c> unit tests: the codec selection over every
    /// other player and spectator, the minimum payload sizes, the stream
    /// reset triggers and their basis, per-sender stream decoding, batch
    /// splitting, and the stream recovery with its one-second retry.
    /// </summary>
    [TestFixture]
    public sealed class GameDataCodecsTests
    {
        private const int Own = 1;
        private const int Cap = 4096;
        private const int BodyCap = 65534 - 28;
        private const int BodyLimit = BodyCap - ((BodyCap / 256) + 128);
        private static readonly string[] CompactAndCodecs =
        {
            "compact_game_data",
            "game_data_codecs",
        };
        private static readonly string[] CodecsAlone = { "game_data_codecs" };
        private static readonly string[] CompactAlone = { "compact_game_data" };
        private static readonly string[] RoomOperationIds = { "room_operation_ids" };
        private static readonly string[] RoomOperationIdsThenCompactAndCodecs =
        {
            "room_operation_ids",
            "compact_game_data",
            "game_data_codecs",
        };
        private static readonly string[] CompactRoomOperationIdsAndCodecs =
        {
            "compact_game_data",
            "room_operation_ids",
            "game_data_codecs",
        };

        [Test]
        public void TheStreamCarriesReliableBroadcastsThatEveryRecipientDecodes()
        {
            using GameDataCodecs codecs = Room(
                new[] { Player(2, 1, Ids(0, 1)), Player(3, 2, Ids(0, 1)) },
                Array.Empty<SpectatorInfo>()
            );
            byte[] payload = Repetitive(200);

            // The first stream frame resets with the highest index known.
            Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.EqualTo(Stream(2)));
            Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.EqualTo(Stream(null)));

            // latest and volatile never use the stream, and leave it alone.
            Assert.That(Section(codecs, payload, GameDataClass.Latest), Is.EqualTo(Zstd()));
            Assert.That(Section(codecs, payload, GameDataClass.Volatile), Is.EqualTo(Zstd()));
            Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.EqualTo(Stream(null)));

            // A payload too small to gain goes without a codec, and the stream continues.
            Assert.That(
                Section(
                    codecs,
                    Filled(GameDataCodecs.MinStreamPayload - 1),
                    GameDataClass.Reliable
                ),
                Is.Null
            );
            Assert.That(
                Section(codecs, Filled(GameDataCodecs.MinZstdPayload - 1), GameDataClass.Latest),
                Is.Null
            );
            Assert.That(
                Section(codecs, Filled(GameDataCodecs.MinStreamPayload), GameDataClass.Reliable),
                Is.EqualTo(Stream(null))
            );
            Assert.That(codecs.StreamNeedsReset, Is.False);
        }

        [Test]
        public void EveryRecipientMustListTheCodecAndThisClientsFormat()
        {
            byte[] payload = Repetitive(200);
            SpectatorInfo[] none = Array.Empty<SpectatorInfo>();

            // A member without codecs forces no codec.
            using (
                GameDataCodecs codecs = Room(
                    new[] { Player(2, 1, Ids(0, 1)), Player(3, 2, null) },
                    none
                )
            )
            {
                Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.Null);
                Assert.That(Section(codecs, payload, GameDataClass.Latest), Is.Null);
            }

            // An empty list is a member without codecs.
            using (GameDataCodecs codecs = Room(new[] { Player(2, 1, Ids()) }, none))
            {
                Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.Null);
            }

            // A member with zstd only: every send uses zstd.
            using (
                GameDataCodecs codecs = Room(
                    new[] { Player(2, 1, Ids(0, 1)), Player(3, 2, Ids(0)) },
                    none
                )
            )
            {
                Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.EqualTo(Zstd()));
                Assert.That(Section(codecs, payload, GameDataClass.Volatile), Is.EqualTo(Zstd()));
            }

            // A member with the stream only: reliable streams, the rest goes without a codec.
            using (GameDataCodecs codecs = Room(new[] { Player(2, 1, Ids(1)) }, none))
            {
                Assert.That(
                    Section(codecs, payload, GameDataClass.Reliable),
                    Is.EqualTo(Stream(1))
                );
                Assert.That(Section(codecs, payload, GameDataClass.Latest), Is.Null);
            }

            // A member in another format cannot decode this client's frames.
            PlayerInfo otherFormat = Player(2, 1, Ids(0, 1), "json");
            using (GameDataCodecs codecs = Room(new[] { otherFormat }, none))
            {
                Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.Null);
                Assert.That(Section(codecs, payload, GameDataClass.Latest), Is.Null);
            }

            // A room without another recipient needs no codec.
            using (GameDataCodecs codecs = Room(Array.Empty<PlayerInfo>(), none))
            {
                Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.Null);
            }
        }

        [Test]
        public void EverySpectatorCountsLikeAMember()
        {
            byte[] payload = Repetitive(200);
            PlayerInfo[] peer = { Player(2, 1, Ids(0, 1)) };

            // A spectator without the codec fields, or with an empty list, forces no codec.
            foreach (GameDataCodecSet? noCodecs in new GameDataCodecSet?[] { null, Ids() })
            {
                using GameDataCodecs codecs = Room(peer, new[] { Spectator(9, null, noCodecs) });
                Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.Null);
                Assert.That(Section(codecs, payload, GameDataClass.Latest), Is.Null);
            }

            // A spectator in another format forces no codec too.
            using (GameDataCodecs codecs = Room(peer, new[] { Spectator(9, 2, Ids(0, 1), "json") }))
            {
                Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.Null);
            }

            // A spectator with zstd only: every send uses zstd; its leave restores the stream.
            using (GameDataCodecs codecs = Room(peer, new[] { Spectator(9, 4, Ids(0)) }))
            {
                Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.EqualTo(Zstd()));
                Assert.That(Section(codecs, payload, GameDataClass.Volatile), Is.EqualTo(Zstd()));
                codecs.SpectatorLeft(Id(9));
                Assert.That(
                    Section(codecs, payload, GameDataClass.Reliable),
                    Is.EqualTo(Stream(4))
                );
            }

            // Spectators alone are recipients too.
            using (
                GameDataCodecs codecs = Room(
                    Array.Empty<PlayerInfo>(),
                    new[] { Spectator(9, 1, Ids(0, 1)) }
                )
            )
            {
                Assert.That(
                    Section(codecs, payload, GameDataClass.Reliable),
                    Is.EqualTo(Stream(1))
                );
            }

            using (
                GameDataCodecs codecs = Room(
                    Array.Empty<PlayerInfo>(),
                    new[] { Spectator(9, null, null) }
                )
            )
            {
                Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.Null);
            }
        }

        [Test]
        public void ANonCodecSpectatorPausesTheStreamUntilItLeaves()
        {
            byte[] payload = Repetitive(200);
            using GameDataCodecs codecs = Room(
                new[] { Player(2, 1, Ids(0, 1)) },
                Array.Empty<SpectatorInfo>()
            );
            Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.EqualTo(Stream(1)));
            Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.EqualTo(Stream(null)));

            // Its join is no reset, but every send goes without a codec while it watches.
            codecs.SpectatorJoined(Spectator(9, null, null));
            Assert.That(codecs.StreamNeedsReset, Is.False);
            Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.Null);
            Assert.That(Section(codecs, payload, GameDataClass.Latest), Is.Null);

            // A second one: the stream stays paused until the last one leaves.
            codecs.SpectatorJoined(Spectator(10, null, Ids()));
            codecs.SpectatorLeft(Id(9));
            Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.Null);
            codecs.SpectatorLeft(Id(10));

            // The stream returns with a reset.
            Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.EqualTo(Stream(1)));
            Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.EqualTo(Stream(null)));

            // A snapshot that lists a non-codec spectator pauses the stream from the start.
            codecs.EnterRoom(
                Id(Own),
                new[] { Player(Own, 0, Ids(0, 1)), Player(2, 1, Ids(0, 1)) },
                new[] { Spectator(9, null, null) }
            );
            Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.Null);
            codecs.SpectatorLeft(Id(9));
            Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.EqualTo(Stream(1)));
        }

        [Test]
        public void ZstdBodiesThatDoNotShrinkGoWithoutACodec()
        {
            using GameDataCodecs codecs = Room(
                new[] { Player(2, 1, Ids(0, 1)) },
                Array.Empty<SpectatorInfo>()
            );
            Assert.That(Section(codecs, Noise(200), GameDataClass.Latest), Is.Null);
            Assert.That(Section(codecs, Repetitive(200), GameDataClass.Latest), Is.EqualTo(Zstd()));
        }

        [Test]
        public void TheCodecBodyCapIsTheSmallestBound()
        {
            // The values of the Rust SDK's the_codec_body_cap_is_the_smallest_bound.
            Assert.That(GameDataCodecs.CodecBodyCap(65_536, int.MaxValue), Is.EqualTo(65_506));
            Assert.That(
                GameDataCodecs.CodecBodyCap(1 << 20, int.MaxValue),
                Is.EqualTo(65_506),
                "a raised server cap does not raise it"
            );
            Assert.That(GameDataCodecs.CodecBodyCap(1 << 20, 8 << 20), Is.EqualTo(65_506));
            Assert.That(GameDataCodecs.CodecBodyCap(2048, int.MaxValue), Is.EqualTo(2048));
            Assert.That(GameDataCodecs.CodecBodyCap(65_536, 4096), Is.EqualTo(4096 - 28));
            Assert.That(GameDataCodecs.CodecBodyCap(65_536, 16), Is.Zero);
            Assert.That(
                GameDataCodecs.CodecBodyLimit(GameDataCodecs.CodecBodyCap(65_536, int.MaxValue)),
                Is.EqualTo(65_123)
            );
        }

        [Test]
        public void TheStreamCarriesAPayloadUpToTheCodecBodyLimit()
        {
            Assert.That(
                GameDataCodecs.CodecBodyLimit(GameDataCodecs.CodecBodyCap(65536, int.MaxValue)),
                Is.EqualTo(BodyLimit)
            );
            Assert.That(BodyLimit, Is.EqualTo(65_123));
            Assert.That(GameDataCodecs.CodecBodyLimit(100), Is.Zero);
            using GameDataCodecs codecs = Room(
                new[] { Player(2, 1, Ids(0, 1)) },
                Array.Empty<SpectatorInfo>()
            );

            // At the limit, an incompressible payload still uses the stream, and its frame fits the cap.
            byte[] atLimit = Noise(BodyLimit);
            Assert.That(
                Encode(codecs, atLimit, out CompactCodecSection section, out byte[] body),
                Is.True
            );
            Assert.That(section, Is.EqualTo(Stream(1)));
            Assert.That(
                FrameLength(atLimit, section, body),
                Is.LessThanOrEqualTo(GameDataCodecs.PortableMaxFrame)
            );
            Assert.That(codecs.StreamNeedsReset, Is.False);

            // Above it, the payload does not use the stream; the next stream frame resets.
            Assert.That(Encode(codecs, Noise(BodyLimit + 1), out _, out _), Is.False);
            Assert.That(codecs.StreamNeedsReset, Is.True);
            Assert.That(
                Section(codecs, Repetitive(100), GameDataClass.Reliable),
                Is.EqualTo(Stream(1))
            );

            // A compressible payload above it goes as zstd, in a frame smaller than the plain frame.
            byte[] compressible = Repetitive(65535);
            Assert.That(Encode(codecs, compressible, out section, out body), Is.True);
            Assert.That(section, Is.EqualTo(Zstd()));
            Assert.That(
                FrameLength(compressible, section, body),
                Is.LessThan(FrameLength(compressible, null, compressible))
            );
        }

        [Test]
        public void APayloadAboveTheDecodeCapGoesWithoutACodec()
        {
            using GameDataCodecs codecs = Room(
                new[] { Player(2, 1, Ids(0, 1)) },
                Array.Empty<SpectatorInfo>()
            );
            byte[] payload = Repetitive(300);
            Assert.That(Section(codecs, payload, GameDataClass.Reliable, 299), Is.Null);
            Assert.That(Section(codecs, payload, GameDataClass.Latest, 299), Is.Null);

            // The cap itself is not above it.
            Assert.That(
                Section(codecs, payload, GameDataClass.Reliable, 300),
                Is.EqualTo(Stream(1))
            );
        }

        [Test]
        public void TheStreamResetsOnJoinsResyncsErrorsAndAReturnToIt()
        {
            byte[] payload = Repetitive(200);
            using (
                GameDataCodecs codecs = Room(
                    new[] { Player(2, 1, Ids(0, 1)) },
                    Array.Empty<SpectatorInfo>()
                )
            )
            {
                Assert.That(
                    Section(codecs, payload, GameDataClass.Reliable),
                    Is.EqualTo(Stream(1))
                );
                Assert.That(
                    Section(codecs, payload, GameDataClass.Reliable),
                    Is.EqualTo(Stream(null))
                );

                // A codec member's join: the next frame resets with its index.
                codecs.PlayerJoined(Player(3, 5, Ids(0, 1)));
                Assert.That(codecs.StreamNeedsReset, Is.True);
                Assert.That(
                    Section(codecs, payload, GameDataClass.Reliable),
                    Is.EqualTo(Stream(5))
                );

                // A resync request raises the basis to at least `by`.
                codecs.ResyncRequested(9);
                codecs.ResyncRequested(7);
                Assert.That(codecs.CurrentResetBasis, Is.EqualTo(9u));
                Assert.That(
                    Section(codecs, payload, GameDataClass.Reliable),
                    Is.EqualTo(Stream(9))
                );
                Assert.That(codecs.CurrentResetBasis, Is.EqualTo(5u));
                Assert.That(
                    Section(codecs, payload, GameDataClass.Reliable),
                    Is.EqualTo(Stream(null))
                );

                // A server error: the server may have ended the stream.
                codecs.ServerError();
                Assert.That(
                    Section(codecs, payload, GameDataClass.Reliable),
                    Is.EqualTo(Stream(5))
                );

                // A codec member's reconnect and a codec spectator's join reset.
                codecs.PlayerReconnected(Id(3), 6, Player(3, 6, Ids(0, 1)), 5);
                Assert.That(
                    Section(codecs, payload, GameDataClass.Reliable),
                    Is.EqualTo(Stream(6))
                );
                codecs.SpectatorJoined(Spectator(9, 7, Ids(0, 1)));
                Assert.That(
                    Section(codecs, payload, GameDataClass.Reliable),
                    Is.EqualTo(Stream(7))
                );
                Assert.That(
                    Section(codecs, payload, GameDataClass.Reliable),
                    Is.EqualTo(Stream(null))
                );

                // A member without codecs pauses the stream; after it leaves, the first stream frame resets.
                codecs.PlayerJoined(Player(4, 8, null));
                Assert.That(codecs.StreamNeedsReset, Is.False);
                Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.Null);
                codecs.PlayerLeft(Id(4), 8);
                Assert.That(
                    Section(codecs, payload, GameDataClass.Reliable),
                    Is.EqualTo(Stream(8))
                );
                Assert.That(
                    Section(codecs, payload, GameDataClass.Reliable),
                    Is.EqualTo(Stream(null))
                );

                // A reconnect whose snapshot is missing counts as a member without codecs.
                codecs.PlayerReconnected(Id(2), 9, null, 1);
                Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.Null);
            }

            // A new room resets.
            using (
                GameDataCodecs codecs = Room(
                    new[] { Player(2, 1, Ids(0, 1)) },
                    Array.Empty<SpectatorInfo>()
                )
            )
            {
                Assert.That(
                    Section(codecs, payload, GameDataClass.Reliable),
                    Is.EqualTo(Stream(1))
                );
                codecs.EnterRoom(
                    Id(Own),
                    new[] { Player(Own, 3, Ids(0, 1)), Player(2, 1, Ids(0, 1)) },
                    Array.Empty<SpectatorInfo>()
                );
                Assert.That(
                    Section(codecs, payload, GameDataClass.Reliable),
                    Is.EqualTo(Stream(3))
                );
            }
        }

        [Test]
        public void AForcedResetRestoresTheResyncBasisItsLostFrameServed()
        {
            byte[] payload = Repetitive(200);
            using GameDataCodecs codecs = Room(
                new[] { Player(2, 1, Ids(0, 1)) },
                Array.Empty<SpectatorInfo>()
            );
            codecs.ResyncRequested(12);
            Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.EqualTo(Stream(12)));

            // The reset frame never reached the wire: the request it served is pending again.
            codecs.ForceStreamReset();
            Assert.That(codecs.CurrentResetBasis, Is.EqualTo(12u));
            Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.EqualTo(Stream(12)));

            // Once a later frame went out, the reset is on the wire: nothing to restore.
            Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.EqualTo(Stream(null)));
            codecs.ForceStreamReset();
            Assert.That(codecs.CurrentResetBasis, Is.EqualTo(1u));
        }

        [Test]
        public void AnUnnegotiatedStateNeverSelectsACodec()
        {
            byte[] payload = Repetitive(200);
            using (GameDataCodecs codecs = new GameDataCodecs())
            {
                codecs.EnterRoom(Id(Own), new[] { Player(2, 1, Ids(0, 1)) }, null);
                Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.Null);
                Assert.That(codecs.IsNegotiated, Is.False);
            }

            // A connection that accepted zstd only never streams.
            using (GameDataCodecs codecs = new GameDataCodecs())
            {
                codecs.Negotiate(Ids(0));
                codecs.EnterRoom(Id(Own), new[] { Player(2, 1, Ids(0, 1)) }, null);
                Assert.That(Section(codecs, payload, GameDataClass.Reliable), Is.EqualTo(Zstd()));
            }
        }

        [Test]
        public void StreamFramesDecodeInOrderAndBatchesSplit()
        {
            using GameDataCodecs codecs = Room(
                new[] { Player(2, 1, Ids(0, 1)) },
                Array.Empty<SpectatorInfo>()
            );
            byte[] batch = Batch(
                Encoding.ASCII.GetBytes("left"),
                Array.Empty<byte>(),
                Encoding.ASCII.GetBytes("jump")
            );
            byte[] first = Repetitive(100);
            List<byte[]> bodies = StreamBodies(first, batch);

            Assert.That(
                Decode(codecs, 1, 1, Stream(1)!.Value, bodies[0], out List<byte[]> one, out _),
                Is.EqualTo(CodecDecodeOutcome.Messages)
            );
            Assert.That(one, Is.EqualTo(new[] { first }));
            CompactCodecSection batched = CompactCodecSection.Plain(
                GameDataCodec.ZstdStream,
                batch: true
            );
            Assert.That(
                Decode(codecs, 1, 2, batched, bodies[1], out List<byte[]> three, out _),
                Is.EqualTo(CodecDecodeOutcome.Messages)
            );
            Assert.That(Texts(three), Is.EqualTo(new[] { "left", string.Empty, "jump" }));

            // A zstd batch decodes the same way.
            byte[] body = ZstdBody(batch);
            Assert.That(
                Decode(
                    codecs,
                    1,
                    3,
                    CompactCodecSection.Plain(GameDataCodec.Zstd, batch: true),
                    body,
                    out List<byte[]> zstd,
                    out _
                ),
                Is.EqualTo(CodecDecodeOutcome.Messages)
            );
            Assert.That(Texts(zstd), Is.EqualTo(new[] { "left", string.Empty, "jump" }));
            Assert.That(codecs.TryTakeResync(0, out _), Is.False);
        }

        [Test]
        public void AFailedZstdBodyAffectsOnlyItsFrame()
        {
            using GameDataCodecs codecs = Room(
                new[] { Player(2, 1, Ids(0, 1)) },
                Array.Empty<SpectatorInfo>()
            );
            List<byte[]> bodies = StreamBodies(Repetitive(100), Repetitive(80));
            Assert.That(
                Decode(codecs, 1, 1, Stream(1)!.Value, bodies[0], out _, out _),
                Is.EqualTo(CodecDecodeOutcome.Messages)
            );

            // The server golden's opaque body is not a zstd body.
            Assert.That(
                Decode(
                    codecs,
                    1,
                    2,
                    Zstd()!.Value,
                    new byte[] { 0x28, 0xb5, 0x2f, 0xfd, 0x00, 0x01 },
                    out _,
                    out bool recovery
                ),
                Is.EqualTo(CodecDecodeOutcome.Failed)
            );
            Assert.That(recovery, Is.False);

            // A zstd body above the cap fails too.
            Assert.That(
                Decode(
                    codecs,
                    1,
                    3,
                    Zstd()!.Value,
                    ZstdBody(Repetitive(5000)),
                    out _,
                    out recovery
                ),
                Is.EqualTo(CodecDecodeOutcome.Failed)
            );
            Assert.That(recovery, Is.False);

            // A batch bit over a body that is no batch fails its frame.
            Assert.That(
                Decode(
                    codecs,
                    1,
                    4,
                    CompactCodecSection.Plain(GameDataCodec.Zstd, batch: true),
                    ZstdBody(new byte[] { 0x05, 0x01 }),
                    out _,
                    out recovery
                ),
                Is.EqualTo(CodecDecodeOutcome.Failed)
            );
            Assert.That(recovery, Is.False);

            // The stream is untouched.
            Assert.That(
                Decode(codecs, 1, 5, Stream(null)!.Value, bodies[1], out _, out _),
                Is.EqualTo(CodecDecodeOutcome.Messages)
            );
            Assert.That(codecs.TryTakeResync(0, out _), Is.False);
        }

        [Test]
        public void AFailedStreamBodyStartsOneRecoveryThatRetriesEverySecond()
        {
            using GameDataCodecs codecs = Room(
                new[] { Player(2, 1, Ids(0, 1)) },
                Array.Empty<SpectatorInfo>()
            );
            List<byte[]> bodies = StreamBodies(Repetitive(100), Repetitive(90), Repetitive(80));
            Assert.That(
                Decode(codecs, 1, 1, Stream(1)!.Value, bodies[0], out _, out _),
                Is.EqualTo(CodecDecodeOutcome.Messages)
            );

            // A corrupt body (a reserved zstd block type) fails.
            Assert.That(
                Decode(
                    codecs,
                    1,
                    2,
                    Stream(null)!.Value,
                    new byte[] { 0xff, 0xff, 0xff, 0xff },
                    out _,
                    out bool recovery
                ),
                Is.EqualTo(CodecDecodeOutcome.Failed)
            );
            Assert.That(recovery, Is.True);
            Assert.That(codecs.InRecovery(1), Is.True);
            Assert.That(codecs.NextDeadline(), Is.Null, "no request has gone out yet");
            const long start = 10_000;
            Assert.That(codecs.TryTakeResync(start, out uint index), Is.True);
            Assert.That(index, Is.EqualTo(1u));
            Assert.That(codecs.TryTakeResync(start, out _), Is.False, "one request per recovery");
            Assert.That(
                codecs.NextDeadline(),
                Is.EqualTo(start + GameDataCodecs.ResyncRetryMilliseconds)
            );

            // Until the sender resets, its stream frames are dropped without an event or a second recovery.
            Assert.That(
                Decode(codecs, 1, 3, Stream(null)!.Value, bodies[1], out _, out _),
                Is.EqualTo(CodecDecodeOutcome.Ignored)
            );
            Assert.That(
                Decode(codecs, 1, 4, Stream(null)!.Value, bodies[2], out _, out _),
                Is.EqualTo(CodecDecodeOutcome.Ignored)
            );
            Assert.That(codecs.TryTakeResync(start, out _), Is.False);

            // No reset within a second: the request goes out again.
            codecs.PollRecoveries(start + GameDataCodecs.ResyncRetryMilliseconds - 1);
            Assert.That(codecs.TryTakeResync(start, out _), Is.False);
            long retry = start + GameDataCodecs.ResyncRetryMilliseconds;
            codecs.PollRecoveries(retry);
            Assert.That(codecs.NextDeadline(), Is.Null);
            Assert.That(codecs.TryTakeResync(retry, out index), Is.True);
            Assert.That(index, Is.EqualTo(1u));
            Assert.That(
                codecs.NextDeadline(),
                Is.EqualTo(retry + GameDataCodecs.ResyncRetryMilliseconds)
            );

            // The sender's next reset frame ends the recovery and decodes.
            List<byte[]> fresh = StreamBodies(Repetitive(70), Repetitive(60));
            Assert.That(
                Decode(codecs, 1, 5, Stream(3)!.Value, fresh[0], out List<byte[]> reset, out _),
                Is.EqualTo(CodecDecodeOutcome.Messages)
            );
            Assert.That(reset, Is.EqualTo(new[] { Repetitive(70) }));
            Assert.That(codecs.InRecovery(1), Is.False);
            Assert.That(codecs.NextDeadline(), Is.Null);
            Assert.That(
                Decode(codecs, 1, 6, Stream(null)!.Value, fresh[1], out List<byte[]> next, out _),
                Is.EqualTo(CodecDecodeOutcome.Messages)
            );
            Assert.That(next, Is.EqualTo(new[] { Repetitive(60) }));
        }

        [Test]
        public void AStreamFrameWithoutAResetFromANewSenderStartsARecovery()
        {
            using GameDataCodecs codecs = Room(
                new[] { Player(2, 1, Ids(0, 1)) },
                Array.Empty<SpectatorInfo>()
            );
            List<byte[]> bodies = StreamBodies(Repetitive(100), Repetitive(90));
            Assert.That(
                Decode(codecs, 1, 2, Stream(null)!.Value, bodies[1], out _, out bool recovery),
                Is.EqualTo(CodecDecodeOutcome.Failed)
            );
            Assert.That(recovery, Is.True);
            Assert.That(codecs.TryTakeResync(0, out uint index), Is.True);
            Assert.That(index, Is.EqualTo(1u));
        }

        [Test]
        public void ABodyAboveTheCapFailsAndRecovers()
        {
            using GameDataCodecs codecs = Room(
                new[] { Player(2, 1, Ids(0, 1)) },
                Array.Empty<SpectatorInfo>()
            );
            List<byte[]> bodies = StreamBodies(Repetitive(5000));
            Assert.That(
                Decode(codecs, 1, 1, Stream(1)!.Value, bodies[0], out _, out bool recovery),
                Is.EqualTo(CodecDecodeOutcome.Failed)
            );
            Assert.That(recovery, Is.True);
        }

        [Test]
        public void ADeliveryGapStartsARecoveryOnlyWhileTheStreamIsHeld()
        {
            using GameDataCodecs codecs = Room(
                new[] { Player(2, 1, Ids(0, 1)) },
                Array.Empty<SpectatorInfo>()
            );

            // No stream held yet.
            codecs.DeliveryGap(1, 3);
            Assert.That(codecs.TryTakeResync(0, out _), Is.False);
            List<byte[]> bodies = StreamBodies(Repetitive(100));
            Assert.That(
                Decode(codecs, 1, 5, Stream(1)!.Value, bodies[0], out _, out _),
                Is.EqualTo(CodecDecodeOutcome.Messages)
            );

            // A gap before the stream's reset frame cannot affect it; a gap after it can.
            codecs.DeliveryGap(1, 4);
            Assert.That(codecs.InRecovery(1), Is.False);
            codecs.DeliveryGap(1, 7);
            Assert.That(codecs.InRecovery(1), Is.True);
            Assert.That(codecs.TryTakeResync(0, out uint index), Is.True);
            Assert.That(index, Is.EqualTo(1u));

            // A second gap during the recovery starts nothing new; another sender's gap is its own.
            codecs.DeliveryGap(1, 9);
            Assert.That(codecs.TryTakeResync(0, out _), Is.False);
            codecs.DeliveryGap(2, 9);
            Assert.That(codecs.InRecovery(2), Is.False);
        }

        [Test]
        public void AnIncarnationEndEndsItsRecoveryAndRetirementDropsItsState()
        {
            List<byte[]> bodies = StreamBodies(Repetitive(100), Repetitive(90));
            using (
                GameDataCodecs codecs = Room(
                    new[] { Player(2, 1, Ids(0, 1)) },
                    Array.Empty<SpectatorInfo>()
                )
            )
            {
                Assert.That(
                    Decode(codecs, 1, 2, Stream(null)!.Value, bodies[1], out _, out _),
                    Is.EqualTo(CodecDecodeOutcome.Failed)
                );

                // The request has not gone out yet: it is withdrawn.
                codecs.PlayerLeft(Id(2), 1);
                Assert.That(codecs.InRecovery(1), Is.False);
                Assert.That(codecs.TryTakeResync(0, out _), Is.False);
                Assert.That(codecs.NextDeadline(), Is.Null);

                // Trailing stream frames of the ended incarnation start nothing.
                Assert.That(
                    Decode(codecs, 1, 3, Stream(null)!.Value, bodies[1], out _, out _),
                    Is.EqualTo(CodecDecodeOutcome.Ignored)
                );
                Assert.That(codecs.TrackedSenders, Is.EqualTo(1));
                codecs.RetainSenders(new SenderIndexTable());
                Assert.That(codecs.TrackedSenders, Is.EqualTo(0));
            }

            // A reconnect ends the old incarnation's recovery; the new index starts clean.
            using (
                GameDataCodecs codecs = Room(
                    new[] { Player(2, 1, Ids(0, 1)) },
                    Array.Empty<SpectatorInfo>()
                )
            )
            {
                Assert.That(
                    Decode(codecs, 1, 2, Stream(null)!.Value, bodies[1], out _, out _),
                    Is.EqualTo(CodecDecodeOutcome.Failed)
                );
                Assert.That(codecs.TryTakeResync(0, out _), Is.True);
                codecs.PlayerReconnected(Id(2), 4, Player(2, 4, Ids(0, 1)), 1);
                Assert.That(codecs.InRecovery(1), Is.False);
                Assert.That(codecs.NextDeadline(), Is.Null);
                Assert.That(
                    Decode(codecs, 4, 1, Stream(4)!.Value, bodies[0], out _, out _),
                    Is.EqualTo(CodecDecodeOutcome.Messages)
                );
            }
        }

        [Test]
        public void AnEndedIncarnationStillDecodesTrailingFramesWithAHealthyDecoder()
        {
            using GameDataCodecs codecs = Room(
                new[] { Player(2, 1, Ids(0, 1)) },
                Array.Empty<SpectatorInfo>()
            );
            List<byte[]> bodies = StreamBodies(Repetitive(100), Repetitive(90));
            Assert.That(
                Decode(codecs, 1, 1, Stream(1)!.Value, bodies[0], out _, out _),
                Is.EqualTo(CodecDecodeOutcome.Messages)
            );
            codecs.PlayerLeft(Id(2), 1);
            Assert.That(
                Decode(
                    codecs,
                    1,
                    2,
                    Stream(null)!.Value,
                    bodies[1],
                    out List<byte[]> trailing,
                    out _
                ),
                Is.EqualTo(CodecDecodeOutcome.Messages)
            );
            Assert.That(trailing, Is.EqualTo(new[] { Repetitive(90) }));

            // A failure there starts no recovery.
            Assert.That(
                Decode(
                    codecs,
                    1,
                    3,
                    Stream(null)!.Value,
                    new byte[] { 0xff, 0xff, 0xff },
                    out _,
                    out bool recovery
                ),
                Is.EqualTo(CodecDecodeOutcome.Failed)
            );
            Assert.That(recovery, Is.False);
            Assert.That(codecs.TryTakeResync(0, out _), Is.False);
        }

        [Test]
        public void ARoomChangeOrDisconnectClearsEveryDecoderAndRecovery()
        {
            using GameDataCodecs codecs = Room(
                new[] { Player(2, 1, Ids(0, 1)) },
                Array.Empty<SpectatorInfo>()
            );
            List<byte[]> bodies = StreamBodies(Repetitive(100), Repetitive(90));
            Assert.That(
                Decode(codecs, 1, 1, Stream(1)!.Value, bodies[0], out _, out _),
                Is.EqualTo(CodecDecodeOutcome.Messages)
            );
            codecs.LeaveRoom();
            Assert.That(codecs.TrackedSenders, Is.EqualTo(0));
            Assert.That(codecs.StreamNeedsReset, Is.True);

            // Without the decoder state the continuation cannot decode.
            Assert.That(
                Decode(codecs, 1, 2, Stream(null)!.Value, bodies[1], out _, out bool recovery),
                Is.EqualTo(CodecDecodeOutcome.Failed)
            );
            Assert.That(recovery, Is.True);
            codecs.ClearConnection();
            Assert.That(codecs.IsNegotiated, Is.False);
            Assert.That(codecs.TrackedSenders, Is.EqualTo(0));
            Assert.That(codecs.TryTakeResync(0, out _), Is.False);
        }

        [Test]
        public void EncodedStreamFramesDecodeOnTheOtherSide()
        {
            using GameDataCodecs sender = Room(
                new[] { Player(2, 1, Ids(0, 1)) },
                Array.Empty<SpectatorInfo>()
            );
            using GameDataCodecs receiver = new GameDataCodecs();
            receiver.Negotiate(GameDataCodecSet.All);
            receiver.EnterRoom(
                Id(2),
                new[] { Player(2, 1, Ids(0, 1)), Player(Own, 0, Ids(0, 1)) },
                null
            );
            ulong seq = 1;
            foreach (int length in new[] { 100, 300, 17, 1000, 64 })
            {
                byte[] payload = Repetitive(length);
                Assert.That(
                    sender.TryEncode(
                        GameDataFormatToken.MessagePack,
                        payload,
                        GameDataClass.Reliable,
                        GameDataCodecs.DefaultDecodeCap,
                        BodyLimit,
                        out CompactCodecSection section,
                        out byte[] body
                    ),
                    Is.True
                );
                Assert.That(
                    Decode(receiver, 0, seq++, section, body, out List<byte[]> decoded, out _),
                    Is.EqualTo(CodecDecodeOutcome.Messages)
                );
                Assert.That(decoded, Is.EqualTo(new[] { payload }));
            }
        }

        [Test]
        public void TheResyncRequestedPayloadDecodes()
        {
            Assert.That(
                GameDataCodecNegotiation.TryDecodeResyncRequested(
                    Encoding.ASCII.GetBytes("{\"by\":7}"),
                    out uint by
                ),
                Is.True
            );
            Assert.That(by, Is.EqualTo(7u));
            Assert.That(
                GameDataCodecNegotiation.TryDecodeResyncRequested(
                    Encoding.ASCII.GetBytes("{\"by\":7,\"extra\":1}"),
                    out _
                ),
                Is.True
            );
            Assert.That(
                GameDataCodecNegotiation.TryDecodeResyncRequested(
                    Encoding.ASCII.GetBytes("{}"),
                    out _
                ),
                Is.False
            );
            Assert.That(
                GameDataCodecNegotiation.TryDecodeResyncRequested(
                    Encoding.ASCII.GetBytes("{\"by\":-1}"),
                    out _
                ),
                Is.False
            );
            Assert.That(
                GameDataCodecNegotiation.TryDecodeResyncRequested(
                    Encoding.ASCII.GetBytes("{\"by\":1,\"by\":2}"),
                    out _
                ),
                Is.False
            );
        }

        [Test]
        public void TheHandshakeRequestsCodecsOnlyBesideCompactFrames()
        {
            string[] compact = { SignalFishClientInfo.CompactGameDataCapability };
            AuthenticateMessage on = GameDataCodecNegotiation.ApplyRequest(
                new AuthenticateMessage(
                    appId: "a",
                    protocolVersion: 3,
                    requestedCapabilities: compact
                ),
                compactEnabled: true,
                codecsEnabled: true
            );
            Assert.That(on.RequestedCapabilities, Is.EqualTo(CompactAndCodecs));
            Assert.That(
                Written(on),
                Does.Contain(
                    "\"requested_capabilities\": [\"compact_game_data\", \"game_data_codecs\"], \"game_data_codecs\": [0, 1]}"
                )
            );

            // The server default version counts as v3; a v2 request never asks.
            AuthenticateMessage unversioned = GameDataCodecNegotiation.ApplyRequest(
                new AuthenticateMessage(requestedCapabilities: compact),
                true,
                true
            );
            Assert.That(unversioned.RequestedCapabilities, Has.Member("game_data_codecs"));
            AuthenticateMessage v2 = GameDataCodecNegotiation.ApplyRequest(
                new AuthenticateMessage(protocolVersion: 2, requestedCapabilities: compact),
                true,
                true
            );
            Assert.That(v2.RequestedCapabilities, Is.EqualTo(compact));

            // Off, or without compact frames, the token is removed.
            string[] both = { "game_data_codecs", "compact_game_data" };
            AuthenticateMessage off = GameDataCodecNegotiation.ApplyRequest(
                new AuthenticateMessage(protocolVersion: 3, requestedCapabilities: both),
                true,
                false
            );
            Assert.That(off.RequestedCapabilities, Is.EqualTo(compact));
            Assert.That(Written(off), Does.Not.Contain("game_data_codecs"));
            AuthenticateMessage alone = GameDataCodecNegotiation.ApplyRequest(
                new AuthenticateMessage(protocolVersion: 3, requestedCapabilities: CodecsAlone),
                false,
                true
            );
            Assert.That(alone.RequestedCapabilities, Is.Empty);

            // A handshake already in the wanted shape passes untouched, and no list stays no list.
            AuthenticateMessage same = GameDataCodecNegotiation.ApplyRequest(on, true, true);
            Assert.That(same.RequestedCapabilities, Is.SameAs(on.RequestedCapabilities));
            Assert.That(
                GameDataCodecNegotiation
                    .ApplyRequest(new AuthenticateMessage(appId: "a"), true, true)
                    .RequestedCapabilities,
                Is.Null
            );
        }

        [Test]
        public void TheHandshakeRequestsCompactFramesByDefaultOnV3()
        {
            // On (the default), a v3 or later handshake asks without a list, and after the app's tokens.
            Assert.That(Requested(3, null, true, true), Is.EqualTo(CompactAndCodecs));
            Assert.That(Requested(4, null, true, true), Is.EqualTo(CompactAndCodecs));
            Assert.That(
                Requested(3, RoomOperationIds, true, true),
                Is.EqualTo(RoomOperationIdsThenCompactAndCodecs)
            );
            Assert.That(
                Requested(3, CodecsAlone, true, true),
                Is.EqualTo(CompactAndCodecs),
                "a listed codecs token gets its compact request"
            );
            Assert.That(Requested(3, null, true, false), Is.EqualTo(CompactAlone));
            Assert.That(
                Written(
                    GameDataCodecNegotiation.ApplyRequest(
                        new AuthenticateMessage(appId: "a", protocolVersion: 3),
                        true,
                        true
                    )
                ),
                Is.EqualTo(
                    "{\"type\": \"Authenticate\", \"data\": {\"app_id\": \"a\", \"protocol_version\": 3, "
                        + "\"requested_capabilities\": [\"compact_game_data\", \"game_data_codecs\"], "
                        + "\"game_data_codecs\": [0, 1]}}"
                )
            );

            // Below v3, or without a version, nothing is added: the v2 floor bytes never change.
            Assert.That(Requested(null, null, true, true), Is.Null);
            Assert.That(Requested(2, null, true, true), Is.Null);
            Assert.That(Requested(2, RoomOperationIds, true, true), Is.EqualTo(RoomOperationIds));

            // Off, the token is removed even when the app lists it, and codecs go with it.
            Assert.That(Requested(3, null, false, true), Is.Null);
            Assert.That(
                Requested(3, CompactRoomOperationIdsAndCodecs, false, true),
                Is.EqualTo(RoomOperationIds)
            );
            Assert.That(Requested(null, CompactAlone, false, true), Is.Empty);
        }

        [Test]
        public void TheResyncMessageWritesItsSenderIndex()
        {
            ArrayBufferWriter<byte> output = new ArrayBufferWriter<byte>();
            EnvelopeWriter.WriteGameDataCodecResync(output, 300);
            Assert.That(
                Encoding.ASCII.GetString(output.WrittenSpan),
                Is.EqualTo("{\"type\": \"GameDataCodecResync\", \"data\": {\"sender_index\": 300}}")
            );
        }

        private static IReadOnlyList<string>? Requested(
            uint? protocolVersion,
            string[]? requested,
            bool compactEnabled,
            bool codecsEnabled
        )
        {
            return GameDataCodecNegotiation
                .ApplyRequest(
                    new AuthenticateMessage(
                        protocolVersion: protocolVersion,
                        requestedCapabilities: requested
                    ),
                    compactEnabled,
                    codecsEnabled
                )
                .RequestedCapabilities;
        }

        private static string Written(in AuthenticateMessage message)
        {
            ArrayBufferWriter<byte> output = new ArrayBufferWriter<byte>();
            EnvelopeWriter.WriteAuthenticate(output, message);
            return Encoding.ASCII.GetString(output.WrittenSpan);
        }

        private static Guid Id(int n)
        {
            return new Guid(n, 0, 0, new byte[8]);
        }

        private static GameDataCodecSet Ids(params int[] ids)
        {
            GameDataCodecSet set = GameDataCodecSet.Empty;
            foreach (int id in ids)
            {
                Assert.That(GameDataCodecSet.TryFromId(id, out GameDataCodec codec), Is.True);
                set = set.With(codec);
            }

            return set;
        }

        private static PlayerInfo Player(
            int n,
            uint index,
            GameDataCodecSet? codecs,
            string format = "message_pack"
        )
        {
            return new PlayerInfo(
                Id(n),
                "player-" + n,
                false,
                false,
                null,
                1,
                0,
                index,
                codecs,
                codecs.HasValue ? format : null
            );
        }

        private static SpectatorInfo Spectator(
            int n,
            uint? index,
            GameDataCodecSet? codecs,
            string format = "message_pack"
        )
        {
            return new SpectatorInfo(
                Id(n),
                "spectator-" + n,
                null,
                index,
                codecs,
                codecs.HasValue ? format : null
            );
        }

        /// <summary>A negotiated state in a room with <paramref name="others"/> besides this client (index 0).</summary>
        private static GameDataCodecs Room(PlayerInfo[] others, SpectatorInfo[] spectators)
        {
            GameDataCodecs codecs = new GameDataCodecs();
            codecs.Negotiate(GameDataCodecSet.All);
            List<PlayerInfo> players = new List<PlayerInfo> { Player(Own, 0, Ids(0, 1)) };
            players.AddRange(others);
            codecs.EnterRoom(Id(Own), players, spectators);
            return codecs;
        }

        private static CompactCodecSection? Section(
            GameDataCodecs codecs,
            byte[] payload,
            GameDataClass classification,
            int cap = GameDataCodecs.DefaultDecodeCap
        )
        {
            return codecs.TryEncode(
                GameDataFormatToken.MessagePack,
                payload,
                classification,
                cap,
                BodyLimit,
                out CompactCodecSection section,
                out _
            )
                ? section
                : (CompactCodecSection?)null;
        }

        private static bool Encode(
            GameDataCodecs codecs,
            byte[] payload,
            out CompactCodecSection section,
            out byte[] body
        )
        {
            return codecs.TryEncode(
                GameDataFormatToken.MessagePack,
                payload,
                GameDataClass.Reliable,
                GameDataCodecs.DefaultDecodeCap,
                BodyLimit,
                out section,
                out body
            );
        }

        /// <summary>The client frame length of a reliable broadcast, with the codec section if any.</summary>
        private static int FrameLength(byte[] payload, CompactCodecSection? section, byte[] body)
        {
            CompactGameDataFrame frame = CompactGameDataFrame.ClientBroadcast(
                GameDataFormatToken.MessagePack,
                GameDataClass.Reliable,
                0,
                payload
            );
            if (section.HasValue)
            {
                frame = frame.WithCodec(section.GetValueOrDefault(), body);
            }

            return frame.ClientLength;
        }

        private static CompactCodecSection? Stream(uint? basis)
        {
            return basis.HasValue
                ? CompactCodecSection.Reset(GameDataCodec.ZstdStream, basis.GetValueOrDefault())
                : CompactCodecSection.Plain(GameDataCodec.ZstdStream);
        }

        private static CompactCodecSection? Zstd()
        {
            return CompactCodecSection.Plain(GameDataCodec.Zstd);
        }

        private static CodecDecodeOutcome Decode(
            GameDataCodecs codecs,
            uint index,
            ulong seq,
            CompactCodecSection section,
            byte[] body,
            out List<byte[]> messages,
            out bool recovery
        )
        {
            List<ReadOnlyMemory<byte>> decoded = new List<ReadOnlyMemory<byte>>();
            CodecDecodeOutcome outcome = codecs.Decode(
                index,
                seq,
                section,
                body,
                Cap,
                decoded,
                out _,
                out recovery
            );
            messages = new List<byte[]>();
            foreach (ReadOnlyMemory<byte> message in decoded)
            {
                messages.Add(message.ToArray());
            }

            return outcome;
        }

        /// <summary>Encodes <paramref name="payloads"/> through one sender's stream encoder, the first one a reset.</summary>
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

        private static string[] Texts(List<byte[]> messages)
        {
            string[] texts = new string[messages.Count];
            for (int i = 0; i < messages.Count; i++)
            {
                texts[i] = Encoding.ASCII.GetString(messages[i]);
            }

            return texts;
        }

        /// <summary>A compressible payload of <paramref name="length"/> bytes.</summary>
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

        private static byte[] Filled(int length)
        {
            byte[] payload = new byte[length];
            payload.AsSpan().Fill(0x90);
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
    }
}
