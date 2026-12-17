namespace SignalFish.Client.Tests.Transport
{
    using System;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using NUnit.Framework;
    using SignalFish.Client.Transport;

    /// <summary>
    /// M2.2 red-green: <see cref="WebSocketTransport"/> against a hand-rolled
    /// loopback WebSocket server — real handshake, real frames, real close
    /// codes, no extra packages and no OS URL ACLs. Pins the transport
    /// contract end to end: client-config probe and receive sizing, text and
    /// binary frames, close-code mapping, the 64 KiB outbound cap, and
    /// single-reader discipline.
    /// </summary>
    [TestFixture]
    [Category(TransportLoopback)]
    public class WebSocketTransportTests
    {
        /// <summary>
        /// Category for the real-socket round-trips: skipped by the local
        /// fast lane (scripts/fast-check.ps1 sets the variable below),
        /// always run by the full gate and CI.
        /// </summary>
        internal const string TransportLoopback = "TransportLoopback";

        /// <summary>Set by scripts/fast-check.ps1 to skip real-socket round-trips.</summary>
        internal const string FastLaneVariable = "SIGNALFISH_FAST_LANE";

        private const int Abnormal = 1006;

        public static readonly TestCaseData[] CloseCodeCases =
        {
            new TestCaseData(4000, TransportCloseKind.ServerShutdown),
            new TestCaseData(4001, TransportCloseKind.AuthTimeout),
            new TestCaseData(4002, TransportCloseKind.SlowConsumer),
            new TestCaseData(4003, TransportCloseKind.ActivityTimeout),
            new TestCaseData(4004, TransportCloseKind.IdleTimeout),
            new TestCaseData(4005, TransportCloseKind.RoomInactive),
            new TestCaseData(4006, TransportCloseKind.InboundRateLimited),
            new TestCaseData(4007, TransportCloseKind.Kicked),
            new TestCaseData(1009, TransportCloseKind.MessageTooBig),
            new TestCaseData(4999, TransportCloseKind.Unknown),
        };

        private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

        [OneTimeSetUp]
        public void SkipInFastLane()
        {
            if (Environment.GetEnvironmentVariable(FastLaneVariable) == "1")
            {
                Assert.Ignore(
                    "TransportLoopback is excluded from the fast lane; the full gate and CI always run it."
                );
            }
        }

        [TestCaseSource(nameof(CloseCodeCases))]
        public async Task ReceiveServerCloseMapsCodeToKind(
            int wireCode,
            TransportCloseKind expectedKind
        )
        {
            await using TestWsServer server = TestWsServer.Start(
                "{\"max_outbound_message_size\":8388608}"
            );
            WebSocketTransport transport = new WebSocketTransport();
            await transport.ConnectAsync(ServerUri(server.Port), TestToken());

            TestWsConnection connection = await server.WaitForConnectionAsync(TestToken());
            await connection.SendCloseAsync(wireCode);

            TransportFrame close = await transport.ReceiveAsync(TestToken());

            Assert.That(close.IsClose, Is.True);
            Assert.That(close.Close.Code, Is.EqualTo(wireCode));
            Assert.That(close.Close.Kind, Is.EqualTo(expectedKind));

            TransportClosedException thrown = await Assert.ThrowsAsync<TransportClosedException>(
                (Func<Task>)(async () => await transport.ReceiveAsync(TestToken()))
            );
            Assert.That(thrown, Is.Not.Null);
            Assert.That(thrown.Close.Code, Is.EqualTo(wireCode));
        }

        [Test]
        public async Task ConnectProbesClientConfigBeforeUpgrade()
        {
            await using TestWsServer server = TestWsServer.Start(
                "{\"max_outbound_message_size\":8388608}"
            );
            WebSocketTransport transport = new WebSocketTransport();
            await transport.ConnectAsync(ServerUri(server.Port), TestToken());

            Assert.That(server.HttpRequestPaths.ToArray(), Does.Contain("/v2/client-config"));
            Assert.That(server.HttpRequestPaths.ToArray(), Does.Contain("/v2/ws"));
        }

        [Test]
        public async Task ReceiveSupportsTextAndBinaryFrames()
        {
            await using TestWsServer server = TestWsServer.Start(
                "{\"max_outbound_message_size\":8388608}"
            );
            WebSocketTransport transport = new WebSocketTransport();
            await transport.ConnectAsync(ServerUri(server.Port), TestToken());

            TestWsConnection connection = await server.WaitForConnectionAsync(TestToken());
            string envelope = "{\"type\":\"Authenticated\"}";
            await connection.SendTextAsync(envelope);
            await connection.SendBinaryAsync(new byte[] { 0x9A, 0x00, 0xFF });

            TransportFrame text = await transport.ReceiveAsync(TestToken());
            TransportFrame binary = await transport.ReceiveAsync(TestToken());

            Assert.That(text.IsText, Is.True);
            Assert.That(Encoding.UTF8.GetString(text.Payload.Span), Is.EqualTo(envelope));
            Assert.That(binary.IsText, Is.False);
            Assert.That(binary.Payload.ToArray(), Is.EqualTo(new byte[] { 0x9A, 0x00, 0xFF }));
        }

        [Test]
        public async Task SendFramesReachTheServerVerbatim()
        {
            await using TestWsServer server = TestWsServer.Start(
                "{\"max_outbound_message_size\":8388608}"
            );
            WebSocketTransport transport = new WebSocketTransport();
            await transport.ConnectAsync(ServerUri(server.Port), TestToken());

            TestWsConnection connection = await server.WaitForConnectionAsync(TestToken());
            byte[] frame = Encoding.UTF8.GetBytes(
                "{\"type\":\"JoinRoom\",\"data\":{\"player_name\":\"Ada\"}}"
            );
            int written = await transport.SendAsync(frame, TestToken());
            TestWsFrame received = await connection.ReceiveFrameAsync(TestToken());

            Assert.That(written, Is.EqualTo(frame.Length));
            Assert.That(received.Opcode, Is.EqualTo(0x1));
            Assert.That(received.Payload, Is.EqualTo(frame));
        }

        [Test]
        public async Task SendOverOutboundCapIsRejectedClientSide()
        {
            await using TestWsServer server = TestWsServer.Start(
                "{\"max_outbound_message_size\":8388608}"
            );
            WebSocketTransport transport = new WebSocketTransport(outboundCapBytes: 64);
            await transport.ConnectAsync(ServerUri(server.Port), TestToken());

            byte[] oversized = new byte[65];
            await Assert.ThatAsync(
                (Func<Task>)(async () => await transport.SendAsync(oversized, TestToken())),
                Throws.TypeOf<ArgumentOutOfRangeException>()
            );

            byte[] fits = Encoding.UTF8.GetBytes("{\"type\":\"Ping\"}");
            int written = await transport.SendAsync(fits, TestToken());
            Assert.That(written, Is.EqualTo(fits.Length));
        }

        [Test]
        public async Task ReceiveProbedMaxReceiveBytesIsEnforced()
        {
            await using TestWsServer server = TestWsServer.Start(
                "{\"max_outbound_message_size\":16}"
            );
            WebSocketTransport transport = new WebSocketTransport();
            await transport.ConnectAsync(ServerUri(server.Port), TestToken());

            TestWsConnection connection = await server.WaitForConnectionAsync(TestToken());
            await connection.SendBinaryAsync(new byte[17]);

            TransportFrame close = await transport.ReceiveAsync(TestToken());

            Assert.That(close.IsClose, Is.True);
            Assert.That(close.Close.Code, Is.EqualTo(1009));
        }

        [Test]
        public async Task ReceiveProbedCapAtTheBoundaryIsDelivered()
        {
            await using TestWsServer server = TestWsServer.Start(
                "{\"max_outbound_message_size\":5000}"
            );
            WebSocketTransport transport = new WebSocketTransport();
            await transport.ConnectAsync(ServerUri(server.Port), TestToken());

            TestWsConnection connection = await server.WaitForConnectionAsync(TestToken());
            await connection.SendBinaryAsync(new byte[5000]);

            TransportFrame frame = await transport.ReceiveAsync(TestToken());

            Assert.That(frame.IsClose, Is.False);
            Assert.That(frame.Payload.Length, Is.EqualTo(5000));
        }

        [Test]
        public async Task ReceiveProbedCapExceedingAcrossBufferBucketsCloses1009()
        {
            await using TestWsServer server = TestWsServer.Start(
                "{\"max_outbound_message_size\":5000}"
            );
            WebSocketTransport transport = new WebSocketTransport();
            await transport.ConnectAsync(ServerUri(server.Port), TestToken());

            /*
                5000 grows the receive buffer via a Rent call whose bucket
                (8192) exceeds the probed cap; 5001 must still be refused.
            */
            TestWsConnection connection = await server.WaitForConnectionAsync(TestToken());
            await connection.SendBinaryAsync(new byte[5001]);

            TransportFrame close = await transport.ReceiveAsync(TestToken());

            Assert.That(close.IsClose, Is.True);
            Assert.That(close.Close.Code, Is.EqualTo(1009));
        }

        [Test]
        public async Task ReceiveProbedCapAboveTheDefaultIsHonored()
        {
            // A deployment can raise max_outbound_message_size up to 64 MiB.
            await using TestWsServer server = TestWsServer.Start(
                "{\"max_outbound_message_size\":16777216}"
            );
            WebSocketTransport transport = new WebSocketTransport();
            await transport.ConnectAsync(ServerUri(server.Port), TestToken());

            int length = WebSocketTransport.DefaultServerMaxOutboundBytes + 1;
            /*
                Hold the server end until the frame arrives. Without a use after
                the send, a GC can finalize its socket, and on Windows that close
                is abortive (RST), so the client sees 1006 before the frame.
            */
            await using TestWsConnection connection = await server.WaitForConnectionAsync(
                TestToken()
            );
            Task<TransportFrame> receive = transport.ReceiveAsync(TestToken()).AsTask();
            await connection.SendBinaryAsync(new byte[length]);

            TransportFrame frame = await receive;

            Assert.That(frame.IsClose, Is.False, "the transport closed with the default cap");
            Assert.That(frame.Payload.Length, Is.EqualTo(length));
        }

        [Test]
        public async Task ReceiveProbedCapAboveTheProtocolBoundFallsBackToTheDefault()
        {
            await using TestWsServer server = TestWsServer.Start(
                "{\"max_outbound_message_size\":67108865}"
            );
            WebSocketTransport transport = new WebSocketTransport();
            await transport.ConnectAsync(ServerUri(server.Port), TestToken());

            // Held to the end, as above, so only the client's 1009 can end the connection.
            await using TestWsConnection connection = await server.WaitForConnectionAsync(
                TestToken()
            );
            Task<TransportFrame> receive = transport.ReceiveAsync(TestToken()).AsTask();

            // The 1009 close aborts the socket, so this send can fail; only the close matters.
            _ = connection.SendBinaryAsync(
                new byte[WebSocketTransport.DefaultServerMaxOutboundBytes + 1]
            );

            TransportFrame close = await receive;

            Assert.That(close.IsClose, Is.True);
            Assert.That(close.Close.Code, Is.EqualTo(1009));
        }

        [Test]
        public async Task DisposeDuringConnectCleansUpAndThrows()
        {
            await using TestWsServer server = TestWsServer.Start(
                "{\"max_outbound_message_size\":8388608}"
            );
            server.ClientConfigGate = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            WebSocketTransport transport = new WebSocketTransport();

            Task connect = transport.ConnectAsync(ServerUri(server.Port), TestToken());
            await WaitForProbeArrivalAsync(server);
            await transport.DisposeAsync();
            server.ClientConfigGate.TrySetResult(true);

            await Assert.ThatAsync(
                (Func<Task>)(async () => await connect),
                Throws.TypeOf<ObjectDisposedException>()
            );
            await Assert.ThatAsync(
                (Func<Task>)(async () => await transport.DisposeAsync()),
                Throws.Nothing
            );

            /*
                Either no socket reached the wire (expected) or the one that
                did was torn down promptly. A leaked socket would keep this
                connection open and the read would hang until its timeout.
            */
            TestWsConnection? connection = await WaitForConnectionOrNullAsync(server);
            if (connection != null)
            {
                byte[] probe = new byte[16];
                CancellationTokenSource closedCts = new CancellationTokenSource(
                    TimeSpan.FromSeconds(5)
                );
                IOException? closed = await Assert.ThrowsAsync<IOException>(
                    (Func<Task>)(async () => await connection.ReceiveFrameAsync(closedCts.Token))
                );
                Assert.That(closed, Is.Not.Null);
            }
        }

        [Test]
        public async Task ConnectProbeFailureStillConnects()
        {
            await using TestWsServer server = TestWsServer.Start(null);
            WebSocketTransport transport = new WebSocketTransport();
            await transport.ConnectAsync(ServerUri(server.Port), TestToken());

            TestWsConnection connection = await server.WaitForConnectionAsync(TestToken());
            await connection.SendTextAsync("{\"type\":\"ProtocolInfo\"}");

            TransportFrame frame = await transport.ReceiveAsync(TestToken());
            Assert.That(
                Encoding.UTF8.GetString(frame.Payload.Span),
                Is.EqualTo("{\"type\":\"ProtocolInfo\"}")
            );
        }

        [Test]
        public async Task ReceiveIsSingleReader()
        {
            await using TestWsServer server = TestWsServer.Start(null);
            WebSocketTransport transport = new WebSocketTransport();
            await transport.ConnectAsync(ServerUri(server.Port), TestToken());

            Task<TransportFrame> pending = transport.ReceiveAsync(TestToken()).AsTask();

            await Assert.ThatAsync(
                (Func<Task>)(async () => await transport.ReceiveAsync(TestToken())),
                Throws.InvalidOperationException
            );

            TestWsConnection connection = await server.WaitForConnectionAsync(TestToken());
            await connection.SendTextAsync("{}");
            TransportFrame frame = await pending;
            Assert.That(Encoding.UTF8.GetString(frame.Payload.Span), Is.EqualTo("{}"));
        }

        [Test]
        public async Task DisposeDuringPendingReceiveSurfacesCloseExactlyOnce()
        {
            await using TestWsServer server = TestWsServer.Start(null);
            WebSocketTransport transport = new WebSocketTransport();
            await transport.ConnectAsync(ServerUri(server.Port), TestToken());

            Task<TransportFrame> pending = transport.ReceiveAsync(TestToken()).AsTask();
            await transport.DisposeAsync();

            TransportFrame close = await pending;
            Assert.That(close.IsClose, Is.True);
            Assert.That(close.Close.Kind, Is.EqualTo(TransportCloseKind.Abnormal));

            // Dispose beats close: post-dispose use is ObjectDisposedException.
            await Assert.ThatAsync(
                (Func<Task>)(async () => await transport.ReceiveAsync(TestToken())),
                Throws.TypeOf<ObjectDisposedException>()
            );
            await Assert.ThatAsync(
                (Func<Task>)(async () => await transport.DisposeAsync()),
                Throws.Nothing
            );
        }

        [Test]
        public async Task ReceiveAfterDisposeThrowsObjectDisposed()
        {
            await using TestWsServer server = TestWsServer.Start(null);
            WebSocketTransport transport = new WebSocketTransport();
            await transport.ConnectAsync(ServerUri(server.Port), TestToken());

            await transport.DisposeAsync();

            await Assert.ThatAsync(
                (Func<Task>)(async () => await transport.ReceiveAsync(TestToken())),
                Throws.TypeOf<ObjectDisposedException>()
            );
            await Assert.ThatAsync(
                (Func<Task>)(
                    async () => await transport.SendAsync(Encoding.UTF8.GetBytes("{}"), TestToken())
                ),
                Throws.TypeOf<ObjectDisposedException>()
            );
            await Assert.ThatAsync(
                (Func<Task>)(async () => await transport.DisposeAsync()),
                Throws.Nothing
            );
        }

        [Test]
        public async Task DisposeSendsTheWebSocketCloseFrameCode1000()
        {
            await using TestWsServer server = TestWsServer.Start(null);
            WebSocketTransport transport = new WebSocketTransport();
            await transport.ConnectAsync(ServerUri(server.Port), TestToken());
            TestWsConnection connection = await server.WaitForConnectionAsync(TestToken());

            await transport.DisposeAsync();

            TestWsFrame close = await connection.ReceiveFrameAsync(TestToken());
            Assert.That(close.Opcode, Is.EqualTo(0x8));
            Assert.That(close.Payload, Is.EqualTo(new byte[] { 0x03, 0xE8 }));
        }

        [Test]
        public async Task DisposeWithAParkedReceiveCompletesTheCloseHandshake()
        {
            await using TestWsServer server = TestWsServer.Start(null);
            WebSocketTransport transport = new WebSocketTransport();
            await transport.ConnectAsync(ServerUri(server.Port), TestToken());
            TestWsConnection connection = await server.WaitForConnectionAsync(TestToken());

            Task<TransportFrame> pending = transport.ReceiveAsync(TestToken()).AsTask();

            /*
                The echo must race the bounded handshake window, like a real
                server: read the client close-out, reply with 1000 while
                DisposeAsync is still waiting for it.
            */
            Task serverEcho = Task.Run(async () =>
            {
                TestWsFrame closeOut = await connection.ReceiveFrameAsync(TestToken());
                Assert.That(closeOut.Opcode, Is.EqualTo(0x8));
                Assert.That(closeOut.Payload, Is.EqualTo(new byte[] { 0x03, 0xE8 }));
                await connection.SendCloseAsync(1000);
            });

            await transport.DisposeAsync();
            await serverEcho;

            TransportFrame echo = await pending;
            Assert.That(echo.IsClose, Is.True);
            Assert.That(echo.Close.Code, Is.EqualTo(1000));
        }

        [Test]
        public async Task DisposeWithoutEchoCompletesPromptly()
        {
            await using TestWsServer server = TestWsServer.Start(null);
            WebSocketTransport transport = new WebSocketTransport();
            await transport.ConnectAsync(ServerUri(server.Port), TestToken());
            TestWsConnection connection = await server.WaitForConnectionAsync(TestToken());

            long startMs = Environment.TickCount64;
            await transport.DisposeAsync();

            Assert.That(
                Environment.TickCount64 - startMs,
                Is.LessThan(5_000),
                "the close-handshake wait must stay bounded"
            );
            TestWsFrame close = await connection.ReceiveFrameAsync(TestToken());
            Assert.That(close.Opcode, Is.EqualTo(0x8));
        }

        [Test]
        public async Task DisposeMidUpgradeFaultsConnectAndStaysTerminal()
        {
            await using TestWsServer server = TestWsServer.Start(null);
            server.UpgradeGate = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            WebSocketTransport transport = new WebSocketTransport();

            Task connect = transport.ConnectAsync(ServerUri(server.Port), TestToken());
            await WaitForUpgradeArrivalAsync(server);
            await transport.DisposeAsync();
            server.UpgradeGate.TrySetResult(true);

            /*
                Whatever the raced interleave decided, the connect must fault
                (never complete on a disposed transport) and the transport
                must stay terminal with idempotent disposal. The underlying
                TCP teardown timing belongs to ClientWebSocket and is not
                asserted here.
            */
            await Assert.ThatAsync(
                (Func<Task>)(async () => await connect),
                Throws.TypeOf<ObjectDisposedException>().Or.TypeOf<TransportClosedException>()
            );
            await Assert.ThatAsync(
                (Func<Task>)(async () => await transport.ReceiveAsync(TestToken())),
                Throws.TypeOf<ObjectDisposedException>()
            );
            await Assert.ThatAsync(
                (Func<Task>)(async () => await transport.DisposeAsync()),
                Throws.Nothing
            );
        }

        [Test]
        public async Task ServerCloseConcurrentWithDisposeStaysGraceful()
        {
            for (int round = 0; round < 5; round++)
            {
                await using TestWsServer server = TestWsServer.Start(null);
                WebSocketTransport transport = new WebSocketTransport();
                await transport.ConnectAsync(ServerUri(server.Port), TestToken());
                TestWsConnection connection = await server.WaitForConnectionAsync(TestToken());

                Task<TransportFrame> pending = transport.ReceiveAsync(TestToken()).AsTask();
                await connection.SendCloseAsync(4007);
                await transport.DisposeAsync();

                /*
                    Both orderings are legal — the close frame lands before
                    the release (server code preserved) or after it (abnormal
                    fallback) — but the pending receive must always end in a
                    bounded close frame, never a raw exception.
                */
                TransportFrame close = await pending;
                Assert.That(close.IsClose, Is.True);
                Assert.That(close.Close.Code, Is.AnyOf(4007, Abnormal));
                await Assert.ThatAsync(
                    (Func<Task>)(async () => await transport.DisposeAsync()),
                    Throws.Nothing
                );
            }
        }

        private static CancellationToken TestToken()
        {
            CancellationTokenSource cts = new CancellationTokenSource(TestTimeout);
            return cts.Token;
        }

        private static Uri ServerUri(int port)
        {
            return new Uri(FormattableString.Invariant($"ws://127.0.0.1:{port}/v2/ws"));
        }

        private static async Task<TestWsConnection?> WaitForConnectionOrNullAsync(
            TestWsServer server
        )
        {
            CancellationTokenSource cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                return await server.WaitForConnectionAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }

        private static async Task WaitForProbeArrivalAsync(TestWsServer server)
        {
            await WaitForRequestPathAsync(server, "/client-config");
            return;
        }

        private static async Task WaitForUpgradeArrivalAsync(TestWsServer server)
        {
            await WaitForRequestPathAsync(server, "/ws");
        }

        private static async Task WaitForRequestPathAsync(TestWsServer server, string suffix)
        {
            for (int attempt = 0; attempt < 200; attempt++)
            {
                foreach (string path in server.HttpRequestPaths.ToArray())
                {
                    if (path.EndsWith(suffix, StringComparison.Ordinal))
                    {
                        return;
                    }
                }

                await Task.Delay(10);
            }

            Assert.Fail(
                FormattableString.Invariant($"The {suffix} request never reached the server.")
            );
        }
    }
}
