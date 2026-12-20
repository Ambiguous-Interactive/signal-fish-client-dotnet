#nullable enable
namespace SignalFish.Client.Polling
{
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using SignalFish.Client.Core;
    using SignalFish.Client.Protocol;
    using SignalFish.Client.Transport;
    using SignalFish.Client.V3;

    /// <summary>
    /// Frame-driven client for Unity <c>Update()</c>-style loops: every
    /// <see cref="Poll"/> synchronously consumes up to the configured frame
    /// budget from the transport, decodes each frame to at most one
    /// <see cref="PollEvent"/>, applies session facts to the state machine,
    /// and keeps the connection alive on the injected clock (~30 s ping,
    /// 2x-ping liveness timeout). Commands (<c>SendJoinRoom</c> and
    /// siblings) are admitted on the calling thread — a refused command
    /// never touches the wire — encoded, and handed to the transport
    /// fire-and-forget; a failed send folds back into the next poll.
    /// Zero allocation on an idle poll: the single outstanding receive is
    /// issued once and re-issued only when a frame was actually delivered,
    /// so idle polls only observe task completion. Not thread-safe —
    /// construct, connect, send, poll, and drain on one thread (the game
    /// loop's); async sends complete on the thread pool and their failure
    /// is folded back into the next poll. The transport serializes
    /// concurrent sends, so back-to-back commands in one loop tick reach
    /// the wire in dispatch order on runtimes with FIFO wake-ups.
    /// </summary>
    public sealed class SignalFishPollingClient : IAsyncDisposable, IMeshSignaling
    {
        /// <summary>Gets the derived connection phase.</summary>
        public ConnectionPhase Phase => _machine.Phase;

        /// <summary>Gets a value indicating whether the session is live (not terminal).</summary>
        public bool IsConnected => _machine.IsConnected;

        /// <summary>Gets a value indicating whether the server authenticated this connection.</summary>
        public bool IsAuthenticated => _machine.IsAuthenticated;

        /// <summary>Gets the confirmed membership; absent outside a confirmed room.</summary>
        public RoomMembership Membership => _machine.Membership;

        /// <summary>
        /// Gets one coherent snapshot of the session state (phase fields,
        /// membership identity, latest reconnection token) — prefer it
        /// whenever multiple fields must describe the same instant.
        /// </summary>
        public ClientSnapshot Snapshot
        {
            get
            {
                ClientSnapshot snapshot = _machine.CreateSnapshot();
                return snapshot.WithDeliveryState(
                    _deliveryGate.Quarantined,
                    _deliveryGate.IsCompactGameDataNegotiated,
                    _deliveryGate.AcceptedGameDataCodecs
                );
            }
        }

        /// <summary>Gets the in-flight directed room operation, if any.</summary>
        public PendingRoomOperation PendingOperation => _machine.PendingOperation;

        /// <summary>Gets the number of events waiting to be drained.</summary>
        public int PendingEventCount => _events.Count + _events.OverflowCount;

        private readonly ITransport _transport;
        private readonly ISignalFishClock _clock;
        private readonly PollingClientOptions _options;
        private readonly SignalFishStateMachine _machine;
        private readonly EventRingBuffer _events;
        private readonly FrameBufferWriter _sendBuffer;
        private readonly DeliveryGate _deliveryGate;
        private readonly GameDataBatcher _batcher;
        private readonly List<byte[]> _batchFrames = new List<byte[]>();
        private Task<TransportFrame>? _pendingReceive;
        private Task _transportCleanup = Task.CompletedTask;
        private bool _connectCalled;
        private bool _terminal;
        private volatile bool _sendFailed;
        private long _lastServerFrameMs;
        private long _lastPingMs;

        /// <summary>Creates the client over an (unconnected) transport.</summary>
        public SignalFishPollingClient(
            ITransport transport,
            ISignalFishClock clock,
            PollingClientOptions? options = null
        )
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            _options = options ?? new PollingClientOptions();
            _machine = new SignalFishStateMachine();
            _events = new EventRingBuffer(_options.EventCapacity, _options.EventCapacity - 2);
            _sendBuffer = new FrameBufferWriter();
            _deliveryGate = new DeliveryGate(_options.ViolationPolicy);
            _batcher = new GameDataBatcher(_options.GameDataBatching);
            _deliveryGate.SetClientFrameCap(transport);
        }

        /// <summary>
        /// Connects the transport and anchors heartbeat timing. May be
        /// called once per client instance; a failure leaves the client
        /// unusable (construct a fresh client to retry).
        /// </summary>
        public async Task ConnectAsync(Uri endpoint, CancellationToken ct = default)
        {
            if (endpoint is null)
            {
                throw new ArgumentNullException(nameof(endpoint));
            }

            if (_terminal)
            {
                throw new InvalidOperationException(
                    "The polling client session is terminal; construct a new client."
                );
            }

            if (_connectCalled)
            {
                throw new InvalidOperationException("ConnectAsync may be called once per client.");
            }

            _connectCalled = true;
            await _transport.ConnectAsync(endpoint, ct).ConfigureAwait(false);

            _machine.Apply(SessionEvent.From(SessionEventKind.TransportReady));
            _events.TryEnqueue(PollEvent.TransportReady());
            long now = _clock.ElapsedMilliseconds;
            _lastServerFrameMs = now;
            _lastPingMs = now;
            EnsurePendingReceive();
        }

        /// <summary>
        /// Consumes queued transport frames (up to the per-poll budget and
        /// the event-ring capacity), applies their session facts, enqueues
        /// one event per frame, and runs heartbeat/liveness timing.
        /// Returns the number of frames consumed. Inert once terminal.
        /// </summary>
        public int Poll()
        {
            int regularEventCap = _options.EventCapacity - 2;
            _events.Refill();
            if (_terminal)
            {
                return 0;
            }

            if (_sendFailed)
            {
                Teardown(new TransportClose(FramePipeline.LivenessCloseCode));
                return 0;
            }

            /*
                The end of the application's tick: the batch held since the
                last poll leaves before this poll applies new room state.
            */
            _batcher.FlushIfDue(
                _deliveryGate,
                _clock.ElapsedMilliseconds,
                endOfTick: true,
                _batchFrames
            );
            DispatchBatchFrames();

            /*
                Two ring slots are always reserved for the terminal
                Disconnected event and the margin a two-event frame (a
                delivery violation plus its payload) consumes: a teardown
                on a full ring (heartbeat timeout, ping failure, dispose)
                must never lose the one event the game cannot reconstruct
                from Phase.
            */
            int frames = 0;
            while (
                frames < _options.MaxFramesPerPoll
                && _events.OverflowCount == 0
                && _events.Count < regularEventCap
                && TryTakeFrame(out TransportFrame frame)
            )
            {
                frames++;
                ProcessFrame(frame);
                if (_terminal)
                {
                    break;
                }
            }

            if (!_terminal)
            {
                NoteBlockedIntake();
            }

            if (!_terminal)
            {
                SendCodecResyncs();
                RunHeartbeat();
            }

            return frames;
        }

        /// <summary>
        /// Starts a drain walk over the pending events (oldest first).
        /// Enumerate to consume: <c>foreach (PollEvent ev in
        /// client.DrainEvents()) { ... }</c>; breaking early keeps the
        /// unconsumed tail for the next drain. The walk includes the
        /// events of a codec batch that did not fit the ring, and the
        /// terminal <c>Disconnected</c> behind them, so a drain after
        /// <see cref="DisposeAsync"/> needs no <see cref="Poll"/>.
        /// </summary>
        public EventDrain DrainEvents()
        {
            return _events.DrainEvents();
        }

        /// <summary>
        /// Tears the session down (idempotent) and disposes the transport.
        /// Completes when the transport's disposal completes (the same
        /// task when a poll already tore the session down).
        /// </summary>
        public ValueTask DisposeAsync()
        {
            Teardown(new TransportClose(0));

            // Teardown already cleared the codec state; this releases the rest.
            _deliveryGate.Dispose();
            return new ValueTask(_transportCleanup);
        }

        /// <summary>
        /// Sends the application handshake. In allowlist mode this must be
        /// the first message; in open mode it is optional but must precede
        /// every application message when used — the server, not this
        /// client, rejects a late or repeated handshake.
        /// </summary>
        public CommandSend SendAuthenticate(in AuthenticateMessage message)
        {
            if (!AdmitForSend(ClientCommand.Authenticate, out AdmissionError refusal))
            {
                return CommandSend.Refused(refusal);
            }

            /*
                The requested encoding and capabilities ride the wire: the
                gate resolves them against ProtocolInfo's advertisement.
            */
            AuthenticateMessage handshake = GameDataCodecNegotiation.ApplyRequest(
                message,
                _options.CompactGameData,
                _options.GameDataCodecs
            );
            _deliveryGate.NoteRequestedFormat(handshake.GameDataFormat);
            _deliveryGate.NoteRequestedCapabilities(handshake.RequestedCapabilities);
            _sendBuffer.Reset();
            EnvelopeWriter.WriteAuthenticate(_sendBuffer, handshake);
            DispatchEncodedFrame();
            return CommandSend.Admitted;
        }

        /// <summary>
        /// Joins (or creates) a room as a player and arms the join fence
        /// until <c>RoomJoined</c> or <c>RoomJoinFailed</c>.
        /// </summary>
        public CommandSend SendJoinRoom(in JoinRoomMessage message)
        {
            if (!AdmitForSend(ClientCommand.JoinRoom, out AdmissionError refusal))
            {
                return CommandSend.Refused(refusal);
            }

            _sendBuffer.Reset();
            EnvelopeWriter.WriteJoinRoom(_sendBuffer, message);
            _machine.Arm(PendingRoomOperation.JoinPlayer);
            DispatchEncodedFrame();
            return CommandSend.Admitted;
        }

        /// <summary>
        /// Joins a room as a spectator and arms the spectator-join fence
        /// until <c>SpectatorJoined</c> or <c>SpectatorJoinFailed</c>.
        /// </summary>
        public CommandSend SendJoinAsSpectator(in JoinAsSpectatorMessage message)
        {
            if (!AdmitForSend(ClientCommand.JoinAsSpectator, out AdmissionError refusal))
            {
                return CommandSend.Refused(refusal);
            }

            _sendBuffer.Reset();
            EnvelopeWriter.WriteJoinAsSpectator(_sendBuffer, message);
            _machine.Arm(PendingRoomOperation.JoinSpectator);
            DispatchEncodedFrame();
            return CommandSend.Admitted;
        }

        /// <summary>
        /// Reclaims a prior seat with the server-issued token and arms the
        /// reconnect fence until <c>Reconnected</c> or
        /// <c>ReconnectionFailed</c>.
        /// </summary>
        public CommandSend SendReconnect(in ReconnectMessage message)
        {
            if (!AdmitForSend(ClientCommand.Reconnect, out AdmissionError refusal))
            {
                return CommandSend.Refused(refusal);
            }

            _sendBuffer.Reset();
            EnvelopeWriter.WriteReconnect(_sendBuffer, message);
            _machine.Arm(PendingRoomOperation.ReconnectPlayer);
            DispatchEncodedFrame();
            return CommandSend.Admitted;
        }

        /// <summary>Toggles this player's readiness flag; the answer arrives as <c>LobbyStateChanged</c>.</summary>
        public CommandSend SendPlayerReady()
        {
            return SendPayloadless(ClientCommand.SetReady, EnvelopeWriter.WritePlayerReady);
        }

        /// <summary>
        /// Requests (or relinquishes) the room authority; the answers arrive
        /// as <c>AuthorityResponse</c> and, on a move, <c>AuthorityChanged</c>
        /// (also mirrored in <see cref="Snapshot"/>). Refused for spectators
        /// and for a relinquish while not holding the authority.
        /// </summary>
        public CommandSend SendAuthorityRequest(bool becomeAuthority)
        {
            if (
                !AdmitForSend(
                    ClientCommand.RequestAuthority,
                    becomeAuthority,
                    out AdmissionError refusal
                )
            )
            {
                return CommandSend.Refused(refusal);
            }

            _sendBuffer.Reset();
            EnvelopeWriter.WriteAuthorityRequest(
                _sendBuffer,
                new AuthorityRequestMessage(becomeAuthority)
            );
            DispatchEncodedFrame();
            return CommandSend.Admitted;
        }

        /// <summary>Requests the game start (readiness and authority rules apply server-side).</summary>
        public CommandSend SendStartGame()
        {
            return SendPayloadless(ClientCommand.StartGame, EnvelopeWriter.WriteStartGame);
        }

        /// <summary>
        /// Leaves the current room as a player and arms the leave fence
        /// until <c>RoomLeft</c>.
        /// </summary>
        public CommandSend SendLeaveRoom()
        {
            return SendPayloadless(ClientCommand.LeaveRoom, EnvelopeWriter.WriteLeaveRoom);
        }

        /// <summary>
        /// Leaves the current room as a spectator and arms the
        /// spectator-leave fence until <c>SpectatorLeft</c>.
        /// </summary>
        public CommandSend SendLeaveSpectator()
        {
            return SendPayloadless(
                ClientCommand.LeaveSpectator,
                EnvelopeWriter.WriteLeaveSpectator
            );
        }

        /// <summary>Relays a game-data payload to the other players (player role only).</summary>
        public CommandSend SendGameData(in GameDataMessage message)
        {
            if (
                !AdmitForSend(ClientCommand.SendGameData, message.Class, out AdmissionError refusal)
            )
            {
                return CommandSend.Refused(refusal);
            }

            _sendBuffer.Reset();
            EnvelopeWriter.WriteGameData(_sendBuffer, message);
            DispatchEncodedFrame();
            return CommandSend.Admitted;
        }

        /// <summary>
        /// Relays one reliable binary game-data payload to the other
        /// players (player role, negotiated v3, non-JSON game-data
        /// encoding). The payload rides the wire as one binary frame:
        /// verbatim, or as a compact frame when the connection negotiated
        /// <c>compact_game_data</c>.
        /// </summary>
        public CommandSend SendBinaryGameData(ReadOnlyMemory<byte> payload)
        {
            return SendBinaryGameData(payload, GameDataClass.Reliable);
        }

        /// <summary>
        /// Relays one classified binary game-data payload to the other
        /// players. <see cref="GameDataClass.Reliable"/> works on every
        /// binary connection; <see cref="GameDataClass.Latest"/> (with its
        /// <paramref name="key"/>) and <see cref="GameDataClass.Volatile"/>
        /// need a connection that negotiated <c>compact_game_data</c>
        /// (<see cref="AdmissionError.CompactGameDataNotNegotiated"/>
        /// otherwise), because only a compact frame has a class field.
        /// With <see cref="PollingClientOptions.GameDataBatching"/> on, the
        /// message may wait in the held game-data batch (see
        /// <see cref="FlushGameData"/>).
        /// </summary>
        /// <param name="payload">The payload in the negotiated binary encoding.</param>
        /// <param name="classification">The delivery class.</param>
        /// <param name="key">The coalescing key (used by <see cref="GameDataClass.Latest"/> only).</param>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <paramref name="classification"/> is not Reliable, Latest, or Volatile.
        /// </exception>
        public CommandSend SendBinaryGameData(
            ReadOnlyMemory<byte> payload,
            GameDataClass classification,
            uint key = 0
        )
        {
            return SendBinaryGameDataCore(payload, classification, key, flush: false);
        }

        /// <summary>
        /// Relays one reliable binary game-data payload, and flushes the
        /// held game-data batch with it (see
        /// <see cref="SendBinaryGameDataAndFlush(ReadOnlyMemory{byte}, GameDataClass, uint)"/>).
        /// </summary>
        public CommandSend SendBinaryGameDataAndFlush(ReadOnlyMemory<byte> payload)
        {
            return SendBinaryGameDataAndFlush(payload, GameDataClass.Reliable);
        }

        /// <summary>
        /// Relays one classified binary game-data payload, and flushes the
        /// held game-data batch with it, for a message that must not wait.
        /// With <see cref="PollingClientOptions.GameDataBatching"/> off, or
        /// on a connection without game-data codecs, this is
        /// <see cref="SendBinaryGameData(ReadOnlyMemory{byte}, GameDataClass, uint)"/>.
        /// Otherwise the message joins the held batch, and the batch leaves
        /// now: the messages held before it go in the same flush, so the
        /// send order stays the same.
        /// </summary>
        /// <param name="payload">The payload in the negotiated binary encoding.</param>
        /// <param name="classification">The delivery class.</param>
        /// <param name="key">The coalescing key (used by <see cref="GameDataClass.Latest"/> only).</param>
        /// <exception cref="ArgumentOutOfRangeException">
        /// <paramref name="classification"/> is not Reliable, Latest, or Volatile.
        /// </exception>
        public CommandSend SendBinaryGameDataAndFlush(
            ReadOnlyMemory<byte> payload,
            GameDataClass classification,
            uint key = 0
        )
        {
            return SendBinaryGameDataCore(payload, classification, key, flush: true);
        }

        /// <summary>
        /// Sends the held game-data batch now (see
        /// <see cref="PollingClientOptions.GameDataBatching"/>). Every
        /// <see cref="Poll"/> already flushes a per-tick batch; with a
        /// window, this sends the held messages without waiting for the
        /// window. Nothing is sent when no message is held. Refused with
        /// <see cref="AdmissionError.NotConnected"/> when the client has
        /// no live connection (never connected, or ended), also when no
        /// message is held: the held messages are dropped with the
        /// connection.
        /// </summary>
        public CommandSend FlushGameData()
        {
            if (!_connectCalled || _terminal)
            {
                return CommandSend.Refused(AdmissionError.NotConnected);
            }

            _batcher.Flush(_deliveryGate, _batchFrames);
            DispatchBatchFrames();
            return CommandSend.Admitted;
        }

        /// <summary>
        /// Relays an opaque WebRTC signal to one peer of the latest
        /// <c>SessionPlan</c> (player role, negotiated v3); the server
        /// forwards it verbatim and recipients discard stale generations, so
        /// the send is stamped and checked against the plan's admission
        /// state: refused with
        /// <see cref="AdmissionError.SessionPlanUnavailable"/> while no plan
        /// has been observed, the selected transport is not webrtc, or the
        /// target is not a plan peer, and with
        /// <see cref="AdmissionError.StaleSessionGeneration"/> when the
        /// signal's generation is not the latest plan's.
        /// </summary>
        public CommandSend SendSignal(in SignalMessage message)
        {
            if (!AdmitForSend(ClientCommand.SendSignal, out AdmissionError refusal))
            {
                return CommandSend.Refused(refusal);
            }

            if (!_machine.SessionPlanSeen)
            {
                return CommandSend.Refused(AdmissionError.SessionPlanUnavailable);
            }

            if (
                _machine.SessionGeneration is not null
                && _machine.SessionGeneration != message.Generation
            )
            {
                return CommandSend.Refused(AdmissionError.StaleSessionGeneration);
            }

            /*
                A non-canonical generation can never be the live server
                generation; refuse it before the writer's backstop turns an
                admitted send into a throw.
            */
            if (!EnvelopeWriter.IsCanonicalUuid(message.Generation))
            {
                return CommandSend.Refused(AdmissionError.StaleSessionGeneration);
            }

            if (
                _machine.SessionTransport != SessionTransport.WebRtc
                || !EnvelopeWriter.IsCanonicalUuid(message.To)
                || !_machine.IsSessionPeer(new Guid(message.To))
            )
            {
                return CommandSend.Refused(AdmissionError.SessionPlanUnavailable);
            }

            _sendBuffer.Reset();
            EnvelopeWriter.WriteSignal(_sendBuffer, message);
            DispatchEncodedFrame();
            return CommandSend.Admitted;
        }

        /// <summary>
        /// Reports this connection's data-path transport state (player
        /// role, negotiated v3); the server fans the report out to the
        /// peer set as informational <c>PeerTransportStatus</c> traffic.
        /// </summary>
        public CommandSend SendTransportStatus(in TransportStatusMessage message)
        {
            if (!AdmitForSend(ClientCommand.SendTransportStatus, out AdmissionError refusal))
            {
                return CommandSend.Refused(refusal);
            }

            _sendBuffer.Reset();
            EnvelopeWriter.WriteTransportStatus(_sendBuffer, message);
            DispatchEncodedFrame();
            return CommandSend.Admitted;
        }

        /// <summary>
        /// Publishes self-declared engine connection info to the room
        /// (player role); the server repeats it to peers as the raw
        /// material a <c>host</c> + <c>direct</c> plan is projected from.
        /// v2-compatible: admission never demands a negotiated-v3
        /// connection.
        /// </summary>
        public CommandSend SendProvideConnectionInfo(in ProvideConnectionInfoMessage message)
        {
            if (!AdmitForSend(ClientCommand.ProvideConnectionInfo, out AdmissionError refusal))
            {
                return CommandSend.Refused(refusal);
            }

            _sendBuffer.Reset();
            EnvelopeWriter.WriteProvideConnectionInfo(_sendBuffer, message);
            DispatchEncodedFrame();
            return CommandSend.Admitted;
        }

        /// <summary>
        /// Synchronous admission on the poll thread; a refused command never
        /// touches the wire. Sends before <see cref="ConnectAsync"/> are
        /// refused (the machine alone cannot see the connect call).
        /// </summary>
        private bool AdmitForSend(ClientCommand command, out AdmissionError refusal)
        {
            return AdmitForSend(command, becomeAuthority: true, out refusal);
        }

        private bool AdmitForSend(
            ClientCommand command,
            bool becomeAuthority,
            out AdmissionError refusal
        )
        {
            return AdmitForSend(command, GameDataClass.Reliable, becomeAuthority, out refusal);
        }

        private bool AdmitForSend(
            ClientCommand command,
            GameDataClass delivery,
            out AdmissionError refusal
        )
        {
            return AdmitForSend(command, delivery, becomeAuthority: true, out refusal);
        }

        private bool AdmitForSend(
            ClientCommand command,
            GameDataClass delivery,
            bool becomeAuthority,
            out AdmissionError refusal
        )
        {
            if (!_connectCalled || _terminal)
            {
                refusal = AdmissionError.NotConnected;
                return false;
            }

            return _machine.TryAdmit(command, delivery, becomeAuthority, out refusal);
        }

        /// <summary>Encodes and dispatches a payload-less command.</summary>
        private CommandSend SendPayloadless(ClientCommand command, Action<FrameBufferWriter> write)
        {
            if (!AdmitForSend(command, out AdmissionError refusal))
            {
                return CommandSend.Refused(refusal);
            }

            _sendBuffer.Reset();
            write(_sendBuffer);
            PendingRoomOperation? fence = SignalFishStateMachine.PendingOperationFor(command);
            if (fence is not null)
            {
                _machine.Arm(fence.GetValueOrDefault());
            }

            DispatchEncodedFrame();
            return CommandSend.Admitted;
        }

        private CommandSend SendBinaryGameDataCore(
            ReadOnlyMemory<byte> payload,
            GameDataClass classification,
            uint key,
            bool flush
        )
        {
            DeliveryGate.RequireBinaryClass(classification);
            if (
                !AdmitForSend(
                    ClientCommand.SendBinaryGameData,
                    classification,
                    out AdmissionError refusal
                )
            )
            {
                return CommandSend.Refused(refusal);
            }

            if (!_deliveryGate.IsBinaryGameDataNegotiated)
            {
                return CommandSend.Refused(AdmissionError.BinaryFormatNotNegotiated);
            }

            if (
                classification != GameDataClass.Reliable
                && !_deliveryGate.IsCompactGameDataNegotiated
            )
            {
                return CommandSend.Refused(AdmissionError.CompactGameDataNotNegotiated);
            }

            _batcher.Push(
                _deliveryGate,
                payload,
                classification,
                key,
                flush,
                _clock.ElapsedMilliseconds,
                _batchFrames
            );
            DispatchBatchFrames();
            return CommandSend.Admitted;
        }

        /// <summary>
        /// Hands the encoded frame to the transport fire-and-forget: the
        /// copy outlives the next encode on this buffer, and a dead wire
        /// folds into the next poll.
        /// </summary>
        private void DispatchEncodedFrame()
        {
            /*
                Any other command flushes the held game-data batch first,
                so the order on the wire is the order of the calls.
            */
            _batcher.Flush(_deliveryGate, _batchFrames);
            DispatchBatchFrames();
            _ = SendFrameAsync(_sendBuffer.WrittenSpan.ToArray(), binary: false);
        }

        /// <summary>Hands the framed game data of a send or a flush to the transport, in order.</summary>
        private void DispatchBatchFrames()
        {
            for (int i = 0; i < _batchFrames.Count; i++)
            {
                DispatchBinaryFrame(_batchFrames[i]);
            }

            _batchFrames.Clear();
        }

        /// <summary>
        /// Hands the raw binary payload to the transport fire-and-forget
        /// (no envelope: binary game data is the payload itself); the same
        /// dead-wire folding as an encoded frame.
        /// </summary>
        private void DispatchBinaryFrame(byte[] wire)
        {
            _ = SendFrameAsync(wire, binary: true);
        }

        private void ProcessFrame(TransportFrame frame)
        {
            _lastServerFrameMs = _clock.ElapsedMilliseconds;
            FramePipeline.Translate(
                frame,
                _options.MaxFrameBytes,
                _deliveryGate,
                _machine,
                out FrameTranslation translated
            );
            if (translated.HasFact)
            {
                _machine.Apply(translated.Fact);
            }

            if (translated.HasViolation)
            {
                _events.TryEnqueue(translated.Violation);
            }

            if (translated.IsClose)
            {
                Teardown(translated.Close);
                return;
            }

            if (translated.HasEvent)
            {
                _events.TryEnqueue(translated.Event);
            }

            if (translated.MoreEvents is not null)
            {
                // A batch's events beyond the ring's room wait in its overflow, in order.
                for (int i = 0; i < translated.MoreEvents.Count; i++)
                {
                    _events.Overflow(translated.MoreEvents[i]);
                }

                _events.Refill();
            }
        }

        /// <summary>
        /// While a batch's events block intake, a frame that waits in the
        /// transport is server activity: the client, not the server, does
        /// not read. Liveness then does not count the wait as server
        /// silence. With no frame waiting, the timeout runs as usual. A
        /// close or a failed receive is the end of the connection, not
        /// activity: the session ends at once with that close, and its
        /// <c>Disconnected</c> event waits behind the batch's events.
        /// </summary>
        private void NoteBlockedIntake()
        {
            if (_events.OverflowCount == 0 || !EnsurePendingReceive())
            {
                return;
            }

            Task<TransportFrame> pending = _pendingReceive!;
            if (!pending.IsCompleted)
            {
                return;
            }

            if (pending.IsCompletedSuccessfully && !pending.Result.IsClose)
            {
                _lastServerFrameMs = _clock.ElapsedMilliseconds;
                return;
            }

            // A failed receive tears the session down in the take; a close frame does in its processing.
            if (TryTakeFrame(out TransportFrame close))
            {
                ProcessFrame(close);
            }
        }

        /// <summary>
        /// Sends a <c>GameDataCodecResync</c> for every stream recovery that
        /// asks (a new one, or one whose last request is a second old).
        /// </summary>
        private void SendCodecResyncs()
        {
            long now = _clock.ElapsedMilliseconds;
            while (_deliveryGate.TryTakeCodecResync(now, out uint senderIndex))
            {
                _sendBuffer.Reset();
                EnvelopeWriter.WriteGameDataCodecResync(_sendBuffer, senderIndex);
                DispatchEncodedFrame();
            }
        }

        private bool TryTakeFrame(out TransportFrame frame)
        {
            frame = default;
            if (!EnsurePendingReceive())
            {
                return false;
            }

            Task<TransportFrame> pending = _pendingReceive!;
            if (!pending.IsCompleted)
            {
                return false;
            }

            _pendingReceive = null;
            if (!pending.IsCompletedSuccessfully)
            {
                /*
                    Faulted/canceled receive: the close path (or a socket
                    failure). The close frame delivery and the thrown
                    TransportClosedException carry the same code.
                */
                TransportClose close = new TransportClose(FramePipeline.LivenessCloseCode);
                if (pending.Exception?.InnerException is TransportClosedException closed)
                {
                    close = closed.Close;
                }

                Teardown(close);
                return false;
            }

            /*
                Delivered: the next receive is issued lazily (by the next
                take), never eagerly here — the frame may be the close, and
                issuing past it would throw mid-poll.
            */
            frame = pending.Result;
            return true;
        }

        /// <summary>
        /// Issues the single outstanding receive when none is in flight.
        /// A transport that throws synchronously (already closed) tears the
        /// session down with the thrown close code.
        /// </summary>
        private bool EnsurePendingReceive()
        {
            if (_pendingReceive is not null)
            {
                return true;
            }

            try
            {
                _pendingReceive = _transport.ReceiveAsync().AsTask();
                return true;
            }
            catch (TransportClosedException closed)
            {
                Teardown(closed.Close);
                return false;
            }
        }

        private void RunHeartbeat()
        {
            long now = _clock.ElapsedMilliseconds;
            if (now - _lastServerFrameMs >= _options.HeartbeatTimeoutMilliseconds)
            {
                // No server frame within the liveness window: the session is dead.
                Teardown(new TransportClose(FramePipeline.LivenessCloseCode));
                return;
            }

            if (now - _lastPingMs >= _options.HeartbeatIntervalMilliseconds)
            {
                _lastPingMs = now;
                SendPing();
            }
        }

        private void SendPing()
        {
            _sendBuffer.Reset();
            EnvelopeWriter.WritePing(_sendBuffer);
            DispatchEncodedFrame();
        }

        private async Task SendFrameAsync(byte[] frame, bool binary)
        {
            try
            {
                ValueTask<int> send = binary
                    ? _transport.SendBinaryAsync(frame)
                    : _transport.SendAsync(frame);
                if (!send.IsCompletedSuccessfully)
                {
                    await send.ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                /*
                    A dead wire surfaces here (close, abort, socket error).
                    Record only: teardown runs on the poll thread so the
                    session state never mutates off-thread.
                */
                _sendFailed = true;
            }
        }

        /// <summary>
        /// Observes the in-flight receive abandoned by teardown so a late
        /// fault can never surface as an unobserved task exception.
        /// </summary>
        private void ObserveAbandonedReceive()
        {
            Task<TransportFrame>? abandoned = Interlocked.Exchange(ref _pendingReceive, null);
            abandoned?.ContinueWith(
                static finished => _ = finished.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default
            );
        }

        private void Teardown(TransportClose close)
        {
            if (_terminal)
            {
                return;
            }

            _terminal = true;
            _batcher.Clear();
            _deliveryGate.ObserveTerminal();
            _machine.Apply(SessionEvent.From(SessionEventKind.Disconnected));
            if (_events.OverflowCount > 0)
            {
                // Last, behind the batch events still waiting for the ring.
                _events.Overflow(PollEvent.Disconnected(close));
            }
            else
            {
                _events.TryEnqueue(PollEvent.Disconnected(close));
            }

            _transportCleanup = DisposeTransportQuietlyAsync();
        }

        private async Task DisposeTransportQuietlyAsync()
        {
            try
            {
                await _transport.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Teardown is best-effort; the session is already terminal.
            }
        }
    }
}
