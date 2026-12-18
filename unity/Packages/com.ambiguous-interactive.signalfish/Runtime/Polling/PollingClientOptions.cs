#nullable enable
namespace SignalFish.Client.Polling
{
    using System;
    using SignalFish.Client.Core;

    /// <summary>
    /// Budgets and heartbeat timing for <see cref="SignalFishPollingClient"/>.
    /// Defaults match the protocol's per-poll discipline: at most 64 frames
    /// per poll (frames above the budget stay queued in the transport for
    /// the next poll), a 64 KiB per-frame bound (the server's outbound
    /// limit can raise it after <c>ProtocolInfo</c>), a 256-event ring, a ~30 s
    /// ping cadence, and a 2x-ping liveness timeout that declares the
    /// session dead.
    /// </summary>
    public sealed class PollingClientOptions
    {
        /// <summary>The default per-poll frame budget.</summary>
        public const int DefaultMaxFramesPerPoll = 64;

        /// <summary>
        /// The default inbound frame cap in bytes. After <c>ProtocolInfo</c>,
        /// the server's <c>max_outbound_message_size</c> can raise the cap
        /// (see <see cref="MaxFrameBytes"/>).
        /// </summary>
        public const int DefaultMaxFrameBytes = 64 * 1024;

        /// <summary>The default event-ring capacity.</summary>
        public const int DefaultEventCapacity = 256;

        /// <summary>The default heartbeat cadence in milliseconds.</summary>
        public const int DefaultHeartbeatIntervalMilliseconds = 30_000;

        /// <summary>The default liveness timeout in milliseconds (silence longer than this is death).</summary>
        public const int DefaultHeartbeatTimeoutMilliseconds = 60_000;

        /// <summary>Gets the maximum number of transport frames consumed per <c>Poll</c>.</summary>
        public int MaxFramesPerPoll { get; }

        /// <summary>
        /// Gets the configured inbound frame cap in bytes. Before
        /// <c>ProtocolInfo</c>, and on a connection whose <c>ProtocolInfo</c>
        /// gives no <c>max_outbound_message_size</c> (negotiated v2), this
        /// value is the cap. After a <c>ProtocolInfo</c> that gives
        /// <c>max_outbound_message_size</c> (8 MiB by default, at most
        /// 64 MiB), the cap is the larger of the two values: the server
        /// can send frames up to its own limit, so a smaller value does not
        /// refuse them. A frame above the cap is a protocol violation: the
        /// client reports <c>ProtocolViolation</c> and drops the frame. Each
        /// new connection starts again from this value.
        /// </summary>
        public int MaxFrameBytes { get; }

        /// <summary>
        /// Gets the event-ring capacity (minimum 3: one slot is reserved
        /// for the terminal Disconnected event, one for the two-event
        /// frame a delivery violation produces); a full ring pauses frame
        /// consumption until drained.
        /// </summary>
        public int EventCapacity { get; }

        /// <summary>Gets the heartbeat cadence in milliseconds (elapsed since the last ping sent).</summary>
        public int HeartbeatIntervalMilliseconds { get; }

        /// <summary>
        /// Gets the liveness timeout in milliseconds: when no server frame
        /// arrives within this window the session is declared dead and torn
        /// down. The protocol default pairs 2x the ping cadence with it.
        /// </summary>
        public int HeartbeatTimeoutMilliseconds { get; }

        /// <summary>
        /// Gets the response to delivery-accountability violations
        /// (negotiated-v3 relay contract); the default quarantines the
        /// room's game data while the session stays usable.
        /// </summary>
        public DeliveryViolationPolicy ViolationPolicy { get; }

        /// <summary>
        /// Gets a value indicating whether a v3 handshake requests compact
        /// game-data frames (<c>compact_game_data</c>; default
        /// <see langword="true"/>). The SDK owns the token: on, every
        /// handshake that asks for protocol version 3 or higher requests
        /// it, and a handshake that lists it keeps it; off, it is removed
        /// from every handshake, and codecs go with it. A handshake without
        /// a protocol version keeps its v2 floor bytes. A server that does
        /// not echo the request (its switch is off, or it is older than the
        /// capability) keeps the connection on its v3 frames, with no
        /// error. Set it with <see cref="WithCompactGameData"/>.
        /// </summary>
        public bool CompactGameData { get; private set; } = true;

        /// <summary>
        /// Gets a value indicating whether a handshake that requests
        /// <c>compact_game_data</c> also requests automatic game-data
        /// codecs (<c>game_data_codecs</c>, protocol v3; default
        /// <see langword="true"/>). The SDK owns the token: on, it is added
        /// to every such handshake with the codecs this SDK decodes; off,
        /// it is removed. Codecs never ride without compact frames. Set it
        /// with <see cref="WithGameDataCodecs"/>.
        /// </summary>
        public bool GameDataCodecs { get; private set; } = true;

        /// <summary>
        /// Gets how the client batches its binary game data (default
        /// <see cref="GameDataBatching.Off"/>): several messages in one
        /// compact frame, on a connection that negotiated game-data codecs.
        /// A per-tick batch leaves in the next <c>Poll</c>, and a window's batch
        /// at the first <c>Poll</c> at or after its deadline. Set it with
        /// <see cref="WithGameDataBatching"/>.
        /// </summary>
        public GameDataBatching GameDataBatching { get; private set; }

        /// <summary>Initializes the options; every parameter has the documented default.</summary>
        public PollingClientOptions(
            int maxFramesPerPoll = DefaultMaxFramesPerPoll,
            int maxFrameBytes = DefaultMaxFrameBytes,
            int eventCapacity = DefaultEventCapacity,
            int heartbeatIntervalMilliseconds = DefaultHeartbeatIntervalMilliseconds,
            int heartbeatTimeoutMilliseconds = DefaultHeartbeatTimeoutMilliseconds,
            DeliveryViolationPolicy violationPolicy = DeliveryViolationPolicy.Quarantine
        )
        {
            if (maxFramesPerPoll < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxFramesPerPoll),
                    "The per-poll frame budget must be positive."
                );
            }

            if (maxFrameBytes < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxFrameBytes),
                    "The per-frame byte bound must be positive."
                );
            }

            if (eventCapacity < 3)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(eventCapacity),
                    "The event-ring capacity must leave room for the reserved terminal slot plus the two-event-frame margin."
                );
            }

            if (heartbeatIntervalMilliseconds < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(heartbeatIntervalMilliseconds),
                    "The heartbeat cadence must be positive."
                );
            }

            if (heartbeatTimeoutMilliseconds < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(heartbeatTimeoutMilliseconds),
                    "The liveness timeout must be positive."
                );
            }

            if (
                violationPolicy != DeliveryViolationPolicy.Quarantine
                && violationPolicy != DeliveryViolationPolicy.Disconnect
                && violationPolicy != DeliveryViolationPolicy.Observe
            )
            {
                throw new ArgumentOutOfRangeException(
                    nameof(violationPolicy),
                    "The violation policy must be a named policy."
                );
            }

            MaxFramesPerPoll = maxFramesPerPoll;
            MaxFrameBytes = maxFrameBytes;
            EventCapacity = eventCapacity;
            HeartbeatIntervalMilliseconds = heartbeatIntervalMilliseconds;
            HeartbeatTimeoutMilliseconds = heartbeatTimeoutMilliseconds;
            ViolationPolicy = violationPolicy;
        }

        /// <summary>
        /// Returns a copy of these options that requests compact game-data
        /// frames on a v3 handshake, or never requests them (see
        /// <see cref="CompactGameData"/>).
        /// </summary>
        public PollingClientOptions WithCompactGameData(bool enabled)
        {
            PollingClientOptions copy = (PollingClientOptions)MemberwiseClone();
            copy.CompactGameData = enabled;
            return copy;
        }

        /// <summary>
        /// Returns a copy of these options with automatic game-data codecs
        /// on or off (see <see cref="GameDataCodecs"/>).
        /// </summary>
        public PollingClientOptions WithGameDataCodecs(bool enabled)
        {
            PollingClientOptions copy = (PollingClientOptions)MemberwiseClone();
            copy.GameDataCodecs = enabled;
            return copy;
        }

        /// <summary>
        /// Returns a copy of these options with the given game-data
        /// batching (see <see cref="GameDataBatching"/>).
        /// </summary>
        public PollingClientOptions WithGameDataBatching(GameDataBatching batching)
        {
            PollingClientOptions copy = (PollingClientOptions)MemberwiseClone();
            copy.GameDataBatching = batching;
            return copy;
        }
    }
}
