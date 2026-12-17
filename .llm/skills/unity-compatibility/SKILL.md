---
name: unity-compatibility
description: Keep the SignalFish.Client library Unity compatible on netstandard2.1 (Mono, IL2CPP, WebGL). Use when choosing .NET APIs, adding NuGet dependencies, touching threading, WebAssembly builds, IL2CPP stripping, or anything platform-specific.
metadata:
  category: core
---

# Unity Compatibility

The library targets `netstandard2.1` and must work inside Unity 2021.2+ on
Mono, IL2CPP, and WebGL. Unity is a first-class consumer, not an afterthought.

## API surface rules

1. Only `netstandard2.1` APIs. If an API is missing from
   `System.Net.WebSockets`, `System.IO`, or `System.Threading` on
   netstandard2.1, it does not exist here.
2. **No `System.Threading.Channels`.** Bounded queuing is served by the
   internal, channel-free `IBoundedQueue` abstraction — part of how the
   dependency allowlist stays at one entry (see
   [async-threading](../async-threading/SKILL.md)).
3. **No `System.Text.Json`** — it is absent from netstandard2.1 and from
   Unity. Dependency-free JSON is achieved by the hand-rolled UTF-8 codec
   (see [json-serialization](../json-serialization/SKILL.md)); never add a
   JSON serialization package or serializer source generators.
4. No DI containers, no reflection-heavy magic, no `dynamic`, no
   `System.Linq.Expressions` on hot paths (IL2CPP interpreter and stripping
   make them slow or fragile).

## Threading

- WebGL has **no threads and no `Thread.Sleep`**; blocking waits deadlock
  the player. Everything must complete via continuations/polling.
- IL2CPP: background threads work but are expensive — prefer the async
  pipeline and the polling client shape.
- Never call into Unity's API from library code; the library is
  engine-agnostic. Consumers marshal to the main thread themselves (or use
  the polling client from [async-threading](../async-threading/SKILL.md)).

## WebGL transport reality

`System.Net.WebSockets.ClientWebSocket` does not work on WebGL. This is the
main reason the transport is an interface — see
[websocket-transport](../websocket-transport/SKILL.md). The Unity package
ships a reference browser-WebSocket implementation
(`Plugins/SignalFishWebGL/`: `SignalFishWebGLTransport` +
`SignalFishWebSocket.jslib`); custom `ITransport` implementations from the
consuming project remain an option. The C#-to-jslib entry-point contract is
pinned by `scripts/lint-webgl-plugin.ps1` in dotnet CI (it also compiles the
plugin C# and syntax-checks the jslib) because no compiler in this repo sees
both sides together.

## Authoring Emscripten jslib plugins

The compiler evaluates each library file in Node at compile time, then
prints every value on a library object through `stringifyWithFunctions`
(`src/jsifier.js`): functions survive via `.toString()` at any depth,
primitives via `JSON.stringify`, and plain objects/arrays by recursion —
so a host object like `TextEncoder` collapses to `{}`. Consequences:

- **Never put a constructed object in a value position** (`new
  TextEncoder()`, `new Date()`, ...): it reaches the player as `{}`
  while CI stays green. Create platform objects lazily at runtime
  (a `null` value plus a first-use guard is the pattern).
- Functions survive verbatim; numbers, strings, booleans, `null`, and
  plain object/array literals are JSON-safe.
- Never throw across the interop boundary: return codes, so a browser
  fault cannot unwind into IL2CPP.
- Observe-and-normalize wire facts (close codes) once, at the plugin
  boundary, so every consumer sees the same value.

`scripts/lint-webgl-plugin.ps1` flags the `new`-in-value-position class;
live in-browser behavior remains an M7.4 runbook item.

## IL2CPP / stripping

- The hand-rolled codec uses **zero reflection**, so protocol types survive
  IL2CPP stripping without `link.xml` preservation (the UPM package still
  ships a `link.xml` for safety).
- Avoid `Type.GetType(string)`, `Activator.CreateInstance` on hot paths, and
  assembly scanning entirely.

## Dependencies policy

- **One allowlisted dependency**: the library was NuGet-free until the
  owner allowed `ZstdSharp.Port` for game-data codecs (#174, 2026-12-17).
  `scripts/lint-zero-dependencies.ps1` holds the exact allowlist; adding an
  id is an owner decision. The hand-rolled UTF-8 codec and the
  channel-free `IBoundedQueue` keep everything else in-house. Every
  candidate dependency must (a) target netstandard2.1, (b) work under
  IL2CPP, and (c) have a documented escape hatch.
- Unity cannot restore NuGet packages: an allowed dependency ships as DLLs
  in the UPM package's `Plugins/Dependencies/` (laid down and hash-checked
  by `scripts/sync-unity-package.ps1`; licenses are hand-written next to
  them), each with an opt-out define for projects that already carry the
  assembly (see `docs/unity.md#bundled-zstd`).
- When adding one, note the Unity verification status in the PR description.

## Verification checklist for platform-sensitive changes

- `dotnet build` + `dotnet test` green (CI gates this).
- No new API outside netstandard2.1 (compiler enforces).
- Manual review question answered: "does this still compile into a WebGL
  player without threads, and into IL2CPP without stripping surprises?"

## When NOT to Use

- Pure protocol/wire questions with no platform angle — use
  [protocol-messages](../protocol-messages/SKILL.md).

## Related Skills

- [websocket-transport](../websocket-transport/SKILL.md) - the WebGL/ClientWebSocket split
- [json-serialization](../json-serialization/SKILL.md) - the hand-rolled, zero-dep JSON codec
- [async-threading](../async-threading/SKILL.md) - frame-loop-friendly consumption
