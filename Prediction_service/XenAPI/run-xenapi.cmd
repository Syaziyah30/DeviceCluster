@echo off
setlocal

REM ---------------------------------------------------------------------------
REM Runs XenAPI in this window, for trying it out on a PC (the server runs it
REM as a Windows service instead - see deploy\install-xenapi.ps1).
REM
REM Double-click this file. When it says "Now listening", open in a browser:
REM     http://localhost:5080/              list of endpoints
REM     http://localhost:5080/api/health    is everything connected?
REM
REM Close this window (or press Ctrl+C) to stop it.
REM
REM Needs the SQL connection string: the SQL_CONN environment variable, or the
REM registry value the console apps already use.
REM ---------------------------------------------------------------------------

REM The ML service is NOT on this PC, so point at the server (on the server itself
REM the default http://127.0.0.1:8000 is right).
set "ML_SERVICE_URL=http://128.100.8.213:8000"

REM Prefer the published copy, then a Release build, then Debug.
set "EXE=%~dp0..\..\artifacts\XenAPI\XenAPI.exe"
if not exist "%EXE%" set "EXE=%~dp0bin\Release\net10.0\win-x64\XenAPI.exe"
if not exist "%EXE%" set "EXE=%~dp0bin\Debug\net10.0\win-x64\XenAPI.exe"

if not exist "%EXE%" (
    echo.
    echo XenAPI.exe was not found. Build it first, from the repository root:
    echo.
    echo     dotnet build Prediction_service\XenAPI\XenAPI.csproj -c Release
    echo.
    pause
    exit /b 1
)

echo ML service : %ML_SERVICE_URL%
echo Executable  : %EXE%
echo.

REM localhost only: reachable from this PC, and no Windows Firewall prompt.
"%EXE%" --urls http://localhost:5080

REM Keep the window open if it stopped with an error, so the message stays readable.
if errorlevel 1 pause
