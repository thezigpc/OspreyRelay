#!/usr/bin/env pwsh
# Builds both Osprey Relay products as framework-dependent single-file executables for Windows x64.
# Requires .NET 10 Desktop Runtime on the target machine.
# Output: .\publish\OspreyRelay365.exe
#         .\publish\OspreyRelayWorkspace.exe
#         .\publish\SHA256SUMS.txt        (upload with the executables - install.ps1 verifies against it)
#         .\publish\check-runtime.ps1

$ErrorActionPreference = "Stop"
$ok = $true
$exeNames = @("OspreyRelay365.exe", "OspreyRelayWorkspace.exe")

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
    Write-Host "To release: upload both executables AND SHA256SUMS.txt to the GitHub release." -ForegroundColor Yellow
    Write-Host "NOTE: Target machine needs .NET 10 Desktop Runtime (install.ps1 installs it automatically)." -ForegroundColor Yellow
}
