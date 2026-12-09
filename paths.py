"""Where the monitor's files live.

Run from source, everything sits in one folder. Packaged as a single .exe
(see build_exe.bat) there are two places, and they must not be confused:

APP_DIR       the folder holding the program: beside server.py, or beside the
              .exe. Your own files go here and survive an upgrade: .env,
              traffic.db, ips.txt, the pid file and the log.
RESOURCE_DIR  the read-only files shipped with the program: the web pages and
              the icon. Packaged, these are unpacked to a temporary folder each
              run, so nothing written there would be kept.
"""
import os
import sys

FROZEN = getattr(sys, "frozen", False)      # True when running as the packaged .exe
APP_DIR = os.path.dirname(os.path.abspath(sys.executable if FROZEN else __file__))
RESOURCE_DIR = getattr(sys, "_MEIPASS", APP_DIR)
