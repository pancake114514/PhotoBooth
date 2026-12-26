param(
    [string]$Version = "2.0.0",
    [switch]$SelfContained = $true
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$pubDir = Join-Path $root "publish\win-x64"
$distDir = Join-Path $root "dist"

New-Item -ItemType Directory -Force -Path $distDir | Out-Null
if (Test-Path $pubDir) { Remove-Item -Recurse -Force $pubDir }

Write-Host "[1/3] Publishing PhotoBooth ($Version, win-x64, SelfContained=$SelfContained)..."
dotnet publish (Join-Path $root "src\PhotoBooth.App\PhotoBooth.App.csproj") `
    -c Release `
    -r win-x64 `
    --self-contained:$SelfContained `
    -p:Version=$Version `
    -p:PublishReadyToRun=true `
    -o $pubDir

if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "[2/3] Creating portable zip..."
$zipPath = Join-Path $distDir "photobooth-$Version-win-x64-portable.zip"
if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
Compress-Archive -Path (Join-Path $pubDir "*") -DestinationPath $zipPath -CompressionLevel Optimal
Write-Host "Portable zip created: $zipPath"

Write-Host "[3/3] Checking Inno Setup (iscc) for Windows installer..."
$isccPath = (Get-Command iscc -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -First 1)
if (-not $isccPath) {
    $defaultIscc = "C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
    if (Test-Path $defaultIscc) { $isccPath = $defaultIscc }
}
if ($isccPath) {
    & $isccPath "/DMyAppVersion=$Version" (Join-Path $root "installer\PhotoBooth.iss")
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
} else {
    Write-Host "Inno Setup (iscc) not installed locally; skipped .exe setup generation (CI will build it)."
}
