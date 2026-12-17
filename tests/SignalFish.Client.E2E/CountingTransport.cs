namespace SignalFish.Client.E2E
{
    using System;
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
    }
}
