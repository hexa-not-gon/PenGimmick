@echo off
rem PenGimmick input tool (pen held in the left hand).
rem Runs without a window: see the pen icon in the notification area (system tray). Right-click it to stop.
rem conhost --headless keeps PowerShell hidden even when Windows Terminal is the default terminal.
start "" conhost.exe --headless powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0PenInput.ps1" -Tray -Left %*
