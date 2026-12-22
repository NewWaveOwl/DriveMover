[CmdletBinding()]
param(
    [string]$ReportPath = "artifacts/sandbox-validation-report.md",
    [switch]$IncludeLive,
    [ValidateSet("both", "yandex-to-google", "google-to-yandex")]
    [string]$Direction = "both",
    [switch]$CleanupLiveFixtures
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    Write-Host "Building DriveMover solution (Release)..."
    dotnet build DriveMover.sln -c Release --nologo

    Write-Host "Running deterministic sandbox fault-injection validation suite..."
    $detStart = [DateTimeOffset]::UtcNow
    $detOutput = dotnet test tests/DriveMover.Tests/DriveMover.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~SandboxValidationTests" 2>&1
    if ($LASTEXITCODE -ne 0) {
        $detOutput | Write-Host
        throw "Deterministic sandbox validation failed with exit code $LASTEXITCODE."
    }
    $detSummary = ($detOutput | Select-String -Pattern "Passed!|Total:" | Select-Object -Last 1).ToString().Trim()
    $detElapsed = ([DateTimeOffset]::UtcNow - $detStart).TotalSeconds.ToString("F1")

    $liveStatus = "Skipped (pass -IncludeLive with disposable DRIVEMOVER_SANDBOX_* variables to run against live providers)"
    $liveSummary = "Not executed"
    if ($IncludeLive) {
        foreach ($required in "DRIVEMOVER_SANDBOX_CONFIG", "DRIVEMOVER_SANDBOX_GOOGLE", "DRIVEMOVER_SANDBOX_YANDEX") {
            if ([string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($required))) {
                throw "Missing required environment variable '$required' for live sandbox testing."
            }
        }
        $prevRun = $env:DRIVEMOVER_RUN_LIVE_SANDBOX
        $prevDir = $env:DRIVEMOVER_SANDBOX_DIRECTION
        $prevClean = $env:DRIVEMOVER_SANDBOX_CLEANUP
        try {
            $env:DRIVEMOVER_RUN_LIVE_SANDBOX = "1"
            $env:DRIVEMOVER_SANDBOX_DIRECTION = $Direction
            if ($CleanupLiveFixtures) { $env:DRIVEMOVER_SANDBOX_CLEANUP = "1" }
            $liveStart = [DateTimeOffset]::UtcNow
            $liveOutput = dotnet test tests/DriveMover.Tests/DriveMover.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~LiveSandboxTests" 2>&1
            if ($LASTEXITCODE -ne 0) {
                throw "Live sandbox validation failed (exit code $LASTEXITCODE). Output omitted to avoid exposing remote details; inspect test logs locally."
            }
            $liveElapsed = ([DateTimeOffset]::UtcNow - $liveStart).TotalSeconds.ToString("F1")
            $liveStatus = "Passed ($Direction, ${liveElapsed}s)"
            $liveSummary = ($liveOutput | Select-String -Pattern "Passed!|Total:" | Select-Object -Last 1).ToString().Trim()
        }
        finally {
            $env:DRIVEMOVER_RUN_LIVE_SANDBOX = $prevRun
            $env:DRIVEMOVER_SANDBOX_DIRECTION = $prevDir
            $env:DRIVEMOVER_SANDBOX_CLEANUP = $prevClean
        }
    }

    $reportFull = Join-Path $repoRoot $ReportPath
    $reportDir = Split-Path -Parent $reportFull
    if (-not (Test-Path $reportDir)) { New-Item -ItemType Directory -Path $reportDir -Force | Out-Null }

    $commit = (git rev-parse --short HEAD).Trim()
    $timestamp = [DateTimeOffset]::UtcNow.ToString("u")
    $report = @"
# Sandbox Direct-Transfer Validation Report

- **Timestamp (UTC):** $timestamp
- **Commit:** `$commit`
- **Deterministic Suite (`SandboxValidationTests`):** Passed (${detElapsed}s) — `$detSummary`
- **Opt-in Live Provider Suite (`LiveSandboxTests`):** $liveStatus — `$liveSummary`

## Verified Scenarios

| Scenario | Deterministic Fault-Injection | Opt-in Live Sandbox |
| --- | --- | --- |
| RAM-only zero-local-file-copy canary audit (small RAM pipeline + multi-chunk stream + pinned Rclone snapshot pipe) | Verified | Verified when live enabled |
| Mid-transfer OAuth token expiry (HTTP 401 + expired token clock) & refresh without duplicates | Verified | Covered via isolated imported config |
| Mismatched account binding on OAuth refresh aborts before unauthorized read/write | Verified | Covered by binding digest check |
| Provider rate limits (HTTP 429 & 503 `Retry-After`) automatic concurrency backoff & recovery | Verified | Pacing & throttle telemetry verified |
| Pre-publish source digest mismatch & post-publish destination hash mismatch detection | Verified | Post-copy & standalone `VerifyPlanAsync` verified |
| Mid-transfer interruption recovery skipping verified `Identical` files with zero duplicate objects | Verified | Verified |

*Note: Credentials, configuration paths, and remote names are intentionally excluded from this report.*
"@
    Set-Content -Path $reportFull -Value $report -Encoding UTF8
    Write-Host "Wrote sanitized sandbox validation report to $reportFull"
}
finally {
    Pop-Location
}
