@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0PowerLink-CN-CustomSetup.ps1"
exit /b %errorlevel%
