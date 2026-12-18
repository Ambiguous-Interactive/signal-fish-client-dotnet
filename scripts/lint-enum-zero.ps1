<#
.SYNOPSIS
    Enforces the enum zero rule: every enum's 0 value is a None sentinel
    marked [Obsolete].

.DESCRIPTION
    Repo rule 17 (.llm/context.md): every enum's `0` value is a non-valid
    `None` sentinel, marked `[Obsolete]`, so `default(TEnum)` can never mean
    a valid value (`default(GameDataClass)` must never mean "reliable").
    For each enum declaration, this lint finds every member whose value is 0
    (an explicit `= 0`, or the first member when it has no initializer).
    Each such member must be named `None` (case-sensitive) and carry an
    `[Obsolete]` attribute. An enum with no 0 member also fails: its
    default is an unnamed value.

    The scan is string-aware: comments and string/char literal contents are
    blanked before any brace or member is examined. A member initializer
    that is not an integer literal (an expression or another member's name)
    makes its value unknown, and an unknown value can be 0. The lint fails
    closed: it reports an enum with any unknown value, so write integer
    literals, or add an allowlist entry with the reason.

    Exceptions go in $Allowlist below as "path:EnumName", each with the
    reason in a comment. Run standalone, from CI (via lint-conventions.ps1),
    or from the pre-commit hook (which passes only staged paths).

.PARAMETER RepoRoot
    Repository root. Defaults to the parent of the scripts directory.

.PARAMETER Paths
    Optional repo-relative (or absolute) file paths to check. When omitted,
    every *.cs file under src/, tests/ and unity/ is checked.

.PARAMETER VerboseOutput
    Print per-file pass confirmations.

.EXAMPLE
    pwsh -NoProfile -File scripts/lint-enum-zero.ps1 -VerboseOutput
#>
[CmdletBinding()]
param(
    [string]$RepoRoot,
    [string[]]$Paths,
    [switch]$VerboseOutput
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Enums exempt from the rule, as "repo-relative/path.cs:EnumName". Give the
# reason for each entry in a comment on its line.
$Allowlist = @()

if (-not $RepoRoot) {
    $RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
}

function Resolve-TargetPath {
    param([string]$Path)
    if ([System.IO.Path]::IsPathRooted($Path)) { return $Path }
    return Join-Path $RepoRoot ($Path -replace '/', [System.IO.Path]::DirectorySeparatorChar)
}

# Replace comment and string/char literal contents with spaces. Newlines
# stay, so offsets and line numbers still match the source.
function Get-BlankedSource {
    param([string]$Text)
    $chars = $Text.ToCharArray()
    $n = $chars.Length
    $i = 0
    while ($i -lt $n) {
        $c = $chars[$i]
        $next = if ($i + 1 -lt $n) { $chars[$i + 1] } else { [char]0 }
        if ($c -eq '/' -and $next -eq '/') {
            while ($i -lt $n -and $chars[$i] -ne "`n") { $chars[$i] = ' '; $i++ }
            continue
        }
        if ($c -eq '/' -and $next -eq '*') {
            $chars[$i] = ' '; $chars[$i + 1] = ' '; $i += 2
            while ($i -lt $n -and -not ($chars[$i] -eq '*' -and $i + 1 -lt $n -and $chars[$i + 1] -eq '/')) {
                if ($chars[$i] -ne "`n") { $chars[$i] = ' ' }
                $i++
            }
            if ($i -lt $n) { $chars[$i] = ' '; $chars[$i + 1] = ' '; $i += 2 }
            continue
        }
        $verbatim = $false
        $start = -1
        if ($c -eq '"') {
            $start = $i
            $verbatim = ($i -gt 0 -and $chars[$i - 1] -eq '@') -or
                ($i -gt 1 -and $chars[$i - 1] -eq '$' -and $chars[$i - 2] -eq '@')
        }
        # A raw string literal ("""...""", C# 11) opens with three or more
        # quotes and closes with a run at least as long. A verbatim string
        # can also start with """ (@""" is an escaped quote), so it is not raw.
        if ($start -ge 0 -and -not $verbatim -and $i + 2 -lt $n -and
            $chars[$i + 1] -eq '"' -and $chars[$i + 2] -eq '"') {
            $open = 0
            while ($i -lt $n -and $chars[$i] -eq '"') { $open++; $i++ }
            while ($i -lt $n) {
                if ($chars[$i] -eq '"') {
                    $close = 0
                    while ($i + $close -lt $n -and $chars[$i + $close] -eq '"') { $close++ }
                    if ($close -ge $open) { $i += $close; break }
                    for ($k = 0; $k -lt $close; $k++) { $chars[$i + $k] = ' ' }
                    $i += $close
                    continue
                }
                if ($chars[$i] -ne "`n") { $chars[$i] = ' ' }
                $i++
            }
            continue
        }
        if ($start -ge 0) {
            $i++
            while ($i -lt $n) {
                if ($verbatim) {
                    if ($chars[$i] -eq '"') {
                        if ($i + 1 -lt $n -and $chars[$i + 1] -eq '"') { $chars[$i] = ' '; $chars[$i + 1] = ' '; $i += 2; continue }
                        break
                    }
                }
                else {
                    if ($chars[$i] -eq '\' -and $i + 1 -lt $n) { $chars[$i] = ' '; $chars[$i + 1] = ' '; $i += 2; continue }
                    if ($chars[$i] -eq '"' -or $chars[$i] -eq "`n") { break }
                }
                if ($chars[$i] -ne "`n") { $chars[$i] = ' ' }
                $i++
            }
            $i++
            continue
        }
        if ($c -eq "'") {
            $i++
            while ($i -lt $n -and $chars[$i] -ne "'" -and $chars[$i] -ne "`n") {
                if ($chars[$i] -eq '\' -and $i + 1 -lt $n) { $chars[$i] = ' '; $i++ }
                $chars[$i] = ' '
                $i++
            }
            $i++
            continue
        }
        $i++
    }
    return -join $chars
}

# The index of the bracket that closes the one at $Start, or -1. The text
# is blanked, so brackets in comments and strings do not count.
function Find-Closing {
    param([string]$Text, [int]$Start, [char]$Open, [char]$Close)
    $depth = 0
    for ($k = $Start; $k -lt $Text.Length; $k++) {
        if ($Text[$k] -eq $Open) { $depth++ }
        elseif ($Text[$k] -eq $Close) {
            $depth--
            if ($depth -eq 0) { return $k }
        }
    }
    return -1
}

# The value of an integer literal initializer, or $null when it is not one.
function Get-LiteralValue {
    param([string]$Initializer)
    $literal = ($Initializer -replace '_', '').Trim()
    $literal = $literal -replace '(?i)(ul|lu|u|l)$', ''
    if ($literal -match '^(?i)0x([0-9a-f]+)$') { return [System.Convert]::ToUInt64($Matches[1], 16) }
    if ($literal -match '^(?i)0b([01]+)$') { return [System.Convert]::ToUInt64($Matches[1], 2) }
    if ($literal -match '^-?[0-9]+$') { return [decimal]$literal }
    return $null
}

if ($Paths -and @($Paths).Count -gt 0) {
    $targets = [string[]]@($Paths | ForEach-Object { Resolve-TargetPath -Path $_ } |
        Where-Object { $_.EndsWith('.cs', [System.StringComparison]::OrdinalIgnoreCase) })
}
else {
    # Match build and Unity cache folders inside the repo only: the repo
    # itself can sit under a folder named Temp (Windows %TEMP%).
    $rootLength = [System.IO.Path]::GetFullPath($RepoRoot).TrimEnd('\', '/').Length
    $targets = [string[]]@('src', 'tests', 'unity' | ForEach-Object { Join-Path $RepoRoot $_ } |
        Where-Object { Test-Path -LiteralPath $_ } |
        ForEach-Object { Get-ChildItem -LiteralPath $_ -Recurse -File -Include '*.cs' } |
        Where-Object { $_.FullName.Substring($rootLength) -notmatch '[\\/](bin|obj|Library|Temp)[\\/]' } |
        ForEach-Object { $_.FullName })
}
[System.Array]::Sort($targets, [System.StringComparer]::Ordinal)

if ($targets.Count -eq 0) {
    if ($Paths -and @($Paths).Count -gt 0) {
        if ($VerboseOutput) {
            Write-Host 'lint-enum-zero passed: no C# files among the given paths.'
        }
        exit 0
    }
    Write-Host 'lint-enum-zero FAILED: no *.cs found under src/, tests/ or unity/.'
    exit 1
}

$violations = New-Object 'System.Collections.Generic.List[string]'
$checkedCount = 0
$enumCount = 0

foreach ($target in $targets) {
    if (-not (Test-Path -LiteralPath $target)) {
        $violations.Add("path not found: $target")
        continue
    }

    $relative = [System.IO.Path]::GetFullPath($target).Substring(
        [System.IO.Path]::GetFullPath($RepoRoot).TrimEnd('\', '/').Length + 1)
    $relative = $relative -replace '\\', '/'
    $checkedCount++

    $text = [System.IO.File]::ReadAllText($target)
    $blank = Get-BlankedSource -Text $text
    foreach ($match in [regex]::Matches($blank, '\benum\s+@?(\w+)\s*(?::\s*[\w.:]+\s*)?\{')) {
        $enumCount++
        $name = $match.Groups[1].Value
        $line = 1 + ($blank.Substring(0, $match.Index).Split("`n").Length - 1)
        $bodyStart = $match.Index + $match.Length
        # The body can hold braces, as in [Marker(new[] { 1 })].
        $bodyEnd = Find-Closing -Text $blank -Start ($bodyStart - 1) -Open '{' -Close '}'
        if ($bodyEnd -lt 0) {
            $violations.Add("$relative($line): enum $name has no closing brace.")
            continue
        }
        if ($Allowlist -contains "${relative}:$name") { continue }

        # Split the body into members at commas outside () and [].
        $body = $blank.Substring($bodyStart, $bodyEnd - $bodyStart)
        $members = New-Object 'System.Collections.Generic.List[string]'
        $depth = 0
        $current = New-Object System.Text.StringBuilder
        foreach ($ch in $body.ToCharArray()) {
            if ($ch -eq '(' -or $ch -eq '[' -or $ch -eq '{') { $depth++ }
            if ($ch -eq ')' -or $ch -eq ']' -or $ch -eq '}') { $depth-- }
            if ($ch -eq ',' -and $depth -eq 0) {
                $members.Add($current.ToString()); [void]$current.Clear()
                continue
            }
            [void]$current.Append($ch)
        }
        if ($current.ToString().Trim()) { $members.Add($current.ToString()) }

        $value = [decimal]-1
        $known = $true
        $unknown = $null
        $zeros = New-Object 'System.Collections.Generic.List[object]'
        foreach ($member in $members) {
            # Leading attribute lists, matched by bracket depth: an argument
            # can hold brackets (new int[] { 1 }).
            $attributes = New-Object 'System.Collections.Generic.List[string]'
            $rest = $member.Trim()
            while ($rest.StartsWith('[')) {
                $close = Find-Closing -Text $rest -Start 0 -Open '[' -Close ']'
                if ($close -lt 0) { break }
                $attributes.Add($rest.Substring(1, $close - 1))
                $rest = $rest.Substring($close + 1).Trim()
            }
            if (-not $rest) { continue }
            if ($rest -notmatch '^@?(\w+)\s*(?:=\s*([\s\S]+))?$') { continue }
            $memberName = $Matches[1]
            $initializer = if ($Matches.ContainsKey(2)) { $Matches[2] } else { $null }
            $obsolete = @($attributes | Where-Object {
                    $_ -match '(^|[\s,])(global::)?(System\.)?Obsolete(Attribute)?\b'
                }).Count -gt 0
            if ($initializer) {
                $literal = Get-LiteralValue -Initializer $initializer
                if ($null -eq $literal) { $known = $false } else { $value = [decimal]$literal; $known = $true }
            }
            elseif ($known) {
                $value++
            }
            if (-not $known) {
                if ($null -eq $unknown) { $unknown = $memberName }
                continue
            }
            if ($value -eq 0) {
                $zeros.Add([pscustomobject]@{ Name = $memberName; Obsolete = $obsolete })
            }
        }

        if ($null -ne $unknown) {
            $violations.Add(
                "$relative($line): enum ${name}: the lint cannot read the value of $unknown, and it can be 0. " +
                'Write integer literals, or add an allowlist entry with the reason (rule 17).')
            continue
        }
        if ($zeros.Count -eq 0) {
            $violations.Add(
                "$relative($line): enum $name has no 0 member, so default($name) is an unnamed value. " +
                'Add an [Obsolete] None = 0 sentinel (rule 17).')
            continue
        }
        foreach ($zero in $zeros) {
            if ($zero.Name -cne 'None') {
                $violations.Add(
                    "$relative($line): enum ${name}'s 0 value is $($zero.Name), so default($name) is a valid value. " +
                    'Make 0 an [Obsolete] None sentinel and number the valid members from 1 (rule 17).')
            }
            elseif (-not $zero.Obsolete) {
                $violations.Add(
                    "$relative($line): enum ${name}'s None = 0 sentinel is not marked [Obsolete] (rule 17).")
            }
        }
    }

    if ($VerboseOutput) {
        Write-Host "ok $relative"
    }
}

if ($violations.Count -gt 0) {
    foreach ($violation in $violations) {
        Write-Host "lint-enum-zero: $violation"
    }
    Write-Host "lint-enum-zero FAILED: checked $checkedCount file(s), $enumCount enum(s), $($violations.Count) violation(s)."
    exit 1
}
if ($VerboseOutput) {
    Write-Host "lint-enum-zero passed: checked $checkedCount file(s), $enumCount enum(s), 0 violations."
}
exit 0
