"""Live per src/dst traffic from a MikroTik router, built from the connection table.

Usage:
    py -3 traffic.py            live terminal view, refreshes every POLL_INTERVAL seconds
    py -3 traffic.py --probe    show raw sample rows and poll timings, then exit

The web dashboard (server.py) reuses the polling and delta logic in this module.
"""
import os
import sys
import time

from rosapi import RosApi, RosError

HERE = os.path.dirname(os.path.abspath(__file__))
RECONNECT_DELAY_S = 3

FIELDS = [
    ".id", "protocol", "src-address", "dst-address", "reply-src-address",
    "orig-bytes", "repl-bytes", "orig-packets", "repl-packets",
    "orig-fasttrack-bytes", "repl-fasttrack-bytes",
    "orig-fasttrack-packets", "repl-fasttrack-packets",
]
PRINT_CMD = ["/ip/firewall/connection/print", "=.proplist=" + ",".join(FIELDS)]


def load_env(path):
    cfg = {}
    with open(path, encoding="utf-8") as fh:
        for line in fh:
            line = line.strip()
            if line and not line.startswith("#") and "=" in line:
                key, _, value = line.partition("=")
                cfg[key.strip()] = value.strip()
    return cfg


def host_of(addr):
    """Connection table addresses look like '192.168.88.5:51234'; drop the port."""
    return addr.rsplit(":", 1)[0] if ":" in addr else addr


def num(row, key):
    try:
        return int(row.get(key) or 0)
    except ValueError:
        return 0


def counters(row):
    """(orig bytes, reply bytes, orig packets, reply packets) incl. fasttrack."""
    return (
        num(row, "orig-bytes") + num(row, "orig-fasttrack-bytes"),
        num(row, "repl-bytes") + num(row, "repl-fasttrack-bytes"),
        num(row, "orig-packets") + num(row, "orig-fasttrack-packets"),
        num(row, "repl-packets") + num(row, "repl-fasttrack-packets"),
    )


def endpoints(row):
    """Real initiator and responder, looking through NAT."""
    a = host_of(row.get("src-address", "?"))
    b = host_of(row.get("reply-src-address") or row.get("dst-address", "?"))
    return a, b


class Tracker:
    """Turns successive connection-table dumps into per src/dst deltas."""

    def __init__(self):
        self.prev = {}        # connection id -> counters
        self.primed = False

    def update(self, rows):
        """Return {(src, dst): [bytes, packets]} moved since the last poll."""
        interval = {}
        current = {}
        for row in rows:
            cid = row.get(".id")
            now = counters(row)
            current[cid] = now
            if not self.primed:
                continue
            old = self.prev.get(cid, (0, 0, 0, 0))
            if any(n < o for n, o in zip(now, old)):
                old = (0, 0, 0, 0)          # id was reused by a new connection
            d = [n - o for n, o in zip(now, old)]
            a, b = endpoints(row)
            if d[0] or d[2]:
                cell = interval.setdefault((a, b), [0, 0])
                cell[0] += d[0]
                cell[1] += d[2]
            if d[1] or d[3]:
                cell = interval.setdefault((b, a), [0, 0])
                cell[0] += d[1]
                cell[1] += d[3]
        self.prev = current
        self.primed = True
        return interval


def fmt_rate(bits_per_sec):
    for unit in ("bps", "kbps", "Mbps", "Gbps"):
        if bits_per_sec < 1000 or unit == "Gbps":
            return f"{bits_per_sec:7.1f} {unit}"
        bits_per_sec /= 1000.0


def fmt_bytes(n):
    for unit in ("B", "KiB", "MiB", "GiB", "TiB"):
        if n < 1024 or unit == "TiB":
            return f"{n:7.1f} {unit}"
        n /= 1024.0


def connect(cfg):
    if cfg.get("DEMO"):
        # Demo mode: a simulated router that answers the same commands.
        from demo import DemoRouter
        return DemoRouter()
    api = RosApi(cfg["ROUTER_HOST"], int(cfg.get("ROUTER_PORT", 8728)))
    api.login(cfg["ROUTER_USER"], cfg["ROUTER_PASSWORD"])
    return api


def poll_forever(cfg, on_error=None, paused=None):
    """Yield (api, rows, elapsed_s, took_ms) once per POLL_INTERVAL, forever.

    elapsed_s is the time since the previous successful poll (None on the very
    first one). The router connection is re-established automatically; after an
    outage or a pause elapsed_s spans the gap, so bytes / elapsed_s stays a true
    average.

    While paused() returns True the connection table is not read and rows is
    None; the session stays open so the caller can still issue other commands.
    A caller that hits a socket error should api.close(); it is replaced here.
    """
    api = None
    last = None
    next_tick = time.monotonic()
    while True:
        try:
            if api is None or api.closed:
                api = connect(cfg)
            skip = bool(paused and paused())
            t0 = time.perf_counter()
            rows = None if skip else api.talk(PRINT_CMD)
            now = time.perf_counter()
        except (RosError, OSError) as exc:
            if on_error:
                on_error(exc)
            if api:
                api.close()
            api = None
            time.sleep(RECONNECT_DELAY_S)
            next_tick = time.monotonic()
            continue
        if rows is None:
            yield api, None, None, 0.0
        else:
            yield api, rows, (now - last if last is not None else None), (now - t0) * 1000
            last = now
        # cfg is read on every pass (and on every connect), so a caller that
        # edits it while this runs sees the change take effect.
        next_tick += max(0.2, float(cfg.get("POLL_INTERVAL", 1.0)))
        delay = next_tick - time.monotonic()
        if delay > 0:
            time.sleep(delay)
        else:
            next_tick = time.monotonic()  # poll took longer than the interval


def probe(cfg):
    api = connect(cfg)
    print("logged in to", cfg["ROUTER_HOST"])
    res = api.talk(["/system/resource/print"])[0]
    print("router:", res.get("board-name"), "| RouterOS", res.get("version"),
          "|", res.get("cpu"), "x", res.get("cpu-count"),
          "| cpu-load", res.get("cpu-load") + "%")
    tracker = Tracker()
    rows = []
    for i in range(6):
        t0 = time.perf_counter()
        rows = api.talk(PRINT_CMD)
        took = (time.perf_counter() - t0) * 1000
        interval = tracker.update(rows)
        moved = sum(v[0] for v in interval.values())
        print(f"poll {i}: {len(rows)} connections, {took:.0f} ms, "
              f"{len(interval)} active pairs, {fmt_bytes(moved).strip()} moved")
        time.sleep(1.0)
    print("\nsample rows (largest by bytes):")
    rows.sort(key=lambda r: sum(counters(r)[:2]), reverse=True)
    for row in rows[:4]:
        print("  ", row)
    res = api.talk(["/system/resource/print"])[0]
    print("\ncpu-load after polling:", res.get("cpu-load") + "%")
    api.close()


def render(cfg, interval, totals, nconn, took_ms, elapsed, top):
    rows = sorted(interval.items(), key=lambda kv: kv[1][0], reverse=True)
    total = sum(v[0] for v in interval.values())
    out = ["\x1b[H\x1b[2J"]
    out.append(f"Squire's Live Traffic Monitor  {cfg['ROUTER_HOST']}   "
               f"{time.strftime('%H:%M:%S')}   connections: {nconn}   "
               f"poll: {took_ms:.0f} ms   total: {fmt_rate(total * 8 / elapsed).strip()}")
    out.append("")
    out.append(f"{'SOURCE':<18}{'DESTINATION':<18}{'RATE':>14}{'PACKETS':>9}{'SINCE START':>15}")
    for pair, (nbytes, npkts) in rows[:top]:
        out.append(f"{pair[0]:<18}{pair[1]:<18}{fmt_rate(nbytes * 8 / elapsed):>14}"
                   f"{npkts:>9}{fmt_bytes(totals.get(pair, 0)):>15}")
    if len(rows) > top:
        out.append(f"... {len(rows) - top} more active pairs")
    sys.stdout.write("\n".join(out) + "\n")
    sys.stdout.flush()


def live(cfg):
    os.system("")  # enables ANSI escape handling in the Windows console
    top = int(cfg.get("TOP_ROWS", 25))
    tracker = Tracker()
    totals = {}               # (src, dst) -> bytes since start

    def on_error(exc):
        print(f"router connection problem: {exc} - retrying in {RECONNECT_DELAY_S} s")

    for _api, rows, elapsed, took_ms in poll_forever(cfg, on_error):
        interval = tracker.update(rows)
        if elapsed is None:
            continue
        for pair, (nbytes, _npkts) in interval.items():
            totals[pair] = totals.get(pair, 0) + nbytes
        render(cfg, interval, totals, len(rows), took_ms, elapsed, top)


def main():
    cfg = load_env(os.path.join(HERE, ".env"))
    try:
        if "--probe" in sys.argv:
            probe(cfg)
        else:
            live(cfg)
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()
