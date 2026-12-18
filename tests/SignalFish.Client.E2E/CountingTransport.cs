namespace SignalFish.Client.E2E
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Threading;
    using System.Threading.Tasks;
    using SignalFish.Client.Transport;

    /// <summary>
    /// A <see cref="WebSocketTransport"/> that counts the binary frames and
    /// bytes the client sends. The game-data codec scenarios read the
    /// counts to see what a codec or a batch put on the wire.
    /// </summary>
    internal sealed class CountingTransport : ITransport
    {
        private const byte CodecBit = 0x80;
        private const byte ResetBit = 0x10;
        private const int CodecIdShift = 5;

        /// <summary>Gets the bytes of every binary frame sent so far.</summary>
        internal long BinaryBytesSent
        {
            get { return Interlocked.Read(ref _binaryBytesSent); }
        }

        /// <summary>Gets the number of binary frames sent so far.</summary>
        internal long BinaryFramesSent
        {
            get { return Interlocked.Read(ref _binaryFramesSent); }
        }

        private readonly WebSocketTransport _inner = new WebSocketTransport();
        private readonly ConcurrentQueue<(int Codec, bool Reset)> _broadcastCodecs =
            new ConcurrentQueue<(int Codec, bool Reset)>();
        private long _binaryBytesSent;
        private long _binaryFramesSent;

        public Task ConnectAsync(Uri uri, CancellationToken ct = default)
        {
            return _inner.ConnectAsync(uri, ct);
        }

        public ValueTask<int> SendAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default)
        {
            return _inner.SendAsync(frame, ct);
        }

        public ValueTask<int> SendBinaryAsync(
            ReadOnlyMemory<byte> frame,
            CancellationToken ct = default
        )
        {
            Interlocked.Add(ref _binaryBytesSent, frame.Length);
            Interlocked.Increment(ref _binaryFramesSent);
            RecordBroadcastCodec(frame.Span);
            return _inner.SendBinaryAsync(frame, ct);
        }

        public ValueTask<TransportFrame> ReceiveAsync(CancellationToken ct = default)
        {
            return _inner.ReceiveAsync(ct);
        }

        public ValueTask DisposeAsync()
        {
            return _inner.DisposeAsync();
        }

        /// <summary>
        /// Gets and clears the codec section of every compact reliable
        /// broadcast frame sent since the last call, in send order: the
        /// codec id (0 <c>zstd</c>, 1 <c>zstd_stream</c>, -1 no codec
        /// section) and the reset bit.
        /// </summary>
        internal List<(int Codec, bool Reset)> TakeBroadcastCodecs()
        {
            List<(int Codec, bool Reset)> sections = new List<(int Codec, bool Reset)>();
            while (_broadcastCodecs.TryDequeue(out (int Codec, bool Reset) section))
            {
                sections.Add(section);
            }

            return sections;
        }

        /// <summary>
        /// Reads the header byte <c>X(1) kind(3) enc(2) class(2)</c> of a
        /// client compact frame. A reliable broadcast (kind 000, class 00)
        /// has no envelope varint, so its codec byte
        /// <c>codec(3) reset(1) batch(1) reserved(3)</c> comes next.
        /// </summary>
        private void RecordBroadcastCodec(ReadOnlySpan<byte> frame)
        {
            if (frame.IsEmpty || ((frame[0] >> 4) & 0b111) != 0 || (frame[0] & 0b11) != 0)
            {
                return;
            }

            if ((frame[0] & CodecBit) == 0 || frame.Length < 2)
            {
                _broadcastCodecs.Enqueue((-1, false));
                return;
            }

            _broadcastCodecs.Enqueue((frame[1] >> CodecIdShift, (frame[1] & ResetBit) != 0));
        }
    }
}
