#nullable enable
namespace SignalFish.Client.Protocol
{
    using System;

    /// <summary>
    /// Bounded reason codes for a <see cref="EnvelopeEventKind.DecodeFailed"/>
    /// event. The decoder is total: malformed input produces one of these
    /// values plus a byte offset — never an exception.
    /// </summary>
    public enum DecodeError : byte
    {
        /// <summary>Sentinel for <c>default(DecodeError)</c>; no failure.</summary>
        [Obsolete(
            "This value only exists so the enum default (0) is not an error. Compare against default(DecodeError) instead."
        )]
        None = 0,

        /// <summary>The input ended before a complete frame was read.</summary>
        Truncated = 1,

        /// <summary>The frame root is not a JSON object (the envelope contract).</summary>
        NotAnObject = 2,

        /// <summary>The envelope carries no <c>type</c> member.</summary>
        MissingType = 3,

        /// <summary>The <c>type</c> member is not a JSON string.</summary>
        TypeNotString = 4,

        /// <summary>The <c>type</c> member is an empty string.</summary>
        EmptyType = 5,

        /// <summary>The <c>data</c> member is present but is not a JSON object (JSON <c>null</c> is tolerated as absent).</summary>
        DataNotObject = 6,

        /// <summary>A malformed JSON token (bad escape, bad number, invalid UTF-8, wrong delimiter, ...).</summary>
        InvalidToken = 7,

        /// <summary>Nesting exceeded <see cref="EnvelopeReader.MaxDepth"/>.</summary>
        DepthExceeded = 8,

        /// <summary>Non-whitespace content follows the envelope object.</summary>
        TrailingContent = 9,

        /// <summary>The binary frame's root is not a MessagePack map.</summary>
        NotAMap = 10,

        /// <summary>The binary map carries a key outside the frame's key set.</summary>
        UnknownField = 11,

        /// <summary>A known binary map key repeats.</summary>
        DuplicateField = 12,

        /// <summary>A required binary map key is absent.</summary>
        MissingField = 13,

        /// <summary>A binary frame value violates its field contract (shape, token, or stamp; a compact frame's zero <c>seq</c>).</summary>
        InvalidFieldValue = 14,

        /// <summary>
        /// The compact frame header names a reserved kind, class <c>11</c>,
        /// or a non-reliable addressed frame.
        /// </summary>
        RefusedHeader = 15,

        /// <summary>A compact frame varint is not in its shortest form or is out of range.</summary>
        InvalidVarint = 16,

        /// <summary>
        /// A game-data codec body did not decode: a <c>zstd</c> or
        /// <c>zstd_stream</c> body that is corrupt, above the decode cap,
        /// or out of its stream, or a batch that does not split. The offset
        /// is the body's first byte. A failed <c>zstd_stream</c> body also
        /// starts a stream recovery: the client asks the sender for a new
        /// reset and drops that sender's stream frames until it arrives.
        /// </summary>
        CodecBody = 17,
    }
}
