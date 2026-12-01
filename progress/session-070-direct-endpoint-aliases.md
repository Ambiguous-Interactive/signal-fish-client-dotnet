# Session 070 — Direct endpoint alias boundary

Date: 2026-12-01. Branch: `fix/154-direct-endpoint-aliases`. Issue: #154.

## Driver

Issue #154 tracks the .NET SDK assessment for server #1658/#1663. The server
no longer elects a Direct host whose self-declared endpoint is an unspecified,
multicast, limited-broadcast, or numeric alias address. The .NET `SessionPlan`
decoder previously accepted any non-null host string.

## Red-green evidence

`DirectEndpointInfo.TryDecode` and `SessionPlanMessage.TryDecode` now apply the
same host boundary. Removing only the two validation calls made
`DecodeRejectsEveryServerExcludedDirectHostSpelling` fail on the first alias
(`0`) with `Expected: False But was: True`. Restored source passes all three
new controls.

The matrix covers every one-to-four-component zero spelling (`0`, `00`, `000`,
`0x0`, `0X000`), IPv4/IPv6 unspecified and mapped forms, multicast and
limited-broadcast literals and aliases, scoped IPv6 literals whose interface
scope is local to the sender, and the existing valid DNS/unicast set. `RelayResetRetiresTheDirectTargetAndAUsableSuccessorAppliesExactly`
proves the server's fresh Relay reset clears the old host, endpoint, and peer
set, and that a later usable Direct generation applies its exact host,
endpoint, and peer list.

## Validation

- Focused alias controls: 3 passed on net10.0 and net8.0.
- Full `SignalFish.Client.Tests`: 1023 passed on net10.0 and net8.0.
- `scripts/lint-conventions.ps1`: all 6 lints clean.
- `dotnet tool run csharpier -- check .`: 234 files clean.
- `dotnet build SignalFish.slnx -c Release -warnaserror`: 0 warnings, 0 errors.

## Review fixes

The hosted review found scoped IPv6 literals, the maximum-length absolute DNS
boundary, and IPv4-looking absolute names. Scoped literals now fail before IP
parsing because their scope is local to the sender. The 253-character check
now runs after one trailing root dot is removed, so a valid 254-character
absolute name with a 253-byte wire name remains accepted; a 254-character name
without the root dot stays rejected. Usable IPv4 literals with a trailing root
dot remain accepted as absolute DNS names, while unusable addresses and dotted
IPv6 literals stay rejected.

No wire field, error code, valid DNS target, unicast target, or Relay fallback
behavior changed.
