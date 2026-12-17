#nullable enable
namespace SignalFish.Client.V3
{
    using System;
    using System.Collections.Generic;
    using SignalFish.Client.Core;
    using SignalFish.Client.Protocol;

    /// <summary>The limits of one batch on the current connection.</summary>
    internal readonly struct BatchLimits
    {
        /// <summary>Gets the largest decoded batch body: each message and its varint length.</summary>
        internal int MaxBody { get; }

        /// <summary>Gets the most messages in one batch.</summary>
        internal int MaxMessages { get; }

        /// <summary>Gets how long the oldest held message may wait, in milliseconds (window mode only).</summary>
        internal long? MaxDelayMilliseconds { get; }

        private BatchLimits(int maxBody, int maxMessages, long? maxDelayMilliseconds)
        {
            MaxBody = maxBody;
            MaxMessages = maxMessages;
            MaxDelayMilliseconds = maxDelayMilliseconds;
        }

        /// <summary>
        /// The limits of <paramref name="batching"/>; false when batching
        /// is off. The decoded body stays within both caps:
        /// <paramref name="bodyCap"/>, the frame's codec body cap (see
        /// <see cref="GameDataCodecs.CodecBodyCap"/>), less the codec
        /// margin (see <see cref="GameDataCodecs.CodecBodyLimit"/>), and
        /// <paramref name="decodeCap"/>, the decoded size that every
        /// receiver accepts. A batch never holds more than
        /// <see cref="GameDataBatch.MaxMessages"/> messages. This is the
        /// Rust SDK's <c>BatchLimits::of</c>.
        /// </summary>
        internal static bool TryOf(
            GameDataBatching batching,
            int bodyCap,
            int decodeCap,
            out BatchLimits limits
        )
        {
            int maxBody = Math.Min(GameDataCodecs.CodecBodyLimit(bodyCap), decodeCap);
            switch (batching.Mode)
            {
                case GameDataBatchingMode.PerTick:
                    limits = new BatchLimits(maxBody, GameDataBatch.MaxMessages, null);
                    return true;
                case GameDataBatchingMode.Window:
                    limits = new BatchLimits(
                        Math.Min(maxBody, batching.MaxBytes),
                        Math.Min(batching.MaxMessages, GameDataBatch.MaxMessages),
                        batching.MaxDelay.Ticks / TimeSpan.TicksPerMillisecond
                    );
                    return true;
                case GameDataBatchingMode.Off:
                    limits = default;
                    return false;
                default:
                    throw new InvalidOperationException(
                        "Unknown game-data batching mode " + batching.Mode + "."
                    );
            }
        }

        /// <summary>Bytes of one message in a batch body: its varint length and itself.</summary>
        internal static int FramedLength(int length)
        {
            return length + CompactGameDataFrame.VarintLength((ulong)length);
        }
    }

    /// <summary>
    /// The binary game data that batching holds for one frame (client
    /// issue #174, slice C; the Rust SDK's held batch, #319). A batch
    /// holds messages of one delivery class and, for
    /// <see cref="GameDataClass.Latest"/>, one key; client sends are
    /// broadcasts, so it has one target. The clients flush it before any
    /// other command, so the order on the wire is the order of the calls.
    /// </summary>
    /// <remarks>
    /// The rules (see the Delivery guide, "Game-data batching"):
    /// a send for which the room selects no codec, or that is too large
    /// for any batch, goes alone after the held batch; a send of another
    /// class or key, or one that would pass the body limit, flushes the
    /// held batch first; a batch flushes when it reaches its message or
    /// body limit, or when the send asks for a flush. A flushed batch is
    /// framed at once (see <see cref="DeliveryGate.FrameGameDataBatch"/>).
    /// Not thread-safe: the async client calls it under its gate lock.
    /// </remarks>
    internal sealed class GameDataBatcher
    {
        /// <summary>Gets the configured batching.</summary>
        internal GameDataBatching Batching => _batching;

        /// <summary>Gets the number of held messages.</summary>
        internal int HeldCount => _messages.Count;

        private readonly GameDataBatching _batching;
        private readonly List<byte[]> _messages = new List<byte[]>();
        private GameDataClass _classification;
        private uint _key;
        private int _bodyLength;
        private long _queuedAtMs;

        internal GameDataBatcher(GameDataBatching batching)
        {
            _batching = batching;
        }

        /// <summary>
        /// Takes one binary game-data send: holds it, or frames it alone.
        /// The frames to send now, in order, are appended to
        /// <paramref name="output"/>: the held batch that this send
        /// flushes, then the send itself when it goes alone or ends the
        /// batch.
        /// </summary>
        internal void Push(
            DeliveryGate gate,
            ReadOnlyMemory<byte> payload,
            GameDataClass classification,
            uint key,
            bool flush,
            long now,
            List<byte[]> output
        )
        {
            uint batchKey = classification == GameDataClass.Latest ? key : 0;
            if (
                !gate.TryGetBatchLimits(_batching, out BatchLimits limits)
                || !gate.SelectsCodec(classification)
                || BatchLimits.FramedLength(payload.Length) > limits.MaxBody
            )
            {
                /*
                    No batch can carry it now: batching is off, the
                    connection has no codecs, the room selects no codec
                    for its class (some member decodes none), or it is
                    too large for any batch. It goes alone, after the
                    held batch.
                */
                Flush(gate, output);
                output.Add(gate.FrameBinaryGameData(payload, classification, key));
                return;
            }

            int framed = BatchLimits.FramedLength(payload.Length);
            if (
                _messages.Count > 0
                && (
                    _classification != classification
                    || _key != batchKey
                    || _bodyLength + framed > limits.MaxBody
                )
            )
            {
                Flush(gate, output);
            }

            if (_messages.Count == 0)
            {
                _classification = classification;
                _key = batchKey;
                _bodyLength = 0;
                _queuedAtMs = now;
            }

            _messages.Add(payload.ToArray());
            _bodyLength += framed;
            if (flush || _messages.Count >= limits.MaxMessages || _bodyLength >= limits.MaxBody)
            {
                Flush(gate, output);
            }
        }

        /// <summary>Frames the held batch, if any, into <paramref name="output"/>.</summary>
        internal void Flush(DeliveryGate gate, List<byte[]> output)
        {
            if (_messages.Count == 0)
            {
                return;
            }

            gate.FrameGameDataBatch(_messages, _classification, _key, output);
            _messages.Clear();
            _bodyLength = 0;
        }

        /// <summary>
        /// Flushes the held batch when it is due at <paramref name="now"/>:
        /// at the end of a tick in per-tick mode
        /// (<paramref name="endOfTick"/>), when its oldest message reached
        /// the window's delay, or when batching no longer applies (the
        /// connection negotiated no codecs).
        /// </summary>
        internal void FlushIfDue(DeliveryGate gate, long now, bool endOfTick, List<byte[]> output)
        {
            if (endOfTick && _batching.Mode == GameDataBatchingMode.PerTick)
            {
                Flush(gate, output);
                return;
            }

            long? deadline = Deadline(gate);
            if (deadline.HasValue && deadline.GetValueOrDefault() <= now)
            {
                Flush(gate, output);
            }
        }

        /// <summary>
        /// When <see cref="FlushIfDue"/> next has work without a tick: the
        /// window deadline of the held batch, or now when batching no
        /// longer applies to it.
        /// </summary>
        internal long? Deadline(DeliveryGate gate)
        {
            if (_messages.Count == 0)
            {
                return null;
            }

            if (!gate.TryGetBatchLimits(_batching, out BatchLimits limits))
            {
                return _queuedAtMs;
            }

            return limits.MaxDelayMilliseconds.HasValue
                ? _queuedAtMs + limits.MaxDelayMilliseconds.GetValueOrDefault()
                : null;
        }

        /// <summary>Drops the held messages: the connection ended.</summary>
        internal void Clear()
        {
            _messages.Clear();
            _bodyLength = 0;
        }
    }
}
