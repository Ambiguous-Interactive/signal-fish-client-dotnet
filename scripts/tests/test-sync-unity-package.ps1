<#
.SYNOPSIS
    Self-tests for scripts/sync-unity-package.ps1 (UPM source mirror).
#>
. (Join-Path $PSScriptRoot 'test-common.ps1')

$sync = Join-Path (Split-Path -Parent $PSScriptRoot) 'sync-unity-package.ps1'
$repo = New-TestRepo
try {
    Write-Host 'test-sync-unity-package'

    $libraryRoot = Join-Path $repo 'src/SignalFish.Client'
    $packageRoot = Join-Path $repo 'unity/Packages/com.ambiguous-interactive.signalfish'
    $runtimeRoot = Join-Path $packageRoot 'Runtime'

    # Fixture: two real sources, bin/obj noise, and a stale mirror entry.
    Write-TestFile -Path (Join-Path $libraryRoot 'Core/A.cs') -Content @(
        'namespace SignalFish.Client',
        '{',
        '    public static class A { }',
        '}'
    )
    Write-TestFile -Path (Join-Path $libraryRoot 'Sub/B.cs') -Content @(
        'namespace SignalFish.Client',
        '{',
        '    public static class B { }',
        '}'
    )
    Write-TestFile -Path (Join-Path $libraryRoot 'obj/X.cs') -Content 'generated'
    Write-TestFile -Path (Join-Path $libraryRoot 'bin/Y.cs') -Content 'generated'
    Write-TestFile -Path (Join-Path $packageRoot 'package.json') -Content @(
        '{',
        '    "name": "com.ambiguous-interactive.signalfish",',
        '    "version": "0.1.0"',
        '}'
    )
    Write-TestFile -Path (Join-Path $packageRoot 'link.xml') -Content '<linker />'
    Write-TestFile -Path (Join-Path $packageRoot 'Samples~/PollingDriver/README.md') -Content '# sample'
    Write-TestFile -Path (Join-Path $runtimeRoot 'SignalFish.Client.asmdef') -Content @('{"name": "Test.Runtime"}')
    Write-TestFile -Path (Join-Path $packageRoot 'Plugins/WebGL/Test.Plugin.asmdef') -Content @('{"name": "Test.Plugin", "references": ["Test.Runtime"]}')
    Write-TestFile -Path (Join-Path $runtimeRoot 'Stale.cs') -Content 'stale'
    Write-TestFile -Path (Join-Path $runtimeRoot 'Old/Z.cs') -Content 'stale'

    # 1. Sync lays down an exact mirror: sources in, noise and orphans out.
    $run = Invoke-Pwsh -ScriptPath $sync -Arguments @('-RepoRoot', $repo)
    Assert-Equal 0 $run.ExitCode 'sync succeeds'
    $mirroredA = Join-Path $runtimeRoot 'Core/A.cs'
    Assert-True (Test-Path -LiteralPath $mirroredA) 'sync copies nested sources'
    Assert-True (Test-Path -LiteralPath (Join-Path $runtimeRoot 'Sub/B.cs')) 'sync copies subfolder sources'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $runtimeRoot 'obj/X.cs'))) 'sync excludes obj/'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $runtimeRoot 'bin/Y.cs'))) 'sync excludes bin/'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $runtimeRoot 'Stale.cs'))) 'sync removes orphaned mirror files'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $runtimeRoot 'Old'))) 'sync prunes emptied directories'
    Assert-True (Test-Path -LiteralPath (Join-Path $runtimeRoot 'SignalFish.Client.asmdef')) 'sync leaves the asmdef alone'

    # 1b. Every mirrored file carries the nullable pragma (Unity ignores
    # the csproj), and -Check accepts exactly that shape.
    $mirroredText = [System.IO.File]::ReadAllText($mirroredA)
    Assert-True $mirroredText.StartsWith("#nullable enable`n") 'mirror carries the nullable pragma prefix'
    $run = Invoke-Pwsh -ScriptPath $sync -Arguments @('-RepoRoot', $repo, '-Check')
    Assert-Equal 0 $run.ExitCode 'fresh mirror (pragma included) passes -Check'

    # 1c. A source that already enables nullable is mirrored verbatim.
    $selfEnabling = Join-Path $libraryRoot 'Core/Self.cs'
    Write-TestFile -Path $selfEnabling -Content @('#nullable enable', 'namespace X;')
    $run = Invoke-Pwsh -ScriptPath $sync -Arguments @('-RepoRoot', $repo)
    Assert-Equal 0 $run.ExitCode 'sync succeeds with a self-enabling source'
    $selfText = [System.IO.File]::ReadAllText((Join-Path $runtimeRoot 'Core/Self.cs'))
    Assert-Equal 1 (@($selfText -split "#nullable enable").Count - 1) 'self-enabling source is not double-prefixed'
    Remove-Item -LiteralPath $selfEnabling -Force
    $run = Invoke-Pwsh -ScriptPath $sync -Arguments @('-RepoRoot', $repo)
    Assert-Equal 0 $run.ExitCode 'sync cleans up the temporary source'

    # 2. An edited source makes -Check fail with the remedy.
    Write-TestFile -Path (Join-Path $libraryRoot 'Core/A.cs') -Content @(
        'namespace SignalFish.Client',
        '{',
        '    public static class A { public const int V = 2; }',
        '}'
    )
    $run = Invoke-Pwsh -ScriptPath $sync -Arguments @('-RepoRoot', $repo, '-Check')
    Assert-True ($run.ExitCode -ne 0) 'stale mirror fails -Check'
    Assert-OutputContains -Run $run -Pattern 'stale: Core/A\.cs' 'stale entry is named'
    Assert-OutputContains -Run $run -Pattern 'sync-unity-package\.ps1' 'the remedy command is printed'

    # 4. A deleted source is treated as an orphan by sync.
    Remove-Item -LiteralPath (Join-Path $libraryRoot 'Sub/B.cs') -Force
    $run = Invoke-Pwsh -ScriptPath $sync -Arguments @('-RepoRoot', $repo)
    Assert-Equal 0 $run.ExitCode 'sync after source deletion succeeds'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $runtimeRoot 'Sub/B.cs'))) 'sync removes the deleted source from the mirror'

    # 5. Pack stages skeleton plus fresh mirror into a tarball.
    $dist = Join-Path $repo 'dist'
    $run = Invoke-Pwsh -ScriptPath $sync -Arguments @('-RepoRoot', $repo, '-Pack', '-OutDir', $dist)
    Assert-Equal 0 $run.ExitCode 'pack succeeds'
    $tarball = Join-Path $dist 'com.ambiguous-interactive.signalfish-0.1.0.tgz'
    Assert-True (Test-Path -LiteralPath $tarball) 'tarball is named after the package and version (.tgz for UPM)'
    $listing = (tar -tzf $tarball) -join "`n"
    Assert-True ($listing -match '(?m)^package/package\.json$') 'tarball roots package.json at package/ (npm pack layout)'
    Assert-True ($listing -notmatch '(?m)^\./') 'tarball has no ./ entries'
    Assert-True ($listing -match 'package/link\.xml') 'tarball contains link.xml'
    Assert-True ($listing -match 'package/Runtime/Core/A\.cs') 'tarball contains the fresh mirror'
    Assert-True ($listing -notmatch 'Sub/B\.cs') 'tarball never resurrects removed sources'
    Assert-True ($listing -match 'package/Samples~/PollingDriver/README\.md') 'tarball contains the samples'
    Assert-True ($listing -match 'package/Runtime/SignalFish\.Client\.asmdef') 'tarball ships the hand-written Runtime asmdef'
    Assert-True ($listing -match 'package/Plugins/WebGL/Test\.Plugin\.asmdef') 'tarball ships plugin asmdefs'

    # 6. A dangling asmdef reference fails the pack: the tarball would not
    #    compile as a package (Unity resolves asmdef references by name).
    Write-TestFile -Path (Join-Path $packageRoot 'Plugins/WebGL/Test.Plugin.asmdef') -Content @('{"name": "Test.Plugin", "references": ["Missing.Assembly"]}')
    $run = Invoke-Pwsh -ScriptPath $sync -Arguments @('-RepoRoot', $repo, '-Pack', '-OutDir', $dist)
    Assert-Equal 1 $run.ExitCode 'pack fails on a dangling asmdef reference'
    Write-TestFile -Path (Join-Path $packageRoot 'Plugins/WebGL/Test.Plugin.asmdef') -Content @('{"name": "Test.Plugin", "references": ["Test.Runtime"]}')
    $run = Invoke-Pwsh -ScriptPath $sync -Arguments @('-RepoRoot', $repo, '-Pack', '-OutDir', $dist)
    Assert-Equal 0 $run.ExitCode 'pack recovers once the reference resolves'

    # 7. Bundled dependency DLLs (#174): a PackageReference and its
    #    netstandard dependency closure land in Plugins/Dependencies,
    #    byte for byte from the packages folder, with generated .meta
    #    files; licenses and the asmdef stay hand-written.
    $packages = Join-Path $repo 'nuget'
    $dependencyRoot = Join-Path $packageRoot 'Plugins/Dependencies'
    Write-TestFile -Path (Join-Path $libraryRoot 'SignalFish.Client.csproj') -Content @(
        '<Project Sdk="Microsoft.NET.Sdk">',
        '    <ItemGroup>',
        '        <PackageReference Include="Fake.Zip" Version="1.2.3" />',
        '    </ItemGroup>',
        '</Project>'
    )
    Write-TestFile -Path (Join-Path $packages 'fake.zip/1.2.3/fake.zip.nuspec') -Content @(
        '<?xml version="1.0" encoding="utf-8"?>',
        '<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">',
        '  <metadata>',
        '    <id>Fake.Zip</id>',
        '    <version>1.2.3</version>',
        '    <dependencies>',
        '      <group targetFramework=".NETFramework4.6.2">',
        '        <dependency id="Fake.Framework" version="9.9.9" />',
        '      </group>',
        '      <group targetFramework=".NETStandard2.1">',
        '        <dependency id="Fake.Dep" version="[4.5.6, )" />',
        '      </group>',
        '    </dependencies>',
        '  </metadata>',
        '</package>'
    )
    Write-TestFile -Path (Join-Path $packages 'fake.zip/1.2.3/lib/netstandard2.1/Fake.Zip.dll') -Content 'zip v1'
    Write-TestFile -Path (Join-Path $packages 'fake.zip/1.2.3/lib/net462/Fake.Zip.dll') -Content 'framework build'
    Write-TestFile -Path (Join-Path $packages 'fake.dep/4.5.6/fake.dep.nuspec') -Content @(
        '<?xml version="1.0" encoding="utf-8"?>',
        '<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">',
        '  <metadata><id>Fake.Dep</id><version>4.5.6</version></metadata>',
        '</package>'
    )
    Write-TestFile -Path (Join-Path $packages 'fake.dep/4.5.6/lib/netstandard2.0/Fake.Dep.dll') -Content 'dep v1'
    $withPackages = @('-RepoRoot', $repo, '-PackagesRoot', $packages)

    $run = Invoke-Pwsh -ScriptPath $sync -Arguments ($withPackages + '-Check')
    Assert-True ($run.ExitCode -ne 0) 'an unbundled dependency fails -Check'
    Assert-OutputContains -Run $run -Pattern 'missing: Plugins/Dependencies/Fake\.Zip\.dll \(Fake\.Zip 1\.2\.3\)' 'the missing DLL names its package'
    Assert-OutputContains -Run $run -Pattern 'missing: Plugins/Dependencies/Fake\.Dep\.dll \(Fake\.Dep 4\.5\.6\)' 'the netstandard dependency is bundled at its range floor'
    Assert-OutputContains -Run $run -Pattern 'overrideReferences' 'the asmdef must override references'

    Write-TestFile -Path (Join-Path $runtimeRoot 'SignalFish.Client.asmdef') -Content @(
        '{"name": "Test.Runtime", "overrideReferences": true, "precompiledReferences": ["Fake.Zip.dll", "Fake.Dep.dll"]}'
    )
    $run = Invoke-Pwsh -ScriptPath $sync -Arguments $withPackages
    Assert-True ($run.ExitCode -ne 0) 'sync cannot converge without the hand-written licenses'
    Assert-OutputContains -Run $run -Pattern 'missing license \(hand-written\): Plugins/Dependencies/Fake\.Zip\.LICENSE\.txt' 'the missing license is named'
    Write-TestFile -Path (Join-Path $dependencyRoot 'Fake.Zip.LICENSE.txt') -Content 'MIT'
    Write-TestFile -Path (Join-Path $dependencyRoot 'Fake.Dep.LICENSE.txt') -Content 'MIT'
    $run = Invoke-Pwsh -ScriptPath $sync -Arguments $withPackages
    Assert-Equal 0 $run.ExitCode 'sync bundles the closure once the licenses exist'
    Assert-Equal 'zip v1' ([System.IO.File]::ReadAllText((Join-Path $dependencyRoot 'Fake.Zip.dll')).Trim()) 'the netstandard2.1 build is bundled'
    Assert-Equal 'dep v1' ([System.IO.File]::ReadAllText((Join-Path $dependencyRoot 'Fake.Dep.dll')).Trim()) 'the dependency is bundled'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $dependencyRoot 'Fake.Framework.dll'))) 'other framework groups are ignored'
    $meta = [System.IO.File]::ReadAllText((Join-Path $dependencyRoot 'Fake.Zip.dll.meta'))
    Assert-True ($meta -match "(?m)^  - '!SIGNALFISH_EXTERNAL_FAKE_ZIP'$") 'the .meta carries the opt-out define constraint'
    Assert-True ($meta -match '(?m)^  isExplicitlyReferenced: 1$') 'the bundled DLL is not auto-referenced'
    Assert-True ($meta -match '(?m)^guid: [0-9a-f]{32}$') 'the .meta has a fixed GUID'
    Assert-True (Test-Path -LiteralPath (Join-Path $dependencyRoot 'Fake.Zip.LICENSE.txt.meta')) 'the license gets a .meta'
    $run = Invoke-Pwsh -ScriptPath $sync -Arguments ($withPackages + '-Check')
    Assert-Equal 0 $run.ExitCode 'a fresh bundle passes -Check'

    # 7b. A bundled DLL that differs from the pinned package fails -Check
    #     (SHA-256), as does an orphan; sync repairs both.
    Write-TestFile -Path (Join-Path $packages 'fake.zip/1.2.3/lib/netstandard2.1/Fake.Zip.dll') -Content 'zip v2'
    Write-TestFile -Path (Join-Path $dependencyRoot 'Old.dll') -Content 'old'
    $run = Invoke-Pwsh -ScriptPath $sync -Arguments ($withPackages + '-Check')
    Assert-True ($run.ExitCode -ne 0) 'a DLL that differs from its package fails -Check'
    Assert-OutputContains -Run $run -Pattern 'stale: Plugins/Dependencies/Fake\.Zip\.dll differs from Fake\.Zip 1\.2\.3' 'the stale DLL is named'
    Assert-OutputContains -Run $run -Pattern 'orphan: Plugins/Dependencies/Old\.dll' 'the orphan is named'
    $run = Invoke-Pwsh -ScriptPath $sync -Arguments ($withPackages + '-Pack', '-OutDir', $dist)
    Assert-Equal 1 $run.ExitCode 'pack refuses a stale bundle'
    $run = Invoke-Pwsh -ScriptPath $sync -Arguments $withPackages
    Assert-Equal 0 $run.ExitCode 'sync repairs the bundle'
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $dependencyRoot 'Old.dll'))) 'sync removes the orphan'
    $run = Invoke-Pwsh -ScriptPath $sync -Arguments ($withPackages + '-Pack', '-OutDir', $dist)
    Assert-Equal 0 $run.ExitCode 'pack accepts a fresh bundle'
    $listing = (tar -tzf $tarball) -join "`n"
    Assert-True ($listing -match 'package/Plugins/Dependencies/Fake\.Zip\.dll') 'the tarball ships the bundled DLL'
    Assert-True ($listing -match 'package/Plugins/Dependencies/Fake\.Zip\.dll\.meta') 'the tarball ships its .meta'
    Assert-True ($listing -match 'package/Plugins/Dependencies/Fake\.Dep\.LICENSE\.txt') 'the tarball ships the licenses'

    # 7c. An asmdef that drops a bundled DLL fails -Check.
    Write-TestFile -Path (Join-Path $runtimeRoot 'SignalFish.Client.asmdef') -Content @(
        '{"name": "Test.Runtime", "overrideReferences": true, "precompiledReferences": ["Fake.Zip.dll"]}'
    )
    $run = Invoke-Pwsh -ScriptPath $sync -Arguments ($withPackages + '-Check')
    Assert-True ($run.ExitCode -ne 0) 'an asmdef without a bundled DLL fails -Check'
    Assert-OutputContains -Run $run -Pattern 'precompiledReferences lacks Fake\.Dep\.dll' 'the missing reference is named'

    # 7d. A pinned package absent from the packages folder fails loudly.
    Remove-Item -LiteralPath (Join-Path $packages 'fake.dep') -Recurse -Force
    $run = Invoke-Pwsh -ScriptPath $sync -Arguments ($withPackages + '-Check')
    Assert-Equal 1 $run.ExitCode 'a missing package fails -Check'
    Assert-OutputContains -Run $run -Pattern 'Fake\.Dep 4\.5\.6 is not in the NuGet packages folder' 'the missing package is named'
}
finally {
    Remove-TestRepo -Path $repo
}

Get-ScriptExitSummary
