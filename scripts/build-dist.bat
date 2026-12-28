@echo off
setlocal
cd /d "%~dp0\.."

set "FORCE_CODEC="
if /I "%~1"=="--force-codec" set "FORCE_CODEC=-Force"

echo == [1/6] Checking Native PC Codec ==
powershell -NoProfile -ExecutionPolicy Bypass -File "scripts\ensure-codec.ps1" -Target pc %FORCE_CODEC%
if errorlevel 1 (
    echo [FAIL] Native PC codec build failed.
    exit /b 1
)

echo == [2/6] Building Native PC Hardware Codec (H.264 / HEVC / AV1) ==
powershell -NoProfile -ExecutionPolicy Bypass -File "scripts\build-hwcodec.ps1"
if errorlevel 1 (
    echo [FAIL] Native PC hardware codec build failed.
    exit /b 1
)

echo == [3/6] Checking Native Android Codec ==
powershell -NoProfile -ExecutionPolicy Bypass -File "scripts\ensure-codec.ps1" -Target android %FORCE_CODEC%
if errorlevel 1 (
    echo [FAIL] Native Android codec build failed.
    exit /b 1
)

echo == [4/6] Building Android APK ==
powershell -NoProfile -ExecutionPolicy Bypass -File "scripts\build-client.ps1"
if errorlevel 1 (
    echo [FAIL] Android APK build failed.
    exit /b 1
)

echo == [5/6] Building SteamVR Driver ==
powershell -NoProfile -ExecutionPolicy Bypass -File "scripts\build-driver.ps1"
if errorlevel 1 (
    echo [FAIL] SteamVR driver build failed.
    exit /b 1
)

echo == [6/6] Building Windows Installer ==
powershell -NoProfile -ExecutionPolicy Bypass -File "scripts\build-installer.ps1" -RequireAdb
if errorlevel 1 (
    echo [FAIL] Windows installer build failed.
    exit /b 1
)

echo.
echo [OK] APK and Windows installer are ready in dist\
endlocal
