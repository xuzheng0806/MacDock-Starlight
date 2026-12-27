@echo off
setlocal
set "ROOT=%~dp0"
if exist "%ROOT%dist\MacDock.exe" (
  start "" "%ROOT%dist\MacDock.exe" %*
  exit /b 0
)
if exist "%ROOT%bin\Release\net8.0-windows\win-x64\MacDock.exe" (
  start "" "%ROOT%bin\Release\net8.0-windows\win-x64\MacDock.exe" %*
  exit /b 0
)
echo MacDock.exe was not found. Publish it first (see README).
pause
exit /b 1
