namespace SignalFish.Client.Tests.V3
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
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
    using SignalFish.Client.V3;

    /// <summary>
    /// Outbound game-data batching (#174, slice C; the Rust SDK's #319):
    /// the modes and their limits, the hold and flush rules of both
    /// clients, and batch frames that decode on the other side.
    /// </summary>
    [TestFixture]
    public sealed class GameDataBatchingTests
    {
        private const string Own = "00000000-0000-0000-0000-00000000000a";
        private const string Peer = "00000000-0000-0000-0000-00000000000b";
        private const int DecodeCap = 8 * 1024 * 1024;

        private const string CodecCapabilities =
            "[\"reconnection\", \"spectators\", \"authority\", \"room_operation_ids\", "
            + "\"compact_game_data\", \"game_data_codecs\"]";

        private static readonly string[] CompactRequest =
        {
            SignalFishClientInfo.CompactGameDataCapability,
        };

        /*
            ------------------------------------------------------------------
            Modes and limits
            ------------------------------------------------------------------
        */

        [Test]
        public void OffIsTheDefault()
        {
            Assert.That(default(GameDataBatching), Is.EqualTo(GameDataBatching.Off));
            Assert.That(GameDataBatching.Off.Mode, Is.EqualTo(GameDataBatchingMode.Off));
            Assert.That(GameDataBatching.PerTick.Mode, Is.EqualTo(GameDataBatchingMode.PerTick));
            Assert.That(
                new PollingClientOptions().GameDataBatching,
                Is.EqualTo(GameDataBatching.Off)
            );
            Assert.That(
                new SignalFishClientOptions().GameDataBatching,
                Is.EqualTo(GameDataBatching.Off)
            );
            Assert.That(
                new PollingClientOptions()
                    .WithGameDataBatching(GameDataBatching.PerTick)
                    .GameDataBatching,
                Is.EqualTo(GameDataBatching.PerTick)
            );
        }

        [Test]
        public void TheModeZeroIsAnObsoleteNoneSentinel()
        {
            Assert.That(Enum.GetName(typeof(GameDataBatchingMode), 0), Is.EqualTo("None"));
            Assert.That(
                typeof(GameDataBatchingMode)
                    .GetField("None")!
                    .IsDefined(typeof(ObsoleteAttribute), inherit: false),
                Is.True
            );

            // The zero mode of default(GameDataBatching) still reads as Off.
            Assert.That(default(GameDataBatching).Mode, Is.EqualTo(GameDataBatchingMode.Off));
            Assert.That(default(GameDataBatching).ToString(), Is.EqualTo("Off"));
            Assert.That(
                default(GameDataBatching).GetHashCode(),
                Is.EqualTo(GameDataBatching.Off.GetHashCode())
            );
        }

        [Test]
        public void TheWindowAcceptsItsBounds()
        {
            GameDataBatching low = GameDataBatching.Window(
                GameDataBatching.MinWindowDelay,
                GameDataBatching.MinWindowBytes,
                GameDataBatching.MinWindowMessages
            );
            Assert.That(low.Mode, Is.EqualTo(GameDataBatchingMode.Window));
            Assert.That(low.MaxDelay, Is.EqualTo(TimeSpan.FromMilliseconds(1)));
            Assert.That(low.MaxBytes, Is.EqualTo(64));
            Assert.That(low.MaxMessages, Is.EqualTo(2));
            GameDataBatching high = GameDataBatching.Window(
                GameDataBatching.MaxWindowDelay,
                GameDataBatching.MaxWindowBytes,
                GameDataBatching.MaxWindowMessages
            );
            Assert.That(
                high,
                Is.EqualTo(GameDataBatching.Window(TimeSpan.FromSeconds(1), 1024 * 1024, 4096))
            );
            Assert.That(high, Is.Not.EqualTo(low));
            Assert.That(
                high.ToString(),
                Is.EqualTo("Window(maxDelay=1000 ms, maxBytes=1048576, maxMessages=4096)")
            );
            Assert.That(GameDataBatching.PerTick.ToString(), Is.EqualTo("PerTick"));
        }

        [TestCase(0, 4096, 16, "maxDelay")]
        [TestCase(1001, 4096, 16, "maxDelay")]
        [TestCase(5, 63, 16, "maxBytes")]
        [TestCase(5, (1024 * 1024) + 1, 16, "maxBytes")]
        [TestCase(5, 4096, 1, "maxMessages")]
        [TestCase(5, 4096, 4097, "maxMessages")]
        public void TheWindowRefusesValuesOutOfRange(
            int delayMilliseconds,
            int maxBytes,
            int maxMessages,
            string parameter
        )
        {
            ArgumentOutOfRangeException? refused = Assert.Throws<ArgumentOutOfRangeException>(() =>
                GameDataBatching.Window(
                    TimeSpan.FromMilliseconds(delayMilliseconds),
                    maxBytes,
                    maxMessages
                )
            );
            Assert.That(refused!.ParamName, Is.EqualTo(parameter));
        }

        [Test]
        public void TheLimitsFollowTheModeAndBothCaps()
        {
            // The values of the Rust SDK's limits_follow_the_mode_and_both_caps.
            Assert.That(
                BatchLimits.TryOf(GameDataBatching.Off, 65_536, DecodeCap, out _),
                Is.False
            );
            Assert.That(
                BatchLimits.TryOf(
                    GameDataBatching.PerTick,
                    65_536,
                    DecodeCap,
                    out BatchLimits tick
                ),
                Is.True
            );
            Assert.That(tick.MaxBody, Is.EqualTo(65_152), "65536 - (256 + 128)");
            Assert.That(tick.MaxMessages, Is.EqualTo(4096));
            Assert.That(tick.MaxDelayMilliseconds, Is.Null);

            GameDataBatching window = GameDataBatching.Window(
                TimeSpan.FromMilliseconds(20),
                4096,
                32
            );
            Assert.That(
                BatchLimits.TryOf(window, 65_536, DecodeCap, out BatchLimits limits),
                Is.True
            );
            Assert.That(limits.MaxBody, Is.EqualTo(4096));
            Assert.That(limits.MaxMessages, Is.EqualTo(32));
            Assert.That(limits.MaxDelayMilliseconds, Is.EqualTo(20));
            Assert.That(BatchLimits.TryOf(window, 2048, DecodeCap, out limits), Is.True);
            Assert.That(limits.MaxBody, Is.EqualTo(1912), "a small cap wins: 2048 - (8 + 128)");
            Assert.That(BatchLimits.TryOf(window, 65_536, 1000, out limits), Is.True);
            Assert.That(limits.MaxBody, Is.EqualTo(1000), "so does the decode cap");
            Assert.That(
                BatchLimits.TryOf(GameDataBatching.PerTick, 1 << 20, 50_000, out limits),
                Is.True
            );
            Assert.That(limits.MaxBody, Is.EqualTo(50_000));
            Assert.That(BatchLimits.FramedLength(0), Is.EqualTo(1));
            Assert.That(BatchLimits.FramedLength(127), Is.EqualTo(128));
            Assert.That(BatchLimits.FramedLength(128), Is.EqualTo(130));
            Assert.That(BatchLimits.FramedLength(16_384), Is.EqualTo(16_387));
        }

        /*
            ------------------------------------------------------------------
            Polling client
            ------------------------------------------------------------------
        */

        [Test]
        public async Task APerTickBatchLeavesInTheNextPollAsOneFrame()
        {
            (SignalFishPollingClient client, FakeTransport transport) = await PollingAsync(
                GameDataBatching.PerTick
            );
            List<byte[]> sent = new List<byte[]>();
            for (int i = 0; i < 3; i++)
            {
                sent.Add(Message(i, 100));
                Assert.That(client.SendBinaryGameData(sent[i]).Accepted, Is.True);
            }

            Assert.That(transport.SentBinary, Is.Empty, "held until the end of the tick");
            client.Poll();
            Assert.That(transport.SentBinary, Has.Count.EqualTo(1));
            Assert.That(
                Header(transport.SentBinary[0]),
                Is.EqualTo("8438"),
                "a stream reset batch"
            );
            Assert.That(Decode(transport.SentBinary), Is.EqualTo(sent));
            Assert.That(transport.SentBinary[0].Length, Is.LessThan(150));

            // The next tick continues the stream.
            sent.Add(Message(3, 100));
            sent.Add(Message(4, 100));
            Assert.That(client.SendBinaryGameData(sent[3]).Accepted, Is.True);
            Assert.That(client.SendBinaryGameData(sent[4]).Accepted, Is.True);
            client.Poll();
            Assert.That(transport.SentBinary, Has.Count.EqualTo(2));
            Assert.That(Header(transport.SentBinary[1]), Is.EqualTo("8428"));
            Assert.That(Decode(transport.SentBinary), Is.EqualTo(sent));
        }

        [Test]
        public async Task ASendOfAnotherClassOrKeyFlushesTheHeldBatchFirst()
        {
            (SignalFishPollingClient client, FakeTransport transport) = await PollingAsync(
                GameDataBatching.PerTick
            );
            List<byte[]> sent = new List<byte[]>();
            (GameDataClass Classification, uint Key)[] sends =
            {
                (GameDataClass.Reliable, 7),
                (GameDataClass.Reliable, 9),
                (GameDataClass.Latest, 1),
                (GameDataClass.Latest, 1),
                (GameDataClass.Latest, 2),
                (GameDataClass.Volatile, 0),
            };
            for (int i = 0; i < sends.Length; i++)
            {
                sent.Add(Message(i, 120));
                Assert.That(
                    client
                        .SendBinaryGameData(sent[i], sends[i].Classification, sends[i].Key)
                        .Accepted,
                    Is.True
                );
            }

            client.Poll();
            IReadOnlyList<byte[]> frames = transport.SentBinary;
            Assert.That(frames, Has.Count.EqualTo(4));
            Assert.That(
                Header(frames[0]),
                Is.EqualTo("8438"),
                "reliable: the key does not split it"
            );
            Assert.That(Kind(frames[1]), Is.EqualTo((GameDataClass.Latest, 1u, true)));
            Assert.That(Kind(frames[2]), Is.EqualTo((GameDataClass.Latest, 2u, false)));
            Assert.That(Kind(frames[3]), Is.EqualTo((GameDataClass.Volatile, 0u, false)));
            Assert.That(Decode(frames), Is.EqualTo(sent));
        }

        [Test]
        public async Task AnyOtherCommandFlushesTheHeldBatchFirst()
        {
            (SignalFishPollingClient client, FakeTransport transport) = await PollingAsync(
                GameDataBatching.PerTick
            );
            int before = transport.SentIsText.Count;
            Assert.That(client.SendBinaryGameData(Message(0, 100)).Accepted, Is.True);
            Assert.That(client.SendBinaryGameData(Message(1, 100)).Accepted, Is.True);
            Assert.That(client.SendPlayerReady().Accepted, Is.True);
            IReadOnlyList<bool> kinds = transport.SentIsText;
            Assert.That(kinds, Has.Count.EqualTo(before + 2));
            Assert.That(kinds[before], Is.False, "the batch goes before the command");
            Assert.That(kinds[before + 1], Is.True);
            Assert.That(transport.SentText[before + 1], Does.Contain("PlayerReady"));
            Assert.That(Decode(transport.SentBinary), Has.Count.EqualTo(2));
        }

        [Test]
        public async Task SendAndFlushAndFlushGameDataSendTheHeldBatchAtOnce()
        {
            (SignalFishPollingClient client, FakeTransport transport) = await PollingAsync(
                GameDataBatching.PerTick
            );
            Assert.That(client.SendBinaryGameData(Message(0, 100)).Accepted, Is.True);
            Assert.That(client.SendBinaryGameDataAndFlush(Message(1, 100)).Accepted, Is.True);
            Assert.That(transport.SentBinary, Has.Count.EqualTo(1), "no poll needed");
            Assert.That(Decode(transport.SentBinary), Has.Count.EqualTo(2));

            Assert.That(client.SendBinaryGameData(Message(2, 100)).Accepted, Is.True);
            Assert.That(client.SendBinaryGameData(Message(3, 100)).Accepted, Is.True);
            Assert.That(client.FlushGameData().Accepted, Is.True);
            Assert.That(transport.SentBinary, Has.Count.EqualTo(2));
            Assert.That(client.FlushGameData().Accepted, Is.True, "nothing held");
            Assert.That(transport.SentBinary, Has.Count.EqualTo(2));
            Assert.That(
                Decode(transport.SentBinary),
                Is.EqualTo(
                    new[] { Message(0, 100), Message(1, 100), Message(2, 100), Message(3, 100) }
                )
            );
        }

        [Test]
        public async Task AWindowBatchLeavesAtItsDeadlineOrAtALimit()
        {
            VirtualClock clock = new VirtualClock();
            (SignalFishPollingClient client, FakeTransport transport) = await PollingAsync(
                GameDataBatching.Window(TimeSpan.FromMilliseconds(20), 256, 3),
                clock
            );
            Assert.That(client.SendBinaryGameData(Message(0, 60)).Accepted, Is.True);
            clock.Advance(5);
            Assert.That(client.SendBinaryGameData(Message(1, 60)).Accepted, Is.True);
            client.Poll();
            clock.Advance(14);
            client.Poll();
            Assert.That(transport.SentBinary, Is.Empty, "the oldest message waited 19 ms");
            clock.Advance(1);
            client.Poll();
            Assert.That(transport.SentBinary, Has.Count.EqualTo(1));
            Assert.That(Decode(transport.SentBinary), Has.Count.EqualTo(2));

            // The message limit (3) flushes at once.
            for (int i = 2; i < 5; i++)
            {
                Assert.That(client.SendBinaryGameData(Message(i, 60)).Accepted, Is.True);
            }

            Assert.That(transport.SentBinary, Has.Count.EqualTo(2));

            // The byte limit (256): a message that would pass it flushes the batch first.
            for (int i = 5; i < 9; i++)
            {
                Assert.That(client.SendBinaryGameData(Message(i, 100)).Accepted, Is.True);
            }

            Assert.That(transport.SentBinary, Has.Count.EqualTo(3), "two 101-byte messages fit");
            clock.Advance(20);
            client.Poll();
            Assert.That(transport.SentBinary, Has.Count.EqualTo(4));
            List<byte[]> decoded = Decode(transport.SentBinary);
            Assert.That(decoded, Has.Count.EqualTo(9));
            for (int i = 0; i < decoded.Count; i++)
            {
                Assert.That(decoded[i], Is.EqualTo(Message(i, i < 5 ? 60 : 100)), "message " + i);
            }
        }

        [Test]
        public async Task ABatchHoldsAtMost4096Messages()
        {
            (SignalFishPollingClient client, FakeTransport transport) = await PollingAsync(
                GameDataBatching.PerTick
            );
            for (int i = 0; i < 4096; i++)
            {
                Assert.That(client.SendBinaryGameData(new[] { (byte)i }).Accepted, Is.True);
            }

            Assert.That(transport.SentBinary, Has.Count.EqualTo(1), "the 4096th message flushes");
            Assert.That(client.SendBinaryGameData(new byte[] { 1, 2 }).Accepted, Is.True);
            Assert.That(transport.SentBinary, Has.Count.EqualTo(1));
            client.Poll();
            Assert.That(transport.SentBinary, Has.Count.EqualTo(2));
            List<byte[]> decoded = Decode(transport.SentBinary);
            Assert.That(decoded, Has.Count.EqualTo(4097));
            Assert.That(decoded[4095], Is.EqualTo(new[] { (byte)(4095 % 256) }));
            Assert.That(decoded[4096], Is.EqualTo(new byte[] { 1, 2 }));
        }

        [Test]
        public async Task TheBodyLimitSplitsBatchesAndALargerMessageGoesAlone()
        {
            (SignalFishPollingClient client, FakeTransport transport) = await PollingAsync(
                GameDataBatching.PerTick
            );
            transport.OutboundCapBytes = GameDataCodecs.PortableMaxFrame;
            List<byte[]> sent = new List<byte[]>
            {
                Noise(30_000, 1),
                Noise(30_000, 2),
                Noise(30_000, 3),
                Noise(65_200, 4),
            };
            foreach (byte[] payload in sent)
            {
                Assert.That(client.SendBinaryGameData(payload).Accepted, Is.True);
            }

            // The third message would pass the 65,123-byte body limit; the fourth fits no batch.
            IReadOnlyList<byte[]> frames = transport.SentBinary;
            Assert.That(frames, Has.Count.EqualTo(3));
            Assert.That(Header(frames[0]), Is.EqualTo("8438"), "a stream batch of two");
            Assert.That(Header(frames[1]), Is.EqualTo("8420"), "a batch of one is a single frame");
            Assert.That(Header(frames[2]), Is.EqualTo("04"), "plain: above the stream limit");
            foreach (byte[] frame in frames)
            {
                Assert.That(frame.Length, Is.LessThanOrEqualTo(GameDataCodecs.PortableMaxFrame));
            }

            Assert.That(Decode(frames), Is.EqualTo(sent));
            Assert.That(transport.IsConnected, Is.True);
        }

        [Test]
        public async Task ASendForWhichTheRoomSelectsNoCodecGoesAtOnce()
        {
            (SignalFishPollingClient client, FakeTransport transport) = await PollingAsync(
                GameDataBatching.PerTick,
                peerCodecs: null
            );
            Assert.That(client.SendBinaryGameData(Message(0, 100)).Accepted, Is.True);
            Assert.That(client.SendBinaryGameData(Message(1, 100)).Accepted, Is.True);
            Assert.That(transport.SentBinary, Has.Count.EqualTo(2));
            Assert.That(Header(transport.SentBinary[0]), Is.EqualTo("04"));
            Assert.That(client.FlushGameData().Accepted, Is.True);
            Assert.That(transport.SentBinary, Has.Count.EqualTo(2));
        }

        [Test]
        public async Task AZstdBatchThatSavesNothingGoesAsSingleFrames()
        {
            (SignalFishPollingClient client, FakeTransport transport) = await PollingAsync(
                GameDataBatching.PerTick
            );
            byte[] first = Noise(100, 1);
            byte[] second = Noise(100, 2);
            Assert.That(
                client.SendBinaryGameData(first, GameDataClass.Latest, 1).Accepted,
                Is.True
            );
            Assert.That(
                client.SendBinaryGameData(second, GameDataClass.Latest, 1).Accepted,
                Is.True
            );
            client.Poll();
            IReadOnlyList<byte[]> frames = transport.SentBinary;
            Assert.That(frames, Has.Count.EqualTo(2));
            Assert.That(Kind(frames[0]), Is.EqualTo((GameDataClass.Latest, 1u, false)));
            Assert.That(Decode(frames), Is.EqualTo(new[] { first, second }));
        }

        [Test]
        public async Task TheConnectionEndDropsTheHeldMessages()
        {
            VirtualClock clock = new VirtualClock();
            (SignalFishPollingClient client, FakeTransport transport) = await PollingAsync(
                GameDataBatching.Window(TimeSpan.FromMilliseconds(50), 4096, 64),
                clock
            );
            Assert.That(client.SendBinaryGameData(Message(0, 100)).Accepted, Is.True);
            transport.Abort();
            for (int poll = 0; poll < 5 && client.IsConnected; poll++)
            {
                client.Poll();
            }

            Assert.That(client.IsConnected, Is.False);
            clock.Advance(100);
            client.Poll();

            // The end dropped the held message: a flush is refused first, as every send is.
            Assert.That(client.FlushGameData().Refusal, Is.EqualTo(AdmissionError.NotConnected));
            Assert.That(transport.SentBinary, Is.Empty);

            (SignalFishPollingClient disposed, FakeTransport disposedTransport) =
                await PollingAsync(GameDataBatching.PerTick);
            Assert.That(disposed.SendBinaryGameData(Message(0, 100)).Accepted, Is.True);
            await disposed.DisposeAsync();
            Assert.That(disposed.FlushGameData().Refusal, Is.EqualTo(AdmissionError.NotConnected));
            Assert.That(disposedTransport.SentBinary, Is.Empty);

            SignalFishPollingClient unconnected = new SignalFishPollingClient(
                new FakeTransport(),
                new VirtualClock(),
                new PollingClientOptions().WithGameDataBatching(GameDataBatching.PerTick)
            );
            Assert.That(
                unconnected.FlushGameData().Refusal,
                Is.EqualTo(AdmissionError.NotConnected)
            );
        }

        /*
            ------------------------------------------------------------------
            Async client
            ------------------------------------------------------------------
        */

        [Test]
        public async Task TheAsyncPerTickBatchLeavesAtFlushGameData()
        {
            (SignalFishClient client, FakeTransport transport) = await AsyncClientAsync(
                GameDataBatching.PerTick
            );
            List<byte[]> sent = new List<byte[]>();
            for (int i = 0; i < 3; i++)
            {
                sent.Add(Message(i, 100));
                Assert.That(client.SendBinaryGameData(sent[i]).Accepted, Is.True);
            }

            Assert.That(client.FlushGameData().Accepted, Is.True);
            int text = transport.SentIsText.Count - transport.SentBinary.Count;
            Assert.That(client.SendPlayerReady().Accepted, Is.True);
            using CancellationTokenSource deadline = new CancellationTokenSource(
                TimeSpan.FromSeconds(60)
            );
            Assert.That(await transport.WaitSentTextAsync(text + 1, deadline.Token), Is.True);
            Assert.That(transport.SentBinary, Has.Count.EqualTo(1));
            Assert.That(Header(transport.SentBinary[0]), Is.EqualTo("8438"));
            Assert.That(Decode(transport.SentBinary), Is.EqualTo(sent));
            await client.DisposeAsync();
        }

        [Test]
        public async Task TheAsyncFlushIsWantedOnlyAfterAHeldSend()
        {
            (SignalFishClient client, FakeTransport transport) = await AsyncClientAsync(
                GameDataBatching.PerTick
            );
            Assert.That(client.FlushGameData().Accepted, Is.True);

            // Stall the wire so the driver holds the queue still.
            TaskCompletionSource<bool> wire = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            transport.HoldSendsUntil(wire);
            int text = transport.SentIsText.Count - transport.SentBinary.Count;
            Assert.That(client.SendPlayerReady().Accepted, Is.True);
            using CancellationTokenSource deadline = new CancellationTokenSource(
                TimeSpan.FromSeconds(60)
            );
            Assert.That(await transport.WaitSentTextAsync(text + 1, deadline.Token), Is.True);
            int free = client.SendCapacity;

            Assert.That(client.FlushGameData().Accepted, Is.True);
            Assert.That(client.SendCapacity, Is.EqualTo(free), "no held send: nothing to flush");
            Assert.That(client.SendBinaryGameData(Message(0, 100)).Accepted, Is.True);
            Assert.That(client.FlushGameData().Accepted, Is.True);
            Assert.That(client.SendCapacity, Is.EqualTo(free - 2), "a held send: the flush queues");
            Assert.That(client.FlushGameData().Accepted, Is.True);
            Assert.That(client.SendCapacity, Is.EqualTo(free - 2), "flushed already");

            // Any other command flushes the held batch before it goes, so a flush after it has no work.
            Assert.That(client.SendBinaryGameData(Message(1, 100)).Accepted, Is.True);
            Assert.That(client.SendPlayerReady().Accepted, Is.True);
            Assert.That(client.FlushGameData().Accepted, Is.True);
            Assert.That(client.SendCapacity, Is.EqualTo(free - 4));

            // A send that flushes needs no flush after it either.
            Assert.That(client.SendBinaryGameDataAndFlush(Message(2, 100)).Accepted, Is.True);
            Assert.That(client.FlushGameData().Accepted, Is.True);
            Assert.That(client.SendCapacity, Is.EqualTo(free - 5));

            wire.SetResult(true);
            Assert.That(await transport.WaitSentBinaryAsync(3, deadline.Token), Is.True);
            Assert.That(await transport.WaitSentTextAsync(text + 2, deadline.Token), Is.True);
            await client.DisposeAsync();
            Assert.That(
                Decode(transport.SentBinary),
                Is.EqualTo(new[] { Message(0, 100), Message(1, 100), Message(2, 100) })
            );
        }

        [Test]
        public async Task TheAsyncFlushIsRefusedFirstWithoutALiveConnection()
        {
            SignalFishClient unconnected = new SignalFishClient(
                new FakeTransport(),
                new VirtualClock(),
                new SignalFishClientOptions().WithGameDataBatching(GameDataBatching.PerTick)
            );
            Assert.That(
                unconnected.FlushGameData().Refusal,
                Is.EqualTo(AdmissionError.NotConnected),
                "never connected, and nothing held"
            );
            await unconnected.DisposeAsync();

            (SignalFishClient client, FakeTransport transport) = await AsyncClientAsync(
                GameDataBatching.PerTick
            );

            // Stall the wire, so that the next commands wait in the queue.
            TaskCompletionSource<bool> wire = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            transport.HoldSendsUntil(wire);
            int text = transport.SentIsText.Count - transport.SentBinary.Count;
            Assert.That(client.SendPlayerReady().Accepted, Is.True);
            using CancellationTokenSource deadline = new CancellationTokenSource(
                TimeSpan.FromSeconds(60)
            );
            Assert.That(await transport.WaitSentTextAsync(text + 1, deadline.Token), Is.True);

            // A held send, then another command: on a live connection, a flush has no work.
            Assert.That(client.SendBinaryGameData(Message(0, 100)).Accepted, Is.True);
            Assert.That(client.SendPlayerReady().Accepted, Is.True);

            // The connection ends before the driver takes them: they are dropped, and a flush is refused.
            transport.FailHeldSends(4003);
            PollEvent next = await NextAsync(client);
            while (next.Kind != PollEventKind.Disconnected)
            {
                next = await NextAsync(client);
            }

            Assert.That(client.FlushGameData().Refusal, Is.EqualTo(AdmissionError.NotConnected));
            Assert.That(transport.SentBinary, Is.Empty);
            await client.DisposeAsync();
        }

        [Test]
        public async Task AGracefulDisposeSendsTheHeldBatchBeforeTheLeave()
        {
            (SignalFishClient client, FakeTransport transport) = await AsyncClientAsync(
                GameDataBatching.PerTick
            );
            List<byte[]> sent = new List<byte[]>();
            for (int i = 0; i < 3; i++)
            {
                sent.Add(Message(i, 100));
                Assert.That(client.SendBinaryGameData(sent[i]).Accepted, Is.True);
            }

            // In a room with a shutdown budget: the leave goes behind the held batch.
            int text = transport.SentIsText.Count - transport.SentBinary.Count;
            ValueTask dispose = client.DisposeAsync();
            using CancellationTokenSource deadline = new CancellationTokenSource(
                TimeSpan.FromSeconds(60)
            );
            Assert.That(await transport.WaitSentTextAsync(text + 1, deadline.Token), Is.True);
            IReadOnlyList<string> frames = transport.SentText;
            IReadOnlyList<bool> isText = transport.SentIsText;
            Assert.That(frames[^1], Is.EqualTo("{\"type\": \"LeaveRoom\"}"));
            Assert.That(isText[^2], Is.False, "the held batch goes just before the leave");
            Assert.That(transport.SentBinary, Has.Count.EqualTo(1));
            Assert.That(Header(transport.SentBinary[0]), Is.EqualTo("8438"));
            Assert.That(Decode(transport.SentBinary), Is.EqualTo(sent));

            EnqueueText(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v2-server-messages.jsonl", "RoomLeft")
            );
            await dispose;
        }

        [Test]
        public async Task ADisposeThatIsNotGracefulSendsNothingMore()
        {
            (SignalFishClient client, FakeTransport transport) = await AsyncClientAsync(
                GameDataBatching.PerTick,
                shutdownTimeoutMilliseconds: 0
            );

            // Stall the wire, so that the next commands wait in the queue.
            TaskCompletionSource<bool> wire = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            transport.HoldSendsUntil(wire);
            int text = transport.SentIsText.Count - transport.SentBinary.Count;
            Assert.That(client.SendPlayerReady().Accepted, Is.True);
            using CancellationTokenSource deadline = new CancellationTokenSource(
                TimeSpan.FromSeconds(60)
            );
            Assert.That(await transport.WaitSentTextAsync(text + 1, deadline.Token), Is.True);
            int frames = transport.SentIsText.Count;

            // A zero shutdown budget: the held send and the queued flush are dropped.
            Assert.That(client.SendBinaryGameData(Message(0, 100)).Accepted, Is.True);
            Assert.That(client.FlushGameData().Accepted, Is.True);
            await client.DisposeAsync();
            wire.TrySetResult(true);
            Assert.That(transport.SentIsText, Has.Count.EqualTo(frames));
            Assert.That(transport.SentBinary, Is.Empty);
        }

        [Test]
        public async Task TheAsyncClientTimesAWindowItself()
        {
            VirtualClock clock = new VirtualClock();
            (SignalFishClient client, FakeTransport transport) = await AsyncClientAsync(
                GameDataBatching.Window(TimeSpan.FromMilliseconds(20), 4096, 64),
                clock
            );
            Assert.That(client.SendBinaryGameData(Message(0, 100)).Accepted, Is.True);
            Assert.That(client.SendBinaryGameData(Message(1, 100)).Accepted, Is.True);

            /*
                The clock stays still until the driver took both sends from
                the queue. A send joins the batch before the driver checks
                the deadline, so the deadline cannot pass between them.
            */
            Stopwatch waited = Stopwatch.StartNew();
            while (
                client.SendCapacity < client.MaxSendCapacity && waited.ElapsedMilliseconds < 60_000
            )
            {
                await Task.Delay(1);
            }

            Assert.That(client.SendCapacity, Is.EqualTo(client.MaxSendCapacity));
            Assert.That(transport.SentBinary, Is.Empty, "the window holds both sends");

            /*
                The deadline passes once. A driver that parked after the
                advance waits on a zero delay, which only an advance ends,
                so later advances add no time: they only wake it.
            */
            clock.Advance(20);
            bool sent = false;
            while (!sent && waited.ElapsedMilliseconds < 60_000)
            {
                using CancellationTokenSource wait = new CancellationTokenSource(
                    TimeSpan.FromMilliseconds(50)
                );
                try
                {
                    sent = await transport.WaitSentBinaryAsync(1, wait.Token);
                }
                catch (OperationCanceledException)
                {
                    clock.Advance(0);
                }
            }

            Assert.That(sent, Is.True);
            Assert.That(transport.SentBinary, Has.Count.EqualTo(1));
            Assert.That(
                Decode(transport.SentBinary),
                Is.EqualTo(new[] { Message(0, 100), Message(1, 100) })
            );
            await client.DisposeAsync();
        }

        /*
            ------------------------------------------------------------------
            Helpers
            ------------------------------------------------------------------
        */

        private static async Task<(SignalFishPollingClient, FakeTransport)> PollingAsync(
            GameDataBatching batching,
            VirtualClock? clock = null,
            string? peerCodecs = "[0, 1]"
        )
        {
            FakeTransport transport = new FakeTransport();
            SignalFishPollingClient client = new SignalFishPollingClient(
                transport,
                clock ?? new VirtualClock(),
                new PollingClientOptions().WithGameDataBatching(batching)
            );
            await client.ConnectAsync(new Uri("ws://localhost:8080/v2/client"));
            Assert.That(client.SendAuthenticate(Handshake()).Accepted, Is.True);
            EnqueueText(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v2-server-messages.jsonl", "Authenticated")
            );
            EnqueueText(transport, ProtocolInfoWire());
            EnqueueText(transport, RoomJoinedWire(peerCodecs));
            List<PollEvent> events = new List<PollEvent>();
            for (int poll = 0; poll < 5; poll++)
            {
                client.Poll();
                Drain(client, events);
            }

            Assert.That(
                events[^1].Kind,
                Is.EqualTo(PollEventKind.RoomJoined),
                events[^1].Diagnostic
            );
            return (client, transport);
        }

        private static async Task<(SignalFishClient, FakeTransport)> AsyncClientAsync(
            GameDataBatching batching,
            VirtualClock? clock = null,
            int shutdownTimeoutMilliseconds =
                SignalFishClientOptions.DefaultShutdownTimeoutMilliseconds
        )
        {
            FakeTransport transport = new FakeTransport();
            SignalFishClient client = new SignalFishClient(
                transport,
                clock ?? new VirtualClock(),
                new SignalFishClientOptions(
                    shutdownTimeoutMilliseconds: shutdownTimeoutMilliseconds
                ).WithGameDataBatching(batching)
            );
            await client.ConnectAsync(new Uri("ws://localhost:8080/v2/client"));
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.TransportReady));
            Assert.That(client.SendAuthenticate(Handshake()).Accepted, Is.True);
            EnqueueText(
                transport,
                GoldenFixtures.ReadFirstLineOfType("v2-server-messages.jsonl", "Authenticated")
            );
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.Authenticated));
            EnqueueText(transport, ProtocolInfoWire());
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.ProtocolInfo));
            Assert.That(
                client
                    .SendJoinRoom(new JoinRoomMessage("test_game", "Alice", "ABC123", 4))
                    .Accepted,
                Is.True
            );
            EnqueueText(transport, RoomJoinedWire("[0, 1]"));
            Assert.That((await NextAsync(client)).Kind, Is.EqualTo(PollEventKind.RoomJoined));
            Assert.That(client.Snapshot.GameDataCodecs, Is.EqualTo(GameDataCodecSet.All));
            return (client, transport);
        }

        private static AuthenticateMessage Handshake()
        {
            return new AuthenticateMessage(
                appId: "batching",
                gameDataFormat: "message_pack",
                protocolVersion: 3,
                requestedCapabilities: CompactRequest
            );
        }

        private static string ProtocolInfoWire()
        {
            return "{\"type\": \"ProtocolInfo\", \"data\": {\"capabilities\": "
                + CodecCapabilities
                + ", \"game_data_formats\": [\"json\", \"message_pack\"], \"protocol_version\": 3, "
                + "\"min_protocol_version\": 2, \"max_protocol_version\": 3, "
                + "\"transports\": [\"websocket\"], \"game_data_codecs\": [0, 1]}}";
        }

        private static string PlayerJson(string id, uint index, string? codecs)
        {
            string json =
                "{\"id\": \""
                + id
                + "\", \"name\": \"p\", \"is_authority\": false, "
                + "\"is_ready\": false, \"epoch\": 1, \"seq\": 0, \"sender_index\": "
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

        private static string RoomJoinedWire(string? peerCodecs)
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
                + PlayerJson(Peer, 1, peerCodecs)
                + "], \"is_authority\": true, \"lobby_state\": \"waiting\", \"ready_players\": [], "
                + "\"relay_type\": \"matchbox\", \"current_spectators\": []}}";
        }

        private static void Drain(SignalFishPollingClient client, List<PollEvent> events)
        {
            foreach (PollEvent pollEvent in client.DrainEvents())
            {
                events.Add(pollEvent);
            }
        }

        private static void EnqueueText(FakeTransport transport, string wire)
        {
            transport.Enqueue(Encoding.UTF8.GetBytes(wire), isText: true);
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

        /// <summary>
        /// The messages of <paramref name="frames"/> (client frames, in
        /// order) as a receiver decodes them: each codec frame through one
        /// receiver's codec state, a batch as its messages.
        /// </summary>
        private static List<byte[]> Decode(IReadOnlyList<byte[]> frames)
        {
            using GameDataCodecs receiver = new GameDataCodecs();
            receiver.Negotiate(GameDataCodecSet.All);
            List<byte[]> decoded = new List<byte[]>();
            ulong seq = 1;
            foreach (byte[] wire in frames)
            {
                Assert.That(
                    CompactGameDataFrame.TryDecodeClient(
                        wire,
                        out CompactGameDataFrame frame,
                        out CompactFrameRefusal refusal
                    ),
                    Is.True,
                    refusal.ToString()
                );
                ulong frameSeq = seq++;
                if (!frame.HasCodec)
                {
                    decoded.Add(frame.Payload.ToArray());
                    continue;
                }

                List<ReadOnlyMemory<byte>> messages = new List<ReadOnlyMemory<byte>>();
                Assert.That(
                    receiver.Decode(
                        0,
                        frameSeq,
                        frame.Codec,
                        frame.Payload,
                        DecodeCap,
                        messages,
                        out CodecFailure failure,
                        out _
                    ),
                    Is.EqualTo(CodecDecodeOutcome.Messages),
                    failure.ToString()
                );
                foreach (ReadOnlyMemory<byte> message in messages)
                {
                    decoded.Add(message.ToArray());
                }
            }

            return decoded;
        }

        /// <summary>The class, key, and batch bit of a compact client frame.</summary>
        private static (GameDataClass, uint, bool) Kind(byte[] wire)
        {
            Assert.That(
                CompactGameDataFrame.TryDecodeClient(
                    wire,
                    out CompactGameDataFrame frame,
                    out CompactFrameRefusal refusal
                ),
                Is.True,
                refusal.ToString()
            );
            return (frame.Class, frame.Key, frame.HasCodec && frame.Codec.IsBatch);
        }

        private static string Header(byte[] wire)
        {
            return (wire[0] & 0x80) != 0
                ? Convert.ToHexString(wire, 0, 2)
                : Convert.ToHexString(wire, 0, 1);
        }

        /// <summary>A compressible message that names its index.</summary>
        private static byte[] Message(int index, int length)
        {
            byte[] pattern = Encoding.ASCII.GetBytes(
                "{\"tick\":"
                    + index.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + ",\"x\":0.5}"
            );
            byte[] payload = new byte[length];
            for (int i = 0; i < length; i++)
            {
                payload[i] = pattern[i % pattern.Length];
            }

            return payload;
        }

        /// <summary>A payload of <paramref name="length"/> bytes that zstd cannot shrink.</summary>
        private static byte[] Noise(int length, uint seed)
        {
            uint state = 0x2545_f491 ^ (seed * 0x9E37_79B9);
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
