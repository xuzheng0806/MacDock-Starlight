@echo off
rem Stops only the MacDock prototype process. Explorer and the system taskbar are never touched.
taskkill /IM MacDock.exe >nul 2>nul
if errorlevel 1 (
  echo MacDock is not running.
) else (
  echo MacDock stopped.
)
