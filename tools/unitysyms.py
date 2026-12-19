#!/usr/bin/env python3
import array
import gzip
import re
import struct
import subprocess
import sys

MAGIC = b"PLSYM002"
RSP, RBP, NONE = 0, 1, 2


def run(*args):
    return subprocess.Popen(args, stdout=subprocess.PIPE, text=True, errors="replace").stdout


def build_id(path):
    for line in run("readelf", "-n", path):
        m = re.search(r"Build ID:\s*([0-9a-f]+)", line)
        if m:
            return m.group(1)
    raise SystemExit("no build id in " + path)


def strip_args(name):
    depth = 0
    for i, c in enumerate(name):
        if c == "<":
            depth += 1
        elif c == ">" and depth > 0 and name[i - 1] != "-":
            depth -= 1
        elif c == "(" and depth == 0 and i > 0 and not name.startswith("(anonymous namespace)", i):
            return name[:i]
    return name


def functions(debug):
    out = {}
    for line in run("nm", "-C", "--defined-only", "-S", debug):
        p = line.rstrip("\n").split(" ", 3)
        if len(p) < 4 or p[2] not in "tTwWuV" or len(p[0]) != 16:
            continue
        addr, size = int(p[0], 16), int(p[1], 16)
        if size == 0:
            continue
        name = strip_args(p[3])[:240]
        old = out.get(addr)
        if old is None or len(name) < len(old[1]):
            out[addr] = (size, name)
    return sorted((a, s, n) for a, (s, n) in out.items())


def cfi(binary):
    rows = []
    cols = None
    end = 0
    for line in run("readelf", "--debug-dump=frames-interp", "-W", binary):
        m = re.match(r"[0-9a-f]+ [0-9a-f]+ [0-9a-f]+ FDE .*pc=([0-9a-f]+)\.\.([0-9a-f]+)", line)
        if m:
            if end:
                rows.append((end, NONE, 0, 0))
            end = int(m.group(2), 16)
            cols = None
            continue
        if line.startswith("   LOC"):
            cols = line.split()
            continue
        if not cols or not re.match(r"[0-9a-f]{16} ", line):
            if " CIE " in line:
                cols = None
            continue
        p = line.split()
        d = dict(zip(cols, p))
        m = re.match(r"(rsp|rbp)\+(\d+)$", d["CFA"])
        reg, off = (RSP if m.group(1) == "rsp" else RBP, int(m.group(2))) if m else (NONE, 0)
        b = re.match(r"c-(\d+)$", d.get("rbp", "u"))
        rows.append((int(p[0], 16), reg, off, int(b.group(1)) if b else 0))
    if end:
        rows.append((end, NONE, 0, 0))
    rows.sort(key=lambda r: (r[0], r[1] == NONE))
    out = []
    for i, r in enumerate(rows):
        if out and out[-1][0] == r[0]:
            if r[1] != NONE or out[-1][1] == NONE:
                if r[1] != NONE:
                    out[-1] = r
            continue
        if out and out[-1][1:] == r[1:]:
            continue
        out.append(r)
    return out


def main():
    if len(sys.argv) != 4:
        raise SystemExit("usage: unitysyms.py <UnityPlayer.so> <UnityPlayer_s.debug> <out.sym.gz>")
    binary, debug, dest = sys.argv[1:]
    bid = build_id(binary)
    if build_id(debug) != bid:
        raise SystemExit("build id mismatch")
    fn = functions(debug)
    rows = cfi(binary)
    start, size, noff = array.array("I"), array.array("I"), array.array("I")
    blob = bytearray()
    seen = {}
    for a, s, n in fn:
        b = n.encode()
        if b not in seen:
            seen[b] = len(blob)
            blob += b + b"\0"
        start.append(a)
        size.append(s)
        noff.append(seen[b])
    pc, info = array.array("I"), array.array("I")
    for a, reg, off, rbp in rows:
        if off % 8 or rbp % 8 or off >= 1 << 22 or rbp >= 1 << 14:
            reg, off, rbp = NONE, 0, 0
        pc.append(a)
        info.append(reg | (off // 8) << 2 | (rbp // 8) << 21)
    with gzip.GzipFile(dest, "wb", 9, mtime=0) as f:
        f.write(MAGIC + bid.encode().ljust(64, b"\0"))
        f.write(struct.pack("<iii", len(start), len(blob), len(pc)))
        for part in (start, size, noff):
            f.write(part.tobytes())
        f.write(bytes(blob))
        f.write(pc.tobytes())
        f.write(info.tobytes())
    print("build id %s, functions %d, names %d bytes, unwind rows %d" % (bid, len(start), len(blob), len(pc)))


main()
