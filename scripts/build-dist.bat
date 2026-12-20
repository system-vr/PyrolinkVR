@echo off
setlocal
cd /d "%~dp0\.."

echo == [1/4] Checking Native PC Codec ==
if not exist "codec\build\stage\pyrowave\out-ninja\libpyrowave-shared-0.dll" (
    echo Native codec missing; building via scripts\build-codec.ps1...
    powershell -ExecutionPolicy Bypass -File "scripts\build-codec.ps1"
    if errorlevel 1 (
        echo [FAIL] Native codec build failed.
        exit /b 1
    )
) else (
    echo Native codec already built; skipping.
)

echo == [2/4] Building Android APK ==
powershell -ExecutionPolicy Bypass -File "scripts\build-client.ps1"
if errorlevel 1 (
    echo [FAIL] Android APK build failed.
    exit /b 1
)

echo == [3/4] Building SteamVR Driver ==
powershell -ExecutionPolicy Bypass -File "scripts\build-driver.ps1"
if errorlevel 1 (
    echo [FAIL] SteamVR driver build failed.
    exit /b 1
)

echo == [4/4] Building Windows Installer ==
powershell -ExecutionPolicy Bypass -File "scripts\build-installer.ps1" -RequireAdb
if errorlevel 1 (
    echo [FAIL] Windows installer build failed.
    exit /b 1
)

echo.
echo [OK] APK and Windows installer are ready in dist\
endlocal
```[cite: 33]

*(If you ever edit the codec C++/shader patches and want to force a codec rebuild, just run `.\scripts\build-codec.ps1` once or delete `codec\build\stage\pyrowave\out-ninja\libpyrowave-shared-0.dll` before running `build-dist.bat`.)*