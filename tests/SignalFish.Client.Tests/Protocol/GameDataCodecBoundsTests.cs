namespace SignalFish.Client.Tests
{
    using System;
    using NUnit.Framework;
    using SignalFish.Client.Protocol;

    /// <summary>
    /// The size bounds of the game-data codec bodies (#174): a length
    /// prefix or an output growth near the largest array fails as a codec
    /// failure, never as an exception, and a claimed length allocates only
    /// for what the frame can decode to.
    /// </summary>
    [TestFixture]
    public sealed class GameDataCodecBoundsTests
    {
        /// <summary>The u32 varint of <c>int.MaxValue</c>: <c>ff ff ff ff 07</c>.</summary>
        private static readonly byte[] MaxIntVarint = { 0xff, 0xff, 0xff, 0xff, 0x07 };

        [Test]
        public void ACraftedLengthPrefixFailsAsAMismatchAndNeverThrows()
        {
            byte[] body = WithPrefix(MaxIntVarint, EmptyFrame());
            using ZstdBodyDecoder decoder = new ZstdBodyDecoder();
            bool decoded = false;
            CodecFailure failure = default;
            Assert.That(
                () => decoded = decoder.TryDecode(body, int.MaxValue, out _, out failure),
                Throws.Nothing
            );
            Assert.That(decoded, Is.False);
            Assert.That(failure.Kind, Is.EqualTo(CodecErrorKind.LengthMismatch));

            // Under any lower cap the same prefix is above the limit.
            Assert.That(decoder.TryDecode(body, 1 << 20, out _, out failure), Is.False);
            Assert.That(failure.Kind, Is.EqualTo(CodecErrorKind.LengthAboveLimit));
        }

        [Test]
        public void AClaimedLengthAllocatesOnlyForWhatTheFrameCanDecodeTo()
        {
            const int Claimed = 8 * 1024 * 1024;
            byte[] prefix = new byte[CodecVarint.MaxLength];
            int prefixLength = CodecVarint.Write(prefix, Claimed);
            byte[] body = WithPrefix(prefix.AsSpan(0, prefixLength).ToArray(), EmptyFrame());
            using ZstdBodyDecoder decoder = new ZstdBodyDecoder();
            Assert.That(decoder.TryDecode(body, Claimed, out _, out _), Is.False);

            long before = GC.GetAllocatedBytesForCurrentThread();
            Assert.That(
                decoder.TryDecode(body, Claimed, out _, out CodecFailure failure),
                Is.False
            );
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.That(failure.Kind, Is.EqualTo(CodecErrorKind.LengthMismatch));
            Assert.That(allocated, Is.LessThan(64 * 1024), "no 8 MiB buffer for an empty frame");
        }

        [Test]
        public void TheFrameWalkerBoundsTheOutputOfEachBlock()
        {
            // An empty raw last block decodes to nothing.
            Assert.That(
                ZstdFrameWalker.TryFindFrameLength(EmptyFrame(), out _, out long empty, out _),
                Is.True
            );
            Assert.That(empty, Is.Zero);

            // A real frame decodes to no more than its bound.
            using ZstdBodyEncoder encoder = new ZstdBodyEncoder();
            byte[] payload = new byte[300_000];
            payload.AsSpan().Fill(0x41);
            Assert.That(encoder.TryEncode(payload, out byte[] body, out _), Is.True);
            Assert.That(CodecVarint.TryRead(body, out _, out int prefix, out _), Is.True);
            Assert.That(
                ZstdFrameWalker.TryFindFrameLength(
                    body.AsSpan(prefix),
                    out int length,
                    out long bound,
                    out _
                ),
                Is.True
            );
            Assert.That(length, Is.EqualTo(body.Length - prefix));
            Assert.That(bound, Is.GreaterThanOrEqualTo(payload.Length));
        }

        [Test]
        public void TheStreamOutputGrowsWithinTheLargestArray()
        {
            Assert.That(ZstdStreamDecoder.OutputLimit(100), Is.EqualTo(101));
            long limit = ZstdStreamDecoder.OutputLimit(int.MaxValue);
            Assert.That(limit, Is.EqualTo(ZstdBodyDecoder.MaxOutputLength));

            Assert.That(ZstdStreamDecoder.TryGrowLength(1 << 30, limit, out int next), Is.True);
            Assert.That(next, Is.EqualTo(ZstdBodyDecoder.MaxOutputLength));
            Assert.That(
                ZstdStreamDecoder.TryGrowLength(ZstdBodyDecoder.MaxOutputLength, limit, out _),
                Is.False,
                "at the limit the output cannot grow"
            );

            // Each growth makes progress up to the limit.
            int length = 0;
            int steps = 0;
            while (ZstdStreamDecoder.TryGrowLength(length, limit, out next))
            {
                Assert.That(next, Is.GreaterThan(length));
                length = next;
                steps++;
            }

            Assert.That(length, Is.EqualTo(ZstdBodyDecoder.MaxOutputLength));
            Assert.That(steps, Is.LessThan(40));
        }

        /// <summary>An empty zstd frame: header, then one empty raw last block.</summary>
        private static byte[] EmptyFrame()
        {
            return new byte[] { 0x28, 0xb5, 0x2f, 0xfd, 0x00, 0x48, 0x01, 0x00, 0x00 };
        }

        private static byte[] WithPrefix(byte[] prefix, byte[] frame)
        {
            byte[] body = new byte[prefix.Length + frame.Length];
            prefix.CopyTo(body, 0);
            frame.CopyTo(body, prefix.Length);
            return body;
        }
    }
}
