[CmdletBinding()]
param([Parameter(Mandatory)][string]$ReleaseDirectory)

$ErrorActionPreference = 'Stop'
$release = (Resolve-Path -LiteralPath $ReleaseDirectory).Path
$checksums = @(Get-ChildItem -LiteralPath $release -Filter '*-SHA256SUMS.txt')
$portable = @(Get-ChildItem -LiteralPath $release -Filter '*-portable.zip')
$setup = @(Get-ChildItem -LiteralPath $release -Filter '*-setup.exe')
if ($checksums.Count -ne 1 -or $portable.Count -ne 1 -or $setup.Count -ne 1) { throw 'Expected one release package set.' }
foreach ($line in Get-Content -LiteralPath $checksums[0].FullName) {
    if ($line -notmatch '^([a-f0-9]{64})  ([^\\/]+)$') { throw 'Invalid checksum line.' }
    $expected = $Matches[1]
    $file = Join-Path $release $Matches[2]
    if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ine $expected) { throw 'Release checksum mismatch.' }
}

# Never replace a previously installed product on a development machine.
$uninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{4E3E3551-ED0D-43FF-9CA0-57610D173B54}_is1'
if (Test-Path -LiteralPath $uninstallKey) { throw 'Run the installer smoke test on a clean Windows account.' }

$sandbox = Join-Path ([IO.Path]::GetTempPath()) ("DriveMover-release-smoke-" + [guid]::NewGuid().ToString('N'))
$expanded = Join-Path $sandbox 'portable'
$installed = Join-Path $sandbox 'installed'
New-Item -ItemType Directory -Path $sandbox | Out-Null
$previousState = $env:DRIVEMOVER_STATE_DIR

function Test-Copy ([string]$Root, [string]$Name) {
    $cli = Join-Path $Root 'cli/DriveMover.Cli.exe'
    $desktop = Join-Path $Root 'desktop/DriveMover.Desktop.exe'
    if (!(Test-Path -LiteralPath $cli) -or !(Test-Path -LiteralPath $desktop)) { throw 'Entry point missing.' }
    $env:DRIVEMOVER_STATE_DIR = Join-Path $sandbox "$Name-state"
    $source = Join-Path $sandbox "$Name-source"
    $target = Join-Path $sandbox "$Name-target"
    New-Item -ItemType Directory -Path $source,$target | Out-Null
    [IO.File]::WriteAllText((Join-Path $source 'fixture.txt'), 'DriveMover synthetic release smoke')
    try {
        $job = & $cli copy $source $target --json | ConvertFrom-Json
        if ($LASTEXITCODE -ne 0 -or $job.State -ne 'Verified' -or $job.Result.FilesVerified -ne 1) {
            throw "Packaged CLI copy failed ($Name)."
        }
        if ((Get-Content -LiteralPath (Join-Path $target 'fixture.txt') -Raw) -ne 'DriveMover synthetic release smoke') {
            throw 'Packaged payload verification failed.'
        }
        if (!(Test-Path -LiteralPath (Join-Path $source 'fixture.txt'))) { throw 'Original fixture was removed.' }
        $profile = & $cli mcp create 'Synthetic release client' | ConvertFrom-Json
        if ($LASTEXITCODE -ne 0 -or $profile.Enabled) { throw 'Packaged MCP profile creation failed.' }
        & $cli mcp grant $profile.Id $source read | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Packaged MCP grant failed.' }
        & $cli mcp enable $profile.Id | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Packaged MCP profile enable failed.' }
        $smoke = & $cli mcp smoke $profile.Id | ConvertFrom-Json
        if ($LASTEXITCODE -ne 0 -or !$smoke.Connected -or $smoke.ToolCount -ne 9) { throw 'Packaged MCP handshake failed.' }
        & $cli mcp disable $profile.Id | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Packaged MCP profile disable failed.' }
    }
    finally {
        & $cli worker stop | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Could not stop isolated test worker.' }
    }
}

try {
    Expand-Archive -LiteralPath $portable[0].FullName -DestinationPath $expanded
    Test-Copy $expanded 'portable'
    $installer = Start-Process -FilePath $setup[0].FullName -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',
        '/SP-','/NOICONS',('/DIR="' + $installed + '"')) -Wait -PassThru -WindowStyle Hidden
    if ($installer.ExitCode -ne 0) { throw "Installation failed: $($installer.ExitCode)." }
    Test-Copy $installed 'installed'
    if (!(Test-Path -LiteralPath $uninstallKey)) { throw 'Installer did not register uninstaller.' }
    $uninstaller = Get-ChildItem -LiteralPath $installed -Filter 'unins*.exe' -File | Select-Object -First 1
    if (!$uninstaller) { throw 'Uninstaller missing.' }
    $uninstall = Start-Process -FilePath $uninstaller.FullName -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART') -Wait -PassThru -WindowStyle Hidden
    if ($uninstall.ExitCode -ne 0 -or (Test-Path -LiteralPath (Join-Path $installed 'desktop/DriveMover.Desktop.exe'))) { throw 'Uninstall failed.' }
    if (!(Test-Path -LiteralPath (Join-Path $sandbox 'installed-state/jobs.sqlite'))) { throw 'Uninstall removed migration history.' }
    Write-Output 'Checksums, portable CLI, clean install, installed CLI, uninstall and state preservation passed.'
}
finally {
    $env:DRIVEMOVER_STATE_DIR = $previousState
    # The directory is a randomly named fixture under the system temp directory.
    $resolved = (Resolve-Path -LiteralPath $sandbox).Path
    $temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
    if ($resolved.StartsWith($temp + '\DriveMover-release-smoke-', [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $resolved -Recurse -Force -ErrorAction SilentlyContinue
    }
}
