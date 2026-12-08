"""Demo mode: a simulated router and a seeded history, so the whole monitor can
be shown without a real network (py -3 server.py --demo).

Nothing here talks to a router or touches the real database. DemoRouter
stands in for rosapi.RosApi and answers the same commands with invented
devices whose traffic rises and falls by itself, so every part of the real
pipeline (polling, per-device totals, names, duplicate detection, storage) runs
exactly as it does live. seed_history() fills a fresh demo database with
several weeks of plausible usage so the History page has months, busy
evenings and a few monitoring gaps to show.

All names and addresses are made up. Remote addresses come from 203.0.113.0/24,
a range reserved for documentation.
"""
import math
import random
import time

MINUTE, HOUR, DAY = 60, 3600, 86400
# The live simulation is deliberately busier than a real household, so the
# graph has plenty going on. Seeded at that rate the history would run to
# terabytes a day, so past usage is scaled down to a believable monthly total
# (around a terabyte for this many devices).
HISTORY_SCALE = 0.12
# Days of per-minute detail in the seeded history. The demo server sets its
# "keep minute detail" setting to the same number, so the History page asks for
# hourly figures further back instead of finding the minutes missing and
# showing the whole period as unmonitored.
MINUTE_DAYS = 8

# How each kind of device behaves. A device idles at a trickle and now and then
# starts a "session" of real traffic:
#   idle_down, idle_up   bytes/s while idle
#   down, up             bytes/s during a session (average)
#   on_s, off_s          typical length of a session, and of the quiet between
#   pulse                (seconds on, cycle length): the session's traffic comes
#                        in bursts, like video being fetched a chunk at a time
#   busy                 which hours it is active in the seeded history
PROFILES = {
    "download": dict(idle_down=3e3, idle_up=2e3, down=9e6, up=0.2e6, on_s=40, off_s=300, pulse=None, busy="people"),
    "stream": dict(idle_down=2e3, idle_up=1e3, down=1.1e6, up=40e3, on_s=900, off_s=400, pulse=(4, 10), busy="people"),
    "browse": dict(idle_down=1e3, idle_up=800, down=420e3, up=40e3, on_s=10, off_s=28, pulse=None, busy="people"),
    "game": dict(idle_down=2e3, idle_up=1e3, down=160e3, up=70e3, on_s=1200, off_s=700, pulse=None, busy="people"),
    "call": dict(idle_down=2e3, idle_up=1e3, down=190e3, up=170e3, on_s=400, off_s=800, pulse=None, busy="office"),
    "tenant": dict(idle_down=5e3, idle_up=2e3, down=0.9e6, up=70e3, on_s=600, off_s=300, pulse=(5, 12), busy="people"),
    "upload": dict(idle_down=2e3, idle_up=2e3, down=90e3, up=3.2e6, on_s=90, off_s=420, pulse=None, busy="night"),
    "camera": dict(idle_down=1e3, idle_up=210e3, down=0, up=0, on_s=1, off_s=1e9, pulse=None, busy="always"),
    "iot": dict(idle_down=400, idle_up=300, down=6e3, up=2e3, on_s=3, off_s=60, pulse=None, busy="always"),
}

# (last part of the address, lease comment, announced host name, profile, has a DHCP lease)
# Three situations are planted on purpose so the duplicate warnings have
# something to find; see DemoRouter._arp().
LAN = "192.168.10."
DEVICES = [
    (10, "Office PC", "DESKTOP-OFFICE", "download", True),
    (11, "Living Room TV", "LivingRoomTV", "stream", True),
    (12, "Media Server", "media-srv", "upload", True),
    (13, "NAS", "nas", "upload", True),                 # same hardware address as .14
    (14, "NAS", "nas", "iot", True),
    (15, "Gaming Console", "console", "game", True),
    (16, "Work Laptop", "WORK-LT-0412", "call", True),
    (17, "Laptop - Sam", "sams-laptop", "browse", True),
    (18, "Phone - Alex", "Pixel-8", "browse", True),
    (19, "Phone - Jo", "Galaxy-S23", "stream", True),
    (20, "Tablet", "iPad", "stream", True),
    (21, "Kids Tablet", "Fire-HD", "stream", True),
    (22, "Smart Speaker", "speaker-kitchen", "iot", True),
    (23, "Thermostat", "thermostat", "iot", True),
    (24, "Doorbell Cam", "doorbell", "camera", True),
    (25, "Garage Cam", "cam-garage", "camera", True),
    (26, "Garden Cam", "cam-garden", "camera", True),
    (27, "Printer", "printer", "iot", True),
    (28, "Robot Vacuum", "vacuum", "iot", True),
    (29, "Solar Inverter", "inverter", "iot", True),
    (30, "E-reader", "kindle", "iot", True),
    (31, "Home Hub", "hub", "iot", True),
    (32, "Guest Phone", "iPhone", "browse", True),      # same name as .33
    (33, "Guest Phone", "Android", "browse", True),
    (34, "", "ESP-4F21A0", "iot", True),                # no comment: shows the announced name
    (35, "", "", "browse", False),                      # no lease at all: shows only its address
    (36, "Backup Box", "backup", "upload", True),
    (37, "Test Bench", "bench", "download", True),      # two hardware addresses claim this one
]
OTHER_SUBNETS = [("192.168.20.2", "Cottage 1 Router", "TL-WR840N", "tenant"),
                 ("192.168.30.2", "Cottage 2 Router", "Archer-C6", "tenant")]


class DemoDevice:
    """One invented device and the traffic it is producing right now."""

    def __init__(self, index, ip, comment, host, profile, leased):
        self.ip, self.comment, self.host, self.leased = ip, comment, host, leased
        self.mac = "02:00:5E:10:00:%02X" % index
        self.profile = PROFILES[profile]
        self.kind = profile
        self.remote = "203.0.113.%d" % (10 + index)
        self.port = 49152 + index
        self.phase = random.uniform(0, 100)
        self.wobble = random.uniform(40, 160)           # seconds per swing of the idle trickle
        self.tempo = random.uniform(0.7, 1.6)            # each device bursts at its own pace, so they do not all pulse in step
        share = self.profile["on_s"] / (self.profile["on_s"] + self.profile["off_s"])
        self.active = random.random() < share
        self.until = time.monotonic() + random.uniform(0, self.profile["on_s" if self.active else "off_s"])
        self.level = random.uniform(0.45, 1.25)
        self.up_bytes = self.down_bytes = 0.0

    def rate(self, now):
        """(download, upload) in bytes per second at monotonic time `now`."""
        p = self.profile
        if now >= self.until:
            self.active = not self.active
            self.until = now + random.expovariate(1 / p["on_s" if self.active else "off_s"])
            self.level = random.uniform(0.45, 1.25)
        swing = 1 + 0.25 * math.sin(now / self.wobble + self.phase)
        down = p["idle_down"] * swing * random.uniform(0.6, 1.4)
        up = p["idle_up"] * swing * random.uniform(0.6, 1.4)
        if self.active:
            gate = 1.0
            if p["pulse"]:
                on_len, cycle = (seconds * self.tempo for seconds in p["pulse"])
                # Scaled so the bursts average out to the session's stated rate.
                gate = cycle / on_len if (now + self.phase) % cycle < on_len else 0.03
            down += p["down"] * self.level * gate * random.uniform(0.8, 1.2)
            up += p["up"] * self.level * gate * random.uniform(0.8, 1.2)
        return down, up

    def average(self):
        """Long-run (download, upload) bytes per second, for seeding the history."""
        p = self.profile
        share = p["on_s"] / (p["on_s"] + p["off_s"])
        return p["idle_down"] + p["down"] * share * 0.85, p["idle_up"] + p["up"] * share * 0.85


def make_devices():
    devices = [DemoDevice(last, LAN + str(last), comment, host, profile, leased)
               for last, comment, host, profile, leased in DEVICES]
    devices += [DemoDevice(200 + i, ip, comment, host, profile, True)
                for i, (ip, comment, host, profile) in enumerate(OTHER_SUBNETS)]
    by_ip = {d.ip: d for d in devices}
    by_ip[LAN + "14"].mac = by_ip[LAN + "13"].mac       # one machine on two addresses
    return devices


class DemoRouter:
    """Stands in for rosapi.RosApi. Each read of the connection table moves the
    simulated traffic on by however much real time has passed."""

    def __init__(self):
        self.closed = False
        self.devices = make_devices()
        self.last = time.monotonic()
        self.load = 6.0                                  # smoothed CPU load, per cent

    def close(self):
        self.closed = True

    def login(self, user, password):
        pass

    def talk(self, words):
        command = words[0]
        if command == "/ip/firewall/connection/print":
            return self._connections()
        if command == "/ip/dhcp-server/lease/print":
            return [dict({"address": d.ip, "mac-address": d.mac},
                         **({"comment": d.comment} if d.comment else {}),
                         **({"host-name": d.host} if d.host else {}))
                    for d in self.devices if d.leased]
        if command == "/ip/arp/print":
            return self._arp()
        if command == "/system/resource/cpu/print":
            return [{"load": str(max(0, min(100, round(self.load * factor + random.uniform(-2, 2)))))}
                    for factor in (1.9, 0.9, 0.7, 0.5)]  # one core does most of the work, as on the real router
        if command == "/system/resource/print":
            return [{"cpu-load": str(round(self.load)), "board-name": "Demo Router",
                     "version": "demo", "uptime": "3w2d4h"}]
        if command == "/system/identity/print":
            return [{"name": "demo-router"}]
        return []

    def _arp(self):
        rows = [{"address": d.ip, "mac-address": d.mac} for d in self.devices]
        # A second machine answering for the Test Bench's address: an IP conflict.
        rows.append({"address": LAN + "37", "mac-address": "02:00:5E:10:00:FE"})
        return rows

    def _connections(self):
        now = time.monotonic()
        elapsed, self.last = now - self.last, now
        total = 0.0
        rows = []
        for index, d in enumerate(self.devices):
            down, up = d.rate(now)
            d.down_bytes += down * elapsed
            d.up_bytes += up * elapsed
            total += down + up
            rows.append({
                ".id": "*%X" % (index + 1), "protocol": "tcp",
                "src-address": f"{d.ip}:{d.port}", "dst-address": f"{d.remote}:443",
                "reply-src-address": f"{d.remote}:443",
                "orig-bytes": str(int(d.up_bytes)), "repl-bytes": str(int(d.down_bytes)),
                "orig-packets": str(int(d.up_bytes / 900)), "repl-packets": str(int(d.down_bytes / 1300)),
                "orig-fasttrack-bytes": "0", "repl-fasttrack-bytes": "0",
                "orig-fasttrack-packets": "0", "repl-fasttrack-packets": "0",
            })
        # CPU follows throughput loosely, and drifts rather than jumps.
        target = 5 + total / 1e6 * 1.4
        self.load += (min(target, 85) - self.load) * 0.3
        return rows


# --- seeded history ---------------------------------------------------------
def _hour_weight(busy, local_hour, weekend):
    """How busy a kind of device is at an hour of the day, around an average of 1."""
    if busy == "always":
        return 1.0
    if busy == "night":                                  # backups run in the small hours
        return 3.2 if 1 <= local_hour < 5 else 0.45
    if busy == "office":
        return 0.1 if weekend else (2.6 if 9 <= local_hour < 17 else 0.15)
    evening = 2.3 if 18 <= local_hour < 23 else 0.0     # people: quiet overnight, busiest in the evening
    daytime = 0.9 if 8 <= local_hour < 18 else 0.0
    return (max(evening, daytime) or 0.12) * (1.35 if weekend else 1.0)


def seed_history(store, days=45, minute_days=MINUTE_DAYS):
    """Fill an empty database with `days` of invented usage: per hour for the
    whole period and per minute for the last `minute_days`, with three periods
    left blank as if the monitor had been switched off. Does nothing if the
    database already holds usage. Returns the number of rows written."""
    if store.stats()["hour_rows"]:
        return 0
    rng = random.Random(20261208)                        # the same demo history every time
    devices = make_devices()
    now = int(time.time())
    this_hour = now - now % HOUR
    first_hour = this_hour - days * DAY
    minutes_from = this_hour - minute_days * DAY
    outages = [(now - 20 * DAY, now - 20 * DAY + 7 * HOUR),
               (now - 6 * DAY - 3 * HOUR, now - 6 * DAY - 1 * HOUR),
               (now - 26 * HOUR, now - 26 * HOUR + 40 * MINUTE)]

    def down(t):
        return any(start <= t < end for start, end in outages)

    hour_rows, minute_rows = [], []
    for bucket in range(first_hour, this_hour + 1, HOUR):
        local = time.localtime(bucket)
        weekend = local.tm_wday >= 5
        for device in devices:
            avg_down, avg_up = device.average()
            weight = _hour_weight(device.profile["busy"], local.tm_hour, weekend) * rng.lognormvariate(0, 0.45)
            # People are not at their devices all day; scale their long-run average down.
            scale = weight * HISTORY_SCALE * (0.3 if device.profile["busy"] in ("people", "office") else 1.0)
            rx, tx = avg_down * HOUR * scale, avg_up * HOUR * scale
            if bucket >= minutes_from:
                # Recent hours are built from their minutes, so the two tables agree exactly.
                shares = [rng.uniform(0.2, 1.8) ** 2 for _ in range(60)]
                total_share = sum(shares)
                hour_rx = hour_tx = 0
                for m, share in enumerate(shares):
                    t = bucket + m * MINUTE
                    if t >= now or down(t):
                        continue
                    mrx, mtx = int(rx * share / total_share), int(tx * share / total_share)
                    if mrx or mtx:
                        minute_rows.append((t, device.ip, mrx, mtx))
                        hour_rx += mrx
                        hour_tx += mtx
                if hour_rx or hour_tx:
                    hour_rows.append((bucket, device.ip, hour_rx, hour_tx))
            elif not down(bucket) and (rx >= 1 or tx >= 1):
                hour_rows.append((bucket, device.ip, int(rx), int(tx)))
    store.bulk_usage("hour", hour_rows)
    store.bulk_usage("minute", minute_rows)
    return len(hour_rows) + len(minute_rows)
