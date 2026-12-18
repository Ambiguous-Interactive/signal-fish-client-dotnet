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

    internal enum Marked
    {
        [Obsolete("Sentinel.")]
        [Marker(new int[] { 1, 2 })]
        None = 0,

        [Marker(new[] { 3 })]
        Valid = 1,
    }

    internal enum @Escaped : global::System.Byte
    {
        [global::System.Obsolete("Sentinel.")]
        @None = 0,
        Valid = 1,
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

    # 6. Every 0 member is checked, the name is case-sensitive, escaped
    #    identifiers are read, and an unknown value fails closed.
    $second = (Join-Path $repo 'src/second.cs') -replace '\\', '/'
    Write-TestFile -Path $second -Content 'namespace X { public enum Mode { [System.Obsolete("S.")] None = 0, Off = 0, On = 1 } }'
    $run = Invoke-Pwsh -ScriptPath $linter -Arguments @('-RepoRoot', $repo, '-Paths', 'src/second.cs')
    Assert-True ($run.ExitCode -ne 0) 'a second 0 member after the sentinel fails'
    Assert-OutputContains -Run $run -Pattern '0 value is Off' 'the second 0 member is named'

    $braced = (Join-Path $repo 'src/nested.cs') -replace '\\', '/'
    Write-TestFile -Path $braced -Content 'namespace X { public enum Mode { [Marker(new int[] { 1 })] On = 1, Off = 0 } }'
    $run = Invoke-Pwsh -ScriptPath $linter -Arguments @('-RepoRoot', $repo, '-Paths', 'src/nested.cs')
    Assert-True ($run.ExitCode -ne 0) 'a brace in an attribute does not end the enum body'
    Assert-OutputContains -Run $run -Pattern '0 value is Off' 'the member after the brace is read'

    $lower = (Join-Path $repo 'src/lower.cs') -replace '\\', '/'
    Write-TestFile -Path $lower -Content 'namespace X { public enum Mode { [System.Obsolete("S.")] none = 0, On = 1 } }'
    $run = Invoke-Pwsh -ScriptPath $linter -Arguments @('-RepoRoot', $repo, '-Paths', 'src/lower.cs')
    Assert-True ($run.ExitCode -ne 0) 'a lower-case none sentinel fails'

    $escaped = (Join-Path $repo 'src/escaped.cs') -replace '\\', '/'
    Write-TestFile -Path $escaped -Content 'namespace X { public enum @Mode { @Off = 0, On = 1 } }'
    $run = Invoke-Pwsh -ScriptPath $linter -Arguments @('-RepoRoot', $repo, '-Paths', 'src/escaped.cs')
    Assert-True ($run.ExitCode -ne 0) 'an escaped enum name is checked'
    Assert-OutputContains -Run $run -Pattern '0 value is Off' 'an escaped member name is read'

    $unknown = (Join-Path $repo 'src/unknown.cs') -replace '\\', '/'
    Write-TestFile -Path $unknown -Content @'
namespace X
{
    internal static class K { internal const int Zero = 0; }
    public enum Named { None = K.Zero, On = 1 }
    public enum Shifted { None = 1, On = 1 << 1 }
    public enum Hidden { [System.Obsolete("S.")] None = 0, Zero = 1 - 1, On = 1 }
}
'@
    $run = Invoke-Pwsh -ScriptPath $linter -Arguments @('-RepoRoot', $repo, '-Paths', 'src/unknown.cs')
    Assert-True ($run.ExitCode -ne 0) 'an initializer the lint cannot read fails closed'
    Assert-OutputContains -Run $run -Pattern 'enum Named: the lint cannot read the value of None' 'a constant sentinel is reported'
    Assert-OutputContains -Run $run -Pattern 'enum Shifted: the lint cannot read the value of On' 'an expression is reported'
    Assert-OutputContains -Run $run -Pattern 'enum Hidden: the lint cannot read the value of Zero' 'an expression after a valid sentinel is reported'

    # 7. Enum-like text in comments and strings is not an enum.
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
        internal const string Leading = @"""enum Lead { E }""";
        internal const string Raw = """
            enum Raw { F }
            """;
        internal const string Long = """"enum "Long" { G } with """ inside"""";
    }
}
'@
    $run = Invoke-Pwsh -ScriptPath $linter -Arguments @('-RepoRoot', $repo, '-Paths', 'src/text.cs')
    Assert-Equal 0 $run.ExitCode 'enum text in comments and strings is ignored'

    # 8. tests/ and unity/ are in scope.
    $testFile = (Join-Path $repo 'tests/t.cs') -replace '\\', '/'
    Write-TestFile -Path $testFile -Content 'namespace X { internal sealed class T { private enum Bucket { First, Second } } }'
    $run = Invoke-Pwsh -ScriptPath $linter -Arguments @('-RepoRoot', $repo, '-Paths', 'tests/t.cs')
    Assert-True ($run.ExitCode -ne 0) 'tests/ files are in scope'
    $unityFile = (Join-Path $repo 'unity/Adapters/A/Runtime/a.cs') -replace '\\', '/'
    Write-TestFile -Path $unityFile -Content 'namespace X { internal sealed class A { private enum State : byte { Stopped = 0, Started = 1 } } }'
    $run = Invoke-Pwsh -ScriptPath $linter -Arguments @('-RepoRoot', $repo, '-Paths', 'unity/Adapters/A/Runtime/a.cs')
    Assert-True ($run.ExitCode -ne 0) 'unity/ files are in scope'

    # 9. The full sweep (no -Paths) finds every seeded violation.
    $run = Invoke-Pwsh -ScriptPath $linter -Arguments @('-RepoRoot', $repo)
    Assert-True ($run.ExitCode -ne 0) 'default sweep finds violations'
    Assert-OutputContains -Run $run -Pattern '13 violation' 'violation count reported'

    # 10. A repo under a folder named Temp (Windows %TEMP%) is still
    #     scanned; only Temp folders inside the repo are skipped.
    $nested = Join-Path $repo 'Temp/inner'
    Write-TestFile -Path ((Join-Path $nested 'src/bad.cs') -replace '\\', '/') -Content 'namespace X { enum Step { Start } }'
    Write-TestFile -Path ((Join-Path $nested 'unity/Temp/cache.cs') -replace '\\', '/') -Content 'namespace X { enum Cached { Start } }'
    $run = Invoke-Pwsh -ScriptPath $linter -Arguments @('-RepoRoot', $nested)
    Assert-True ($run.ExitCode -ne 0) 'a repo under a Temp folder is scanned'
    Assert-OutputContains -Run $run -Pattern '1 violation' 'Temp folders inside the repo are skipped'
}
finally {
    Remove-TestRepo -Path $repo
}

Get-ScriptExitSummary
