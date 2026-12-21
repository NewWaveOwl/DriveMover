[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [ValidateSet('win-x64', 'win-arm64')][string]$Runtime = 'win-x64',
    [string]$OutputDirectory,
    [string]$Compiler,
    [switch]$InstallCompiler,
    [switch]$AllowDirty
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if (!$IsWindows) { throw 'Build the Windows installer on a Windows host.' }

function Invoke-Checked {
    param([string]$File, [string[]]$Arguments)
    & $File @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$File exited with code $LASTEXITCODE." }
}

Push-Location $repo
try {
    $dirty = [bool](git status --porcelain)
    if (!$AllowDirty -and $dirty) { throw 'Release builds require a clean checkout.' }
    $commit = (git rev-parse HEAD).Trim()
    $sdk = (dotnet --version).Trim()
    if (!$OutputDirectory) { $OutputDirectory = Join-Path $repo "artifacts/release-$Version-$Runtime" }
    $output = [IO.Path]::GetFullPath($OutputDirectory)
    if (Test-Path -LiteralPath $output) { throw "Choose a new release output directory: $output" }
    New-Item -ItemType Directory -Path $output | Out-Null
    $payload = Join-Path $output 'payload'
    $release = Join-Path $output 'dist'
    New-Item -ItemType Directory -Path $payload, $release | Out-Null

    Invoke-Checked dotnet @('restore', 'DriveMover.sln', '--locked-mode')
    foreach ($entryPoint in @('Desktop', 'Cli')) {
        $project = "src/DriveMover.$entryPoint/DriveMover.$entryPoint.csproj"
        $entryOutput = Join-Path $payload $entryPoint.ToLowerInvariant()
        Invoke-Checked dotnet @('publish', $project, '--configuration', 'Release', '--runtime', $Runtime,
            '--self-contained', 'true', '--no-restore', '-o', $entryOutput,
            "-p:Version=$Version", '-p:ContinuousIntegrationBuild=true', '-p:DebugType=None', '-p:DebugSymbols=false')
    }

    Copy-Item -LiteralPath 'README.md' -Destination $payload
    Copy-Item -LiteralPath 'docs/direct-cloud.md','docs/worker-queue.md','docs/release.md','docs/mcp.md' -Destination $payload
    $licenses = Join-Path $payload 'licenses'
    New-Item -ItemType Directory -Path $licenses | Out-Null
    Copy-Item -LiteralPath 'LICENSE' -Destination (Join-Path $licenses 'DriveMover-LICENSE.txt')
    Copy-Item -LiteralPath 'src/DriveMover.Desktop/Assets/Fonts/OFL.txt' -Destination (Join-Path $licenses 'OxygenMono-OFL.txt')
    # SPDX-only NuGet packages do not all ship a license file. Include the copyright
    # notices and license texts from the package-declared upstream source commits.
    Copy-Item -LiteralPath 'packaging/licenses' -Destination (Join-Path $licenses 'upstream') -Recurse

    $licenseRows = [System.Collections.Generic.List[string]]::new()
    $seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($entryPoint in @('Desktop', 'Cli')) {
        $assets = Get-Content -LiteralPath "src/DriveMover.$entryPoint/obj/project.assets.json" -Raw | ConvertFrom-Json -AsHashtable
        foreach ($library in $assets.libraries.GetEnumerator()) {
            if ($library.Value.type -ne 'package' -or !$seen.Add($library.Key)) { continue }
            $package = $null
            foreach ($packageRoot in $assets.packageFolders.Keys) {
                $candidate = Join-Path $packageRoot $library.Value.path
                if (Test-Path -LiteralPath $candidate -PathType Container) { $package = $candidate; break }
            }
            if (!$package) { throw "Package metadata missing: $($library.Key)" }
            $name = $library.Key.Replace('/', '-')
            $packageLicense = Join-Path $licenses $name
            New-Item -ItemType Directory -Path $packageLicense | Out-Null
            $nuspec = Get-ChildItem -LiteralPath $package -File -Filter '*.nuspec' | Select-Object -First 1
            if (!$nuspec) { throw "Package license declaration missing: $($library.Key)" }
            $metadata = [xml](Get-Content -LiteralPath $nuspec.FullName -Raw)
            $license = $metadata.SelectSingleNode("//*[local-name()='metadata']/*[local-name()='license']")
            $url = $metadata.SelectSingleNode("//*[local-name()='metadata']/*[local-name()='licenseUrl']")
            $licenseRows.Add("$($library.Key) | $($license.InnerText) | $($url.InnerText)")
            Copy-Item -LiteralPath $nuspec.FullName -Destination $packageLicense
            $notices = @(Get-ChildItem -LiteralPath $package -File | Where-Object Name -Match '^(license|licence|copying|notice|third.party)')
            if ($license -and $license.GetAttribute('type') -eq 'file') {
                $candidate = [IO.Path]::GetFullPath((Join-Path $package $license.InnerText))
                if (!$candidate.StartsWith([IO.Path]::GetFullPath($package) + [IO.Path]::DirectorySeparatorChar,
                    [StringComparison]::OrdinalIgnoreCase)) { throw 'Invalid license path in package.' }
                $notices += Get-Item -LiteralPath $candidate
            }
            foreach ($notice in ($notices | Sort-Object FullName -Unique)) {
                Copy-Item -LiteralPath $notice.FullName -Destination $packageLicense
            }
        }
    }
    # Self-contained publish includes the .NET runtime. Preserve its redistributed notices,
    # which can be present in the runtime pack even when absent from package dependencies.
    foreach ($entryPoint in @('desktop','cli')) {
        $entryOutput = Join-Path $payload $entryPoint
        $notices = @(Get-ChildItem -LiteralPath $entryOutput -File | Where-Object Name -Match '^(license|licence|copying|notice|third.party)')
        foreach ($notice in $notices) {
            Copy-Item -LiteralPath $notice.FullName -Destination (Join-Path $licenses "$entryPoint-$($notice.Name)")
        }
    }
    $desktopAssets = Get-Content -LiteralPath 'src/DriveMover.Desktop/obj/project.assets.json' -Raw | ConvertFrom-Json -AsHashtable
    $runtimePack = "microsoft.netcore.app.runtime.$Runtime"
    $runtimeDependency = $desktopAssets.project.frameworks['net10.0'].downloadDependencies |
        Where-Object name -IEQ $runtimePack | Select-Object -First 1
    $runtimeNumber = if ($runtimeDependency.version -match '^\[([^,]+),') { $Matches[1] } else { throw 'Runtime version missing from restore metadata.' }
    foreach ($packageRoot in $desktopAssets.packageFolders.Keys) {
        $runtimeRoot = Join-Path $packageRoot $runtimePack
        if (!(Test-Path -LiteralPath $runtimeRoot -PathType Container)) { continue }
        $runtimeVersion = Join-Path $runtimeRoot $runtimeNumber
        if (Test-Path -LiteralPath $runtimeVersion -PathType Container) {
            foreach ($notice in (Get-ChildItem -LiteralPath $runtimeVersion -File | Where-Object Name -Match '^(license|licence|copying|notice|third.party)')) {
                Copy-Item -LiteralPath $notice.FullName -Destination (Join-Path $licenses "dotnet-$($notice.Name)")
            }
            break
        }
    }
    @('Package | License declaration | License URL') + ($licenseRows.ToArray() | Sort-Object) |
        Set-Content -LiteralPath (Join-Path $licenses 'DEPENDENCIES.txt') -Encoding utf8

    # Rclone is acquired on first use by the application's checksum-pinned provisioner.
    'Rclone v1.76.1 (MIT) is provisioned separately. https://github.com/rclone/rclone/blob/v1.76.1/COPYING' |
        Set-Content -LiteralPath (Join-Path $licenses 'Rclone.txt') -Encoding utf8

    $manifest = [ordered]@{
        version = $Version; runtime = $Runtime; sourceCommit = $commit; sdk = $sdk
        innoSetup = '6.5.3'; rclone = 'v1.76.1'; selfContained = $true; dirtySource = $dirty
    }
    $manifest | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $payload 'BUILD-INFO.json') -Encoding utf8
    Copy-Item -LiteralPath (Join-Path $payload 'BUILD-INFO.json') -Destination (Join-Path $release "DriveMover-$Version-$Runtime-build.json")

    # Use ordered ZIP entries and a fixed timestamp so packaging does not depend on host file times.
    Add-Type -AssemblyName System.IO.Compression
    $portable = Join-Path $release "DriveMover-$Version-$Runtime-portable.zip"
    $archiveStream = [IO.File]::Open($portable, [IO.FileMode]::CreateNew)
    try {
        $archive = [IO.Compression.ZipArchive]::new($archiveStream, [IO.Compression.ZipArchiveMode]::Create, $true)
        try {
            foreach ($file in (Get-ChildItem -LiteralPath $payload -File -Recurse | Sort-Object FullName)) {
                $relative = [IO.Path]::GetRelativePath($payload, $file.FullName).Replace('\', '/')
                $entry = $archive.CreateEntry($relative, [IO.Compression.CompressionLevel]::Optimal)
                $entry.LastWriteTime = [DateTimeOffset]::new(2020, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
                $input = $file.OpenRead()
                $entryStream = $entry.Open()
                try { $input.CopyTo($entryStream) } finally { $entryStream.Dispose(); $input.Dispose() }
            }
        }
        finally { $archive.Dispose() }
    }
    finally { $archiveStream.Dispose() }

    if (!$Compiler) {
        if (!$InstallCompiler) { throw 'Supply the pinned Inno Setup compiler or pass -InstallCompiler.' }
        $compilerSetup = Join-Path $output 'innosetup-6.5.3.exe'
        $compilerDir = Join-Path $output 'compiler'
        Invoke-WebRequest -Uri 'https://github.com/jrsoftware/issrc/releases/download/is-6_5_3/innosetup-6.5.3.exe' -OutFile $compilerSetup
        if ((Get-FileHash -LiteralPath $compilerSetup -Algorithm SHA256).Hash -ine '9345ee029faa0b7aed0818c3d5b227699ef9a496cce79e20c19eb9d6ef2e2c2d') {
            throw 'Inno Setup installer checksum mismatch.'
        }
        $installer = Start-Process -FilePath $compilerSetup -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',
            '/SP-','/CURRENTUSER','/PORTABLE=1','/NOICONS', ('/DIR="' + $compilerDir + '"')) -Wait -PassThru -WindowStyle Hidden
        if ($installer.ExitCode -ne 0) { throw "Inno Setup installation failed: $($installer.ExitCode)" }
        $Compiler = Join-Path $compilerDir 'ISCC.exe'
    }
    $compilerPath = (Resolve-Path -LiteralPath $Compiler).Path
    # The official 6.5.3 binaries have a zeroed Windows version resource.
    # Use hashes from the checksum-verified official installer instead.
    if ((Get-FileHash -LiteralPath $compilerPath -Algorithm SHA256).Hash -ine 'BEE85A645A2C4E1BE05024815CF80DBF0B52343EAAD1F8330C85F63DF0D0FB1E' -or
        (Get-FileHash -LiteralPath (Join-Path (Split-Path -Parent $compilerPath) 'ISCmplr.dll') -Algorithm SHA256).Hash -ine '84C1B90FF35113F49B4A410B7F3D529570F4D08D4694BFE9C68272DA91689770') {
        throw 'Inno Setup 6.5.3 compiler checksum mismatch.'
    }
    Invoke-Checked $compilerPath @("/DAppVersion=$Version", "/DPayload=$payload", "/DReleaseOutput=$release", "/DRuntime=$Runtime",
        'packaging/DriveMover.iss')
    Get-ChildItem -LiteralPath $release -File | Sort-Object Name | ForEach-Object {
        "$((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $($_.Name)"
    } | Set-Content -LiteralPath (Join-Path $release "DriveMover-$Version-$Runtime-SHA256SUMS.txt") -Encoding ascii
    Write-Output "Release artifacts: $release"
}
finally { Pop-Location }
