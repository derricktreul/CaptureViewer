param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [bool]$SelfContained = $true
)

$ErrorActionPreference = "Stop"

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$projectPath = Join-Path $scriptDir "CaptureViewer\CaptureViewer.csproj"
$distDir = Join-Path $scriptDir "dist"

New-Item -ItemType Directory -Force -Path $distDir | Out-Null

Write-Host "Restoring NuGet packages..."
dotnet restore $projectPath

Write-Host "Publishing CaptureViewer ($Configuration, $Runtime, SelfContained=$SelfContained)..."
dotnet publish $projectPath `
    -c $Configuration `
    -r $Runtime `
    --self-contained $SelfContained.ToString().ToLowerInvariant() `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -o $distDir

Write-Host ""
Write-Host "Build complete:"
Write-Host (Join-Path $distDir "CaptureViewer.exe")
