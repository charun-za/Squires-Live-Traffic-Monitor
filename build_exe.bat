@echo off
rem Package the monitor as one file, dist\SquiresTrafficMonitor.exe, that runs
rem on a Windows PC with no Python installed. Needs PyInstaller on this PC:
rem     py -3 -m pip install pyinstaller
setlocal
cd /d "%~dp0"

py -3 tools\make_icon.py || exit /b 1
py -3 -m PyInstaller --noconfirm --clean --onefile --noconsole ^
    --name SquiresTrafficMonitor --icon app.ico ^
    --add-data "index.html;." --add-data "history.html;." --add-data "settings.html;." ^
    --add-data "common.js;." --add-data "common.css;." --add-data "app.ico;." ^
    server.py || exit /b 1

echo.
echo Built dist\SquiresTrafficMonitor.exe
echo Copy it to the other PC together with traffic.db (history, names and settings)
echo or, for a fresh start, a .env file. See "Running it as a program" in README.md.
