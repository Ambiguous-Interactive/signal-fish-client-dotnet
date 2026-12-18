<#
.SYNOPSIS
    Self-tests for scripts/lint-enum-zero.ps1 (rule 17: [Obsolete] None = 0).
#>
. (Join-Path $PSScriptRoot 'test-common.ps1')

$linter = Join-Path (Split-Path -Parent $PSScriptRoot) 'lint-enum-zero.ps1'
$repo = New-TestRepo
try {
    Write-Host 'test-lint-enum-zero'

    # 1. An [Obsolete] None = 0 sentinel passes, also with a multi-line
    #    attribute whose message holds a comma and a brace.
    $clean = (Join-Path $repo 'src/clean.cs') -replace '\\', '/'
    Write-TestFile -Path $clean -Content @'
namespace X
{
    using System;

    public enum Mode : byte
    {
        /// <summary>Sentinel.</summary>
        [Obsolete(
            "Only the default, never a mode {0}."
        )]
        None = 0,

        On = 1,
    }

    internal enum Implicit
    {
        [Obsolete("Sentinel.")]
        None,
        First,
    }
}
'@
    $run = Invoke-Pwsh -ScriptPath $linter -Arguments @('-RepoRoot', $repo, '-Paths', 'src/clean.cs')
    Assert-Equal 0 $run.ExitCode 'an [Obsolete] None = 0 sentinel passes'

    # 2. A valid 0 value fails.
    $valid = (Join-Path $repo 'src/valid.cs') -replace '\\', '/'
    Write-TestFile -Path $valid -Content 'namespace X { public enum Mode { Off = 0, On = 1 } }'
    $run = Invoke-Pwsh -ScriptPath $linter -Arguments @('-RepoRoot', $repo, '-Paths', 'src/valid.cs')
    Assert-True ($run.ExitCode -ne 0) 'a valid 0 value fails'
    Assert-OutputContains -Run $run -Pattern "0 value is Off" 'the message names the 0 member'

    # 3. An implicit first member is 0, so it must be None too.
    $implicit = (Join-Path $repo 'src/implicit.cs') -replace '\\', '/'
    Write-TestFile -Path $implicit -Content 'namespace X { internal enum Step { Start, Stop } }'
    $run = Invoke-Pwsh -ScriptPath $linter -Arguments @('-RepoRoot', $repo, '-Paths', 'src/implicit.cs')
    Assert-True ($run.ExitCode -ne 0) 'an implicit 0 member that is not None fails'
    Assert-OutputContains -Run $run -Pattern "0 value is Start" 'the implicit 0 member is named'

    # 4. None = 0 without [Obsolete] fails.
    $plain = (Join-Path $repo 'src/plain.cs') -replace '\\', '/'
    Write-TestFile -Path $plain -Content 'namespace X { public enum Mode { None = 0, On = 1 } }'
    $run = Invoke-Pwsh -ScriptPath $linter -Arguments @('-RepoRoot', $repo, '-Paths', 'src/plain.cs')
    Assert-True ($run.ExitCode -ne 0) 'a None sentinel without [Obsolete] fails'
    Assert-OutputContains -Run $run -Pattern 'not marked \[Obsolete\]' 'the message names the missing attribute'

    # 5. An enum with no 0 member fails: its default is an unnamed value.
    $missing = (Join-Path $repo 'src/missing.cs') -replace '\\', '/'
    Write-TestFile -Path $missing -Content 'namespace X { internal enum Token : byte { Json = 1, Pack = 0x2 } }'
    $run = Invoke-Pwsh -ScriptPath $linter -Arguments @('-RepoRoot', $repo, '-Paths', 'src/missing.cs')
    Assert-True ($run.ExitCode -ne 0) 'an enum with no 0 member fails'
    Assert-OutputContains -Run $run -Pattern 'has no 0 member' 'the message says no member is 0'

    # 6. Enum-like text in comments and strings is not an enum.
    $text = (Join-Path $repo 'src/text.cs') -replace '\\', '/'
    Write-TestFile -Path $text -Content @'
namespace X
{
    // enum Fake { A }
    /* enum Other { B } */
    internal static class Docs
    {
        internal const string Sample = "enum Quoted { C }";
        internal const string Verbatim = @"enum ""Q"" { D }";
    }
}
'@
    $run = Invoke-Pwsh -ScriptPath $linter -Arguments @('-RepoRoot', $repo, '-Paths', 'src/text.cs')
    Assert-Equal 0 $run.ExitCode 'enum text in comments and strings is ignored'

    # 7. tests/ and unity/ are in scope.
    $testFile = (Join-Path $repo 'tests/t.cs') -replace '\\', '/'
    Write-TestFile -Path $testFile -Content 'namespace X { internal sealed class T { private enum Bucket { First, Second } } }'
    $run = Invoke-Pwsh -ScriptPath $linter -Arguments @('-RepoRoot', $repo, '-Paths', 'tests/t.cs')
    Assert-True ($run.ExitCode -ne 0) 'tests/ files are in scope'
    $unityFile = (Join-Path $repo 'unity/Adapters/A/Runtime/a.cs') -replace '\\', '/'
    Write-TestFile -Path $unityFile -Content 'namespace X { internal sealed class A { private enum State : byte { Stopped = 0, Started = 1 } } }'
    $run = Invoke-Pwsh -ScriptPath $linter -Arguments @('-RepoRoot', $repo, '-Paths', 'unity/Adapters/A/Runtime/a.cs')
    Assert-True ($run.ExitCode -ne 0) 'unity/ files are in scope'

    # 8. The full sweep (no -Paths) finds every seeded violation.
    $run = Invoke-Pwsh -ScriptPath $linter -Arguments @('-RepoRoot', $repo)
    Assert-True ($run.ExitCode -ne 0) 'default sweep finds violations'
    Assert-OutputContains -Run $run -Pattern '6 violation' 'violation count reported'
}
finally {
    Remove-TestRepo -Path $repo
}

Get-ScriptExitSummary
