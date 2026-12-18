#nullable enable
namespace SignalFish.Client.V3
{
    using System;
    using System.Collections.Generic;
    using System.Text;
    using SignalFish.Client.Protocol;

    /// <summary>What became of one codec frame's body.</summary>
    internal enum CodecDecodeOutcome : byte
    {
        /// <summary>Sentinel for <c>default(CodecDecodeOutcome)</c>.</summary>
        [Obsolete(
            "This value only exists so the enum default (0) is not an outcome. Compare against default(CodecDecodeOutcome) instead."
        )]
        None = 0,

        /// <summary>The body decoded: one message, or a batch's messages in order.</summary>
        Messages = 1,

        /// <summary>
        /// A <c>zstd_stream</c> frame during a recovery, or of an ended
        /// incarnation whose stream this client no longer holds: dropped
        /// without an event until the sender's next reset frame.
        /// </summary>
        Ignored = 2,

        /// <summary>The body (or its batch) did not decode.</summary>
        Failed = 3,
    }

    /// <summary>
    /// Helpers of the <c>game_data_codecs</c> negotiation: the SDK-owned
    /// handshake tokens (<c>compact_game_data</c> and
    /// <c>game_data_codecs</c>) and the <c>GameDataCodecResyncRequested</c>
    /// payload.
    /// </summary>
    internal static class GameDataCodecNegotiation
    {
        /// <summary>Whether <paramref name="tokens"/> holds <paramref name="token"/> (ordinal).</summary>
        internal static bool Contains(IReadOnlyList<string> tokens, string token)
        {
            for (int i = 0; i < tokens.Count; i++)
            {
                if (string.Equals(tokens[i], token, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// The handshake as the wire carries it (#182). With
        /// <paramref name="compactEnabled"/>, a handshake that asks for
        /// protocol v3 or higher requests <c>compact_game_data</c>, and a
        /// handshake that lists it keeps it; without, the token is removed.
        /// A handshake without a protocol version or below v3 gets no new
        /// token, so the v2 floor bytes never change. With
        /// <c>compact_game_data</c> requested, a protocol request of v3 or
        /// the server default, and <paramref name="codecsEnabled"/>, the
        /// <c>game_data_codecs</c> token is added (the writer then lists the
        /// codec ids); otherwise it is removed. Codecs ride compact frames,
        /// so they are never requested alone. A server that does not echo a
        /// token leaves the connection on its v3 frames.
        /// </summary>
        internal static AuthenticateMessage ApplyRequest(
            in AuthenticateMessage message,
            bool compactEnabled,
            bool codecsEnabled
        )
        {
            IReadOnlyList<string>? requested = message.RequestedCapabilities;
            bool compactListed =
                requested is not null
                && Contains(requested, SignalFishClientInfo.CompactGameDataCapability);
            bool wantCompact =
                compactEnabled
                && (compactListed || message.ProtocolVersion.GetValueOrDefault() >= 3);
            bool wantCodecs =
                codecsEnabled
                && wantCompact
                && (
                    !message.ProtocolVersion.HasValue
                    || message.ProtocolVersion.GetValueOrDefault() >= 3
                );
            bool codecsListed =
                requested is not null
                && Contains(requested, SignalFishClientInfo.GameDataCodecsCapability);
            if (wantCompact == compactListed && wantCodecs == codecsListed)
            {
                return message;
            }

            int count = requested is null ? 0 : requested.Count;
            List<string> tokens = new List<string>(count + 2);
            for (int i = 0; i < count; i++)
            {
                string token = requested![i];
                bool dropped =
                    string.Equals(
                        token,
                        SignalFishClientInfo.GameDataCodecsCapability,
                        StringComparison.Ordinal
                    )
                    || (
                        !wantCompact
                        && string.Equals(
                            token,
                            SignalFishClientInfo.CompactGameDataCapability,
                            StringComparison.Ordinal
                        )
                    );
                if (!dropped)
                {
                    tokens.Add(token);
                }
            }

            if (wantCompact && !compactListed)
            {
                tokens.Add(SignalFishClientInfo.CompactGameDataCapability);
            }

            if (wantCodecs)
            {
                tokens.Add(SignalFishClientInfo.GameDataCodecsCapability);
            }

            return new AuthenticateMessage(
                message.AppId,
                message.SdkVersion,
                message.Platform,
                message.GameDataFormat,
                message.ProtocolVersion,
                message.SupportedTransports,
                message.SupportedTopologies,
                tokens,
                message.ConnectToken
            );
        }

        /// <summary>Decodes a <c>GameDataCodecResyncRequested</c> payload: <c>{"by": u32}</c>.</summary>
        internal static bool TryDecodeResyncRequested(ReadOnlyMemory<byte> data, out uint by)
        {
            by = 0;
            JsonScanner scanner = new JsonScanner(data.Span);
            JsonMemberState state = scanner.BeginObject();
            bool bySeen = false;
            while (state == JsonMemberState.Member)
            {
                state = scanner.ScanMember(out Range keyRaw, out Range valueRaw);
                if (state != JsonMemberState.Member)
                {
                    return false;
                }

                if (scanner.KeyIs(keyRaw, "by"))
                {
                    if (bySeen || !scanner.TryReadUInt32(valueRaw, out by))
                    {
                        return false;
                    }

                    bySeen = true;
                }

                state = scanner.EndMember();
            }

            return state == JsonMemberState.EndObject && bySeen;
        }
    }

    /// <summary>
    /// The game-data codec state of one connection (signal-fish-server
    /// #2057, client issue #174), mirroring the Rust SDK's
    /// <c>game_data_codecs</c> module: the accepted codecs, the room view
    /// that selects a codec for each binary send, the per-connection
    /// <c>zstd_stream</c> encoder and its reset triggers, one stream
    /// decoder per sender incarnation, and the stream recoveries with
    /// their <c>GameDataCodecResync</c> requests.
    /// </summary>
    /// <remarks>
    /// Not thread-safe: the owning driver calls it from its one loop (the
    /// async client under its gate). A send is framed when the transport
    /// takes it, so the codec choice always matches the room at transfer
    /// and no framed frame waits for re-framing (the Rust SDK's staged
    /// re-framing has no counterpart here).
    /// </remarks>
    internal sealed class GameDataCodecs : IDisposable
    {
        /// <summary>
        /// One other room member, player or spectator, as the codec
        /// selection sees it. A member without the codec fields has no
        /// codec.
        /// </summary>
        private readonly struct Member
        {
            internal uint? Index { get; }

            internal GameDataCodecSet Codecs { get; }

            internal GameDataFormatToken? Format { get; }

            internal Member(uint? index, GameDataCodecSet codecs, GameDataFormatToken? format)
            {
                Index = index;
                Codecs = codecs;
                Format = format;
            }

            internal static Member Of(in PlayerInfo player)
            {
                return new Member(
                    player.SenderIndex,
                    player.GameDataCodecs.GetValueOrDefault(),
                    FormatOf(player.GameDataFormat)
                );
            }

            internal static Member Of(in SpectatorInfo spectator)
            {
                return new Member(
                    spectator.SenderIndex,
                    spectator.GameDataCodecs.GetValueOrDefault(),
                    FormatOf(spectator.GameDataFormat)
                );
            }

            private static GameDataFormatToken? FormatOf(string? token)
            {
                if (
                    token is not null
                    && BinaryGameDataFrame.TryReadToken(
                        Encoding.ASCII.GetBytes(token),
                        out GameDataFormatToken format
                    )
                )
                {
                    return format;
                }

                return null;
            }
        }

        /// <summary>The codec state of one sender incarnation (room index).</summary>
        private sealed class SenderStream
        {
            internal ZstdStreamDecoder? Decoder { get; set; }

            /// <summary>Gets or sets the <c>seq</c> of the reset frame that started the decoder's stream.</summary>
            internal ulong ResetSeq { get; set; }

            /// <summary>Gets or sets a value indicating whether a recovery runs.</summary>
            internal bool InRecovery { get; set; }

            /// <summary>
            /// Gets or sets when the driver sent the last
            /// <c>GameDataCodecResync</c>; null while a request waits in
            /// the outbox.
            /// </summary>
            internal long? RequestedAt { get; set; }

            /// <summary>
            /// Gets or sets a value indicating whether the incarnation
            /// ended (left or superseded): no new recovery starts, while a
            /// healthy decoder still decodes its trailing frames.
            /// </summary>
            internal bool Ended { get; set; }

            internal bool HoldsStream => Decoder is not null && Decoder.HasStream;

            internal void DropStream()
            {
                Decoder?.Dispose();
                Decoder = null;
                ResetSeq = 0;
            }
        }

        /// <summary>A stream recovery repeats its request after this long without the sender's reset.</summary>
        internal const long ResyncRetryMilliseconds = 1000;

        /// <summary>The smallest payload worth a <c>zstd_stream</c> body.</summary>
        internal const int MinStreamPayload = 16;

        /// <summary>The smallest payload worth a <c>zstd</c> body.</summary>
        internal const int MinZstdPayload = 64;

        /// <summary>The decode cap when <c>ProtocolInfo</c> names no <c>max_outbound_message_size</c>.</summary>
        internal const int DefaultDecodeCap = 8 * 1024 * 1024;

        /// <summary>
        /// The server's binary game-data payload cap when
        /// <c>ProtocolInfo</c> names no <c>game_data_limits</c> entry for
        /// the format: the default <c>security.max_message_size</c>.
        /// </summary>
        internal const int DefaultServerPayloadCap = 64 * 1024;

        /// <summary>
        /// The most bytes that a compact broadcast frame adds to its codec
        /// body: the header byte, a <c>latest</c> key varint (at most 5
        /// bytes), the codec byte, a reset basis varint (at most 5 bytes),
        /// and a 16-byte compact tag. This is the Rust SDK's
        /// <c>MAX_COMPACT_FRAME_OVERHEAD</c>.
        /// </summary>
        internal const int MaxCompactFrameOverhead = 28;

        /// <summary>
        /// The largest frame that every SDK's transports send: Godot's
        /// <c>WebSocketPeer</c> keeps a 65,535-byte outbound buffer. The
        /// Rust SDK keeps a stream body or a batch within this bound
        /// whatever cap the server advertises (<c>PORTABLE_MAX_FRAME</c>);
        /// this SDK applies the same bound, so a payload takes the same
        /// codec path in every SDK.
        /// </summary>
        internal const int PortableMaxFrame = 65_534;

        /// <summary>Gets a value indicating whether this connection negotiated <c>game_data_codecs</c>.</summary>
        internal bool IsNegotiated => !_accepted.IsEmpty;

        /// <summary>Gets the codecs <c>ProtocolInfo.game_data_codecs</c> accepted (empty unless negotiated).</summary>
        internal GameDataCodecSet Accepted => _accepted;

        /// <summary>Gets a value indicating whether the next <c>zstd_stream</c> frame must reset (tests).</summary>
        internal bool StreamNeedsReset => _streamNeedsReset;

        /// <summary>Gets the number of sender incarnations with codec state (tests).</summary>
        internal int TrackedSenders => _senders.Count;

        /// <summary>Gets the number of queued resync requests (tests).</summary>
        internal int PendingResyncs => _outbox.Count;

        /// <summary>Gets the basis the next reset frame would carry (tests).</summary>
        internal uint CurrentResetBasis => ResetBasis();

        private readonly Dictionary<Guid, Member> _members = new Dictionary<Guid, Member>();
        private readonly SortedDictionary<uint, SenderStream> _senders =
            new SortedDictionary<uint, SenderStream>();
        private readonly List<uint> _outbox = new List<uint>();
        private readonly List<uint> _scratch = new List<uint>();
        private GameDataCodecSet _accepted;
        private Guid? _ownId;
        private uint? _highestIndex;
        private ZstdStreamEncoder? _streamEncoder;
        private ZstdBodyEncoder? _zstdEncoder;
        private ZstdBodyDecoder? _zstdDecoder;
        private bool _streamNeedsReset;
        private uint? _resyncBasis;
        private uint? _framedResyncBasis;

        /// <summary>Releases every encoder and decoder.</summary>
        public void Dispose()
        {
            ClearConnection();
        }

        /// <summary>Formats the state for diagnostics.</summary>
        public override string ToString()
        {
            StringBuilder text = new StringBuilder("GameDataCodecs(accepted ");
            text.Append(_accepted)
                .Append(", members ")
                .Append(_members.Count)
                .Append(", senders ")
                .Append(_senders.Count)
                .Append(", outbox ")
                .Append(_outbox.Count)
                .Append(_streamNeedsReset ? ", reset pending)" : ")");
            return text.ToString();
        }

        /// <summary>Records the accepted codecs of a negotiated connection.</summary>
        internal void Negotiate(GameDataCodecSet accepted)
        {
            _accepted = accepted;
            _streamNeedsReset = true;
        }

        /// <summary>Forgets everything at the end of a connection.</summary>
        internal void ClearConnection()
        {
            _accepted = GameDataCodecSet.Empty;
            ClearView();
            ClearSenders();
            _streamEncoder?.Dispose();
            _streamEncoder = null;
            _zstdEncoder?.Dispose();
            _zstdEncoder = null;
            _zstdDecoder?.Dispose();
            _zstdDecoder = null;
            _streamNeedsReset = false;
            _resyncBasis = null;
            _framedResyncBasis = null;
        }

        /// <summary>
        /// A room snapshot (<c>RoomJoined</c>, <c>Reconnected</c>,
        /// <c>SpectatorJoined</c>) replaces the view, clears every
        /// decoder, and makes the next stream frame a reset.
        /// </summary>
        internal void EnterRoom(
            Guid ownId,
            IReadOnlyList<PlayerInfo>? players,
            IReadOnlyList<SpectatorInfo>? spectators
        )
        {
            if (!IsNegotiated)
            {
                return;
            }

            ClearView();
            _ownId = ownId;
            int playerCount = players?.Count ?? 0;
            for (int i = 0; i < playerCount; i++)
            {
                PlayerInfo player = players![i];
                Upsert(player.Id, Member.Of(player));
            }

            int spectatorCount = spectators?.Count ?? 0;
            for (int i = 0; i < spectatorCount; i++)
            {
                SpectatorInfo spectator = spectators![i];
                Upsert(spectator.Id, Member.Of(spectator));
            }

            ClearSenders();
            _streamNeedsReset = true;
            _resyncBasis = null;
            _framedResyncBasis = null;
        }

        /// <summary>A room or spectator exit clears the room state.</summary>
        internal void LeaveRoom()
        {
            ClearView();
            ClearSenders();
            _streamNeedsReset = true;
            _resyncBasis = null;
            _framedResyncBasis = null;
        }

        /// <summary><c>PlayerJoined</c>: a codec member makes the next stream frame a reset.</summary>
        internal void PlayerJoined(in PlayerInfo player)
        {
            if (IsNegotiated && Upsert(player.Id, Member.Of(player)))
            {
                _streamNeedsReset = true;
            }
        }

        /// <summary>
        /// <c>PlayerReconnected</c>: the new incarnation replaces the old
        /// one, whose recovery (if any) ends. A codec member makes the
        /// next stream frame a reset. Without a player snapshot the new
        /// incarnation's codecs are unknown, so it counts as a member
        /// without codecs.
        /// </summary>
        internal void PlayerReconnected(
            Guid playerId,
            uint? senderIndex,
            PlayerInfo? player,
            uint? oldIndex
        )
        {
            if (!IsNegotiated)
            {
                return;
            }

            if (oldIndex.HasValue && oldIndex != senderIndex)
            {
                EndIncarnation(oldIndex.GetValueOrDefault());
            }

            Member member = player.HasValue
                ? Member.Of(player.GetValueOrDefault())
                : new Member(senderIndex, GameDataCodecSet.Empty, null);
            if (Upsert(playerId, member))
            {
                _streamNeedsReset = true;
            }
        }

        /// <summary>
        /// <c>PlayerLeft</c> of the incarnation with sender index
        /// <paramref name="index"/>: the member no longer counts in the
        /// selection, and the incarnation's recovery ends. Its decoder
        /// stays for trailing frames until the index retires. A leave of
        /// an older incarnation keeps the member of a newer one (a
        /// reconnect gave it another index).
        /// </summary>
        internal void PlayerLeft(Guid playerId, uint? index)
        {
            if (_members.TryGetValue(playerId, out Member member) && member.Index == index)
            {
                _members.Remove(playerId);
            }

            if (index.HasValue)
            {
                EndIncarnation(index.GetValueOrDefault());
            }
        }

        /// <summary>
        /// <c>NewSpectatorJoined</c>: every spectator counts in the
        /// selection, and a codec spectator makes the next stream frame a
        /// reset.
        /// </summary>
        internal void SpectatorJoined(in SpectatorInfo spectator)
        {
            if (IsNegotiated && Upsert(spectator.Id, Member.Of(spectator)))
            {
                _streamNeedsReset = true;
            }
        }

        /// <summary>
        /// <c>SpectatorDisconnected</c>: the spectator no longer counts.
        /// When it was the last one without the stream, the first stream
        /// frame after it resets (see <see cref="TryEncode"/>).
        /// </summary>
        internal void SpectatorLeft(Guid spectatorId)
        {
            _members.Remove(spectatorId);
        }

        /// <summary>
        /// <c>GameDataCodecResyncRequested { by }</c>: the next stream frame
        /// is a reset with a basis of at least <paramref name="by"/>.
        /// </summary>
        internal void ResyncRequested(uint by)
        {
            _streamNeedsReset = true;
            _resyncBasis = Max(_resyncBasis, by);
        }

        /// <summary>
        /// A server <c>Error</c>. The server ends this client's stream at
        /// each refused codec frame and reports the refusal only as an
        /// uncorrelated <c>Error</c>, so every error makes the next stream
        /// frame a reset.
        /// </summary>
        internal void ServerError()
        {
            if (IsNegotiated)
            {
                _streamNeedsReset = true;
            }
        }

        /// <summary>
        /// Makes the next stream frame a reset, after a stream body that
        /// will never reach the wire. When that body was a reset, the
        /// resync requests that it served are pending again.
        /// </summary>
        internal void ForceStreamReset()
        {
            _streamNeedsReset = true;
            if (_framedResyncBasis.HasValue)
            {
                _resyncBasis = Max(_resyncBasis, _framedResyncBasis.GetValueOrDefault());
                _framedResyncBasis = null;
            }
        }

        /// <summary>
        /// The largest codec body of one frame: the server's payload cap
        /// (<paramref name="serverCap"/>), and the frame bound less
        /// <see cref="MaxCompactFrameOverhead"/>. The frame bound is
        /// <see cref="PortableMaxFrame"/>, or the client's outbound frame
        /// cap (<paramref name="frameCap"/>) when that is smaller. This is
        /// the Rust SDK's <c>codec_body_cap</c>.
        /// </summary>
        internal static int CodecBodyCap(int serverCap, int frameCap)
        {
            int frame = Math.Min(frameCap, PortableMaxFrame);
            return Math.Min(serverCap, Math.Max(0, frame - MaxCompactFrameOverhead));
        }

        /// <summary>
        /// The largest payload whose codec body stays within
        /// <paramref name="serverCap"/>, a codec body cap (see
        /// <see cref="CodecBodyCap"/>).
        /// </summary>
        /// <remarks>
        /// A codec body of <c>n</c> input bytes is at most about
        /// <c>n + n/256 + 64</c> bytes (the zstd compress bound), plus a
        /// length varint, or a stream frame header after a reset. The
        /// margin of <c>cap/256 + 128</c> bytes covers both. This is the
        /// batch body limit of the Rust SDK (<c>batch_body_limit</c>).
        /// </remarks>
        internal static int CodecBodyLimit(int serverCap)
        {
            return Math.Max(0, serverCap - ((serverCap / 256) + 128));
        }

        /// <summary>
        /// Chooses and applies a codec for one outbound broadcast payload.
        /// False sends the payload without a codec. Once this returns a
        /// <c>zstd_stream</c> body, the caller must send it: the stream
        /// encoder has already advanced.
        /// </summary>
        /// <remarks>
        /// A payload above <paramref name="decodeCap"/> (the recipients'
        /// decoded-size cap: the server's outbound frame cap) goes without
        /// a codec: compressed, it could fit the server's inbound limit and
        /// still decode past the cap of every recipient. Sent plain, the
        /// server applies its own size limit as it does without codecs.
        /// A reliable payload above <paramref name="bodyLimit"/> (see
        /// <see cref="CodecBodyLimit"/>) does not use the stream: an
        /// incompressible stream body can be larger than its payload, and
        /// push a frame that fits without a codec past the frame cap. It
        /// goes as any reliable send that cannot use the stream: as a
        /// <c>zstd</c> body when the room selects <c>zstd</c> and the body
        /// is smaller, else plain. A <c>zstd</c> body is always smaller
        /// than its payload, so its frame is never larger than the plain
        /// frame. An encoder failure also sends the payload plain (and
        /// ends the stream), since nothing reached the wire through it.
        /// </remarks>
        internal bool TryEncode(
            GameDataFormatToken format,
            ReadOnlySpan<byte> payload,
            GameDataClass classification,
            int decodeCap,
            int bodyLimit,
            out CompactCodecSection section,
            out byte[] body
        )
        {
            section = default;
            body = Array.Empty<byte>();
            if (!IsNegotiated || payload.Length > decodeCap)
            {
                return false;
            }

            bool reliable = classification == GameDataClass.Reliable;
            bool stream =
                _accepted.Contains(GameDataCodec.ZstdStream)
                && AllDecode(GameDataCodec.ZstdStream, format)
                && payload.Length <= bodyLimit;
            if (reliable && !stream)
            {
                /*
                    The stream pauses (the room does not select it, or
                    the payload is above the body limit): when the
                    selection returns to it, the first stream frame
                    resets, so members that joined meanwhile decode it.
                */
                _streamNeedsReset = true;
            }

            if (reliable && stream)
            {
                return payload.Length >= MinStreamPayload
                    && TryEncodeStream(payload, batch: false, out section, out body);
            }

            if (
                _accepted.Contains(GameDataCodec.Zstd)
                && payload.Length >= MinZstdPayload
                && AllDecode(GameDataCodec.Zstd, format)
            )
            {
                return TryEncodeZstd(payload, out section, out body);
            }

            return false;
        }

        /// <summary>
        /// The codec that the room selects for a send of
        /// <paramref name="classification"/>: <c>zstd_stream</c> for a
        /// reliable send when every other member decodes it, else
        /// <c>zstd</c> when every other member decodes that; null for none.
        /// </summary>
        internal GameDataCodec? Select(GameDataFormatToken format, GameDataClass classification)
        {
            if (!IsNegotiated)
            {
                return null;
            }

            if (
                classification == GameDataClass.Reliable
                && _accepted.Contains(GameDataCodec.ZstdStream)
                && AllDecode(GameDataCodec.ZstdStream, format)
            )
            {
                return GameDataCodec.ZstdStream;
            }

            return _accepted.Contains(GameDataCodec.Zstd) && AllDecode(GameDataCodec.Zstd, format)
                ? GameDataCodec.Zstd
                : null;
        }

        /// <summary>
        /// Chooses and applies a codec for one outbound batch of two or
        /// more messages: the batch body of <paramref name="messages"/>
        /// (each message's varint length, then the message), compressed
        /// as one body, with the batch bit set. False sends the messages
        /// as single frames: the room selects no codec, or the batch
        /// breaks a limit (more than <see cref="GameDataBatch.MaxMessages"/>
        /// messages, or a body above <paramref name="maxBody"/>).
        /// </summary>
        /// <remarks>
        /// <paramref name="maxBody"/> is the receivers' decoded-size cap or
        /// the codec body limit, whichever is smaller; the batcher keeps
        /// its batches within both, so this is a last guard. A <c>zstd</c>
        /// body comes back whatever its size, so the caller can weigh it
        /// against the single frames. Once this returns a
        /// <c>zstd_stream</c> body, the caller must send it: the stream
        /// encoder has already advanced. This is the Rust SDK's
        /// <c>encode_batch</c>.
        /// </remarks>
        internal bool TryEncodeBatch(
            GameDataFormatToken format,
            IReadOnlyList<byte[]> messages,
            GameDataClass classification,
            int maxBody,
            out CompactCodecSection section,
            out byte[] body
        )
        {
            section = default;
            body = Array.Empty<byte>();
            if (messages.Count > GameDataBatch.MaxMessages)
            {
                return false;
            }

            long length = 0;
            for (int i = 0; i < messages.Count; i++)
            {
                length += BatchLimits.FramedLength(messages[i].Length);
            }

            if (length > maxBody)
            {
                return false;
            }

            GameDataCodec? codec = Select(format, classification);
            if (classification == GameDataClass.Reliable && codec != GameDataCodec.ZstdStream)
            {
                // As for a single send: the stream pauses, and its next frame resets.
                _streamNeedsReset = true;
            }

            if (!codec.HasValue)
            {
                return false;
            }

            byte[] batchBody = new byte[length];
            int position = 0;
            for (int i = 0; i < messages.Count; i++)
            {
                byte[] message = messages[i];
                position += CodecVarint.Write(batchBody.AsSpan(position), (uint)message.Length);
                message.CopyTo(batchBody, position);
                position += message.Length;
            }

            if (codec == GameDataCodec.ZstdStream)
            {
                return TryEncodeStream(batchBody, batch: true, out section, out body);
            }

            _zstdEncoder ??= new ZstdBodyEncoder();
            if (!_zstdEncoder.TryEncode(batchBody, out body, out _))
            {
                body = Array.Empty<byte>();
                return false;
            }

            section = CompactCodecSection.Plain(GameDataCodec.Zstd, batch: true);
            return true;
        }

        /// <summary>
        /// Decodes the codec body of one inbound frame from the sender
        /// incarnation <paramref name="index"/>; the messages (one, or a
        /// batch's messages) are appended to <paramref name="messages"/>.
        /// The caller checked that the codec was accepted and that the
        /// frame's class allows it.
        /// </summary>
        internal CodecDecodeOutcome Decode(
            uint index,
            ulong seq,
            CompactCodecSection section,
            ReadOnlyMemory<byte> body,
            int decodeCap,
            List<ReadOnlyMemory<byte>> messages,
            out CodecFailure failure,
            out bool recovery
        )
        {
            recovery = false;
            if (section.Codec == GameDataCodec.Zstd)
            {
                _zstdDecoder ??= new ZstdBodyDecoder();
                if (
                    !_zstdDecoder.TryDecode(
                        body.Span,
                        decodeCap,
                        out ReadOnlyMemory<byte> payload,
                        out failure
                    ) || !Split(payload, section.IsBatch, messages, out failure)
                )
                {
                    return CodecDecodeOutcome.Failed;
                }

                return CodecDecodeOutcome.Messages;
            }

            return DecodeStream(
                index,
                seq,
                section,
                body,
                decodeCap,
                messages,
                out failure,
                out recovery
            );
        }

        /// <summary>
        /// A <c>DeliveryReport</c> gap from the sender incarnation
        /// <paramref name="index"/> up to <paramref name="toSeq"/> that can
        /// hide a stream frame (reason <c>unsupported_format</c>; the
        /// caller skips the latest and volatile reasons). While this client
        /// holds that sender's stream, a gap after the stream's reset frame
        /// starts a recovery: a later stream frame can depend on a missing
        /// one.
        /// </summary>
        internal void DeliveryGap(uint index, ulong toSeq)
        {
            if (
                _senders.TryGetValue(index, out SenderStream? sender)
                && sender.HoldsStream
                && toSeq > sender.ResetSeq
            )
            {
                StartRecovery(index);
            }
        }

        /// <summary>
        /// The sender incarnation <paramref name="index"/> ended (left or
        /// superseded): its recovery ends, and no new one starts. The
        /// marker is kept even before the sender's first stream frame,
        /// since trailing frames can still arrive; it goes with the index
        /// when the index retires.
        /// </summary>
        internal void EndIncarnation(uint index)
        {
            if (!IsNegotiated)
            {
                return;
            }

            SenderStream sender = SenderOf(index);
            sender.InRecovery = false;
            sender.RequestedAt = null;
            sender.Ended = true;
            _outbox.Remove(index);
        }

        /// <summary>Drops the state of every sender index the table no longer names.</summary>
        internal void RetainSenders(SenderIndexTable table)
        {
            if (_senders.Count == 0 && _outbox.Count == 0)
            {
                return;
            }

            _scratch.Clear();
            foreach (KeyValuePair<uint, SenderStream> pair in _senders)
            {
                if (!table.Contains(pair.Key))
                {
                    _scratch.Add(pair.Key);
                }
            }

            for (int i = 0; i < _scratch.Count; i++)
            {
                _senders[_scratch[i]].DropStream();
                _senders.Remove(_scratch[i]);
            }

            _outbox.RemoveAll(index => !table.Contains(index));
        }

        /// <summary>
        /// Queues the request again for every recovery whose last request
        /// is <see cref="ResyncRetryMilliseconds"/> old at <paramref name="now"/>.
        /// </summary>
        internal void PollRecoveries(long now)
        {
            foreach (KeyValuePair<uint, SenderStream> pair in _senders)
            {
                SenderStream sender = pair.Value;
                if (
                    sender.InRecovery
                    && sender.RequestedAt.HasValue
                    && now >= sender.RequestedAt.GetValueOrDefault() + ResyncRetryMilliseconds
                )
                {
                    sender.RequestedAt = null;
                    QueueResync(pair.Key);
                }
            }
        }

        /// <summary>The earliest time at which a recovery repeats its request, if any.</summary>
        internal long? NextDeadline()
        {
            long? earliest = null;
            foreach (SenderStream sender in _senders.Values)
            {
                if (sender.InRecovery && sender.RequestedAt.HasValue)
                {
                    long deadline =
                        sender.RequestedAt.GetValueOrDefault() + ResyncRetryMilliseconds;
                    if (!earliest.HasValue || deadline < earliest.GetValueOrDefault())
                    {
                        earliest = deadline;
                    }
                }
            }

            return earliest;
        }

        /// <summary>
        /// The next sender index to name in a <c>GameDataCodecResync</c>,
        /// sent at <paramref name="now"/>. A request whose recovery ended
        /// meanwhile is skipped.
        /// </summary>
        internal bool TryTakeResync(long now, out uint index)
        {
            while (_outbox.Count > 0)
            {
                index = _outbox[0];
                _outbox.RemoveAt(0);
                if (_senders.TryGetValue(index, out SenderStream? sender) && sender.InRecovery)
                {
                    sender.RequestedAt = now;
                    return true;
                }
            }

            index = 0;
            return false;
        }

        /// <summary>Whether a recovery runs for <paramref name="index"/> (tests).</summary>
        internal bool InRecovery(uint index)
        {
            return _senders.TryGetValue(index, out SenderStream? sender) && sender.InRecovery;
        }

        private static uint Max(uint? known, uint value)
        {
            return known.HasValue && known.GetValueOrDefault() > value
                ? known.GetValueOrDefault()
                : value;
        }

        private static bool Split(
            ReadOnlyMemory<byte> payload,
            bool batch,
            List<ReadOnlyMemory<byte>> messages,
            out CodecFailure failure
        )
        {
            if (!batch)
            {
                messages.Add(payload);
                failure = default;
                return true;
            }

            return GameDataBatch.TrySplit(
                payload,
                GameDataBatch.MaxMessages,
                messages,
                out failure
            );
        }

        private CodecDecodeOutcome DecodeStream(
            uint index,
            ulong seq,
            CompactCodecSection section,
            ReadOnlyMemory<byte> body,
            int decodeCap,
            List<ReadOnlyMemory<byte>> messages,
            out CodecFailure failure,
            out bool recovery
        )
        {
            recovery = false;
            failure = default;
            SenderStream sender = SenderOf(index);
            if (section.IsReset)
            {
                // A reset frame ends any recovery of this incarnation.
                sender.InRecovery = false;
                sender.RequestedAt = null;
                sender.ResetSeq = seq;
            }
            else if (sender.InRecovery || (sender.Ended && !sender.HoldsStream))
            {
                /*
                    A recovery drops the stream until the sender's next
                    reset. An ended incarnation still decodes its trailing
                    frames with a healthy decoder; without one, nothing can
                    restore its stream.
                */
                return CodecDecodeOutcome.Ignored;
            }

            bool decoded;
            ReadOnlyMemory<byte> payload = default;
            if (sender.Decoder is null && !section.IsReset)
            {
                failure = new CodecFailure(CodecErrorKind.NoStream);
                decoded = false;
            }
            else
            {
                sender.Decoder ??= new ZstdStreamDecoder();
                decoded = sender.Decoder.TryDecode(
                    body.Span,
                    section.IsReset,
                    decodeCap,
                    out payload,
                    out failure
                );
            }

            if (decoded && Split(payload, section.IsBatch, messages, out failure))
            {
                return CodecDecodeOutcome.Messages;
            }

            recovery = StartRecovery(index);
            return CodecDecodeOutcome.Failed;
        }

        /// <summary>
        /// Starts a recovery for <paramref name="index"/> unless one runs or
        /// its incarnation ended. Returns whether a request was queued.
        /// </summary>
        private bool StartRecovery(uint index)
        {
            SenderStream sender = SenderOf(index);
            sender.DropStream();
            if (sender.InRecovery || sender.Ended)
            {
                return false;
            }

            sender.InRecovery = true;
            sender.RequestedAt = null;
            QueueResync(index);
            return true;
        }

        private void QueueResync(uint index)
        {
            if (!_outbox.Contains(index))
            {
                _outbox.Add(index);
            }
        }

        private SenderStream SenderOf(uint index)
        {
            if (!_senders.TryGetValue(index, out SenderStream? sender))
            {
                sender = new SenderStream();
                _senders.Add(index, sender);
            }

            return sender;
        }

        private bool TryEncodeStream(
            ReadOnlySpan<byte> payload,
            bool batch,
            out CompactCodecSection section,
            out byte[] body
        )
        {
            uint basis = ResetBasis();
            _streamEncoder ??= new ZstdStreamEncoder();
            bool reset = _streamNeedsReset || !_streamEncoder.HasStream;
            if (!_streamEncoder.TryEncode(payload, reset, out body, out _))
            {
                _streamNeedsReset = true;
                section = default;
                return false;
            }

            if (reset)
            {
                _streamNeedsReset = false;
                _framedResyncBasis = _resyncBasis;
                _resyncBasis = null;
                section = CompactCodecSection.Reset(GameDataCodec.ZstdStream, basis, batch);
            }
            else
            {
                /*
                    The transport took the frame before this one (a send is
                    framed at transfer), so the reset that served the
                    pending requests is out.
                */
                _framedResyncBasis = null;
                section = CompactCodecSection.Plain(GameDataCodec.ZstdStream, batch);
            }

            return true;
        }

        private bool TryEncodeZstd(
            ReadOnlySpan<byte> payload,
            out CompactCodecSection section,
            out byte[] body
        )
        {
            section = default;
            _zstdEncoder ??= new ZstdBodyEncoder();
            if (!_zstdEncoder.TryEncode(payload, out body, out _))
            {
                return false;
            }

            // The codec byte counts too: a body that does not save a byte goes without a codec.
            if (body.Length >= payload.Length - 1)
            {
                body = Array.Empty<byte>();
                return false;
            }

            section = CompactCodecSection.Plain(GameDataCodec.Zstd);
            return true;
        }

        /// <summary>
        /// The reset basis: the highest room index known, at least every
        /// pending resync request's <c>by</c>.
        /// </summary>
        private uint ResetBasis()
        {
            uint known = _highestIndex.GetValueOrDefault();
            return _resyncBasis.HasValue ? Max(_resyncBasis, known) : known;
        }

        /// <summary>Whether every other member decodes <paramref name="codec"/> in <paramref name="format"/>. A room with no other member selects no codec.</summary>
        private bool AllDecode(GameDataCodec codec, GameDataFormatToken format)
        {
            if (_members.Count == 0)
            {
                return false;
            }

            foreach (Member member in _members.Values)
            {
                if (!member.Codecs.Contains(codec) || member.Format != format)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>Adds or replaces a member. Returns whether it negotiated any codec.</summary>
        private bool Upsert(Guid id, Member member)
        {
            if (member.Index.HasValue)
            {
                _highestIndex = Max(_highestIndex, member.Index.GetValueOrDefault());
            }

            if (_ownId == id)
            {
                return false;
            }

            _members[id] = member;
            return !member.Codecs.IsEmpty;
        }

        private void ClearView()
        {
            _ownId = null;
            _members.Clear();
            _highestIndex = null;
        }

        private void ClearSenders()
        {
            foreach (SenderStream sender in _senders.Values)
            {
                sender.DropStream();
            }

            _senders.Clear();
            _outbox.Clear();
        }
    }
}
