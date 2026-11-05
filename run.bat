@echo off
setlocal
set "APP=%~dp0QuickResume.exe"
if not exist "%APP%" (
    echo QuickResume.exe was not found. Run build.ps1 first.
    pause
    exit /b 1
)
start "" "%APP%"
