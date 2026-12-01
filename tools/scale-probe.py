#!/usr/bin/env python3
"""BLE probe for the CF577 body-composition scale (and other Lefu-family scales). See docs/scale-cf577.md.

First-contact tool: it finds the scale, records its advertisements, maps its GATT table and logs every
notification and indication as hex. It needs no dongle; it uses this machine's Bluetooth adapter via bleak.
Every event is appended to a JSONL log, so captures can be diffed and decoded later.

Usage:
    python3 -I tools/scale-probe.py scan [--seconds 20] [--all]
    python3 -I tools/scale-probe.py watch <address> [--seconds 120]
    python3 -I tools/scale-probe.py gatt <address> [--seconds 120] [--write UUID=HEX ...]

    scan    list nearby devices that look like scales (vendor services FFF0/FFB0, names containing scale-ish words,
            or any manufacturer data with --all), with name, RSSI, service UUIDs and manufacturer data
    watch   passive: log every advertisement from <address>. Broadcast-only scales put the weight in the
            manufacturer data, so step on and watch the bytes change.
    gatt    connect, print every service and characteristic, read the readable ones, subscribe to every
            notify/indicate characteristic and log what arrives. Each --write UUID=HEX is written once
            after subscribing, 150 ms apart, for experiments (e.g. replaying a captured handshake).

Options:
    --log FILE   JSONL log (default: ./scale-probe-<UTC timestamp>.jsonl)

Needs bleak: python3 -m venv ~/.venvs/scale && ~/.venvs/scale/bin/pip install bleak
then run it with ~/.venvs/scale/bin/python -I tools/scale-probe.py ...
"""

import argparse
import asyncio
import datetime as dt
import json
import sys

try:
    from bleak import BleakClient, BleakScanner
except ImportError:  # pragma: no cover - environment problem, explained to the user
    sys.exit("bleak is not installed: python3 -m venv ~/.venvs/scale && ~/.venvs/scale/bin/pip install bleak")

# Lefu-family vendor services seen so far: FFF0 (Torre-style, Lefu PPBluetoothKit) and FFB0 (Fitdays/Lefu
# 8-electrode, github.com/dandwhelan/fitdays-lefu-scale).
VENDOR_SERVICES = {"0000fff0-0000-1000-8000-00805f9b34fb", "0000ffb0-0000-1000-8000-00805f9b34fb"}
# Standard Bluetooth SIG services a well-behaved scale might use instead.
SIG_SERVICES = {
    "0000181d-0000-1000-8000-00805f9b34fb": "Weight Scale",
    "0000181b-0000-1000-8000-00805f9b34fb": "Body Composition",
}
NAME_HINTS = ("scale", "lefu", "unique", "cf577", "jeetif", "fit", "body", "health", "le-", "qn-", "okok")


class Log:
    def __init__(self, path):
        self.path = path
        self.f = open(path, "a", encoding="utf-8")

    def event(self, kind, **fields):
        rec = {"t": dt.datetime.now(dt.timezone.utc).isoformat(timespec="milliseconds"), "kind": kind, **fields}
        self.f.write(json.dumps(rec) + "\n")
        self.f.flush()

    def close(self):
        self.f.close()


def adv_fields(adv):
    return {
        "name": adv.local_name,
        "rssi": adv.rssi,
        "services": sorted(adv.service_uuids or []),
        "manufacturer": {f"0x{cid:04x}": data.hex() for cid, data in (adv.manufacturer_data or {}).items()},
        "service_data": {uuid: data.hex() for uuid, data in (adv.service_data or {}).items()},
    }


def looks_like_scale(adv, show_all):
    if show_all and adv.manufacturer_data:
        return True
    services = {s.lower() for s in adv.service_uuids or []}
    if services & (VENDOR_SERVICES | set(SIG_SERVICES)):
        return True
    name = (adv.local_name or "").lower()
    return any(h in name for h in NAME_HINTS)


async def scan(args, log):
    seen = {}

    def on_adv(device, adv):
        if not looks_like_scale(adv, args.all):
            return
        fields = adv_fields(adv)
        log.event("adv", address=device.address, **fields)
        key = (device.address, json.dumps(fields["manufacturer"]), json.dumps(fields["service_data"]))
        if key not in seen:
            seen[key] = True
            print(f"{device.address}  rssi {adv.rssi:>4}  name {adv.local_name!r}")
            for s in fields["services"]:
                print(f"    service {s}{'  (' + SIG_SERVICES[s] + ')' if s in SIG_SERVICES else ''}")
            for cid, data in fields["manufacturer"].items():
                print(f"    mfr {cid}: {data}")
            for uuid, data in fields["service_data"].items():
                print(f"    svc-data {uuid}: {data}")

    async with BleakScanner(detection_callback=on_adv):
        await asyncio.sleep(args.seconds)
    if not seen:
        print("nothing scale-like seen (wake the scale by stepping on it; try --all)")


async def watch(args, log):
    last = None

    def on_adv(device, adv):
        nonlocal last
        if device.address.lower() != args.address.lower():
            return
        fields = adv_fields(adv)
        log.event("adv", address=device.address, **fields)
        sig = (json.dumps(fields["manufacturer"]), json.dumps(fields["service_data"]))
        if sig != last:
            last = sig
            stamp = dt.datetime.now().strftime("%H:%M:%S.%f")[:-3]
            print(f"{stamp} rssi {adv.rssi:>4} mfr {fields['manufacturer']} svc {fields['service_data']}")

    print(f"watching advertisements from {args.address} for {args.seconds} s; step on the scale")
    async with BleakScanner(detection_callback=on_adv):
        await asyncio.sleep(args.seconds)


async def gatt(args, log):
    writes = []
    for w in args.write or []:
        uuid, _, hexdata = w.partition("=")
        try:
            writes.append((uuid.strip(), bytes.fromhex(hexdata.replace(" ", ""))))
        except ValueError:
            sys.exit(f"--write {w!r}: expected UUID=HEX")

    def on_disconnect(_client):
        log.event("disconnected")
        print("disconnected")

    print(f"connecting to {args.address} ...")
    async with BleakClient(args.address, disconnected_callback=on_disconnect, timeout=20) as client:
        log.event("connected", address=args.address, mtu=client.mtu_size)
        print(f"connected, MTU {client.mtu_size}")
        subscribable = []
        for service in client.services:
            label = SIG_SERVICES.get(service.uuid, "")
            print(f"service {service.uuid} {label}")
            log.event("service", uuid=service.uuid, handle=service.handle)
            for ch in service.characteristics:
                value = None
                if "read" in ch.properties:
                    try:
                        value = (await client.read_gatt_char(ch)).hex()
                    except Exception as e:  # noqa: BLE001 - log and keep mapping
                        value = f"<read failed: {e}>"
                print(f"  char {ch.uuid} handle {ch.handle} {','.join(ch.properties)}"
                      + (f" = {value}" if value is not None else ""))
                log.event("char", service=service.uuid, uuid=ch.uuid, handle=ch.handle,
                          properties=ch.properties, value=value)
                for d in ch.descriptors:
                    log.event("descriptor", char=ch.uuid, uuid=d.uuid, handle=d.handle)
                if "notify" in ch.properties or "indicate" in ch.properties:
                    subscribable.append(ch)

        def make_handler(uuid):
            def handler(_sender, data):
                stamp = dt.datetime.now().strftime("%H:%M:%S.%f")[:-3]
                print(f"{stamp} {uuid[4:8]} <- {data.hex(' ')}")
                log.event("notify", char=uuid, hex=data.hex())
            return handler

        # Indicate before notify: the Fitdays unit wants its ACK/result channel subscribed first.
        subscribable.sort(key=lambda c: 0 if "indicate" in c.properties else 1)
        for ch in subscribable:
            try:
                await client.start_notify(ch, make_handler(ch.uuid))
                print(f"subscribed {ch.uuid}")
            except Exception as e:  # noqa: BLE001
                print(f"subscribe {ch.uuid} failed: {e}")

        for uuid, data in writes:
            await asyncio.sleep(0.15)
            stamp = dt.datetime.now().strftime("%H:%M:%S.%f")[:-3]
            print(f"{stamp} {uuid[4:8] if len(uuid) > 8 else uuid} -> {data.hex(' ')}")
            log.event("write", char=uuid, hex=data.hex())
            await client.write_gatt_char(uuid, data, response=False)

        print(f"listening for {args.seconds} s; step on the scale (Ctrl-C to stop)")
        await asyncio.sleep(args.seconds)


def main():
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("--log", help="JSONL log file")
    sub = parser.add_subparsers(dest="cmd", required=True)
    p = sub.add_parser("scan")
    p.add_argument("--seconds", type=float, default=20)
    p.add_argument("--all", action="store_true", help="also show any device with manufacturer data")
    p = sub.add_parser("watch")
    p.add_argument("address")
    p.add_argument("--seconds", type=float, default=120)
    p = sub.add_parser("gatt")
    p.add_argument("address")
    p.add_argument("--seconds", type=float, default=120)
    p.add_argument("--write", action="append", metavar="UUID=HEX")
    args = parser.parse_args()

    path = args.log or f"scale-probe-{dt.datetime.now(dt.timezone.utc):%Y%m%dT%H%M%SZ}.jsonl"
    log = Log(path)
    log.event("start", cmd=args.cmd, argv=sys.argv[1:])
    try:
        asyncio.run({"scan": scan, "watch": watch, "gatt": gatt}[args.cmd](args, log))
    except KeyboardInterrupt:
        pass
    finally:
        log.event("stop")
        log.close()
        print(f"log: {path}")


if __name__ == "__main__":
    main()
