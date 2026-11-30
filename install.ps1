# Osprey Relay - install / update script
#
# Installs the latest release, or updates an existing install in place. Run it again any
# time to update. Must be run from an elevated (Run as administrator) PowerShell.
#
#   Osprey Relay for M365:
#     irm https://raw.githubusercontent.com/thezigpc/OspreyRelay/main/install.ps1 | iex
#
#   Osprey Relay for Workspace (or -Product Both):
#     & ([scriptblock]::Create((irm https://raw.githubusercontent.com/thezigpc/OspreyRelay/main/install.ps1))) -Product Workspace
#
#   Osprey Relay Edge (on-premises: folders, smarthost, fax):
#     & ([scriptblock]::Create((irm https://raw.githubusercontent.com/thezigpc/OspreyRelay/main/install.ps1))) -Product Edge
#
# Every edition also gets the fax engine (libspandsp.dll, LGPL-2.1) next to its executable.
#
# What it does:
#   1. Installs the .NET 10 Desktop Runtime if it is missing.
#   2. Downloads the release executable and checks it against the release's SHA256SUMS.txt.
#   3. Stops the Windows Service and/or desktop app if running, swaps the executable
#      (the previous one is kept next to it as *.old), and starts the service again.
#   4. Adds a Start Menu shortcut.
#
# Configuration in %ProgramData% is never touched. A first-time install does not create the
# Windows Service: open the app, complete setup, then click "Install Service".
#
# Keep this file plain ASCII with no BOM so that "irm | iex" works on Windows PowerShell 5.1.

param(
    [ValidateSet('M365', 'Workspace', 'Edge', 'Both')]
    [string]$Product = 'M365',

    # Release to install, e.g. 0.2.1. Default: the latest release.
    [string]$Version = 'latest',

    # Where a first-time install goes. An existing service install is always updated where it is.
    [string]$InstallDir = (Join-Path $env:SystemDrive 'OspreyRelay'),

    # Reinstall even if the installed version already matches.
    [switch]$Force,

    # Do not install the .NET Desktop Runtime if it is missing.
    [switch]$NoRuntime,

    # Do not open the app after a first-time install.
    [switch]$NoLaunch
)

# Everything runs in a child scope so that nothing leaks into the caller's session when this
# is piped to iex (which evaluates in the caller's own scope).
$ospreyRelayInstaller = {
    param($Product, $Version, $InstallDir, $Force, $NoRuntime, $NoLaunch)

    $ErrorActionPreference = 'Stop'
    $ProgressPreference    = 'SilentlyContinue'   # Invoke-WebRequest is very slow with the progress bar on PS 5.1
    [Net.ServicePointManager]::SecurityProtocol =
        [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

    $repo       = 'thezigpc/OspreyRelay'
    $runtimeUrl = 'https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe'

    $products = @{
        M365      = @{ Name = 'Osprey Relay for M365';      Exe = 'OspreyRelay365.exe';       Service = 'OspreyRelay365';       Data = 'OspreyRelay365' }
        Workspace = @{ Name = 'Osprey Relay for Workspace'; Exe = 'OspreyRelayWorkspace.exe'; Service = 'OspreyRelayWorkspace'; Data = 'OspreyRelayWorkspace' }
        Edge      = @{ Name = 'Osprey Relay Edge';          Exe = 'OspreyRelayEdge.exe';      Service = 'OspreyRelayEdge';      Data = 'OspreyRelayEdge' }
    }

    # Fax engine shipped beside every edition (SpanDSP, LGPL-2.1, separate replaceable DLL).
    function Install-FaxEngine($baseUrl, $tempDir, $sumsPath, $targetDir) {
        $dll = Join-Path $tempDir 'libspandsp.dll'
        try { Get-File "$baseUrl/libspandsp.dll" $dll }
        catch { return }   # releases before fax support don't have it
        if ($sumsPath) {
            $expected = Get-ExpectedHash $sumsPath 'libspandsp.dll'
            $actual = (Get-FileHash $dll -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($expected -and $actual -ne $expected) { throw 'Checksum mismatch for libspandsp.dll. Nothing else was changed.' }
        }
        Copy-WithRetry $dll (Join-Path $targetDir 'libspandsp.dll')
        Unblock-File (Join-Path $targetDir 'libspandsp.dll')
        try {
            $notice = Join-Path $tempDir 'libspandsp-NOTICE.txt'
            Get-File "$baseUrl/libspandsp-NOTICE.txt" $notice
            Copy-WithRetry $notice (Join-Path $targetDir 'libspandsp-NOTICE.txt')
        } catch { }
        Write-Step 'Fax engine (libspandsp.dll) installed.'
    }

    function Write-Step($text) { Write-Host "  $text" }
    function Write-Good($text) { Write-Host "  $text" -ForegroundColor Green }
    function Write-Note($text) { Write-Host "  $text" -ForegroundColor Yellow }

    function Get-File($url, $path) {
        Invoke-WebRequest -Uri $url -OutFile $path -UseBasicParsing
    }

    # Finds the newest release tag from the redirect GitHub issues for .../releases/latest.
    function Get-LatestTag {
        $request = [Net.HttpWebRequest]::Create("https://github.com/$repo/releases/latest")
        $request.Method            = 'HEAD'
        $request.AllowAutoRedirect = $false
        $request.UserAgent         = 'OspreyRelay-Installer'
        $response = $request.GetResponse()
        try     { $location = $response.Headers['Location'] }
        finally { $response.Close() }

        if ($location -match '/releases/tag/([^/?#]+)') { return $Matches[1] }
        throw 'Could not determine the latest Osprey Relay release from GitHub. Check the internet connection, or pass -Version.'
    }

    function Test-DesktopRuntime {
        $shared = Join-Path $env:ProgramFiles 'dotnet\shared\Microsoft.WindowsDesktop.App'
        if (-not (Test-Path $shared)) { return $false }
        return [bool](Get-ChildItem $shared -Directory | Where-Object { $_.Name -like '10.*' })
    }

    function Install-DesktopRuntime($tempDir) {
        Write-Step 'Downloading the .NET 10 Desktop Runtime from Microsoft...'
        $installer = Join-Path $tempDir 'windowsdesktop-runtime-win-x64.exe'
        Get-File $runtimeUrl $installer

        $signature = Get-AuthenticodeSignature $installer
        if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') {
            throw 'The downloaded .NET runtime installer is not validly signed by Microsoft. Nothing was installed.'
        }

        Write-Step 'Installing the .NET 10 Desktop Runtime (this can take a minute)...'
        $process = Start-Process $installer -ArgumentList '/install', '/quiet', '/norestart' -Wait -PassThru
        if ($process.ExitCode -notin 0, 3010, 1641) {
            throw "The .NET runtime installer failed with exit code $($process.ExitCode)."
        }
        if (-not (Test-DesktopRuntime)) {
            throw 'The .NET runtime installer finished but the runtime was not found afterwards.'
        }
        Write-Good '.NET 10 Desktop Runtime installed.'
        if ($process.ExitCode -ne 0) { Write-Note 'Windows reports a restart is needed to finish the runtime install.' }
    }

    # Returns the executable path the Windows Service is registered with, or $null.
    function Get-ServiceExePath($serviceName) {
        $key = "HKLM:\SYSTEM\CurrentControlSet\Services\$serviceName"
        if (-not (Test-Path $key)) { return $null }
        $imagePath = (Get-ItemProperty $key).ImagePath
        if ($imagePath -match '^\s*"([^"]+)"') { return $Matches[1] }
        if ($imagePath -match '^\s*(.+?\.exe)') { return $Matches[1] }
        return $null
    }

    function Get-FileVersionText($path) {
        if (-not (Test-Path $path)) { return $null }
        return (Get-Item $path).VersionInfo.FileVersion
    }

    # Looks up the expected hash for $fileName in a "hash  filename" checksum file.
    function Get-ExpectedHash($sumsPath, $fileName) {
        foreach ($line in Get-Content $sumsPath) {
            if ($line -match '^\s*([0-9a-fA-F]{64})\s+\*?(.+?)\s*$' -and $Matches[2] -eq $fileName) {
                return $Matches[1].ToLowerInvariant()
            }
        }
        return $null
    }

    function Copy-WithRetry($source, $destination) {
        for ($attempt = 1; $attempt -le 10; $attempt++) {
            try {
                Copy-Item $source $destination -Force
                return
            }
            catch {
                if ($attempt -eq 10) { throw }
                Start-Sleep -Seconds 1   # the old process can hold the file for a moment after exiting
            }
        }
    }

    function Install-Product($p, $baseUrl, $tempDir, $sumsPath) {
        Write-Host ''
        Write-Host $p.Name -ForegroundColor Cyan

        # Where does it go? An existing service install is updated where it already lives.
        $serviceExe = Get-ServiceExePath $p.Service
        $service    = Get-Service -Name $p.Service -ErrorAction SilentlyContinue
        if ($serviceExe) { $target = $serviceExe }
        else             { $target = Join-Path $InstallDir $p.Exe }
        $isUpdate = Test-Path $target

        Write-Step "Downloading $($p.Exe)..."
        $download = Join-Path $tempDir $p.Exe
        try { Get-File "$baseUrl/$($p.Exe)" $download }
        catch {
            throw "Could not download $baseUrl/$($p.Exe) - check the version number and the internet connection. ($($_.Exception.Message))"
        }

        if ($sumsPath) {
            $expected = Get-ExpectedHash $sumsPath $p.Exe
            if (-not $expected) { throw "SHA256SUMS.txt in this release has no entry for $($p.Exe)." }
            $actual = (Get-FileHash $download -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($actual -ne $expected) {
                throw "Checksum mismatch for $($p.Exe) - the download is corrupt or incomplete. Nothing was changed."
            }
            Write-Step 'Checksum verified.'
        }

        $newVersion = Get-FileVersionText $download
        $oldVersion = Get-FileVersionText $target

        if ($isUpdate -and $oldVersion -eq $newVersion -and -not $Force) {
            Write-Good "Already up to date (version $newVersion) at $target"
            return
        }

        # Stop whatever is using the executable.
        $serviceWasRunning = $false
        if ($service -and $service.Status -ne 'Stopped') {
            $serviceWasRunning = $true
            Write-Step "Stopping the $($p.Service) service..."
            Stop-Service -Name $p.Service -Force
            (Get-Service -Name $p.Service).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
        }

        $mySession = (Get-Process -Id $PID).SessionId
        $relaunchApp = $false
        $appWasRunning = $false
        $processName = [IO.Path]::GetFileNameWithoutExtension($p.Exe)
        foreach ($running in @(Get-Process -Name $processName -ErrorAction SilentlyContinue)) {
            $appWasRunning = $true
            if ($running.SessionId -eq $mySession) { $relaunchApp = $true }
            Write-Step 'Closing the desktop app...'
            Stop-Process -Id $running.Id -Force
            try { $running.WaitForExit(10000) | Out-Null } catch { }
        }

        # Swap the executable, keeping the previous one for rollback.
        $targetDir = Split-Path $target -Parent
        if (-not (Test-Path $targetDir)) {
            New-Item -ItemType Directory -Path $targetDir -Force | Out-Null

            # A new folder in the root of the drive inherits write access for ordinary users.
            # The service runs this executable as SYSTEM, so only administrators may change it:
            # Administrators and SYSTEM get full control, Users get read and run.
            # (Only done for a folder this script creates; an existing folder is left as it is.)
            & icacls.exe $targetDir /inheritance:r /grant:r '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX' | Out-Null
            if ($LASTEXITCODE -ne 0) { Write-Note "Could not restrict permissions on $targetDir - check that only administrators can write to it." }
        }
        if ($isUpdate) { Copy-WithRetry $target "$target.old" }
        Copy-WithRetry $download $target
        Unblock-File $target
        Install-FaxEngine $baseUrl $tempDir $sumsPath $targetDir

        if ($isUpdate) { Write-Good "Updated $oldVersion -> $newVersion at $target" }
        else           { Write-Good "Installed version $newVersion to $target" }

        # Start Menu shortcut (all users).
        try {
            $shortcutPath = Join-Path $env:ProgramData "Microsoft\Windows\Start Menu\Programs\$($p.Name).lnk"
            $shell    = New-Object -ComObject WScript.Shell
            $shortcut = $shell.CreateShortcut($shortcutPath)
            $shortcut.TargetPath       = $target
            $shortcut.WorkingDirectory = $targetDir
            $shortcut.Description      = $p.Name
            $shortcut.Save()
        }
        catch { Write-Note "Could not create the Start Menu shortcut: $($_.Exception.Message)" }

        if ($service) {
            # Make sure the service restarts itself after a crash (older installs did not set this).
            & sc.exe failure $p.Service reset= 86400 actions= restart/60000/restart/60000/restart/300000 | Out-Null

            if ($serviceWasRunning) {
                Write-Step "Starting the $($p.Service) service..."
                try {
                    Start-Service -Name $p.Service
                    (Get-Service -Name $p.Service).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
                    Write-Good 'Service is running.'
                }
                catch {
                    $logPath = Join-Path $env:ProgramData "$($p.Data)\relay.log"
                    Write-Note "The service did not start: $($_.Exception.Message)"
                    Write-Note "Check $logPath and the Windows Application event log."
                    Write-Note "To roll back: stop the service, replace $target with $target.old, start the service."
                }
            }
            else {
                Write-Note 'The service was not running before the update, so it was left stopped.'
            }
        }

        $interactive = [Environment]::UserInteractive
        if ($relaunchApp -and $interactive) {
            Start-Process $target
            Write-Step 'Desktop app reopened.'
        }
        elseif ($appWasRunning -and -not $service) {
            Write-Note 'The desktop app was closed for the update and is not running as a service.'
            Write-Note 'The relay is stopped until someone opens the app again.'
        }
        elseif (-not $isUpdate) {
            Write-Step "Next: open '$($p.Name)' from the Start Menu, complete setup, then click Install Service."
            if ($interactive -and -not $NoLaunch) { Start-Process $target }
        }
    }

    # ---- main ----------------------------------------------------------------------------

    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $isAdmin  = ([Security.Principal.WindowsPrincipal]$identity).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $isAdmin) {
        throw 'Osprey Relay install needs administrator rights. Open PowerShell with "Run as administrator" and run the same command again.'
    }
    if (-not [Environment]::Is64BitOperatingSystem) {
        throw 'Osprey Relay requires 64-bit Windows.'
    }

    Write-Host ''
    Write-Host 'Osprey Relay installer' -ForegroundColor Cyan

    # Resolve "latest" to one specific tag first and download everything from that tag, so the
    # executables and the checksum file always come from the same release. (Fetching each file
    # through .../releases/latest/download/ can mix releases for a few minutes after a publish.)
    if ($Version -eq 'latest') { $tag = Get-LatestTag }
    else                       { $tag = 'v' + $Version.TrimStart('v') }
    $baseUrl = "https://github.com/$repo/releases/download/$tag"
    Write-Step "Release: $tag"

    $tempDir = Join-Path ([IO.Path]::GetTempPath()) ("OspreyRelayInstall-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $tempDir | Out-Null

    try {
        if (Test-DesktopRuntime) {
            Write-Step '.NET 10 Desktop Runtime: found.'
        }
        elseif ($NoRuntime) {
            Write-Note '.NET 10 Desktop Runtime is missing (-NoRuntime given). The app will not start until it is installed:'
            Write-Note '  https://dotnet.microsoft.com/download/dotnet/10.0'
        }
        else {
            Install-DesktopRuntime $tempDir
        }

        # Releases from v0.2.1 on publish checksums; older ones do not.
        $sumsPath = Join-Path $tempDir 'SHA256SUMS.txt'
        try { Get-File "$baseUrl/SHA256SUMS.txt" $sumsPath }
        catch {
            $sumsPath = $null
            Write-Note 'This release has no SHA256SUMS.txt - downloads will not be checksum-verified.'
        }

        if ($Product -eq 'Both') { $selected = 'M365', 'Workspace' } else { $selected = @($Product) }
        foreach ($key in $selected) { Install-Product $products[$key] $baseUrl $tempDir $sumsPath }

        Write-Host ''
        Write-Host '  Done. Run the same command again any time to update.' -ForegroundColor Green
        Write-Host ''
    }
    finally {
        Remove-Item $tempDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

& $ospreyRelayInstaller $Product $Version $InstallDir $Force $NoRuntime $NoLaunch
