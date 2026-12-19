@echo off
rem Register the PenGimmick input tool (pen in the left hand) to start with Windows.
start "" conhost.exe --headless powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0AutoStart.ps1" -Left
