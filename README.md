# Squire's Live Traffic Monitor

Live, per-device internet usage for a MikroTik router, with history: who is
using the connection right now, how much each device has used this month, and
what happened last Tuesday evening.

It is a small Python server that reads the router once a second, a web
dashboard, and an optional native Windows viewer. No packages to install and
no agent on the router. It was built on RouterOS 6, where the built-in IP
accounting is all there is, and reads the router in a way that should carry
over to RouterOS 7, where even that is gone (see [What has been tested](#what-has-been-tested)).

![Live dashboard](docs/screenshots/01-live-dark.png)

*All screenshots are from the built-in demo mode: the devices and traffic are invented.*

## Features

**Live view**
- Download and upload speed per device, updated every second, with this
  month's totals alongside.
- A stacked graph of who is using what, download above the line and upload
  below, covering anything from the last minute to the last 12 hours.
- 30 device colours, ranked by usage, so the biggest user is always the first colour.
- Adjustable smoothing (off to 30 seconds), bytes or bits, sort by total or by current speed.
- Tick devices off to leave them out of the graph and the totals.
- Router CPU load, with a pause switch so you can see what the monitoring itself costs.

**History**
- Per-minute detail for 30 days and hourly figures kept indefinitely, in a single SQLite file.
- Totals reset automatically on the 1st of each month; past months stay available by name.
- Pick today, yesterday, the last 7/30/60 days, any month, or custom dates.
- Six ways to look at a range: pie, bars, stacked area, lines per device,
  running total, and a per-device ranking.
- Click a device to see only its history. Periods when the monitor was not
  running are shaded, never silently drawn as zero.

**Devices**
- Names come from the router's DHCP lease comments and host names, and can be overridden on the Settings page.
- Tracks hardware addresses and flags duplicates: one address used by two
  machines, one machine on two addresses, or one name on two devices.

**Everything else**
- Dark and light themes, shared between the web pages and the desktop viewer.
- Privacy blur for names and addresses, for taking screenshots.
- A demo mode with a simulated router and invented history, for trying it out without a MikroTik.

| | |
|---|---|
| ![Light theme](docs/screenshots/02-live-light.png) | ![History: share of traffic](docs/screenshots/03-history-pie.png) |
| Light theme | History: each device's share |
| ![History: bars](docs/screenshots/04-history-bars.png) | ![History: running total](docs/screenshots/05-history-running-total.png) |
| History: a day in 5-minute bars, with a monitoring gap shaded | History: how the total builds up |
| ![Settings](docs/screenshots/06-settings.png) | ![Desktop viewer](docs/screenshots/07-viewer-dark.png) |
| Settings: device names and duplicates | The desktop viewer |

## Desktop viewer

A small native Windows window for the live figures, for when a browser tab is
too much: resizable, optionally always on top, with the same table, graph and
colours as the dashboard. It only displays; the server does the work, so it can
watch a server running on another machine.

![Desktop viewer, light theme](docs/screenshots/08-viewer-light.png)

- Drag the divider between table and graph, drag column edges to resize them.
- Click a device to leave it out; click again to bring it back.
- Pause the graph to study it while recording carries on.

## How it works

1. **Poll.** Once a second the server asks the router, over its API, for the
   connection table: every open connection with its byte counters.
2. **Subtract.** The change in each counter since the last reading is what
   that connection moved. Those are summed per device; addresses inside your
   networks are your devices, the other end is the internet.
3. **Name.** Once a minute it reads the DHCP leases and ARP table for names and hardware addresses.
4. **Store.** Every 30 seconds usage is written to SQLite, per device per minute and per hour.
5. **Show.** The same server serves the dashboard and streams the live figures to it.

On a hAP ac² (4-core ARM) with about 200 connections, polling every second
costs roughly 2–2.5% of the router's CPU. The server itself uses about half a
percent of one core and 30 MB of memory.

## Requirements

- A MikroTik router with the API service enabled.
- Python 3.7 or newer on any always-on machine that can reach the router. Standard library only.
  (On Windows the monitor can also be packaged as a single `.exe` that needs no Python.)
- For the desktop viewer: Windows and the .NET 8 SDK to build it.

### What has been tested

This is one person's tool, run on one network. So you know what you are getting:

- **Tested:** RouterOS 6.49 on a hAP ac², Python 3.11 on Windows 10, .NET 8.
- **Not tested, but written to work:** RouterOS 7; RouterOS older than 6.43
  (which uses a different API login, handled in the code); other Python 3
  versions; running the server on macOS.
- **Lightly tested:** Linux. In demo mode the server starts and serves the
  dashboard on Ubuntu, but it has not been run there against a real router.
- **Accuracy:** run side by side with a monitor based on the router's own IP
  accounting, the per-device figures matched closely. That was an informal
  comparison by eye, not a measured one.

If you try it on something in the second list, a note on how it went is welcome.

## Quick start

### 1. Prepare the router

Allow the API from your LAN and create a read-only user (adjust the subnet and password):

```
/ip service set api address=192.168.88.0/24 disabled=no
/user group add name=apiread policy=read,api
/user add name=monitor group=apiread password=change-me address=192.168.88.0/24
```

Then follow the steps for the machine the monitor will run on. It records
only while it is running, so pick one that is always on.

### 2a. Windows

With [Python 3](https://www.python.org/downloads/) installed, in PowerShell:

```
git clone https://github.com/charun-za/Squires-Live-Traffic-Monitor.git
cd Squires-Live-Traffic-Monitor
copy .env.example .env
notepad .env
```

Fill in the router's address and the login, save, then start it:

```
py -3 server.py --tray
```

Open <http://127.0.0.1:8765>. `--tray` puts an icon in the notification area
with a menu for the pages and Exit; leave it off to run in the console only.
To stop it from anywhere: `py -3 server.py --stop`.

To run it without Python, or to have it start with Windows, see
[Running it as a program](#running-it-as-a-program-windows).

### 2b. Linux

Needs Python 3.7 or newer with SQLite 3.24 or newer, which means any
distribution from about 2019 on (Ubuntu 20.04, Debian 10 and later).

```
git clone https://github.com/charun-za/Squires-Live-Traffic-Monitor.git
cd Squires-Live-Traffic-Monitor
cp .env.example .env
nano .env
```

Fill in the router's address and the login, save, then start it:

```
python3 server.py
```

Open <http://127.0.0.1:8765>. Stop it with Ctrl+C, or from anywhere with
`python3 server.py --stop`.

To start it at boot, create `/etc/systemd/system/traffic-monitor.service`
(adjust the user and the path):

```
[Unit]
Description=Squire's Live Traffic Monitor
After=network-online.target
Wants=network-online.target

[Service]
User=youruser
WorkingDirectory=/home/youruser/Squires-Live-Traffic-Monitor
ExecStart=/usr/bin/python3 server.py
Restart=on-failure

[Install]
WantedBy=multi-user.target
```

then:

```
sudo systemctl daemon-reload
sudo systemctl enable --now traffic-monitor
```

There is no tray icon on Linux, and the desktop viewer is Windows-only; the
dashboard in a browser does everything.

### 3. Open it to the rest of your network (optional)

By default the dashboard answers only on the machine it runs on. To reach it
from other devices, set "Dashboard listens on" to `0.0.0.0` on the Settings
page and restart the monitor, then allow the port through that machine's
firewall for your LAN only:

```
# Windows (PowerShell, as administrator)
New-NetFirewallRule -DisplayName "Traffic Monitor" -Direction Inbound -Protocol TCP -LocalPort 8765 -RemoteAddress 192.168.88.0/24 -Action Allow

# Linux with ufw
sudo ufw allow from 192.168.88.0/24 to any port 8765 proto tcp
```

There is no login, so anyone who can reach the dashboard can change its settings.

## Demo mode

To see everything without a router:

```
python server.py --demo
```

then open <http://127.0.0.1:8766>. It simulates 30 devices with busy,
varied traffic and seeds 45 days of history, including a few planted
duplicates and monitoring gaps. It uses its own database (`demo.db`) and port,
so it can run beside the real thing. On Windows, `demo.bat` starts the demo
server, the demo viewer and the page together.

## Running it as a program (Windows)

To run the monitor on a PC without installing Python, package it as one file:

```
build_exe.bat
```

This needs [PyInstaller](https://pyinstaller.org) on the PC doing the build
(`pip install pyinstaller`) and produces `dist\SquiresTrafficMonitor.exe`.
Copy that file to a folder of its own on the other PC, together with either:

- `traffic.db` from the old install, which carries the history, device names
  and every setting with it (stop the old copy first, so the file is complete), or
- a `.env` file, for a fresh start.

The program keeps its files in the folder it sits in, so choose one it can
write to (not `Program Files`). It has no console window. Instead it puts an
icon in the notification area: hover for the current speed, double-click for
the dashboard, right-click for History, Settings, pausing and Exit. What it
would have printed goes to `server.log` beside it.

It takes the same options as `server.py` (`--demo`, `--port N`, `--stop`),
plus `--no-tray` to run without the icon. `python server.py --tray` shows the
same icon when running from source.

To start it with Windows, put a shortcut to it in the Startup folder (press
Win+R, type `shell:startup`). Remember to allow the new PC's address on the
router's API service, and that an unsigned program packed this way is
sometimes flagged by antivirus software; building it yourself from this
source is the answer to that.

## Building the desktop viewer

```
cd desktop
dotnet build -c Release
```

The result is `desktop/bin/Release/net8.0-windows/TrafficViewer.exe`. It
watches `http://127.0.0.1:8765` by default; change that in its Settings
window, or start it once with `--server http://<address>:8765`.

`dotnet build -c Demo` produces `TrafficViewerDemo.exe`, which always watches the demo server and never saves settings.

## Settings

Settings are stored in the database and edited on the dashboard's Settings
page. `.env` only supplies the starting values.

| Setting | Meaning | Default |
|---|---|---|
| `ROUTER_HOST`, `ROUTER_PORT` | Where the router's API is | port 8728 |
| `ROUTER_USER`, `ROUTER_PASSWORD` | The login the monitor uses | |
| `POLL_INTERVAL` | Seconds between readings | 1.0 |
| `LOCAL_NETS` | Your networks, comma-separated | all private ranges |
| `INCLUDE_LOCAL_TRAFFIC` | Also count traffic between your own networks | no |
| `MINUTE_RETENTION_DAYS` | Days of per-minute detail to keep | 30 |
| `LISTEN_HOST`, `LISTEN_PORT` | Where the dashboard listens | 127.0.0.1:8765 |

The database is `traffic.db` beside the program. To keep it elsewhere, set
`DB_PATH` in `.env` or the `TRAFFIC_DB` environment variable.

## Limitations

- **IPv4 only.** This matters only if your router has IPv6 switched on and
  your ISP provides it; that traffic is then not counted. With the router's
  IPv6 package disabled (the RouterOS 6 default) nothing is missed.
- **No login.** The dashboard listens on the local machine by default. If you
  open it to the network, anyone who can reach it can change its settings.
- **It records only while running.** Traffic during downtime is not recovered; the gap is shown as a gap.
- **History is per IP address.** A device that changes address appears as two entries (and is flagged).
- **Devices behind a second router show as one line.** A downstream router
  doing its own address translation presents everything behind it as a single
  address, so the MikroTik, and therefore the monitor, cannot tell those
  devices apart. To see them individually, run the second router as an access
  point (or bridge) so its devices take their addresses from the MikroTik.
- **FastTrack** counters are read and added in, but this has only been run on a router that does not use it.
- The router password is stored in plain text in the database, as it is in `.env`.

## Project layout

| File | Purpose |
|---|---|
| `server.py` | The program: polls, stores, serves the pages and the live feed |
| `traffic.py` | Polling loop and the counter arithmetic; also a plain terminal view |
| `rosapi.py` | Minimal RouterOS API client |
| `db.py` | SQLite storage: usage, names, settings, hardware addresses |
| `demo.py` | Simulated router and seeded history for demo mode |
| `tray.py` | The Windows notification-area icon |
| `paths.py` | Where files live, from source or packaged |
| `build_exe.bat` | Packages the monitor as one `.exe` |
| `app.ico` | The icon for the tray, the `.exe` and the viewer |
| `index.html`, `history.html`, `settings.html` | The three dashboard pages |
| `common.js`, `common.css` | Shared helpers, colours and styles |
| `desktop/` | The Windows viewer (C#, WinForms, .NET 8) |

## Licence

MIT: use it, change it and share it freely, as long as the copyright notice
stays with it. See [LICENSE](LICENSE).
