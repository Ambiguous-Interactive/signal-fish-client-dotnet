#nullable enable
namespace SignalFish.Client.Protocol
{
    using System;
    using System.Buffers;
    using System.Collections.Generic;
    using System.Globalization;
    using ZstdSharp;
    using ZstdSharp.Unsafe;

    /// <summary>
    /// Why a codec body or a batch did not encode or decode. The values
    /// mirror the Rust codec crate's error kinds (signal-fish-codec), so
    /// the shared golden vectors name the same failure.
    /// </summary>
    internal enum CodecErrorKind : byte
    {
        /// <summary>Sentinel for <c>default(CodecErrorKind)</c>; no failure.</summary>
        [Obsolete(
            "This value only exists so the enum default (0) is not a failure. Compare against default(CodecErrorKind) instead."
        )]
        None = 0,

        /// <summary>The length varint ends early.</summary>
        TruncatedVarint = 1,

        /// <summary>The length varint is not in its shortest form.</summary>
        NonMinimalVarint = 2,

        /// <summary>The length does not fit in a u32.</summary>
        LengthOverflow = 3,

        /// <summary>The decoded length is above the decode cap.</summary>
        LengthAboveLimit = 4,

        /// <summary>A <c>zstd</c> frame does not decode to the length of its prefix.</summary>
        LengthMismatch = 5,

        /// <summary>A <c>zstd</c> body has bytes after its frame.</summary>
        TrailingBytes = 6,

        /// <summary>A <c>zstd_stream</c> body without a stream: a reset must come first.</summary>
        NoStream = 7,

        /// <summary>A <c>zstd_stream</c> body ends its zstd frame.</summary>
        StreamFrameEnded = 8,

        /// <summary>A <c>zstd_stream</c> body stops inside a frame header or a block.</summary>
        TruncatedBody = 9,

        /// <summary>A <c>zstd_stream</c> window is above 1 MiB.</summary>
        WindowTooLarge = 10,

        /// <summary>A batch has no message.</summary>
        EmptyBatch = 11,

        /// <summary>A batch message is truncated.</summary>
        TruncatedMessage = 12,

        /// <summary>A batch has more messages than the limit.</summary>
        TooManyMessages = 13,

        /// <summary>zstd itself refused the data.</summary>
        Zstd = 14,
    }

    /// <summary>One codec failure: the kind and, for zstd, the library's error name.</summary>
    internal readonly struct CodecFailure
    {
        internal CodecErrorKind Kind { get; }

        /// <summary>Gets the limit that a length or count passed (0 when none applies).</summary>
        internal long Limit { get; }

        /// <summary>Gets the zstd error name (<see cref="CodecErrorKind.Zstd"/> only).</summary>
        internal string? Detail { get; }

        /// <summary>Gets the snake_case kind token of the Rust codec crate.</summary>
        internal string Token
        {
            get
            {
                switch (Kind)
                {
                    case CodecErrorKind.TruncatedVarint:
                        return "truncated_varint";
                    case CodecErrorKind.NonMinimalVarint:
                        return "non_minimal_varint";
                    case CodecErrorKind.LengthOverflow:
                        return "length_overflow";
                    case CodecErrorKind.LengthAboveLimit:
                        return "length_above_limit";
                    case CodecErrorKind.LengthMismatch:
                        return "length_mismatch";
                    case CodecErrorKind.TrailingBytes:
                        return "trailing_bytes";
                    case CodecErrorKind.NoStream:
                        return "no_stream";
                    case CodecErrorKind.StreamFrameEnded:
                        return "stream_frame_ended";
                    case CodecErrorKind.TruncatedBody:
                        return "truncated_body";
                    case CodecErrorKind.WindowTooLarge:
                        return "window_too_large";
                    case CodecErrorKind.EmptyBatch:
                        return "empty_batch";
                    case CodecErrorKind.TruncatedMessage:
                        return "truncated_message";
                    case CodecErrorKind.TooManyMessages:
                        return "too_many_messages";
                    case CodecErrorKind.Zstd:
                        return "zstd";
                    default:
                        return "none";
                }
            }
        }

        internal CodecFailure(CodecErrorKind kind, long limit = 0, string? detail = null)
        {
            Kind = kind;
            Limit = limit;
            Detail = detail;
        }

        /// <summary>The failure text of the Rust codec crate.</summary>
        public override string ToString()
        {
            switch (Kind)
            {
                case CodecErrorKind.TruncatedVarint:
                    return "length varint is truncated";
                case CodecErrorKind.NonMinimalVarint:
                    return "length varint is not in its shortest form";
                case CodecErrorKind.LengthOverflow:
                    return "length does not fit in a u32";
                case CodecErrorKind.LengthAboveLimit:
                    return "decoded length is above the limit of "
                        + Limit.ToString(CultureInfo.InvariantCulture)
                        + " bytes";
                case CodecErrorKind.LengthMismatch:
                    return "zstd frame does not decode to the length of its prefix";
                case CodecErrorKind.TrailingBytes:
                    return "zstd body has bytes after its frame";
                case CodecErrorKind.NoStream:
                    return "zstd_stream body without a stream; a reset must come first";
                case CodecErrorKind.StreamFrameEnded:
                    return "zstd_stream body ends its zstd frame";
                case CodecErrorKind.TruncatedBody:
                    return "zstd_stream body stops inside a frame header or a block";
                case CodecErrorKind.WindowTooLarge:
                    return "zstd_stream window is above 1 MiB";
                case CodecErrorKind.EmptyBatch:
                    return "batch has no message";
                case CodecErrorKind.TruncatedMessage:
                    return "batch message is truncated";
                case CodecErrorKind.TooManyMessages:
                    return "batch has more than "
                        + Limit.ToString(CultureInfo.InvariantCulture)
                        + " messages";
                case CodecErrorKind.Zstd:
                    return "zstd: " + (Detail ?? "error");
                default:
                    return "no codec failure";
            }
        }
    }

    /// <summary>
    /// The u32 length varint of codec bodies and batches: shortest-form
    /// unsigned LEB128, at most five bytes.
    /// </summary>
    internal static class CodecVarint
    {
        /// <summary>The longest varint (a u32).</summary>
        internal const int MaxLength = 5;

        private const byte LastByteMax = 0x0f;

        /// <summary>Reads one varint at the start of <paramref name="input"/>.</summary>
        internal static bool TryRead(
            ReadOnlySpan<byte> input,
            out uint value,
            out int length,
            out CodecErrorKind error
        )
        {
            value = 0;
            length = 0;
            for (int index = 0; index < MaxLength && index < input.Length; index++)
            {
                byte current = input[index];
                if (index + 1 == MaxLength && current > LastByteMax)
                {
                    value = 0;
                    error = CodecErrorKind.LengthOverflow;
                    return false;
                }

                value |= (uint)(current & 0x7f) << (7 * index);
                if ((current & 0x80) == 0)
                {
                    if (current == 0 && index > 0)
                    {
                        value = 0;
                        error = CodecErrorKind.NonMinimalVarint;
                        return false;
                    }

                    length = index + 1;
                    error = default;
                    return true;
                }
            }

            value = 0;
            error = CodecErrorKind.TruncatedVarint;
            return false;
        }

        /// <summary>Writes <paramref name="value"/>; returns the byte count.</summary>
        internal static int Write(Span<byte> destination, uint value)
        {
            return CompactGameDataFrame.WriteVarint(destination, value);
        }
    }

    /// <summary>
    /// A structural reader of the zstd frame format (RFC 8878): the frame
    /// header and the block headers, never the block contents. The codec
    /// uses it where the managed zstd port's public API hides what the
    /// reference decoder checks through <c>ZSTD_decompressStream</c>'s
    /// size hint: whether a <c>zstd_stream</c> body ends on a block
    /// boundary, ends the frame, or names a window above 1 MiB, and how
    /// long the one frame of a <c>zstd</c> body is.
    /// </summary>
    internal static class ZstdFrameWalker
    {
        /// <summary>The result of reading a frame header or a block header.</summary>
        internal enum Step : byte
        {
            /// <summary>Sentinel for <c>default(Step)</c>.</summary>
            [Obsolete(
                "This value only exists so the enum default (0) is not a step. Compare against default(Step) instead."
            )]
            None = 0,

            /// <summary>The header is complete and valid.</summary>
            Complete = 1,

            /// <summary>The input ends inside the header (or inside a block's content).</summary>
            Incomplete = 2,

            /// <summary>The input does not start with the zstd magic number.</summary>
            UnknownMagic = 3,

            /// <summary>The frame header sets its reserved bit.</summary>
            ReservedBit = 4,

            /// <summary>The frame header names a window log above 31.</summary>
            WindowLogTooLarge = 5,

            /// <summary>A block header names the reserved block type.</summary>
            ReservedBlockType = 6,
        }

        /// <summary>The largest window a codec body may use (1 MiB).</summary>
        internal const long MaxWindowBytes = 1L << 20;

        /// <summary>The largest block a zstd frame may decode to (128 KiB): <c>ZSTD_BLOCKSIZE_MAX</c>.</summary>
        internal const int MaxBlockBytes = 128 * 1024;

        internal const string UnknownFrame = "Unknown frame descriptor";
        internal const string UnsupportedParameter = "Unsupported frame parameter";
        internal const string SourceSizeWrong = "Src size is incorrect";
        internal const string Corruption = "Data corruption detected";

        private const int MagicLength = 4;
        private const int BlockHeaderLength = 3;
        private const int ChecksumLength = 4;
        private const int WindowLogAbsoluteMin = 10;
        private const int WindowLogMax = 31;

        private static readonly byte[] Magic = { 0x28, 0xb5, 0x2f, 0xfd };

        /// <summary>Whether <paramref name="input"/> starts with the zstd magic number.</summary>
        internal static bool StartsWithMagic(ReadOnlySpan<byte> input)
        {
            return input.Length >= MagicLength && input.Slice(0, MagicLength).SequenceEqual(Magic);
        }

        /// <summary>
        /// Reads the frame header at the start of <paramref name="input"/>:
        /// its length, its window size, and whether the frame ends with a
        /// checksum. A short input that still matches the magic number is
        /// <see cref="Step.Incomplete"/>; one that does not is
        /// <see cref="Step.UnknownMagic"/>, as zstd checks a partial magic.
        /// </summary>
        internal static Step ReadFrameHeader(
            ReadOnlySpan<byte> input,
            out int headerLength,
            out ulong windowSize,
            out bool hasChecksum
        )
        {
            headerLength = 0;
            windowSize = 0;
            hasChecksum = false;
            int known = Math.Min(input.Length, MagicLength);
            if (!input.Slice(0, known).SequenceEqual(Magic.AsSpan(0, known)))
            {
                return Step.UnknownMagic;
            }

            if (input.Length <= MagicLength)
            {
                return Step.Incomplete;
            }

            byte descriptor = input[MagicLength];
            int contentSizeFlag = descriptor >> 6;
            bool singleSegment = (descriptor & 0x20) != 0;
            int dictionaryIdFlag = descriptor & 0x03;
            int dictionaryIdLength =
                dictionaryIdFlag == 0 ? 0
                : dictionaryIdFlag == 1 ? 1
                : dictionaryIdFlag == 2 ? 2
                : 4;
            int contentSizeLength =
                contentSizeFlag == 0 ? (singleSegment ? 1 : 0)
                : contentSizeFlag == 1 ? 2
                : contentSizeFlag == 2 ? 4
                : 8;
            int windowLength = singleSegment ? 0 : 1;
            int length = MagicLength + 1 + windowLength + dictionaryIdLength + contentSizeLength;
            if (input.Length < length)
            {
                return Step.Incomplete;
            }

            if ((descriptor & 0x08) != 0)
            {
                return Step.ReservedBit;
            }

            int position = MagicLength + 1;
            if (!singleSegment)
            {
                byte window = input[position];
                int windowLog = WindowLogAbsoluteMin + (window >> 3);
                if (windowLog > WindowLogMax)
                {
                    return Step.WindowLogTooLarge;
                }

                ulong windowBase = 1UL << windowLog;
                windowSize = windowBase + ((windowBase / 8) * (ulong)(window & 0x07));
            }
            else
            {
                int contentSizeAt = position + dictionaryIdLength;
                windowSize = ReadContentSize(input.Slice(contentSizeAt, contentSizeLength));
            }

            headerLength = length;
            hasChecksum = (descriptor & 0x04) != 0;
            return Step.Complete;
        }

        /// <summary>
        /// Reads the block header at <paramref name="position"/>: where the
        /// block ends and whether it is the frame's last block.
        /// <see cref="Step.Incomplete"/> means the input ends inside the
        /// header or the block's content.
        /// </summary>
        internal static Step ReadBlock(
            ReadOnlySpan<byte> input,
            int position,
            out int blockEnd,
            out bool last
        )
        {
            blockEnd = 0;
            last = false;
            if (input.Length - position < BlockHeaderLength)
            {
                return Step.Incomplete;
            }

            int header = input[position] | (input[position + 1] << 8) | (input[position + 2] << 16);
            int type = (header >> 1) & 0x03;
            if (type == 3)
            {
                return Step.ReservedBlockType;
            }

            int size = header >> 3;
            int content = type == 1 ? 1 : size;
            long end = (long)position + BlockHeaderLength + content;
            if (end > input.Length)
            {
                return Step.Incomplete;
            }

            blockEnd = (int)end;
            last = (header & 0x01) != 0;
            return Step.Complete;
        }

        /// <summary>
        /// The byte length of the one complete frame at the start of
        /// <paramref name="frame"/> (as <c>ZSTD_findFrameCompressedSize</c>):
        /// the header, every block up to the last one, and the checksum.
        /// False names the zstd error of a frame that is cut off or
        /// malformed.
        /// </summary>
        internal static bool TryFindFrameLength(
            ReadOnlySpan<byte> frame,
            out int length,
            out string? error
        )
        {
            return TryFindFrameLength(frame, out length, out _, out error);
        }

        /// <summary>
        /// As above, and the most bytes the frame can decode to
        /// (<paramref name="maxOutput"/>): a raw or RLE block decodes to
        /// the size in its header, and a compressed block to at most the
        /// block maximum, the smaller of the window and 128 KiB.
        /// </summary>
        internal static bool TryFindFrameLength(
            ReadOnlySpan<byte> frame,
            out int length,
            out long maxOutput,
            out string? error
        )
        {
            length = 0;
            maxOutput = 0;
            Step header = ReadFrameHeader(
                frame,
                out int position,
                out ulong windowSize,
                out bool hasChecksum
            );
            if (header != Step.Complete)
            {
                error = ErrorName(header);
                return false;
            }

            long blockMax = (long)Math.Min(windowSize, MaxBlockBytes);
            while (true)
            {
                Step block = ReadBlock(frame, position, out int blockEnd, out bool last);
                if (block != Step.Complete)
                {
                    error = ErrorName(block);
                    return false;
                }

                int blockHeader =
                    frame[position] | (frame[position + 1] << 8) | (frame[position + 2] << 16);
                bool compressed = ((blockHeader >> 1) & 0x03) == 2;
                maxOutput += compressed ? blockMax : blockHeader >> 3;
                position = blockEnd;
                if (last)
                {
                    break;
                }
            }

            if (hasChecksum)
            {
                if (frame.Length - position < ChecksumLength)
                {
                    error = SourceSizeWrong;
                    return false;
                }

                position += ChecksumLength;
            }

            length = position;
            error = null;
            return true;
        }

        /// <summary>The zstd error name of a refused step.</summary>
        internal static string ErrorName(Step step)
        {
            switch (step)
            {
                case Step.UnknownMagic:
                    return UnknownFrame;
                case Step.ReservedBit:
                    return UnsupportedParameter;
                case Step.WindowLogTooLarge:
                    return "Frame requires too much memory for decoding";
                case Step.ReservedBlockType:
                    return Corruption;
                default:
                    return SourceSizeWrong;
            }
        }

        private static ulong ReadContentSize(ReadOnlySpan<byte> field)
        {
            ulong value = 0;
            for (int index = field.Length - 1; index >= 0; index--)
            {
                value = (value << 8) | field[index];
            }

            return field.Length == 2 ? value + 256 : value;
        }
    }

    /// <summary>
    /// The batch body of a codec frame (B = 1): one or more messages, each
    /// a varint byte length and then the message.
    /// </summary>
    internal static class GameDataBatch
    {
        /// <summary>The most messages one batch may hold.</summary>
        internal const int MaxMessages = 4096;

        /// <summary>
        /// Splits a decoded batch body into its messages (slices of
        /// <paramref name="body"/>, appended to <paramref name="messages"/>).
        /// </summary>
        internal static bool TrySplit(
            ReadOnlyMemory<byte> body,
            int maxMessages,
            List<ReadOnlyMemory<byte>> messages,
            out CodecFailure failure
        )
        {
            if (body.IsEmpty)
            {
                failure = new CodecFailure(CodecErrorKind.EmptyBatch);
                return false;
            }

            int start = messages.Count;
            int position = 0;
            ReadOnlySpan<byte> span = body.Span;
            while (position < span.Length)
            {
                if (messages.Count - start >= maxMessages)
                {
                    messages.RemoveRange(start, messages.Count - start);
                    failure = new CodecFailure(CodecErrorKind.TooManyMessages, maxMessages);
                    return false;
                }

                if (
                    !CodecVarint.TryRead(
                        span.Slice(position),
                        out uint length,
                        out int prefix,
                        out CodecErrorKind error
                    )
                )
                {
                    messages.RemoveRange(start, messages.Count - start);
                    failure = new CodecFailure(error);
                    return false;
                }

                long end = (long)position + prefix + length;
                if (end > span.Length)
                {
                    messages.RemoveRange(start, messages.Count - start);
                    failure = new CodecFailure(CodecErrorKind.TruncatedMessage);
                    return false;
                }

                messages.Add(body.Slice(position + prefix, (int)length));
                position = (int)end;
            }

            failure = default;
            return true;
        }

        /// <summary>Appends one message (its varint length, then its bytes) to a batch body.</summary>
        internal static void Append(IBufferWriter<byte> body, ReadOnlySpan<byte> message)
        {
            Span<byte> span = body.GetSpan(CodecVarint.MaxLength + message.Length);
            int prefix = CodecVarint.Write(span, (uint)message.Length);
            message.CopyTo(span.Slice(prefix));
            body.Advance(prefix + message.Length);
        }
    }

    /// <summary>
    /// The stateless <c>zstd</c> encoder: each body is the payload's
    /// varint length and one complete zstd frame, at level 6, with no
    /// content size and no checksum, and a window of at most 1 MiB that
    /// shrinks to the payload (the Rust codec crate's settings).
    /// </summary>
    internal sealed class ZstdBodyEncoder : IDisposable
    {
        /// <summary>The compression level of both encoders (the Rust codec crate's default).</summary>
        internal const int Level = 6;

        /// <summary>The window log of the stateless encoder (1 MiB).</summary>
        internal const int WindowLog = 20;

        private readonly Compressor _compressor;

        internal ZstdBodyEncoder()
        {
            _compressor = new Compressor(Level);
            _compressor.SetParameter(ZSTD_cParameter.ZSTD_c_windowLog, WindowLog);
            _compressor.SetParameter(ZSTD_cParameter.ZSTD_c_contentSizeFlag, 0);
            _compressor.SetParameter(ZSTD_cParameter.ZSTD_c_checksumFlag, 0);
        }

        /// <inheritdoc />
        public void Dispose()
        {
            _compressor.Dispose();
        }

        /// <summary>Encodes one payload into a <c>zstd</c> body.</summary>
        internal bool TryEncode(
            ReadOnlySpan<byte> payload,
            out byte[] body,
            out CodecFailure failure
        )
        {
            byte[] buffer = new byte[
                CodecVarint.MaxLength + Compressor.GetCompressBound(payload.Length)
            ];
            int prefix = CodecVarint.Write(buffer, (uint)payload.Length);
            try
            {
                int written = _compressor.Wrap(payload, buffer.AsSpan(prefix));
                body = buffer.AsSpan(0, prefix + written).ToArray();
                failure = default;
                return true;
            }
            catch (Exception exception)
            {
                // Any fault sends the payload plain: it must never reach the session loop.
                body = Array.Empty<byte>();
                failure = new CodecFailure(CodecErrorKind.Zstd, 0, exception.Message);
                return false;
            }
        }
    }

    /// <summary>
    /// The stateless <c>zstd</c> decoder: reads the length prefix, refuses
    /// a length above the cap before it decodes, requires exactly one
    /// frame, and requires the frame to decode to exactly that length.
    /// </summary>
    internal sealed class ZstdBodyDecoder : IDisposable
    {
        /// <summary>The longest decoded body: the largest byte array .NET allocates.</summary>
        internal const int MaxOutputLength = 0x7FFF_FFC7;

        private readonly Decompressor _decompressor = new Decompressor();

        /// <inheritdoc />
        public void Dispose()
        {
            _decompressor.Dispose();
        }

        /// <summary>Decodes one <c>zstd</c> body into its payload.</summary>
        internal bool TryDecode(
            ReadOnlySpan<byte> body,
            int maxLength,
            out ReadOnlyMemory<byte> payload,
            out CodecFailure failure
        )
        {
            payload = default;
            if (
                !CodecVarint.TryRead(
                    body,
                    out uint length,
                    out int prefix,
                    out CodecErrorKind error
                )
            )
            {
                failure = new CodecFailure(error);
                return false;
            }

            if (length > (uint)maxLength)
            {
                failure = new CodecFailure(CodecErrorKind.LengthAboveLimit, maxLength);
                return false;
            }

            ReadOnlySpan<byte> frame = body.Slice(prefix);
            if (!ZstdFrameWalker.StartsWithMagic(frame))
            {
                failure = new CodecFailure(CodecErrorKind.Zstd, 0, ZstdFrameWalker.UnknownFrame);
                return false;
            }

            if (
                !ZstdFrameWalker.TryFindFrameLength(
                    frame,
                    out int frameLength,
                    out long frameOutput,
                    out string? zstd
                )
            )
            {
                failure = new CodecFailure(CodecErrorKind.Zstd, 0, zstd);
                return false;
            }

            if (frameLength != frame.Length)
            {
                failure = new CodecFailure(CodecErrorKind.TrailingBytes);
                return false;
            }

            /*
                One byte past the length finds a frame that decodes to
                more. The frame decodes to at most frameOutput bytes, so
                a claimed length above that allocates only for what the
                frame can give, and still fails as a mismatch.
            */
            long capacity = Math.Min(length, frameOutput) + 1;
            if (capacity > MaxOutputLength)
            {
                failure = new CodecFailure(CodecErrorKind.LengthAboveLimit, maxLength);
                return false;
            }

            try
            {
                byte[] output = new byte[(int)capacity];
                if (!_decompressor.TryUnwrap(frame, output, out int written) || written != length)
                {
                    failure = new CodecFailure(CodecErrorKind.LengthMismatch);
                    return false;
                }

                payload = new ReadOnlyMemory<byte>(output, 0, written);
                failure = default;
                return true;
            }
            catch (Exception exception)
            {
                // Any fault is a body failure: it must never escape Poll or the session loop.
                failure = new CodecFailure(CodecErrorKind.Zstd, 0, exception.Message);
                return false;
            }
        }
    }

    /// <summary>
    /// The <c>zstd_stream</c> encoder of one connection: a reset starts a
    /// new zstd frame (a session reset), and each body is the encoder
    /// output for one payload, flushed (<c>ZSTD_e_flush</c>) so the
    /// recipient decodes it at once. The frame never ends. Level 6, a
    /// 128 KiB window, no content size, no checksum.
    /// </summary>
    internal sealed class ZstdStreamEncoder : IDisposable
    {
        /// <summary>The stream window log (128 KiB, the Rust codec crate's default).</summary>
        internal const int WindowLog = 17;

        private const int FlushSlack = 32;

        /// <summary>Gets a value indicating whether a reset started a stream that no failure ended.</summary>
        internal bool HasStream { get; private set; }

        private readonly Compressor _compressor;

        internal ZstdStreamEncoder()
        {
            _compressor = new Compressor(ZstdBodyEncoder.Level);
            _compressor.SetParameter(ZSTD_cParameter.ZSTD_c_windowLog, WindowLog);
            _compressor.SetParameter(ZSTD_cParameter.ZSTD_c_contentSizeFlag, 0);
            _compressor.SetParameter(ZSTD_cParameter.ZSTD_c_checksumFlag, 0);
        }

        /// <inheritdoc />
        public void Dispose()
        {
            _compressor.Dispose();
        }

        /// <summary>
        /// Encodes one payload; <paramref name="reset"/> starts a new
        /// stream first. A failure ends the stream: the next body must
        /// reset.
        /// </summary>
        internal bool TryEncode(
            ReadOnlySpan<byte> payload,
            bool reset,
            out byte[] body,
            out CodecFailure failure
        )
        {
            body = Array.Empty<byte>();
            if (reset)
            {
                HasStream = false;
                _compressor.ResetStream();
                HasStream = true;
            }
            else if (!HasStream)
            {
                failure = new CodecFailure(CodecErrorKind.NoStream);
                return false;
            }

            try
            {
                if (Flush(payload, out body, out failure))
                {
                    return true;
                }
            }
            catch (Exception exception)
            {
                // Any fault ends the stream: it must never reach the session loop.
                failure = new CodecFailure(CodecErrorKind.Zstd, 0, exception.Message);
            }

            HasStream = false;
            return false;
        }

        private static void Grow(ref byte[] output)
        {
            Array.Resize(ref output, Math.Max(output.Length * 2, 64));
        }

        private bool Flush(ReadOnlySpan<byte> payload, out byte[] body, out CodecFailure failure)
        {
            body = Array.Empty<byte>();
            byte[] output = new byte[Compressor.GetCompressBound(payload.Length) + FlushSlack];
            int written = 0;
            int consumed = 0;
            while (true)
            {
                OperationStatus status = _compressor.WrapStream(
                    payload.Slice(consumed),
                    output.AsSpan(written),
                    out int step,
                    out int produced,
                    isFinalBlock: false
                );
                consumed += step;
                written += produced;
                if (status == OperationStatus.InvalidData)
                {
                    failure = new CodecFailure(CodecErrorKind.Zstd, 0, "compression failed");
                    return false;
                }

                if (status == OperationStatus.Done)
                {
                    break;
                }

                Grow(ref output);
            }

            while (true)
            {
                if (written == output.Length)
                {
                    Grow(ref output);
                }

                OperationStatus status = _compressor.FlushStream(
                    output.AsSpan(written),
                    out int produced
                );
                written += produced;
                if (status == OperationStatus.InvalidData)
                {
                    failure = new CodecFailure(CodecErrorKind.Zstd, 0, "compression failed");
                    return false;
                }

                if (status == OperationStatus.Done)
                {
                    break;
                }
            }

            body = output.AsSpan(0, written).ToArray();
            failure = default;
            return true;
        }
    }

    /// <summary>
    /// The <c>zstd_stream</c> decoder of one sender incarnation. A reset
    /// body starts a new zstd frame (a session reset); every body must end
    /// on a block boundary inside the frame, and the frame must never end.
    /// The window is at most 1 MiB, and a body may decode to at most the
    /// cap. Any failure ends the stream until the next reset.
    /// </summary>
    /// <remarks>
    /// The managed port's public streaming API does not expose zstd's
    /// size hint, which the Rust codec crate reads to tell a body cut
    /// inside a block from one that ends on a block boundary. A
    /// structural walk of the frame and block headers
    /// (<see cref="ZstdFrameWalker"/>) gives the same answer, and finds a
    /// frame end and an oversized window before the decoder allocates.
    /// </remarks>
    internal sealed class ZstdStreamDecoder : IDisposable
    {
        private const int FirstOutput = 4096;

        /// <summary>Gets a value indicating whether a reset started a stream that no failure ended.</summary>
        internal bool HasStream { get; private set; }

        private readonly Decompressor _decompressor;
        private bool _headerSeen;

        internal ZstdStreamDecoder()
        {
            _decompressor = new Decompressor();
            _decompressor.SetParameter(ZSTD_dParameter.ZSTD_d_windowLogMax, 20);
        }

        /// <inheritdoc />
        public void Dispose()
        {
            _decompressor.Dispose();
        }

        /// <summary>Drops the stream: the next body must reset.</summary>
        internal void Clear()
        {
            HasStream = false;
        }

        /// <summary>
        /// Decodes one body; <paramref name="reset"/> starts a new stream
        /// first. An empty body decodes to an empty payload.
        /// </summary>
        internal bool TryDecode(
            ReadOnlySpan<byte> body,
            bool reset,
            int maxLength,
            out ReadOnlyMemory<byte> payload,
            out CodecFailure failure
        )
        {
            payload = default;
            if (reset)
            {
                HasStream = false;
                _decompressor.ResetStream();
                _headerSeen = false;
                HasStream = true;
            }
            else if (!HasStream)
            {
                failure = new CodecFailure(CodecErrorKind.NoStream);
                return false;
            }

            if (body.IsEmpty)
            {
                payload = ReadOnlyMemory<byte>.Empty;
                failure = default;
                return true;
            }

            bool decoded;
            try
            {
                decoded = Run(body, maxLength, out payload, out failure);
            }
            catch (Exception exception)
            {
                // Any fault is a body failure: it must never escape Poll or the session loop.
                failure = new CodecFailure(CodecErrorKind.Zstd, 0, exception.Message);
                decoded = false;
            }

            if (!decoded)
            {
                payload = default;
                HasStream = false;
            }

            return decoded;
        }

        /// <summary>
        /// The output length that finds a payload above
        /// <paramref name="maxLength"/>: one byte more, but never past the
        /// largest byte array.
        /// </summary>
        internal static long OutputLimit(int maxLength)
        {
            return Math.Min((long)maxLength + 1, ZstdBodyDecoder.MaxOutputLength);
        }

        /// <summary>
        /// The next output length after <paramref name="current"/>: double,
        /// at least the first output, at most <paramref name="limit"/>.
        /// False when the output is at the limit and cannot grow.
        /// </summary>
        internal static bool TryGrowLength(int current, long limit, out int next)
        {
            next = current;
            if (current >= limit)
            {
                return false;
            }

            next = (int)Math.Min(Math.Max((long)current * 2, FirstOutput), limit);
            return true;
        }

        private static CodecFailure ZstdFailure(ZstdFrameWalker.Step step)
        {
            return new CodecFailure(CodecErrorKind.Zstd, 0, ZstdFrameWalker.ErrorName(step));
        }

        /// <summary>
        /// Walks the body's structure, feeds the decoder every complete
        /// block, and then reports the structural failure, if any. A
        /// decoder failure or a payload above the cap inside the complete
        /// blocks comes first, as it does when zstd reads the body in
        /// order.
        /// </summary>
        private bool Run(
            ReadOnlySpan<byte> body,
            int maxLength,
            out ReadOnlyMemory<byte> payload,
            out CodecFailure failure
        )
        {
            payload = default;
            int position = 0;
            if (!_headerSeen)
            {
                ZstdFrameWalker.Step header = ZstdFrameWalker.ReadFrameHeader(
                    body,
                    out int headerLength,
                    out ulong windowSize,
                    out _
                );
                switch (header)
                {
                    case ZstdFrameWalker.Step.Complete:
                        break;
                    case ZstdFrameWalker.Step.Incomplete:
                        failure = new CodecFailure(CodecErrorKind.TruncatedBody);
                        return false;
                    case ZstdFrameWalker.Step.WindowLogTooLarge:
                        failure = new CodecFailure(CodecErrorKind.WindowTooLarge);
                        return false;
                    default:
                        failure = ZstdFailure(header);
                        return false;
                }

                if (windowSize > ZstdFrameWalker.MaxWindowBytes)
                {
                    failure = new CodecFailure(CodecErrorKind.WindowTooLarge);
                    return false;
                }

                position = headerLength;
            }

            CodecFailure structural = default;
            while (position < body.Length)
            {
                ZstdFrameWalker.Step block = ZstdFrameWalker.ReadBlock(
                    body,
                    position,
                    out int blockEnd,
                    out bool last
                );
                if (block == ZstdFrameWalker.Step.Incomplete)
                {
                    structural = new CodecFailure(CodecErrorKind.TruncatedBody);
                    break;
                }

                if (block != ZstdFrameWalker.Step.Complete)
                {
                    structural = ZstdFailure(block);
                    break;
                }

                position = blockEnd;
                if (last)
                {
                    structural = new CodecFailure(CodecErrorKind.StreamFrameEnded);
                    break;
                }
            }

            if (
                !Feed(
                    body.Slice(0, position),
                    maxLength,
                    out byte[] output,
                    out int written,
                    out failure
                )
            )
            {
                return false;
            }

            _headerSeen = true;
            if (structural.Kind != default(CodecErrorKind))
            {
                failure = structural;
                return false;
            }

            payload = new ReadOnlyMemory<byte>(output, 0, written);
            failure = default;
            return true;
        }

        /// <summary>
        /// Runs the decoder over <paramref name="input"/> into a growing
        /// output that stops one byte past the cap.
        /// </summary>
        private bool Feed(
            ReadOnlySpan<byte> input,
            int maxLength,
            out byte[] output,
            out int written,
            out CodecFailure failure
        )
        {
            long limit = OutputLimit(maxLength);
            output = new byte[(int)Math.Min(FirstOutput, limit)];
            written = 0;
            int consumed = 0;
            while (true)
            {
                OperationStatus status = _decompressor.UnwrapStream(
                    input.Slice(consumed),
                    output.AsSpan(written),
                    out int step,
                    out int produced
                );
                consumed += step;
                written += produced;
                if (status == OperationStatus.InvalidData)
                {
                    failure = new CodecFailure(CodecErrorKind.Zstd, 0, ZstdFrameWalker.Corruption);
                    return false;
                }

                if (written > maxLength)
                {
                    failure = new CodecFailure(CodecErrorKind.LengthAboveLimit, maxLength);
                    return false;
                }

                if (status == OperationStatus.Done)
                {
                    failure = new CodecFailure(CodecErrorKind.StreamFrameEnded);
                    return false;
                }

                bool full = written == output.Length;
                if (status == OperationStatus.NeedMoreData && !full)
                {
                    failure = default;
                    return true;
                }

                if (!TryGrowLength(output.Length, limit, out int next))
                {
                    failure = new CodecFailure(CodecErrorKind.LengthAboveLimit, maxLength);
                    return false;
                }

                Array.Resize(ref output, next);
            }
        }
    }
}
