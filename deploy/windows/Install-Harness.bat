@echo off
rem Installs Harness on this Windows computer. Double-click it; it is safe to run again at any time.
rem This file alone is enough: it downloads harness.ps1, which does the work. The one beside it counts only in a copy of the
rem repository: in a folder for downloads it may be an old one, or one that a web page put there, and it runs as administrator.
setlocal
title Harness
set "SCRIPT=%~dp0harness.ps1"
if exist "%SCRIPT%" if exist "%~dp0..\k3s\harness" goto run
set "SCRIPT=%TEMP%\harness.ps1"
echo Downloading the Harness installer ...
"%SystemRoot%\System32\curl.exe" --fail --silent --show-error --location --retry 3 --ssl-revoke-best-effort --output "%SCRIPT%" https://raw.githubusercontent.com/kklouzal/Harness/master/deploy/windows/harness.ps1
if errorlevel 1 goto offline
:run
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT%" install %*
rem 10: it goes on in a window of its own.
if %errorlevel% equ 10 exit /b 0
pause
exit /b
:offline
echo.
echo The installer could not be downloaded. Check the internet connection, then double-click this file again.
pause
exit /b 1
