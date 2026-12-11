#!/usr/bin/env python3
"""Drives the emulator's screen through uiautomator: lists what is on it, or taps a node found by its text, description or resource id.

  ui.py SERIAL dump              one line per node that has a label: bounds and what it says
  ui.py SERIAL tap TEXT          tap the centre of the first node whose text, description or resource id contains TEXT (case-insensitive)
  ui.py SERIAL tapx TEXT         tap the last node whose text or description is exactly TEXT (a drawer entry hides behind the page's own)
  ui.py SERIAL tapid ID          tap the first node whose resource id ends with ID
  ui.py SERIAL has TEXT          exit 0 when such a node exists
  ui.py SERIAL wait TEXT [SECS]  wait until such a node exists (default 30 s), exit 1 on timeout
The adb program is taken from ADB (default: adb on PATH).
"""
import os
import re
import subprocess
import sys
import time
import xml.etree.ElementTree as ET

ADB = os.environ.get("ADB", "adb")


def adb(serial, *args, binary=False):
    return subprocess.run([ADB, "-s", serial, *args], capture_output=True, check=False).stdout


def nodes(serial):
    adb(serial, "shell", "uiautomator", "dump", "/sdcard/ui.xml")
    xml = adb(serial, "exec-out", "cat", "/sdcard/ui.xml").decode("utf-8", "replace")
    if "<hierarchy" not in xml:
        return []
    found = []
    for n in ET.fromstring(xml[xml.index("<hierarchy"):]).iter("node"):
        m = re.match(r"\[(\d+),(\d+)\]\[(\d+),(\d+)\]", n.get("bounds", ""))
        if m:
            x1, y1, x2, y2 = map(int, m.groups())
            found.append((n.get("text", ""), n.get("content-desc", ""), n.get("resource-id", ""), (x1 + x2) // 2, (y1 + y2) // 2, n.get("clickable") == "true", (x1, y1, x2, y2)))
    return found


def find(serial, text):
    t = text.lower()
    for n in nodes(serial):
        if t in n[0].lower() or t in n[1].lower() or n[2].lower().endswith(t):
            return n
    return None


def main():
    serial, cmd, *rest = sys.argv[1:]
    if cmd == "dump":
        for text, desc, rid, x, y, click, b in nodes(serial):
            if text or desc or rid:
                print(f"{b} click={int(click)} id={rid.split('/')[-1]} text={text!r} desc={desc!r}")
    elif cmd == "tapx":
        hits = [n for n in nodes(serial) if rest[0].lower() in (n[0].lower(), n[1].lower())]
        if not hits:
            print("not found: " + rest[0], file=sys.stderr)
            sys.exit(1)
        n = hits[-1]
        adb(serial, "shell", "input", "tap", str(n[3]), str(n[4]))
        print(f"tapped {rest[0]} at {n[3]},{n[4]}")
    elif cmd in ("tap", "tapid"):
        n = find(serial, rest[0])
        if n is None:
            print("not found: " + rest[0], file=sys.stderr)
            sys.exit(1)
        adb(serial, "shell", "input", "tap", str(n[3]), str(n[4]))
        print(f"tapped {rest[0]} at {n[3]},{n[4]}")
    elif cmd == "has":
        sys.exit(0 if find(serial, rest[0]) else 1)
    elif cmd == "wait":
        end = time.time() + (float(rest[1]) if len(rest) > 1 else 30)
        while time.time() < end:
            if find(serial, rest[0]):
                return
            time.sleep(1)
        print("timeout waiting for " + rest[0], file=sys.stderr)
        sys.exit(1)


main()
