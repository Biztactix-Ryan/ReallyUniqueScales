#!/usr/bin/env python3
"""Turn an Android Bluetooth HCI snoop log into the GATT operations the scale and app exchanged.

The phone's snoop log (docs/protocol.md §2.2) records every HCI packet. Almost all of it is noise for us;
what we want is the ATT layer: which characteristic handle was written, and what came back as a notification
or indication. This extracts exactly that, as JSONL, so the frames can be fed to `find_fields.py`.

    python3 -I tools/btsnoop.py btsnoop_hci.log                    # summary + the ATT operations
    python3 -I tools/btsnoop.py btsnoop_hci.log --jsonl frames.jsonl
    python3 -I tools/btsnoop.py btsnoop_hci.log --handles          # just the handle map seen in the log
    python3 -I tools/btsnoop.py btsnoop_hci.log --only notify --min-len 4

Pull the log first (no root needed):

    adb bugreport bug.zip && unzip -j bug.zip 'FS/data/misc/bluetooth/logs/btsnoop_hci.log'

Format reference: btsnoop header is "btsnoop\\0" + version + datalink, then fixed-size record headers.
Only HCI ACL data is decoded; commands and events are counted but skipped.
"""

import argparse
import json
import struct
import sys
from collections import Counter, defaultdict

# ATT opcodes we care about. The rest are counted under "other".
ATT = {
    0x01: "error",
    0x02: "mtu_req", 0x03: "mtu_rsp",
    0x08: "read_by_type_req", 0x09: "read_by_type_rsp",
    0x0A: "read_req", 0x0B: "read_rsp",
    0x12: "write_req", 0x13: "write_rsp",
    0x52: "write_cmd",
    0x1B: "notify", 0x1D: "indicate", 0x1E: "confirm",
}
VALUE_OPS = {0x1B: "notify", 0x1D: "indicate", 0x12: "write_req", 0x52: "write_cmd", 0x0B: "read_rsp"}

# btsnoop timestamps count microseconds from 0000-01-01; this is that epoch's offset to 1970-01-01.
EPOCH_OFFSET_US = 0x00DCDDB30F2F8000


class Record:
    __slots__ = ("sent", "data", "time_us")

    def __init__(self, sent, data, time_us):
        self.sent = sent
        self.data = data
        self.time_us = time_us


def read_log(path):
    """Yields Record for each HCI packet in a btsnoop file."""
    with open(path, "rb") as f:
        header = f.read(16)
        if len(header) < 16 or header[:8] != b"btsnoop\x00":
            raise ValueError(f"{path}: not a btsnoop file")
        _version, datalink = struct.unpack(">II", header[8:16])
        if datalink not in (1001, 1002):
            print(f"warning: unexpected datalink type {datalink}; trying H4 anyway", file=sys.stderr)
        while True:
            head = f.read(24)
            if len(head) < 24:
                return
            _orig_len, incl_len, flags, _drops, time_us = struct.unpack(">IIIIq", head)
            data = f.read(incl_len)
            if len(data) < incl_len:
                return
            yield Record(sent=(flags & 1) == 0, data=data, time_us=time_us)


def att_operations(path):
    """Reassembles ACL fragments and yields the ATT PDUs, as dicts."""
    pending = defaultdict(bytes)     # connection handle -> partial L2CAP frame
    expected = defaultdict(int)
    stats = Counter()
    first_time = None

    for record in read_log(path):
        data = record.data
        if not data:
            continue
        packet_type, body = data[0], data[1:]
        stats[f"hci_type_{packet_type:#04x}"] += 1
        if packet_type != 0x02 or len(body) < 4:   # 0x02 = ACL data
            continue

        handle_flags, acl_len = struct.unpack_from("<HH", body, 0)
        conn = handle_flags & 0x0FFF
        pb = (handle_flags >> 12) & 0x3
        payload = body[4:4 + acl_len]

        if pb == 0x1:                              # continuation of an earlier L2CAP frame
            if not pending[conn]:
                continue
            pending[conn] += payload
        else:                                      # start of a new one
            if len(payload) < 4:
                continue
            l2cap_len, cid = struct.unpack_from("<HH", payload, 0)
            if cid != 0x0004:                      # 0x0004 = ATT
                stats["non_att_l2cap"] += 1
                continue
            pending[conn] = payload[4:]
            expected[conn] = l2cap_len

        if len(pending[conn]) < expected[conn]:
            continue                               # more fragments to come

        pdu = pending[conn][:expected[conn]]
        pending[conn] = b""
        if not pdu:
            continue

        opcode = pdu[0]
        name = ATT.get(opcode, f"op_{opcode:#04x}")
        stats[name] += 1
        if first_time is None:
            first_time = record.time_us

        entry = {
            "t": round((record.time_us - first_time) / 1e6, 3),
            "unix": round((record.time_us - EPOCH_OFFSET_US) / 1e6, 3),
            "conn": conn,
            "dir": "phone->scale" if record.sent else "scale->phone",
            "op": name,
        }
        if opcode in VALUE_OPS and len(pdu) >= 3:
            entry["handle"] = struct.unpack_from("<H", pdu, 1)[0]
            entry["hex"] = pdu[3:].hex()
            entry["len"] = len(pdu) - 3
        else:
            entry["hex"] = pdu[1:].hex()
            entry["len"] = len(pdu) - 1
        yield entry

    for key, count in stats.items():
        print(f"# {key}: {count}", file=sys.stderr)


def main():
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0],
                                     formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("log", help="btsnoop_hci.log")
    parser.add_argument("--jsonl", help="write the operations here as JSONL")
    parser.add_argument("--only", help="comma-separated ops to keep, e.g. notify,write_cmd,indicate")
    parser.add_argument("--handle", type=lambda v: int(v, 0), help="keep only this characteristic handle")
    parser.add_argument("--min-len", type=int, default=0, help="skip payloads shorter than this")
    parser.add_argument("--handles", action="store_true", help="summarise the handles seen, then stop")
    args = parser.parse_args()

    keep = set(args.only.split(",")) if args.only else None
    rows, handles = [], Counter()
    try:
        for entry in att_operations(args.log):
            if "handle" in entry:
                handles[(entry["handle"], entry["op"], entry["dir"])] += 1
            if keep and entry["op"] not in keep:
                continue
            if args.handle is not None and entry.get("handle") != args.handle:
                continue
            if entry["len"] < args.min_len:
                continue
            rows.append(entry)
    except (OSError, ValueError) as e:
        sys.exit(str(e))

    if args.handles:
        print(f"{'handle':>8}  {'op':<12} {'direction':<14} count")
        for (handle, op, direction), count in sorted(handles.items()):
            print(f"  0x{handle:04x}  {op:<12} {direction:<14} {count}")
        return 0

    if args.jsonl:
        with open(args.jsonl, "w") as f:
            for entry in rows:
                f.write(json.dumps(entry) + "\n")
        print(f"{len(rows)} operations -> {args.jsonl}")
    else:
        for entry in rows:
            handle = f"0x{entry['handle']:04x}" if "handle" in entry else "    -"
            arrow = "->" if entry["dir"].startswith("phone") else "<-"
            print(f"{entry['t']:9.3f} {arrow} {handle} {entry['op']:<12} {entry['hex']}")
        print(f"\n{len(rows)} operations", file=sys.stderr)
    return 0


if __name__ == "__main__":
    sys.exit(main())
