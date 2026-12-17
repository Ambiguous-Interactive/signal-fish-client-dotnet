#nullable enable
namespace SignalFish.Client.Core
{
    using System;
    using SignalFish.Client.Protocol;

    /// <summary>
    /// Coherent synchronous view of the session state — the Rust client's
    /// <c>ClientSnapshot</c> phase table and identity fields, including the
    /// v3 negotiation result (delivery/mesh fields land with M6.2+). Every
    /// field is read from one machine state, so multiple reads of one
    /// snapshot always describe the same instant. <c>default</c> is the
    /// disconnected, never-authenticated snapshot.
    /// </summary>
    public readonly struct ClientSnapshot : IEquatable<ClientSnapshot>
    {
        /// <summary>True until the session goes terminal.</summary>
        public bool Connected { get; }

        /// <summary>Handshake observed on the current connection (sticky until teardown).</summary>
        public bool TransportReady { get; }

        /// <summary>Server confirmed authentication on this connection.</summary>
        public bool Authenticated { get; }

        /// <summary>Confirmed room role; null outside a confirmed room.</summary>
        public RoomRole? Role { get; }

        /// <summary>This client's player or spectator id; null outside a confirmed room.</summary>
        public Guid? PlayerId { get; }

        /// <summary>Server-assigned room id; null outside a confirmed room.</summary>
        public Guid? RoomId { get; }

        /// <summary>Human-shareable room code; null outside a confirmed room.</summary>
        public string? RoomCode { get; }

        /// <summary>
        /// Latest server-issued reconnection token (rides
        /// <c>RoomJoined</c>/<c>Reconnected</c> when the deployment sends
        /// it; spectator baselines carry none). A bearer seat credential:
        /// never log it — <see cref="ToString"/> redacts it.
        /// </summary>
        public string? ReconnectionToken { get; }

        /// <summary>True while this connection is the confirmed room authority.</summary>
        public bool IsAuthority { get; }

        /// <summary>
        /// The negotiated protocol version (the server's cap-down echo);
        /// null before <c>ProtocolInfo</c> arrives or on a v2 negotiation —
        /// the Rust client's <c>negotiated_protocol_version()</c> accessor
        /// semantics.
        /// </summary>
        public uint? NegotiatedProtocolVersion { get; }

        /// <summary>
        /// True while the quarantine policy suppresses the room's game
        /// data after a delivery-accountability violation; cleared by the
        /// next authoritative rebaseline or session end.
        /// </summary>
        public bool Quarantined { get; }

        /// <summary>
        /// True when this connection negotiated compact game-data frames
        /// (<c>compact_game_data</c> requested and echoed on v3): inbound
        /// game data arrives in compact frames, and binary sends are framed
        /// as compact frames. Binary sends, including the latest and
        /// volatile classes, still need a negotiated non-JSON game-data
        /// format; this flag alone does not enable them. Cleared at the end
        /// of the connection.
        /// </summary>
        public bool CompactGameData { get; }

        /// <summary>
        /// Gets the game-data codecs this connection negotiated
        /// (<c>game_data_codecs</c> requested beside
        /// <c>compact_game_data</c> and echoed with an accepted list): an
        /// empty set when codecs are off. While a codec is negotiated,
        /// binary sends are compressed whenever every other room member
        /// decodes it, and codec frames decode on their own. Cleared at the
        /// end of the connection.
        /// </summary>
        public GameDataCodecSet GameDataCodecs { get; }

        /// <summary>Initializes a new snapshot.</summary>
        public ClientSnapshot(
            bool connected,
            bool transportReady,
            bool authenticated,
            RoomRole? role,
            Guid? playerId,
            Guid? roomId,
            string? roomCode,
            string? reconnectionToken,
            bool isAuthority = false,
            uint? negotiatedProtocolVersion = null,
            bool quarantined = false
        )
            : this(
                connected,
                transportReady,
                authenticated,
                role,
                playerId,
                roomId,
                roomCode,
                reconnectionToken,
                isAuthority,
                negotiatedProtocolVersion,
                quarantined,
                compactGameData: false
            ) { }

        /// <summary>Initializes a new snapshot with the compact game-data flag.</summary>
        public ClientSnapshot(
            bool connected,
            bool transportReady,
            bool authenticated,
            RoomRole? role,
            Guid? playerId,
            Guid? roomId,
            string? roomCode,
            string? reconnectionToken,
            bool isAuthority,
            uint? negotiatedProtocolVersion,
            bool quarantined,
            bool compactGameData
        )
            : this(
                connected,
                transportReady,
                authenticated,
                role,
                playerId,
                roomId,
                roomCode,
                reconnectionToken,
                isAuthority,
                negotiatedProtocolVersion,
                quarantined,
                compactGameData,
                GameDataCodecSet.Empty
            ) { }

        /// <summary>Initializes a new snapshot with the compact game-data flag and the negotiated codecs.</summary>
        public ClientSnapshot(
            bool connected,
            bool transportReady,
            bool authenticated,
            RoomRole? role,
            Guid? playerId,
            Guid? roomId,
            string? roomCode,
            string? reconnectionToken,
            bool isAuthority,
            uint? negotiatedProtocolVersion,
            bool quarantined,
            bool compactGameData,
            GameDataCodecSet gameDataCodecs
        )
        {
            Connected = connected;
            TransportReady = transportReady;
            Authenticated = authenticated;
            Role = role;
            PlayerId = playerId;
            RoomId = roomId;
            RoomCode = roomCode;
            ReconnectionToken = reconnectionToken;
            IsAuthority = isAuthority;
            NegotiatedProtocolVersion = negotiatedProtocolVersion;
            Quarantined = quarantined;
            CompactGameData = compactGameData;
            GameDataCodecs = gameDataCodecs;
        }

        public static bool operator ==(ClientSnapshot left, ClientSnapshot right)
        {
            return left.Equals(right);
        }

        public static bool operator !=(ClientSnapshot left, ClientSnapshot right)
        {
            return !left.Equals(right);
        }

        public bool Equals(ClientSnapshot other)
        {
            return Connected == other.Connected
                && TransportReady == other.TransportReady
                && Authenticated == other.Authenticated
                && Role == other.Role
                && PlayerId == other.PlayerId
                && RoomId == other.RoomId
                && string.Equals(RoomCode, other.RoomCode, StringComparison.Ordinal)
                && string.Equals(
                    ReconnectionToken,
                    other.ReconnectionToken,
                    StringComparison.Ordinal
                )
                && IsAuthority == other.IsAuthority
                && NegotiatedProtocolVersion == other.NegotiatedProtocolVersion
                && Quarantined == other.Quarantined
                && CompactGameData == other.CompactGameData
                && GameDataCodecs == other.GameDataCodecs;
        }

        public override bool Equals(object obj)
        {
            return obj is ClientSnapshot other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = (hash * 31) + Connected.GetHashCode();
                hash = (hash * 31) + TransportReady.GetHashCode();
                hash = (hash * 31) + Authenticated.GetHashCode();
                hash = (hash * 31) + (Role?.GetHashCode() ?? 0);
                hash = (hash * 31) + (PlayerId?.GetHashCode() ?? 0);
                hash = (hash * 31) + (RoomId?.GetHashCode() ?? 0);
                hash = (hash * 31) + (RoomCode?.GetHashCode(StringComparison.Ordinal) ?? 0);
                hash =
                    (hash * 31) + (ReconnectionToken?.GetHashCode(StringComparison.Ordinal) ?? 0);
                hash = (hash * 31) + IsAuthority.GetHashCode();
                hash = (hash * 31) + NegotiatedProtocolVersion.GetHashCode();
                hash = (hash * 31) + Quarantined.GetHashCode();
                hash = (hash * 31) + CompactGameData.GetHashCode();
                hash = (hash * 31) + GameDataCodecs.GetHashCode();
                return hash;
            }
        }

        /// <summary>
        /// Log-safe form: the reconnection token is redacted to presence
        /// (<c>&lt;redacted&gt;</c>/<c>&lt;none&gt;</c>), never its value.
        /// </summary>
        public override string ToString()
        {
            return nameof(Connected)
                + "="
                + Connected
                + ", "
                + nameof(TransportReady)
                + "="
                + TransportReady
                + ", "
                + nameof(Authenticated)
                + "="
                + Authenticated
                + ", Role="
                + (Role?.ToString() ?? "<none>")
                + ", "
                + nameof(IsAuthority)
                + "="
                + IsAuthority
                + ", "
                + nameof(NegotiatedProtocolVersion)
                + "="
                + (
                    NegotiatedProtocolVersion?.ToString(
                        System.Globalization.CultureInfo.InvariantCulture
                    ) ?? "<none>"
                )
                + ", ReconnectionToken="
                + (ReconnectionToken is null ? "<none>" : "<redacted>")
                + ", "
                + nameof(Quarantined)
                + "="
                + Quarantined
                + ", "
                + nameof(CompactGameData)
                + "="
                + CompactGameData
                + ", "
                + nameof(GameDataCodecs)
                + "="
                + GameDataCodecs;
        }

        /// <summary>Overlays the delivery gate's per-connection state onto a machine snapshot.</summary>
        internal ClientSnapshot WithDeliveryState(
            bool quarantined,
            bool compactGameData,
            GameDataCodecSet gameDataCodecs
        )
        {
            if (
                quarantined == Quarantined
                && compactGameData == CompactGameData
                && gameDataCodecs == GameDataCodecs
            )
            {
                return this;
            }

            return new ClientSnapshot(
                Connected,
                TransportReady,
                Authenticated,
                Role,
                PlayerId,
                RoomId,
                RoomCode,
                ReconnectionToken,
                IsAuthority,
                NegotiatedProtocolVersion,
                quarantined,
                compactGameData,
                gameDataCodecs
            );
        }
    }
}
