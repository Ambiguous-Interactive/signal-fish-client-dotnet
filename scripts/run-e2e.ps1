<#
.SYNOPSIS
    Runs the live-server conformance suite (PLAN.md M3.6): boots the real
    Signal Fish server (Docker), then drives the seven client-author
    checklist scenarios with SignalFishPollingClient over WebSocketTransport.

.DESCRIPTION
    With Docker available and no -ServerUrl given, the script starts a
    throwaway server container on -Port with open-mode development settings
    (no app allowlist) and short liveness timers so the heartbeat and
    silent-client scenarios finish in seconds. It waits for the port, runs
    tests/SignalFish.Client.E2E with SIGNALFISH_E2E_URL set, and always
    removes the container.

    Pass -ServerUrl to skip the boot and test an already-running server
    (the e2e workflow does this against its service container).

    Pass -BrowserPeer to run the WebRTC driver scenarios
    (WebRtcDriverConformanceTests): RtcSessionDriver on RTCPeerConnection
    in headless Chromium. They need Node.js and Playwright with Chromium
    (npm install --no-save --no-package-lock playwright@<pin>, then
    npx playwright install chromium) and a server that plans mesh
    sessions. With the switch, a missing browser fails the run; without
    it, those scenarios skip.

    Pass -GameDataCodecs to run the compact-frame and game-data codec
    scenarios (GameDataCodecConformanceTests). A booted container then
    turns on protocol.enable_compact_game_data and
    protocol.enable_game_data_codecs; with -ServerUrl, the server must
    already have both on. Those scenarios need server 0.16.3 or later.

    The suite retries up to three attempts against MTP's transient
    startup crash ("Zero tests ran", issue #120); a repeatable failure
    still fails — the last exit code is re-raised.

.EXAMPLE
    pwsh -NoProfile -File scripts/run-e2e.ps1

.EXAMPLE
    pwsh -NoProfile -File scripts/run-e2e.ps1 -ServerUrl ws://localhost:3536

.EXAMPLE
    pwsh -NoProfile -File scripts/run-e2e.ps1 -GameDataCodecs `
        -Image ghcr.io/ambiguous-interactive/signal-fish-server:0.16.3
#>
[CmdletBinding()]
param(
    # WebSocket base URL of an already-running server (e.g. ws://localhost:3536).
    # When empty, the script boots its own Docker container.
    [string]$ServerUrl = '',

    # Server image used when booting a container.
    [string]$Image = 'ghcr.io/ambiguous-interactive/signal-fish-server:latest',

    # Host port for the booted container.
    [int]$Port = 3536,

    # Keep the booted container after the run (diagnostics).
    [switch]$KeepServer,

    # Run the compact-frame and codec scenarios: the booted container turns
    # both protocol switches on (a -ServerUrl server must have them on).
    [switch]$GameDataCodecs,

    # Run the WebRTC driver scenarios in headless Chromium, and fail when
    # they cannot run.
    [switch]$BrowserPeer,

    # Additional dotnet test arguments forwarded after the `--` separator
    # (e.g. --filter).
    [string[]]$DotNetTestArgs = @()
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$containerName = 'signalfish-e2e'
$bootedHere = $false

function Wait-ForServer {
    # Ready means: the HTTP listener answers (any status), not merely that
    # the port accepts — the WebSocket upgrade needs a warmed-up server.
    param([string]$BaseUrl, [int]$TimeoutSeconds)

    $handler = New-Object System.Net.Http.HttpClientHandler
    $client = New-Object System.Net.Http.HttpClient($handler)
    $client.Timeout = [TimeSpan]::FromSeconds(2)
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    try {
        while ((Get-Date) -lt $deadline) {
            try {
                $null = $client.GetAsync("$BaseUrl/v2/client-config").GetAwaiter().GetResult()
                return $true
            } catch {
                # Refused, timed out (TaskCanceled/Timeout), or reset: the
                # listener is not answering yet; retry until the deadline.
                Start-Sleep -Milliseconds 500
            }
        }
    } finally {
        $client.Dispose()
        $handler.Dispose()
    }

    return $false
}

try {
    if ([string]::IsNullOrWhiteSpace($ServerUrl)) {
        if (-not (Get-Command docker -ErrorAction SilentlyContinue)) {
            throw (
                'Docker is required to boot the conformance server. ' +
                'Install Docker, or pass -ServerUrl for an already-running server.'
            )
        }

        $existing = docker ps --filter "name=$containerName" --format '{{.Names}}'
        if ($existing -eq $containerName) {
            throw "Container '$containerName' is already running; stop it or pass -ServerUrl."
        }

        $codecSwitches = @()
        if ($GameDataCodecs) {
            $codecSwitches = @(
                '-e', 'SIGNAL_FISH__PROTOCOL__ENABLE_COMPACT_GAME_DATA=true',
                '-e', 'SIGNAL_FISH__PROTOCOL__ENABLE_GAME_DATA_CODECS=true'
            )
        }

        Write-Host "Booting $Image on port $Port..."
        docker run -d --name $containerName -p "${Port}:3536" @codecSwitches `
            -e SIGNAL_FISH__SECURITY__ENFORCE_APP_ID_ALLOWLIST='false' `
            -e SIGNAL_FISH__SECURITY__REQUIRE_METRICS_AUTH='false' `
            -e SIGNAL_FISH__SECURITY__CORS_ORIGINS='*' `
            -e SIGNAL_FISH__RATE_LIMIT__MAX_ROOM_CREATIONS='100' `
            -e SIGNAL_FISH__RATE_LIMIT__MAX_JOIN_ATTEMPTS='100' `
            -e SIGNAL_FISH__SESSION__DEFAULT_TOPOLOGY='mesh' `
            -e SIGNAL_FISH__SERVER__PING_TIMEOUT='3' `
            -e SIGNAL_FISH__WEBSOCKET__IDLE_TIMEOUT_SECS='3' `
            -e SIGNAL_FISH__WEBSOCKET__SERVER_PING_INTERVAL_SECS='0' `
            -e SIGNAL_FISH__WEBSOCKET__SLOW_CONSUMER_TIMEOUT_MS='2000' `
            $Image | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "docker run failed (exit $LASTEXITCODE)."
        }

        $bootedHere = $true
        $ServerUrl = "ws://localhost:$Port"

        $probeBase = "http://localhost:$Port"
        if (-not (Wait-ForServer -BaseUrl $probeBase -TimeoutSeconds 60)) {
            docker logs $containerName 2>$null | Select-Object -Last 40 | Write-Host
            throw "Server did not answer HTTP on port $Port within 60s."
        }

        Write-Host "Server is up at $ServerUrl."
    }

    # Service containers (and manually started servers) may still be booting.
    $target = [Uri]$ServerUrl
    $probeBase = "http://$($target.Host):$($target.Port)"
    if (-not (Wait-ForServer -BaseUrl $probeBase -TimeoutSeconds 60)) {
        throw "No server answering HTTP on $($target.Host):$($target.Port)."
    }

    $env:SIGNALFISH_E2E_URL = $ServerUrl
    $env:SIGNALFISH_E2E_GAME_DATA_CODECS = if ($GameDataCodecs) { '1' } else { $null }
    $env:SIGNALFISH_E2E_BROWSER_PEER = if ($BrowserPeer) {
        Join-Path $repoRoot 'tests/SignalFish.Client.E2E/Browser/rtc-port-peer.mjs'
    } else { $null }
    $env:SIGNALFISH_E2E_REQUIRE_BROWSER = if ($BrowserPeer) { '1' } else { $null }
    Write-Host "Running the conformance suite against $ServerUrl..."
    # MTP mode: extension/app options travel after `--`. The app knows
    # `--no-banner` (a bare `--nologo` is forwarded to the app and
    # rejected as unknown by the MTP version pinned here).
    #
    # The MTP test app intermittently dies at startup before any test
    # runs ("Zero tests ran"; issue #120, seen on both lanes that run
    # it). Scenarios are re-run-safe against a shared server (fresh
    # GUID-named rooms and connections per scenario), so the suite
    # retries; each attempt's TRX accumulates in TestResults as
    # evidence. When every attempt fails, the last exit code is
    # re-raised.
    $maxAttempts = 3
    $exitCode = 1
    foreach ($attempt in 1..$maxAttempts) {
        dotnet test (Join-Path $repoRoot 'tests/SignalFish.Client.E2E') `
            -c Release `
            --results-directory (Join-Path $repoRoot 'tests/SignalFish.Client.E2E/TestResults') `
            -- --no-banner --report-trx @DotNetTestArgs
        $exitCode = $LASTEXITCODE
        if ($exitCode -eq 0) {
            break
        }

        if ($attempt -lt $maxAttempts) {
            Write-Host (
                "::warning::Conformance suite attempt $attempt failed (exit $exitCode); " +
                "retrying (transient MTP startup crashes are known: #120)"
            )
        }
    }

    if ($exitCode -ne 0) {
        throw "Conformance suite failed (exit $exitCode) after $maxAttempts attempts."
    }

    Write-Host 'Conformance suite: green.'
} finally {
    if ($bootedHere -and -not $KeepServer) {
        Write-Host 'Stopping the conformance server...'
        docker rm -f $containerName 2>$null | Out-Null
    }
}
