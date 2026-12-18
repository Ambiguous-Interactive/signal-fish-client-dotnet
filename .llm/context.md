# Signal Fish .NET Client — LLM Agent Instructions

You are working on the .NET client SDK for the Signal Fish multiplayer signaling
service. This file is the canonical context entrypoint for every AI agent
front-end (Claude Code, Codex/ChatGPT, Gemini CLI, Cursor, GitHub Copilot,
opencode, and others). Procedural skills live in the [skills/](./skills/)
directory — see [Skills Reference](#skills-reference).

---

## Repository Overview

- **Package**: `SignalFish.Client` — a C# client for the
  [Signal Fish server](https://github.com/Ambiguous-Interactive/signal-fish-server),
  a lightweight in-memory WebSocket signaling server for peer-to-peer
  multiplayer games (rooms, lobbies, reconnection, spectators, authority,
  WebRTC signaling, relay).
- **Target**: `netstandard2.1`, explicitly **Unity compatible** (Unity 2021.2+,
  Mono and IL2CPP). See [unity-compatibility](./skills/unity-compatibility/SKILL.md).
- **Root namespace**: `SignalFish.Client`.
- **Protocol**: JSON over WebSocket, `{ "type": ..., "data": ... }` envelopes.
  The client handles signaling and relay only — the game owns simulation.
- **Status**: feature-complete for the 0.1.0 milestone; the public surface
  is frozen at the tagged `v0.1.0` release and every PR is gated against
  it by the api-compat check in `dotnet.yml`.

## Project Structure

```text
.llm/                    Agent context (this folder) - context.md, skills/, references/, improvement-log.md
scripts/                 PowerShell automation (index generation, linters, hooks install)
scripts/tests/           Self-tests for the automation scripts
.githooks/               Git hooks (pre-commit: linters + index freshness)
.github/                 CI workflows + Copilot instructions
src/SignalFish.Client/   The library (netstandard2.1)
tests/                   Test projects (NUnit, net8.0;net10.0 runner)
progress/                Per-session work records (session-NNN-*.md) - the historical narrative
PLAN.md                  Rolling-wave plan (local-only, gitignored): status + in-progress + future work
CLAUDE.md, AGENTS.md,    Thin pointer files that delegate to this file
GEMINI.md, llms.txt
```

## Skills Reference

Skills follow the [Agent Skills](https://agentskills.io) standard: each folder
in `.llm/skills/` contains a `SKILL.md` with `name` and `description`
frontmatter. Read the generated [Skills Index](./skills/index.md) for the full
list with trigger descriptions, and open a skill's `SKILL.md` only when its
description matches the current task. After adding or editing any skill, run
`pwsh -NoProfile -File scripts/generate-skills-index.ps1` (enforced by hooks
and CI).

Workflows are modeled as skills (verb-noun kebab-case). The mandatory
improvement workflow is [reflect-improve](./skills/reflect-improve/SKILL.md):
after any large change it retrospects the work with evidence, root-causes
problems, and folds findings into skills, references, and rules — staging
the outcome in [improvement-log.md](./improvement-log.md) (see rule 15).

## Critical Rules Summary

### C# Code Rules

1. **Target `netstandard2.1` only; stay Unity compatible.** No APIs outside the
   netstandard2.1 surface without a compatibility note (see
   [unity-compatibility](./skills/unity-compatibility/SKILL.md)).
2. **All I/O goes through the transport abstraction.** The protocol layer must
   not reference `ClientWebSocket` directly (see
   [websocket-transport](./skills/websocket-transport/SKILL.md)).
3. **Public async APIs are `Task`-based with a trailing
   `CancellationToken`** — no sync-over-async, no `async void` (see
   [api-design](./skills/api-design/SKILL.md)).
4. **Library code uses `ConfigureAwait(false)`** and never blocks on tasks
   (see [async-threading](./skills/async-threading/SKILL.md)).
5. **The v2 relay floor is sacred.** Mandatory v2 messages must always work
   byte-identically; v3 is additive opt-in (see
   [protocol-messages](./skills/protocol-messages/SKILL.md)).
6. **Wire format is `{ "type": PascalCase, "data": { snake_case fields } }`.**
   Never route on prose text; route on the `type` discriminator and
   `error_code` tokens (see
   [json-serialization](./skills/json-serialization/SKILL.md) and
   [error-handling](./skills/error-handling/SKILL.md)).
7. **Unknown message types and unknown fields must not throw** — the protocol
   is additive; surface them as forward-compatible events (see
   [json-serialization](./skills/json-serialization/SKILL.md)).
8. **Heartbeats are mandatory.** Send application-level `Ping` periodically or
   the server drops idle connections (see
   [async-threading](./skills/async-threading/SKILL.md)).
9. **Reconnection uses the server-issued token**, replays control events
   only, and never assumes `GameData` replay (see
   [reconnection](./skills/reconnection/SKILL.md)).
10. **Tests are NUnit, deterministic, and use fake transports** — no real
    network in unit tests (see [create-test](./skills/create-test/SKILL.md)).

### Documentation & Context Rules

11. **Every file under `.llm/` and every front-end pointer file must stay
    within the 300-line hard limit** (warn at 270). Run
    `scripts/lint-file-sizes.ps1` after editing (see
    [manage-skills](./skills/manage-skills/SKILL.md)).
12. **Pointer files (`CLAUDE.md`, `AGENTS.md`, `GEMINI.md`,
    `.cursor/rules/signal-fish.mdc`, `.github/copilot-instructions.md`,
    `llms.txt`) stay thin** — they only delegate here; never add content to
    them.
13. **`skills/index.md` is generated — never edit it by hand.** Regenerate
    after any skill change.
14. **Skill links are relative and must resolve** (`./*.md`,
    `../<skill>/SKILL.md`, `../../references/*.md`). Broken links fail CI.
15. **After any large change, run the
    [reflect-improve](./skills/reflect-improve/SKILL.md) loop** (trigger
    thresholds are defined in the skill): evidence-first retrospective,
    blameless root-cause analysis, and triage of findings into skills,
    references, and rules, gated by red-green verification. Record the
    outcome in `.llm/improvement-log.md` — the log must exist, use dated
    `## YYYY-MM-DD` entry headers, and stay compact (enforced by
    `scripts/lint-llm-instructions.ps1`).
16. **User-facing copy is short, simple, and to the point** (STE style):
    PR titles/descriptions, commit subjects, issue text, release notes, and
    docs. Lead with *why*, then *how*; no filler. `CHANGELOG.md` follows
    [keep-a-changelog](https://keepachangelog.com/en/1.1.0/) + semver and
    lists **only user-visible changes** — never CI, test, or tooling churn.
17. **Every enum's `0` value is a non-valid `None` sentinel, marked
    `[Obsolete]`** (see
    [api-design](./skills/api-design/SKILL.md) for the pattern): reference
    the sentinel only as `default(TEnum)` — a named reference fails the
    build under `-warnaserror`. This makes `default(...)` vs valid values
    compiler-distinguishable (`default(GameDataClass)` must never mean
    "reliable"). Enforced by `scripts/lint-enum-zero.ps1` (src/, tests/
    and unity/; exceptions need an allowlist entry with a reason).
18. **No `this.` qualification; private fields are `_camelCase`.** The
    underscore prefix is what makes unqualified access unambiguous. The
    `this.` ban is enforced by `scripts/lint-no-this-qualification.ps1`
    (IDE0003 is not enforced at build time by Roslyn — the lint script is
    the gate, wired into hook + CI).
19. **Test method names are PascalCase with no underscores** (sibling-repo
    convention): scenario and expectation read as one name
    (`DecodeExplicitNullOptionalsDecodeAsAbsent`); NUnit display names use
    dot notation (`TestName = "Input.Null.Throws"`). Enforced by
    `scripts/lint-test-names.ps1` (hook + CI).
20. **C# comments come in exactly two forms**: a comment spanning more than
    one line is ONE `/* ... */` block; a single-line comment is
    `// text` (`///` XML docs are API documentation and are exempt). Aim
    for zero comments on non-public code — naming and structure carry the
    meaning; keep only non-obvious *why*. Enforced by
    `scripts/lint-comment-form.ps1` (hook + CI).
21. **Members of every type follow one canonical order**: nested types,
    const fields, static fields, properties, instance fields, constructors,
    methods; within a category, accessibility ascends
    public → protected → internal → private, and static precedes instance
    for fields and properties. Enforced by
    `scripts/lint-member-order.ps1`; CI runs all seven convention lints via
    `scripts/lint-conventions.ps1` (hook + CI).
22. **PLAN.md is a rolling-wave plan — in-progress and future work only**
    (local-only, gitignored, 300-line budget: run
    `pwsh -NoProfile -File scripts/lint-file-sizes.ps1 -Paths PLAN.md`).
    Completed work collapses to one status row per milestone citing the
    session numbers; narratives belong in `progress/session-*.md`, and
    durable context (decisions, references, checkpoints) in
    [project-decisions](./references/project-decisions.md). Follow
    [maintain-plan](./skills/maintain-plan/SKILL.md) when updating it.
23. **A fully green PR merges in the same session, then local git
    re-syncs with the remote.** Green means every CI check green on
    the head SHA and no unaddressed review feedback. Merge under the
    repo's squash policy, converge local main (`--ff-only` pull, prune
    merged branches), and verify main is green on the squash commit
    (see [merge-green-pr](./skills/merge-green-pr/SKILL.md)).

## Protocol Essentials

Connect to `ws://<host>:3536/v2/ws` (v2 floor) or `/v3/ws` (negotiated v3).
Every frame is a JSON envelope; payloads use `snake_case` fields. The
mandatory v2 flow: `Authenticate?` → `JoinRoom` → `RoomJoined` →
`PlayerReady` → `StartGame` → `GameStarting` → `GameData` loop → `LeaveRoom`.
Handle `Error` / `*Failed` messages and close codes 4000-4007.
See [protocol-quick-reference](./references/protocol-quick-reference.md)
for the full tables, and
[protocol-messages](./skills/protocol-messages/SKILL.md) for implementation
guidance.

## Build & Development Commands

| Command | Purpose |
| --- | --- |
| `dotnet build` | Build the solution |
| `dotnet test` | Run the test suite |
| `pwsh -NoProfile -File scripts/fast-check.ps1` | Fast red-green loop: one TFM, Debug, no restore, no analyzers, loopback skipped (~22 s; ~8 s with `-Filter`) |
| `pwsh -NoProfile -File scripts/install-hooks.ps1` | One-time: activate git hooks |
| `pwsh -NoProfile -File scripts/generate-skills-index.ps1` | Regenerate `.llm/skills/index.md` |
| `pwsh -NoProfile -File scripts/lint-file-sizes.ps1` | Enforce the 300-line limit |
| `pwsh -NoProfile -File scripts/lint-llm-instructions.ps1` | Validate the whole `.llm` system |
| `pwsh -NoProfile -File scripts/lint-conventions.ps1` | Run all seven C# convention lints in one pass |
| `pwsh -NoProfile -File scripts/tests/run-all.ps1` | Run the automation self-tests |

## Naming Conventions

| Item | Convention | Example |
| --- | --- | --- |
| Types, methods, properties | PascalCase | `SignalFishClient` |
| Interfaces | `I` prefix | `ITransport` |
| Private fields | `_camelCase` | `_eventQueue` |
| Locals / parameters | camelCase | `roomCode` |
| Constants | PascalCase | `DefaultPort` |
| `this.` qualification | banned | `_count`, never `this._count` |
| Files | one public type per file, name = type | `ITransport.cs` |
| Tests | `<Type>Tests` / PascalCase, no underscores | `ClientTests.JoinRoomWithoutCodeCreatesRoom` |
| Skills | lowercase verb-noun kebab-case | `create-test` |

## Design Principles

Apply these to every change; each is enforced by the structure it names.

- **SSOT (single source of truth)**: every fact or rule lives in exactly one
  place. Truth chain for protocol facts: server docs win, then
  [protocol-quick-reference](./references/protocol-quick-reference.md)
  (updated to match), then skills, then code XML docs. Pointer files only
  delegate here (rule 12); `skills/index.md` is generated (rule 13). When a
  fact appears twice, delete one copy and link.
- **KISS**: the simplest thing that passes red-green. No new abstraction,
  test, script, or dependency without a demonstrated, recurring problem
  (mirrors the Fix Philosophy in `PLAN.md`).
- **SOLID**: depend on abstractions (`ITransport`, `ISignalFishClock`,
  `IBoundedQueue`), never on sockets or concrete timers (rules 2, 10); one
  type, one reason to change; open for extension via additive wire events,
  closed against breaking the v2 floor (rules 5, 7).

## Agent-Specific Rules

- **Single source of truth**: front-end pointer files only delegate here.
  Never duplicate rules into them; extend this file or a skill.
- **Verify before done**: run `dotnet build`, `dotnet test`, and
  `scripts/tests/run-all.ps1` when your change touches C# or the `.llm`
  system respectively. Do not declare success on unverified code.
- **No proactive git commits** unless the user explicitly asks.
- **Match upstream protocol behavior, never guess it**: when unsure about a
  message shape, consult
  [protocol-quick-reference](./references/protocol-quick-reference.md) and the
  server docs it links to — not assumptions from other SDKs.
- Keep local validation bounded: do not run network e2e loops or long-running
  servers inside an agent session without asking.
