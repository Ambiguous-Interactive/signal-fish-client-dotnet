# Polling Client

`SignalFish.Client.Polling.SignalFishPollingClient` is the frame-driven
client: every `Poll()` call synchronously consumes a bounded slice of
transport work, applies session facts, and hands you the resulting events.
It has no background loop and no internal locking — construct, connect,
send, poll, and drain on one thread (the game loop's). That makes it the
right client for engines that own the main thread: a Unity `MonoBehaviour`
pumps it in `Update()` and every handler is already main-thread, with no
marshaling. For servers, tools, and anything with an async runtime, prefer
the [Async Client](client-api.md).

## Construction

```csharp
public SignalFishPollingClient(
    SignalFish.Client.Transport.ITransport transport,
    SignalFish.Client.Core.ISignalFishClock clock,
    PollingClientOptions? options = null
)
```

The transport must be unconnected — `ConnectAsync` performs the handshake.
Inject `SystemClock.Instance` for production or a virtual
`ISignalFishClock` in tests (see [Testing](testing.md)).

### `PollingClientOptions`

| Option | Type | Default | Meaning |
|---|---|---|---|
| `maxFramesPerPoll` | `int` | `64` | Maximum transport frames consumed per `Poll()`. Frames above the budget stay queued in the transport for the next poll. |
| `maxFrameBytes` | `int` | `65536` (64 KiB) | Inbound frame cap in bytes. After `ProtocolInfo` gives `max_outbound_message_size` (8 MiB by default), the cap is the larger of the two values. A larger frame is a protocol violation (see [Delivery](delivery.md#backpressure)). |
| `eventCapacity` | `int` | `256` | Event-ring capacity (minimum 3: one slot is reserved for the terminal `Disconnected` event, one for the two-event frame a delivery violation produces). A full ring pauses frame consumption until drained. |
| `heartbeatIntervalMilliseconds` | `int` | `30000` | Ping cadence; `Poll()` sends the ping when the cadence elapses. |
| `heartbeatTimeoutMilliseconds` | `int` | `60000` | Liveness timeout: no server frame within this window declares the session dead at the next poll. |
| `violationPolicy` | `DeliveryViolationPolicy` | `DeliveryViolationPolicy.Quarantine` | Response to delivery-accountability violations (see [Delivery](delivery.md)). |

`WithCompactGameData(bool enabled)` returns a copy that asks for compact
game data or never asks (`CompactGameData`, default `true`): when on, a
handshake that asks for protocol v3 or higher requests
`compact_game_data`; when off, the handshake drops the token, and codecs
go with it. A server that does not echo the request keeps the
connection on its v3 frames, with no error (see
[Delivery](delivery.md#compact-game-data)).

`WithGameDataCodecs(bool enabled)` returns a copy with game-data codecs
on or off (`GameDataCodecs`, default `true`): when on, a v3 handshake that
asks for compact game data also asks for codecs (see
[Delivery](delivery.md#game-data-codecs)).

`WithGameDataBatching(GameDataBatching batching)` returns a copy that
batches binary game data (`GameDataBatching`, default
`GameDataBatching.Off`). With `GameDataBatching.PerTick`, every `Poll()`
first sends the messages held since the previous poll: in one frame (a
batch for two or more), or as single frames when the room selects no
codec or a `zstd` batch is not smaller. `FlushGameData()` and
`SendBinaryGameDataAndFlush(...)` send them at once. See
[Delivery](delivery.md#game-data-batching).

## State accessors

The polling client exposes the same state surface as the async client,
read synchronously with no locking:

| Member | Type | Meaning |
|---|---|---|
| `Phase` | `ConnectionPhase` | `Connecting`, `TransportReady`, `Authenticated`, `InRoom`, or `Terminal`. |
| `IsConnected` | `bool` | The session is live (not terminal). |
| `IsAuthenticated` | `bool` | The server confirmed authentication. |
| `Membership` | `RoomMembership` | The confirmed membership; absent outside a confirmed room. |
| `Snapshot` | `ClientSnapshot` | One coherent snapshot — prefer it whenever multiple fields must describe the same instant. |
| `PendingOperation` | `PendingRoomOperation` | The in-flight directed room operation, if any. |
| `PendingEventCount` | `int` | Events waiting to be drained. |

See [Async Client](client-api.md#state-accessors) for the `ClientSnapshot`
field table; both clients share the type.

## The loop

One frame of work:

1. `Poll()` consumes up to `maxFramesPerPoll` queued transport frames
   (stopping early when the ring approaches capacity), decodes each frame
   to at most one `PollEvent` (a codec batch to one per message), applies
   session facts to the state machine,
   and runs heartbeat/liveness timing on the injected clock. It returns the
   number of frames consumed and is inert once terminal. An idle poll
   allocates nothing: the single outstanding receive is issued once and
   re-issued only when a frame was actually delivered.
2. `DrainEvents()` starts a drain walk over the pending events, oldest
   first. Enumerate it with `foreach`; breaking early keeps the unconsumed
   tail for the next drain.
3. Send commands between polls. Commands are admitted on the calling
   thread — a refused command never touches the wire — then encoded and
   handed to the transport fire-and-forget; a failed send folds back into
   the next poll as a teardown.

The complete shape, mirroring the `PollingDriver` sample shipped with the
Unity package:

```csharp
using System;
using System.Text;
using SignalFish.Client.Core;
using SignalFish.Client.Polling;
using SignalFish.Client.Protocol;
using SignalFish.Client.Transport;

var client = new SignalFishPollingClient(
    new WebSocketTransport(), SystemClock.Instance);
await client.ConnectAsync(new Uri("ws://localhost:8080")); // the sample's
// editable default; the SDK default endpoint is ws://localhost:3536/v2/ws

client.SendAuthenticate(new AuthenticateMessage(appId: "unity-sample"));

// Once per frame (Unity Update(), Mono game loop, ...):
client.Poll();
foreach (PollEvent ev in client.DrainEvents())
{
    switch (ev.Kind)
    {
        case PollEventKind.Authenticated:
            // A join is admitted only after the server accepts the handshake.
            client.SendJoinRoom(new JoinRoomMessage("sample-game", "player"));
            break;
        case PollEventKind.RoomJoined:
            Console.WriteLine(
                $"joined {ev.Membership.RoomCode} as {ev.Membership.Role}");
            break;
        case PollEventKind.GameData:
            Console.WriteLine(
                $"{ev.GameData.FromPlayer}: "
                + Encoding.UTF8.GetString(ev.GameData.Payload.Span));
            break;
        case PollEventKind.ServerError:
        case PollEventKind.RoomJoinFailed:
            Console.WriteLine(
                $"{ev.Kind}: {ev.Failure.Reason} ({ev.Failure.ErrorCode})");
            break;
        case PollEventKind.Disconnected:
            // Terminal: construct a fresh client to reconnect.
            break;
    }
}
```

Commands admitted after `RoomJoined` relay to the room:

```csharp
CommandSend send = client.SendGameData(
    new GameDataMessage(Encoding.UTF8.GetBytes("{\"sample\":\"hello\"}")));
if (!send.Accepted)
{
    Console.WriteLine($"command refused: {send.Refusal}");
}
```

`DisposeAsync()` tears the session down (idempotent) and disposes the
transport. It completes when the transport's disposal completes. The polling client never reconnects on its own; capture
`ReconnectContext.TryCapture` baselines and drive
[manual reconnection](client-api.md#reconnection) yourself.

## `PollEventKind` reference

Every `PollEvent` carries a `Kind` plus payload properties that are
meaningful only for that kind (`default` otherwise). One inbound frame
yields at most one event, except a game-data codec batch, which yields one
`GameData` event per message; frames with no event surface (heartbeat
replies, client-to-server echoes, room-operation results) are absorbed
silently and still refresh liveness. `Raw` carries the complete frame as received for
advanced inspection (empty for synthetic events).

| Kind | Payload | Meaning |
|---|---|---|
| `TransportReady` | — | The transport handshake completed; the wire is open. Synthetic (no wire frame behind it). |
| `Authenticated` | `Authenticated` | Server confirmed authentication; carries the rate-limit budgets. |
| `RoomJoined` | `Membership`, `Snapshot` | Confirmed player membership (join or create). |
| `SpectatorJoined` | `Membership`, `Snapshot` | Confirmed spectator membership. |
| `Reconnected` | `Membership`, `Snapshot` | Membership reclaimed after reconnection. |
| `RoomLeft` | — | Confirmed player exit; the connection stays open. |
| `SpectatorLeft` | `SpectatorLeft` | Confirmed spectator exit. |
| `RoomJoinFailed` | `Failure` | Typed player-join refusal. |
| `SpectatorJoinFailed` | `Failure` | Typed spectator-join refusal. |
| `ReconnectionFailed` | `Failure` | Typed reconnect refusal. |
| `ServerError` | `Failure` | Generic server error envelope, including `AuthenticationError` (its `INVALID_APP_ID` code distinguishes it). |
| `ProtocolViolation` | `Violation`, `Diagnostic` | A routed frame could not be honored: malformed session-critical fields, a known message whose payload broke the wire contract, or a delivery-accountability violation. The state machine stays fail-closed; nothing is applied for the frame. `Diagnostic` carries the accountability rule (null for transport-level violations such as an oversized or unadmitted binary frame). |
| `Disconnected` | `Close` | The transport closed or died; the session is terminal. Synthetic — delivered exactly once, last. |
| `ProtocolInfo` | `ProtocolInfo` | Server capabilities, limits, and the negotiated version. |
| `LobbyStateChanged` | `Lobby` | Lobby/readiness broadcast: state, ready players, all-ready flag. |
| `PlayerJoined` | `PlayerJoined` | A player joined the room. |
| `PlayerLeft` | `LeftPlayerId` | A player left the room. |
| `PlayerReconnected` | `PlayerReconnected` | A player's liveness was restored; carries current name/readiness/authority metadata when the server sends it. |
| `GameStarting` | `GameStart` | The authority started the game; carries peer connections. |
| `AuthorityResponse` | `AuthorityResponse` | Authority grant/deny answer. |
| `AuthorityChanged` | `AuthorityChanged` | The authority moved (new authority + self flag). |
| `GameData` | `GameData` | Relayed game data: sender id + verbatim payload. |
| `NewSpectatorJoined` | `NewSpectator` | A spectator joined (spectator + roster). |
| `SpectatorDisconnected` | `SpectatorDisconnected` | A spectator dropped without leaving (id + reason + roster). |
| `UnknownMessage` | `TypeText` | An unrecognized (forward-compatible) type discriminator. |
| `DecodeFailed` | `Error`, `ErrorOffset` | The frame was malformed; carries the bounded decode error. |
| `Reconnecting` | `Reconnect` | Async client only: the opt-in policy scheduled an attempt. The polling client is caller-driven and never emits it. |
| `ReconnectAbandoned` | `Reconnect` | Async client only: the attempt budget ran out; the session ends after it. |
| `DeliveryReport` | `DeliveryReport` | Per-class delivery accounting + gap report (v3). |
| `RelayStats` | `RelayStats` | Per-interval relay accounting (v3). |
| `GoingAway` | `GoingAway` | Server draining notice: deadline + optional retry-after. |
| `SessionPlan` | `SessionPlan` | The per-recipient authoritative session plan (v3). |
| `NewPeer` | `NewPeer` | An additive WebRTC peer directive (v3). |
| `PeerTransportStatus` | `PeerTransportStatus` | A peer's reported data-path transport state (v3). |
| `Signal` | `Signal` | A peer's verbatim WebRTC signal relay (v3). |

`PlayerReconnected.PlayerReconnected.Player` is `PlayerInfo?`. Replace the
matching roster entry with it before handling the callback. Older servers omit
the field; keep the existing entry then. A protocol-v3 duplicate reconnect is
suppressed and emits no second callback. A reconnect for an incarnation already
ended by `PlayerLeft` is discarded, so it cannot resurrect a departed member.
The terminal fence is bounded; if extreme churn overflows it, reconnects stay
suppressed until an authoritative room baseline or exit rebuilds the fence.

`PollEventKind.None` exists only so the enum default is not an event; do
not branch on it (it is marked `[Obsolete]`, so comparing against it
warns).

## How the v3 lanes surface

- **Binary game data** rides physical binary frames and surfaces as a
  regular `GameData` event, gated through the same delivery engine as
  JSON game data. Without compact frames it is always
  `GameDataClass.Reliable` with no class metadata, and it requires a
  negotiated-v3 connection with a non-JSON encoding; the delivery gate
  refuses any binary frame outside that contract before it can decode
  into game data. With compact game data negotiated, every relayed
  game-data frame arrives as a compact binary frame carrying its class
  and key — see [Delivery](delivery.md#compact-game-data).
- **Delivery accounting** arrives as `DeliveryReport` (per-class counters
  plus withheld ranges) and `RelayStats` (per-interval counters). A
  delivery-accountability violation surfaces as a `ProtocolViolation` event
  *ahead of* the frame's own event; what happens to the session is the
  configured `ViolationPolicy` — see [Delivery](delivery.md).
- **Mesh events** follow the negotiated `SessionPlan`: `NewPeer` adds a
  peer, `PeerTransportStatus` reports data-path state, and `Signal` relays
  a peer's verbatim WebRTC payload. Signals racing a plan replacement are
  absorbed as a benign relay-ordering race.
  To turn these events into WebRTC connections, give them to a
  `MeshController` — see [Peer-to-Peer Data](peer-to-peer.md).

## Overflow behavior

The event ring never drops events. When the ring is full, `Poll()` stops
consuming transport frames until the game drains — cooperative
backpressure, so a stalled consumer shows up as transport backlog rather
than lost gameplay. Two ring slots are always reserved so a teardown on a
full ring still delivers the one event the game cannot reconstruct from
`Snapshot`: the terminal `Disconnected`. A codec batch with more messages
than the ring has room for parks the rest in a backlog. `DrainEvents()`
yields the backlog after the ring, in order, and `PendingEventCount`
counts it. No new transport frame is consumed until the backlog is
empty, and a teardown queues `Disconnected` behind it, so one drain
after `DisposeAsync()` gives the rest of the batch and then
`Disconnected`, with no `Poll()`. While the backlog blocks reads, a
frame that waits in the transport counts as server activity, so the
heartbeat timeout does not expire on a live server. A close or a failed
receive is not activity: the next `Poll()` ends the session with that
close, and its `Disconnected` waits behind the backlog. See
[Events](events.md) for the
full consumption contract and [Error Handling](errors.md) for failure
handling.
