@echo off
rem Demo mode for Squire's Live Traffic Monitor: a simulated router with invented devices,
rem busy traffic and several weeks of history. It uses its own database
rem (demo.db) and port (8766), so the real monitor and its data are untouched
rem and both can run at the same time.
rem
rem   demo.bat          start the demo server, the demo viewer and the web page
rem   demo.bat stop     stop the demo server
rem
rem The demo viewer is a separate build:  cd desktop  then  dotnet build -c Demo

setlocal
set "HERE=%~dp0"
set "VIEWER=%HERE%desktop\bin\Demo\net8.0-windows\TrafficViewerDemo.exe"

if /i "%~1"=="stop" (
    py -3 "%HERE%server.py" --demo --stop
    goto :eof
)

start "Squire's Live Traffic Monitor - demo server" /min py -3 "%HERE%server.py" --demo
rem Give the server a moment to seed its history (first run only) and start listening.
timeout /t 4 /nobreak >nul

if exist "%VIEWER%" (
    start "" "%VIEWER%"
) else (
    echo The demo viewer has not been built yet. To build it:
    echo     cd "%HERE%desktop"
    echo     dotnet build -c Demo
)
start "" http://127.0.0.1:8766/
echo Demo running at http://127.0.0.1:8766/   Stop it with:  demo.bat stop
