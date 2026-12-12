#!/usr/bin/env python3
"""Builds runtime/tzdata.bin, the time zone database Fors carries with it.

std.time.zones reads a zone from the system's /usr/share/zoneinfo when it is
there, and from this copy otherwise (Windows, WebAssembly, containers
without tzdata). Both the VM (an embedded resource of Fors.dll) and native
programs (include_bytes! in the runtime) read the same file.

Usage:

    python3 tools/tzdata/build.py [tzdata.zi]

The input is IANA's tz database as one zic source file, tzdata.zi: the one
a Linux system ships (/usr/share/zoneinfo/tzdata.zi, the default), or one
made with `make tzdata.zi` from a release of https://www.iana.org/time-zones.
Each zone is compiled with `zic -b slim` (version 2+ TZif without the old
32-bit data, the smallest form); a link shares its target's bytes.

windows-zones.txt, next to this script, maps Windows' own zone ids to IANA
names (CLDR's windowsZones, the "001" territory), so a Windows machine's
zone can be found by name. It was made with .NET on Linux, which reads the
table from ICU:

    TimeZoneInfo.TryConvertIanaIdToWindowsId(name, out var windows) for every
    name in tzdata.zi, then TryConvertWindowsIdToIanaId(windows, out var iana)

The file's layout, all numbers little-endian:

    "FTZ1"
    u16 length, the release ("2026f")
    u32 zone count, then per zone in name order:
      u16 length, name, u32 offset into the data, u32 length
    u32 Windows id count, then per id in id order:
      u16 length, Windows id, u16 length, IANA name
    u32 length, the data (each zone's TZif bytes, once)
"""

import os
import struct
import subprocess
import sys
import tempfile

here = os.path.dirname(os.path.abspath(__file__))
root = os.path.dirname(os.path.dirname(here))
source = sys.argv[1] if len(sys.argv) > 1 else "/usr/share/zoneinfo/tzdata.zi"

version = None
zones = []
links = {}
with open(source, encoding="utf-8") as lines:
    for line in lines:
        if line.startswith("# version "):
            version = line.split()[2]
        elif line.startswith("Z "):
            zones.append(line.split()[1])
        elif line.startswith("L "):
            _, target, name = line.split()[:3]
            links[name] = target

if version is None:
    sys.exit(f"{source} has no '# version' line")

with tempfile.TemporaryDirectory() as out:
    subprocess.run(["zic", "-b", "slim", "-d", out, source], check=True)
    data = bytearray()
    places = {}
    for name in sorted(zones):
        with open(os.path.join(out, name), "rb") as file:
            content = file.read()
        places[name] = (len(data), len(content))
        data += content

for name, target in links.items():
    # a link to a link
    while target in links:
        target = links[target]
    places[name] = places[target]

windows = []
with open(os.path.join(here, "windows-zones.txt"), encoding="utf-8") as lines:
    for line in lines:
        if line.strip():
            windows_id, iana = line.rstrip("\n").split("\t")
            if iana not in places:
                sys.exit(f"windows-zones.txt maps '{windows_id}' to '{iana}', which tzdata.zi doesn't have")
            windows.append((windows_id, iana))


def text(value):
    encoded = value.encode("utf-8")
    return struct.pack("<H", len(encoded)) + encoded


blob = bytearray(b"FTZ1")
blob += text(version)
blob += struct.pack("<I", len(places))
for name in sorted(places):
    offset, length = places[name]
    blob += text(name) + struct.pack("<II", offset, length)
blob += struct.pack("<I", len(windows))
for windows_id, iana in sorted(windows):
    blob += text(windows_id) + text(iana)
blob += struct.pack("<I", len(data)) + data

target = os.path.join(root, "runtime", "tzdata.bin")
with open(target, "wb") as file:
    file.write(blob)
print(f"wrote {os.path.relpath(target, root)}: tzdata {version}, {len(places)} names, "
      f"{len(windows)} Windows ids, {len(blob)} bytes")
