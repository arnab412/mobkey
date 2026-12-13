@echo off
setlocal EnableExtensions

pushd "%~dp0" >nul 2>&1
if errorlevel 1 (
    echo [MobKey] Failed to switch to directory: "%~dp0"
    pause
    exit /b 1
)

set "MOBKEY_EXE=%~dp0MobKey.exe"
set "BUILD_SCRIPT=%~dp0build.ps1"

if /I "%~1"=="--rebuild" (
    if exist "%MOBKEY_EXE%" del /f /q "%MOBKEY_EXE%"
)

if not exist "%MOBKEY_EXE%" (
    if not exist "%BUILD_SCRIPT%" (
        echo [MobKey] Missing "%BUILD_SCRIPT%". Cannot compile MobKey.exe.
        popd
        pause
        exit /b 1
    )

    echo [MobKey] MobKey.exe not found. Compiling via build.ps1...
    powershell -NoProfile -ExecutionPolicy Bypass -File "%BUILD_SCRIPT%"
    if errorlevel 1 (
        echo.
        echo [MobKey] Build failed. See errors above.
        popd
        pause
        exit /b 1
    )
)

if not exist "%MOBKEY_EXE%" (
    echo [MobKey] MobKey.exe is still missing after build.
    popd
    pause
    exit /b 1
)

echo [MobKey] Launching MobKey.exe...
start "" "%MOBKEY_EXE%"

popd
endlocal
exit /b 0
