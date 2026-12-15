@echo off
setlocal
title LANtern Usage Pro Installer

powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-LANtern.ps1"
set "RESULT=%ERRORLEVEL%"

if not "%RESULT%"=="0" (
    echo.
    echo LANtern installation did not complete. Review the message above.
    pause
)

exit /b %RESULT%
