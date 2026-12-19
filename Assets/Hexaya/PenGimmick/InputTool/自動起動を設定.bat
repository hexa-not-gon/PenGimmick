@echo off
rem Register the PenGimmick input tool (pen in the right hand) to start with Windows.
start "" conhost.exe --headless powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0AutoStart.ps1"
