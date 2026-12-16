@echo off
setlocal EnableExtensions EnableDelayedExpansion

:: ============================================================================
:: PyrolinkVR Local GitHub CI Runner (Windows) -- v2
:: Mirrors .github/workflows/ci.yml BOTH directly (no `act` required) and via
:: `nektos/act`.
::
:: Usage:
::   Double-click or run with no arguments for an interactive menu, or pass:
::
::   --- Direct modes (NO `act` required) ---
::     run-github-ci-local.bat windows-direct    - Fast Windows gate (ci-local.ps1 + driver + overlay)
::     run-github-ci-local.bat schema-direct     - Schema freshness + doc/vendor/workflow checks (flatc + git diff)
::     run-github-ci-local.bat linux-direct      - Linux CI via Docker (scripts\test-linux-docker.ps1)
::     run-github-ci-local.bat android-direct    - Android APK build via NDK (scripts\build-client.ps1)
::     run-github-ci-local.bat steamframe-direct - Steam Frame ARM64 via Docker (scripts\build-frame-docker.ps1)
::     run-github-ci-local.bat all-direct        - Schema + Windows + Linux (Docker) + Android (no `act`)
::
::   --- `act` modes (requires nektos/act) ---
::     run-github-ci-local.bat act-windows       - ci.yml: schema-freshness + tests (-P windows-latest=-self-hosted)
::     run-github-ci-local.bat act-linux         - ci.yml: linux job in Docker via act
::     run-github-ci-local.bat act-android       - ci.yml: android job in Docker via act
::     run-github-ci-local.bat act-steamframe    - ci.yml: steamframe-arm64 job in Docker (QEMU arm64) via act
::     run-github-ci-local.bat act-all           - ci.yml: schema-freshness + tests + linux + android via act
::     run-github-ci-local.bat list              - List all jobs in .github/workflows/ci.yml via act -l
::
::   Aliases kept from v1: fast (=windows-direct), windows (=act-windows),
::   linux (=act-linux), android (=act-android), steamframe (=act-steamframe), all (=act-all)
:: ============================================================================

title PyrolinkVR Local GitHub CI Runner

set "WORKFLOW=.github/workflows/ci.yml"
set "LINUX_IMAGE=catthehacker/ubuntu:act-latest"
set "ARTIFACT_DIR=%TEMP%\pyrolinkvr-act-artifacts"
set "INTERACTIVE=0"
set "EXIT_CODE=0"

:: Locate repository root (CWD -> script directory -> script parent directory)
set "REPO_ROOT="
if exist "%CD%\.github\workflows\ci.yml" (
    set "REPO_ROOT=%CD%"
) else if exist "%~dp0.github\workflows\ci.yml" (
    set "REPO_ROOT=%~dp0"
) else if exist "%~dp0..\.github\workflows\ci.yml" (
    for %%I in ("%~dp0..") do set "REPO_ROOT=%%~fI"
)

if not defined REPO_ROOT (
    echo [ERROR] Could not locate .github\workflows\ci.yml.
    echo         Place this script in the PyrolinkVR repo root ^(or scripts\^) and run it from there.
    set "EXIT_CODE=1"
    goto :finish_pause
)

:: Strip trailing backslash if present
if "%REPO_ROOT:~-1%"=="\" set "REPO_ROOT=%REPO_ROOT:~0,-1%"

pushd "%REPO_ROOT%"
if errorlevel 1 (
    echo [ERROR] Failed to switch to repository root: "%REPO_ROOT%"
    set "EXIT_CODE=1"
    goto :finish_pause
)

set "MODE=%~1"
if "%MODE%"=="" (
    set "INTERACTIVE=1"
    goto :menu
)

goto :dispatch

:menu
cls
echo ============================================================================
echo   PyrolinkVR Local GitHub CI Runner ^(v2^)
echo   Repo: %REPO_ROOT%
echo ============================================================================
echo.
echo   --- DIRECT ^(NO `act` REQUIRED^) ---
echo   1. Windows CI Gate       ^(ci-local.ps1 + driver + overlay^)
echo   2. Schema Freshness      ^(doc/vendor/workflow checks + flatc + git diff^)
echo   3. Linux CI ^(Docker^)     ^(scripts\test-linux-docker.ps1^)
echo   4. Android APK ^(Local^)   ^(scripts\build-client.ps1 + VERSION check^)
echo   5. Steam Frame ^(Docker^)  ^(scripts\build-frame-docker.ps1, SteamRT4 arm64^)
echo   6. Full Direct Suite     ^(Schema + Windows + Linux Docker + Android + Steam Frame ARM64^)
echo.
echo   --- VIA `act` ^(EXACT WORKFLOW YAML EXECUTION^) ---
echo   7. Windows CI via act    ^(ci.yml: schema-freshness + tests, -self-hosted^)
echo   8. Linux CI via act      ^(ci.yml: linux, Docker^)
echo   9. Android CI via act    ^(ci.yml: android, Docker^)
echo  10. Steam Frame via act   ^(ci.yml: steamframe-arm64, Docker QEMU arm64^)
echo  11. Full Suite via act    ^(schema-freshness + tests + linux + android^)
echo  12. List ci.yml Jobs      ^(act -l^)
echo.
echo   Q. Quit
echo.
set /p "CHOICE=Select an option [1-12, Q]: "
if /i "%CHOICE%"=="1" set "MODE=windows-direct" & goto :dispatch
if /i "%CHOICE%"=="2" set "MODE=schema-direct" & goto :dispatch
if /i "%CHOICE%"=="3" set "MODE=linux-direct" & goto :dispatch
if /i "%CHOICE%"=="4" set "MODE=android-direct" & goto :dispatch
if /i "%CHOICE%"=="5" set "MODE=steamframe-direct" & goto :dispatch
if /i "%CHOICE%"=="6" set "MODE=all-direct" & goto :dispatch
if /i "%CHOICE%"=="7" set "MODE=act-windows" & goto :dispatch
if /i "%CHOICE%"=="8" set "MODE=act-linux" & goto :dispatch
if /i "%CHOICE%"=="9" set "MODE=act-android" & goto :dispatch
if /i "%CHOICE%"=="10" set "MODE=act-steamframe" & goto :dispatch
if /i "%CHOICE%"=="11" set "MODE=act-all" & goto :dispatch
if /i "%CHOICE%"=="12" set "MODE=list" & goto :dispatch
if /i "%CHOICE%"=="q" goto :cleanup
echo.
echo Invalid selection: "%CHOICE%"
timeout /t 2 >nul
goto :menu

:dispatch
:: Direct (no act) modes
if /i "%MODE%"=="windows-direct" goto :run_windows_direct
if /i "%MODE%"=="fast" goto :run_windows_direct
if /i "%MODE%"=="schema-direct" goto :run_schema_direct
if /i "%MODE%"=="linux-direct" goto :run_linux_direct
if /i "%MODE%"=="android-direct" goto :run_android_direct
if /i "%MODE%"=="steamframe-direct" goto :run_steamframe_direct
if /i "%MODE%"=="all-direct" goto :run_all_direct

:: act modes
if /i "%MODE%"=="act-windows" goto :run_act_windows
if /i "%MODE%"=="windows" goto :run_act_windows
if /i "%MODE%"=="act-linux" goto :run_act_linux
if /i "%MODE%"=="linux" goto :run_act_linux
if /i "%MODE%"=="act-android" goto :run_act_android
if /i "%MODE%"=="android" goto :run_act_android
if /i "%MODE%"=="act-steamframe" goto :run_act_steamframe
if /i "%MODE%"=="steamframe" goto :run_act_steamframe
if /i "%MODE%"=="act-all" goto :run_act_all
if /i "%MODE%"=="all" goto :run_act_all
if /i "%MODE%"=="list" goto :run_list

echo [ERROR] Unknown mode: "%MODE%"
echo Direct modes ^(no act^): windows-direct, schema-direct, linux-direct, android-direct, steamframe-direct, all-direct
echo act modes:             act-windows, act-linux, act-android, act-steamframe, act-all, list
set "EXIT_CODE=1"
goto :cleanup

:: ============================================================================
:: DIRECT MODES (NO `act` REQUIRED)
:: ============================================================================

:run_windows_direct
call :step_windows_direct || goto :cleanup
echo.
echo [PASS] Direct Windows CI gate completed successfully.
goto :cleanup

:run_schema_direct
call :step_schema_direct || goto :cleanup
echo.
echo [PASS] Direct schema-freshness checks passed.
goto :cleanup

:run_linux_direct
call :step_linux_direct || goto :cleanup
echo.
echo [PASS] Direct Linux Docker CI passed.
goto :cleanup

:run_android_direct
call :step_android_direct || goto :cleanup
echo.
echo [PASS] Direct Android APK build passed.
goto :cleanup

:run_steamframe_direct
call :step_steamframe_direct || goto :cleanup
echo.
echo [PASS] Direct Steam Frame ARM64 Docker build passed.
goto :cleanup

:run_all_direct
echo.
echo == [1/5] Direct Schema Freshness ...
call :step_schema_direct || goto :cleanup

echo.
echo == [2/5] Direct Windows CI Gate ...
call :step_windows_direct || goto :cleanup

echo.
echo == [3/5] Direct Linux CI ^(Docker^)...
call :step_linux_direct || goto :cleanup

echo.
echo == [4/5] Direct Android APK Build ...
call :step_android_direct || goto :cleanup

echo.
echo == [5/5] Direct Steam Frame ARM64 ^(Docker^)...
call :step_steamframe_direct || goto :cleanup

echo.
echo [PASS] Full Direct CI Suite ^(schema + windows + linux + android + steamframe^) passed!
goto :cleanup

:: --- Direct step subroutines ---

:step_windows_direct
echo.
echo == [Direct Windows] Running scripts\ci-local.ps1 ...
powershell -NoProfile -ExecutionPolicy Bypass -File "%REPO_ROOT%\scripts\ci-local.ps1" -RebuildConformance
if errorlevel 1 (
    set "EXIT_CODE=%ERRORLEVEL%"
    echo [FAIL] scripts\ci-local.ps1 failed with exit code !EXIT_CODE!.
    exit /b !EXIT_CODE!
)

if exist "%REPO_ROOT%\scripts\build-driver.ps1" (
    echo.
    echo == [Direct Windows] Building SteamVR Driver ^(scripts\build-driver.ps1^)...
    powershell -NoProfile -ExecutionPolicy Bypass -File "%REPO_ROOT%\scripts\build-driver.ps1"
    if errorlevel 1 (
        set "EXIT_CODE=%ERRORLEVEL%"
        echo [FAIL] scripts\build-driver.ps1 failed with exit code !EXIT_CODE!.
        exit /b !EXIT_CODE!
    )
)

if exist "%REPO_ROOT%\scripts\build-overlay.ps1" (
    echo.
    echo == [Direct Windows] Building Dashboard Overlay ^(scripts\build-overlay.ps1^)...
    powershell -NoProfile -ExecutionPolicy Bypass -File "%REPO_ROOT%\scripts\build-overlay.ps1"
    if errorlevel 1 (
        set "EXIT_CODE=%ERRORLEVEL%"
        echo [FAIL] scripts\build-overlay.ps1 failed with exit code !EXIT_CODE!.
        exit /b !EXIT_CODE!
    )
)
exit /b 0

:step_schema_direct
echo.
echo == [Direct Schema] Checking internal doc links ...
powershell -NoProfile -ExecutionPolicy Bypass -File "%REPO_ROOT%\scripts\check-doc-links.ps1"
if errorlevel 1 (
    set "EXIT_CODE=%ERRORLEVEL%"
    echo [FAIL] check-doc-links.ps1 failed with exit code !EXIT_CODE!.
    exit /b !EXIT_CODE!
)

echo.
echo == [Direct Schema] Checking vendored codec integrity ...
powershell -NoProfile -ExecutionPolicy Bypass -File "%REPO_ROOT%\scripts\check-vendor-integrity.ps1"
if errorlevel 1 (
    set "EXIT_CODE=%ERRORLEVEL%"
    echo [FAIL] check-vendor-integrity.ps1 failed with exit code !EXIT_CODE!.
    exit /b !EXIT_CODE!
)

echo.
echo == [Direct Schema] Checking workflow CLI flags ...
powershell -NoProfile -ExecutionPolicy Bypass -File "%REPO_ROOT%\scripts\check-workflow-cli-flags.ps1"
if errorlevel 1 (
    set "EXIT_CODE=%ERRORLEVEL%"
    echo [FAIL] check-workflow-cli-flags.ps1 failed with exit code !EXIT_CODE!.
    exit /b !EXIT_CODE!
)

if not exist "%REPO_ROOT%\protocol\cpp\thirdparty\flatc\flatc.exe" (
    echo [ERROR] flatc.exe not found at protocol\cpp\thirdparty\flatc\flatc.exe
    set "EXIT_CODE=1"
    exit /b 1
)

set "SCHEMA_TMP=%TEMP%\pyrolinkvr-schema-check"
if exist "%SCHEMA_TMP%" rmdir /s /q "%SCHEMA_TMP%"
mkdir "%SCHEMA_TMP%\cpp" "%SCHEMA_TMP%\csharp"

echo.
echo == [Direct Schema] Verifying C++ FlatBuffers bindings match protocol/schema/pyrolinkvr.fbs ...
"%REPO_ROOT%\protocol\cpp\thirdparty\flatc\flatc.exe" --cpp --scoped-enums -o "%SCHEMA_TMP%\cpp" protocol/schema/pyrolinkvr.fbs
if errorlevel 1 (
    set "EXIT_CODE=%ERRORLEVEL%"
    rmdir /s /q "%SCHEMA_TMP%" 2>nul
    echo [FAIL] flatc --cpp failed with exit code !EXIT_CODE!.
    exit /b !EXIT_CODE!
)
git diff --no-index --exit-code -- "%REPO_ROOT%\protocol\cpp\conformance\generated\pyrolinkvr_generated.h" "%SCHEMA_TMP%\cpp\pyrolinkvr_generated.h"
if errorlevel 1 (
    set "EXIT_CODE=%ERRORLEVEL%"
    rmdir /s /q "%SCHEMA_TMP%" 2>nul
    echo [FAIL] Generated C++ FlatBuffers bindings are out of date with protocol/schema/pyrolinkvr.fbs.
    exit /b !EXIT_CODE!
)

echo.
echo == [Direct Schema] Verifying C# FlatBuffers bindings match protocol/schema/pyrolinkvr.fbs ...
"%REPO_ROOT%\protocol\cpp\thirdparty\flatc\flatc.exe" --csharp -o "%SCHEMA_TMP%\csharp" protocol/schema/pyrolinkvr.fbs
if errorlevel 1 (
    set "EXIT_CODE=%ERRORLEVEL%"
    rmdir /s /q "%SCHEMA_TMP%" 2>nul
    echo [FAIL] flatc --csharp failed with exit code !EXIT_CODE!.
    exit /b !EXIT_CODE!
)
git diff --no-index --exit-code -- "%REPO_ROOT%\protocol\csharp\PyrolinkVR.Protocol\PyrolinkVR\Protocol" "%SCHEMA_TMP%\csharp\PyrolinkVR\Protocol"
if errorlevel 1 (
    set "EXIT_CODE=%ERRORLEVEL%"
    rmdir /s /q "%SCHEMA_TMP%" 2>nul
    echo [FAIL] Generated C# FlatBuffers bindings are out of date with protocol/schema/pyrolinkvr.fbs.
    exit /b !EXIT_CODE!
)
rmdir /s /q "%SCHEMA_TMP%" 2>nul
exit /b 0

:step_linux_direct
call :require_docker || exit /b 1
if not exist "%REPO_ROOT%\scripts\test-linux-docker.ps1" (
    echo [ERROR] scripts\test-linux-docker.ps1 not found.
    set "EXIT_CODE=1"
    exit /b 1
)
echo.
echo == [Direct Linux] Running scripts\test-linux-docker.ps1 ...
powershell -NoProfile -ExecutionPolicy Bypass -File "%REPO_ROOT%\scripts\test-linux-docker.ps1"
if errorlevel 1 (
    set "EXIT_CODE=%ERRORLEVEL%"
    echo [FAIL] scripts\test-linux-docker.ps1 failed with exit code !EXIT_CODE!.
    exit /b !EXIT_CODE!
)
exit /b 0

:step_android_direct
if not exist "%REPO_ROOT%\codec\build\android-arm64\libpyrowave-shared-0.so" (
    if exist "%REPO_ROOT%\scripts\build-codec-android.ps1" (
        echo.
        echo == [Direct Android] Building Android arm64 native codec ^(scripts\build-codec-android.ps1^)...
        powershell -NoProfile -ExecutionPolicy Bypass -File "%REPO_ROOT%\scripts\build-codec-android.ps1"
        if errorlevel 1 (
            set "EXIT_CODE=%ERRORLEVEL%"
            echo [FAIL] scripts\build-codec-android.ps1 failed with exit code !EXIT_CODE!.
            exit /b !EXIT_CODE!
        )
    )
)

echo.
echo == [Direct Android] Building ^& signing Android APK ^(scripts\build-client.ps1^)...
powershell -NoProfile -ExecutionPolicy Bypass -File "%REPO_ROOT%\scripts\build-client.ps1"
if errorlevel 1 (
    set "EXIT_CODE=%ERRORLEVEL%"
    echo [FAIL] scripts\build-client.ps1 failed with exit code !EXIT_CODE!.
    exit /b !EXIT_CODE!
)

echo.
echo == [Direct Android] Verifying VERSION matches AndroidManifest.xml ...
powershell -NoProfile -Command "$v=(Get-Content '%REPO_ROOT%\VERSION' -Raw).Trim(); $m=Get-Content '%REPO_ROOT%\client-android\app\AndroidManifest.xml' -Raw; if($m -notmatch ('android:versionName=\"'+[regex]::Escape($v)+'\"')){ Write-Error \"VERSION ($v) does not match AndroidManifest.xml\"; exit 1 } else { Write-Host \"   VERSION = $v matches AndroidManifest.xml\" }"
if errorlevel 1 (
    set "EXIT_CODE=%ERRORLEVEL%"
    exit /b !EXIT_CODE!
)
exit /b 0

:step_steamframe_direct
call :require_docker || exit /b 1
if not exist "%REPO_ROOT%\scripts\build-frame-docker.ps1" (
    echo [ERROR] scripts\build-frame-docker.ps1 not found.
    set "EXIT_CODE=1"
    exit /b 1
)
echo.
echo == [Direct Steam Frame] Running scripts\build-frame-docker.ps1 ^(SteamRT4 ARM64^)...
powershell -NoProfile -ExecutionPolicy Bypass -File "%REPO_ROOT%\scripts\build-frame-docker.ps1"
if errorlevel 1 (
    set "EXIT_CODE=%ERRORLEVEL%"
    echo [FAIL] scripts\build-frame-docker.ps1 failed with exit code !EXIT_CODE!.
    exit /b !EXIT_CODE!
)
exit /b 0

:: ============================================================================
:: `act` MODES (EXACT .github/workflows/ci.yml EXECUTION)
:: ============================================================================

:run_act_windows
call :require_act || goto :cleanup
call :ensure_artifact_dir

echo.
echo == [act] Running Windows job: schema-freshness ^(-P windows-latest=-self-hosted^)...
act -W "%WORKFLOW%" -j schema-freshness -P windows-latest=-self-hosted --artifact-server-path "%ARTIFACT_DIR%"
if errorlevel 1 (
    set "EXIT_CODE=%ERRORLEVEL%"
    echo [FAIL] schema-freshness failed with exit code !EXIT_CODE!.
    goto :cleanup
)

echo.
echo == [act] Running Windows job: tests ^(-P windows-latest=-self-hosted^)...
act -W "%WORKFLOW%" -j tests -P windows-latest=-self-hosted --artifact-server-path "%ARTIFACT_DIR%"
if errorlevel 1 (
    set "EXIT_CODE=%ERRORLEVEL%"
    echo [FAIL] tests failed with exit code !EXIT_CODE!.
    goto :cleanup
)

echo.
echo [PASS] Windows CI jobs ^(schema-freshness + tests^) passed via act.
goto :cleanup

:run_act_linux
call :require_act || goto :cleanup
call :require_docker || goto :cleanup
call :ensure_artifact_dir

echo.
echo == [act] Running Linux job in Docker ^(%LINUX_IMAGE%^)...
act -W "%WORKFLOW%" -j linux -P ubuntu-latest=%LINUX_IMAGE% --artifact-server-path "%ARTIFACT_DIR%"
if errorlevel 1 (
    set "EXIT_CODE=%ERRORLEVEL%"
    echo [FAIL] linux job failed with exit code !EXIT_CODE!.
    goto :cleanup
)

echo.
echo [PASS] Linux CI job passed via act.
goto :cleanup

:run_act_android
call :require_act || goto :cleanup
call :require_docker || goto :cleanup
call :ensure_artifact_dir

echo.
echo == [act] Running Android job in Docker ^(%LINUX_IMAGE%^)...
act -W "%WORKFLOW%" -j android -P ubuntu-latest=%LINUX_IMAGE% --artifact-server-path "%ARTIFACT_DIR%"
if errorlevel 1 (
    set "EXIT_CODE=%ERRORLEVEL%"
    echo [FAIL] android job failed with exit code !EXIT_CODE!.
    goto :cleanup
)

echo.
echo [PASS] Android CI job passed via act.
goto :cleanup

:run_act_steamframe
call :require_act || goto :cleanup
call :require_docker || goto :cleanup
call :ensure_artifact_dir

echo.
echo == [act] Running Steam Frame ARM64 job in Docker ^(QEMU linux/arm64; may take several minutes^)...
act -W "%WORKFLOW%" -j steamframe-arm64 -P ubuntu-24.04-arm=%LINUX_IMAGE% --container-architecture linux/arm64 --artifact-server-path "%ARTIFACT_DIR%"
if errorlevel 1 (
    set "EXIT_CODE=%ERRORLEVEL%"
    echo [FAIL] steamframe-arm64 job failed with exit code !EXIT_CODE!.
    goto :cleanup
)

echo.
echo [PASS] Steam Frame ARM64 CI job passed via act.
goto :cleanup

:run_act_all
call :require_act || goto :cleanup
call :require_docker || goto :cleanup
call :ensure_artifact_dir

echo.
echo == [1/4] Windows job: schema-freshness ...
act -W "%WORKFLOW%" -j schema-freshness -P windows-latest=-self-hosted --artifact-server-path "%ARTIFACT_DIR%"
if errorlevel 1 (
    set "EXIT_CODE=%ERRORLEVEL%"
    echo [FAIL] schema-freshness failed with exit code !EXIT_CODE!.
    goto :cleanup
)

echo.
echo == [2/4] Windows job: tests ...
act -W "%WORKFLOW%" -j tests -P windows-latest=-self-hosted --artifact-server-path "%ARTIFACT_DIR%"
if errorlevel 1 (
    set "EXIT_CODE=%ERRORLEVEL%"
    echo [FAIL] tests failed with exit code !EXIT_CODE!.
    goto :cleanup
)

echo.
echo == [3/4] Linux job ^(Docker^)...
act -W "%WORKFLOW%" -j linux -P ubuntu-latest=%LINUX_IMAGE% --artifact-server-path "%ARTIFACT_DIR%"
if errorlevel 1 (
    set "EXIT_CODE=%ERRORLEVEL%"
    echo [FAIL] linux job failed with exit code !EXIT_CODE!.
    goto :cleanup
)

echo.
echo == [4/4] Android job ^(Docker^)...
act -W "%WORKFLOW%" -j android -P ubuntu-latest=%LINUX_IMAGE% --artifact-server-path "%ARTIFACT_DIR%"
if errorlevel 1 (
    set "EXIT_CODE=%ERRORLEVEL%"
    echo [FAIL] android job failed with exit code !EXIT_CODE!.
    goto :cleanup
)

echo.
echo [PASS] All pre-push CI jobs ^(schema-freshness, tests, linux, android^) passed via act!
goto :cleanup

:run_list
call :require_act || goto :cleanup
echo.
act -l -W "%WORKFLOW%"
set "EXIT_CODE=%ERRORLEVEL%"
goto :cleanup

:: ============================================================================
:: Helpers
:: ============================================================================
:require_act
where act >nul 2>&1
if errorlevel 1 (
    echo [ERROR] 'act' is not installed or not on PATH.
    echo         Install it with: winget install --id=nektos.act
    echo         Or use one of the Direct ^(no act^) modes instead.
    set "EXIT_CODE=1"
    exit /b 1
)
exit /b 0

:require_docker
where docker >nul 2>&1
if errorlevel 1 (
    echo [ERROR] 'docker' is not installed or not on PATH.
    echo         Install/start Docker Desktop to run Linux or Steam Frame Docker jobs.
    set "EXIT_CODE=1"
    exit /b 1
)
docker info >nul 2>&1
if errorlevel 1 (
    echo [ERROR] Docker daemon is not running. Start Docker Desktop and retry.
    set "EXIT_CODE=1"
    exit /b 1
)
exit /b 0

:ensure_artifact_dir
if not exist "%ARTIFACT_DIR%" mkdir "%ARTIFACT_DIR%"
exit /b 0

:cleanup
popd
:finish_pause
if "%INTERACTIVE%"=="1" (
    echo.
    pause
)
endlocal & exit /b %EXIT_CODE%
