"""Minimal RouterOS API client (plain API, port 8728). Standard library only."""
import binascii
import hashlib
import socket


class RosError(Exception):
    pass


def _encode_len(n):
    if n < 0x80:
        return n.to_bytes(1, "big")
    if n < 0x4000:
        return (n | 0x8000).to_bytes(2, "big")
    if n < 0x200000:
        return (n | 0xC00000).to_bytes(3, "big")
    if n < 0x10000000:
        return (n | 0xE0000000).to_bytes(4, "big")
    return b"\xF0" + n.to_bytes(4, "big")


class RosApi:
    def __init__(self, host, port=8728, timeout=10.0):
        self.sock = socket.create_connection((host, port), timeout)
        self.sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        self.rfile = self.sock.makefile("rb")
        self.closed = False

    def close(self):
        self.closed = True
        try:
            self.rfile.close()
            self.sock.close()
        except OSError:
            pass

    # --- wire format -----------------------------------------------------
    def _read_exact(self, n):
        data = self.rfile.read(n)
        if data is None or len(data) != n:
            raise RosError("connection closed by router")
        return data

    def _read_len(self):
        b = self._read_exact(1)[0]
        if b < 0x80:
            return b
        if b < 0xC0:
            return ((b & 0x3F) << 8) | self._read_exact(1)[0]
        if b < 0xE0:
            return ((b & 0x1F) << 16) | int.from_bytes(self._read_exact(2), "big")
        if b < 0xF0:
            return ((b & 0x0F) << 24) | int.from_bytes(self._read_exact(3), "big")
        return int.from_bytes(self._read_exact(4), "big")

    def _read_sentence(self):
        words = []
        while True:
            n = self._read_len()
            if n == 0:
                return words
            words.append(self._read_exact(n).decode("utf-8", "replace"))

    def _write_sentence(self, words):
        out = bytearray()
        for w in words:
            raw = w.encode("utf-8")
            out += _encode_len(len(raw)) + raw
        out += b"\x00"
        self.sock.sendall(out)

    # --- commands --------------------------------------------------------
    def talk(self, words):
        """Send one command; return the list of reply rows as dicts."""
        self._write_sentence(words)
        rows = []
        error = None
        while True:
            sentence = self._read_sentence()
            if not sentence:
                continue
            kind = sentence[0]
            attrs = {}
            for w in sentence[1:]:
                if w.startswith("="):
                    key, _, value = w[1:].partition("=")
                    attrs[key] = value
            if kind == "!re":
                rows.append(attrs)
            elif kind == "!trap":
                error = attrs.get("message", "unknown error")
            elif kind == "!fatal":
                raise RosError("fatal: " + " ".join(sentence[1:]))
            elif kind == "!done":
                if error:
                    raise RosError(error)
                if attrs:
                    rows.append(attrs)
                return rows

    def login(self, user, password):
        # 6.43+ accepts name + password directly. Older versions ignore those
        # and answer with a challenge, which must be hashed with the password.
        reply = self.talk(["/login", "=name=" + user, "=password=" + password])
        if reply and "ret" in reply[0]:
            challenge = binascii.unhexlify(reply[0]["ret"])
            digest = hashlib.md5(b"\x00" + password.encode() + challenge).hexdigest()
            self.talk(["/login", "=name=" + user, "=response=00" + digest])
