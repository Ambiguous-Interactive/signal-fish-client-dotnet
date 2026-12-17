#nullable enable
namespace SignalFish.Client.V3
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using SignalFish.Client.Core;
    using SignalFish.Client.Protocol;
    using SignalFish.Client.Transport;

    /// <summary>
    /// One inbound frame's delivery-gate outcome. <c>default</c> means
    /// proceed: the frame keeps its ordinary fact/event surface.
    /// </summary>
    internal struct GateVerdict
    {
        /// <summary>True when the frame is dropped (no fact, no payload event).</summary>
        internal bool Suppress;

        /// <summary>True when the violation policy tears the connection down.</summary>
        internal bool Teardown;

        /// <summary>The violation text; non-null whenever the engine refused the frame.</summary>
        internal string? Diagnostic;
    }

    /// <summary>
    /// The per-session delivery-accountability surface both drivers share:
    /// it owns the engine (re-created when <c>ProtocolInfo</c> settles the
    /// negotiated version — per connection, never at construction), the
    /// violation policy, and the quarantine latch, and maps decoded wire
    /// facts onto engine calls (the paired epoch/seq baseline refusals the
    /// reshaped engine API cannot see). Fed from <c>FramePipeline</c>, the
    /// one translate point both drivers call.
    /// </summary>
    internal sealed class DeliveryGate : IDisposable
    {
        /// <summary>
        /// The upper bound of <c>max_outbound_message_size</c> in the
        /// vendored AsyncAPI authority (<c>1..=67108864</c>). The value is
        /// also the codec decode cap, so a value past it is refused.
        /// </summary>
        private const uint MaxOutboundMessageSizeBound = 67_108_864;

        /// <summary>
        /// True while the quarantine policy suppresses the room's game
        /// data (a violation latched it; the next authoritative rebaseline
        /// or session end clears it).
        /// </summary>
        internal bool Quarantined => _quarantined;

        /// <summary>Gets the negotiated protocol major floor (v3 enables stamp accounting).</summary>
        internal bool IsProtocolV3 => _protocolV3;

        /// <summary>
        /// Gets the effective game-data encoding after the
        /// <c>ProtocolInfo</c> resolution (JSON until then).
        /// </summary>
        internal GameDataFormatToken NegotiatedEncoding => _negotiatedFormat;

        /// <summary>Gets whether a non-JSON game-data encoding was negotiated.</summary>
        /// <remarks>
        /// Written once per connection by the receive loop (at
        /// <c>ProtocolInfo</c>) and read by send paths on other threads:
        /// the plain read is deliberate — the flag is tear-free, settles
        /// once per connection, and a stale <see langword="false"/> only
        /// fails a send fast with a retryable verdict.
        /// </remarks>
        internal bool IsBinaryGameDataNegotiated =>
            _protocolInfoSeen && _negotiatedFormat != GameDataFormatToken.Json;

        /// <summary>
        /// Gets whether this connection negotiated compact game-data
        /// frames: the outgoing <c>Authenticate</c> requested
        /// <c>compact_game_data</c> and a v3 <c>ProtocolInfo</c> echoed it.
        /// Every inbound binary frame is then a compact frame, and every
        /// binary send is framed as one.
        /// </summary>
        /// <remarks>
        /// Read by send paths on other threads like
        /// <see cref="IsBinaryGameDataNegotiated"/>; the same reasoning
        /// applies (settled once per connection, tear-free).
        /// </remarks>
        internal bool IsCompactGameDataNegotiated => _compactGameData;

        /// <summary>Gets the room's compact sender-index table (empty unless compact frames were negotiated).</summary>
        internal SenderIndexTable SenderIndexes => _senderIndexes;

        /// <summary>
        /// Gets whether this connection negotiated <c>game_data_codecs</c>:
        /// <c>ProtocolInfo</c> echoed the requested capability beside
        /// <c>compact_game_data</c> and accepted at least one codec.
        /// </summary>
        internal bool IsGameDataCodecsNegotiated => _codecs.IsNegotiated;

        /// <summary>Gets the codecs this connection accepted (empty unless negotiated).</summary>
        internal GameDataCodecSet AcceptedGameDataCodecs => _codecs.Accepted;

        /// <summary>
        /// Gets the decoded-size cap of a codec body:
        /// <c>ProtocolInfo.max_outbound_message_size</c>, or 8 MiB when the
        /// server names none. It applies to codec bodies only.
        /// </summary>
        internal int CodecDecodeCap => _codecDecodeCap;

        /// <summary>
        /// Gets the largest payload that may use the <c>zstd_stream</c>
        /// codec (see <see cref="GameDataCodecs.CodecBodyLimit"/>): from
        /// the server's payload cap for the format
        /// (<c>ProtocolInfo.game_data_limits</c>, else 64 KiB), and the
        /// frame bound (see <see cref="GameDataCodecs.CodecBodyCap"/>):
        /// 65,534 bytes, or the client's own outbound frame cap when that
        /// is smaller.
        /// </summary>
        internal int CodecBodyLimit =>
            GameDataCodecs.CodecBodyLimit(
                GameDataCodecs.CodecBodyCap(
                    _serverPayloadCap ?? GameDataCodecs.DefaultServerPayloadCap,
                    _clientFrameCap
                )
            );

        /// <summary>Gets the connection's codec state (tests and the frame pipeline).</summary>
        internal GameDataCodecs Codecs => _codecs;

        private readonly DeliveryViolationPolicy _policy;
        private readonly SenderIndexTable _senderIndexes = new SenderIndexTable();
        private DeliveryAccountability _engine = new DeliveryAccountability(false);
        private bool _protocolInfoSeen;
        private bool _protocolV3;
        private bool _quarantined;
        private bool _downgradeNoticeSeen;
        private string? _requestedFormatToken;
        private GameDataFormatToken _requestedFormat;
        private GameDataFormatToken _negotiatedFormat = GameDataFormatToken.Json;
        private bool _compactRequested;
        private bool _compactGameData;
        private readonly GameDataCodecs _codecs = new GameDataCodecs();
        private bool _codecsRequested;
        private int _codecDecodeCap = GameDataCodecs.DefaultDecodeCap;
        private int? _serverPayloadCap;
        private int _serverMaxOutbound;
        private int _clientFrameCap = int.MaxValue;

        /// <summary>Initializes the gate with the configured policy (default quarantine).</summary>
        internal DeliveryGate(DeliveryViolationPolicy policy)
        {
            _policy = policy;
        }

        /// <summary>Releases the codec encoders and decoders.</summary>
        public void Dispose()
        {
            _codecs.Dispose();
        }

        /// <summary>
        /// Records the game-data encoding the outgoing <c>Authenticate</c>
        /// requested (the wire is the one source of truth; absence,
        /// <c>json</c>, and unknown tokens all mean the JSON default).
        /// Ignored once negotiation settled.
        /// </summary>
        /// <remarks>
        /// Called from send threads while the receive loop owns the
        /// negotiation state: the write happens-before the caller's
        /// <c>Authenticate</c> is queued, and the read side only acts on
        /// it before that frame's <c>ProtocolInfo</c> response can
        /// arrive, so the pairing is ordered by the wire conversation.
        /// The receive loop itself writes the same fields when a
        /// downgrade notice pins the session to JSON; in-contract flows
        /// never interleave the two writers (one <c>Authenticate</c> per
        /// connection precedes any inbound notice), and a torn
        /// interleaving resolves toward the JSON default either way.
        /// </remarks>
        internal void NoteRequestedFormat(string? gameDataFormat)
        {
            /*
                A downgrade notice pins the session to JSON for the whole
                connection: a later request (the public API admits a late
                handshake on a live connection) must not resurrect the
                refused token.
            */
            if (_protocolInfoSeen || _downgradeNoticeSeen)
            {
                return;
            }

            _requestedFormatToken = null;
            _requestedFormat = GameDataFormatToken.Json;
            if (
                !string.IsNullOrEmpty(gameDataFormat)
                && gameDataFormat != "json"
                && BinaryGameDataFrame.TryReadToken(
                    System.Text.Encoding.ASCII.GetBytes(gameDataFormat),
                    out GameDataFormatToken requested
                )
            )
            {
                _requestedFormatToken = gameDataFormat;
                _requestedFormat = requested;
            }
        }

        /// <summary>
        /// Refuses a binary send class outside Reliable, Latest, and
        /// Volatile (a caller bug, like an unset <c>GameDataMessage</c>
        /// class).
        /// </summary>
        internal static void RequireBinaryClass(GameDataClass classification)
        {
            if (
                classification != GameDataClass.Reliable
                && classification != GameDataClass.Latest
                && classification != GameDataClass.Volatile
            )
            {
                throw new ArgumentOutOfRangeException(
                    nameof(classification),
                    "Binary game data needs the Reliable, Latest, or Volatile class."
                );
            }
        }

        /// <summary>
        /// Records whether the outgoing <c>Authenticate</c> requested
        /// <c>compact_game_data</c> (the wire is the one source of truth,
        /// as for <see cref="NoteRequestedFormat"/>). Ignored once
        /// negotiation settled.
        /// </summary>
        internal void NoteRequestedCapabilities(IReadOnlyList<string>? requestedCapabilities)
        {
            if (_protocolInfoSeen)
            {
                return;
            }

            _compactRequested =
                requestedCapabilities is not null
                && ContainsToken(
                    requestedCapabilities,
                    SignalFishClientInfo.CompactGameDataCapability
                );
            _codecsRequested =
                requestedCapabilities is not null
                && ContainsToken(
                    requestedCapabilities,
                    SignalFishClientInfo.GameDataCodecsCapability
                );
        }

        /// <summary>
        /// Swaps the engine for the negotiated version without a
        /// capability list (no capability is echoed).
        /// </summary>
        internal bool OnProtocolInfo(
            uint? negotiatedProtocolVersion,
            IReadOnlyList<string>? gameDataFormats,
            out string? refusal
        )
        {
            return OnProtocolInfo(negotiatedProtocolVersion, gameDataFormats, null, out refusal);
        }

        /// <summary>
        /// Swaps the engine for the negotiated version — once per
        /// connection: a same-version <c>ProtocolInfo</c> re-echo is
        /// absorbed (the cursors and gap ledger survive), a genuinely
        /// different echo re-swaps so the engine matches the negotiated
        /// floor. An echoed <c>compact_game_data</c> must be a v3 echo of
        /// this connection's request, on every <c>ProtocolInfo</c>
        /// including a repeat, and a same-version repeat may not switch it
        /// on or off; then compact frames apply. The
        /// advertised <c>game_data_formats</c> must match the
        /// canonical negotiation order (<c>[json]</c> or
        /// <c>[json, message_pack]</c>; an absent or empty list — a
        /// legacy server — is tolerated with JSON effective), and settle
        /// the effective encoding: the requested token when the server
        /// advertises it, JSON otherwise. False means the frame is
        /// rejected before negotiation applies (<paramref
        /// name="refusal"/> is the diagnostic).
        /// </summary>
        internal bool OnProtocolInfo(
            uint? negotiatedProtocolVersion,
            IReadOnlyList<string>? gameDataFormats,
            IReadOnlyList<string>? capabilities,
            out string? refusal
        )
        {
            return OnProtocolInfo(
                negotiatedProtocolVersion,
                gameDataFormats,
                capabilities,
                null,
                null,
                out refusal
            );
        }

        /// <summary>
        /// As below, without <c>game_data_limits</c>.
        /// </summary>
        internal bool OnProtocolInfo(
            uint? negotiatedProtocolVersion,
            IReadOnlyList<string>? gameDataFormats,
            IReadOnlyList<string>? capabilities,
            GameDataCodecSet? gameDataCodecs,
            uint? maxOutboundMessageSize,
            out string? refusal
        )
        {
            return OnProtocolInfo(
                negotiatedProtocolVersion,
                gameDataFormats,
                capabilities,
                gameDataCodecs,
                maxOutboundMessageSize,
                null,
                out refusal
            );
        }

        /// <summary>
        /// The full <c>ProtocolInfo</c> feed: as above, plus the
        /// <c>game_data_codecs</c> negotiation (the echo must answer this
        /// connection's request, ride <c>compact_game_data</c>, and list a
        /// non-empty accepted set), the codec decode cap, and the
        /// server's payload cap for the effective format.
        /// </summary>
        internal bool OnProtocolInfo(
            uint? negotiatedProtocolVersion,
            IReadOnlyList<string>? gameDataFormats,
            IReadOnlyList<string>? capabilities,
            GameDataCodecSet? gameDataCodecs,
            uint? maxOutboundMessageSize,
            IReadOnlyList<GameDataLimit>? gameDataLimits,
            out string? refusal
        )
        {
            refusal = null;
            if (
                maxOutboundMessageSize.HasValue
                && (
                    maxOutboundMessageSize.GetValueOrDefault() < 1
                    || maxOutboundMessageSize.GetValueOrDefault() > MaxOutboundMessageSizeBound
                )
            )
            {
                refusal =
                    "lifecycle violation: ProtocolInfo max_outbound_message_size "
                    + maxOutboundMessageSize
                        .GetValueOrDefault()
                        .ToString(CultureInfo.InvariantCulture)
                    + " violates the vendored authority bounds 1..=67108864";
                return false;
            }

            bool negotiatedV3 = (negotiatedProtocolVersion ?? 0) >= 3;
            bool compactEchoed =
                capabilities is not null
                && ContainsToken(capabilities, SignalFishClientInfo.CompactGameDataCapability);
            if (compactEchoed && !negotiatedV3)
            {
                refusal =
                    "lifecycle violation: ProtocolInfo advertised compact_game_data below protocol v3";
                return false;
            }

            if (compactEchoed && !_compactRequested)
            {
                refusal = "lifecycle violation: ProtocolInfo enabled unrequested compact_game_data";
                return false;
            }

            bool codecsEchoed =
                capabilities is not null
                && ContainsToken(capabilities, SignalFishClientInfo.GameDataCodecsCapability);
            if (codecsEchoed && !_codecsRequested)
            {
                refusal = "lifecycle violation: ProtocolInfo enabled unrequested game_data_codecs";
                return false;
            }

            refusal = ValidateCodecEcho(gameDataCodecs, codecsEchoed, compactEchoed);
            if (refusal != null)
            {
                return false;
            }

            GameDataCodecSet accepted = codecsEchoed
                ? gameDataCodecs.GetValueOrDefault()
                : GameDataCodecSet.Empty;

            if (_protocolInfoSeen && negotiatedV3 == _protocolV3)
            {
                /*
                    A same-version repeat is absorbed (the engine and the
                    sender-index table survive) unless it would switch the
                    frame representation mid-connection.
                */
                if (compactEchoed != _compactGameData)
                {
                    refusal =
                        "lifecycle violation: a repeated ProtocolInfo changed compact_game_data";
                    return false;
                }

                if (accepted != _codecs.Accepted)
                {
                    refusal =
                        "lifecycle violation: a repeated ProtocolInfo changed game_data_codecs";
                    return false;
                }

                return true;
            }

            if (!ResolveFormatNegotiation(gameDataFormats, out refusal))
            {
                return false;
            }

            _protocolInfoSeen = true;
            _protocolV3 = negotiatedV3;
            _compactGameData = compactEchoed;
            _engine = new DeliveryAccountability(_protocolV3);
            _senderIndexes.Clear();
            _codecs.ClearConnection();
            _codecDecodeCap = maxOutboundMessageSize.HasValue
                ? (int)maxOutboundMessageSize.GetValueOrDefault()
                : GameDataCodecs.DefaultDecodeCap;
            _serverMaxOutbound = (int)maxOutboundMessageSize.GetValueOrDefault();
            _serverPayloadCap = PayloadCapOf(gameDataLimits, _negotiatedFormat);
            if (!accepted.IsEmpty)
            {
                _codecs.Negotiate(accepted);
            }

            return true;
        }

        /// <summary>
        /// Admits a physical binary frame: only after negotiation settled
        /// and only against a negotiated non-JSON encoding. False means
        /// the policy's verdict applies (<paramref name="verdict"/>) and
        /// the frame never reaches the binary decoder.
        /// </summary>
        internal bool TryAdmitBinaryFrame(out GateVerdict verdict, out string? diagnostic)
        {
            if (!_protocolInfoSeen)
            {
                diagnostic =
                    "lifecycle violation: binary game data arrived before"
                    + " game-data format negotiation completed";
            }
            else if (!IsBinaryGameDataNegotiated && !_compactGameData)
            {
                diagnostic =
                    "delivery accountability violation: physical binary frame"
                    + " representation did not match negotiated "
                    + BinaryGameDataFrame.WireToken(_negotiatedFormat)
                    + " encoding";
            }
            else
            {
                diagnostic = null;
                verdict = default;
                return true;
            }

            verdict = Refuse(diagnostic, baseline: false);
            return false;
        }

        /// <summary>
        /// Feeds the representation check the binary decoder cannot see:
        /// the envelope's embedded encoding must equal the negotiated
        /// token.
        /// </summary>
        internal GateVerdict RefuseRepresentation(GameDataFormatToken encoding)
        {
            string diagnostic =
                "delivery accountability violation: game-data frame"
                + " representation did not match negotiated "
                + BinaryGameDataFrame.WireToken(_negotiatedFormat)
                + " encoding (frame names "
                + BinaryGameDataFrame.WireToken(encoding)
                + ")";
            return Refuse(diagnostic, baseline: false);
        }

        /// <summary>
        /// Refuses a well-formed compact frame whose shape this connection
        /// did not negotiate. Its payload never surfaces, under every
        /// policy.
        /// </summary>
        internal GateVerdict RefuseCompactRepresentation(string shape)
        {
            return Refuse(
                "delivery accountability violation: compact frame representation carried " + shape,
                baseline: true
            );
        }

        /// <summary>
        /// Resolves a compact frame's <c>sender_index</c> to its player
        /// incarnation. False means the index is unknown or retired: the
        /// violation applies per policy and the payload never surfaces.
        /// </summary>
        internal bool TryResolveSender(
            uint senderIndex,
            out Guid playerId,
            out uint? epoch,
            out GateVerdict verdict
        )
        {
            if (
                _senderIndexes.TryResolve(
                    senderIndex,
                    _engine,
                    out playerId,
                    out epoch,
                    out string? diagnostic
                )
            )
            {
                verdict = default;
                return true;
            }

            verdict = Refuse(diagnostic!, baseline: true);
            return false;
        }

        /// <summary>
        /// Retires a compact index once the frame just recorded covered
        /// its departed incarnation (whether or not the frame passed).
        /// </summary>
        internal void AfterCompactFrame(uint senderIndex)
        {
            _senderIndexes.AfterFrame(senderIndex, _engine);
        }

        /// <summary>
        /// The physical binary frame for one binary game-data send: the
        /// raw payload on a legacy connection, or a compact broadcast
        /// frame whose <c>enc</c> is the negotiated binary format.
        /// </summary>
        internal byte[] FrameBinaryGameData(
            ReadOnlyMemory<byte> payload,
            GameDataClass classification,
            uint key
        )
        {
            if (!_compactGameData)
            {
                return payload.ToArray();
            }

            CompactGameDataFrame frame = CompactGameDataFrame.ClientBroadcast(
                _negotiatedFormat,
                classification,
                key,
                payload
            );
            if (
                _codecs.TryEncode(
                    _negotiatedFormat,
                    payload.Span,
                    classification,
                    _codecDecodeCap,
                    CodecBodyLimit,
                    out CompactCodecSection section,
                    out byte[] body
                )
            )
            {
                frame = frame.WithCodec(section, body);
            }

            byte[] wire = new byte[frame.ClientLength];
            frame.WriteClient(wire);
            return wire;
        }

        /// <summary>
        /// The batch limits of <paramref name="batching"/> on this
        /// connection; false when batching does not apply: it is off, or
        /// the connection negotiated no codecs (a frame without a codec
        /// cannot carry a batch).
        /// </summary>
        internal bool TryGetBatchLimits(GameDataBatching batching, out BatchLimits limits)
        {
            if (!_compactGameData || !_codecs.IsNegotiated)
            {
                limits = default;
                return false;
            }

            return BatchLimits.TryOf(
                batching,
                GameDataCodecs.CodecBodyCap(
                    _serverPayloadCap ?? GameDataCodecs.DefaultServerPayloadCap,
                    _clientFrameCap
                ),
                _codecDecodeCap,
                out limits
            );
        }

        /// <summary>Whether the room selects a codec for a send of <paramref name="classification"/>.</summary>
        internal bool SelectsCodec(GameDataClass classification)
        {
            return _compactGameData && _codecs.Select(_negotiatedFormat, classification).HasValue;
        }

        /// <summary>
        /// Frames the messages of one flushed batch (one class and key)
        /// into <paramref name="output"/>: one batch frame, or single
        /// frames in order.
        /// </summary>
        /// <remarks>
        /// Two or more messages go as one batch frame when the room
        /// selects a codec for it. A <c>zstd_stream</c> batch is always
        /// kept. A <c>zstd</c> batch is kept only when its WebSocket frame
        /// is smaller than the plain single frames that it replaces. This
        /// is the Rust SDK's <c>frame_batch</c>.
        /// </remarks>
        internal void FrameGameDataBatch(
            IReadOnlyList<byte[]> messages,
            GameDataClass classification,
            uint key,
            List<byte[]> output
        )
        {
            if (
                messages.Count > 1
                && _compactGameData
                && TryFrameBatch(messages, classification, key, out byte[] wire)
            )
            {
                output.Add(wire);
                return;
            }

            for (int i = 0; i < messages.Count; i++)
            {
                output.Add(FrameBinaryGameData(messages[i], classification, key));
            }
        }

        /// <summary>
        /// Makes the next <c>zstd_stream</c> frame a reset after a framed
        /// stream frame that will never reach the wire.
        /// </summary>
        internal void ForceCodecStreamReset()
        {
            _codecs.ForceStreamReset();
        }

        /// <summary>
        /// Requeues due stream-recovery requests and takes the next one to
        /// send at <paramref name="now"/> (milliseconds on the driver's
        /// clock). True names the sender index for a
        /// <c>GameDataCodecResync</c>.
        /// </summary>
        internal bool TryTakeCodecResync(long now, out uint senderIndex)
        {
            if (!_codecs.IsNegotiated)
            {
                senderIndex = 0;
                return false;
            }

            _codecs.PollRecoveries(now);
            return _codecs.TryTakeResync(now, out senderIndex);
        }

        /// <summary>The earliest time a stream recovery repeats its request, if any.</summary>
        internal long? NextCodecDeadline()
        {
            return _codecs.IsNegotiated ? _codecs.NextDeadline() : null;
        }

        /// <summary>
        /// Whether a stamp repeats one this connection already accepted
        /// from the sender (the stream decoder skips it).
        /// </summary>
        internal bool IsReplayedGameData(Guid fromPlayer, uint? epoch, ulong seq)
        {
            return epoch.HasValue
                && _engine.IsReplayedGameData(fromPlayer, epoch.GetValueOrDefault(), seq);
        }

        /// <summary>Drops the codec state of every sender index the table retired.</summary>
        internal void PruneCodecSenders()
        {
            if (_codecs.IsNegotiated)
            {
                _codecs.RetainSenders(_senderIndexes);
            }
        }

        /// <summary>
        /// A room snapshot this connection applied (<c>RoomJoined</c>,
        /// <c>Reconnected</c>, <c>SpectatorJoined</c>): the codec room view
        /// is replaced.
        /// </summary>
        internal void EnterCodecRoom(
            Guid ownId,
            IReadOnlyList<PlayerInfo>? players,
            IReadOnlyList<SpectatorInfo>? spectators
        )
        {
            _codecs.EnterRoom(ownId, players, spectators);
        }

        /// <summary><c>NewSpectatorJoined</c>: the spectator joins the codec room view.</summary>
        internal void NoteSpectatorJoined(in SpectatorInfo spectator)
        {
            _codecs.SpectatorJoined(spectator);
        }

        /// <summary><c>SpectatorDisconnected</c>: the spectator leaves the codec room view.</summary>
        internal void NoteSpectatorLeft(Guid spectatorId)
        {
            _codecs.SpectatorLeft(spectatorId);
        }

        /// <summary>
        /// <c>GameDataCodecResyncRequested</c>: the next stream frame
        /// resets with a basis of at least <paramref name="by"/>.
        /// </summary>
        internal void NoteCodecResyncRequested(uint by)
        {
            _codecs.ResyncRequested(by);
        }

        /// <summary>
        /// A server <c>Error</c>: the server ends this client's stream at a
        /// refused codec frame, so the next stream frame resets.
        /// </summary>
        internal void NoteServerError()
        {
            _codecs.ServerError();
        }

        /// <summary>Clears the room-scoped cursors and the quarantine latch (room exit).</summary>
        internal void ResetRoom()
        {
            _engine.ResetRoom();
            _senderIndexes.Clear();
            _codecs.LeaveRoom();
            _quarantined = false;
        }

        /// <summary>
        /// Observes the terminal socket outcome, ends the session's latch,
        /// and closes the connection: the next connection re-negotiates,
        /// so its first <c>ProtocolInfo</c> re-swaps the engine (counters
        /// and cursors are per physical connection — a reused engine
        /// fails the fresh connection's monotonicity checks).
        /// </summary>
        internal void ObserveTerminal()
        {
            _engine.ObserveTerminal();
            _quarantined = false;
            _protocolInfoSeen = false;
            _negotiatedFormat = GameDataFormatToken.Json;
            _requestedFormatToken = null;
            _downgradeNoticeSeen = false;
            _compactRequested = false;
            _compactGameData = false;
            _senderIndexes.Clear();
            _codecsRequested = false;
            _codecs.ClearConnection();
            _codecDecodeCap = GameDataCodecs.DefaultDecodeCap;
            _serverMaxOutbound = 0;
            _serverPayloadCap = null;
        }

        /// <summary>
        /// Sets the client's own outbound frame cap (the transport's
        /// limit), when the transport names one: a <c>zstd_stream</c>
        /// frame stays within it as it stays within the server's cap.
        /// </summary>
        internal void SetClientFrameCap(int cap)
        {
            _clientFrameCap = cap;
        }

        /// <summary>
        /// Sets the client's own outbound frame cap from the transport
        /// that carries the connection: its cap when it names one, else
        /// no cap. A client calls it for each transport it installs.
        /// </summary>
        internal void SetClientFrameCap(ITransport transport)
        {
            SetClientFrameCap(
                transport is IOutboundFrameCap capped ? capped.OutboundCapBytes : int.MaxValue
            );
        }

        /// <summary>
        /// Gets the inbound frame cap of this connection. Until
        /// <c>ProtocolInfo</c> gives <c>max_outbound_message_size</c>, it
        /// is <paramref name="configuredCap"/>; after that, it is the
        /// larger of the two values. The server can send frames up to its
        /// own limit, so a smaller cap would refuse frames that obey the
        /// protocol. The server value is in <c>1..=67108864</c>, because
        /// the gate refuses a <c>ProtocolInfo</c> with a value outside it.
        /// </summary>
        internal int InboundFrameCap(int configuredCap)
        {
            return Math.Max(configuredCap, _serverMaxOutbound);
        }

        /// <summary>
        /// Feeds a room snapshot (join) as the authoritative sender
        /// baseline. On a compact connection every player must carry a
        /// unique <c>sender_index</c>, and the accepted snapshot replaces
        /// the sender-index table.
        /// </summary>
        internal GateVerdict RebaselineSnapshot(
            IReadOnlyList<PlayerInfo> players,
            string source = "RoomJoined"
        )
        {
            List<SenderBaseline>? mapped = MapRoster(players, "snapshot", out string? failure);
            failure ??= ValidateSnapshotIndexes(source, players);
            if (failure != null)
            {
                return Refuse(failure, baseline: true);
            }

            GateVerdict verdict = Settle(
                _engine.RebaselineSnapshot(mapped, out string? diagnostic),
                diagnostic
            );
            ApplySnapshotIndexes(players, verdict);
            return Accept(verdict);
        }

        /// <summary>
        /// Feeds a reconnect snapshot and its sender watermarks as the
        /// authoritative rebaseline.
        /// </summary>
        internal GateVerdict RebaselineReconnected(
            IReadOnlyList<PlayerInfo> players,
            IReadOnlyList<SenderWatermark>? watermarks
        )
        {
            List<SenderBaseline>? mapped = MapRoster(
                players,
                "reconnect snapshot",
                out string? failure
            );
            failure ??= ValidateSnapshotIndexes("Reconnected", players);
            if (failure != null)
            {
                return Refuse(failure, baseline: true);
            }

            GateVerdict verdict = Settle(
                _engine.RebaselineReconnected(mapped, watermarks, out string? diagnostic),
                diagnostic
            );
            ApplySnapshotIndexes(players, verdict);
            return Accept(verdict);
        }

        /// <summary>
        /// Feeds a joined player's incarnation baseline. On a compact
        /// connection the player must carry an unused
        /// <c>sender_index</c>; a refused index never applies, under
        /// every policy. Only a join that the engine accepts changes the
        /// sender-index table and the codec state.
        /// </summary>
        internal GateVerdict NotePlayerJoined(in PlayerInfo player)
        {
            if (_compactGameData)
            {
                string? indexFailure = _senderIndexes.ValidateJoin(player);
                if (indexFailure != null)
                {
                    return Refuse(indexFailure, baseline: true);
                }
            }

            string? failure = MapBaseline(player, "PlayerJoined", out SenderBaseline baseline);
            if (failure != null)
            {
                return Refuse(failure, baseline: false);
            }

            if (!_protocolV3)
            {
                // The v2 wire omits stamps: the roster note is inert.
                return default;
            }

            bool accepted = _engine.NotePlayerJoined(baseline, out string? diagnostic);
            GateVerdict verdict = Settle(accepted, diagnostic);

            // A refused announcement (Observe) surfaces, but names no incarnation the engine tracks.
            if (_compactGameData && accepted)
            {
                _senderIndexes.Join(player, _engine);

                // Before the application sees the event: a codec member makes the next stream frame a reset.
                _codecs.PlayerJoined(player);
            }

            return verdict;
        }

        /// <summary>
        /// Feeds a departed player's terminal watermark. On a compact
        /// connection an accepted leave makes the incarnation's index
        /// departed, and the index stays resolvable until its frames and
        /// gaps cover <c>final_seq</c>. A refused leave changes no sender
        /// index and no codec state.
        /// </summary>
        internal GateVerdict NotePlayerLeft(Guid playerId, uint? epoch, ulong? finalSeq)
        {
            bool accepted = _engine.NotePlayerLeft(
                playerId,
                epoch,
                finalSeq,
                out string? diagnostic
            );
            GateVerdict verdict = Settle(accepted, diagnostic);

            /*
                A refused leave (Observe) surfaces, but the engine holds no
                terminal watermark for it: a departed index would retire at
                once, and the live incarnation's next frames would name an
                unknown index. A superseded incarnation retires at the first
                frame of the newer one, as without the leave.
            */
            if (_compactGameData && accepted)
            {
                _codecs.PlayerLeft(playerId, _senderIndexes.IndexOf(playerId, epoch));
                _senderIndexes.Leave(playerId, epoch, _engine);
                PruneCodecSenders();
            }

            return verdict;
        }

        /// <summary>
        /// Checks a compact <c>PlayerReconnected</c> before any other
        /// lifecycle rule: it must name the new incarnation's unused
        /// <c>sender_index</c>, and its player snapshot must name the same
        /// one. A refusal never applies, under every policy; a default
        /// verdict means proceed.
        /// </summary>
        internal GateVerdict ValidateReconnectIndex(
            Guid playerId,
            uint? epoch,
            uint? senderIndex,
            PlayerInfo? player
        )
        {
            if (!_compactGameData)
            {
                return default;
            }

            string? failure = _senderIndexes.ValidateReconnect(
                playerId,
                epoch,
                senderIndex,
                player
            );
            return failure == null ? default : Refuse(failure, baseline: true);
        }

        /// <summary>
        /// Feeds a reconnected player's incarnation boundary. On a compact
        /// connection an accepted reconnect adds the new index to the
        /// table and supersedes the old one. A refused reconnect changes
        /// no sender index and no codec state.
        /// </summary>
        internal GateVerdict NotePlayerReconnected(
            Guid playerId,
            uint? epoch,
            uint? senderIndex = null,
            PlayerInfo? player = null
        )
        {
            bool accepted = _engine.NotePlayerReconnected(playerId, epoch, out string? diagnostic);
            GateVerdict verdict = Settle(accepted, diagnostic);

            // A refused announcement (Observe) surfaces, but names no incarnation the engine tracks.
            if (_compactGameData && accepted)
            {
                uint? oldIndex = _senderIndexes.LiveIndex(playerId);
                _senderIndexes.Reconnect(playerId, epoch, senderIndex, _engine);
                _codecs.PlayerReconnected(playerId, senderIndex, player, oldIndex);
            }

            return verdict;
        }

        /// <summary>Whether a v3 reconnect repeats the current incarnation.</summary>
        internal bool IsDuplicateReconnect(Guid playerId, uint? epoch)
        {
            return _engine.IsDuplicateReconnect(playerId, epoch);
        }

        /// <summary>Whether a reconnect names an incarnation already ended by a leave.</summary>
        internal bool IsRetiredReconnect(Guid playerId, uint? epoch)
        {
            return _engine.IsRetiredReconnect(playerId, epoch);
        }

        /// <summary>
        /// Feeds one GameData stamp; <paramref name="disposition"/> says
        /// whether the payload reaches the application. While quarantined,
        /// healthy room game data is suppressed too (until the next
        /// authoritative rebaseline).
        /// </summary>
        internal GateVerdict RecordGameData(
            in IncomingGameData gameData,
            out GameDataDisposition disposition
        )
        {
            bool accepted = _engine.RecordGameData(
                gameData.FromPlayer,
                gameData.Seq,
                gameData.Epoch,
                gameData.WireClass,
                gameData.WireKey,
                out disposition,
                out string? diagnostic
            );
            GateVerdict verdict = Settle(accepted, diagnostic);
            if (accepted && !verdict.Suppress && !verdict.Teardown)
            {
                if (disposition == GameDataDisposition.Stale)
                {
                    // Trailing pre-epoch data: consume the stamp, drop the payload.
                    verdict.Suppress = true;
                }
                else if (_quarantined && _policy == DeliveryViolationPolicy.Quarantine)
                {
                    verdict.Suppress = true;
                }
            }

            return verdict;
        }

        /// <summary>
        /// Feeds a delivery report's gaps and counters. A gap can cover a
        /// departed incarnation's tail, so a compact connection sweeps the
        /// sender-index table after it.
        /// </summary>
        internal GateVerdict RecordReport(in DeliveryReportMessage report)
        {
            bool accepted = _engine.RecordReport(
                report.Gaps,
                report.PerClass,
                out string? diagnostic
            );
            GateVerdict verdict = Settle(accepted, diagnostic);
            if (_compactGameData && !verdict.Suppress)
            {
                /*
                    A gap that can hide a stream frame, from a sender whose
                    stream this client holds, starts a stream recovery: a
                    later stream frame can depend on a missing one. Only a
                    withheld frame (unsupported_format) can be a stream
                    frame: zstd_stream goes only on reliable broadcasts,
                    and the other reasons omit latest and volatile values,
                    which a coalescing key can supersede on every tick.
                    Only a report the engine accepted has gaps: a refused
                    one (Observe) records none, so it starts no recovery.
                */
                if (accepted && _codecs.IsNegotiated && report.Gaps is not null)
                {
                    for (int i = 0; i < report.Gaps.Count; i++)
                    {
                        DeliveryGap gap = report.Gaps[i];
                        if (gap.Reason != DeliveryGapReason.UnsupportedFormat)
                        {
                            continue;
                        }

                        uint? index = _senderIndexes.IndexOf(gap.FromPlayer, gap.Epoch);
                        if (index.HasValue)
                        {
                            _codecs.DeliveryGap(index.GetValueOrDefault(), gap.ToSeq);
                        }
                    }
                }

                // A gap report can cover a departed incarnation's tail.
                _senderIndexes.Sweep(_engine);
                PruneCodecSenders();
            }

            return verdict;
        }

        /// <summary>Feeds one relay-stats interval.</summary>
        internal GateVerdict RecordRelayStats(in RelayStatsMessage stats)
        {
            return Settle(
                _engine.RecordRelayStats(
                    stats.IntervalMs,
                    stats.SentToYou,
                    stats.DroppedForYou,
                    stats.BackpressureEvents,
                    out string? diagnostic
                ),
                diagnostic
            );
        }

        /// <summary>
        /// Feeds an <c>Error(UNSUPPORTED_GAME_DATA_FORMAT)</c> frame.
        /// Before <c>ProtocolInfo</c> settles the negotiation, the frame
        /// is the server's pinned handshake downgrade notice (an
        /// unsupported requested <c>game_data_format</c>, sent before
        /// <c>Authenticated</c>): accepted exactly once — it pins the
        /// session to JSON by clearing the requested token — and fatal
        /// per policy on a repeat. After the negotiation it is the v3
        /// relay's unsupported-format advisory, accepted only after a
        /// causal report armed the expectation.
        /// </summary>
        internal GateVerdict ObserveUnsupportedFormatError()
        {
            if (!_protocolInfoSeen)
            {
                if (_downgradeNoticeSeen)
                {
                    return Refuse(
                        "delivery accountability violation: repeated"
                            + " Error(UnsupportedGameDataFormat) handshake downgrade notice",
                        baseline: false
                    );
                }

                /*
                    The notice outranks the request: the server pinned the
                    session to JSON, so the refused token must not
                    re-select at the ProtocolInfo resolution even if a
                    broken server then advertises it.
                */
                _downgradeNoticeSeen = true;
                _requestedFormatToken = null;
                _requestedFormat = GameDataFormatToken.Json;
                return default;
            }

            return Settle(
                _engine.ObserveUnsupportedFormatError(out string? diagnostic),
                diagnostic
            );
        }

        /// <summary>
        /// The <c>game_data_codecs</c> echo rules: the accepted list rides
        /// the capability, the capability rides <c>compact_game_data</c>
        /// and lists the accepted ids, and the list (unknown ids already
        /// dropped) is not empty. Null means valid.
        /// </summary>
        private static string? ValidateCodecEcho(
            GameDataCodecSet? listed,
            bool codecsEchoed,
            bool compactEchoed
        )
        {
            if (!codecsEchoed)
            {
                return listed.HasValue
                    ? "lifecycle violation: ProtocolInfo listed game_data_codecs "
                        + FormatCodecIds(listed.GetValueOrDefault())
                        + " without the game_data_codecs capability"
                    : null;
            }

            if (!compactEchoed)
            {
                return "lifecycle violation: ProtocolInfo enabled game_data_codecs without compact_game_data";
            }

            if (!listed.HasValue)
            {
                return "lifecycle violation: ProtocolInfo enabled game_data_codecs without listing the accepted codec ids";
            }

            /*
                Decoding already dropped the ids this client does not know,
                and it requests every codec it knows: the accepted set is a
                subset of the request, and must not be empty.
            */
            if (listed.GetValueOrDefault().IsEmpty)
            {
                return "lifecycle violation: ProtocolInfo accepted no codec among the requested "
                    + FormatCodecIds(GameDataCodecSet.All);
            }

            return null;
        }

        private static string FormatCodecIds(GameDataCodecSet codecs)
        {
            System.Text.StringBuilder text = new System.Text.StringBuilder("[");
            bool first = true;
            foreach (GameDataCodec codec in new[] { GameDataCodec.Zstd, GameDataCodec.ZstdStream })
            {
                if (!codecs.Contains(codec))
                {
                    continue;
                }

                if (!first)
                {
                    text.Append(", ");
                }

                text.Append(GameDataCodecSet.IdOf(codec).ToString(CultureInfo.InvariantCulture));
                first = false;
            }

            return text.Append(']').ToString();
        }

        private static bool ContainsToken(IReadOnlyList<string> formats, string token)
        {
            for (int i = 0; i < formats.Count; i++)
            {
                if (formats[i] == token)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Validates the advertised format list and settles the effective
        /// encoding from the requested token. A non-empty list must match
        /// the canonical negotiation order; the request survives only
        /// when the server advertises it.
        /// </summary>
        /// <summary>
        /// The <c>game_data_limits</c> cap of <paramref name="format"/>,
        /// or null when the server names none.
        /// </summary>
        /// <summary>
        /// Bytes on the wire of a client WebSocket frame with
        /// <paramref name="payloadLength"/> bytes: a two-byte header, the
        /// four-byte mask, and an extended length above 125 bytes. Used to
        /// weigh a <c>zstd</c> batch against its single frames.
        /// </summary>
        private static long ClientWebSocketFrameLength(int payloadLength)
        {
            int header =
                payloadLength > 65_535 ? 14
                : payloadLength > 125 ? 8
                : 6;
            return (long)payloadLength + header;
        }

        private static int? PayloadCapOf(
            IReadOnlyList<GameDataLimit>? limits,
            GameDataFormatToken format
        )
        {
            if (limits is null)
            {
                return null;
            }

            string token = BinaryGameDataFrame.WireToken(format);
            for (int i = 0; i < limits.Count; i++)
            {
                if (limits[i].Encoding == token)
                {
                    return (int)Math.Min(limits[i].MaxBytes, int.MaxValue);
                }
            }

            return null;
        }

        private bool TryFrameBatch(
            IReadOnlyList<byte[]> messages,
            GameDataClass classification,
            uint key,
            out byte[] wire
        )
        {
            wire = Array.Empty<byte>();
            if (
                !_codecs.TryEncodeBatch(
                    _negotiatedFormat,
                    messages,
                    classification,
                    Math.Min(_codecDecodeCap, CodecBodyLimit),
                    out CompactCodecSection section,
                    out byte[] body
                )
            )
            {
                return false;
            }

            CompactGameDataFrame frame = CompactGameDataFrame
                .ClientBroadcast(_negotiatedFormat, classification, key, body)
                .WithCodec(section, body);
            if (section.Codec == GameDataCodec.Zstd)
            {
                long singles = 0;
                for (int i = 0; i < messages.Count; i++)
                {
                    singles += ClientWebSocketFrameLength(
                        CompactGameDataFrame
                            .ClientBroadcast(_negotiatedFormat, classification, key, messages[i])
                            .ClientLength
                    );
                }

                if (ClientWebSocketFrameLength(frame.ClientLength) >= singles)
                {
                    return false;
                }
            }

            wire = new byte[frame.ClientLength];
            frame.WriteClient(wire);
            return true;
        }

        private bool ResolveFormatNegotiation(
            IReadOnlyList<string>? gameDataFormats,
            out string? refusal
        )
        {
            /*
                Resolve into a local and assign only on success: a rejected
                advertisement (a version-changing re-echo the canonical
                check refuses) must leave the already-settled encoding
                alone — state mutates after validation, never before.
            */
            GameDataFormatToken resolved = GameDataFormatToken.Json;
            if (gameDataFormats is null || gameDataFormats.Count == 0)
            {
                _negotiatedFormat = resolved;
                refusal = null;
                return true;
            }

            bool canonical =
                gameDataFormats.Count == 1 && gameDataFormats[0] == "json"
                || (
                    gameDataFormats.Count == 2
                    && gameDataFormats[0] == "json"
                    && gameDataFormats[1] == "message_pack"
                );
            if (!canonical)
            {
                refusal =
                    "lifecycle violation: ProtocolInfo game_data_formats ["
                    + string.Join(", ", gameDataFormats)
                    + "] does not match the canonical Server 0.8 negotiation order"
                    + " [json, message_pack?]";
                return false;
            }

            if (
                _requestedFormatToken is not null
                && ContainsToken(gameDataFormats, _requestedFormatToken)
            )
            {
                resolved = _requestedFormat;
            }

            _negotiatedFormat = resolved;
            refusal = null;
            return true;
        }

        /// <summary>Checks a compact snapshot's sender indexes; null means valid (or not compact).</summary>
        private string? ValidateSnapshotIndexes(string source, IReadOnlyList<PlayerInfo>? players)
        {
            return _compactGameData ? SenderIndexTable.ValidateSnapshot(source, players) : null;
        }

        /// <summary>
        /// Replaces the sender-index table with a snapshot that applies,
        /// as the Rust SDK does: one the engine accepted, or one it refused
        /// under Observe, which still proceeds. A suppressed snapshot never
        /// applies and clears the table.
        /// </summary>
        private void ApplySnapshotIndexes(
            IReadOnlyList<PlayerInfo>? players,
            in GateVerdict verdict
        )
        {
            if (!_compactGameData)
            {
                return;
            }

            if (!verdict.Suppress)
            {
                _senderIndexes.Replace(players);
            }
            else
            {
                _senderIndexes.Clear();
            }
        }

        /// <summary>A refusal through the configured policy.</summary>
        private GateVerdict Refuse(string diagnostic, bool baseline)
        {
            if (_policy == DeliveryViolationPolicy.Disconnect)
            {
                return new GateVerdict
                {
                    Suppress = true,
                    Teardown = true,
                    Diagnostic = diagnostic,
                };
            }

            if (_policy == DeliveryViolationPolicy.Quarantine)
            {
                _quarantined = true;
                return new GateVerdict { Suppress = true, Diagnostic = diagnostic };
            }

            /*
                Observe keeps the documented delivery behavior, except an
                authoritative baseline that fails validation: a broken
                roster must never replace the client's cursors.
            */
            if (baseline)
            {
                return new GateVerdict { Suppress = true, Diagnostic = diagnostic };
            }

            return new GateVerdict { Diagnostic = diagnostic };
        }

        /// <summary>Clears the quarantine latch when a baseline was accepted.</summary>
        private GateVerdict Accept(GateVerdict verdict)
        {
            if (!verdict.Suppress && !verdict.Teardown)
            {
                _quarantined = false;
            }

            return verdict;
        }

        /// <summary>
        /// Settles an engine call through the policy: an acceptance
        /// proceeds; a refusal becomes the policy's verdict.
        /// </summary>
        private GateVerdict Settle(bool accepted, string? diagnostic)
        {
            if (accepted)
            {
                return default;
            }

            return Refuse(diagnostic!, baseline: false);
        }

        /// <summary>
        /// Maps a decoded player onto an engine baseline. On v3 the stamps
        /// are mandatory (the paired refusal the reshaped engine API
        /// cannot see); on v2 the wire must omit them.
        /// </summary>
        private string? MapBaseline(
            in PlayerInfo player,
            string source,
            out SenderBaseline baseline
        )
        {
            baseline = default;
            if (_protocolV3)
            {
                if (!player.Epoch.HasValue || !player.Seq.HasValue)
                {
                    return "delivery accountability violation: v3 "
                        + source
                        + " omitted paired epoch/seq baseline for "
                        + player.Id;
                }

                baseline = new SenderBaseline(
                    player.Id,
                    player.Epoch.GetValueOrDefault(),
                    player.Seq.GetValueOrDefault()
                );
                return null;
            }

            if (player.Epoch.HasValue || player.Seq.HasValue)
            {
                return "delivery accountability violation: v2 "
                    + source
                    + " exposed delivery baseline ("
                    + FormatOptionalUInt(player.Epoch)
                    + ", "
                    + FormatOptionalULong(player.Seq)
                    + ") for "
                    + player.Id;
            }

            return null;
        }

        /// <summary>
        /// Maps a decoded roster onto engine baselines. On v3 the stamps
        /// are mandatory (the paired refusal the reshaped engine API
        /// cannot see); on v2 the wire must omit them and the roster maps
        /// to no senders — the engine's v2 floor is the empty roster.
        /// A <see langword="null"/> roster maps to no senders (a default
        /// struct's snapshot, never a crash).
        /// </summary>
        private List<SenderBaseline>? MapRoster(
            IReadOnlyList<PlayerInfo>? players,
            string source,
            out string? failure
        )
        {
            List<SenderBaseline> mapped = new List<SenderBaseline>(players?.Count ?? 0);
            int count = players?.Count ?? 0;
            for (int i = 0; i < count; i++)
            {
                failure = MapBaseline(players![i], source, out SenderBaseline baseline);
                if (failure != null)
                {
                    return null;
                }

                if (_protocolV3)
                {
                    mapped.Add(baseline);
                }
            }

            failure = null;
            return mapped;
        }

        private static string FormatOptionalUInt(uint? value)
        {
            return value.HasValue
                ? value.GetValueOrDefault().ToString(CultureInfo.InvariantCulture)
                : "None";
        }

        private static string FormatOptionalULong(ulong? value)
        {
            return value.HasValue
                ? value.GetValueOrDefault().ToString(CultureInfo.InvariantCulture)
                : "None";
        }
    }
}
