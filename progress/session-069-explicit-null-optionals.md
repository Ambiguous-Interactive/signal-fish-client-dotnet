# Session 069 — Explicit JSON null for the remaining optional fields

Date: 2026-12-01. Branch: `fix/134-explicit-null-optionals`. Issue: #134.

## Driver

Issue #134 kept the residual null-tolerance work from session 068. Two
decoder spots rejected explicit `null` for fields their siblings already
treated as absent. A re-serializing middlebox can emit `null` for an
`Option` plus `skip_serializing_if` field, so the client could fail a
whole roster or game-data frame.

## Red-green evidence

Four new decode tests failed on base `61ac6a9` because `TryDecode`
returned `false`:

- `PlayerInfoWithExplicitNullConnectedAtDecodesOnTheV2Path`
- `PlayerInfoWithExplicitNullConnectedAtDecodesOnTheV3Path`
- `SpectatorInfoWithExplicitNullConnectedAtTreatsItAsAbsent`
- `IncomingGameDataWithExplicitNullSeqAndEpochTreatsThemAsAbsent`

The source now checks `TryReadNull` first and keeps a presence flag so a
repeated `connected_at` key is still refused. `IncomingGameData` stores
`seq`/`epoch` as nullable values and passes them to the constructor
unchanged.

The three repeated-key controls stay red on the old source and pass on
the new source:

- `PlayerInfoWithRepeatedConnectedAtKeyRejectsDecode`
- `SpectatorInfoWithRepeatedConnectedAtKeyRejectsDecode`
- `IncomingGameDataWithRepeatedSeqKeyRejectsDecode`

## Validation

- Focused null/repeated-key selection: 7 passed.
- Full `SignalFish.Client.Tests` net10.0 Debug suite: 1015 passed.
- `scripts/lint-conventions.ps1`: all 6 lints clean.
- `dotnet tool run csharpier -- check src unity tests`: 230 files clean.

The net8.0 runtime is not installed on this host; hosted CI runs that
target. The Unity protocol mirror received the same two source changes.
