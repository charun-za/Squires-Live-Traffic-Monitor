"""SQLite storage for the traffic monitor: settings, device names, totals, usage history.

Everything lives in one file: traffic.db next to this script, unless the
TRAFFIC_DB environment variable or a DB_PATH line in .env names another place.
Command line:

    py -3 db.py show                  list settings (password masked)
    py -3 db.py set KEY VALUE         change a setting; restart server.py to apply
    py -3 db.py names                 list device names and where each came from
    py -3 db.py import FILE           import "ip=name" lines as reference names
"""
import ipaddress
import os
import sqlite3
import sys
import threading
import time

HERE = os.path.dirname(os.path.abspath(__file__))
MINUTE, HOUR = 60, 3600


def db_path():
    """Where the database file lives. It cannot be a stored setting, because
    the settings are inside it, so it comes from outside: the TRAFFIC_DB
    environment variable, else DB_PATH in .env, else traffic.db beside the code."""
    path = os.environ.get("TRAFFIC_DB")
    env_file = os.path.join(HERE, ".env")
    if not path and os.path.exists(env_file):
        from traffic import load_env        # traffic.py owns the .env format
        path = load_env(env_file).get("DB_PATH")
    return os.path.abspath(path) if path else os.path.join(HERE, "traffic.db")

# Where a device name can come from, strongest first:
#   manual         set by hand for this monitor
#   lease-comment  the comment on the router's DHCP lease
#   import         a reference file such as Attix5's ips.txt
#   lease-host     the host name the device announced to the DHCP server
NAME_PRIORITY = ("manual", "lease-comment", "import", "lease-host")

SCHEMA = """
CREATE TABLE IF NOT EXISTS settings (
    key   TEXT PRIMARY KEY,
    value TEXT NOT NULL
) WITHOUT ROWID;
CREATE TABLE IF NOT EXISTS names (
    ip      TEXT NOT NULL,
    source  TEXT NOT NULL,
    name    TEXT NOT NULL,
    updated INTEGER NOT NULL,
    PRIMARY KEY (ip, source)
) WITHOUT ROWID;
-- Month-to-date totals are summed from usage_hour, so the separate totals
-- table used by the first version is no longer needed.
DROP TABLE IF EXISTS totals;
CREATE TABLE IF NOT EXISTS usage_minute (
    bucket INTEGER NOT NULL,
    ip     TEXT NOT NULL,
    rx     INTEGER NOT NULL,
    tx     INTEGER NOT NULL,
    PRIMARY KEY (bucket, ip)
) WITHOUT ROWID;
CREATE TABLE IF NOT EXISTS usage_hour (
    bucket INTEGER NOT NULL,
    ip     TEXT NOT NULL,
    rx     INTEGER NOT NULL,
    tx     INTEGER NOT NULL,
    PRIMARY KEY (bucket, ip)
) WITHOUT ROWID;
-- Which hardware (MAC) address has been seen using which IP address, from the
-- router's ARP table. Duplicate detection is built on this.
CREATE TABLE IF NOT EXISTS sightings (
    mac        TEXT NOT NULL,
    ip         TEXT NOT NULL,
    first_seen INTEGER NOT NULL,
    last_seen  INTEGER NOT NULL,
    PRIMARY KEY (mac, ip)
) WITHOUT ROWID;
"""

ADD_USAGE = """
INSERT INTO {table} (bucket, ip, rx, tx) VALUES (?, ?, ?, ?)
ON CONFLICT (bucket, ip) DO UPDATE SET rx = rx + excluded.rx, tx = tx + excluded.tx
"""


class Store:
    """One SQLite connection shared by the poller and the HTTP threads."""

    def __init__(self, path=None):
        self.path = path or db_path()
        self.lock = threading.Lock()
        self.db = sqlite3.connect(self.path, check_same_thread=False)
        self.db.execute("PRAGMA journal_mode=WAL")
        self.db.execute("PRAGMA synchronous=NORMAL")
        self.db.executescript(SCHEMA)

    def close(self):
        with self.lock:
            self.db.close()

    # --- settings --------------------------------------------------------
    def settings(self):
        with self.lock:
            return dict(self.db.execute("SELECT key, value FROM settings"))

    def get(self, key, default=None):
        with self.lock:
            row = self.db.execute("SELECT value FROM settings WHERE key = ?", (key,)).fetchone()
        return row[0] if row else default

    def set(self, key, value):
        with self.lock, self.db:
            self.db.execute("INSERT INTO settings (key, value) VALUES (?, ?) "
                            "ON CONFLICT (key) DO UPDATE SET value = excluded.value",
                            (key, str(value)))

    def seed_settings(self, defaults):
        """Add settings that are not stored yet; never overwrites."""
        with self.lock, self.db:
            self.db.executemany("INSERT OR IGNORE INTO settings (key, value) VALUES (?, ?)",
                                list(defaults.items()))

    # --- device names ----------------------------------------------------
    def set_names(self, source, names, known_ips=()):
        """Store names from one source. IPs in known_ips that have no name in
        this batch lose their old name from this source; other IPs keep theirs,
        so devices that have left the network stay named in the history."""
        now = int(time.time())
        gone = [ip for ip in known_ips if ip not in names]
        with self.lock, self.db:
            self.db.executemany(
                "INSERT INTO names (ip, source, name, updated) VALUES (?, ?, ?, ?) "
                "ON CONFLICT (ip, source) DO UPDATE SET name = excluded.name, updated = excluded.updated "
                "WHERE name <> excluded.name",
                [(ip, source, name, now) for ip, name in names.items()])
            self.db.executemany("DELETE FROM names WHERE ip = ? AND source = ?",
                                [(ip, source) for ip in gone])

    def import_names(self, path, source="import"):
        """Read "ip=name" lines. Returns (number stored, list of skipped-line notes)."""
        names, notes = {}, []
        with open(path, encoding="utf-8", errors="replace") as fh:
            for lineno, raw in enumerate(fh, 1):
                line = raw.strip()
                if not line or line.startswith("#"):
                    continue
                ip, sep, name = line.partition("=")
                ip, name = ip.strip(), name.strip()
                if not sep or not name:
                    continue                # an address with no name carries nothing
                try:
                    ipaddress.ip_address(ip)
                except ValueError:
                    notes.append(f"line {lineno}: '{ip}' is not a valid address")
                    continue
                if ip in names:
                    notes.append(f"line {lineno}: {ip} listed again as '{name}', "
                                 f"kept '{names[ip]}'")
                    continue
                names[ip] = name
        self.set_names(source, names)
        return len(names), notes

    def remove_name(self, ip, source):
        with self.lock, self.db:
            self.db.execute("DELETE FROM names WHERE ip = ? AND source = ?", (ip, source))

    # --- hardware addresses ----------------------------------------------
    def record_sightings(self, pairs):
        """pairs: [(mac, ip)] present on the network right now."""
        now = int(time.time())
        with self.lock, self.db:
            self.db.executemany(
                "INSERT INTO sightings (mac, ip, first_seen, last_seen) VALUES (?, ?, ?, ?) "
                "ON CONFLICT (mac, ip) DO UPDATE SET last_seen = excluded.last_seen",
                [(mac, ip, now, now) for mac, ip in pairs])

    def sightings(self, since=0):
        """[(mac, ip, first_seen, last_seen)] last seen at or after `since`, newest first."""
        with self.lock:
            return self.db.execute("SELECT mac, ip, first_seen, last_seen FROM sightings "
                                   "WHERE last_seen >= ? ORDER BY last_seen DESC", (since,)).fetchall()

    def stats(self):
        """Figures for the settings page: file size and how much is stored."""
        with self.lock:
            one = lambda sql: self.db.execute(sql).fetchone()[0]
            counts = {
                "minute_rows": one("SELECT COUNT(*) FROM usage_minute"),
                "hour_rows": one("SELECT COUNT(*) FROM usage_hour"),
                "first_data": one("SELECT MIN(bucket) FROM usage_hour"),
                "names": one("SELECT COUNT(DISTINCT ip) FROM names"),
                "hardware_addresses": one("SELECT COUNT(DISTINCT mac) FROM sightings"),
            }
        size = sum(os.path.getsize(self.path + suffix) for suffix in ("", "-wal", "-shm")
                   if os.path.exists(self.path + suffix))
        return {"path": self.path, "size": size, **counts}

    def name_rows(self):
        with self.lock:
            return self.db.execute("SELECT ip, source, name FROM names").fetchall()

    def resolved_names(self):
        """{ip: name}, taking the strongest source available for each address."""
        rank = {source: i for i, source in enumerate(NAME_PRIORITY)}
        best = {}
        for ip, source, name in self.name_rows():
            r = rank.get(source, len(rank))
            if ip not in best or r < best[ip][0]:
                best[ip] = (r, name)
        return {ip: name for ip, (_r, name) in best.items()}

    # --- usage history ---------------------------------------------------
    def add_usage(self, moved):
        """moved: {(minute bucket, ip): [rx bytes, tx bytes]}. Adds to both resolutions."""
        if not moved:
            return
        minute = [(bucket, ip, v[0], v[1]) for (bucket, ip), v in moved.items()]
        hour = [(bucket - bucket % HOUR, ip, rx, tx) for bucket, ip, rx, tx in minute]
        with self.lock, self.db:
            self.db.executemany(ADD_USAGE.format(table="usage_minute"), minute)
            self.db.executemany(ADD_USAGE.format(table="usage_hour"), hour)

    def bulk_usage(self, resolution, rows):
        """Write ready-made buckets [(bucket, ip, rx, tx)] straight into one
        resolution's table, replacing any already there. For loading prepared
        data (the demo history); live usage goes through add_usage."""
        table = "usage_hour" if resolution == "hour" else "usage_minute"
        with self.lock, self.db:
            self.db.executemany(f"INSERT OR REPLACE INTO {table} (bucket, ip, rx, tx) VALUES (?, ?, ?, ?)", rows)

    def prune_minutes(self, before):
        with self.lock, self.db:
            return self.db.execute("DELETE FROM usage_minute WHERE bucket < ?", (before,)).rowcount

    def usage_rows(self, start, end, resolution="minute", step=None, offset=0, ip=None):
        """Usage over time: [(bucket start, ip, rx, tx)] in time order for stored
        buckets starting in [start, end). With `step` (seconds) the stored
        buckets are merged into wider ones; `offset` is the local UTC offset in
        seconds, so that day-sized steps begin at local midnight. `ip` limits
        the result to one device."""
        table = "usage_hour" if resolution == "hour" else "usage_minute"
        key = "bucket"
        if step:
            step, offset = int(step), int(offset)
            key = f"(bucket + {offset}) - (bucket + {offset}) % {step} - {offset}"
        where, args = "bucket >= ? AND bucket < ?", [start, end]
        if ip:
            where += " AND ip = ?"
            args.append(ip)
        with self.lock:
            return self.db.execute(
                f"SELECT {key} AS b, ip, SUM(rx), SUM(tx) FROM {table} WHERE {where} "
                "GROUP BY b, ip ORDER BY b", args).fetchall()

    def months(self):
        """[(local 'YYYY-MM', rx, tx, device count)] for every month with data, newest first."""
        with self.lock:
            return self.db.execute(
                "SELECT strftime('%Y-%m', bucket, 'unixepoch', 'localtime') AS m, "
                "SUM(rx), SUM(tx), COUNT(DISTINCT ip) FROM usage_hour GROUP BY m ORDER BY m DESC").fetchall()

    def usage(self, start, end=None, resolution="minute"):
        """Per-device [(ip, rx, tx)] for buckets starting in [start, end), biggest
        first. end=None means up to now. Hourly figures are kept indefinitely;
        minute figures only for the retention period."""
        table = "usage_hour" if resolution == "hour" else "usage_minute"
        if end is None:
            end = 1 << 62
        with self.lock:
            return self.db.execute(
                f"SELECT ip, SUM(rx), SUM(tx) FROM {table} WHERE bucket >= ? AND bucket < ? "
                "GROUP BY ip ORDER BY SUM(rx) + SUM(tx) DESC", (start, end)).fetchall()


def _cli(argv):
    store = Store()
    cmd = argv[0] if argv else "show"
    if cmd == "show":
        for key, value in sorted(store.settings().items()):
            print(f"{key} = {'********' if 'PASSWORD' in key else value}")
    elif cmd == "set" and len(argv) == 3:
        store.set(argv[1], argv[2])
        print(f"{argv[1]} saved; restart server.py to apply")
    elif cmd == "names":
        resolved = store.resolved_names()
        by_ip = {}
        for ip, source, name in store.name_rows():
            by_ip.setdefault(ip, []).append(f"{source}: {name}")
        for ip in sorted(by_ip, key=ipaddress.ip_address):
            print(f"{ip:<16}{resolved[ip]:<34}{' | '.join(sorted(by_ip[ip]))}")
    elif cmd == "import" and len(argv) == 2:
        count, notes = store.import_names(argv[1])
        print(f"{count} names imported from {argv[1]}")
        for note in notes:
            print("  " + note)
    else:
        print(__doc__)
    store.close()


if __name__ == "__main__":
    _cli(sys.argv[1:])
