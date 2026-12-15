@echo off
setlocal
cd /d "%~dp0\.."

echo == [1/3] Building Android APK ==
powershell -ExecutionPolicy Bypass -File "scripts\build-client.ps1"
if errorlevel 1 (
    echo [FAIL] Android APK build failed.
    exit /b 1
)

echo == [2/3] Building SteamVR Driver ==
powershell -ExecutionPolicy Bypass -File "scripts\build-driver.ps1"
if errorlevel 1 (
    echo [FAIL] SteamVR driver build failed.
    exit /b 1
)

echo == [3/3] Building Windows Installer ==
powershell -ExecutionPolicy Bypass -File "scripts\build-installer.ps1" -RequireAdb
if errorlevel 1 (
    echo [FAIL] Windows installer build failed.
    exit /b 1
)

echo.
echo [OK] APK and Windows installer are ready in dist\
endlocal
