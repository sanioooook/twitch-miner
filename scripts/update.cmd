@echo off
rem Updates TwitchMiner in this folder (see update.ps1). Double-click it, or run it from a console.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0update.ps1"
pause
