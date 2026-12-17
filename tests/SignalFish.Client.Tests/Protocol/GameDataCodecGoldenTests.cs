namespace SignalFish.Client.Tests
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.IO;
    using System.Text.Json;
    using NUnit.Framework;
    using SignalFish.Client.Protocol;

    /// <summary>
    /// The game-data codec bodies (#174) against the shared decode goldens
    /// of the Rust codec crate, plus encoder round trips and the encoder
    /// settings the goldens cannot pin (encoder output is not stable
    /// across zstd builds, so the goldens never compare encoder bytes).
    /// </summary>
    /// <remarks>
    /// Provenance: <c>CodecVectors/codec_goldens.json</c> is a byte-for-byte
    /// copy of signal-fish-client-rust
    /// <c>crates/signal-fish-codec/tests/vectors/codec_goldens.json</c> at
    /// commit <c>bc33e0f385d9a813fc5e189a8f3c0debd5ea8ddc</c> (main), SHA-256
    /// <c>34bb2fec1cad71dbdc7f6d89ba53f8f8acf05282ebc943937b3c1ce2db71ffd6</c>.
    /// Its README there is the format; never edit the copy by hand.
    /// </remarks>
    [TestFixture]
    public sealed class GameDataCodecGoldenTests
    {
        private const string GoldenHash =
            "34bb2fec1cad71dbdc7f6d89ba53f8f8acf05282ebc943937b3c1ce2db71ffd6";

        private static readonly Lazy<JsonDocument> Goldens = new Lazy<JsonDocument>(() =>
            JsonDocument.Parse(File.ReadAllBytes(GoldenPath()))
        );

        [Test]
        public void TheVendoredGoldensMatchTheirProvenanceHash()
        {
            byte[] bytes = File.ReadAllBytes(GoldenPath());
            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            Assert.That(hash, Is.EqualTo(GoldenHash.ToUpperInvariant()));
            JsonElement root = Goldens.Value.RootElement;
            Assert.That(
                root.GetProperty("format").GetString(),
                Is.EqualTo("signal-fish-codec decode goldens")
            );
            Assert.That(root.GetProperty("version").GetInt32(), Is.EqualTo(1));
        }

        [Test]
        public void CodecIdsMatchTheGoldenTable()
        {
            foreach (
                JsonElement entry in Goldens
                    .Value.RootElement.GetProperty("codec_ids")
                    .EnumerateArray()
            )
            {
                int id = entry.GetProperty("id").GetInt32();
                bool known = GameDataCodecSet.TryFromId(id, out GameDataCodec codec);
                if (entry.TryGetProperty("name", out JsonElement name))
                {
                    Assert.That(known, Is.True, "id " + id);
                    Assert.That(GameDataCodecSet.NameOf(codec), Is.EqualTo(name.GetString()));
                    Assert.That(GameDataCodecSet.IdOf(codec), Is.EqualTo(id));
                }
                else
                {
                    Assert.That(known, Is.False, "id " + id);
                    Assert.That(
                        entry.GetProperty("error").GetString(),
                        Is.EqualTo("unsupported_codec_id")
                    );
                }
            }
        }

        [Test]
        public void EveryZstdVectorDecodesOrFailsWithItsKind()
        {
            int count = 0;
            using ZstdBodyDecoder decoder = new ZstdBodyDecoder();
            foreach (
                JsonElement vector in Goldens.Value.RootElement.GetProperty("zstd").EnumerateArray()
            )
            {
                string name = vector.GetProperty("name").GetString()!;
                byte[] body = Hex(vector.GetProperty("body").GetString()!);
                int maxLength = vector.GetProperty("max_len").GetInt32();
                bool decoded = decoder.TryDecode(
                    body,
                    maxLength,
                    out ReadOnlyMemory<byte> payload,
                    out CodecFailure failure
                );
                AssertOutcome(name, vector, decoded, payload, failure);
                count++;
            }

            Assert.That(count, Is.EqualTo(19));
        }

        [Test]
        public void EveryZstdStreamVectorDecodesStepByStep()
        {
            int steps = 0;
            foreach (
                JsonElement vector in Goldens
                    .Value.RootElement.GetProperty("zstd_stream")
                    .EnumerateArray()
            )
            {
                string name = vector.GetProperty("name").GetString()!;
                using ZstdStreamDecoder decoder = new ZstdStreamDecoder();
                int index = 0;
                foreach (JsonElement step in vector.GetProperty("steps").EnumerateArray())
                {
                    byte[] body = Hex(step.GetProperty("body").GetString()!);
                    bool decoded = decoder.TryDecode(
                        body,
                        step.GetProperty("reset").GetBoolean(),
                        step.GetProperty("max_len").GetInt32(),
                        out ReadOnlyMemory<byte> payload,
                        out CodecFailure failure
                    );
                    string label = name + " step " + index.ToString(CultureInfo.InvariantCulture);
                    AssertOutcome(label, step, decoded, payload, failure);
                    Assert.That(decoder.HasStream, Is.EqualTo(decoded), label + " stream");
                    if (step.TryGetProperty("messages", out JsonElement messages))
                    {
                        AssertBatch(label, payload, messages);
                    }

                    index++;
                    steps++;
                }
            }

            Assert.That(steps, Is.GreaterThanOrEqualTo(30));
        }

        [Test]
        public void EveryBatchVectorSplitsOrFailsWithItsKind()
        {
            foreach (
                JsonElement vector in Goldens
                    .Value.RootElement.GetProperty("batch")
                    .EnumerateArray()
            )
            {
                string name = vector.GetProperty("name").GetString()!;
                byte[] body = Hex(vector.GetProperty("body").GetString()!);
                int maxMessages = vector.TryGetProperty("max_messages", out JsonElement max)
                    ? max.GetInt32()
                    : GameDataBatch.MaxMessages;
                List<ReadOnlyMemory<byte>> split = new List<ReadOnlyMemory<byte>>();
                bool decoded = GameDataBatch.TrySplit(
                    body,
                    maxMessages,
                    split,
                    out CodecFailure failure
                );
                if (vector.TryGetProperty("error", out JsonElement error))
                {
                    Assert.That(decoded, Is.False, name);
                    Assert.That(failure.Token, Is.EqualTo(error.GetString()), name);
                    Assert.That(split, Is.Empty, name);
                    continue;
                }

                Assert.That(decoded, Is.True, name + ": " + failure);
                AssertMessages(name, split, vector.GetProperty("messages"));
            }
        }

        [Test]
        public void ABatchAboveTheMessageLimitIsRefused()
        {
            byte[] body = new byte[GameDataBatch.MaxMessages + 1];
            List<ReadOnlyMemory<byte>> split = new List<ReadOnlyMemory<byte>>();
            Assert.That(
                GameDataBatch.TrySplit(
                    body,
                    GameDataBatch.MaxMessages,
                    split,
                    out CodecFailure failure
                ),
                Is.False
            );
            Assert.That(failure.Kind, Is.EqualTo(CodecErrorKind.TooManyMessages));
            Assert.That(failure.ToString(), Is.EqualTo("batch has more than 4096 messages"));
            Assert.That(
                GameDataBatch.TrySplit(body.AsMemory(1), GameDataBatch.MaxMessages, split, out _),
                Is.True
            );
            Assert.That(split, Has.Count.EqualTo(GameDataBatch.MaxMessages));
        }

        [Test]
        public void ZstdBodiesRoundTripWithoutContentSizeAndWithABoundedWindow()
        {
            using ZstdBodyEncoder encoder = new ZstdBodyEncoder();
            using ZstdBodyDecoder decoder = new ZstdBodyDecoder();
            foreach (int length in new[] { 0, 1, 7, 300, 65_536 })
            {
                byte[] payload = Pattern(length, 251);
                Assert.That(
                    encoder.TryEncode(payload, out byte[] body, out CodecFailure failure),
                    Is.True
                );
                Assert.That(
                    CodecVarint.TryRead(body, out uint prefix, out int prefixLength, out _),
                    Is.True
                );
                Assert.That(prefix, Is.EqualTo((uint)length));
                ReadOnlySpan<byte> frame = body.AsSpan(prefixLength);
                Assert.That(ZstdFrameWalker.StartsWithMagic(frame), Is.True);
                Assert.That(
                    frame[4] & 0xe4,
                    Is.Zero,
                    "no content size, no single segment, no checksum"
                );
                Assert.That(
                    decoder.TryDecode(body, length, out ReadOnlyMemory<byte> decoded, out failure),
                    Is.True,
                    failure.ToString()
                );
                Assert.That(decoded.ToArray(), Is.EqualTo(payload));
            }

            Assert.That(encoder.TryEncode(new byte[100], out byte[] small, out _), Is.True);
            Assert.That(
                WindowLog(small.AsSpan(1)),
                Is.EqualTo(10),
                "the window shrinks to the payload"
            );
            byte[] large = Pattern(3_000_000, 97);
            Assert.That(encoder.TryEncode(large, out byte[] largeBody, out _), Is.True);
            Assert.That(CodecVarint.TryRead(largeBody, out _, out int largePrefix, out _), Is.True);
            Assert.That(WindowLog(largeBody.AsSpan(largePrefix)), Is.LessThanOrEqualTo(20));
            Assert.That(
                decoder.TryDecode(largeBody, large.Length, out ReadOnlyMemory<byte> round, out _),
                Is.True
            );
            Assert.That(round.ToArray(), Is.EqualTo(large));
        }

        [Test]
        public void StreamBodiesDecodeFromEachResetAndShrinkLaterPayloads()
        {
            List<byte[]> payloads = StreamPayloads();
            using ZstdStreamEncoder encoder = new ZstdStreamEncoder();
            Assert.That(encoder.HasStream, Is.False);
            Assert.That(
                encoder.TryEncode(new byte[] { 1 }, reset: false, out _, out CodecFailure noStream),
                Is.False
            );
            Assert.That(noStream.Kind, Is.EqualTo(CodecErrorKind.NoStream));
            int[] resets = { 0, 25 };
            List<byte[]> bodies = new List<byte[]>();
            for (int index = 0; index < payloads.Count; index++)
            {
                bool reset = Array.IndexOf(resets, index) >= 0;
                Assert.That(
                    encoder.TryEncode(payloads[index], reset, out byte[] body, out _),
                    Is.True
                );
                bodies.Add(body);
            }

            Assert.That(ZstdFrameWalker.StartsWithMagic(bodies[0]), Is.True);
            Assert.That(ZstdFrameWalker.StartsWithMagic(bodies[25]), Is.True);
            Assert.That(ZstdFrameWalker.StartsWithMagic(bodies[1]), Is.False);
            Assert.That(bodies[0][4], Is.Zero, "no content size, no checksum, no dictionary");
            Assert.That(bodies[0][5] >> 3, Is.EqualTo(7), "a 128 KiB window");
            using ZstdBodyEncoder stateless = new ZstdBodyEncoder();
            Assert.That(stateless.TryEncode(payloads[1], out byte[] alone, out _), Is.True);
            Assert.That(bodies[1].Length, Is.LessThan(alone.Length), "the stream remembers");

            using ZstdStreamDecoder fromStart = new ZstdStreamDecoder();
            for (int index = 0; index < payloads.Count; index++)
            {
                bool reset = Array.IndexOf(resets, index) >= 0;
                Assert.That(
                    fromStart.TryDecode(
                        bodies[index],
                        reset,
                        4096,
                        out ReadOnlyMemory<byte> payload,
                        out CodecFailure failure
                    ),
                    Is.True,
                    index + ": " + failure
                );
                Assert.That(payload.ToArray(), Is.EqualTo(payloads[index]), "frame " + index);
            }

            using ZstdStreamDecoder late = new ZstdStreamDecoder();
            Assert.That(
                late.TryDecode(bodies[3], false, 4096, out _, out CodecFailure lateFailure),
                Is.False
            );
            Assert.That(lateFailure.Kind, Is.EqualTo(CodecErrorKind.NoStream));
            for (int index = 25; index < payloads.Count; index++)
            {
                Assert.That(
                    late.TryDecode(
                        bodies[index],
                        index == 25,
                        4096,
                        out ReadOnlyMemory<byte> payload,
                        out _
                    ),
                    Is.True
                );
                Assert.That(payload.ToArray(), Is.EqualTo(payloads[index]));
            }
        }

        [Test]
        public void AStreamBodyCutOffABlockBoundaryIsRefused()
        {
            byte[] payload = new byte[300_000];
            for (int index = 0; index < payload.Length; index++)
            {
                payload[index] = (byte)((index * 7) % 251);
            }

            using ZstdStreamEncoder encoder = new ZstdStreamEncoder();
            Assert.That(encoder.TryEncode(payload, reset: true, out byte[] body, out _), Is.True);
            Assert.That(body[4], Is.Zero);
            List<int> boundaries = new List<int> { 6 };
            int at = 6;
            while (at < body.Length)
            {
                int header = body[at] | (body[at + 1] << 8) | (body[at + 2] << 16);
                int size = header >> 3;
                int content = ((header >> 1) & 3) == 1 ? 1 : size;
                at += 3 + content;
                boundaries.Add(at);
            }

            Assert.That(at, Is.EqualTo(body.Length));
            Assert.That(boundaries, Has.Count.GreaterThan(3), "the body holds several blocks");
            for (int cut = 1; cut < body.Length; cut += cut < 64 ? 1 : 97)
            {
                using ZstdStreamDecoder decoder = new ZstdStreamDecoder();
                bool decoded = decoder.TryDecode(
                    body.AsSpan(0, cut),
                    true,
                    payload.Length,
                    out ReadOnlyMemory<byte> prefix,
                    out CodecFailure failure
                );
                if (boundaries.Contains(cut))
                {
                    Assert.That(decoded, Is.True, "cut " + cut);
                    Assert.That(
                        payload.AsSpan(0, prefix.Length).SequenceEqual(prefix.Span),
                        Is.True
                    );
                    Assert.That(decoder.HasStream, Is.True, "cut " + cut);
                }
                else
                {
                    Assert.That(decoded, Is.False, "cut " + cut);
                    Assert.That(
                        failure.Kind,
                        Is.EqualTo(CodecErrorKind.TruncatedBody),
                        "cut " + cut
                    );
                    Assert.That(decoder.HasStream, Is.False, "cut " + cut);
                }
            }

            foreach (int boundary in boundaries)
            {
                using ZstdStreamDecoder decoder = new ZstdStreamDecoder();
                Assert.That(
                    decoder.TryDecode(
                        body.AsSpan(0, boundary),
                        true,
                        payload.Length,
                        out _,
                        out CodecFailure failure
                    ),
                    Is.True,
                    "boundary " + boundary + ": " + failure
                );
            }

            using ZstdStreamDecoder whole = new ZstdStreamDecoder();
            Assert.That(
                whole.TryDecode(body, true, payload.Length, out ReadOnlyMemory<byte> all, out _),
                Is.True
            );
            Assert.That(all.ToArray(), Is.EqualTo(payload));
        }

        [Test]
        public void TheStreamEncoderRoundTripsTheGoldenPayloads()
        {
            /*
                The goldens README: an SDK tests its encoder by round trip,
                never by comparing its encoder output with the golden
                bodies (another zstd build may encode the same payload to
                other bytes). The byte match is a diagnostic only: it shows
                how far the managed port matches the Rust crate's encoder,
                and it never fails the suite.
            */
            int compared = 0;
            int identical = 0;
            foreach (
                JsonElement vector in Goldens
                    .Value.RootElement.GetProperty("zstd_stream")
                    .EnumerateArray()
            )
            {
                if (!IsEncoderStream(vector))
                {
                    continue;
                }

                using ZstdStreamEncoder encoder = new ZstdStreamEncoder();
                using ZstdStreamDecoder decoder = new ZstdStreamDecoder();
                foreach (JsonElement step in vector.GetProperty("steps").EnumerateArray())
                {
                    byte[] payload = Hex(step.GetProperty("payload").GetString()!);
                    bool reset = step.GetProperty("reset").GetBoolean();
                    Assert.That(encoder.TryEncode(payload, reset, out byte[] body, out _), Is.True);
                    Assert.That(
                        decoder.TryDecode(
                            body,
                            reset,
                            payload.Length,
                            out ReadOnlyMemory<byte> decoded,
                            out CodecFailure failure
                        ),
                        Is.True,
                        failure.ToString()
                    );
                    Assert.That(decoded.ToArray(), Is.EqualTo(payload));
                    compared++;
                    identical += SameHex(body, step.GetProperty("body")) ? 1 : 0;
                }
            }

            Assert.That(compared, Is.EqualTo(8));
            TestContext.Out.WriteLine(
                "stream encoder: "
                    + identical.ToString(CultureInfo.InvariantCulture)
                    + " of "
                    + compared.ToString(CultureInfo.InvariantCulture)
                    + " bodies byte-identical to the goldens (a diagnostic, not a contract)"
            );
        }

        [Test]
        public void TheZstdEncoderRoundTripsTheGoldenPayloads()
        {
            /*
                The same round trip for the stateless encoder, over every
                vector whose body this crate's encoder made (a payload, no
                refusal, and the prefix the encoder writes). The byte match
                is a diagnostic only, as above.
            */
            int compared = 0;
            int identical = 0;
            using ZstdBodyEncoder encoder = new ZstdBodyEncoder();
            using ZstdBodyDecoder decoder = new ZstdBodyDecoder();
            foreach (
                JsonElement vector in Goldens.Value.RootElement.GetProperty("zstd").EnumerateArray()
            )
            {
                if (!vector.TryGetProperty("payload", out JsonElement payloadHex))
                {
                    continue;
                }

                string name = vector.GetProperty("name").GetString()!;
                if (name.Contains("golden", StringComparison.Ordinal))
                {
                    continue;
                }

                byte[] payload = Hex(payloadHex.GetString()!);
                Assert.That(encoder.TryEncode(payload, out byte[] body, out _), Is.True, name);
                Assert.That(
                    decoder.TryDecode(
                        body,
                        payload.Length,
                        out ReadOnlyMemory<byte> decoded,
                        out CodecFailure failure
                    ),
                    Is.True,
                    name + ": " + failure
                );
                Assert.That(decoded.ToArray(), Is.EqualTo(payload), name);
                compared++;
                identical += SameHex(body, vector.GetProperty("body")) ? 1 : 0;
            }

            Assert.That(compared, Is.GreaterThanOrEqualTo(4));
            TestContext.Out.WriteLine(
                "zstd encoder: "
                    + identical.ToString(CultureInfo.InvariantCulture)
                    + " of "
                    + compared.ToString(CultureInfo.InvariantCulture)
                    + " bodies byte-identical to the goldens (a diagnostic, not a contract)"
            );
        }

        private static bool SameHex(byte[] body, JsonElement goldenHex)
        {
            return Convert
                .ToHexString(body)
                .Equals(goldenHex.GetString(), StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsEncoderStream(JsonElement vector)
        {
            foreach (JsonElement step in vector.GetProperty("steps").EnumerateArray())
            {
                if (!step.TryGetProperty("payload", out _))
                {
                    return false;
                }

                if (step.GetProperty("body").GetString()!.Length == 0)
                {
                    return false;
                }
            }

            string name = vector.GetProperty("name").GetString()!;
            return !name.Contains("window", StringComparison.Ordinal)
                && !name.Contains("server", StringComparison.Ordinal);
        }

        private static void AssertOutcome(
            string label,
            JsonElement vector,
            bool decoded,
            ReadOnlyMemory<byte> payload,
            CodecFailure failure
        )
        {
            if (vector.TryGetProperty("error", out JsonElement error))
            {
                Assert.That(decoded, Is.False, label);
                Assert.That(failure.Token, Is.EqualTo(error.GetString()), label + ": " + failure);
                return;
            }

            Assert.That(decoded, Is.True, label + ": " + failure);
            Assert.That(
                Convert.ToHexString(payload.Span),
                Is.EqualTo(vector.GetProperty("payload").GetString()!.ToUpperInvariant()),
                label
            );
        }

        private static void AssertBatch(
            string label,
            ReadOnlyMemory<byte> payload,
            JsonElement messages
        )
        {
            List<ReadOnlyMemory<byte>> split = new List<ReadOnlyMemory<byte>>();
            Assert.That(
                GameDataBatch.TrySplit(
                    payload,
                    GameDataBatch.MaxMessages,
                    split,
                    out CodecFailure failure
                ),
                Is.True,
                label + ": " + failure
            );
            AssertMessages(label, split, messages);
        }

        private static void AssertMessages(
            string label,
            List<ReadOnlyMemory<byte>> split,
            JsonElement messages
        )
        {
            List<string> expected = new List<string>();
            foreach (JsonElement message in messages.EnumerateArray())
            {
                expected.Add(message.GetString()!.ToUpperInvariant());
            }

            List<string> actual = split.ConvertAll(message => Convert.ToHexString(message.Span));
            Assert.That(actual, Is.EqualTo(expected), label);
        }

        private static int WindowLog(ReadOnlySpan<byte> frame)
        {
            Assert.That(frame[4] & 0x20, Is.Zero, "a frame without content size has a window");
            return (frame[5] >> 3) + 10;
        }

        private static byte[] Pattern(int length, int modulus)
        {
            byte[] payload = new byte[length];
            for (int index = 0; index < length; index++)
            {
                payload[index] = (byte)(index % modulus);
            }

            return payload;
        }

        private static List<byte[]> StreamPayloads()
        {
            List<byte[]> payloads = new List<byte[]>();
            for (int index = 0; index < 40; index++)
            {
                byte[] head = System.Text.Encoding.ASCII.GetBytes(
                    "{\"tick\":0,\"ents\":[{\"id\":1,\"x\":12.5},{\"id\":2,\"x\":-3.0}]}"
                );
                head[8] = (byte)('0' + (index % 10));
                byte[] payload = new byte[head.Length + (index * 50)];
                head.CopyTo(payload, 0);
                payload.AsSpan(head.Length).Fill((byte)index);
                payloads.Add(payload);
            }

            return payloads;
        }

        private static byte[] Hex(string hex)
        {
            return Convert.FromHexString(hex);
        }

        private static string GoldenPath()
        {
            return Path.Combine(AppContext.BaseDirectory, "CodecVectors", "codec_goldens.json");
        }
    }
}
