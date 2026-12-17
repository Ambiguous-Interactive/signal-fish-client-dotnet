#nullable enable
namespace SignalFish.Client.Protocol
{
    using System;
    using System.Text;

    /// <summary>
    /// A game-data codec (signal-fish-server #2057): the compression a
    /// compact frame's codec section names. The SDK picks a codec for each
    /// binary send on its own once the connection negotiated
    /// <c>game_data_codecs</c>; the application never picks one.
    /// </summary>
    public enum GameDataCodec : byte
    {
        /// <summary>Sentinel for <c>default(GameDataCodec)</c>; not a codec.</summary>
        [Obsolete(
            "This value only exists so the enum default (0) is not a codec. Compare against default(GameDataCodec) instead."
        )]
        None = 0,

        /// <summary>
        /// Codec id 0, <c>zstd</c>: stateless. Each body is the decoded
        /// length and one complete zstd frame.
        /// </summary>
        Zstd = 1,

        /// <summary>
        /// Codec id 1, <c>zstd_stream</c>: stateful. Each body continues
        /// the sender's zstd stream since its last reset; only reliable
        /// broadcasts carry it.
        /// </summary>
        ZstdStream = 2,
    }

    /// <summary>
    /// A set of game-data codecs: the codecs a connection negotiated
    /// (<c>ProtocolInfo.game_data_codecs</c>), or the codecs a room member
    /// decodes (<c>PlayerInfo.game_data_codecs</c>). On the wire it is a
    /// JSON array of codec ids; ids this SDK does not know are ignored, so
    /// a newer server's codec never fails a message. The set is a bit
    /// mask: it never allocates.
    /// </summary>
    public readonly struct GameDataCodecSet : IEquatable<GameDataCodecSet>
    {
        private const int KnownIdCount = 2;

        /// <summary>Gets the set with no codec.</summary>
        public static GameDataCodecSet Empty => default;

        /// <summary>Gets the set of every codec this SDK knows (ids 0 and 1).</summary>
        public static GameDataCodecSet All => new GameDataCodecSet(0b11);

        /// <summary>Gets a value indicating whether the set holds no codec.</summary>
        public bool IsEmpty => _bits == 0;

        /// <summary>Gets the number of codecs in the set.</summary>
        public int Count => (_bits & 1) + ((_bits >> 1) & 1);

        private readonly byte _bits;

        private GameDataCodecSet(byte bits)
        {
            _bits = bits;
        }

        /// <summary>Whether two sets hold the same codecs.</summary>
        public static bool operator ==(GameDataCodecSet left, GameDataCodecSet right) =>
            left.Equals(right);

        /// <summary>Whether two sets differ.</summary>
        public static bool operator !=(GameDataCodecSet left, GameDataCodecSet right) =>
            !left.Equals(right);

        /// <summary>The codec with a wire id, if this SDK knows it (ids 0 and 1).</summary>
        public static bool TryFromId(int id, out GameDataCodec codec)
        {
            switch (id)
            {
                case 0:
                    codec = GameDataCodec.Zstd;
                    return true;
                case 1:
                    codec = GameDataCodec.ZstdStream;
                    return true;
                default:
                    codec = default;
                    return false;
            }
        }

        /// <summary>The wire id of a codec (0 for zstd, 1 for zstd_stream).</summary>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="codec"/> is not a codec.</exception>
        public static int IdOf(GameDataCodec codec)
        {
            switch (codec)
            {
                case GameDataCodec.Zstd:
                    return 0;
                case GameDataCodec.ZstdStream:
                    return 1;
                default:
                    throw new ArgumentOutOfRangeException(nameof(codec), "Not a game-data codec.");
            }
        }

        /// <summary>The protocol name of a codec (<c>zstd</c> or <c>zstd_stream</c>).</summary>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="codec"/> is not a codec.</exception>
        public static string NameOf(GameDataCodec codec)
        {
            return IdOf(codec) == 0 ? "zstd" : "zstd_stream";
        }

        /// <summary>Whether the set holds <paramref name="codec"/>.</summary>
        public bool Contains(GameDataCodec codec)
        {
            return codec == GameDataCodec.Zstd || codec == GameDataCodec.ZstdStream
                ? (_bits & Bit(codec)) != 0
                : false;
        }

        /// <summary>This set with <paramref name="codec"/> added.</summary>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="codec"/> is not a codec.</exception>
        public GameDataCodecSet With(GameDataCodec codec)
        {
            return new GameDataCodecSet((byte)(_bits | Bit(codec)));
        }

        /// <summary>The codecs both sets hold.</summary>
        public GameDataCodecSet Intersect(GameDataCodecSet other)
        {
            return new GameDataCodecSet((byte)(_bits & other._bits));
        }

        /// <inheritdoc />
        public bool Equals(GameDataCodecSet other) => _bits == other._bits;

        /// <inheritdoc />
        public override bool Equals(object? obj) => obj is GameDataCodecSet other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() => _bits;

        /// <summary>Formats the set as its codec names, e.g. <c>[zstd, zstd_stream]</c>.</summary>
        public override string ToString()
        {
            StringBuilder text = new StringBuilder("[");
            for (int id = 0; id < KnownIdCount; id++)
            {
                if (TryFromId(id, out GameDataCodec codec) && Contains(codec))
                {
                    if (text.Length > 1)
                    {
                        text.Append(", ");
                    }

                    text.Append(NameOf(codec));
                }
            }

            return text.Append(']').ToString();
        }

        private static byte Bit(GameDataCodec codec)
        {
            return (byte)(1 << IdOf(codec));
        }
    }
}
