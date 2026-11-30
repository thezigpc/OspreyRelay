#!/usr/bin/env pwsh
# Builds both Osprey Relay products as framework-dependent single-file executables for Windows x64.
# Requires .NET 10 Desktop Runtime on the target machine.
# Output: .\publish\OspreyRelay365.exe
#         .\publish\OspreyRelayWorkspace.exe
#         .\publish\SHA256SUMS.txt        (upload with the executables - install.ps1 verifies against it)
#         .\publish\check-runtime.ps1

$ErrorActionPreference = "Stop"
$ok = $true
$exeNames = @("OspreyRelay365.exe", "OspreyRelayWorkspace.exe", "OspreyRelayEdge.exe")
$nativeDll = "external\FaxRouter\native\out\bin\libspandsp.dll"

Write-Host ""
Write-Host "=== Osprey Relay for M365 ===" -ForegroundColor Cyan
dotnet publish src\OspreyRelay.App\OspreyRelay.App.csproj `
  -c Release `
  -r win-x64 `
  --self-contained false `
  -p:PublishSingleFile=true `
  -p:DebugType=embedded `
  -o publish

if ($LASTEXITCODE -ne 0) { $ok = $false; Write-Error "M365 publish failed." }

Write-Host ""
Write-Host "=== Osprey Relay for Workspace ===" -ForegroundColor Cyan
dotnet publish src\OspreyRelay.WorkspaceApp\OspreyRelay.WorkspaceApp.csproj `
  -c Release `
  -r win-x64 `
  --self-contained false `
  -p:PublishSingleFile=true `
  -p:DebugType=embedded `
  -o publish

if ($LASTEXITCODE -ne 0) { $ok = $false; Write-Error "Workspace publish failed." }

Write-Host ""
Write-Host "=== Osprey Relay Edge ===" -ForegroundColor Cyan
dotnet publish src\OspreyRelay.EdgeApp\OspreyRelay.EdgeApp.csproj `
  -c Release `
  -r win-x64 `
  --self-contained false `
  -p:PublishSingleFile=true `
  -p:DebugType=embedded `
  -o publish

if ($LASTEXITCODE -ne 0) { $ok = $false; Write-Error "Edge publish failed." }

# Fax engine (every edition): SpanDSP, LGPL-2.1, shipped as a separate, replaceable DLL.
Write-Host ""
Write-Host "=== Fax engine (libspandsp.dll) ===" -ForegroundColor Cyan
if (-not (Test-Path $nativeDll)) {
    Write-Host "Building SpanDSP from the pinned FaxRouter submodule (needs VS 2022 C++ tools and CMake)..."
    git submodule update --init external/FaxRouter
    & powershell -NoProfile -ExecutionPolicy Bypass -File external\FaxRouter\native\build\build.ps1
}
if (Test-Path $nativeDll) {
    Copy-Item $nativeDll "publish\libspandsp.dll" -Force
    Copy-Item "docs\fax\libspandsp-NOTICE.txt" "publish\libspandsp-NOTICE.txt" -Force
    $exeNames += "libspandsp.dll"
} else {
    $ok = $false
    Write-Error "libspandsp.dll is missing, so fax would not work. Build it with external\FaxRouter\native\build\build.ps1."
}

if ($ok) {
    if (Test-Path "check-runtime.ps1") {
        Copy-Item "check-runtime.ps1" "publish\check-runtime.ps1" -Force
    }

    # Checksums in the standard "hash  filename" format (LF line endings, no BOM).
    $sums = foreach ($name in $exeNames) {
        $hash = (Get-FileHash "publish\$name" -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $name"
    }
    [IO.File]::WriteAllText(
        (Join-Path (Resolve-Path "publish") "SHA256SUMS.txt"),
        (($sums -join "`n") + "`n"),
        (New-Object Text.UTF8Encoding $false))

    Write-Host ""
    Write-Host "Published artifacts:" -ForegroundColor Green
    foreach ($name in $exeNames) {
        $f = Get-Item "publish\$name" -ErrorAction SilentlyContinue
        if ($f) {
            Write-Host "  $($f.Name)   $([math]::Round($f.Length/1MB,1)) MB   v$($f.VersionInfo.FileVersion)"
        }
    }
    Write-Host "  SHA256SUMS.txt"
    Write-Host ""
    Write-Host "To release: upload the executables, libspandsp.dll, libspandsp-NOTICE.txt AND SHA256SUMS.txt." -ForegroundColor Yellow
    Write-Host "NOTE: Target machine needs .NET 10 Desktop Runtime (install.ps1 installs it automatically)." -ForegroundColor Yellow
}
