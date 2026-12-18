# Server Conformance

The client is validated against the server's client-author conformance
checklist (`docs/guides/building-a-client.md` in the server repo). Each
scenario runs the real client stack — `SignalFishPollingClient` over
`WebSocketTransport` — against the live server in open mode.

Run it locally with Docker: `pwsh -NoProfile -File scripts/run-e2e.ps1`.
CI runs the same suite whenever a PR or main push touches the client or
the suite (`e2e.yml`, service container). The full checklist passes
against the live server: items 1-6 and the client-side half of item 7
were first verified on PR #44's `e2e` run; the bidirectional partition
drill completes item 7 (first verified on PR #46's `e2e` run).

## Checklist status

Checked items are covered by `tests/SignalFish.Client.E2E`
(`ServerConformanceTests`).

- [x] **Handshake policy + join + relay** — open-mode optional
      `Authenticate` first (answered by `Authenticated` + `ProtocolInfo`),
      room create + join, `GameData` round-trip in both directions with
      sender identity, clean `LeaveRoom`.
- [x] **Two-player lobby + start** — both players ready, `all_ready`
      observed, `StartGame`, both seats see `GameStarting`.
- [x] **StartGame rejection** — `GAME_START_NOT_READY` for a premature
      authority start; `GAME_START_FORBIDDEN` for a non-authority start in
      an authority room; both surfaced as typed `error_code` data.
- [x] **`all_ready` invalidation** — a later joiner (unready, no corrective
      broadcast) invalidates a cached `all_ready: true`, the next start
      fails with `GAME_START_NOT_READY`, and the lobby recovers once the
      joiner readies.
- [x] **Error handling** — `ROOM_FULL` on a join past the room ceiling;
      `ROOM_NOT_FOUND` on a spectator join to a missing room.
- [x] **Heartbeat** — a client pinging every second outlives the server's
      ping timeout in silence and still relays afterwards.
- [x] **Directional liveness** — both halves through an in-process TCP
      proxy (`PartitionProxy`): the silent-client half (a client that
      stops writing is dropped by the server's reapers), a severed
      client→server direction ending in the server's typed liveness close
      (the server's diagnosis reaches the client through the still-open
      reverse direction — never a synthetic 1006), and a severed
      server→client direction that keeps carrying outbound relay
      end-to-end until the client's own liveness clock declares death
      (local 1006). Reconnect-after-partition lands with M4.4
      reconnection.
- [x] **Spectator flow + sealed rooms** (M5.1) — a password-sealed room
      refuses passwordless and wrong-password joins with the same
      `PASSWORD_REQUIRED` code (missing vs wrong is indistinguishable to
      the sender), admits the correct one, and the spectator leave
      confirms.
- [x] **Authority claim + gated start** (M5.2) — an authority-enabled room
      hands the seat to a claiming player (`AuthorityResponse` +
      `AuthorityChanged`, mirrored in both snapshots) and only the holder
      can start the game (`GAME_START_FORBIDDEN` for the old authority).
- [x] **v3 negotiation** (M6.1) — the `/v2` endpoint keeps the relay floor
      (extended `ProtocolInfo` fields absent, nothing negotiated), while a
      `/v3` `Authenticate` advertising v3 receives the capped-down result
      in the extended `ProtocolInfo` (negotiated version + min/max +
      transports + outbound bound), mirrored on the client snapshot.
      Floor note: the reconnection token
      rides `RoomJoined`/`Reconnected` only on v3+ deployments (the v2
      wire omits it — `docs/concepts/reconnection.md` in the server
      repo), so the *live-server* reconnection scenario waits for the v3
      E2E work (M6.6); the v2-floor procedure is fully covered by the
      golden-driven integration tests.
- [x] **v3 delivery classes** (M6.2) — on a negotiated-v3 room, reliable
      rides the v2 wire form while `latest{key}` and `volatile` carry
      their class metadata end-to-end; received frames surface the
      sender's class (and key) on the event. The SDK struct makes the
      illegal class/key pairings behind the server's
      `INVALID_DELIVERY_CLASS`/`INVALID_INPUT` refusals unrepresentable
      (local admission refuses classified sends without a negotiated v3).
- [x] v3 binary game data (M6.4): the MessagePack relay envelope decodes
      strictly (RFC-4122 sender bytes, opaque payload, paired non-zero
      stamps), format negotiation admits binary only against a negotiated
      non-JSON encoding, and binary frames gate through the same
      delivery-accountability engine — binary is reliable, sharing the
      sender's seq stream. The live two-way round trip runs in the
      conformance suite (M6.6).
- [x] v3 mesh signaling client surface (M6.5): `SessionPlan`/`NewPeer`/
      `PeerTransportStatus`/`Signal` decode against the golden wire and
      surface as typed events; the plan doubles as the signal-admission
      session fact (latest-wins, generation + peer + webrtc-transport
      send fences, `SendSignal` never touches the wire when refused);
      `SendTransportStatus`/`SendProvideConnectionInfo` admit per the
      server's v3/v2 gating; `MeshSession` folds the event stream into a
      plan-obedient peer view (Rust `mesh.rs` parity). The live-server
      scenarios (`v3-mesh-webrtc`, `v3-host-topology`, `v3-host-failover`,
      plus the explicit relay-floor plan) run in the conformance suite
      (M6.6), with the retired-generation plan fence and inbound
      stale-signal suppression ported from the Rust client.
- [x] **Compact frames and game-data codecs** (#173, #174) —
      `GameDataCodecConformanceTests`, against server 0.16.3 with
      `protocol.enable_compact_game_data` and
      `protocol.enable_game_data_codecs` on. Compact and plain v3
      MessagePack clients share a room: binary data in every class and
      text data arrive with the exact payload, and compact recipients keep
      the class and key. Codec clients negotiate `zstd` and `zstd_stream`
      and relay snapshots in order with a continuous `seq`, both ways and
      from the async client too, in less than half of the payload bytes. A
      member without codecs gets plain frames, and compression starts again
      after it leaves. A late joiner decodes the stream from its first
      frame, and a per-tick batch of five inputs is one frame with one
      `seq`. The fixture runs only with `-GameDataCodecs`; with that switch,
      a server that does not echo the capabilities fails it.
- [ ] Reconnect (live): the live-server reconnection drill still lands
      with a later round; the v2-floor procedure is covered by
      golden-driven integration tests.
