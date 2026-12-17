<#
.SYNOPSIS
    Mirrors the library sources into the Unity UPM package (source distribution).

.DESCRIPTION
    M7.1 distribution decision: the UPM package ships SOURCE, not a
    precompiled assembly — the simplest IL2CPP path with no per-Unity
    build matrix. The single source of truth stays src/SignalFish.Client;
    this script mirrors every library *.cs (bin/obj excluded) into the
    package Runtime folder and removes stale copies, so the mirror cannot
    drift silently. Each mirrored file is prefixed with a `#nullable
    enable` line: Unity ignores the csproj and asmdefs have no nullable
    switch, so without the pragma every annotation would warn (CS8632)
    in the consumer project.

    Issue #174: the library has one NuGet dependency (ZstdSharp.Port,
    owner decision 2026-12-17), and Unity cannot restore NuGet packages,
    so the package bundles the dependency closure as precompiled DLLs in
    Plugins/Dependencies: for every PackageReference of the library
    csproj, and every dependency its nuspec declares for
    .NETStandard2.1 (or 2.0), the lib/netstandard2.1 (or 2.0) DLL, copied
    byte for byte from the NuGet global packages folder at the pinned
    version (the lowest version a dependency range allows, which is what
    NuGet resolves for this one-reference graph). Next to each DLL sit a
    generated .meta (a fixed GUID; Any Platform; Auto Reference off; the
    define constraint !SIGNALFISH_EXTERNAL_<ASSEMBLY> that lets a project
    which already ships the assembly drop this copy) and a hand-written
    <Assembly>.LICENSE.txt with its own generated .meta (the packages
    carry license expressions, not files). The Runtime asmdef must list
    every bundled DLL in precompiledReferences with overrideReferences
    on. When a pinned package is missing from the packages folder, the
    script restores the library project once (unless -PackagesRoot is
    given). Modes:

      (default)  Sync the mirror to match src/SignalFish.Client exactly
                 and lay down the bundled DLLs and their .meta files.
      -Check     Fail (exit 1) when the mirror or the bundle is stale (a
                 bundled DLL whose SHA-256 differs from the pinned
                 package's, a missing or orphaned file, a .meta that
                 differs, or an asmdef that does not reference a DLL);
                 CI and the pre-commit hook use this.
      -Pack      Stage the installable package (skeleton + fresh mirror)
                 and write the UPM tarball into -OutDir, ready to attach
                 to a GitHub Release. Refuses a stale bundle. The release
                 lane packs the same way for every v* tag and ships the
                 whole fleet (scripts/pack-unity-packages.ps1).

.EXAMPLE
    pwsh -NoProfile -File scripts/sync-unity-package.ps1
    pwsh -NoProfile -File scripts/sync-unity-package.ps1 -Check
    pwsh -NoProfile -File scripts/sync-unity-package.ps1 -Pack -OutDir dist

.PARAMETER PackagesRoot
    The NuGet global packages folder the bundled DLLs come from. Defaults
    to $env:NUGET_PACKAGES, else ~/.nuget/packages. When given, a missing
    package fails instead of triggering a restore (the self-tests use
    fixture folders).
#>
[CmdletBinding()]
param(
    [switch]$Check,
    [switch]$Pack,
    [string]$OutDir = 'dist',
    [string]$RepoRoot,
    [string]$PackagesRoot
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if (-not $RepoRoot) {
    $RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
}

$libraryRoot = Join-Path $RepoRoot 'src/SignalFish.Client'
$packageRoot = Join-Path $RepoRoot 'unity/Packages/com.ambiguous-interactive.signalfish'
$runtimeRoot = Join-Path $packageRoot 'Runtime'
$libraryProject = Join-Path $libraryRoot 'SignalFish.Client.csproj'
$dependencyRoot = Join-Path $packageRoot 'Plugins/Dependencies'
$runtimeAsmdef = Join-Path $runtimeRoot 'SignalFish.Client.asmdef'
$restoreAllowed = -not $PackagesRoot
if (-not $PackagesRoot) {
    $PackagesRoot = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget/packages' }
}

if (-not (Test-Path -LiteralPath (Join-Path $packageRoot 'package.json'))) {
    Write-Host "Unity package skeleton not found: $packageRoot" -ForegroundColor Red
    exit 1
}

function Get-LibrarySourceFiles {
    return @(
        Get-ChildItem -LiteralPath $libraryRoot -Recurse -File -Filter '*.cs'
        | Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' }
        | Sort-Object -Property FullName
    )
}

# Relative ('/'-separated) path -> absolute source path for everything the
# mirror must hold.
function Get-MirrorPlan {
    $plan = @{}
    foreach ($file in (Get-LibrarySourceFiles)) {
        $relative = $file.FullName.Substring($libraryRoot.Length + 1) -replace '\\', '/'
        $plan[$relative] = $file.FullName
    }
    return $plan
}

# The currently mirrored files under a Runtime root, same shape as the plan.
function Get-MirroredFiles {
    param([string]$TargetRuntimeRoot)

    $mirror = @{}
    if (Test-Path -LiteralPath $TargetRuntimeRoot) {
        foreach ($file in @(Get-ChildItem -LiteralPath $TargetRuntimeRoot -Recurse -File -Filter '*.cs')) {
            $relative = $file.FullName.Substring($TargetRuntimeRoot.Length + 1) -replace '\\', '/'
            $mirror[$relative] = $file.FullName
        }
    }
    return $mirror
}

# The exact content a mirrored file must hold: the source text, prefixed
# with the nullable pragma unless the source already enables it.
$nullablePragma = '#nullable enable'
function Get-ExpectedMirrorContent {
    param([string]$SourcePath)
    $text = [System.IO.File]::ReadAllText($SourcePath)
    if ($text.StartsWith("$nullablePragma`n") -or $text.StartsWith("$nullablePragma`r`n")) {
        return $text
    }
    return "$nullablePragma`n$text"
}

# Lays down a complete, exact mirror under the given Runtime root: copies
# every planned file (nullable pragma prefixed), removes orphans, prunes
# emptied directories.
function Copy-Mirror {
    param([string]$TargetRuntimeRoot)

    $plan = Get-MirrorPlan
    foreach ($relative in $plan.Keys) {
        $target = Join-Path $TargetRuntimeRoot ($relative -replace '/', [System.IO.Path]::DirectorySeparatorChar)
        $parent = Split-Path -Parent $target
        if (-not (Test-Path -LiteralPath $parent)) {
            New-Item -ItemType Directory -Path $parent -Force | Out-Null
        }
        [System.IO.File]::WriteAllText(
            $target,
            (Get-ExpectedMirrorContent -SourcePath $plan[$relative]),
            [System.Text.UTF8Encoding]::new($false)
        )
    }

    $mirror = Get-MirroredFiles -TargetRuntimeRoot $TargetRuntimeRoot
    foreach ($relative in @($mirror.Keys | Where-Object { -not $plan.ContainsKey($_) })) {
        Remove-Item -LiteralPath $mirror[$relative] -Force
    }
    if (Test-Path -LiteralPath $TargetRuntimeRoot) {
        $directories = @(Get-ChildItem -LiteralPath $TargetRuntimeRoot -Recurse -Directory)
        foreach ($dir in ($directories | Sort-Object { $_.FullName.Length } -Descending)) {
            if (@(Get-ChildItem -LiteralPath $dir.FullName -Force).Count -eq 0) {
                Remove-Item -LiteralPath $dir.FullName -Force
            }
        }
    }
}

function Find-Drift {
    $plan = Get-MirrorPlan
    $mirror = Get-MirroredFiles -TargetRuntimeRoot $runtimeRoot
    $drift = New-Object 'System.Collections.Generic.List[string]'
    foreach ($relative in $plan.Keys) {
        if (-not $mirror.ContainsKey($relative)) {
            $drift.Add("missing: $relative") | Out-Null
        }
        else {
            $expected = Get-ExpectedMirrorContent -SourcePath $plan[$relative]
            $actual = [System.IO.File]::ReadAllText($mirror[$relative])
            if ($expected -cne $actual) {
                $drift.Add("stale: $relative") | Out-Null
            }
        }
    }
    foreach ($relative in $mirror.Keys) {
        if (-not $plan.ContainsKey($relative)) {
            $drift.Add("orphan: $relative") | Out-Null
        }
    }
    # Wrap so an empty drift list survives the return-value unroll (an
    # unwrapped empty list arrives as $null, and $null.Count violates
    # StrictMode).
    return ,@($drift)
}

# ---------------------------------------------------------------------------
# Bundled dependency DLLs (issue #174)
# ---------------------------------------------------------------------------

# The library csproj's PackageReferences, as id/version pairs (none when the
# project file is absent, as in the self-test fixtures).
function Get-LibraryPackageReferences {
    $references = @()
    if (-not (Test-Path -LiteralPath $libraryProject)) {
        return $references
    }
    [xml]$project = Get-Content -LiteralPath $libraryProject -Raw
    foreach ($node in @($project.SelectNodes('//PackageReference'))) {
        $id = $node.GetAttribute('Include')
        $version = $node.GetAttribute('Version')
        if (-not $id -or -not $version) {
            throw "sync: the library csproj has a PackageReference without Include and Version."
        }
        $references += [pscustomobject]@{ Id = $id; Version = $version }
    }
    return $references
}

# The lowest version a NuGet version range allows ("6.1.0", "[6.1.0, )",
# "[6.1.0]"): what NuGet resolves when nothing else raises it.
function Get-RangeFloor {
    param([string]$Range)
    $floor = ($Range.Trim().TrimStart('[', '(') -split ',')[0].Trim().TrimEnd(']', ')')
    if (-not $floor) {
        throw "sync: a dependency range without a lower bound: '$Range'."
    }
    return $floor
}

$script:restored = $false
function Get-PackageFolder {
    param([string]$Id, [string]$Version)
    $folder = Join-Path (Join-Path $PackagesRoot $Id.ToLowerInvariant()) $Version.ToLowerInvariant()
    if (-not (Test-Path -LiteralPath $folder) -and $restoreAllowed -and -not $script:restored) {
        $script:restored = $true
        Write-Host "sync: $Id $Version is not in $PackagesRoot; restoring the library project..."
        & dotnet restore $libraryProject --verbosity quiet | Out-Host
    }
    if (-not (Test-Path -LiteralPath $folder)) {
        throw "sync: $Id $Version is not in the NuGet packages folder ($PackagesRoot). Run: dotnet restore src/SignalFish.Client"
    }
    return $folder
}

# The dependency group a netstandard2.1 consumer gets: .NETStandard2.1,
# else .NETStandard2.0, else the ungrouped list.
function Get-NetStandardDependencies {
    param([string]$Folder, [string]$Id)
    $nuspecPath = Join-Path $Folder ($Id.ToLowerInvariant() + '.nuspec')
    if (-not (Test-Path -LiteralPath $nuspecPath)) {
        throw "sync: $nuspecPath is missing."
    }
    [xml]$nuspec = Get-Content -LiteralPath $nuspecPath -Raw
    $dependencies = @($nuspec.GetElementsByTagName('dependencies'))
    if ($dependencies.Count -eq 0) {
        return @()
    }
    $groups = @($dependencies[0].ChildNodes | Where-Object { $_.LocalName -eq 'group' })
    $chosen = $null
    foreach ($framework in @('.NETStandard2.1', 'netstandard2.1', '.NETStandard2.0', 'netstandard2.0')) {
        $chosen = @($groups | Where-Object { $_.GetAttribute('targetFramework') -eq $framework }) | Select-Object -First 1
        if ($null -ne $chosen) {
            break
        }
    }
    $parent = if ($null -ne $chosen) { $chosen } elseif ($groups.Count -eq 0) { $dependencies[0] } else { $null }
    if ($null -eq $parent) {
        throw "sync: $Id declares no netstandard dependency group."
    }
    $result = @()
    foreach ($dependency in @($parent.ChildNodes | Where-Object { $_.LocalName -eq 'dependency' })) {
        $result += [pscustomobject]@{
            Id = $dependency.GetAttribute('id')
            Version = Get-RangeFloor -Range $dependency.GetAttribute('version')
        }
    }
    return $result
}

# Every DLL the bundle must hold, in a stable order: file name -> source.
function Get-BundlePlan {
    $plan = [ordered]@{}
    $queue = New-Object 'System.Collections.Generic.Queue[object]'
    foreach ($reference in (Get-LibraryPackageReferences)) {
        $queue.Enqueue($reference)
    }
    $seen = @{}
    while ($queue.Count -gt 0) {
        $package = $queue.Dequeue()
        $key = $package.Id.ToLowerInvariant()
        if ($seen.ContainsKey($key)) {
            continue
        }
        $seen[$key] = $true
        $folder = Get-PackageFolder -Id $package.Id -Version $package.Version
        $lib = $null
        foreach ($framework in @('netstandard2.1', 'netstandard2.0')) {
            $candidate = Join-Path $folder "lib/$framework"
            if (Test-Path -LiteralPath $candidate) {
                $lib = $candidate
                break
            }
        }
        if ($null -eq $lib) {
            throw "sync: $($package.Id) $($package.Version) has no netstandard2.1 or netstandard2.0 build."
        }
        foreach ($dll in @(Get-ChildItem -LiteralPath $lib -File -Filter '*.dll' | Sort-Object -Property Name)) {
            $plan[$dll.Name] = [pscustomobject]@{
                Source = $dll.FullName
                Package = "$($package.Id) $($package.Version)"
            }
        }
        foreach ($dependency in (Get-NetStandardDependencies -Folder $folder -Id $package.Id)) {
            $queue.Enqueue($dependency)
        }
    }
    return $plan
}

# A fixed GUID per bundled file, so every checkout and every tarball agree.
function Get-BundleGuid {
    param([string]$FileName)
    $md5 = [System.Security.Cryptography.MD5]::Create()
    try {
        $bytes = $md5.ComputeHash([System.Text.Encoding]::UTF8.GetBytes("com.ambiguous-interactive.signalfish/Plugins/Dependencies/$FileName"))
    }
    finally {
        $md5.Dispose()
    }
    return -join ($bytes | ForEach-Object { $_.ToString('x2') })
}

# The define that drops a bundled DLL: SIGNALFISH_EXTERNAL_ plus the
# assembly name, upper-cased, dots as underscores.
function Get-ExternalDefine {
    param([string]$DllName)
    $assembly = [System.IO.Path]::GetFileNameWithoutExtension($DllName)
    return 'SIGNALFISH_EXTERNAL_' + ($assembly.ToUpperInvariant() -replace '[^A-Z0-9]', '_')
}

function Get-PluginMeta {
    param([string]$DllName)
    $define = Get-ExternalDefine -DllName $DllName
    return @(
        'fileFormatVersion: 2',
        "guid: $(Get-BundleGuid -FileName $DllName)",
        'PluginImporter:',
        '  externalObjects: {}',
        '  serializedVersion: 2',
        '  iconMap: {}',
        '  executionOrder: {}',
        '  defineConstraints:',
        "  - '!$define'",
        '  isPreloaded: 0',
        '  isOverridable: 0',
        '  isExplicitlyReferenced: 1',
        '  validateReferences: 1',
        '  platformData:',
        '  - first:',
        '      Any:',
        '    second:',
        '      enabled: 1',
        '      settings: {}',
        '  - first:',
        '      Editor: Editor',
        '    second:',
        '      enabled: 0',
        '      settings:',
        '        DefaultValueInitialized: true',
        '  userData:',
        '  assetBundleName:',
        '  assetBundleVariant:',
        ''
    ) -join "`n"
}

function Get-TextMeta {
    param([string]$FileName)
    return @(
        'fileFormatVersion: 2',
        "guid: $(Get-BundleGuid -FileName $FileName)",
        'TextScriptImporter:',
        '  externalObjects: {}',
        '  userData:',
        '  assetBundleName:',
        '  assetBundleVariant:',
        ''
    ) -join "`n"
}

function Get-LicenseName {
    param([string]$DllName)
    return [System.IO.Path]::GetFileNameWithoutExtension($DllName) + '.LICENSE.txt'
}

function Get-FileSha256 {
    param([string]$Path)
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}

# Generated bundle files (DLL bytes and .meta text) -> expected content
# source; license files are hand-written and only checked for presence.
function Find-BundleDrift {
    param($Plan)
    $drift = New-Object 'System.Collections.Generic.List[string]'
    $expected = @{}
    foreach ($name in $Plan.Keys) {
        $license = Get-LicenseName -DllName $name
        $expected[$name] = $true
        $expected["$name.meta"] = $true
        $expected[$license] = $true
        $expected["$license.meta"] = $true

        $target = Join-Path $dependencyRoot $name
        if (-not (Test-Path -LiteralPath $target)) {
            $drift.Add("missing: Plugins/Dependencies/$name ($($Plan[$name].Package))") | Out-Null
        }
        elseif ((Get-FileSha256 -Path $target) -ne (Get-FileSha256 -Path $Plan[$name].Source)) {
            $drift.Add("stale: Plugins/Dependencies/$name differs from $($Plan[$name].Package)") | Out-Null
        }
        foreach ($meta in @(
                @{ Name = "$name.meta"; Text = (Get-PluginMeta -DllName $name) },
                @{ Name = "$license.meta"; Text = (Get-TextMeta -FileName $license) })) {
            $metaPath = Join-Path $dependencyRoot $meta.Name
            if (-not (Test-Path -LiteralPath $metaPath)) {
                $drift.Add("missing: Plugins/Dependencies/$($meta.Name)") | Out-Null
            }
            elseif ([System.IO.File]::ReadAllText($metaPath) -cne $meta.Text) {
                $drift.Add("stale: Plugins/Dependencies/$($meta.Name)") | Out-Null
            }
        }
        $licensePath = Join-Path $dependencyRoot $license
        if (-not (Test-Path -LiteralPath $licensePath) -or (Get-Item -LiteralPath $licensePath).Length -eq 0) {
            $drift.Add("missing license (hand-written): Plugins/Dependencies/$license") | Out-Null
        }
    }
    if (Test-Path -LiteralPath $dependencyRoot) {
        foreach ($file in @(Get-ChildItem -LiteralPath $dependencyRoot -File -Force)) {
            if (-not $expected.ContainsKey($file.Name)) {
                $drift.Add("orphan: Plugins/Dependencies/$($file.Name)") | Out-Null
            }
        }
    }
    if ($Plan.Count -gt 0) {
        $asmdef = if (Test-Path -LiteralPath $runtimeAsmdef) { Get-Content -LiteralPath $runtimeAsmdef -Raw | ConvertFrom-Json } else { $null }
        $override = $null -ne $asmdef -and $null -ne $asmdef.PSObject.Properties['overrideReferences'] -and [bool]$asmdef.overrideReferences
        $precompiled = @()
        if ($null -ne $asmdef -and $null -ne $asmdef.PSObject.Properties['precompiledReferences']) {
            $precompiled = @($asmdef.precompiledReferences | ForEach-Object { [string]$_ })
        }
        if (-not $override) {
            $drift.Add('asmdef: Runtime/SignalFish.Client.asmdef needs "overrideReferences": true for the bundled DLLs (hand-written; edit it)') | Out-Null
        }
        foreach ($name in $Plan.Keys) {
            if ($precompiled -cnotcontains $name) {
                $drift.Add("asmdef: Runtime/SignalFish.Client.asmdef precompiledReferences lacks $name (hand-written; edit it)") | Out-Null
            }
        }
    }
    return ,@($drift)
}

# Lays down the generated bundle files and removes orphans. Hand-written
# licenses and the asmdef are never written here.
function Copy-Bundle {
    param($Plan)
    if ($Plan.Count -gt 0 -and -not (Test-Path -LiteralPath $dependencyRoot)) {
        New-Item -ItemType Directory -Path $dependencyRoot -Force | Out-Null
    }
    $keep = @{}
    foreach ($name in $Plan.Keys) {
        $license = Get-LicenseName -DllName $name
        $keep[$name] = $true
        $keep["$name.meta"] = $true
        $keep[$license] = $true
        $keep["$license.meta"] = $true
        # Bytes, not Copy-Item: the NuGet cache marks DLLs executable,
        # and the bundle must not carry that mode into git.
        $target = Join-Path $dependencyRoot $name
        if (-not (Test-Path -LiteralPath $target) -or (Get-FileSha256 -Path $target) -ne (Get-FileSha256 -Path $Plan[$name].Source)) {
            [System.IO.File]::WriteAllBytes($target, [System.IO.File]::ReadAllBytes($Plan[$name].Source))
        }
        $utf8 = [System.Text.UTF8Encoding]::new($false)
        [System.IO.File]::WriteAllText((Join-Path $dependencyRoot "$name.meta"), (Get-PluginMeta -DllName $name), $utf8)
        [System.IO.File]::WriteAllText((Join-Path $dependencyRoot "$license.meta"), (Get-TextMeta -FileName $license), $utf8)
    }
    if (Test-Path -LiteralPath $dependencyRoot) {
        foreach ($file in @(Get-ChildItem -LiteralPath $dependencyRoot -File -Force)) {
            if (-not $keep.ContainsKey($file.Name)) {
                Remove-Item -LiteralPath $file.FullName -Force
            }
        }
        if (@(Get-ChildItem -LiteralPath $dependencyRoot -Force).Count -eq 0) {
            Remove-Item -LiteralPath $dependencyRoot -Force
        }
    }
}

function New-PackageTarball {
    param([string]$Destination)

    $manifest = Get-Content -LiteralPath (Join-Path $packageRoot 'package.json') -Raw
    if ($manifest -notmatch '"version"\s*:\s*"([^"]+)"') {
        Write-Host 'Cannot read the package version from package.json.' -ForegroundColor Red
        exit 1
    }
    $version = $Matches[1]

    $stage = Join-Path ([System.IO.Path]::GetTempPath()) ("upmpack-" + [System.Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $stage -Force | Out-Null
    # npm pack layout: entries root at package/ (required by Unity's
    # tarball installer).
    $stagePackage = Join-Path $stage 'package'
    New-Item -ItemType Directory -Path $stagePackage -Force | Out-Null
    try {
        # Stage the package skeleton (everything but the mirror), then lay a
        # fresh mirror over a verbatim Runtime copy: the mirror overlay must
        # never carry stale sources, but hand-written Runtime files (the
        # asmdef) must reach the tarball — without them the shipped source
        # distribution does not compile as a package.
        foreach ($entry in @(Get-ChildItem -LiteralPath $packageRoot -Force)) {
            if ($entry.Name -eq 'Runtime') {
                continue
            }
            Copy-Item -LiteralPath $entry.FullName -Destination (Join-Path $stagePackage $entry.Name) -Recurse -Force
        }
        $stageRuntime = Join-Path $stagePackage 'Runtime'
        New-Item -ItemType Directory -Path $stageRuntime -Force | Out-Null
        if (Test-Path -LiteralPath $runtimeRoot) {
            foreach ($entry in @(Get-ChildItem -LiteralPath $runtimeRoot -Force)) {
                Copy-Item -LiteralPath $entry.FullName -Destination (Join-Path $stageRuntime $entry.Name) -Recurse -Force
            }
        }
        Copy-Mirror -TargetRuntimeRoot $stageRuntime

        # Pin the shipped asmdef graph: Unity resolves references by name,
        # so every referenced asmdef must ship inside the package.
        $asmdefs = @(Get-ChildItem -LiteralPath $stage -Recurse -File -Filter '*.asmdef')
        $available = @{}
        foreach ($definition in $asmdefs) {
            $manifest = Get-Content -LiteralPath $definition.FullName -Raw | ConvertFrom-Json
            $nameProperty = $manifest.PSObject.Properties['name']
            if ($null -ne $nameProperty -and [string]$nameProperty.Value) {
                $available[[string]$nameProperty.Value] = $true
            }
        }
        foreach ($definition in $asmdefs) {
            $manifest = Get-Content -LiteralPath $definition.FullName -Raw | ConvertFrom-Json
            $nameProperty = $manifest.PSObject.Properties['name']
            $displayName = if ($null -ne $nameProperty) { [string]$nameProperty.Value } else { '' }
            $referencesProperty = $manifest.PSObject.Properties['references']
            $referenceNames = @()
            if ($null -ne $referencesProperty) {
                $referenceNames = @($referencesProperty.Value)
            }
            foreach ($reference in $referenceNames) {
                $referenceName = [string]$reference
                if ($referenceName -eq '') {
                    continue
                }
                if (-not $available.ContainsKey($referenceName)) {
                    Write-Host "pack: shipped asmdef '$displayName' references '$referenceName', which does not ship in the package." -ForegroundColor Red
                    exit 1
                }
            }
        }

        if (-not (Test-Path -LiteralPath $Destination)) {
            New-Item -ItemType Directory -Path $Destination -Force | Out-Null
        }
        # UPM's tarball picker only recognizes the .tgz extension.
        $tarball = Join-Path $Destination "com.ambiguous-interactive.signalfish-$version.tgz"
        if (Test-Path -LiteralPath $tarball) {
            Remove-Item -LiteralPath $tarball -Force
        }
        tar -czf $tarball -C $stage package
        if ($LASTEXITCODE -ne 0) {
            Write-Host "tar failed with exit code $LASTEXITCODE." -ForegroundColor Red
            exit 1
        }
        Write-Host "pack: $tarball"
    }
    finally {
        Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
    }
}

try {
    $bundlePlan = Get-BundlePlan
}
catch {
    Write-Host $_.Exception.Message -ForegroundColor Red
    exit 1
}

if ($Pack) {
    if ($Check) {
        Write-Host '-Check and -Pack are mutually exclusive.' -ForegroundColor Red
        exit 1
    }
    $bundleDrift = Find-BundleDrift -Plan $bundlePlan
    if ($bundleDrift.Count -gt 0) {
        Write-Host 'pack: the bundled dependency DLLs are stale:' -ForegroundColor Red
        foreach ($entry in $bundleDrift) {
            Write-Host "    $entry" -ForegroundColor Red
        }
        Write-Host 'Run: pwsh -NoProfile -File scripts/sync-unity-package.ps1' -ForegroundColor Red
        exit 1
    }
    New-PackageTarball -Destination $OutDir
    exit 0
}

$mirrorDrift = Find-Drift
$bundleDrift = Find-BundleDrift -Plan $bundlePlan
$drift = @($mirrorDrift) + @($bundleDrift)
if ($drift.Count -eq 0) {
    Write-Host "sync: Unity package mirror is fresh ($($bundlePlan.Count) bundled DLLs verified)."
    exit 0
}

if ($Check) {
    Write-Host 'sync: Unity package mirror is stale:' -ForegroundColor Red
    foreach ($entry in $drift) {
        Write-Host "    $entry" -ForegroundColor Red
    }
    Write-Host 'Run: pwsh -NoProfile -File scripts/sync-unity-package.ps1' -ForegroundColor Red
    exit 1
}

Copy-Mirror -TargetRuntimeRoot $runtimeRoot
Copy-Bundle -Plan $bundlePlan
$mirrorDrift = Find-Drift
$bundleDrift = Find-BundleDrift -Plan $bundlePlan
$remaining = @($mirrorDrift) + @($bundleDrift)
if ($remaining.Count -gt 0) {
    Write-Host 'Sync did not converge; refusing to continue:' -ForegroundColor Red
    foreach ($entry in $remaining) {
        Write-Host "    $entry" -ForegroundColor Red
    }
    exit 1
}
Write-Host "sync: mirrored library sources into the Unity package ($($drift.Count) entries updated)."
