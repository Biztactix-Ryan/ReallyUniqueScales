#!/usr/bin/env python3
"""ESP8266 app image -> minimal ELF32 (Xtensa LE) with one PT_LOAD per segment, so Ghidra can import it."""
import struct, sys
d = open(sys.argv[1], "rb").read()
assert d[0] == 0xE9
nseg = d[1]; entry = struct.unpack_from("<I", d, 4)[0]
off = 8; segs = []
for _ in range(nseg):
    a, ln = struct.unpack_from("<II", d, off); off += 8
    # flash-mapped segments live at 0x40200000 + flash offset; the image sits at flash 0x10000.
    # Segment headers after the first are 8 bytes out, so trust the file offset, not the header.
    if 0x40200000 <= a < 0x40300000: a = 0x40210000 + off
    segs.append((a, d[off:off+ln])); off += ln
ehsz, phsz = 52, 32
dataoff = ehsz + phsz*len(segs)
ph = b""; body = b""
for a, b in segs:
    flags = 5 if a >= 0x40000000 else 6
    ph += struct.pack("<8I", 1, dataoff+len(body), a, a, len(b), len(b), flags, 1)
    body += b
eh = b"\x7fELF\x01\x01\x01" + b"\0"*9 + struct.pack("<HHIIIIIHHHHHH", 2, 94, 1, entry, ehsz, 0, 0x300, ehsz, phsz, len(segs), 40, 0, 0)
open(sys.argv[2], "wb").write(eh+ph+body)
print("entry %#x, %d segments" % (entry, len(segs)))
