[CmdletBinding()]
param(
    [switch]$NoRestore
)

$ErrorActionPreference = "Stop"

$projectPath = Join-Path $PSScriptRoot "ConsoleMode\ConsoleMode.csproj"
$releasesDir = Join-Path $PSScriptRoot "releases"
$previousDir = Join-Path $releasesDir "previous"
$stagingDir = Join-Path $releasesDir ".staging"
$latestExe = Join-Path $releasesDir "ConsoleMode.exe"
$previousExe = Join-Path $previousDir "ConsoleMode.exe"

# Guard against replacing a running release executable.
$running = Get-Process -Name "ConsoleMode" -ErrorAction SilentlyContinue
foreach ($proc in $running) {
    try {
        if ($proc.Path -and [string]::Equals($proc.Path, $latestExe, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "ConsoleMode is currently running from '$latestExe'. Please exit it from the system tray first."
        }
    }
    catch [System.ComponentModel.Win32Exception] {
        # Ignore access errors when inspecting other processes.
    }
}

if (Test-Path -LiteralPath $stagingDir) {
    Remove-Item -LiteralPath $stagingDir -Recurse -Force
}

$publishArgs = @(
    "publish", $projectPath,
    "-c", "Release",
    "-r", "win-x64",
    "--self-contained", "true",
    "-p:PublishSingleFile=true",
    "-p:IncludeNativeLibrariesForSelfExtract=true",
    "-p:EnableCompressionInSingleFile=true",
    "-p:PublishReadyToRun=true",
    "-p:DebugType=none",
    "-p:DebugSymbols=false",
    "-m:1",
    "-p:UseSharedCompilation=false",
    "-o", $stagingDir
)

if ($NoRestore) {
    $publishArgs += "--no-restore"
}

& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

$stagedExe = Join-Path $stagingDir "ConsoleMode.exe"
if (-not (Test-Path -LiteralPath $stagedExe)) {
    throw "Expected published executable was not found at '$stagedExe'."
}

New-Item -ItemType Directory -Path $releasesDir -Force | Out-Null
New-Item -ItemType Directory -Path $previousDir -Force | Out-Null

$savedPrevious = $false
if (Test-Path -LiteralPath $latestExe) {
    Move-Item -LiteralPath $latestExe -Destination $previousExe -Force
    $savedPrevious = $true
}

Move-Item -LiteralPath $stagedExe -Destination $latestExe -Force

if (Test-Path -LiteralPath $stagingDir) {
    Remove-Item -LiteralPath $stagingDir -Recurse -Force
}

$sizeMb = [Math]::Round((Get-Item -LiteralPath $latestExe).Length / 1MB, 2)
Write-Host "Published latest self-contained release: $latestExe ($sizeMb MB)"
if ($savedPrevious) {
    Write-Host "Backed up previous release to: $previousExe"
}
