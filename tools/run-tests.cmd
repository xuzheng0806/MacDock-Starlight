@echo off
setlocal
set "ROOT=%~dp0.."
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%ROOT%\tests\run-tests.ps1" %*
exit /b %errorlevel%
