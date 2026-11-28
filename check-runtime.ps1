#!/usr/bin/env pwsh
# Checks whether the .NET 10 Desktop Runtime (x64) is installed on this machine.
# Run this on the target PC before deploying Osprey Relay by hand.
# (install.ps1 does this check, and installs the runtime, automatically.)

$requiredMajor = 10
$downloadUrl   = "https://dotnet.microsoft.com/download/dotnet/10.0"

Write-Host ""
Write-Host "Osprey Relay - Runtime Check" -ForegroundColor Cyan
Write-Host "---------------------------------------------"

# Look on disk rather than calling 'dotnet --list-runtimes': the dotnet command is not on
# PATH on machines that only have the Desktop Runtime installed.
$installed = $null
$shared = Join-Path $env:ProgramFiles "dotnet\shared\Microsoft.WindowsDesktop.App"
if (Test-Path $shared) {
    $installed = Get-ChildItem $shared -Directory |
        Where-Object { $_.Name -match '^\d+\.\d+\.\d+$' } |
        ForEach-Object { [version]$_.Name } |
        Where-Object { $_.Major -eq $requiredMajor } |
        Sort-Object -Descending |
        Select-Object -First 1
}

if ($installed) {
    Write-Host ""
    Write-Host "  OK  .NET $installed Desktop Runtime is installed." -ForegroundColor Green
    Write-Host ""
    Write-Host "  Osprey Relay should run on this machine."
} else {
    Write-Host ""
    Write-Host "  MISSING  .NET $requiredMajor Desktop Runtime (x64) was not found." -ForegroundColor Red
    Write-Host ""
    Write-Host "  Download and install it from:" -ForegroundColor Yellow
    Write-Host "  $downloadUrl" -ForegroundColor Yellow
    Write-Host ""

    if ([Environment]::UserInteractive) {
        $answer = Read-Host "  Open the download page now? [Y/N]"
        if ($answer -match "^[Yy]") {
            Start-Process $downloadUrl
        }
    }
}

Write-Host ""
