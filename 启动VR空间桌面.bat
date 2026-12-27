@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\hvr-shell-host.ps1" %*
if errorlevel 1 (
    echo.
    echo [ERROR] HVR Spatial Desktop failed to launch. Check message above.
    pause
)
endlocal
