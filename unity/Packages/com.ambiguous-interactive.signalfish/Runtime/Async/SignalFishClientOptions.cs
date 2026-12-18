#nullable enable
namespace SignalFish.Client.Async
{
    using System;
    using System.Collections.Generic;
    using SignalFish.Client.Core;
    using SignalFish.Client.Reconnection;

    /// <summary>
    /// Buffers and heartbeat timing for <see cref="SignalFishClient"/>:
    /// a 256-event bounded queue (a full queue pauses the driver loop —
    /// events are never dropped), a 1024-command bounded queue (a full
    /// queue fails fast sends; Reliable variants wait), a 64 KiB inbound
    /// per-frame bound (the server's outbound limit can raise it after
    /// <c>ProtocolInfo</c>), and the ~30 s ping with a 2x-ping liveness
    /// timeout. Also carries the authentication credentials the client
    /// sends on every (re)connect handshake.
    /// </summary>
    public sealed class SignalFishClientOptions
    {
        /// <summary>The default event-queue capacity.</summary>
        public const int DefaultEventCapacity = 256;

        /// <summary>The default command-queue capacity.</summary>
        public const int DefaultCommandCapacity = 1024;

        /// <summary>
        /// The default inbound frame cap in bytes. After <c>ProtocolInfo</c>,
        /// the server's <c>max_outbound_message_size</c> can raise the cap
        /// (see <see cref="MaxFrameBytes"/>).
        /// </summary>
        public const int DefaultMaxFrameBytes = 64 * 1024;

        /// <summary>The default heartbeat cadence in milliseconds.</summary>
        public const int DefaultHeartbeatIntervalMilliseconds = 30_000;

        /// <summary>The default liveness timeout in milliseconds (silence longer than this is death).</summary>
        public const int DefaultHeartbeatTimeoutMilliseconds = 60_000;

        /// <summary>The default per-wake command-send budget.</summary>
        public const int DefaultCommandsPerWake = 64;

        /// <summary>The default graceful shutdown budget in milliseconds.</summary>
        public const int DefaultShutdownTimeoutMilliseconds = 1_000;

        /// <summary>Gets the event-queue capacity; a full queue pauses the driver loop until drained.</summary>
        public int EventCapacity { get; }

        /// <summary>Gets the command-queue capacity; a full queue fails fast sends until drained.</summary>
        public int CommandCapacity { get; }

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

        /// <summary>Gets the heartbeat cadence in milliseconds (elapsed since the last ping sent).</summary>
        public int HeartbeatIntervalMilliseconds { get; }

        /// <summary>
        /// Gets the liveness timeout in milliseconds: when no server frame
        /// arrives within this window the session is declared dead and torn
        /// down. The protocol default pairs 2x the ping cadence with it.
        /// </summary>
        public int HeartbeatTimeoutMilliseconds { get; }

        /// <summary>Gets the maximum number of queued commands sent per driver-loop wake.</summary>
        public int CommandsPerWake { get; }

        /// <summary>
        /// Gets the graceful shutdown budget in milliseconds: disposing
        /// inside a room first sends the role's leave and waits up to this
        /// long for the typed confirmation before aborting the connection.
        /// Zero aborts immediately.
        /// </summary>
        public int ShutdownTimeoutMilliseconds { get; }

        /// <summary>
        /// Gets the opt-in automatic-reconnection policy; <c>null</c>
        /// (the default) keeps recovery fully manual.
        /// </summary>
        public ReconnectPolicy? ReconnectPolicy { get; }

        /// <summary>
        /// Gets the public app ID sent on every <c>Authenticate</c>
        /// (<c>null</c> omits it — open deployments accept the handshake
        /// without one).
        /// </summary>
        public string? AppId { get; }

        /// <summary>
        /// Gets the optional tenant credential minted by the deployment's
        /// control plane, sent on every <c>Authenticate</c>
        /// (<c>null</c> omits it). A secret: <see cref="ToString"/>
        /// redacts it; rotate by issuing a fresh token and building new
        /// options.
        /// </summary>
        public string? ConnectToken { get; }

        /// <summary>Gets the SDK version string sent on every <c>Authenticate</c>.</summary>
        public string SdkVersion { get; }

        /// <summary>Gets the platform token sent on every <c>Authenticate</c>.</summary>
        public string Platform { get; }

        /// <summary>
        /// Gets the highest protocol version the client speaks, advertised
        /// on every automatic-reconnect <c>Authenticate</c> (v3
        /// negotiation; <c>null</c> omits the field — the endpoint default,
        /// keeping the handshake bytes byte-identical to the v2 floor).
        /// The server caps the result down and echoes it in
        /// <c>ProtocolInfo</c>. Mirror the advertisement of your explicit
        /// first <c>SendAuthenticate</c> here — a revived round advertising
        /// less would silently renegotiate down (a v3 session would land
        /// on the v2 floor).
        /// </summary>
        public uint? ProtocolVersion { get; }

        /// <summary>
        /// Gets the supported data-path transport tokens advertised on
        /// every automatic-reconnect <c>Authenticate</c> (<c>null</c>
        /// omits the field — relay-only). Always includes <c>relay</c> so
        /// the session keeps a valid floor member; advertise only what you
        /// can fulfill. Stored as a defensive copy.
        /// </summary>
        public IReadOnlyList<string>? SupportedTransports { get; }

        /// <summary>
        /// Gets the supported session topology tokens advertised on every
        /// automatic-reconnect <c>Authenticate</c> (<c>null</c> omits the
        /// field — relay-only). Stored as a defensive copy.
        /// </summary>
        public IReadOnlyList<string>? SupportedTopologies { get; }

        /// <summary>
        /// Gets the additive capability tokens advertised on every
        /// automatic-reconnect <c>Authenticate</c> (<c>null</c> omits the
        /// field; unknown tokens are ignored by the server). Stored as a
        /// defensive copy.
        /// </summary>
        public IReadOnlyList<string>? RequestedCapabilities { get; }

        /// <summary>
        /// Gets the response to delivery-accountability violations
        /// (negotiated-v3 relay contract); the default quarantines the
        /// room's game data while the session stays usable.
        /// </summary>
        public DeliveryViolationPolicy ViolationPolicy { get; }

        /// <summary>
        /// Gets the preferred game-data encoding token advertised on every
        /// automatic-reconnect <c>Authenticate</c> (<c>null</c> or
        /// <c>json</c> omits the field — the JSON text default; the
        /// caller's explicit handshake must carry the same token). Binary
        /// sends require a non-JSON encoding the server advertises. When
        /// the server refuses the token it answers one
        /// <c>Error(UNSUPPORTED_GAME_DATA_FORMAT)</c> downgrade notice
        /// before <c>Authenticated</c> and pins the session to JSON: the
        /// client surfaces the notice as a
        /// <see cref="SignalFish.Client.Polling.PollEventKind.ServerError"/> event, negotiates JSON
        /// regardless of the later advertisement, and refuses any repeat
        /// notice per the violation policy.
        /// </summary>
        public string? GameDataFormat { get; }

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
        /// A per-tick batch leaves at <c>FlushGameData</c> (the async
        /// client has no tick of its own), and the client times a window
        /// itself. Set it with
        /// <see cref="WithGameDataBatching"/>.
        /// </summary>
        public GameDataBatching GameDataBatching { get; private set; }

        /// <summary>Initializes the options; every parameter has the documented default.</summary>
        public SignalFishClientOptions(
            int eventCapacity = DefaultEventCapacity,
            int commandCapacity = DefaultCommandCapacity,
            int maxFrameBytes = DefaultMaxFrameBytes,
            int heartbeatIntervalMilliseconds = DefaultHeartbeatIntervalMilliseconds,
            int heartbeatTimeoutMilliseconds = DefaultHeartbeatTimeoutMilliseconds,
            int commandsPerWake = DefaultCommandsPerWake,
            int shutdownTimeoutMilliseconds = DefaultShutdownTimeoutMilliseconds,
            ReconnectPolicy? reconnectPolicy = null,
            string? appId = null,
            string? connectToken = null,
            string? sdkVersion = null,
            string? platform = SignalFishClientInfo.Platform,
            uint? protocolVersion = null,
            IReadOnlyList<string>? supportedTransports = null,
            IReadOnlyList<string>? supportedTopologies = null,
            IReadOnlyList<string>? requestedCapabilities = null,
            DeliveryViolationPolicy violationPolicy = DeliveryViolationPolicy.Quarantine,
            string? gameDataFormat = null
        )
        {
            if (eventCapacity < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(eventCapacity),
                    "The event-queue capacity must be positive."
                );
            }

            if (commandCapacity < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(commandCapacity),
                    "The command-queue capacity must be positive."
                );
            }

            if (maxFrameBytes < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxFrameBytes),
                    "The per-frame byte bound must be positive."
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

            if (commandsPerWake < 1)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(commandsPerWake),
                    "The per-wake command budget must be positive."
                );
            }

            if (shutdownTimeoutMilliseconds < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(shutdownTimeoutMilliseconds),
                    "The shutdown budget cannot be negative."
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

            /*
                Fail-fast here instead of mid-handshake: a malformed token
                list would otherwise throw inside the reconnect round's
                encoder on the driver loop, killing the session with no
                surfaced diagnosis. Copies also pin the advertisement
                against later caller mutation.
            */
            SupportedTransports = CaptureList(supportedTransports, nameof(supportedTransports));
            if (SupportedTransports is not null && !Contains(SupportedTransports, "relay"))
            {
                throw new ArgumentException(
                    "The transport advertisement must include 'relay' so the "
                        + "session keeps a valid relay-floor member.",
                    nameof(supportedTransports)
                );
            }

            SupportedTopologies = CaptureList(supportedTopologies, nameof(supportedTopologies));
            RequestedCapabilities = CaptureList(
                requestedCapabilities,
                nameof(requestedCapabilities)
            );

            EventCapacity = eventCapacity;
            CommandCapacity = commandCapacity;
            MaxFrameBytes = maxFrameBytes;
            HeartbeatIntervalMilliseconds = heartbeatIntervalMilliseconds;
            HeartbeatTimeoutMilliseconds = heartbeatTimeoutMilliseconds;
            CommandsPerWake = commandsPerWake;
            ShutdownTimeoutMilliseconds = shutdownTimeoutMilliseconds;
            ReconnectPolicy = reconnectPolicy;
            AppId = appId;
            ConnectToken = connectToken;
            SdkVersion = sdkVersion ?? SignalFishClientInfo.SdkVersion;
            Platform = platform ?? SignalFishClientInfo.Platform;
            ProtocolVersion = protocolVersion;
            ViolationPolicy = violationPolicy;
            GameDataFormat = gameDataFormat == "json" ? null : gameDataFormat;
        }

        /// <summary>
        /// Returns a copy of these options that requests compact game-data
        /// frames on a v3 handshake, or never requests them (see
        /// <see cref="CompactGameData"/>).
        /// </summary>
        public SignalFishClientOptions WithCompactGameData(bool enabled)
        {
            SignalFishClientOptions copy = (SignalFishClientOptions)MemberwiseClone();
            copy.CompactGameData = enabled;
            return copy;
        }

        /// <summary>
        /// Returns a copy of these options with automatic game-data codecs
        /// on or off (see <see cref="GameDataCodecs"/>).
        /// </summary>
        public SignalFishClientOptions WithGameDataCodecs(bool enabled)
        {
            SignalFishClientOptions copy = (SignalFishClientOptions)MemberwiseClone();
            copy.GameDataCodecs = enabled;
            return copy;
        }

        /// <summary>
        /// Returns a copy of these options with the given game-data
        /// batching (see <see cref="GameDataBatching"/>).
        /// </summary>
        public SignalFishClientOptions WithGameDataBatching(GameDataBatching batching)
        {
            SignalFishClientOptions copy = (SignalFishClientOptions)MemberwiseClone();
            copy.GameDataBatching = batching;
            return copy;
        }

        /// <summary>
        /// Log-safe form: the connect token is redacted to presence
        /// (<c>&lt;redacted&gt;</c>/<c>&lt;none&gt;</c>), never its value.
        /// </summary>
        public override string ToString()
        {
            return nameof(EventCapacity)
                + "="
                + EventCapacity
                + ", "
                + nameof(CommandCapacity)
                + "="
                + CommandCapacity
                + ", "
                + nameof(AppId)
                + "="
                + (AppId ?? "<none>")
                + ", "
                + nameof(ConnectToken)
                + "="
                + (ConnectToken is null ? "<none>" : "<redacted>")
                + ", "
                + nameof(SdkVersion)
                + "="
                + SdkVersion
                + ", "
                + nameof(Platform)
                + "="
                + Platform
                + ", "
                + nameof(ProtocolVersion)
                + "="
                + (
                    ProtocolVersion?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    ?? "<none>"
                )
                + ", "
                + nameof(SupportedTransports)
                + "="
                + Describe(SupportedTransports)
                + ", "
                + nameof(SupportedTopologies)
                + "="
                + Describe(SupportedTopologies)
                + ", "
                + nameof(RequestedCapabilities)
                + "="
                + Describe(RequestedCapabilities)
                + ", "
                + nameof(CompactGameData)
                + "="
                + CompactGameData
                + ", "
                + nameof(GameDataCodecs)
                + "="
                + GameDataCodecs;
        }

        private static string Describe(IReadOnlyList<string>? tokens)
        {
            if (tokens is null)
            {
                return "<none>";
            }

            return "[" + string.Join(",", tokens) + "]";
        }

        private static string[]? CaptureList(IReadOnlyList<string>? tokens, string paramName)
        {
            if (tokens is null)
            {
                return null;
            }

            if (tokens.Count == 0)
            {
                throw new ArgumentException(
                    "The token list cannot be empty; omit it (relay-only) or pass tokens.",
                    paramName
                );
            }

            string[] copy = new string[tokens.Count];
            for (int i = 0; i < tokens.Count; i++)
            {
                if (string.IsNullOrEmpty(tokens[i]))
                {
                    throw new ArgumentException(
                        "The token list cannot contain a null or empty token.",
                        paramName
                    );
                }

                copy[i] = tokens[i];
            }

            return copy;
        }

        private static bool Contains(IReadOnlyList<string> tokens, string token)
        {
            foreach (string candidate in tokens)
            {
                if (string.Equals(candidate, token, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
