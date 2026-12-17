namespace SignalFish.Client.FuzzTests
{
    using System;
    using System.Buffers;
    using System.IO;
    using SharpFuzz;
    using SignalFish.Client.Protocol;

    /// <summary>
    /// Coverage-guided codec fuzz host (PLAN M1.5). Select a target with the
    /// SIGNALFISH_FUZZ_TARGET environment variable: "reader" (envelope decode
    /// totality), "writer" (encode validity + roundtrip identity),
    /// "msgpack-frame" (binary game-data decode over both protocol shapes),
    /// or "compact-frame" (compact game-data decode in both directions).
    /// Under the libfuzzer-dotnet driver each target loops forever; standalone
    /// (no driver) the first argument is executed once, which keeps local
    /// red-green checks bounded.
    /// </summary>
    internal static class Program
    {
        private delegate bool PayloadTryDecode<T>(ReadOnlyMemory<byte> data, out T message);

        /// <summary>
        /// Deterministic consumption of fuzz input: every choice comes from
        /// the next unconsumed byte, and exhausted input stays deterministic
        /// so standalone replays of a crashing artifact reproduce exactly.
        /// </summary>
        private ref struct FuzzCursor
        {
            private ReadOnlySpan<byte> _input;
            private int _position;

            public FuzzCursor(ReadOnlySpan<byte> input)
            {
                _input = input;
                _position = 0;
            }

            public uint Byte()
            {
                uint value =
                    _position < _input.Length ? _input[_position] : (byte)((13 * _position) + 7);
                _position++;
                return value;
            }

            public uint? OptionalUint() => (Byte() & 3u) == 0 ? Byte() : null;

            public bool? OptionalBool()
            {
                uint pick = Byte();
                return (pick & 3u) == 0 ? (pick & 4u) != 0 : null;
            }

            /// <summary>A required string: 0-48 chars over U+0000-U+00FF.</summary>
            public string String() => String(Byte() % 49u);

            /// <summary>
            /// A string or null (null ~25% of the time). Chars map 1:1 from
            /// input bytes so escapes, control characters, and two-byte UTF-8
            /// sequences all appear on the wire.
            /// </summary>
            public string? OptionalString()
            {
                uint pick = Byte();
                return (pick & 3u) == 0 ? null : String((pick >> 2) % 49u);
            }

            /// <summary>A list of 0-3 strings, or null ~25% of the time.</summary>
            public string[]? OptionalStringList()
            {
                uint pick = Byte();
                if ((pick & 3u) == 0)
                {
                    return null;
                }

                uint count = (pick >> 2) % 4u;
                string[] items = new string[count];
                for (uint i = 0; i < count; i++)
                {
                    items[i] = String();
                }

                return items;
            }

            public ReadOnlyMemory<byte> RawSlice()
            {
                uint length = Byte() % 96u;
                byte[] bytes = new byte[length];
                for (uint i = 0; i < length; i++)
                {
                    bytes[i] = (byte)Byte();
                }

                return bytes;
            }

            public ReadOnlyMemory<byte> JsonSeed()
            {
                return (Byte() % 5u) switch
                {
                    0 => new byte[] { 123, 34, 110, 34, 58, 49, 125 }, // {"n":1}
                    1 => new byte[] { 91, 49, 44, 50, 93 }, // [1,2]
                    2 => new byte[] { 34, 115, 116, 114, 34 }, // "str"
                    3 => new byte[] { 116, 114, 117, 101 }, // true
                    _ => new byte[] { 110, 117, 108, 108 }, // null
                };
            }

            private string String(uint length)
            {
                char[] chars = new char[length];
                for (uint i = 0; i < length; i++)
                {
                    chars[i] = (char)Byte();
                }

                return new string(chars);
            }
        }

        /// <summary>
        /// The invariant breach reported when the writer refuses a payload
        /// that is valid JSON by construction (a seed); shared by the
        /// construction and encode refusal points.
        /// </summary>
        private const string SeedRefusedMessage = "Writer refused a valid JSON seed payload.";

        /// <summary>The decoded-size cap the codec-body checks run under (small, so the cap path is reachable).</summary>
        private const int CodecBodyCap = 64 * 1024;

        /// <summary>The payload of <see cref="StreamPrimer"/>.</summary>
        private static readonly byte[] StreamPrimerPayload = System.Text.Encoding.ASCII.GetBytes(
            "{\"tick\":1,\"x\":0.5,\"y\":-3.0,\"tick\":1,\"x\":0.5,\"y\":-3.0}"
        );

        /// <summary>A valid <c>zstd_stream</c> reset body: a fuzzed continuation runs after it.</summary>
        private static readonly byte[] StreamPrimer = EncodeStreamPrimer();

        private static int Main(string[] args)
        {
            if (args.Length == 0 && !RunningUnderLibFuzzer())
            {
                Console.Error.WriteLine(
                    "Usage: SIGNALFISH_FUZZ_TARGET=reader|writer|msgpack-frame|compact-frame dotnet SignalFish.Client.FuzzTests.dll [input-file]"
                );
                return 2;
            }

            switch (Environment.GetEnvironmentVariable("SIGNALFISH_FUZZ_TARGET"))
            {
                case "reader":
                    Fuzzer.LibFuzzer.Run(WithCrashDump(FuzzReader));
                    return 0;
                case "writer":
                    Fuzzer.LibFuzzer.Run(WithCrashDump(FuzzWriter));
                    return 0;
                case "msgpack-frame":
                    Fuzzer.LibFuzzer.Run(WithCrashDump(FuzzMsgPackFrame));
                    return 0;
                case "compact-frame":
                    Fuzzer.LibFuzzer.Run(WithCrashDump(FuzzCompactFrame));
                    return 0;
                default:
                    Console.Error.WriteLine(
                        "Set SIGNALFISH_FUZZ_TARGET to 'reader', 'writer', 'msgpack-frame', or 'compact-frame'."
                    );
                    return 2;
            }
        }

        /// <summary>SharpFuzz's driver mode announces itself via env vars.</summary>
        private static bool RunningUnderLibFuzzer()
        {
            foreach (object? key in Environment.GetEnvironmentVariables().Keys)
            {
                if (key is string name && name.StartsWith("__LIBFUZZER", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Persists a crashing input before it propagates to the driver: the
        /// libfuzzer-dotnet parent exits on a dead child without writing the
        /// crash artifact itself. Best-effort: a dump failure must not mask
        /// the original exception.
        /// </summary>
        private static ReadOnlySpanAction WithCrashDump(ReadOnlySpanAction target)
        {
            return input =>
            {
                try
                {
                    target(input);
                }
                catch (Exception)
                {
                    try
                    {
                        string dir = Environment.GetEnvironmentVariable("SIGNALFISH_FUZZ_CRASH_DIR")
                            ?? Directory.GetCurrentDirectory();
                        Directory.CreateDirectory(dir);
                        string path = Path.Combine(
                            dir,
                            "crash-"
                                + Convert.ToHexString(
                                    System.Security.Cryptography.SHA256.HashData(input.ToArray())
                                )[..16]
                                + ".bin"
                        );
                        File.WriteAllBytes(path, input.ToArray());
                        Console.Error.WriteLine($"Crashing input saved to {path}");
                    }
                    catch (Exception dumpFailure)
                    {
                        Console.Error.WriteLine($"Crash dump failed: {dumpFailure.Message}");
                    }

                    throw;
                }
            };
        }

        /// <summary>
        /// The decoder is total: arbitrary bytes never throw, failures are
        /// bounded and carry an in-range byte offset, and event routing stays
        /// coherent (Message events name a real kind; UnknownMessage events
        /// carry their type text).
        /// </summary>
        private static void FuzzReader(ReadOnlySpan<byte> input)
        {
            byte[] frame = input.ToArray();
            EnvelopeEvent decoded = EnvelopeReader.Decode(frame);

            if (decoded.Kind == EnvelopeEventKind.DecodeFailed)
            {
                if (decoded.Error == default(DecodeError))
                {
                    throw new InvalidOperationException(
                        "DecodeFailed event without a decode error."
                    );
                }

                if (decoded.ErrorOffset < 0 || decoded.ErrorOffset > frame.Length)
                {
                    throw new InvalidOperationException(
                        $"DecodeFailed offset {decoded.ErrorOffset} outside [0, {frame.Length}]."
                    );
                }

                return;
            }

            if (decoded.Error != default(DecodeError))
            {
                throw new InvalidOperationException("Non-failed event carries a decode error.");
            }

            if (
                decoded.Kind == EnvelopeEventKind.Message
                && decoded.Message == default(MessageKind)
            )
            {
                throw new InvalidOperationException(
                    "Message event routed to default(MessageKind)."
                );
            }

            if (decoded.Kind == EnvelopeEventKind.Message && decoded.TypeText is not null)
            {
                throw new InvalidOperationException("Message event carries a type text.");
            }

            if (
                decoded.Kind == EnvelopeEventKind.UnknownMessage
                && string.IsNullOrEmpty(decoded.TypeText)
            )
            {
                throw new InvalidOperationException("UnknownMessage event lost its type text.");
            }
        }

        /// <summary>
        /// The v3 binary game-data decoder is total over both protocol
        /// shapes: arbitrary bytes never throw, failures carry a structured
        /// reason at an in-range offset, and the strict member-count gate
        /// (five on v3, three on v2) lets at most one mode accept a frame.
        /// A success pins a consistent field set: a real encoding token
        /// and, on v3, the non-zero server stamps.
        /// </summary>
        private static void FuzzMsgPackFrame(ReadOnlySpan<byte> input)
        {
            byte[] frame = input.ToArray();

            bool v3 = BinaryGameDataFrame.TryDecode(
                frame,
                protocolV3: true,
                out BinaryGameDataFrame decodedV3,
                out DecodeError errorV3,
                out int offsetV3
            );
            bool v2 = BinaryGameDataFrame.TryDecode(
                frame,
                protocolV3: false,
                out BinaryGameDataFrame decodedV2,
                out DecodeError errorV2,
                out int offsetV2
            );

            AssertBoundedFailure("v3", frame.Length, v3, errorV3, offsetV3);
            AssertBoundedFailure("v2", frame.Length, v2, errorV2, offsetV2);

            if (v3 && v2)
            {
                throw new InvalidOperationException("Both protocol modes accepted one frame.");
            }

            if (v3)
            {
                AssertConsistent("v3", decodedV3, expectStamps: true);
            }

            if (v2)
            {
                AssertConsistent("v2", decodedV2, expectStamps: false);
            }
        }

        /// <summary>
        /// The compact game-data decoder (#173) is total in both
        /// directions: arbitrary bytes never throw, a refusal carries a
        /// reason and an in-range offset that maps to a public decode
        /// error, and every accepted frame has one wire form (its
        /// encoding is the input itself), so no two inputs decode to the
        /// same frame. A frame with a codec section (#174) also runs its
        /// body through the codec decoders: they never throw, a success
        /// stays within the cap, and a failure names its kind.
        /// </summary>
        private static void FuzzCompactFrame(ReadOnlySpan<byte> input)
        {
            byte[] frame = input.ToArray();

            bool server = CompactGameDataFrame.TryDecodeServer(
                frame,
                out CompactGameDataFrame serverFrame,
                out CompactFrameRefusal serverRefusal
            );
            bool client = CompactGameDataFrame.TryDecodeClient(
                frame,
                out CompactGameDataFrame clientFrame,
                out CompactFrameRefusal clientRefusal
            );
            AssertBoundedRefusal("server", frame.Length, server, serverRefusal);
            AssertBoundedRefusal("client", frame.Length, client, clientRefusal);

            if (server)
            {
                ArrayBufferWriter<byte> output = new ArrayBufferWriter<byte>(frame.Length);
                if (
                    !serverFrame.TryEncodeServer(output, out _)
                    || !output.WrittenSpan.SequenceEqual(frame)
                    || serverFrame.ServerLength != frame.Length
                )
                {
                    throw new InvalidOperationException(
                        "server: an accepted frame does not re-encode to its input."
                    );
                }

                if (serverFrame.HasCodec)
                {
                    FuzzCodecBody(serverFrame.Codec, serverFrame.Payload);
                }
            }

            if (client)
            {
                ArrayBufferWriter<byte> output = new ArrayBufferWriter<byte>(frame.Length);
                clientFrame.EncodeClient(output);
                if (
                    !output.WrittenSpan.SequenceEqual(frame)
                    || clientFrame.ClientLength != frame.Length
                )
                {
                    throw new InvalidOperationException(
                        "client: an accepted frame does not re-encode to its input."
                    );
                }
            }
        }

        /// <summary>
        /// Runs one codec body through its decoder (a fresh stream decoder
        /// for <c>zstd_stream</c>, whose state the body starts or fails to
        /// continue) and then the batch split when the batch bit is set.
        /// </summary>
        private static void FuzzCodecBody(CompactCodecSection section, ReadOnlyMemory<byte> body)
        {
            ReadOnlyMemory<byte> payload;
            CodecFailure failure;
            bool decoded;
            if (section.Codec == GameDataCodec.Zstd)
            {
                using ZstdBodyDecoder decoder = new ZstdBodyDecoder();
                decoded = decoder.TryDecode(body.Span, CodecBodyCap, out payload, out failure);
            }
            else
            {
                using ZstdStreamDecoder decoder = new ZstdStreamDecoder();
                decoded = decoder.TryDecode(
                    body.Span,
                    section.IsReset,
                    CodecBodyCap,
                    out payload,
                    out failure
                );
                if (decoded != decoder.HasStream)
                {
                    throw new InvalidOperationException(
                        "codec: a stream decoder's state disagrees with its result."
                    );
                }

                if (!section.IsReset)
                {
                    FuzzContinuationAfterReset(body);
                }
            }

            if (!decoded)
            {
                if (
                    failure.Kind == default(CodecErrorKind)
                    || string.IsNullOrEmpty(failure.ToString())
                )
                {
                    throw new InvalidOperationException("codec: a failed body carries no reason.");
                }

                return;
            }

            if (payload.Length > CodecBodyCap)
            {
                throw new InvalidOperationException(
                    $"codec: a decoded body of {payload.Length} bytes is above the cap."
                );
            }

            if (!section.IsBatch)
            {
                return;
            }

            System.Collections.Generic.List<ReadOnlyMemory<byte>> messages =
                new System.Collections.Generic.List<ReadOnlyMemory<byte>>();
            if (GameDataBatch.TrySplit(payload, GameDataBatch.MaxMessages, messages, out failure))
            {
                if (messages.Count == 0 || messages.Count > GameDataBatch.MaxMessages)
                {
                    throw new InvalidOperationException(
                        $"codec: a split batch holds {messages.Count} messages."
                    );
                }
            }
            else if (failure.Kind == default(CodecErrorKind) || messages.Count != 0)
            {
                throw new InvalidOperationException(
                    "codec: a refused batch carries no reason or kept messages."
                );
            }
        }

        /// <summary>
        /// Runs a continuation body after a known valid reset, on one
        /// decoder: a refused continuation must block the next
        /// continuation (no stream), and a valid reset must restore
        /// decoding.
        /// </summary>
        private static void FuzzContinuationAfterReset(ReadOnlyMemory<byte> body)
        {
            using ZstdStreamDecoder decoder = new ZstdStreamDecoder();
            if (!decoder.TryDecode(StreamPrimer, true, CodecBodyCap, out _, out _))
            {
                throw new InvalidOperationException("codec: the stream primer does not decode.");
            }

            bool decoded = decoder.TryDecode(
                body.Span,
                false,
                CodecBodyCap,
                out ReadOnlyMemory<byte> payload,
                out CodecFailure failure
            );
            if (decoded != decoder.HasStream)
            {
                throw new InvalidOperationException(
                    "codec: a primed stream decoder's state disagrees with its result."
                );
            }

            if (decoded)
            {
                if (payload.Length > CodecBodyCap)
                {
                    throw new InvalidOperationException(
                        $"codec: a continuation of {payload.Length} bytes is above the cap."
                    );
                }

                return;
            }

            if (failure.Kind == default(CodecErrorKind))
            {
                throw new InvalidOperationException(
                    "codec: a failed continuation carries no reason."
                );
            }

            if (
                decoder.TryDecode(ReadOnlySpan<byte>.Empty, false, CodecBodyCap, out _, out failure)
                || failure.Kind != CodecErrorKind.NoStream
            )
            {
                throw new InvalidOperationException(
                    "codec: a continuation after a refused one did not need a reset."
                );
            }

            if (
                !decoder.TryDecode(StreamPrimer, true, CodecBodyCap, out payload, out _)
                || !payload.Span.SequenceEqual(StreamPrimerPayload)
            )
            {
                throw new InvalidOperationException(
                    "codec: a valid reset did not restore decoding."
                );
            }
        }

        private static byte[] EncodeStreamPrimer()
        {
            using ZstdStreamEncoder encoder = new ZstdStreamEncoder();
            if (!encoder.TryEncode(StreamPrimerPayload, true, out byte[] body, out _))
            {
                throw new InvalidOperationException("codec: the stream primer does not encode.");
            }

            return body;
        }

        private static void AssertBoundedRefusal(
            string direction,
            int frameLength,
            bool decoded,
            CompactFrameRefusal refusal
        )
        {
            if (decoded)
            {
                return;
            }

            if (
                refusal.Error == default(CompactFrameError)
                || refusal.ToDecodeError() == default(DecodeError)
                || string.IsNullOrEmpty(refusal.ToString())
            )
            {
                throw new InvalidOperationException(
                    $"{direction}: a refused frame carries no reason."
                );
            }

            if (refusal.Offset < 0 || refusal.Offset > frameLength)
            {
                throw new InvalidOperationException(
                    $"{direction}: refusal offset {refusal.Offset} outside [0, {frameLength}]."
                );
            }
        }

        private static void AssertBoundedFailure(
            string mode,
            int frameLength,
            bool decoded,
            DecodeError error,
            int errorOffset
        )
        {
            if (decoded)
            {
                return;
            }

            if (error == default(DecodeError))
            {
                throw new InvalidOperationException(
                    $"{mode}: failed decode carries no decode error."
                );
            }

            if (errorOffset < 0 || errorOffset > frameLength)
            {
                throw new InvalidOperationException(
                    $"{mode}: failure offset {errorOffset} outside [0, {frameLength}]."
                );
            }
        }

        private static void AssertConsistent(
            string mode,
            BinaryGameDataFrame decoded,
            bool expectStamps
        )
        {
            if (
                decoded.Format
                is not (
                    GameDataFormatToken.Json
                    or GameDataFormatToken.MessagePack
                    or GameDataFormatToken.Rkyv
                    or GameDataFormatToken.Protobuf
                )
            )
            {
                throw new InvalidOperationException(
                    $"{mode}: decoded frame carries no encoding token."
                );
            }

            if (expectStamps && (decoded.Seq == 0 || decoded.Epoch == 0))
            {
                throw new InvalidOperationException(
                    $"{mode}: decoded frame lost a non-zero server stamp."
                );
            }
        }

        /// <summary>
        /// The encoder only ever refuses documented misuse (missing required
        /// fields, non-JSON verbatim payloads) via ArgumentException; every
        /// accepted encode emits valid UTF-8 that the decoder routes back to
        /// the same message kind with a payload struct that roundtrips
        /// byte-for-byte.
        /// </summary>
        private static void FuzzWriter(ReadOnlySpan<byte> input)
        {
            FuzzCursor cursor = new FuzzCursor(input);
            ArrayBufferWriter<byte> buffer = new ArrayBufferWriter<byte>(256);

            switch (cursor.Byte() % 4u)
            {
                case 0:
                {
                    AuthenticateMessage message = BuildAuthenticate(ref cursor);
                    if (!TryEncode(buffer, () => EnvelopeWriter.WriteAuthenticate(buffer, message)))
                    {
                        return;
                    }

                    AssertRoundtrip(
                        buffer,
                        MessageKind.Authenticate,
                        message,
                        AuthenticateMessage.TryDecode
                    );
                    break;
                }

                case 1:
                {
                    JoinRoomMessage message = BuildJoinRoom(ref cursor);
                    if (!TryEncode(buffer, () => EnvelopeWriter.WriteJoinRoom(buffer, message)))
                    {
                        return;
                    }

                    AssertRoundtrip(
                        buffer,
                        MessageKind.JoinRoom,
                        message,
                        JoinRoomMessage.TryDecode
                    );
                    break;
                }

                case 2:
                {
                    /*
                        Construction validates the payload (the refusal must
                        precede every send), so the documented ArgumentException
                        can surface here as well as at encode time. A refusal of
                        a valid JSON seed is a writer regression at either point.
                    */
                    if (
                        !TryBuildGameData(
                            ref cursor,
                            out GameDataMessage message,
                            out bool seededPayload
                        )
                    )
                    {
                        return;
                    }

                    if (!TryEncode(buffer, () => EnvelopeWriter.WriteGameData(buffer, message)))
                    {
                        if (seededPayload)
                        {
                            throw new InvalidOperationException(SeedRefusedMessage);
                        }

                        return;
                    }

                    AssertRoundtrip(
                        buffer,
                        MessageKind.GameData,
                        message,
                        GameDataMessage.TryDecode
                    );
                    break;
                }

                default:
                {
                    EnvelopeWriter.WritePing(buffer);
                    EnvelopeEvent decoded = EnvelopeReader.Decode(buffer.WrittenMemory);
                    if (
                        decoded.Kind != EnvelopeEventKind.Message
                        || decoded.Message != MessageKind.Ping
                        || decoded.Error != default(DecodeError)
                        || !decoded.Data.IsEmpty
                    )
                    {
                        throw new InvalidOperationException(
                            "Encoded Ping frame did not decode back as Ping."
                        );
                    }

                    break;
                }
            }
        }

        private static AuthenticateMessage BuildAuthenticate(ref FuzzCursor cursor) =>
            new AuthenticateMessage(
                appId: cursor.OptionalString(),
                sdkVersion: cursor.OptionalString(),
                platform: cursor.OptionalString(),
                gameDataFormat: cursor.OptionalString(),
                protocolVersion: cursor.OptionalUint(),
                supportedTransports: cursor.OptionalStringList(),
                supportedTopologies: cursor.OptionalStringList(),
                requestedCapabilities: cursor.OptionalStringList(),
                connectToken: cursor.OptionalString()
            );

        private static JoinRoomMessage BuildJoinRoom(ref FuzzCursor cursor) =>
            new JoinRoomMessage(
                gameName: cursor.String(),
                playerName: cursor.String(),
                roomCode: cursor.OptionalString(),
                maxPlayers: cursor.OptionalUint(),
                supportsAuthority: cursor.OptionalBool(),
                relayTransport: cursor.OptionalString(),
                password: cursor.OptionalString()
            );

        /// <summary>
        /// Builds a <see cref="GameDataMessage"/> from fuzz input. Returns
        /// <see langword="false"/> when construction refused the payload with
        /// its documented <see cref="ArgumentException"/> (raw-byte payloads
        /// may be invalid JSON). Seed payloads are valid JSON by construction,
        /// so refusing one at construction is the same writer regression as
        /// refusing it at encode.
        /// </summary>
        private static bool TryBuildGameData(
            ref FuzzCursor cursor,
            out GameDataMessage message,
            out bool seededPayload
        )
        {
            seededPayload = (cursor.Byte() & 1) == 0;
            ReadOnlyMemory<byte> payload = seededPayload
                ? cursor.JsonSeed()
                : TrimJsonWhitespace(cursor.RawSlice());

            /*
                Sample the valid classes only (1..3): the default (0) is the
                non-valid None sentinel and the writer refuses it, so mapping
                the raw byte modulo the valid range keeps the classified-
                delivery paths (reliable/latest/volatile) uniformly reachable.
            */
            GameDataClass classification = (GameDataClass)(1u + (cursor.Byte() % 3u));
            uint key = cursor.OptionalUint() ?? 0u;

            try
            {
                message = new GameDataMessage(payload, classification, key);
                return true;
            }
            catch (ArgumentException exception)
            {
                if (seededPayload)
                {
                    throw new InvalidOperationException(SeedRefusedMessage, exception);
                }

                message = default;
                return false;
            }
        }

        /// <summary>Strips JSON whitespace from both ends of a raw payload.</summary>
        private static ReadOnlyMemory<byte> TrimJsonWhitespace(ReadOnlyMemory<byte> payload)
        {
            int start = 0;
            int end = payload.Length;
            while (start < end && IsJsonWhitespace(payload.Span[start]))
            {
                start++;
            }

            while (end > start && IsJsonWhitespace(payload.Span[end - 1]))
            {
                end--;
            }

            return payload.Slice(start, end - start);
        }

        private static bool IsJsonWhitespace(byte b) => b is 0x20 or 0x09 or 0x0A or 0x0D;

        private static bool TryEncode(ArrayBufferWriter<byte> buffer, Action encode)
        {
            try
            {
                encode();
                return true;
            }
            catch (ArgumentException)
            {
                /*
                    Documented misuse: missing required fields or a verbatim
                    payload that is not valid JSON. A refusal is correct.
                */
                return false;
            }
        }

        private static void AssertRoundtrip<T>(
            ArrayBufferWriter<byte> buffer,
            MessageKind expectedKind,
            T expected,
            PayloadTryDecode<T> tryDecode
        )
            where T : struct, IEquatable<T>
        {
            EnvelopeEvent decoded = EnvelopeReader.Decode(buffer.WrittenMemory);

            if (
                decoded.Kind != EnvelopeEventKind.Message
                || decoded.Message != expectedKind
                || decoded.Error != default(DecodeError)
            )
            {
                throw new InvalidOperationException(
                    $"Encoded {expectedKind} frame did not decode back as {expectedKind}. Frame: {FrameText(buffer)}"
                );
            }

            /*
                A message whose payload is entirely optional encodes with no
                data member at all; TryDecode's contract covers data objects,
                so an empty slice leaves nothing to roundtrip.
            */
            if (decoded.Data.IsEmpty)
            {
                return;
            }

            if (!tryDecode(decoded.Data, out T actual))
            {
                throw new InvalidOperationException(
                    $"Encoded {expectedKind} payload did not decode back. Frame: {FrameText(buffer)}"
                );
            }

            if (!actual.Equals(expected))
            {
                throw new InvalidOperationException(
                    $"Encoded {expectedKind} frame changed the payload. Frame: {FrameText(buffer)}"
                );
            }
        }

        /// <summary>Lossy text rendering of a frame for failure diagnostics.</summary>
        private static string FrameText(ArrayBufferWriter<byte> buffer) =>
            System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
