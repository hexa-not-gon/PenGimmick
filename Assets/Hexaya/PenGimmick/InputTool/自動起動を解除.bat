@echo off
rem Stop starting the PenGimmick input tool with Windows.
start "" conhost.exe --headless powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0AutoStart.ps1" -Remove
