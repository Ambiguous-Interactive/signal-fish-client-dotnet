<#
.SYNOPSIS
    Enforces the dependency allowlist for the shipped client library.

.DESCRIPTION
    The client library (src/SignalFish.Client) started under a locked
    "ZERO NuGet deps" decision: Unity and other engine consumers cannot
    restore packages, so everything a package brings must be carried into
    the player by hand. The rule stays, with one owner-approved exception
    (issue #174, 2026-12-17): ZstdSharp.Port, the managed zstd port behind
    the game-data codecs. NuGet consumers get it as a transitive
    dependency; the Unity package bundles its netstandard2.1 DLL (and the
    System.Runtime.CompilerServices.Unsafe DLL it needs) in Plugins, and
    scripts/sync-unity-package.ps1 -Check verifies the bundle against the
    pinned version.

    This linter fails when any project under src/ declares a
    PackageReference whose id is not on the exact allowlist below
    (ordinal, case-sensitive id match), or an allowed reference without a
    Version. PrivateAssets="all" build-time tools (MinVer, in
    Directory.Build.targets) never reach consumers and live outside src/.
    Test-only tooling dependencies (tests/) are out of scope. Adding an
    id to the allowlist is an owner decision: every entry must ship in the
    Unity package too.

.PARAMETER RepoRoot
    Repository root. Defaults to the parent of the scripts directory.

.PARAMETER Paths
    Optional repo-relative (or absolute) csproj paths to check. When
    omitted, every *.csproj under src/ is checked. The pre-commit hook
    passes only staged paths.

.EXAMPLE
    pwsh -NoProfile -File scripts/lint-zero-dependencies.ps1 -VerboseOutput
#>
[CmdletBinding()]
param(
    [string]$RepoRoot,
    [string[]]$Paths,
    [switch]$VerboseOutput
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if (-not $RepoRoot) {
    $RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
}

# The exact allowlist (package id, ordinal match). Owner decision, issue
# #174: the game-data codecs need zstd, and a managed port keeps the
# library free of native binaries.
$allowedPackages = [string[]]@('ZstdSharp.Port')

function Resolve-TargetPath {
    param([string]$Path)
    if ([System.IO.Path]::IsPathRooted($Path)) { return $Path }
    return Join-Path $RepoRoot ($Path -replace '/', [System.IO.Path]::DirectorySeparatorChar)
}

if ($Paths -and @($Paths).Count -gt 0) {
    # Only projects under src/ are in scope (the pre-commit hook passes
    # staged paths; test projects legitimately declare packages).
    $srcPrefix = [System.IO.Path]::GetFullPath((Join-Path $RepoRoot 'src'))
    $targets = [string[]]@($Paths | ForEach-Object { Resolve-TargetPath -Path $_ } |
        Where-Object { $_ -like '*.csproj' -and $_.StartsWith($srcPrefix, [System.StringComparison]::OrdinalIgnoreCase) })
}
else {
    $srcDir = Join-Path $RepoRoot 'src'
    $targets = [string[]]@(Get-ChildItem -LiteralPath $srcDir -Recurse -File -Filter '*.csproj' |
        ForEach-Object { $_.FullName })
}
[System.Array]::Sort($targets, [System.StringComparer]::Ordinal)

if ($targets.Count -eq 0) {
    if ($Paths -and @($Paths).Count -gt 0) {
        # Staged paths contained no in-scope projects: nothing to enforce.
        if ($VerboseOutput) {
            Write-Host 'lint-zero-dependencies passed: no in-scope (src/) projects among the given paths.'
        }
        exit 0
    }
    Write-Host 'lint-zero-dependencies FAILED: no src/*.csproj found - nothing to enforce.'
    exit 1
}

$violations = New-Object 'System.Collections.Generic.List[string]'
$checkedCount = 0

foreach ($target in $targets) {
    if (-not (Test-Path -LiteralPath $target)) {
        $violations.Add("path not found: $target")
        continue
    }

    $relative = [System.IO.Path]::GetFullPath($target).Substring(
        [System.IO.Path]::GetFullPath($RepoRoot).TrimEnd('\', '/').Length + 1)
    $relative = $relative -replace '\\', '/'
    $checkedCount++

    [xml]$project = [System.IO.File]::ReadAllText($target)
    # Any element named PackageReference anywhere in the project file,
    # including inside conditions and ItemDefinitionGroups.
    $packageRefs = @($project.SelectNodes('//*[local-name() = "PackageReference"]'))
    $allowedCount = 0
    foreach ($ref in $packageRefs) {
        $include = $ref.GetAttribute('Include')
        $version = $ref.GetAttribute('Version')
        if ($allowedPackages -cnotcontains $include) {
            $violations.Add("$relative : PackageReference '$include' $version - the client library allows only $($allowedPackages -join ', ') (locked decision; every dependency must also ship in the Unity package).")
            continue
        }
        if ([string]::IsNullOrWhiteSpace($version)) {
            $violations.Add("$relative : PackageReference '$include' has no Version - the allowed dependency must be pinned (the Unity bundle is checked against it).")
            continue
        }
        $allowedCount++
    }

    if ($VerboseOutput -and $packageRefs.Count -eq $allowedCount) {
        Write-Host "ok $relative ($allowedCount allowed package reference(s))"
    }
}

if ($violations.Count -gt 0) {
    foreach ($violation in $violations) {
        Write-Host "lint-zero-dependencies: $violation"
    }
    Write-Host "lint-zero-dependencies FAILED: checked $checkedCount project(s), $($violations.Count) violation(s)."
    exit 1
}
if ($VerboseOutput) {
    Write-Host "lint-zero-dependencies passed: checked $checkedCount project(s), only allowlisted package references."
}
exit 0
