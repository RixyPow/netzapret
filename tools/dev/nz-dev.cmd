@echo off
rem Entry point for the NetZapret Prod <-> Fork developer switcher.
rem ASCII only + CRLF on purpose: cmd.exe parses batch files in the OEM code page.
rem Do not call chcp 65001 here: in Windows conhost it shrinks the console font.
setlocal

powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0nz-dev.ps1" %*
set "RC=%errorlevel%"

if not "%RC%"=="0" (
    if "%~1"=="" (
        echo.
        echo [FAIL] tools\dev\nz-dev.cmd exited with code %RC%.
        pause
    )
)

exit /b %RC%
