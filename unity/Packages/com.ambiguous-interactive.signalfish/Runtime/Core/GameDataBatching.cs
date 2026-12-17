#nullable enable
namespace SignalFish.Client.Core
{
    using System;
    using System.Globalization;

    /// <summary>How a client holds its binary game data (see <see cref="GameDataBatching"/>).</summary>
    public enum GameDataBatchingMode
    {
        /// <summary>
        /// Sentinel for <c>default(GameDataBatchingMode)</c>; not a mode.
        /// <see cref="GameDataBatching.Mode"/> never returns it.
        /// </summary>
        [Obsolete(
            "This value only exists so the enum default (0) is not a mode. Read GameDataBatching.Mode, which gives Off for default(GameDataBatching)."
        )]
        None = 0,

        /// <summary>Every message is its own frame (the default).</summary>
        Off = 1,

        /// <summary>
        /// Hold messages until the end of the application's tick: the
        /// polling client sends them in its next <c>Poll</c>; the async
        /// client sends them at <c>FlushGameData</c>.
        /// </summary>
        PerTick = 2,

        /// <summary>
        /// Hold messages until the oldest one has waited
        /// <see cref="GameDataBatching.MaxDelay"/>, or until the batch
        /// reaches <see cref="GameDataBatching.MaxBytes"/> or
        /// <see cref="GameDataBatching.MaxMessages"/>.
        /// </summary>
        Window = 3,
    }

    /// <summary>
    /// How a client batches its binary game data (signal-fish-server
    /// #2050). A batch sends several game-data messages in one compact
    /// frame: they share one header, one codec body, and one WebSocket
    /// frame, so they compress against each other, and the server charges
    /// the frame once against its rate limits. Each receiver gets every
    /// message as its own event, in order. Batching works only on a
    /// connection that negotiated compact game data and game-data codecs,
    /// and only for binary game data. A held message waits, so batching
    /// is off by default. Set it with
    /// <c>PollingClientOptions.WithGameDataBatching</c> or
    /// <c>SignalFishClientOptions.WithGameDataBatching</c>.
    /// </summary>
    public readonly struct GameDataBatching : IEquatable<GameDataBatching>
    {
        /// <summary>The smallest accepted <see cref="MaxBytes"/>.</summary>
        public const int MinWindowBytes = 64;

        /// <summary>
        /// The largest accepted <see cref="MaxBytes"/>. The frame's codec
        /// body limit (about 64 KiB at most) bounds a batch first.
        /// </summary>
        public const int MaxWindowBytes = 1024 * 1024;

        /// <summary>The smallest accepted <see cref="MaxMessages"/>: a batch of one message is a single frame.</summary>
        public const int MinWindowMessages = 2;

        /// <summary>
        /// The largest accepted <see cref="MaxMessages"/>, which is also
        /// the message limit of <see cref="GameDataBatchingMode.PerTick"/>:
        /// the most messages that a receiver accepts in one batch.
        /// </summary>
        public const int MaxWindowMessages = 4096;

        /// <summary>Gets batching off: every message is its own frame (the default).</summary>
        public static GameDataBatching Off => default;

        /// <summary>Gets the per-tick mode (see <see cref="GameDataBatchingMode.PerTick"/>).</summary>
        public static GameDataBatching PerTick =>
            new GameDataBatching(GameDataBatchingMode.PerTick, TimeSpan.Zero, 0, 0);

        /// <summary>Gets the shortest accepted <see cref="MaxDelay"/>: 1 ms.</summary>
        public static TimeSpan MinWindowDelay => TimeSpan.FromMilliseconds(1);

        /// <summary>Gets the longest accepted <see cref="MaxDelay"/>: 1 s.</summary>
        public static TimeSpan MaxWindowDelay => TimeSpan.FromSeconds(1);

        /// <summary>
        /// Gets the mode. <c>default(GameDataBatching)</c> is
        /// <see cref="GameDataBatchingMode.Off"/>.
        /// </summary>
        public GameDataBatchingMode Mode =>
            _mode == default(GameDataBatchingMode) ? GameDataBatchingMode.Off : _mode;

        /// <summary>Gets how long the oldest held message may wait (<see cref="GameDataBatchingMode.Window"/> only; zero otherwise).</summary>
        public TimeSpan MaxDelay { get; }

        /// <summary>
        /// Gets the largest decoded batch body: each message and its
        /// varint length (<see cref="GameDataBatchingMode.Window"/> only;
        /// zero otherwise).
        /// </summary>
        public int MaxBytes { get; }

        /// <summary>Gets the most messages in one batch (<see cref="GameDataBatchingMode.Window"/> only; zero otherwise).</summary>
        public int MaxMessages { get; }

        // Zero in default(GameDataBatching): Mode reads it as Off.
        private readonly GameDataBatchingMode _mode;

        private GameDataBatching(
            GameDataBatchingMode mode,
            TimeSpan maxDelay,
            int maxBytes,
            int maxMessages
        )
        {
            _mode = mode;
            MaxDelay = maxDelay;
            MaxBytes = maxBytes;
            MaxMessages = maxMessages;
        }

        /// <summary>Whether two modes are the same.</summary>
        public static bool operator ==(GameDataBatching left, GameDataBatching right) =>
            left.Equals(right);

        /// <summary>Whether two modes differ.</summary>
        public static bool operator !=(GameDataBatching left, GameDataBatching right) =>
            !left.Equals(right);

        /// <summary>
        /// The window mode (see <see cref="GameDataBatchingMode.Window"/>).
        /// A batch flushes when the first of its limits is reached. The
        /// frame's codec body limit (the server's payload cap, and at most
        /// about 64 KiB) and the receivers' decoded-size cap bound a batch
        /// too.
        /// </summary>
        /// <param name="maxDelay">How long the oldest held message may wait, from 1 ms to 1 s. Typical values are 5 to 50 ms.</param>
        /// <param name="maxBytes">The largest decoded batch body, from 64 B to 1 MiB.</param>
        /// <param name="maxMessages">The most messages in one batch, from 2 to 4096.</param>
        /// <exception cref="ArgumentOutOfRangeException">A value is out of its range.</exception>
        public static GameDataBatching Window(TimeSpan maxDelay, int maxBytes, int maxMessages)
        {
            if (maxDelay < MinWindowDelay || maxDelay > MaxWindowDelay)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxDelay),
                    "The batch window's max delay must be from 1 ms to 1 s."
                );
            }

            if (maxBytes < MinWindowBytes || maxBytes > MaxWindowBytes)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxBytes),
                    "The batch window's max bytes must be from 64 to 1048576."
                );
            }

            if (maxMessages < MinWindowMessages || maxMessages > MaxWindowMessages)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxMessages),
                    "The batch window's max messages must be from 2 to 4096."
                );
            }

            return new GameDataBatching(
                GameDataBatchingMode.Window,
                maxDelay,
                maxBytes,
                maxMessages
            );
        }

        /// <summary>Whether <paramref name="other"/> is the same mode with the same limits.</summary>
        public bool Equals(GameDataBatching other) =>
            Mode == other.Mode
            && MaxDelay == other.MaxDelay
            && MaxBytes == other.MaxBytes
            && MaxMessages == other.MaxMessages;

        /// <inheritdoc/>
        public override bool Equals(object? obj) => obj is GameDataBatching other && Equals(other);

        /// <inheritdoc/>
        public override int GetHashCode() =>
            HashCode.Combine(Mode, MaxDelay, MaxBytes, MaxMessages);

        /// <summary>The mode, and a window's limits.</summary>
        public override string ToString()
        {
            if (Mode != GameDataBatchingMode.Window)
            {
                return Mode.ToString();
            }

            return "Window(maxDelay="
                + MaxDelay.TotalMilliseconds.ToString(CultureInfo.InvariantCulture)
                + " ms, maxBytes="
                + MaxBytes.ToString(CultureInfo.InvariantCulture)
                + ", maxMessages="
                + MaxMessages.ToString(CultureInfo.InvariantCulture)
                + ")";
        }
    }
}
