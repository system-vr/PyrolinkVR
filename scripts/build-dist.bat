@echo off
setlocal
cd /d "%~dp0\.."

set "FORCE_CODEC="
if /I "%~1"=="--force-codec" set "FORCE_CODEC=-Force"

echo == [1/5] Checking Native PC Codec ==
powershell -NoProfile -ExecutionPolicy Bypass -File "scripts\ensure-codec.ps1" -Target pc %FORCE_CODEC%
if errorlevel 1 (
    echo [FAIL] Native PC codec build failed.
    exit /b 1
)

echo == [2/5] Checking Native Android Codec ==
powershell -NoProfile -ExecutionPolicy Bypass -File "scripts\ensure-codec.ps1" -Target android %FORCE_CODEC%
if errorlevel 1 (
    echo [FAIL] Native Android codec build failed.
    exit /b 1
)

echo == [3/5] Building Android APK ==
powershell -NoProfile -ExecutionPolicy Bypass -File "scripts\build-client.ps1"
if errorlevel 1 (
    echo [FAIL] Android APK build failed.
    exit /b 1
)

echo == [4/5] Building SteamVR Driver ==
powershell -NoProfile -ExecutionPolicy Bypass -File "scripts\build-driver.ps1"
if errorlevel 1 (
    echo [FAIL] SteamVR driver build failed.
    exit /b 1
)

echo == [5/5] Building Windows Installer ==
powershell -NoProfile -ExecutionPolicy Bypass -File "scripts\build-installer.ps1" -RequireAdb
if errorlevel 1 (
    echo [FAIL] Windows installer build failed.
    exit /b 1
)

echo.
echo [OK] APK and Windows installer are ready in dist\
endlocal
