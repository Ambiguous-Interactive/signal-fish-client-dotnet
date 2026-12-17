# Attributions

What this repository is built on, who made it, and how it was made.

## AI-assisted development

> **AI disclosure:** This project was developed with substantial
> assistance from AI coding agents (Codex, Gemini, GLM, and others).
> Humans created the protocol concepts and core design and retained
> oversight of architecture and code review.

## Third-party .NET packages

The shipped library has **one NuGet dependency**, allowed by an owner
decision (issue #174) and enforced as an exact allowlist by
`scripts/lint-zero-dependencies.ps1`:

| Package | License | Use |
|---------|---------|-----|
| [ZstdSharp.Port](https://github.com/oleg-st/ZstdSharp) 0.9.1 | MIT (a port of [Zstandard](https://github.com/facebook/zstd), BSD) | Game-data codecs (`zstd`, `zstd_stream`) |
| [System.Runtime.CompilerServices.Unsafe](https://github.com/dotnet/maintenance-packages) 6.1.0 | MIT | Required by ZstdSharp.Port's netstandard2.1 build |

NuGet consumers get both as transitive dependencies. Everything else is
in-house: JSON is a hand-rolled UTF-8 codec and queuing is a
channel-free bounded ring.

The test and benchmark projects reference dev-time-only packages that
never ship with the library:

| Use | Package |
|-----|---------|
| Unit tests | NUnit, NUnit3TestAdapter, NUnit.Analyzers, Microsoft.NET.Test.Sdk, Microsoft.Testing.Extensions.TrxReport, coverlet.MTP, FsCheck |
| E2E tests | NUnit, NUnit3TestAdapter, NUnit.Analyzers, Microsoft.NET.Test.Sdk, Microsoft.Testing.Extensions.TrxReport |
| Fuzz tests | SharpFuzz |
| Benchmarks | BenchmarkDotNet |

## Documentation toolchain

This site is built with [MkDocs](https://www.mkdocs.org/) and the
[Material for MkDocs](https://squidfunk.github.io/mkdocs-material/)
theme. CI validates every markdown file with
[markdownlint-cli2](https://github.com/DavidAnson/markdownlint-cli2),
scans the whole repository with the
[typos](https://github.com/crate-ci/typos) spell checker, and checks
links with [lychee](https://github.com/lycheeverse/lychee)
(`.github/workflows/docs.yml`).

## Brand & font attribution

The docs site bundles fonts and artwork that carry their own licenses.

### Fonts

All fonts are bundled as latin-subset WOFF2 files under the
[SIL Open Font License 1.1](https://openfontlicense.org/):

| Font           | Used for         |
| -------------- | ---------------- |
| Space Grotesk  | Display headings |
| Hanken Grotesk | Body text        |
| JetBrains Mono | Code             |

### Logo and banner

The fish vector, banner, favicon, and the oceanic color system are shared
brand artwork from the
[Signal Fish Client SDK](https://github.com/Ambiguous-Interactive/signal-fish-client-rust)
docs, licensed MIT together with that repository. This site reuses them so
all Signal Fish clients read as one product family.

## Unity package

The Unity package (`com.ambiguous-interactive.signalfish`) ships two
third-party binaries: `Plugins/Dependencies/` bundles the two DLLs
above, unmodified from their NuGet packages, each next to its license
(`ZstdSharp.LICENSE.txt` also carries the Zstandard BSD license). The
rest is original: its `Runtime/` sources mirror `src/SignalFish.Client`
exactly (enforced by CI), the WebGL plugin in `Plugins/SignalFishWebGL/`
is authored in this repository, `link.xml` and the `PollingDriver`
sample are original, and the package ships under the repository's MIT
license.

## API parity

The client tracks the Rust SDK as its API-parity source:
[signal-fish-client-rust](https://github.com/Ambiguous-Interactive/signal-fish-client-rust).
Behavior notes that call out "Rust parity" (admission ordering,
mesh-session folding, the delivery-accountability engine) port that
client's documented semantics.

## License

The repository is licensed under the
[MIT license](https://github.com/Ambiguous-Interactive/signal-fish-client-dotnet/blob/main/LICENSE).
