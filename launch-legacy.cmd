@echo off
setlocal
set "WaterVisualsLauncher=%APPDATA%\Pulsar\Legacy.exe"
if not exist "%WaterVisualsLauncher%" (
    echo Pulsar Legacy was not found at "%WaterVisualsLauncher%".
    exit /b 1
)
start "" "%WaterVisualsLauncher%" %*
