# Transport

A `SignalFish.Client` transport moves opaque frames over the wire. The
protocol layer never sees sockets — everything goes through
`SignalFish.Client.Transport.ITransport`:

```csharp
public interface ITransport : IAsyncDisposable
{
    Task ConnectAsync(Uri uri, CancellationToken ct = default);
    ValueTask<int> SendAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default);
    ValueTask<int> SendBinaryAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default);
    ValueTask<TransportFrame> ReceiveAsync(CancellationToken ct = default);
}
```

Contract highlights:

- `ConnectAsync` never retries; retry policy belongs to the reconnect layer.
- `SendAsync` writes text frames (the JSON envelope lane);
  `SendBinaryAsync` writes binary frames (the v3 binary game-data lane).
  Both are capped (default 64 KiB, the server inbound limit) and
  serialized; receives are single-reader.
- The close frame is surfaced exactly once, with the wire close code mapped
  to a `TransportCloseKind` (4000-4007, 1009). After that, receives throw
  `TransportClosedException`. Dispose is idempotent and race-safe, and on a
  live connection it initiates the WebSocket close handshake (close-out
  code 1000) with a short bounded wait, so the server observes a
  client-initiated close instead of a TCP abort; if the handshake cannot
  complete in time the socket is aborted as before.

## WebSocketTransport

`WebSocketTransport` wraps `ClientWebSocket`. Before upgrading it probes
`GET /v2|v3/client-config` for `max_outbound_message_size` (the server
outbound limit, default 8 MiB, at most 64 MiB) and bounds receive
buffering with it; probe failure, or a value outside `1..=67108864`,
falls back to the protocol default without blocking the connect. The
receive buffer grows with each frame up to that bound; a larger frame
ends the connection with close code 1009.

## WebGL (Unity)

`ClientWebSocket` is unusable in WebGL builds: browsers do not expose raw
sockets or upgrade headers. The Unity package therefore ships a reference
browser-WebSocket transport — `SignalFishWebGLTransport` plus its
`SignalFishWebSocket.jslib` plugin — behind the same `ITransport`
contract: connect-at-most-once, single reader, the terminal close
surfaced exactly once with the observed wire code, a 64 KiB send cap,
and an 8 MiB receive bound (the browser cannot probe `client-config`).
The plugin queues incoming frames on the JavaScript side and the
transport polls them, because a browser page has no threads; that bounds
receive throughput at the poll cadence, which is fine for signaling.
See [WebGL](webgl.md) for usage and limits.

## Engine bridges

Not every engine integration is an `ITransport`: an engine with its own
netcode wants Signal Fish *under* that netcode, not beside it. The
[FishNet transport](adapters/fishnet.md) is the first of these bridges —
a FishNet `Transport` implementation whose wire is the room's v3 binary
game-data lane — shipped as a separate adapter package rather than part
of the SDK.
