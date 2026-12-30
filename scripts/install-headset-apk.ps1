# Installs or updates the PyrolinkVR Android headset client over USB (ADB).
#
# Can be invoked by the Windows installer's Finish page or run manually from
# {app}\tools\install-headset-apk.ps1 or scripts\install-headset-apk.ps1.
param(
    [string]$AppVersion = '',
    [string]$ApkPath = '',
    [switch]$Launch,
    [switch]$NoPause
)

$ErrorActionPreference = 'Stop'

function Invoke-Adb {
    param(
        [string]$Adb,
        [string[]]$Arguments,
        [switch]$IncludeStderr
    )
    $prevEap = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        if ($IncludeStderr) {
            return & $Adb @Arguments 2>&1 | ForEach-Object { "$_" }
        }
        return & $Adb @Arguments 2>$null
    } finally {
        $ErrorActionPreference = $prevEap
    }
}

function Resolve-Adb {
    $candidates = @(
        (Join-Path $PSScriptRoot 'adb.exe'),
        (Join-Path (Split-Path -Parent $PSScriptRoot) 'tools\adb.exe'),
        (Join-Path $env:LOCALAPPDATA 'Android\Sdk\platform-tools\adb.exe')
    )
    foreach ($c in $candidates) {
        if ($c -and (Test-Path $c)) { return $c }
    }
    $onPath = Get-Command adb.exe -ErrorAction SilentlyContinue
    if ($onPath) { return $onPath.Source }
    return $null
}

function Get-AttachedUsbDevices([string]$Adb) {
    $lines = Invoke-Adb -Adb $Adb -Arguments @('devices', '-l')
    $result = @()
    foreach ($raw in $lines) {
        if (-not $raw) { continue }; $line = $raw.Trim()
        if (-not $line -or $line.StartsWith('List of devices') -or $line.StartsWith('*')) { continue }
        $parts = $line -split '\s+'
        if ($parts.Count -lt 2) { continue }
        $model = ''
        foreach ($tok in $parts[2..($parts.Count - 1)]) {
            if ($tok -like 'model:*') { $model = $tok.Substring(6).Replace('_', ' ') }
        }
        $result += [pscustomobject]@{
            Serial = $parts[0]
            State  = $parts[1]
            Model  = if ($model) { $model } else { $parts[0] }
        }
    }
    return $result
}

function Resolve-OrDownloadApk([string]$Version, [string]$ExplicitPath) {
    if ($ExplicitPath -and (Test-Path $ExplicitPath)) { return (Resolve-Path $ExplicitPath).Path }

    $appDir = Split-Path -Parent $PSScriptRoot
    $updatesDir = Join-Path $env:LOCALAPPDATA 'PyrolinkVR\updates'
    $cleanVer = $Version.Trim().TrimStart('v', 'V')

    $searchPaths = @()
    if ($cleanVer) {
        $searchPaths += (Join-Path $appDir "client\pyrolinkvr-$cleanVer-android.apk")
        $searchPaths += (Join-Path $updatesDir "pyrolinkvr-$cleanVer-android.apk")
        $searchPaths += (Join-Path $appDir "dist\pyrolinkvr-$cleanVer-android.apk")
    }
    $searchPaths += (Join-Path $appDir 'client\pyrolinkvr-client.apk')
    foreach ($p in $searchPaths) {
        if ($p -and (Test-Path $p) -and ((Get-Item $p).Length -gt 0)) { return $p }
    }

    if (-not $cleanVer) {
        throw 'No local APK found and -AppVersion was not specified for verified GitHub download.'
    }

    $tag = "v$cleanVer"
    $apkName = "pyrolinkvr-$cleanVer-android.apk"
    $apkUrl = "https://github.com/system-vr/PyrolinkVR/releases/download/$tag/$apkName"
    $sumsUrl = "https://github.com/system-vr/PyrolinkVR/releases/download/$tag/SHA256SUMS.txt"

    New-Item -ItemType Directory -Force -Path $updatesDir | Out-Null
    $dest = Join-Path $updatesDir $apkName
    $part = "$dest.part"

    Write-Host "Fetching SHA256SUMS.txt for $tag..." -ForegroundColor Cyan
    $sums = (Invoke-WebRequest -Uri $sumsUrl -UseBasicParsing -TimeoutSec 30).Content
    $expectedHash = $null
    foreach ($rawLine in ($sums -split "`n")) {
        $l = $rawLine.Trim()
        if ($l -match '^([0-9a-fA-F]{64})\s+\*?(.+)$') {
            if ([IO.Path]::GetFileName($Matches[2].Trim()) -ieq $apkName) {
                $expectedHash = $Matches[1].ToLowerInvariant()
                break
            }
        }
    }
    if (-not $expectedHash) {
        throw "SHA256SUMS.txt for $tag does not contain a checksum for $apkName."
    }

    Write-Host "Downloading $apkName from GitHub Releases..." -ForegroundColor Cyan
    try {
        Invoke-WebRequest -Uri $apkUrl -OutFile $part -UseBasicParsing -TimeoutSec 180
        $actualHash = (Get-FileHash -Path $part -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actualHash -ne $expectedHash) {
            throw "SHA-256 mismatch for $apkName (expected $expectedHash, got $actualHash)."
        }
        Move-Item -Force $part $dest
        Write-Host "Verified SHA-256 ($($actualHash.Substring(0, 12))...)." -ForegroundColor Green
        return $dest
    } catch {
        if (Test-Path $part) { Remove-Item -Force $part -ErrorAction SilentlyContinue }
        throw
    }
}

try {
    Write-Host '=== PyrolinkVR USB Headset Installer ===' -ForegroundColor Cyan
    $adb = Resolve-Adb
    if (-not $adb) {
        throw 'adb.exe was not found. Reinstall PyrolinkVR or install Android platform-tools.'
    }

    $devices = Get-AttachedUsbDevices -Adb $adb
    if ($devices.Count -eq 0) {
        Write-Host 'No USB headset detected yet. Connect your headset with a USB cable (Developer Mode enabled)...' -ForegroundColor Yellow
        for ($i = 0; $i -lt 10 -and $devices.Count -eq 0; $i++) {
            Start-Sleep -Seconds 2
            $devices = Get-AttachedUsbDevices -Adb $adb
        }
    }
    if ($devices.Count -eq 0) {
        throw 'No USB headset found. You can install the headset app anytime later from the PyrolinkVR streamer when USB is connected.'
    }

    $unauth = $devices | Where-Object { $_.State -eq 'unauthorized' }
    $ready = $devices | Where-Object { $_.State -eq 'device' }
    if ($ready.Count -eq 0 -and $unauth.Count -gt 0) {
        Write-Host 'Headset detected, waiting for USB Debugging approval.' -ForegroundColor Yellow
        Write-Host 'Put on your headset and click "Always allow from this computer"...' -ForegroundColor Yellow
        for ($i = 0; $i -lt 15 -and $ready.Count -eq 0; $i++) {
            Start-Sleep -Seconds 2
            $devices = Get-AttachedUsbDevices -Adb $adb
            $ready = $devices | Where-Object { $_.State -eq 'device' }
        }
    }
    if ($ready.Count -eq 0) {
        throw 'USB headset was not authorized in time. Accept the USB debugging prompt inside the headset and try again.'
    }

    $apk = Resolve-OrDownloadApk -Version $AppVersion -ExplicitPath $ApkPath
    foreach ($dev in $ready) {
        Write-Host "Stopping any running PyrolinkVR app on $($dev.Model) ($($dev.Serial))..." -ForegroundColor Cyan
        $null = Invoke-Adb -Adb $adb -Arguments @('-s', $dev.Serial, 'shell', 'am', 'force-stop', 'com.pyrolinkvr.client') -IncludeStderr
        Start-Sleep -Milliseconds 500

        Write-Host "Installing $([IO.Path]::GetFileName($apk)) onto $($dev.Model) ($($dev.Serial))..." -ForegroundColor Cyan
        $installArgs = @('-s', $dev.Serial, 'install', '-r', $apk)
        $installOut = Invoke-Adb -Adb $adb -Arguments $installArgs -IncludeStderr | Out-String
        if (($LASTEXITCODE -ne 0 -or $installOut -notmatch 'Success') -and
            $installOut -notmatch 'INSTALL_FAILED_UPDATE_INCOMPATIBLE|INSTALL_FAILED_VERSION_DOWNGRADE|INSTALL_FAILED_INSUFFICIENT_STORAGE|INSTALL_PARSE_FAILED_') {
            Write-Host "Retrying APK install on $($dev.Model) after force-stop..." -ForegroundColor Yellow
            $null = Invoke-Adb -Adb $adb -Arguments @('-s', $dev.Serial, 'shell', 'am', 'force-stop', 'com.pyrolinkvr.client') -IncludeStderr
            Start-Sleep -Seconds 1
            $installOut = Invoke-Adb -Adb $adb -Arguments $installArgs -IncludeStderr | Out-String
        }
        if ($LASTEXITCODE -ne 0 -or $installOut -notmatch 'Success') {
            throw "Failed to install APK on $($dev.Model): $($installOut.Trim())"
        }
        if ($Launch) {
            Start-Sleep -Milliseconds 400
            Write-Host "Installed on $($dev.Model)! Launching PyrolinkVR..." -ForegroundColor Green
            $launchOut = Invoke-Adb -Adb $adb -Arguments @('-s', $dev.Serial, 'shell', 'am', 'start', '-S', '-n', 'com.pyrolinkvr.client/.VrActivity') -IncludeStderr | Out-String
            if ($LASTEXITCODE -ne 0 -or $launchOut -match 'Error:|Exception|SecurityException') {
                Write-Host "Installed, but auto-launch reported a warning. Open PyrolinkVR from your headset library." -ForegroundColor Yellow
            }
        } else {
            Write-Host "Installed on $($dev.Model)!" -ForegroundColor Green
        }
    }

    Write-Host ''
    Write-Host 'Headset app installation complete.' -ForegroundColor Green
} catch {
    Write-Host ''
    Write-Host "Error: $($_.Exception.Message)" -ForegroundColor Red
    if (-not $NoPause) {
        Write-Host 'Press Enter to close...' -ForegroundColor Gray
        [void](Read-Host)
    }
    exit 1
}

if (-not $NoPause) {
    Start-Sleep -Seconds 3
}
