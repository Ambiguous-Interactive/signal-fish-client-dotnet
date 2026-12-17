# Signal Fish Protocol — Quick Reference

Canonical facts for the .NET client. When this file and the upstream server
docs disagree, **the server wins** — verify and update this file.

- Server repo: <https://github.com/Ambiguous-Interactive/signal-fish-server>
- Protocol docs: <https://github.com/Ambiguous-Interactive/signal-fish-server/blob/main/docs/protocol.md>
- Client-building guide: <https://github.com/Ambiguous-Interactive/signal-fish-server/blob/main/docs/guides/building-a-client.md>
- Machine-readable spec (AsyncAPI 3.0): `spec/signal-fish-protocol.asyncapi.yaml` in the server repo

## Transport & endpoints

| Item | Value |
| --- | --- |
| Default port | `3536` |
| v2 endpoint | `/v2/ws` (mandatory relay floor) |
| v3 endpoint | `/v3/ws` (optional negotiated capabilities) |
| Health | `GET /v2/health` |
| Client config | `GET /v2/client-config`, `GET /v3/client-config` → `max_outbound_message_size` |
| Size header | `x-signal-fish-max-outbound-message-size` on the upgrade response |
| Encoding | JSON text frames; MessagePack optional for game data (`game_data_formats`) |
| Server inbound limit | `max_message_size` default **64 KiB** — client outbound must stay under it |
| Server outbound limit | `max_outbound_message_size` default **8 MiB** (8388608) |
| Client receive limit | At least `max_outbound_message_size` (range `1..=67108864`); both clients raise their frame cap to it after `ProtocolInfo` |

## Envelope

```json
{ "type": "JoinRoom", "data": { "game_name": "my_game", "player_name": "Alice" } }
{ "type": "PlayerReady" }
```

- `type`: PascalCase discriminator. Payload fields: `snake_case`.
- No-payload messages omit `data` entirely.

## Mandatory v2 lifecycle

```text
Client                              Server
  |--- Authenticate? ---------------->|
  |<-- Authenticated -----------------|
  |<-- ProtocolInfo ------------------|
  |--- JoinRoom --------------------->|
  |<-- RoomJoined --------------------|
  |<-- LobbyStateChanged -------------|
  |--- PlayerReady ------------------>|
  |<-- LobbyStateChanged (all_ready) -|
  |--- StartGame -------------------->|
  |<-- GameStarting ------------------|
  |--- GameData --------------------->|   (relay loop)
  |<-- GameData ----------------------|
  |--- LeaveRoom --------------------->|
  |<-- RoomLeft ----------------------|
```

- `JoinRoom` without `room_code` creates a room (6-char code); with a code
  it joins (or creates with that code). Optional `join_only: true` pins a
  code join to an existing room: an unknown code is refused
  `ROOM_NOT_FOUND`, never creates (collision-safe directory joins;
  server 0.10.0). `join_only` without `room_code` is refused
  `INVALID_INPUT`; an older server ignores the flag — treat an
  unexpected `RoomJoined` as version skew. `Authenticate` is required
  first in allowlist mode, optional in open mode.
- Readiness never auto-starts; `StartGame` is authority-gated.
- Mandatory handling: `Error`/`*Failed` with `error_code`, `Ping`/`Pong`
  heartbeat, close-code reactions.

## Optional features

| Feature | Version | Notes |
| --- | --- | --- |
| `Reconnect` + `Reconnected` replay | v2+ | control events only; window default 300 s |
| Spectators (`JoinAsSpectator`) | v2+ | |
| Authority (`AuthorityRequest`) | v2+ | |
| v3 negotiation (`protocol_version: 3`) | v3 | + `supported_transports`, `supported_topologies` |
| Delivery classes `reliable`/`latest`/`volatile`, `seq`/`epoch`, `DeliveryReport` | v3 | mandatory once negotiated |
| WebRTC mesh (`SessionPlan`, `Signal`, `NewPeer`, `TransportStatus`, `PeerTransportStatus`) | v3 | obey the server plan; never recompute glare; keep the relay floor flowing (never block on P2P) |
| `RoomOperation` (admin ops with `operation_id`) | v3 | |

## Server timeouts / limits (defaults)

| Key | Default |
| --- | --- |
| `websocket.auth_timeout_secs` | 10 |
| `idle_timeout_secs` | 300 |
| `server_ping_interval_secs` | 10 |
| `pong_timeout_secs` | 5 |
| `slow_consumer_timeout_ms` | 5000 |
| `server.reconnection_window` | 300 s |
| `server.event_buffer_size` | 100 (control-event replay ring) |
| `default_max_players` | 8 (limit 100) |
| `room_code_length` | 6 |

## Close codes

| Code | Meaning |
| --- | --- |
| 4000 | server_shutdown |
| 4001 | auth_timeout |
| 4002 | slow_consumer (congestion) |
| 4003 | activity_timeout |
| 4004 | idle_timeout |
| 4005 | room_inactive |
| 4006 | inbound_rate_limited |
| 4007 | kicked |
| 1009 | outbound_message_too_large |

## Common error codes

`ROOM_FULL`, `ROOM_NOT_FOUND`, `INVALID_GAME_NAME`, `INVALID_INPUT`,
`RATE_LIMIT_EXCEEDED`, `MISSING_APP_ID`, `INVALID_APP_ID`,
`CONNECT_TOKEN_INVALID`, `CONNECT_TOKEN_REQUIRED`,
`INVALID_DELIVERY_CLASS`, `GAME_START_NOT_READY`, `GAME_START_FORBIDDEN`,
`INVALID_ROOM_STATE`, `RECONNECTION_FAILED`, `RECONNECTION_EXPIRED`,
`RECONNECTION_TOKEN_INVALID`, `PLAYER_ALREADY_CONNECTED`, `NOT_IN_ROOM`,
`SERVER_DRAINING`, `UNSUPPORTED_GAME_DATA_FORMAT`.
Full list: `docs/reference/error-codes.md` in the server repo.

### UNSUPPORTED_GAME_DATA_FORMAT (downgrade notice)

`Authenticate.game_data_format` naming an encoding the deployment does not
support is refused with this error frame **before** `Authenticated`; the
session then pins to JSON. The client consumes exactly one notice — a
`ServerError` event, never fatal — and refuses per policy a repeat
notice. Any other pre-auth error code keeps its existing handling
(informational `ServerError`; the violation policy is never consulted),
and auth refusals are `AuthenticationError` frames on a separate path.
The refused token never re-selects at `ProtocolInfo`, even if the
advertisement names it. On a legacy server that never sends
`ProtocolInfo`, the pre-negotiation window spans the connection, so a
second notice is out of contract there too.

## Rate limit shapes

`Authenticated.data.rate_limits` → `{ "per_minute": 60, "per_hour": 3600,
"per_day": 86400 }` — budgets apply to requests; relay has separate byte
budgets (`max_relay_bytes` 256 MiB/sender/window,
`max_room_relay_bytes` 1 GiB/room/window).

## ProtocolInfo payload

- Required: `capabilities`, `game_data_formats` (both lists; may be
  empty).
- Negotiated v3 adds: `protocol_version`, `min_protocol_version`,
  `max_protocol_version`, `transports`, `max_outbound_message_size`,
  `implementation_version` — the exact server release (e.g. `"0.10.0"`)
  disclosed behind authentication, so a client can pin the deployment it
  tested against — and `game_data_limits`: one
  `{ "encoding": ..., "max_bytes": ... }` entry per capped encoding the
  connection can negotiate, in canonical encoding order. The limits list
  appears only when the deployment configures
  `security.max_game_data_bytes`; an over-cap payload is refused
  `MESSAGE_TOO_LARGE` at admission, so treat the caps as pre-flight
  advice.
- Every v3 addition is absent on a negotiated v2 connection (frozen v2
  wire shape); an explicit JSON `null` decodes as absent.

## Environment

- Server env nesting uses double underscores:
  `SIGNAL_FISH__SECURITY__ENFORCE_APP_ID_ALLOWLIST=false`.
- Reference client env: `SIGNAL_FISH_URL` (e.g. `ws://localhost:3536/v2/ws`).
