@echo off
setlocal
pushd "%~dp0"
powershell.exe -NoProfile -ExecutionPolicy Bypass -File ".\start-ai-service.ps1"
set "exitCode=%ERRORLEVEL%"
popd
pause
exit /b %exitCode%
