# Unity

The `SignalFish.Client` library targets `netstandard2.1` and ships as a
Unity package: `com.ambiguous-interactive.signalfish`. The package lives
in this repository under
[unity/Packages/com.ambiguous-interactive.signalfish](https://github.com/Ambiguous-Interactive/signal-fish-client-dotnet/tree/main/unity/Packages/com.ambiguous-interactive.signalfish).

## Install

- **From a release tarball:** download
  `com.ambiguous-interactive.signalfish-<version>.tgz` from the
  project's GitHub Releases and add it through Unity's package manager
  (**Add package from tarball**). Every release ships the core package
  and all adapters ([Releasing](releasing.md)).
- **From disk:** clone this repository and use
  **Add package from disk** on the package folder — the `Runtime`
  folder mirrors `src/SignalFish.Client` exactly (enforced by CI), so a
  checkout is always a working package.

Requirement: Unity 2021.2 or newer (Mono and IL2CPP).

## What ships in the package

- `Runtime/` — the library sources plus a
  `SignalFish.Client.asmdef` (no engine references: the library is
  engine-agnostic and compiles clean in every player; each file carries
  a `#nullable enable` prefix because Unity ignores the csproj).
- `link.xml` — a ready-made stripping snippet. Unity ignores `link.xml`
  inside packages, so copy it into your project's `Assets/` folder (or
  merge the `SignalFish.Client` assembly rule into an existing one) to
  keep the assembly intact under IL2CPP managed stripping. The only
  reflection is one self-assembly version-attribute read (the SDK
  version stamp); when the stamp is absent — always, in Unity — the
  built-in `0.1.0` floor applies, so stripping cannot change
  behavior.
- `Plugins/SignalFishWebGL/` — the reference browser-WebSocket
  transport for WebGL builds (see [WebGL](webgl.md)); compiled only on
  that platform.
- `Plugins/Dependencies/` — the library's NuGet dependency as
  precompiled DLLs, with their licenses (see
  [Bundled zstd](#bundled-zstd)).
- `Samples~/PollingDriver` — a minimal `MonoBehaviour` that drives the
  polling client (see below).

Engine adapters ship as **separate** packages under
[unity/Adapters](https://github.com/Ambiguous-Interactive/signal-fish-client-dotnet/tree/main/unity/Adapters)
so the SDK stays engine-free: the
[FishNet transport](adapters/fishnet.md) puts a FishNet session on a Signal Fish
room.

## Bundled zstd

The library has one NuGet dependency: `ZstdSharp.Port`, a managed port of
zstd behind the game-data codecs (see
[Delivery](delivery.md#game-data-codecs)). Unity does not restore NuGet
packages, so the package carries the DLLs in `Plugins/Dependencies/`:

| File | Source | Opt-out define |
|------|--------|----------------|
| `ZstdSharp.dll` | ZstdSharp.Port 0.9.1, `lib/netstandard2.1` | `SIGNALFISH_EXTERNAL_ZSTDSHARP` |
| `System.Runtime.CompilerServices.Unsafe.dll` | System.Runtime.CompilerServices.Unsafe 6.1.0, `lib/netstandard2.0` (assembly version 6.0.0.0) | `SIGNALFISH_EXTERNAL_SYSTEM_RUNTIME_COMPILERSERVICES_UNSAFE` |

- `ZstdSharp.dll` needs `System.Runtime.CompilerServices.Unsafe`, and
  Unity's .NET Standard 2.1 profile does not provide it, so the package
  ships that DLL too.
- `SignalFish.Client.asmdef` references both DLLs by file name
  (`overrideReferences` with `precompiledReferences`). Auto Reference is
  off for both, so your own assemblies do not compile against them.
- Each DLL's `.meta` enables it on every platform unless its opt-out
  define is set. These `.meta` files and the license files' `.meta` files
  are the only `.meta` files in the package; Unity generates the rest.
- The DLLs are the NuGet packages' bytes. CI and the pre-commit hook run
  `scripts/sync-unity-package.ps1 -Check`, which fails when a bundled
  DLL's SHA-256 differs from the pinned package's.

### If your project already has one of these DLLs

Unity refuses two precompiled assemblies with the same file name on one
platform ("Multiple precompiled assemblies with the same name"). Many
projects already carry `System.Runtime.CompilerServices.Unsafe.dll`:
several Unity packages have bundled it (Collections releases among
them), and so do NuGet-based installs. Some also ship `ZstdSharp.dll`. To use
your copy, add the opt-out define in **Project Settings &gt; Player &gt;
Scripting Define Symbols**. The package's copy is then excluded, and the
asmdef's reference resolves to your copy by file name. Your copy must
match what the client and ZstdSharp were built against:

- `ZstdSharp.dll`: version 0.9.x. An older or newer line can change the
  API the client calls.
- `System.Runtime.CompilerServices.Unsafe.dll`: assembly version
  6.0.0.0 or newer, which ZstdSharp references. An older copy (some
  Unity packages still ship 4.x) fails Unity's Assembly Version
  Validation, or fails at run time with `MissingMethodException` when
  that validation is off. If an older copy comes from a package you
  cannot change, keep the package's copy and remove or update the other
  one.

### Platforms

ZstdSharp is managed code: no native library and no threads (the client
never asks zstd for worker threads). It uses `unsafe` code, which Mono
and IL2CPP both compile. **Unverified:** no Unity editor or player
build has run with the bundled DLLs yet (Unity is never built in CI); an
IL2CPP and a WebGL build smoke are part of the
[M7.4 drill](unity-validation.md). If a platform cannot run the codecs,
pass `WithGameDataCodecs(false)` on its client options (for example
under `#if UNITY_WEBGL`): its handshake then asks for no codecs, and the
other members send plain frames to every room it joins. The DLLs must
still be present for the build.

## The polling driver sample

Import the sample from **Package Manager &gt; Samples**, add
`SignalFishPollingDriver` to a GameObject, set the endpoint, app id, game
name, and player name, and press Play:

- `Start()` connects, authenticates, and joins (or creates) the room.
- `Update()` is the whole loop: `Poll()` once per frame, then a
  `foreach` over `DrainEvents()` to handle each polled event. Unity
  calls `Update` on the main thread and the polling client is
  deliberately single-threaded, so every handler is already
  main-thread — no marshaling.
- `SendHello()` shows the outbound shape: commands are admitted on the
  calling thread, and `CommandSend.Accepted == false` means the message
  never reached the wire.

## WebGL

`WebSocketTransport` wraps `ClientWebSocket`, which **does not exist on
WebGL**. The package ships a reference browser-WebSocket transport in
`Plugins/SignalFishWebGL/` instead — `SignalFishWebGLTransport` plus its
`SignalFishWebSocket.jslib` plugin, compiled only on the WebGL platform.
Usage (including the reconnect transport factory), limits, contract
guarantees, and the CI lint are documented on the dedicated
[WebGL](webgl.md) page.

## Validation status

Unity is never built in CI (a locked project decision): all Unity
validation runs locally through the scripted MCP pipeline recorded in
the [validation runbook](unity-validation.md). The package layout,
asmdef, and sample are authored and mirror-checked here; the IL2CPP
and WebGL build smokes and the allocation pass are the runbook's
M7.4 drill, pending a licensed Unity seat.
