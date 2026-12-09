"""Web dashboard for live per-device traffic on a MikroTik router.

Usage:
    py -3 server.py                 then open http://127.0.0.1:8765
    py -3 server.py --port 8766     listen on another port for this run
    py -3 server.py --stop          stop the running copy, however it was started
    py -3 server.py --demo          demo mode: a simulated router and invented
                                    history, in its own database (demo.db) on
                                    port 8766. Stop it with --demo --stop.
    py -3 server.py --tray          also put an icon in the Windows notification
                                    area, with a menu to open the pages or exit
    py -3 server.py --no-tray       never show the icon

Packaged as SquiresTrafficMonitor.exe (see build_exe.bat) it takes the same
options, has no console window, shows the tray icon unless told --no-tray, and
writes what it would have printed to server.log beside the .exe.

Polls the router's connection table once per POLL_INTERVAL (see traffic.py),
folds the src/dst deltas into per-device receive/send figures and streams them
to the browser over Server-Sent Events. Settings, device names, running totals
and usage history are kept in traffic.db (see db.py).
"""
import collections
import ipaddress
import json
import os
import signal
import socket
import subprocess
import sys
import threading
import time
import urllib.request
import webbrowser
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlsplit

import tray
from db import HOUR, MINUTE, Store
from paths import APP_DIR, FROZEN, RESOURCE_DIR
from rosapi import RosError
from traffic import Tracker, fmt_bytes, load_env, poll_forever

APP_NAME = "Squire's Live Traffic Monitor"

LEASE_CMD = ["/ip/dhcp-server/lease/print", "=.proplist=address,host-name,comment"]
ARP_CMD = ["/ip/arp/print", "=.proplist=address,mac-address"]
ROUTER_INFO_CMDS = (["/system/identity/print"],
                    ["/system/resource/print", "=.proplist=board-name,version,uptime"])
DUPLICATE_WINDOW_S = 24 * 3600        # how far back two sightings count as "at the same time"
CPU_CORES_CMD = ["/system/resource/cpu/print", "=.proplist=load"]
CPU_TOTAL_CMD = ["/system/resource/print", "=.proplist=cpu-load"]
DEFAULT_LOCAL_NETS = "10.0.0.0/8,172.16.0.0/12,192.168.0.0/16"
DEFAULT_LISTEN_HOST = "127.0.0.1"     # this PC only
HISTORY_TICKS = 3600          # seconds of per-second history kept in memory
INIT_TICKS = 1800             # how much of it a browser gets on connecting
CPU_MINUTES = 12 * 60         # minutes of per-minute CPU averages kept in memory
FINE_STEP_S = 30              # point spacing for graph windows of up to an hour
MAX_SERIES_SPAN = 12 * HOUR   # longest live graph window
BACKFILL_S = HOUR             # stored history loaded into the live graph at start-up
HISTORY_STEPS = (60, 300, 900, HOUR, 6 * HOUR, 24 * HOUR)   # bucket sizes for the History page
HISTORY_MAX_POINTS = 750
NAME_REFRESH_S = 60
FLUSH_S = 30                  # how often usage is written to disk
PRUNE_EVERY_S = 24 * HOUR
SSE_KEEPALIVE_S = 15
STOP_WAIT_S = 8               # how long --stop waits for a clean shutdown
DEMO_DB = "demo.db"           # demo mode keeps its invented data apart from the real traffic.db
DEMO_PORT = 8766              # and listens on its own port, so both can run at once
MAX_BODY = 4096
ICON_FILE = "app.ico"         # the tray icon; also the icon of the .exe and the viewer
LOG_FILE = "server.log"       # where output goes when there is no console (the packaged .exe)
LOG_MAX_BYTES = 1024 * 1024   # the log is started afresh once it is bigger than this
CREATE_NO_WINDOW = 0x08000000 # Windows: do not flash a console window for a helper command
RX, TX = 0, 1

# Settings keys that are not router/server configuration.
PREFS_KEY = "_ui_prefs"
IMPORTED_KEY = "_imported_ips_txt"
REFERENCE_NAMES_FILE = "ips.txt"      # Attix5's name list; imported once, then ignored


def truthy(value):
    return str(value).strip().lower() in ("1", "yes", "true", "on")


def _text(value):
    value = str(value).strip()
    if not value:
        raise ValueError("must not be empty")
    return value


def _number(kind, low, high):
    def check(value):
        number = kind(value)
        if not low <= number <= high:
            raise ValueError(f"must be between {low} and {high}")
        return str(number)
    return check


def _networks(value):
    nets = [n.strip() for n in str(value).split(",") if n.strip()]
    if not nets:
        raise ValueError("list at least one network, e.g. 192.168.88.0/24")
    for net in nets:
        ipaddress.ip_network(net)           # raises ValueError if malformed
    return ",".join(nets)


def _listen_host(value):
    """The address the dashboard listens on: it must be one this PC has. A
    wrong value here would stop the server starting at all, so it is tried."""
    value = str(value).strip()
    try:
        ipaddress.ip_address(value)
        with socket.socket(socket.AF_INET6 if ":" in value else socket.AF_INET) as probe:
            probe.bind((value, 0))
    except (ValueError, OSError):
        raise ValueError("must be 127.0.0.1 (this PC only), 0.0.0.0 (the whole network) "
                         "or one of this PC's own addresses") from None
    return value


def _yes_no(value):
    return "yes" if truthy(value) else "no"


# Settings the Settings page may change: key -> (default, validator returning the
# value to store). LISTEN_* only take effect when the server is restarted.
SETTINGS = {
    "ROUTER_HOST": ("", _text),
    "ROUTER_PORT": ("8728", _number(int, 1, 65535)),
    "ROUTER_USER": ("", _text),
    "ROUTER_PASSWORD": ("", _text),
    "POLL_INTERVAL": ("1.0", _number(float, 0.5, 60)),
    "LOCAL_NETS": (DEFAULT_LOCAL_NETS, _networks),
    "INCLUDE_LOCAL_TRAFFIC": ("no", _yes_no),
    "MINUTE_RETENTION_DAYS": ("30", _number(int, 1, 3650)),
    "LISTEN_HOST": (DEFAULT_LISTEN_HOST, _listen_host),
    "LISTEN_PORT": ("8765", _number(int, 1, 65535)),
}
RESTART_KEYS = ("LISTEN_HOST", "LISTEN_PORT")


def _ip_order(ip):
    """Sort key that puts addresses in numeric order (and oddities last)."""
    try:
        return (0, int(ipaddress.ip_address(ip)))
    except ValueError:
        return (1, 0)


def month_of(now):
    """The local calendar month containing `now`, as a dict with its key
    ("2026-12"), display label ("Dec 2026") and start time in epoch seconds.
    Totals reset when the key changes, i.e. at 00:00 on the 1st, local time."""
    lt = time.localtime(now)
    start = int(time.mktime((lt.tm_year, lt.tm_mon, 1, 0, 0, 0, 0, 0, -1)))
    return {"key": time.strftime("%Y-%m", lt), "label": time.strftime("%b %Y", lt), "start": start}


class Monitor:
    """Owns the poller thread and the state shared with HTTP clients."""

    def __init__(self, cfg, store):
        self.cfg = cfg                      # shared with poll_forever, edited in place
        self.store = store
        self.started = int(time.time())
        self._apply_cfg()
        self._reconnect = False             # set when the router settings change
        self.router_info = {}               # identity, board and version, for the Settings page
        self._names_at = 0.0
        self._flushed_at = time.monotonic()
        self._pruned_at = 0.0
        self.tracker = Tracker()
        self.paused = False                 # True: stop reading the connection table

        self.cond = threading.Condition()   # guards everything below
        self.seq = 0                        # bumped on every broadcast
        self.period = month_of(time.time()) # the month the totals belong to
        # ip -> [rx bytes, tx bytes] for the current month, rebuilt from the
        # stored hourly usage so a restart carries on where it left off.
        self.totals = {ip: [rx, tx] for ip, rx, tx
                       in store.usage(self.period["start"], None, "hour")}
        self.pending = {}                   # (minute bucket, ip) -> [rx, tx] not yet on disk
        self.ticks = collections.deque(maxlen=HISTORY_TICKS)
        self.cpu_minutes = {}               # minute bucket -> [sum of averages, peak core, samples]
        self._backfill()
        self.names = {}                     # ip -> display name
        self.flags = {}                     # ip -> [reasons this device looks like a duplicate]
        self.names_v = 0                    # bumped when names or flags change
        self.reload_names()
        self.latest = json.dumps({"type": "status", "error": "connecting to router"})

    # --- helpers ---------------------------------------------------------
    def is_local(self, ip):
        hit = self._local_cache.get(ip)
        if hit is None:
            try:
                addr = ipaddress.ip_address(ip)
                hit = any(addr in net for net in self.nets)
            except ValueError:
                hit = False
            if len(self._local_cache) > 50000:
                self._local_cache.clear()
            self._local_cache[ip] = hit
        return hit

    def _apply_cfg(self):
        """Derive the working values from self.cfg."""
        cfg = self.cfg
        self.nets = [ipaddress.ip_network(n.strip())
                     for n in cfg.get("LOCAL_NETS", DEFAULT_LOCAL_NETS).split(",") if n.strip()]
        self.include_local = truthy(cfg.get("INCLUDE_LOCAL_TRAFFIC", "no"))
        self.retention_s = int(cfg.get("MINUTE_RETENTION_DAYS", 30)) * 24 * HOUR
        self._local_cache = {}

    def _pull_router_facts(self, api):
        """Copy what the router knows about devices into the database: DHCP
        lease names, and which hardware address is using which IP right now."""
        try:
            leases = [l for l in api.talk(LEASE_CMD) if l.get("address")]
            known = [l["address"] for l in leases]
            for source, field in (("lease-comment", "comment"), ("lease-host", "host-name")):
                found = {l["address"]: l[field] for l in leases if l.get(field)}
                self.store.set_names(source, found, known)
        except RosError:
            pass                            # no DHCP server or no permission
        except OSError:
            api.close()                     # stream is unusable; poller reconnects
            return
        try:
            self.store.record_sightings(
                [(row["mac-address"].upper(), row["address"]) for row in api.talk(ARP_CMD)
                 if row.get("mac-address") and row.get("address")])
            info = {}
            for command in ROUTER_INFO_CMDS:
                info.update(api.talk(command)[0])
            self.router_info = info
        except (RosError, IndexError):
            pass
        except OSError:
            api.close()

    def _find_duplicates(self, names):
        """{ip: [reason, ...]} for devices that look duplicated and need a human
        to sort out: an address shared by two machines, one machine on two
        addresses, or one name on two addresses."""
        by_ip, by_mac = {}, {}
        for mac, ip, _first, _last in self.store.sightings(int(time.time()) - DUPLICATE_WINDOW_S):
            by_ip.setdefault(ip, []).append(mac)
            by_mac.setdefault(mac, []).append(ip)
        flags = {}
        for ip, macs in by_ip.items():
            if len(macs) > 1:
                flags.setdefault(ip, []).append(
                    "This address was used by more than one device in the last 24 hours: "
                    + ", ".join(sorted(macs)))
        for mac, ips in by_mac.items():
            for ip in ips if len(ips) > 1 else ():
                others = ", ".join(sorted(other for other in ips if other != ip))
                flags.setdefault(ip, []).append(
                    f"The same device ({mac}) was also seen on {others} in the last 24 hours, "
                    "so its usage is split between them")
        by_name = {}
        for ip, name in names.items():
            by_name.setdefault(name.strip().lower(), []).append(ip)
        for ips in by_name.values():
            for ip in ips if len(ips) > 1 else ():
                others = ", ".join(sorted(other for other in ips if other != ip))
                flags.setdefault(ip, []).append(f'The name "{names[ip]}" is also used for {others}')
        return flags

    def _backfill(self):
        """Seed the live graph after a restart. Per-second history lives only in
        memory, so it starts empty; this loads up to BACKFILL_S of the stored
        per-minute figures in its place. Those points are marked "coarse" (a
        one-minute average, not a one-second reading), and minutes with nothing
        stored are marked "gap" so the graph shades the time the monitor was
        down. The minute in progress is left to the live readings."""
        now = int(time.time())
        end = now - now % MINUTE
        start = end - BACKFILL_S
        stored = {}
        for bucket, ip, rx, tx in self.store.usage_rows(start, end):
            stored.setdefault(bucket, {})[ip] = [round(rx / MINUTE), round(tx / MINUTE)]
        if not stored:
            return                          # nothing recent: a plain empty graph is clearer
        for bucket in range(min(stored), end, MINUTE):
            point = {"t": bucket + MINUTE, "rates": stored.get(bucket, {}), "cpu": None, "coarse": True}
            if bucket not in stored:
                point["gap"] = True
            self.ticks.append(point)
        # The part-minute between the last whole minute and this start-up.
        self.ticks.append({"t": now, "rates": {}, "cpu": None, "coarse": True, "gap": True})

    def reload_names(self):
        """Re-resolve names and duplicate flags from the database."""
        names = self.store.resolved_names()
        flags = self._find_duplicates(names)
        with self.cond:
            if names != self.names or flags != self.flags:
                self.names, self.flags = names, flags
                self.names_v += 1

    def _broadcast(self, message):
        """Caller must hold self.cond."""
        self.latest = json.dumps(message, separators=(",", ":"))
        self.seq += 1
        self.cond.notify_all()

    # --- persistence -----------------------------------------------------
    def flush(self):
        """Write the usage gathered since the last flush."""
        with self.cond:
            pending, self.pending = self.pending, {}
        self.store.add_usage(pending)
        self._flushed_at = time.monotonic()
        if time.monotonic() - self._pruned_at > PRUNE_EVERY_S or not self._pruned_at:
            self.store.prune_minutes(int(time.time()) - self.retention_s)
            self._pruned_at = time.monotonic()

    # --- poller ----------------------------------------------------------
    def _on_error(self, exc):
        with self.cond:
            self._broadcast({"type": "status", "error": f"router: {exc}"})

    def _device_bytes(self, interval):
        """Fold {(src, dst): [bytes, packets]} into {ip: [rx bytes, tx bytes]}."""
        moved = {}
        for (src, dst), (nbytes, _npkts) in interval.items():
            if not nbytes:
                continue
            src_local, dst_local = self.is_local(src), self.is_local(dst)
            if src_local and dst_local and not self.include_local:
                continue
            if src_local:
                moved.setdefault(src, [0, 0])[TX] += nbytes
            if dst_local:
                moved.setdefault(dst, [0, 0])[RX] += nbytes
        return moved

    def _read_cpu(self, api):
        """Router CPU load as [average %, busiest core %], or None if unavailable."""
        try:
            loads = [int(r["load"]) for r in api.talk(CPU_CORES_CMD)
                     if r.get("load", "").isdigit()]
            if not loads:                   # no per-core figures on this build
                total = api.talk(CPU_TOTAL_CMD)[0].get("cpu-load", "")
                loads = [int(total)] if total.isdigit() else []
        except (RosError, IndexError):
            return None
        except OSError:
            api.close()                     # stream is unusable; poller reconnects
            return None
        return [round(sum(loads) / len(loads)), max(loads)] if loads else None

    def run(self):
        """Poller thread. While paused only the CPU load is read, so the cost
        of the connection-table poll can be seen by comparing the two states."""
        polls = poll_forever(self.cfg, self._on_error, lambda: self.paused)
        for api, rows, elapsed, took_ms in polls:
            if self._reconnect:             # router settings changed: drop this session
                self._reconnect = False
                self._names_at = 0.0
                api.close()                 # poll_forever opens a new one with the new settings
                continue
            if time.monotonic() - self._names_at > NAME_REFRESH_S or not self._names_at:
                self._pull_router_facts(api)
                self.reload_names()
                self._names_at = time.monotonic()
            cpu = self._read_cpu(api)
            moved = {}
            rates = {}
            if rows is not None:
                interval = self.tracker.update(rows)
                if elapsed is None:
                    continue                # first poll only sets the baseline
                moved = self._device_bytes(interval)
                rates = {ip: [round(v[RX] / elapsed), round(v[TX] / elapsed)]
                         for ip, v in moved.items()}
            now = time.time()
            bucket = int(now) - int(now) % MINUTE
            tick = {"t": round(now, 1), "rates": rates, "cpu": cpu}
            if rows is None:
                tick["paused"] = True
            period = month_of(now)
            with self.cond:
                if period["key"] != self.period["key"]:
                    # A new month: every total starts again from zero. Nothing is
                    # deleted; the finished month stays in the usage tables.
                    self.period = period
                    self.totals = {}
                for ip, v in moved.items():
                    for cell in (self.totals.setdefault(ip, [0, 0]),
                                 self.pending.setdefault((bucket, ip), [0, 0])):
                        cell[RX] += v[RX]
                        cell[TX] += v[TX]
                self.ticks.append(tick)
                if cpu:
                    cell = self.cpu_minutes.setdefault(bucket, [0, 0, 0])
                    cell[0] += cpu[0]
                    cell[1] = max(cell[1], cpu[1])
                    cell[2] += 1
                    if len(self.cpu_minutes) > CPU_MINUTES + 5:
                        for old in sorted(self.cpu_minutes)[:-CPU_MINUTES]:
                            del self.cpu_minutes[old]
                self._broadcast({
                    "type": "tick", "period": self.period, "tick": tick,
                    "totals": self.totals, "names_v": self.names_v,
                    "conns": None if rows is None else len(rows),
                    "poll_ms": round(took_ms),
                })
            if time.monotonic() - self._flushed_at > FLUSH_S:
                self.flush()

    # --- client-facing ---------------------------------------------------
    def prefs(self):
        try:
            prefs = json.loads(self.store.get(PREFS_KEY, "{}"))
        except ValueError:
            prefs = {}
        return prefs if isinstance(prefs, dict) else {}

    def snapshot(self, prefs):
        """Caller must hold self.cond."""
        return json.dumps({
            "type": "init", "period": self.period,
            "history": list(self.ticks)[-INIT_TICKS:],
            "totals": self.totals, "names": self.names, "flags": self.flags,
            "names_v": self.names_v, "paused": self.paused, "prefs": prefs,
            "demo": self.demo,
        }, separators=(",", ":"))

    def tray_text(self):
        """One line on what the monitor is doing now, for the tray icon's tooltip."""
        with self.cond:
            tick = self.ticks[-1] if self.ticks else None
            error = json.loads(self.latest).get("error")
        if self.paused:
            return "polling paused"
        if error or tick is None:
            return error or "starting"
        down = sum(rate[RX] for rate in tick["rates"].values())
        up = sum(rate[TX] for rate in tick["rates"].values())
        return f"Down {fmt_bytes(down).strip()}/s   Up {fmt_bytes(up).strip()}/s"

    @property
    def demo(self):
        """True when the data is simulated (server.py --demo); the pages say so."""
        return bool(self.cfg.get("DEMO"))

    def names_json(self):
        with self.cond:
            return json.dumps({"names": self.names, "flags": self.flags, "names_v": self.names_v})

    def devices(self):
        """Every address the monitor knows, for the Settings page: its name from
        each source, the name in use, its hardware address and duplicate flags."""
        sources = {}
        for ip, source, name in self.store.name_rows():
            sources.setdefault(ip, {})[source] = name
        macs = {}
        for mac, ip, _first, last in self.store.sightings():     # newest first
            macs.setdefault(ip, {"mac": mac, "last_seen": last})
        with self.cond:
            names, flags, totals = dict(self.names), dict(self.flags), set(self.totals)
        return [{"ip": ip, "name": names.get(ip, ""), "sources": sources.get(ip, {}),
                 "flags": flags.get(ip, []), **macs.get(ip, {"mac": "", "last_seen": None})}
                for ip in sorted(set(sources) | set(macs) | totals, key=_ip_order)]

    def set_name(self, ip, name):
        """Set the hand-typed name for an address; an empty name removes it, so
        the router's or the imported name shows again."""
        ipaddress.ip_address(ip)            # raises ValueError if malformed
        name = name.strip()
        if name:
            self.store.set_names("manual", {ip: name})
        else:
            self.store.remove_name(ip, "manual")
        self.reload_names()

    def settings_view(self):
        """Current settings (never the password itself) and facts about this install."""
        values = {key: self.cfg.get(key, default) for key, (default, _check) in SETTINGS.items()}
        values["ROUTER_PASSWORD"] = ""
        return {
            "settings": values,
            "password_set": bool(self.cfg.get("ROUTER_PASSWORD")),
            "restart_keys": RESTART_KEYS,
            "info": {"database": self.store.stats(), "router": self.router_info,
                     "started": self.started, "pid": os.getpid(),
                     "python": sys.version.split()[0], "folder": APP_DIR,
                     "polling": not self.paused},
        }

    def update_settings(self, changes):
        """Validate and store changed settings. Router and monitoring settings
        apply at once; RESTART_KEYS wait for the next start. Returns the keys
        that changed. Raises ValueError naming the first bad value."""
        cleaned = {}
        for key, value in changes.items():
            if key not in SETTINGS:
                raise ValueError(f"{key}: not a setting")
            if key == "ROUTER_PASSWORD" and not str(value):
                continue                    # blank means "keep the current password"
            try:
                cleaned[key] = SETTINGS[key][1](value)
            except (TypeError, ValueError) as exc:
                raise ValueError(f"{key}: {exc}") from None
        changed = [key for key, value in cleaned.items() if self.cfg.get(key) != value]
        for key in changed:
            self.store.set(key, cleaned[key])
            self.cfg[key] = cleaned[key]
        if changed:
            self._apply_cfg()
            if any(key.startswith("ROUTER_") for key in changed):
                self._reconnect = True
        return changed

    def series(self, span):
        """Coarse points for live graph windows too long to draw per second.

        Up to an hour: 30-second averages from the per-second history in memory,
        with stored per-minute figures filling whatever memory does not reach
        (for example just after a restart). Longer: per-minute figures only.
        Each point is {"t": end of its interval, "rates": {ip: [rx/s, tx/s]}},
        plus "cpu" where known and "gap": True where nothing was recorded.
        """
        now = time.time()
        start = now - span
        self.flush()                        # include the seconds not yet on disk
        with self.cond:
            ticks = [t for t in self.ticks if not t.get("coarse")]   # real per-second readings only
            cpu_minutes = {b: list(v) for b, v in self.cpu_minutes.items()}

        fine_from = None                    # where the 30-second part begins
        if span <= HOUR and ticks:
            fine_from = int(max(start, ticks[0]["t"]))
            fine_from += -fine_from % MINUTE            # round up to a whole minute
            if fine_from >= now:
                fine_from = None            # memory does not yet hold a whole minute
        first = int(start) - int(start) % MINUTE + MINUTE
        stored_end = fine_from if fine_from is not None else int(now) - int(now) % MINUTE

        points = []
        stored = {}
        for bucket, ip, rx, tx in self.store.usage_rows(first, stored_end):
            stored.setdefault(bucket, {})[ip] = [round(rx / MINUTE), round(tx / MINUTE)]
        for bucket in range(first, stored_end, MINUTE):
            point = {"t": bucket + MINUTE, "rates": stored.get(bucket, {})}
            if bucket not in stored:
                point["gap"] = True
            cpu = cpu_minutes.get(bucket)
            if cpu:
                point["cpu"] = [round(cpu[0] / cpu[2]), cpu[1]]
            points.append(point)

        if fine_from is not None:
            groups = {}
            for tick in ticks:              # a tick at time t describes the second before t
                if tick["t"] > fine_from:
                    groups.setdefault(int((tick["t"] - fine_from - 1e-6) // FINE_STEP_S), []).append(tick)
            for index in range(int((now - fine_from) // FINE_STEP_S)):   # complete groups only
                group = groups.get(index, [])
                live = [t for t in group if not t.get("paused")]
                point = {"t": fine_from + (index + 1) * FINE_STEP_S, "rates": {}}
                if live:
                    sums = {}
                    for tick in live:
                        for ip, v in tick["rates"].items():
                            cell = sums.setdefault(ip, [0, 0])
                            cell[RX] += v[RX]
                            cell[TX] += v[TX]
                    point["rates"] = {ip: [round(v[RX] / len(live)), round(v[TX] / len(live))]
                                      for ip, v in sums.items()}
                else:
                    point["gap"] = True
                cpus = [t["cpu"] for t in group if t.get("cpu")]
                if cpus:
                    point["cpu"] = [round(sum(c[0] for c in cpus) / len(cpus)), max(c[1] for c in cpus)]
                points.append(point)
        return {"span": span, "points": points}

    def history(self, start, end, ip=None):
        """Stored usage between two epoch times for the History page: per-device
        totals, and usage over time in buckets sized to suit the range."""
        now = int(time.time())
        end = min(end, now)
        self.flush()
        span = max(end - start, 1)
        step = next((s for s in HISTORY_STEPS if span / s <= HISTORY_MAX_POINTS), HISTORY_STEPS[-1])
        if start < now - self.retention_s:
            step = max(step, HOUR)          # minute detail no longer exists that far back
        resolution = "minute" if step < HOUR else "hour"
        offset = time.localtime(start).tm_gmtoff
        points = {}
        for bucket, device, rx, tx in self.store.usage_rows(start, end, resolution, step, offset, ip):
            points.setdefault(bucket, {})[device] = [rx, tx]
        with self.cond:
            names = dict(self.names)
        return {
            "from": start, "to": end, "now": now, "step": step, "offset": offset,
            "devices": [{"ip": d, "name": names.get(d, ""), "rx": rx, "tx": tx}
                        for d, rx, tx in self.store.usage(start, end, resolution)],
            "points": [{"t": bucket, "d": points[bucket]} for bucket in sorted(points)],
        }

    def months(self):
        """Every calendar month that has stored usage, newest first."""
        self.flush()
        out = []
        for key, rx, tx, devices in self.store.months():
            year, month = (int(part) for part in key.split("-"))
            start = int(time.mktime((year, month, 1, 0, 0, 0, 0, 0, -1)))
            end = int(time.mktime((year + (month == 12), month % 12 + 1, 1, 0, 0, 0, 0, 0, -1)))
            out.append({"key": key, "label": time.strftime("%b %Y", time.localtime(start)),
                        "start": start, "end": end, "rx": rx, "tx": tx, "devices": devices})
        return out


# URL path -> (file beside this script, content type). Nothing else is served.
PAGES = {
    "/": ("index.html", "text/html; charset=utf-8"),
    "/index.html": ("index.html", "text/html; charset=utf-8"),
    "/history": ("history.html", "text/html; charset=utf-8"),
    "/settings": ("settings.html", "text/html; charset=utf-8"),
    "/common.js": ("common.js", "text/javascript; charset=utf-8"),
    "/common.css": ("common.css", "text/css; charset=utf-8"),
}


class Handler(BaseHTTPRequestHandler):
    monitor = None                # set in main()
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt, *args):
        pass

    def _send(self, code, body, ctype="text/plain; charset=utf-8"):
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(body)

    def _json(self, obj):
        self._send(200, json.dumps(obj).encode(), "application/json")

    def do_GET(self):
        url = urlsplit(self.path)
        query = {key: values[0] for key, values in parse_qs(url.query).items()}
        mon = self.monitor
        if url.path in PAGES:
            name, ctype = PAGES[url.path]
            with open(os.path.join(RESOURCE_DIR, name), "rb") as fh:
                self._send(200, fh.read(), ctype)
        elif url.path == "/events":
            self._stream()
        elif url.path == "/api/names":
            self._send(200, mon.names_json().encode(), "application/json")
        elif url.path == "/api/prefs":
            self._json({**mon.prefs(), "demo": mon.demo})       # "demo" is a fact about the server, not a saved choice
        elif url.path == "/api/months":
            self._json(mon.months())
        elif url.path == "/api/devices":
            self._json(mon.devices())
        elif url.path == "/api/settings":
            self._json(mon.settings_view())
        elif url.path in ("/api/series", "/api/history"):
            try:
                if url.path == "/api/series":
                    result = mon.series(min(int(query["span"]), MAX_SERIES_SPAN))
                else:
                    result = mon.history(int(query["from"]), int(query["to"]), query.get("ip"))
            except (KeyError, ValueError):
                self._send(400, b"missing or non-numeric query parameter")
                return
            self._json(result)
        else:
            self._send(404, b"not found")

    def do_POST(self):
        # Browsers only attach a custom header to same-origin requests (or after
        # a CORS preflight, which this server never grants), so requiring one
        # stops other web pages from driving these endpoints.
        if self.headers.get("X-Traffic-Monitor") != "1":
            self._send(403, b"missing X-Traffic-Monitor header")
            return
        length = int(self.headers.get("Content-Length") or 0)
        if length > MAX_BODY:
            self._send(413, b"body too large")
            return
        body = self.rfile.read(length) if length else b""
        mon = self.monitor
        if self.path == "/api/shutdown":
            # shutdown() waits for the serving loop, so it must not run on a
            # request thread that the loop may itself be waiting for.
            threading.Thread(target=self.server.shutdown, daemon=True).start()
        elif self.path in ("/api/pause", "/api/resume"):
            mon.paused = self.path == "/api/pause"
        elif self.path in ("/api/prefs", "/api/name", "/api/settings"):
            try:
                data = json.loads(body)
            except ValueError:
                data = None
            if not isinstance(data, dict):
                self._send(400, b"expected a JSON object")
                return
            try:
                if self.path == "/api/prefs":
                    # Merged, not replaced: each page saves only its own choices.
                    prefs = {**mon.prefs(), **data}
                    mon.store.set(PREFS_KEY, json.dumps(prefs, separators=(",", ":")))
                elif self.path == "/api/name":
                    mon.set_name(str(data.get("ip", "")), str(data.get("name", "")))
                else:
                    self._json({"changed": mon.update_settings(data)})
                    return
            except ValueError as exc:
                self._send(400, str(exc).encode())
                return
        else:
            self._send(404, b"not found")
            return
        self._send(200, b"ok")

    def _stream(self):
        mon = self.monitor
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Cache-Control", "no-store")
        self.send_header("Connection", "close")
        self.end_headers()
        self.close_connection = True
        prefs = mon.prefs()
        try:
            with mon.cond:
                seq = mon.seq
                payload = mon.snapshot(prefs)
            self.wfile.write(f"data: {payload}\n\n".encode())
            self.wfile.flush()
            while True:
                with mon.cond:
                    fresh = mon.cond.wait_for(lambda: mon.seq != seq, SSE_KEEPALIVE_S)
                    seq = mon.seq
                    payload = mon.latest
                self.wfile.write(f"data: {payload}\n\n".encode() if fresh else b": keepalive\n\n")
                self.wfile.flush()
        except OSError:
            pass                            # browser went away


def load_config(store):
    """Settings live in the database. .env only supplies values not stored yet."""
    env_path = os.path.join(APP_DIR, ".env")
    if os.path.exists(env_path):
        store.seed_settings(load_env(env_path))
    names_path = os.path.join(APP_DIR, REFERENCE_NAMES_FILE)
    if not store.get(IMPORTED_KEY) and os.path.exists(names_path):
        count, notes = store.import_names(names_path)
        store.set(IMPORTED_KEY, time.strftime("%Y-%m-%d %H:%M:%S"))
        print(f"imported {count} reference names from {REFERENCE_NAMES_FILE}")
        for note in notes:
            print("  " + note)
    cfg = store.settings()
    if "ROUTER_HOST" not in cfg:
        raise SystemExit(f"No router configured. Put a .env file (see .env.example) in {APP_DIR}"
                         + ("" if FROZEN else ", or run: py -3 db.py set ROUTER_HOST <ip>"))
    return cfg


class ExclusiveServer(ThreadingHTTPServer):
    """The stock server sets SO_REUSEADDR, which on Windows lets a second copy
    bind the same port and silently share it. Refuse instead."""
    allow_reuse_address = False
    daemon_threads = True

    def handle_error(self, request, client_address):
        """A browser dropping its connection is routine, not worth a traceback."""
        if not isinstance(sys.exc_info()[1], ConnectionError):
            super().handle_error(request, client_address)


def pid_file(port):
    return os.path.join(APP_DIR, f"server-{port}.pid")


def port_open(port):
    with socket.socket() as probe:
        probe.settimeout(1)
        return probe.connect_ex(("127.0.0.1", port)) == 0


def stop_running(port):
    """Stop the copy listening on `port`: ask it to shut down cleanly (so it
    saves its data first) and, if it does not go, end the process recorded in
    its pid file. Works no matter how or where that copy was started."""
    if port_open(port):
        request = urllib.request.Request(f"http://127.0.0.1:{port}/api/shutdown", data=b"",
                                         method="POST", headers={"X-Traffic-Monitor": "1"})
        try:
            urllib.request.urlopen(request, timeout=5).read()
        except OSError:
            pass                            # older copy, or not ours; fall through
        for _ in range(STOP_WAIT_S * 4):
            if not port_open(port):
                print(f"server on port {port} stopped")
                return
            time.sleep(0.25)
    try:
        with open(pid_file(port), encoding="ascii") as fh:
            pid = int(fh.read().strip())
    except (OSError, ValueError):
        print(f"port {port} is still in use but there is no pid file to act on" if port_open(port)
              else f"no server is running on port {port}")
        return
    if os.name == "nt":
        # Only ever force-kill the monitor (Python, or the packaged .exe): a
        # stale pid file could otherwise point at something unrelated that
        # reused the number.
        listing = subprocess.run(["tasklist", "/FI", f"PID eq {pid}", "/FO", "CSV", "/NH"], capture_output=True,
                                 text=True, creationflags=CREATE_NO_WINDOW).stdout.lower()
        if "python" in listing or os.path.basename(sys.executable).lower() in listing:
            subprocess.run(["taskkill", "/PID", str(pid), "/T", "/F"], capture_output=True,
                           creationflags=CREATE_NO_WINDOW)
            print(f"server process {pid} ended by force")
        else:
            print(f"no server is running on port {port}")
    else:
        try:
            os.kill(pid, signal.SIGTERM)
            print(f"server process {pid} told to stop")
        except OSError:
            print(f"no server is running on port {port}")
    try:
        os.remove(pid_file(port))
    except OSError:
        pass


def load_demo_config(store):
    """Settings for demo mode. It has its own database and port, so it can run
    beside the real monitor, and it never reads .env or ips.txt. The first run
    seeds the database with invented history."""
    from demo import MINUTE_DAYS, seed_history
    store.seed_settings({"ROUTER_HOST": "demo-router", "ROUTER_USER": "demo", "ROUTER_PASSWORD": "demo",
                         "LISTEN_PORT": str(DEMO_PORT), "MINUTE_RETENTION_DAYS": str(MINUTE_DAYS)})
    rows = seed_history(store)
    if rows:
        print(f"demo: seeded {rows} rows of invented history")
    cfg = store.settings()
    cfg["DEMO"] = "1"                       # not stored: it is what --demo means, every run
    return cfg


def use_log_file():
    """With no console (the packaged .exe) there is nowhere to print, and
    Python has no output streams at all, so send both to a log file beside the
    program. Returns True if that was needed."""
    # No console leaves the streams as None; older PyInstaller versions put a
    # do-nothing "NullWriter" there instead.
    if not any(stream is None or type(stream).__name__ == "NullWriter" for stream in (sys.stdout, sys.stderr)):
        return False
    path = os.path.join(APP_DIR, LOG_FILE)
    try:
        fresh = os.path.getsize(path) > LOG_MAX_BYTES
    except OSError:
        fresh = True
    try:
        log = open(path, "w" if fresh else "a", encoding="utf-8", buffering=1)
    except OSError:                         # folder not writable: carry on silently
        log = open(os.devnull, "w", encoding="utf-8")
    sys.stdout = sys.stderr = log
    print(time.strftime("--- %Y-%m-%d %H:%M:%S"), " ".join(sys.argv[1:]))
    return True


def serve_with_tray(httpd, monitor, host, port):
    """Serve the dashboard on a second thread while this one runs the tray
    icon. Exit from the icon's menu stops the server; the server being stopped
    some other way (--stop, a page) takes the icon down."""
    base = f"http://{'127.0.0.1' if host in ('0.0.0.0', '') else host}:{port}"

    def opener(page):
        return lambda: webbrowser.open(base + page)

    def toggle_polling():
        monitor.paused = not monitor.paused

    icon = tray.Tray(
        tooltip=lambda: f"{APP_NAME}{' (demo)' if monitor.demo else ''}\n{monitor.tray_text()}",
        icon_path=os.path.join(RESOURCE_DIR, ICON_FILE),
        items=[("Open dashboard", opener("/")),
               ("History", opener("/history")),
               ("Settings", opener("/settings")),
               None,
               (lambda: "Resume polling the router" if monitor.paused else "Pause polling the router",
                toggle_polling),
               None,
               ("Exit", lambda: icon.stop())],
        on_double_click=opener("/"))

    def serve():
        try:
            httpd.serve_forever()
        finally:
            icon.stop()

    server = threading.Thread(target=serve, daemon=True)
    server.start()
    signal.signal(signal.SIGINT, lambda *_: icon.stop())    # Ctrl+C, when there is a console
    try:
        icon.run()
    finally:
        httpd.shutdown()
        server.join()


def main():
    demo = "--demo" in sys.argv
    store = Store(os.path.join(APP_DIR, DEMO_DB) if demo else None)
    cfg = load_demo_config(store) if demo else load_config(store)
    host = cfg.get("LISTEN_HOST", DEFAULT_LISTEN_HOST)
    try:
        _listen_host(host)
    except ValueError:
        # An address this PC does not have (typed wrongly, or the PC's address
        # changed). The Settings page is where it is put right, so the server
        # must still start: go back to the default rather than refuse to run.
        print(f"LISTEN_HOST was {host!r}, which is not an address of this PC; "
              f"set back to {DEFAULT_LISTEN_HOST}")
        host = cfg["LISTEN_HOST"] = DEFAULT_LISTEN_HOST
        store.set("LISTEN_HOST", host)
    port = int(cfg.get("LISTEN_PORT", 8765))
    if "--port" in sys.argv:                # one-off override, e.g. for a test copy
        port = int(sys.argv[sys.argv.index("--port") + 1])
    if "--stop" in sys.argv:
        store.close()
        stop_running(port)
        return
    program = os.path.basename(sys.executable) if FROZEN else "py -3 server.py"
    stop_hint = f"{program} {'--demo ' if demo else ''}--stop"
    try:
        httpd = ExclusiveServer((host, port), Handler)
    except OSError as exc:
        raise SystemExit(f"Cannot listen on {host}:{port} ({exc}). Another copy is probably running; "
                         f"stop it with: {stop_hint}") from None

    with open(pid_file(port), "w", encoding="ascii") as fh:
        fh.write(str(os.getpid()))
    monitor = Monitor(cfg, store)
    Handler.monitor = monitor
    threading.Thread(target=monitor.run, daemon=True).start()
    # The icon is the only sign of life a program without a console has, so it
    # is on by default there (the packaged .exe); with a console it is opt-in.
    with_tray = (tray.AVAILABLE and "--no-tray" not in sys.argv
                 and ("--tray" in sys.argv or FROZEN or HEADLESS))
    print(f"{APP_NAME}: watching {cfg['ROUTER_HOST']}, dashboard on http://{host}:{port}  "
          f"({'Exit on the tray icon' if with_tray else 'Ctrl+C here'}, or {stop_hint} from anywhere)")
    try:
        if with_tray:
            serve_with_tray(httpd, monitor, host, port)
        else:
            httpd.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        try:
            os.remove(pid_file(port))
        except OSError:
            pass
        monitor.flush()
        store.close()


HEADLESS = use_log_file() if __name__ == "__main__" else False

if __name__ == "__main__":
    try:
        main()
    except SystemExit as exc:
        if HEADLESS and isinstance(exc.code, str):
            print(exc.code)                 # into the log, and where it will be seen
            tray.message_box(APP_NAME, exc.code)
            sys.exit(1)
        raise
    except Exception:
        if HEADLESS:                        # nobody is watching the log: say that it died, and where to look
            import traceback
            traceback.print_exc()
            tray.message_box(APP_NAME, f"The monitor stopped on an error. Details are in {LOG_FILE} in {APP_DIR}")
            sys.exit(1)
        raise
