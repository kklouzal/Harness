@echo off
rem Installs Harness on this Windows computer. Double-click it; it is safe to run again at any time.
rem This file alone is enough: harness.ps1 does the work, and is downloaded when it is not beside this file.
setlocal
title Harness
set "SCRIPT=%~dp0harness.ps1"
if exist "%SCRIPT%" goto run
set "SCRIPT=%TEMP%\harness.ps1"
echo Downloading the Harness installer ...
"%SystemRoot%\System32\curl.exe" --fail --silent --show-error --location --retry 3 --ssl-revoke-best-effort --output "%SCRIPT%" https://raw.githubusercontent.com/kklouzal/Harness/master/deploy/windows/harness.ps1
if errorlevel 1 goto offline
:run
echo Windows now asks whether the installer may change this computer. Answer Yes; it goes on in a new window.
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT%" install
if errorlevel 1 pause
exit /b
:offline
echo.
echo The installer could not be downloaded. Check the internet connection, then double-click this file again.
pause
exit /b 1
