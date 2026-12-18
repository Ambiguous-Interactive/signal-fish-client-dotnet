# Delivery & Backpressure

What happens to a message between `SendGameData` on one client and the
event another client drains: the v3 delivery classes, the server stamps
and gap reports the client validates, where delivery surfaces on each
client, and every bounded queue between your code and the wire.

## Delivery classes

JSON `GameData` carries an optional v3 classification
(`SignalFish.Client.Protocol.GameDataClass`, wire tokens
`reliable`/`latest`/`volatile`; the server answers
`INVALID_DELIVERY_CLASS`/`INVALID_INPUT` for anything else):

| Class | Value | Wire behavior | Intended use |
|-------|-------|---------------|--------------|
| `GameDataClass.Reliable` | 1 | The default: omits the metadata entirely and reproduces the v2 relay-floor wire form. Preserve the message or close the slow recipient loudly. | Control and state transitions that must not vanish. |
| `GameDataClass.Latest` | 2 | Coalescing: the server retains only the newest queued value per sender-defined `key`. | Replaceable state such as position or aim. |
| `GameDataClass.Volatile` | 3 | Opportunistic: dropped under pressure rather than backlogged; never paces the sender. | Ephemeral effects and frequent samples. |

Binary game data (`SendBinaryGameData`) shares the sender's per-room
sequence stream with their JSON frames. Without compact frames it is the
raw payload with no class metadata, so it is **always reliable**
(`BinaryGameDataFrame`). On a connection that negotiated compact frames
it can use every class (see [Compact game data](#compact-game-data)).

## Sequence stamps and accountability

On a negotiated-v3 connection the server stamps every relayed frame with
the sender's `seq` (per-room relay sequence, `ulong`) and `epoch`
(incarnation, `uint`): inbound JSON frames expose them as
`IncomingGameData.Seq`/`IncomingGameData.Epoch` (`null` on the v2 wire),
and the binary envelope carries them as mandatory non-zero fields. The
v2 wire omits both.

`DeliveryGate` and `DeliveryAccountability` validate the stamp stream
per connection: sender baselines from the room/reconnect snapshots
(`SenderBaseline`: `PlayerId`, `Epoch`, `Seq`), joined/left/reconnected
lifecycle boundaries, exact gap coverage, stale-incarnation suppression,
monotonic `RelayStats`, and unsupported-format advisory causality. A
sequence hole is authorized only by matching prior `DeliveryReport`
gap ranges; counters are diagnostics, not authorization. A retained
range may not cover the delivered sequence itself, even when earlier
ranges explain a skipped prefix. The validator rejects that contradiction
before it changes any retained range or sender progress. This applies to
current and announced epochs and to departed tails. A conforming server
never sends a covered sequence. The engine
also bounds its own state: one report carries at most
`DeliveryAccountability.DeliveryReportMaxGaps` (256) gap ranges, with
16 announced epochs and 16 departed incarnations retained per sender and
1024 total pending gaps.

Every frame is also labeled for the application:
`GameDataDisposition.Apply` means the payload belongs to the visible
incarnation; `GameDataDisposition.Stale` means it is trailing data of a
departed or superseded incarnation — the accounting still advances but
the payload is not surfaced.

## Compact game data

A server with the `compact_game_data` capability can relay game data in
compact binary frames: a one-byte header and short LEB128 varints
replace the JSON or MessagePack envelope, so a small game-data frame
costs a few bytes of envelope instead of dozens.

Both clients ask for compact frames by default. Every handshake that
asks for protocol v3 or higher lists
`SignalFishClientInfo.CompactGameDataCapability` (`"compact_game_data"`)
in `requested_capabilities`: your `SendAuthenticate` with
`AuthenticateMessage(protocolVersion: 3)`, and on the async client every
automatic reconnect with `SignalFishClientOptions(protocolVersion: 3)`.
You do not have to list the token. A handshake without a protocol
version keeps the v2 floor bytes; list the token yourself to ask there.
To never ask, pass `new SignalFishClientOptions().WithCompactGameData(false)`
(or the `PollingClientOptions` twin): the handshake then drops the token,
and codecs with it.

The capability applies only when `ProtocolInfo.Capabilities` echoes it;
`ClientSnapshot.CompactGameData` reports the outcome. A server that does
not echo it (its `protocol.enable_compact_game_data` switch is off, or it
is older than the capability) keeps the connection on its v3 frames, with
no error. On a connection that negotiated compact frames:

- Every relayed game-data frame arrives as a compact frame. The client
  maps the frame's sender index to the player and surfaces the usual
  `GameData` event with `FromPlayer`, `Class`, `Key`, `Seq`, and `Epoch`.
  A frame the sender wrote as JSON arrives as JSON bytes (`enc` = json);
  other payloads arrive in the negotiated encoding.
- `SendBinaryGameData(payload, classification, key)` sends a compact
  frame in the negotiated encoding with any class. `SendGameData` keeps
  sending JSON text frames.
- Room snapshots, `PlayerJoined`, and `PlayerReconnected` carry each
  player's sender index (`PlayerInfo.SenderIndex`,
  `PlayerReconnectedMessage.SenderIndex`). An index stays valid while the
  player's frames are still due: after a departure until `final_seq` is
  delivered or reported as a gap, and after a reconnect until the first
  frame on the new index. A `PlayerJoined`, `PlayerReconnected`, or
  `PlayerLeft` that delivery accountability refuses changes no sender
  index and no codec state, under every policy. Under `Observe`, its
  violation and its event still surface.

The client refuses a broken frame stream:

| What arrives | Result |
|--------------|--------|
| A malformed frame (bad header, truncated or non-minimal varint, zero `seq`) | `DecodeFailed` with `RefusedHeader`, `InvalidVarint`, `InvalidFieldValue`, or `Truncated`. A frame with the codec bit set (`X` = 1) carries a codec section; see [Game-data codecs](#game-data-codecs). |
| An `enc` = json payload that is not one JSON value | `DecodeFailed` at the payload's offset. |
| An unknown or retired sender index, an addressed frame, an encoding that is neither json nor the negotiated one, or a snapshot, join, or reconnect without a valid sender index | A `ProtocolViolation` under the violation policy. The payload never surfaces, even under `Observe`. |
| An echo the client did not request, an echo below protocol v3, or a repeated `ProtocolInfo` that switches compact frames on or off | A `ProtocolViolation`; the `ProtocolInfo` does not apply. |

## Game-data codecs

A server with the `game_data_codecs` capability can carry compressed
game data on compact frames:

- `zstd` (id 0): each payload is compressed on its own.
- `zstd_stream` (id 1): one compression stream per sending connection,
  so a payload can reuse bytes from the sender's earlier payloads.
  Only reliable broadcast frames use it.
- A batch: several messages in one frame body, each surfacing as its
  own event.

Codecs ride on compact frames, so the client asks for them only when it
asks for compact game data. A v3 `SendAuthenticate` (and every
automatic reconnect handshake) that asks for compact game data, by
default or because it lists
`SignalFishClientInfo.CompactGameDataCapability`, also lists
`SignalFishClientInfo.GameDataCodecsCapability` (`"game_data_codecs"`)
and `"game_data_codecs": [0, 1]`. To turn codecs off, pass
`new SignalFishClientOptions().WithGameDataCodecs(false)` (or the
`PollingClientOptions` twin): the handshake then asks for neither the
capability nor the list. `ClientSnapshot.GameDataCodecs` reports the
codecs the server accepted (empty when none).

Receiving:

- A codec frame is decoded before it surfaces. A batch surfaces one
  `GameData` event per message, in order, and every message carries the
  frame's `Seq`.
- A decoded frame body may not exceed the decode cap:
  `ProtocolInfo.MaxOutboundMessageSize`, or 8 MiB when the server does
  not send one. A batch holds at most 4,096 messages. A
  `MaxOutboundMessageSize` outside `1..=67108864` (the server's bounds)
  is a lifecycle violation: the client refuses that `ProtocolInfo`.
- A body that fails to decode, or decodes past the cap, surfaces as
  `DecodeFailed` with `DecodeError.CodecBody` at the body's offset in
  the frame. Its `seq` still counts, so no gap is reported for it.
- After a `zstd_stream` failure, the client sends
  `GameDataCodecResync` for that sender, repeats it every second, and
  drops the sender's stream frames until the sender starts a new
  stream. A `DeliveryReport` gap with the reason `unsupported_format`
  in a sender's stream does the same. No other gap does, and a report
  that the client refuses starts no recovery.

Sending (`SendBinaryGameData`):

- The client compresses only when every other player and every
  spectator in the room lists the codec and this client's game-data
  format. Otherwise the frame goes out plain.
- A reliable payload of 16 bytes or more uses `zstd_stream`. Another
  payload of 64 bytes or more uses `zstd`. A `zstd` body that does not
  shrink the payload, and any payload above the decode cap, go out
  plain.
- A stream body can be larger than its payload, so a payload above the
  codec body limit does not use `zstd_stream`. The limit is
  `cap - (cap / 256 + 128)` bytes. The `cap` is the server's
  `ProtocolInfo.GameDataLimits` entry for the format (64 KiB when there
  is none), or a frame bound less 28 bytes of frame overhead when that
  is smaller. The frame bound is 65,534 bytes (the largest frame that
  every SDK's transports send), or the transport's outbound cap when
  that is smaller (`WebSocketTransport` and `SignalFishWebGLTransport`
  name their cap; the client knows no cap of another transport). The
  async client reads the cap again from each transport that a reconnect
  installs. With the defaults, the limit is 65,123 bytes, the same as in
  the Rust SDK. Such a payload goes as `zstd` when that shrinks it, else
  plain, and the next stream frame is a reset. A payload that fits the
  frame cap without a codec thus fits it with one.
- The stream starts over (a reset) when the client joins a room, when
  a new member joins, when the server relays another member's resync
  request, and after a server `Error`.
- The async client compresses a payload when the driver writes it,
  not when you call `SendBinaryGameData`, so the stream always follows
  the room as it is when the frame reaches the wire. The polling
  client compresses on the call.

The client refuses a broken codec stream:

| What arrives | Result |
|--------------|--------|
| A codec section with reserved bits or a reserved codec id, a reset on `zstd`, a missing or malformed reset basis, or `zstd_stream` on a frame that is not a reliable broadcast | A `ProtocolViolation` under the violation policy. The payload never surfaces. |
| A codec frame on a connection that did not negotiate codecs, or a codec id the server did not accept | A `ProtocolViolation`, as above. |
| A `GameDataCodecResyncRequested` without negotiated codecs, outside a player membership, or without a valid `by` | A `ProtocolViolation`. |
| A `ProtocolInfo` that lists codecs without echoing the capability, echoes it without `compact_game_data` or without a codec list, accepts none of the requested codecs, or changes the accepted codecs on a repeat | A `ProtocolViolation`; the `ProtocolInfo` does not apply. |

## Game-data batching

A codec connection can also send several binary game-data messages in
one frame (server issue #2050). The messages share one header, one
compressed body, and one WebSocket frame, so they compress against each
other, and the server charges the frame once against its rate limits
and gives it one `seq`. Receivers get each message as its own
`GameData` event, in order. A held message waits, so batching is off by
default. Choose a mode with `WithGameDataBatching` on
`SignalFishClientOptions` or `PollingClientOptions`:

| Mode | A held batch flushes |
|---|---|
| `GameDataBatching.Off` (default) | Never held: each message is its own frame. |
| `GameDataBatching.PerTick` | At the end of the application's tick: at the start of the next `Poll()` of the polling client, or at `FlushGameData()` on the async client. |
| `GameDataBatching.Window(maxDelay, maxBytes, maxMessages)` | When the oldest held message has waited `maxDelay` (1 ms to 1 s), or the decoded batch reaches `maxBytes` (64 B to 1 MiB) or `maxMessages` (2 to 4096). |

```csharp
// A game loop that polls once per frame.
PollingClientOptions options = new PollingClientOptions()
    .WithGameDataBatching(GameDataBatching.PerTick);

// At most 20 ms of added delay.
GameDataBatching window = GameDataBatching.Window(
    TimeSpan.FromMilliseconds(20), 16 * 1024, 64);
```

Use `PerTick` if your game can let a message wait until the end of its
tick. A server benchmark replayed captured browser play (about 1.6 to
1.9 messages per tick, with `zstd_stream`). With per-tick batches, the
server sent 41% to 53% fewer bytes per room and received 43% to 46%
fewer, and a t4g.micro sustained up to twice the games. No measured cell
had fewer games
([server #2050 result](https://github.com/Ambiguous-Interactive/signal-fish-server/issues/2050#issuecomment-7834761973)).

What the client batches, and when a batch flushes early:

- Only binary game data on a connection that negotiated
  [game-data codecs](#game-data-codecs): a frame without a codec cannot
  carry a batch. JSON game data, control messages, and the binary sends
  of a connection without codecs go out at once, as before.
- A batch holds messages of one delivery class and, for `Latest`, one
  key (client sends are broadcasts, so a batch has one target). A send
  of another class or key flushes the held batch first, and so does any
  other command (a text message, a room operation, a signal, a ping),
  so the order on the wire is the order of the calls. A send for which
  the room selects no codec (a member without codecs) also goes at once.
- The server treats a batch as one frame of its class: a `Latest` batch
  is one value of its key, which a newer frame on the key supersedes
  whole, and a dropped `Volatile` batch loses all of its messages.
- `SendBinaryGameDataAndFlush(...)` adds a message and flushes the batch
  with it, for a message that must not wait. `FlushGameData()` flushes
  the batch. On the async client it queues a flush behind the sends
  before it, and queues nothing when no send was held since the last
  flush or since any other command (which flushes the batch itself).
- The polling client sends a `PerTick` batch at the start of the next
  `Poll()`, before the poll applies new room state, and a window's batch
  at the first `Poll()` at or after its deadline. The polling client
  otherwise sends on the call, so `PerTick` adds up to one tick of
  delay there. The async client times a window itself and needs
  `FlushGameData()` for `PerTick`.

A flushed batch is framed when it leaves the client: at the flush on
the polling client, and when the driver writes it on the async client.
Two or more messages go as one `zstd_stream` frame for reliable sends
that every other member decodes, otherwise as one `zstd` frame. A
`zstd` batch that would not be smaller on the wire than its messages
sent one by one goes as single frames instead, and so does a batch
whose room no longer selects a codec. A batch stays within three
limits:

- the codec body limit (65,123 bytes with the defaults; see
  [Game-data codecs](#game-data-codecs)), so the server never refuses
  the frame as too large and every transport can send it;
- the receivers' decode cap, `ProtocolInfo.MaxOutboundMessageSize`
  (8 MiB when absent): no batch decodes past what its receivers accept;
- 4,096 messages, the most a receiver splits out of one batch.

A message that fills a batch flushes it; a message too large for any
batch goes alone, after the held batch.

Held messages behave like queued commands when the connection ends:

- A graceful `DisposeAsync` of the async client (in a room, with a
  `ShutdownTimeoutMilliseconds` above zero, no pending room operation,
  and room in the command queue) queues the leave behind the commands
  already queued. The driver sends those commands and the held batch
  before the leave.
- Any other end sends nothing more, and drops the held messages and
  the queued commands, a queued `FlushGameData()` included: a
  connection loss, an async reconnect round, a dispose that is not
  graceful (not in a room, a zero shutdown timeout, a pending room
  operation, or a full command queue), and the polling client's
  `DisposeAsync`.

So `FlushGameData()` followed by `DisposeAsync()` is no sure way to
send the held messages. To leave with them sent, call `SendLeaveRoom()`
and wait for `RoomLeft`: a room operation flushes the batch before it,
so the messages sent before `SendLeaveRoom()` go before `LeaveRoom`.

## Delivery reports

The server's `DeliveryReport` frame carries per-class counters for this
connection plus the ranges its retention policies withheld
(`DeliveryReportMessage`):

- `PerClass` (required): `Reliable` (`Delivered`, `Abandoned`,
  `UnsupportedFormat`), `Latest` (`Delivered`, `Superseded`,
  `DroppedFull`, `Abandoned`, `UnsupportedFormat`), and `Volatile`
  (`Delivered`, `Dropped`, `Abandoned`, `UnsupportedFormat`) counters.
- `Gaps` (optional): `DeliveryGap` values — `FromPlayer`, `Epoch`,
  `FromSeq`..`ToSeq` (inclusive), and the `DeliveryGapReason` that
  withheld them (`LatestSuperseded`, `LatestDroppedFull`,
  `VolatileDropped`, `UnsupportedFormat`).

How reports surface on each client:

- **Async client:** `PollEventKind.DeliveryReport` events from
  `TryDequeueEvent`/`DequeueEventAsync`; the payload rides
  `PollEvent.DeliveryReport`.
- **Polling client:** the same `PollEventKind.DeliveryReport` event,
  produced by `Poll()` and consumed in the `DrainEvents()` loop.

Per-interval relay accounting surfaces alongside it as
`PollEventKind.RelayStats` (`RelayStatsMessage`: `IntervalMs`,
`SentToYou`, `DroppedForYou`, `BackpressureEvents`). v2 connections
never receive `DeliveryReport` at all — one arriving there is itself a
delivery-accountability violation.

## Violation policy

When a decoded frame violates the delivery contract (a bad baseline, an
unauthorized gap, a non-monotonic report), the violation is always
surfaced as a `PollEventKind.ProtocolViolation` event with its
`PollEvent.Diagnostic` text; the configured policy decides what happens
to the session (`SignalFish.Client.Core.DeliveryViolationPolicy`):

| Policy | Value | Behavior |
|--------|-------|----------|
| `DeliveryViolationPolicy.Quarantine` | 1 (default) | Emit the violation and suppress subsequent room game data until the next authoritative rebaseline (`RoomJoined`/`SpectatorJoined`/`Reconnected`) or session end; the session stays usable. The latched state is exposed as `ClientSnapshot.Quarantined`. |
| `DeliveryViolationPolicy.Disconnect` | 2 | Emit the violation and tear the signaling connection down. |
| `DeliveryViolationPolicy.Observe` | 3 | Emit the violation and keep the documented delivery behavior — except a baseline that fails validation is still refused, because a broken roster must never replace the client's cursors. |

Both clients expose it as a constructor option, defaulting to
quarantine: `SignalFishClientOptions(violationPolicy: ...)` and
`PollingClientOptions(violationPolicy: ...)`.

## Backpressure

Every hop is bounded, and no hop drops silently:

- **Send cap:** both transports cap one frame at the server inbound
  limit — `WebSocketTransport.DefaultOutboundCapBytes` and
  `SignalFishWebGLTransport.DefaultOutboundCapBytes`, both 64 KiB.
  Oversized sends throw before the wire.
- **Frame bound:** the inbound frame cap starts at
  `SignalFishClientOptions.MaxFrameBytes` /
  `PollingClientOptions.MaxFrameBytes` (default `64 * 1024`). The server
  can relay frames up to its `max_outbound_message_size` (8 MiB by
  default, at most 64 MiB), so after a `ProtocolInfo` that gives this
  value, the cap is the larger of the two values. A smaller
  `MaxFrameBytes` does not refuse frames that the server can send.
  Before `ProtocolInfo`, and on a connection whose `ProtocolInfo` gives
  no value (negotiated v2), `MaxFrameBytes` is the cap. A frame above
  the cap is a protocol violation: the client reports
  `ProtocolViolation` and drops the frame, and its game data becomes a
  gap. The transport also bounds each frame it receives (see
  [Transport](transport.md)); a frame above that bound ends the
  connection with close code 1009.
- **Command queue (async client):** a bounded ring, default
  `SignalFishClientOptions.DefaultCommandCapacity` (1024).
  `SendGameData` and `SendBinaryGameData` fail fast with
  `AdmissionError.SendBufferFull` when it is full — nothing is queued
  and nothing is dropped silently. `SendGameDataReliableAsync` (async
  client only) waits for a slot instead, pacing the caller to transport
  throughput. *Queued is not delivered:* work still queued when the
  connection ends is discarded with it.
- **Event queue:** the async client's event queue defaults to
  `DefaultEventCapacity` (256); the polling client's event ring
  (`PollingClientOptions.EventCapacity`, minimum 3) pauses frame
  consumption when full until you drain. A consumer that stops
  draining eventually stops the socket being read — the server then
  sees *you* as the slow consumer.
- **Server-side pressure** surfaces as data, not silence: the gap
  reasons (`LatestDroppedFull`, `VolatileDropped`, `UnsupportedFormat`),
  the per-class `Abandoned` counters, and
  `RelayStats.BackpressureEvents` name exactly what was withheld and
  why.

## Choosing a class

| You are sending | Use |
|-----------------|-----|
| State transitions, chat, roster changes | `GameDataClass.Reliable` |
| High-rate replaceable state (position, aim, timer) | `GameDataClass.Latest` with a stable key per stream |
| Fire-and-forget effects, per-tick samples | `GameDataClass.Volatile` |
| Pre-encoded binary payloads (a negotiated non-JSON encoding) | `SendBinaryGameData` (reliable; any class with compact game data) |

```csharp
using System.Text;
using SignalFish.Client.Protocol;

var client = /* SignalFishClient or SignalFishPollingClient */;

// Reliable — the default class, the v2 relay-floor wire form.
CommandSend sent = client.SendGameData(new GameDataMessage(
    Encoding.UTF8.GetBytes("{\"move\":17}")));

// Latest — keyed coalescing: only the newest value per key survives.
sent = client.SendGameData(new GameDataMessage(
    Encoding.UTF8.GetBytes("{\"pos\":[12.5,-3.0]}"),
    GameDataClass.Latest,
    key: 42));

// Binary game data — requires a negotiated v3 connection with a
// non-JSON game-data encoding. Reliable by default; the latest and
// volatile classes need compact game data.
sent = client.SendBinaryGameData(payload);
sent = client.SendBinaryGameData(payload, GameDataClass.Latest, key: 42);
if (!sent.Accepted)
{
    // sent.Refusal is AdmissionError.ProtocolUnsupported (v3 was not
    // negotiated), AdmissionError.BinaryFormatNotNegotiated (the
    // session negotiated the JSON encoding), or
    // AdmissionError.CompactGameDataNotNegotiated (a latest or volatile
    // send without compact game data). Nothing reached the wire.
}
```

Payloads are validated at construction (`GameDataMessage` requires a
verbatim UTF-8 JSON value no deeper than 128 containers), so a malformed
payload is refused before any send is attempted. On the async client,
prefer `SendGameDataReliableAsync` for high-rate reliable payloads: it
applies the same admission verdicts but waits for queue space instead of
refusing.

## See also

- [Protocol Versioning](protocol-versioning.md) — how v3 is negotiated
  and what stays gated on v2.
- [Client API](client-api.md) — the send and event-drain methods.
- [Polling client](polling-client.md) — the single-threaded drain loop.
- [Events](events.md) — `DeliveryReport`, `RelayStats`, and
  `ProtocolViolation` events.
- [Errors](errors.md) — `AdmissionError` verdicts.
