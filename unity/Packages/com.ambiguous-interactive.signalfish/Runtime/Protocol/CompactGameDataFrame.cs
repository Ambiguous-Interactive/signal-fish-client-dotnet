#nullable enable
namespace SignalFish.Client.Protocol
{
    using System;
    using System.Buffers;
    using System.Globalization;

    /// <summary>Why a compact game-data frame was refused. No value carries payload bytes.</summary>
    internal enum CompactFrameError : byte
    {
        /// <summary>Sentinel for <c>default(CompactFrameError)</c>; no refusal.</summary>
        [Obsolete(
            "This value only exists so the enum default (0) is not a refusal. Compare against default(CompactFrameError) instead."
        )]
        None = 0,

        /// <summary>The frame has no header byte.</summary>
        Empty = 1,

        /// <summary>The header names a reserved kind (<c>010</c>-<c>111</c>).</summary>
        ReservedKind = 2,

        /// <summary>The header names class <c>11</c>.</summary>
        ReservedClass = 3,

        /// <summary>An addressed frame names a class other than reliable.</summary>
        AddressedNotReliable = 4,

        /// <summary>The frame ends before a required field.</summary>
        Missing = 5,

        /// <summary>The frame ends inside a field's varint.</summary>
        Truncated = 6,

        /// <summary>A field's varint is not in its shortest form.</summary>
        NonMinimal = 7,

        /// <summary>A field's varint is out of the field's range.</summary>
        Overflow = 8,

        /// <summary>A <c>seq</c> or <c>receipt</c> is 0.</summary>
        Zero = 9,

        /// <summary>The codec byte sets one of its three reserved low bits.</summary>
        CodecReservedBits = 10,

        /// <summary>The codec byte names a reserved codec id (2-7).</summary>
        ReservedCodec = 11,

        /// <summary>The codec section resets the stateless <c>zstd</c> codec.</summary>
        ResetOnStatelessCodec = 12,

        /// <summary>A <c>zstd_stream</c> section rides a frame that is not a reliable broadcast.</summary>
        StatefulCodecNotReliableBroadcast = 13,
    }

    /// <summary>A varint field of a compact frame, named in a refusal.</summary>
    internal enum CompactField : byte
    {
        /// <summary>Sentinel for <c>default(CompactField)</c>; the refusal names no field.</summary>
        [Obsolete(
            "This value only exists so the enum default (0) is not a field. Compare against default(CompactField) instead."
        )]
        None = 0,

        /// <summary>The sender's room index (server frames).</summary>
        SenderIndex = 1,

        /// <summary>The sender's relay sequence (server broadcast).</summary>
        Seq = 2,

        /// <summary>The coalescing key (latest class).</summary>
        Key = 3,

        /// <summary>The receipt id (server addressed).</summary>
        Receipt = 4,

        /// <summary>The target's room index (client addressed).</summary>
        TargetIndex = 5,

        /// <summary>The codec byte of the codec section.</summary>
        Codec = 6,

        /// <summary>The reset <c>basis</c> of the codec section.</summary>
        Basis = 7,
    }

    /// <summary>The <c>kind</c> bits of a compact frame header.</summary>
    internal enum CompactFrameKind : byte
    {
        /// <summary>Sentinel for <c>default(CompactFrameKind)</c>; not a kind.</summary>
        [Obsolete(
            "This value only exists so the enum default (0) is not a frame kind. Use Broadcast or Addressed."
        )]
        None = 0,

        /// <summary>Kind <c>000</c>: a room broadcast.</summary>
        Broadcast = 1,

        /// <summary>Kind <c>001</c>: an addressed frame.</summary>
        Addressed = 2,
    }

    /// <summary>
    /// One refused compact frame: the rule, the field it names, the
    /// reserved value (the kind for
    /// <see cref="CompactFrameError.ReservedKind"/>, the codec id for
    /// <see cref="CompactFrameError.ReservedCodec"/>), and the byte offset
    /// where the refusal was detected.
    /// </summary>
    internal readonly struct CompactFrameRefusal
    {
        internal CompactFrameError Error { get; }

        internal CompactField Field { get; }

        internal byte Kind { get; }

        internal int Offset { get; }

        /// <summary>
        /// Gets a value indicating whether the refusal comes from the
        /// codec section (its byte, its rules, or its <c>basis</c>). The
        /// server checks every codec section it relays, so a well-formed
        /// envelope with a bad codec section is a server violation, not
        /// an undecodable frame.
        /// </summary>
        internal bool IsCodecSection =>
            Error == CompactFrameError.CodecReservedBits
            || Error == CompactFrameError.ReservedCodec
            || Error == CompactFrameError.ResetOnStatelessCodec
            || Error == CompactFrameError.StatefulCodecNotReliableBroadcast
            || Field == CompactField.Codec
            || Field == CompactField.Basis;

        internal CompactFrameRefusal(
            CompactFrameError error,
            CompactField field,
            byte kind,
            int offset
        )
        {
            Error = error;
            Field = field;
            Kind = kind;
            Offset = offset;
        }

        /// <summary>The refusal text of the server's reference codec.</summary>
        public override string ToString()
        {
            switch (Error)
            {
                case CompactFrameError.Empty:
                    return "compact frame is empty";
                case CompactFrameError.ReservedKind:
                    return "compact frame kind 0b"
                        + Convert.ToString(Kind, 2).PadLeft(3, '0')
                        + " is reserved";
                case CompactFrameError.ReservedClass:
                    return "compact frame class 11 is refused";
                case CompactFrameError.AddressedNotReliable:
                    return "addressed compact frame must use the reliable class";
                case CompactFrameError.CodecReservedBits:
                    return "compact frame codec byte has a reserved bit set";
                case CompactFrameError.ReservedCodec:
                    return "compact frame codec id "
                        + Kind.ToString(CultureInfo.InvariantCulture)
                        + " is reserved";
                case CompactFrameError.ResetOnStatelessCodec:
                    return "compact frame resets a stateless codec";
                case CompactFrameError.StatefulCodecNotReliableBroadcast:
                    return "a stateful codec needs a reliable broadcast frame";
                case CompactFrameError.Missing:
                    return "compact frame has no " + FieldName(Field);
                case CompactFrameError.Truncated:
                    return "compact frame " + FieldName(Field) + " varint is truncated";
                case CompactFrameError.NonMinimal:
                    return "compact frame "
                        + FieldName(Field)
                        + " varint is not in its shortest form";
                case CompactFrameError.Overflow:
                    return "compact frame " + FieldName(Field) + " varint is out of range";
                case CompactFrameError.Zero:
                    return "compact frame " + FieldName(Field) + " must be at least 1";
                default:
                    return "compact frame accepted";
            }
        }

        /// <summary>
        /// The bounded public reason for a <c>DecodeFailed</c> event: a
        /// short frame is <see cref="DecodeError.Truncated"/>, a header
        /// or codec-section rule is <see cref="DecodeError.RefusedHeader"/>,
        /// a bad varint is <see cref="DecodeError.InvalidVarint"/>, and a
        /// zero stamp is <see cref="DecodeError.InvalidFieldValue"/>.
        /// </summary>
        internal DecodeError ToDecodeError()
        {
            switch (Error)
            {
                case CompactFrameError.ReservedKind:
                case CompactFrameError.ReservedClass:
                case CompactFrameError.AddressedNotReliable:
                case CompactFrameError.CodecReservedBits:
                case CompactFrameError.ReservedCodec:
                case CompactFrameError.ResetOnStatelessCodec:
                case CompactFrameError.StatefulCodecNotReliableBroadcast:
                    return DecodeError.RefusedHeader;
                case CompactFrameError.NonMinimal:
                case CompactFrameError.Overflow:
                    return DecodeError.InvalidVarint;
                case CompactFrameError.Zero:
                    return DecodeError.InvalidFieldValue;
                default:
                    return DecodeError.Truncated;
            }
        }

        private static string FieldName(CompactField field)
        {
            switch (field)
            {
                case CompactField.SenderIndex:
                    return "sender_index";
                case CompactField.Seq:
                    return "seq";
                case CompactField.Key:
                    return "key";
                case CompactField.Receipt:
                    return "receipt";
                case CompactField.TargetIndex:
                    return "target_index";
                case CompactField.Codec:
                    return "codec";
                case CompactField.Basis:
                    return "basis";
                default:
                    return "field";
            }
        }
    }

    /// <summary>
    /// The codec section of a compact frame (signal-fish-server #2057):
    /// one byte <c>codec(3) reset(1) batch(1) reserved(3)</c>, then a
    /// <c>basis</c> varint (u32) when <c>reset</c> is 1. The codec body
    /// fills the rest of the frame. <c>default</c> means the frame has no
    /// codec section.
    /// </summary>
    internal readonly struct CompactCodecSection : IEquatable<CompactCodecSection>
    {
        /// <summary>Largest section: the codec byte and a five-byte <c>basis</c>.</summary>
        internal const int MaxLength = 6;

        private const int IdShift = 5;
        private const byte ResetBit = 0x10;
        private const byte BatchBit = 0x08;
        private const byte ReservedBits = 0x07;

        /// <summary>Gets the codec; <c>default</c> when the frame has no section.</summary>
        internal GameDataCodec Codec { get; }

        /// <summary>Gets a value indicating whether the section starts a new stream (stateful codecs only).</summary>
        internal bool IsReset { get; }

        /// <summary>Gets the reset <c>basis</c>: the highest room index the sender knew (0 unless a reset).</summary>
        internal uint Basis { get; }

        /// <summary>Gets a value indicating whether the decoded body is a batch of messages.</summary>
        internal bool IsBatch { get; }

        /// <summary>Gets a value indicating whether a codec section is present.</summary>
        internal bool IsPresent => Codec != default(GameDataCodec);

        /// <summary>Gets a value indicating whether the codec keeps state from frame to frame.</summary>
        internal bool IsStateful => Codec == GameDataCodec.ZstdStream;

        /// <summary>Gets the byte count of the section on the wire (0 when absent).</summary>
        internal int Length =>
            !IsPresent ? 0
            : IsReset ? 1 + CompactGameDataFrame.VarintLength(Basis)
            : 1;

        private CompactCodecSection(GameDataCodec codec, bool reset, uint basis, bool batch)
        {
            Codec = codec;
            IsReset = reset;
            Basis = reset ? basis : 0;
            IsBatch = batch;
        }

        public static bool operator ==(CompactCodecSection left, CompactCodecSection right) =>
            left.Equals(right);

        public static bool operator !=(CompactCodecSection left, CompactCodecSection right) =>
            !left.Equals(right);

        /// <inheritdoc />
        public bool Equals(CompactCodecSection other) =>
            Codec == other.Codec
            && IsReset == other.IsReset
            && Basis == other.Basis
            && IsBatch == other.IsBatch;

        /// <inheritdoc />
        public override bool Equals(object? obj) =>
            obj is CompactCodecSection other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() => HashCode.Combine(Codec, IsReset, Basis, IsBatch);

        /// <summary>Formats the section for diagnostics.</summary>
        public override string ToString()
        {
            if (!IsPresent)
            {
                return "no codec";
            }

            return GameDataCodecSet.NameOf(Codec)
                + (IsReset ? " reset basis " + Basis.ToString(CultureInfo.InvariantCulture) : "")
                + (IsBatch ? " batch" : "");
        }

        /// <summary>A frame of a stateless codec, or a follow-on frame of a stream.</summary>
        internal static CompactCodecSection Plain(GameDataCodec codec, bool batch = false)
        {
            GameDataCodecSet.IdOf(codec);
            return new CompactCodecSection(codec, false, 0, batch);
        }

        /// <summary>The reset frame that starts a new stream of a stateful codec.</summary>
        /// <exception cref="ArgumentException"><paramref name="codec"/> is stateless.</exception>
        internal static CompactCodecSection Reset(
            GameDataCodec codec,
            uint basis,
            bool batch = false
        )
        {
            if (codec != GameDataCodec.ZstdStream)
            {
                throw new ArgumentException("Only a stateful codec can reset.", nameof(codec));
            }

            return new CompactCodecSection(codec, true, basis, batch);
        }

        /// <summary>The codec byte.</summary>
        internal byte CodecByte()
        {
            return (byte)(
                (GameDataCodecSet.IdOf(Codec) << IdShift)
                | (IsReset ? ResetBit : 0)
                | (IsBatch ? BatchBit : 0)
            );
        }

        /// <summary>
        /// Reads the section at <paramref name="position"/> in the
        /// reference rule order: the codec byte, its reserved bits, a
        /// reserved id, a reset of a stateless codec, the <c>basis</c>,
        /// then a stateful codec outside a reliable broadcast.
        /// </summary>
        internal static bool TryRead(
            ReadOnlySpan<byte> wire,
            ref int position,
            bool reliableBroadcast,
            out CompactCodecSection section,
            out CompactFrameRefusal refusal
        )
        {
            section = default;
            int start = position;
            if (start >= wire.Length)
            {
                refusal = new CompactFrameRefusal(
                    CompactFrameError.Missing,
                    CompactField.Codec,
                    0,
                    start
                );
                return false;
            }

            byte codecByte = wire[start];
            if ((codecByte & ReservedBits) != 0)
            {
                refusal = new CompactFrameRefusal(
                    CompactFrameError.CodecReservedBits,
                    CompactField.Codec,
                    0,
                    start
                );
                return false;
            }

            int id = codecByte >> IdShift;
            if (!GameDataCodecSet.TryFromId(id, out GameDataCodec codec))
            {
                refusal = new CompactFrameRefusal(
                    CompactFrameError.ReservedCodec,
                    CompactField.Codec,
                    (byte)id,
                    start
                );
                return false;
            }

            bool reset = (codecByte & ResetBit) != 0;
            if (reset && codec != GameDataCodec.ZstdStream)
            {
                refusal = new CompactFrameRefusal(
                    CompactFrameError.ResetOnStatelessCodec,
                    CompactField.Codec,
                    0,
                    start
                );
                return false;
            }

            int next = start + 1;
            uint basis = 0;
            if (
                reset
                && !CompactGameDataFrame.TryReadSectionU32(
                    wire,
                    ref next,
                    CompactField.Basis,
                    out basis,
                    out refusal
                )
            )
            {
                return false;
            }

            if (codec == GameDataCodec.ZstdStream && !reliableBroadcast)
            {
                refusal = new CompactFrameRefusal(
                    CompactFrameError.StatefulCodecNotReliableBroadcast,
                    CompactField.Codec,
                    0,
                    start
                );
                return false;
            }

            section = new CompactCodecSection(codec, reset, basis, (codecByte & BatchBit) != 0);
            position = next;
            refusal = default;
            return true;
        }

        /// <summary>Writes the section at the start of <paramref name="destination"/>; returns the byte count.</summary>
        internal int Write(Span<byte> destination)
        {
            if (!IsPresent)
            {
                return 0;
            }

            destination[0] = CodecByte();
            return IsReset ? 1 + CompactGameDataFrame.WriteVarint(destination.Slice(1), Basis) : 1;
        }
    }

    /// <summary>
    /// One compact game-data frame (signal-fish-server #2049): a WebSocket
    /// binary message whose header byte is <c>X(1) kind(3) enc(2)
    /// class(2)</c>, followed by shortest-form unsigned LEB128 varints and
    /// the payload (the rest of the message, possibly empty, never read).
    /// A server frame carries <c>sender_index</c> and <c>seq</c> (broadcast)
    /// or <c>receipt</c> (addressed); a client frame carries only the
    /// <c>key</c> (latest) or the <c>target_index</c> (addressed). With
    /// the header's X bit set (issue #174), a codec section
    /// (<see cref="CompactCodecSection"/>) follows the envelope varints,
    /// and the rest of the message is the codec body instead of the
    /// payload. The framing never decodes the body.
    /// </summary>
    internal readonly struct CompactGameDataFrame
    {
        /// <summary>Largest server envelope: header, two u32 and one u64 varint.</summary>
        internal const int ServerEnvelopeMaxLength = 21;

        /// <summary>Largest client envelope: header and one u32 varint.</summary>
        internal const int ClientEnvelopeMaxLength = 6;

        private const byte CodecBitMask = 0x80;
        private const int KindBroadcast = 0;
        private const int KindAddressed = 1;
        private const int ClassReliable = 0;
        private const int ClassLatest = 1;
        private const int ClassVolatile = 2;
        private const int ClassRefused = 3;
        private const int U32MaxLength = 5;
        private const byte U32LastByteMax = 0x0f;
        private const int U64MaxLength = 10;
        private const byte U64LastByteMax = 0x01;

        /// <summary>Gets whether the frame is a room broadcast or addressed.</summary>
        internal CompactFrameKind Kind { get; }

        /// <summary>Gets the payload's encoding (the header's <c>enc</c>).</summary>
        internal GameDataFormatToken Encoding { get; }

        /// <summary>Gets the delivery class (always reliable when addressed).</summary>
        internal GameDataClass Class { get; }

        /// <summary>Gets the coalescing key; 0 unless the class is latest.</summary>
        internal uint Key { get; }

        /// <summary>
        /// Gets the <c>sender_index</c> of a server frame, or the
        /// <c>target_index</c> of a client addressed frame (0 on a client
        /// broadcast).
        /// </summary>
        internal uint Index { get; }

        /// <summary>
        /// Gets the <c>seq</c> of a server broadcast or the <c>receipt</c>
        /// of a server addressed frame (0 on a client frame).
        /// </summary>
        internal ulong Sequence { get; }

        /// <summary>
        /// Gets the payload, or the codec body when the frame has a codec
        /// section: a slice of the decoded frame.
        /// </summary>
        internal ReadOnlyMemory<byte> Payload => _payload;

        /// <summary>Gets the codec section; <c>default</c> (absent) unless the header's X bit is set.</summary>
        internal CompactCodecSection Codec => _codec;

        /// <summary>Gets a value indicating whether the frame has a codec section.</summary>
        internal bool HasCodec => _codec.IsPresent;

        /// <summary>Gets the byte count of the server form of this frame.</summary>
        internal int ServerLength =>
            1
            + VarintLength(Index)
            + VarintLength(Sequence)
            + KeyLength
            + _codec.Length
            + _payload.Length;

        /// <summary>Gets the byte count of the client form of this frame.</summary>
        internal int ClientLength =>
            Kind == CompactFrameKind.Addressed
                ? 1 + VarintLength(Index) + _codec.Length + _payload.Length
                : 1 + KeyLength + _codec.Length + _payload.Length;

        private int KeyLength => Class == GameDataClass.Latest ? VarintLength(Key) : 0;

        private readonly ReadOnlyMemory<byte> _payload;
        private readonly CompactCodecSection _codec;

        private CompactGameDataFrame(
            CompactFrameKind kind,
            GameDataFormatToken encoding,
            GameDataClass classification,
            uint key,
            uint index,
            ulong sequence,
            ReadOnlyMemory<byte> payload,
            CompactCodecSection codec = default
        )
        {
            Kind = kind;
            Encoding = encoding;
            Class = classification;
            Key = classification == GameDataClass.Latest ? key : 0;
            Index = index;
            Sequence = sequence;
            _payload = payload;
            _codec = codec;
        }

        /// <summary>Formats the frame shape for diagnostics; never the payload bytes.</summary>
        public override string ToString()
        {
            return Kind
                + " "
                + BinaryGameDataFrame.WireToken(Encoding)
                + " "
                + Class
                + " index "
                + Index.ToString(CultureInfo.InvariantCulture)
                + " sequence "
                + Sequence.ToString(CultureInfo.InvariantCulture)
                + " key "
                + Key.ToString(CultureInfo.InvariantCulture)
                + (HasCodec ? " " + _codec : "")
                + " ("
                + _payload.Length.ToString(CultureInfo.InvariantCulture)
                + (HasCodec ? " body bytes)" : " payload bytes)");
        }

        /// <summary>A server → client room broadcast.</summary>
        internal static CompactGameDataFrame ServerBroadcast(
            GameDataFormatToken encoding,
            GameDataClass classification,
            uint key,
            uint senderIndex,
            ulong seq,
            ReadOnlyMemory<byte> payload
        )
        {
            RequireEncoding(encoding);
            RequireClass(classification);
            return new CompactGameDataFrame(
                CompactFrameKind.Broadcast,
                encoding,
                classification,
                key,
                senderIndex,
                seq,
                payload
            );
        }

        /// <summary>A server → client addressed frame (always reliable).</summary>
        internal static CompactGameDataFrame ServerAddressed(
            GameDataFormatToken encoding,
            uint senderIndex,
            ulong receipt,
            ReadOnlyMemory<byte> payload
        )
        {
            RequireEncoding(encoding);
            return new CompactGameDataFrame(
                CompactFrameKind.Addressed,
                encoding,
                GameDataClass.Reliable,
                0,
                senderIndex,
                receipt,
                payload
            );
        }

        /// <summary>A client → server room broadcast.</summary>
        internal static CompactGameDataFrame ClientBroadcast(
            GameDataFormatToken encoding,
            GameDataClass classification,
            uint key,
            ReadOnlyMemory<byte> payload
        )
        {
            RequireEncoding(encoding);
            RequireClass(classification);
            return new CompactGameDataFrame(
                CompactFrameKind.Broadcast,
                encoding,
                classification,
                key,
                0,
                0,
                payload
            );
        }

        /// <summary>A client → server addressed frame (always reliable).</summary>
        internal static CompactGameDataFrame ClientAddressed(
            GameDataFormatToken encoding,
            uint targetIndex,
            ReadOnlyMemory<byte> payload
        )
        {
            RequireEncoding(encoding);
            return new CompactGameDataFrame(
                CompactFrameKind.Addressed,
                encoding,
                GameDataClass.Reliable,
                0,
                targetIndex,
                0,
                payload
            );
        }

        /// <summary>
        /// This frame with a codec section: <paramref name="body"/>
        /// replaces the payload. A <c>zstd_stream</c> section needs a
        /// reliable broadcast.
        /// </summary>
        /// <exception cref="ArgumentException">The section does not fit the frame shape.</exception>
        internal CompactGameDataFrame WithCodec(
            CompactCodecSection codec,
            ReadOnlyMemory<byte> body
        )
        {
            if (!codec.IsPresent)
            {
                throw new ArgumentException("A codec section names a codec.", nameof(codec));
            }

            if (
                codec.IsStateful
                && (Kind != CompactFrameKind.Broadcast || Class != GameDataClass.Reliable)
            )
            {
                throw new ArgumentException(
                    "A stateful codec needs a reliable broadcast frame.",
                    nameof(codec)
                );
            }

            return new CompactGameDataFrame(
                Kind,
                Encoding,
                Class,
                Key,
                Index,
                Sequence,
                body,
                codec
            );
        }

        /// <summary>
        /// Decodes one server → client frame. The payload is a slice of
        /// <paramref name="wire"/>. Checks the framing only: the caller
        /// refuses an addressed frame it did not negotiate and an unknown
        /// <c>sender_index</c>.
        /// </summary>
        internal static bool TryDecodeServer(
            ReadOnlyMemory<byte> wire,
            out CompactGameDataFrame frame,
            out CompactFrameRefusal refusal
        )
        {
            frame = default;
            ReadOnlySpan<byte> span = wire.Span;
            if (
                !TryReadHeader(
                    span,
                    out CompactFrameKind kind,
                    out GameDataFormatToken encoding,
                    out GameDataClass classification,
                    out bool hasCodec,
                    out refusal
                )
            )
            {
                return false;
            }

            int position = 1;
            if (
                !TryReadU32(
                    span,
                    ref position,
                    CompactField.SenderIndex,
                    out uint index,
                    out refusal
                )
            )
            {
                return false;
            }

            CompactField sequenceField =
                kind == CompactFrameKind.Addressed ? CompactField.Receipt : CompactField.Seq;
            int sequenceStart = position;
            if (
                !TryReadVarint(
                    span,
                    ref position,
                    sequenceField,
                    U64MaxLength,
                    U64LastByteMax,
                    out ulong sequence,
                    out refusal
                )
            )
            {
                return false;
            }

            if (sequence == 0)
            {
                refusal = new CompactFrameRefusal(
                    CompactFrameError.Zero,
                    sequenceField,
                    0,
                    sequenceStart
                );
                return false;
            }

            uint key = 0;
            if (
                classification == GameDataClass.Latest
                && !TryReadU32(span, ref position, CompactField.Key, out key, out refusal)
            )
            {
                return false;
            }

            CompactCodecSection codec = default;
            if (
                hasCodec
                && !CompactCodecSection.TryRead(
                    span,
                    ref position,
                    IsReliableBroadcast(kind, classification),
                    out codec,
                    out refusal
                )
            )
            {
                return false;
            }

            frame = new CompactGameDataFrame(
                kind,
                encoding,
                classification,
                key,
                index,
                sequence,
                wire.Slice(position),
                codec
            );
            return true;
        }

        /// <summary>
        /// Decodes one client → server frame (the reference direction for
        /// the golden tests and the fuzz lane). The payload is a slice of
        /// <paramref name="wire"/>.
        /// </summary>
        internal static bool TryDecodeClient(
            ReadOnlyMemory<byte> wire,
            out CompactGameDataFrame frame,
            out CompactFrameRefusal refusal
        )
        {
            frame = default;
            ReadOnlySpan<byte> span = wire.Span;
            if (
                !TryReadHeader(
                    span,
                    out CompactFrameKind kind,
                    out GameDataFormatToken encoding,
                    out GameDataClass classification,
                    out bool hasCodec,
                    out refusal
                )
            )
            {
                return false;
            }

            int position = 1;
            uint index = 0;
            uint key = 0;
            if (kind == CompactFrameKind.Addressed)
            {
                if (
                    !TryReadU32(
                        span,
                        ref position,
                        CompactField.TargetIndex,
                        out index,
                        out refusal
                    )
                )
                {
                    return false;
                }
            }
            else if (
                classification == GameDataClass.Latest
                && !TryReadU32(span, ref position, CompactField.Key, out key, out refusal)
            )
            {
                return false;
            }

            CompactCodecSection codec = default;
            if (
                hasCodec
                && !CompactCodecSection.TryRead(
                    span,
                    ref position,
                    IsReliableBroadcast(kind, classification),
                    out codec,
                    out refusal
                )
            )
            {
                return false;
            }

            frame = new CompactGameDataFrame(
                kind,
                encoding,
                classification,
                key,
                index,
                0,
                wire.Slice(position),
                codec
            );
            return true;
        }

        /// <summary>The shortest unsigned LEB128 byte count of <paramref name="value"/> (1-10).</summary>
        internal static int VarintLength(ulong value)
        {
            int length = 1;
            ulong rest = value >> 7;
            while (rest != 0)
            {
                length++;
                rest >>= 7;
            }

            return length;
        }

        /// <summary>
        /// Appends the server form of this frame. A <c>seq</c> or
        /// <c>receipt</c> of 0 is refused, and nothing is written.
        /// </summary>
        internal bool TryEncodeServer(
            IBufferWriter<byte> destination,
            out CompactFrameRefusal refusal
        )
        {
            if (Sequence == 0)
            {
                refusal = new CompactFrameRefusal(
                    CompactFrameError.Zero,
                    Kind == CompactFrameKind.Addressed ? CompactField.Receipt : CompactField.Seq,
                    0,
                    0
                );
                return false;
            }

            int length = ServerLength;
            Span<byte> span = destination.GetSpan(length);
            int position = 0;
            span[position++] = HeaderByte();
            position += WriteVarint(span.Slice(position), Index);
            position += WriteVarint(span.Slice(position), Sequence);
            if (Class == GameDataClass.Latest)
            {
                position += WriteVarint(span.Slice(position), Key);
            }

            position += _codec.Write(span.Slice(position));
            _payload.Span.CopyTo(span.Slice(position));
            destination.Advance(length);
            refusal = default;
            return true;
        }

        /// <summary>Appends the client form of this frame.</summary>
        internal void EncodeClient(IBufferWriter<byte> destination)
        {
            int length = ClientLength;
            WriteClient(destination.GetSpan(length));
            destination.Advance(length);
        }

        /// <summary>
        /// Writes the client form of this frame at the start of
        /// <paramref name="destination"/> (at least
        /// <see cref="ClientLength"/> bytes) and returns the byte count.
        /// </summary>
        internal int WriteClient(Span<byte> destination)
        {
            int position = 0;
            destination[position++] = HeaderByte();
            if (Kind == CompactFrameKind.Addressed)
            {
                position += WriteVarint(destination.Slice(position), Index);
            }
            else if (Class == GameDataClass.Latest)
            {
                position += WriteVarint(destination.Slice(position), Key);
            }

            position += _codec.Write(destination.Slice(position));
            _payload.Span.CopyTo(destination.Slice(position));
            return position + _payload.Length;
        }

        /// <summary>
        /// Reads a u32 varint of the codec section (the <c>basis</c>).
        /// </summary>
        internal static bool TryReadSectionU32(
            ReadOnlySpan<byte> wire,
            ref int position,
            CompactField field,
            out uint value,
            out CompactFrameRefusal refusal
        )
        {
            return TryReadU32(wire, ref position, field, out value, out refusal);
        }

        /// <summary>Writes the shortest unsigned LEB128 form; returns the byte count.</summary>
        internal static int WriteVarint(Span<byte> destination, ulong value)
        {
            int position = 0;
            ulong rest = value;
            while (rest >= 0x80)
            {
                destination[position++] = (byte)((rest & 0x7f) | 0x80);
                rest >>= 7;
            }

            destination[position++] = (byte)rest;
            return position;
        }

        private static void RequireEncoding(GameDataFormatToken encoding)
        {
            if (encoding < GameDataFormatToken.Json || encoding > GameDataFormatToken.Protobuf)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(encoding),
                    "A compact frame needs one of the four game-data encodings."
                );
            }
        }

        private static void RequireClass(GameDataClass classification)
        {
            if (
                classification != GameDataClass.Reliable
                && classification != GameDataClass.Latest
                && classification != GameDataClass.Volatile
            )
            {
                throw new ArgumentOutOfRangeException(
                    nameof(classification),
                    "A compact frame needs the Reliable, Latest, or Volatile class."
                );
            }
        }

        private static bool IsReliableBroadcast(CompactFrameKind kind, GameDataClass classification)
        {
            return kind == CompactFrameKind.Broadcast && classification == GameDataClass.Reliable;
        }

        /// <summary>
        /// Splits off the header byte and checks every header rule in the
        /// reference order: a reserved kind wins over class 11, and class
        /// 11 over the addressed rule. The X bit (a codec section follows
        /// the envelope) is reported, not refused: the caller refuses a
        /// codec frame its connection did not negotiate.
        /// </summary>
        private static bool TryReadHeader(
            ReadOnlySpan<byte> wire,
            out CompactFrameKind kind,
            out GameDataFormatToken encoding,
            out GameDataClass classification,
            out bool hasCodec,
            out CompactFrameRefusal refusal
        )
        {
            kind = default;
            encoding = default;
            classification = default;
            hasCodec = false;
            if (wire.IsEmpty)
            {
                refusal = new CompactFrameRefusal(CompactFrameError.Empty, default, 0, 0);
                return false;
            }

            byte header = wire[0];
            int kindBits = (header >> 4) & 0b111;
            int classBits = header & 0b11;
            if (kindBits != KindBroadcast && kindBits != KindAddressed)
            {
                refusal = new CompactFrameRefusal(
                    CompactFrameError.ReservedKind,
                    default,
                    (byte)kindBits,
                    0
                );
                return false;
            }

            if (classBits == ClassRefused)
            {
                refusal = new CompactFrameRefusal(CompactFrameError.ReservedClass, default, 0, 0);
                return false;
            }

            if (kindBits == KindAddressed && classBits != ClassReliable)
            {
                refusal = new CompactFrameRefusal(
                    CompactFrameError.AddressedNotReliable,
                    default,
                    0,
                    0
                );
                return false;
            }

            hasCodec = (header & CodecBitMask) != 0;
            kind =
                kindBits == KindAddressed ? CompactFrameKind.Addressed : CompactFrameKind.Broadcast;
            encoding = (GameDataFormatToken)(((header >> 2) & 0b11) + 1);
            classification =
                classBits == ClassLatest ? GameDataClass.Latest
                : classBits == ClassVolatile ? GameDataClass.Volatile
                : GameDataClass.Reliable;
            refusal = default;
            return true;
        }

        private static bool TryReadU32(
            ReadOnlySpan<byte> wire,
            ref int position,
            CompactField field,
            out uint value,
            out CompactFrameRefusal refusal
        )
        {
            bool read = TryReadVarint(
                wire,
                ref position,
                field,
                U32MaxLength,
                U32LastByteMax,
                out ulong wide,
                out refusal
            );
            value = (uint)wide;
            return read;
        }

        /// <summary>
        /// Reads one shortest-form unsigned LEB128 varint of at most
        /// <paramref name="maxLength"/> bytes whose last byte is at most
        /// <paramref name="lastByteMax"/>, so the value always fits the
        /// field. A terminal zero byte after the first byte is a longer
        /// form of a shorter value and is refused.
        /// </summary>
        private static bool TryReadVarint(
            ReadOnlySpan<byte> wire,
            ref int position,
            CompactField field,
            int maxLength,
            byte lastByteMax,
            out ulong value,
            out CompactFrameRefusal refusal
        )
        {
            value = 0;
            int start = position;
            if (start >= wire.Length)
            {
                refusal = new CompactFrameRefusal(CompactFrameError.Missing, field, 0, start);
                return false;
            }

            for (int index = 0; index < maxLength && start + index < wire.Length; index++)
            {
                byte current = wire[start + index];
                if (index + 1 == maxLength && current > lastByteMax)
                {
                    value = 0;
                    refusal = new CompactFrameRefusal(
                        CompactFrameError.Overflow,
                        field,
                        0,
                        start + index
                    );
                    return false;
                }

                value |= (ulong)(current & 0x7f) << (7 * index);
                if ((current & 0x80) == 0)
                {
                    if (current == 0 && index > 0)
                    {
                        value = 0;
                        refusal = new CompactFrameRefusal(
                            CompactFrameError.NonMinimal,
                            field,
                            0,
                            start + index
                        );
                        return false;
                    }

                    position = start + index + 1;
                    refusal = default;
                    return true;
                }
            }

            value = 0;
            refusal = new CompactFrameRefusal(
                CompactFrameError.Truncated,
                field,
                0,
                Math.Min(start + maxLength, wire.Length)
            );
            return false;
        }

        private byte HeaderByte()
        {
            int kindBits = Kind == CompactFrameKind.Addressed ? KindAddressed : KindBroadcast;
            int encodingBits = (int)Encoding - 1;
            int classBits =
                Class == GameDataClass.Latest ? ClassLatest
                : Class == GameDataClass.Volatile ? ClassVolatile
                : ClassReliable;
            int codecBit = HasCodec ? CodecBitMask : 0;
            return (byte)(codecBit | (kindBits << 4) | (encodingBits << 2) | classBits);
        }
    }
}
