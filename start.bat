@echo off
setlocal
cd /d "%~dp0"

if not exist "release\AoE2ReplayDesk.exe" (
    powershell.exe -NoLogo -NoProfile -NonInteractive -File "%~dp0build-native.ps1"
    if errorlevel 1 (
        pause
        exit /b 1
    )
)

start "" "%~dp0release\AoE2ReplayDesk.exe"
