#!/usr/bin/env python3
"""Drive the CF577 over BLE ourselves (Torre protocol, docs/protocol.md §3.2/§3.3). Nothing leaves this machine.

    scale-drive.py hello   <address>              auth if the advert asks for it, then read-only queries
    scale-drive.py measure <address> [--seconds]  hello, then time sync, 2400, select the guest user, and
                                                  decode the FFF3 stream until "measurement complete"

Every frame in either direction is appended to a JSONL log (scale-drive-<UTC>.jsonl).
Needs bleak and the `openssl` binary (AES for the connect-time auth); --proxy also needs bleak-esphome.
"""
import argparse, asyncio, base64, datetime as dt, hashlib, json, struct, subprocess, sys, time, uuid
import os
import bleak

U = lambda s: f"0000{s}-0000-1000-8000-00805f9b34fb"
FFF1, FFF2, FFF3 = U("fff1"), U("fff2"), U("fff3")
IV = b"2222222222222222"


def aes(key, data, decrypt=False):
    return subprocess.run(["openssl", "enc", "-aes-128-cbc", "-d" if decrypt else "-e", "-K", key.hex(),
                           "-iv", IV.hex()], input=data, capture_output=True, check=True).stdout


def auth_key(mac):
    return hashlib.md5(mac.replace(":", "").upper().encode()).digest()


def auth_packets(key, text, kind):
    payload = base64.b64encode(aes(key, text.encode()))  # the Base64 *text* goes on the wire
    n = (len(payload) + 14) // 15
    out = []
    for i in range(n):
        p = bytes([kind, n, i, len(payload)]) + payload[i * 15:(i + 1) * 15]
        x = 0
        for b in p:
            x ^= b
        out.append(p + bytes([x]))
    return out


def self_test():
    got = [p.hex().upper() for p in auth_packets(auth_key(TEST_MAC), TEST_NONCE, 0xC0)]
    assert got == TEST_EXPECT, got


WEIGHT = {0: "live", 1: "STABLE", 2: "overweight", 3: "stepped off"}
PHASE = {0: "-", 1: "measuring", 2: "ok", 3: "FAILED"}


def describe_fff3(d):
    if d[0] in (0x01, 0x11, 0x19, 0x0D) and len(d) >= 8:
        a, b = d[2], d[3]
        w = struct.unpack_from("<H", d, 4)[0] / 100
        return (f"weight {w:6.2f} kg  {WEIGHT[(a >> 2) & 3]:11}  impedance {PHASE[(a >> 4) & 3]:9}  "
                f"heart {PHASE[(a >> 6) & 3]:9} hr={d[7]}" + ("  POWERING OFF" if b & 0x40 else "")
                + ("  ** COMPLETE **" if b & 0x80 else ""))
    if d[0] == 0x02 and len(d) >= 8:
        vals = [struct.unpack_from("<I", d, o)[0] for o in range(4, len(d) - 3, 4)]
        return f"impedance frame mask {d[2]:#04x} kind {d[3]:#04x}: " + " ".join(f"{v:#010x}" for v in vals)
    if d[0] == 0x16:
        return f"impedance ERROR code {d[4]:#04x}" if len(d) > 4 else "impedance ERROR"
    return {5: "new stored history available", 6: "user being selected on the scale"}.get(d[0], "")


def name_bitmap(a):
    """The user's name as the scale wants it: a 1-bit picture, row by row, most significant bit first,
    1 = ink (ImageUtil.bitmapToBinary), zero-padded to 800 bytes. --name-image takes any picture instead."""
    if not (a.name or a.name_image):
        return bytes(800)
    from PIL import Image, ImageDraw, ImageFont
    w, h = a.canvas
    if a.name_image:
        src = Image.open(a.name_image).convert("RGBA")
        bg = Image.new("RGBA", src.size, "white")
        bg.alpha_composite(src)
        src = bg.convert("L")
        src.thumbnail((w, h))
        img = Image.new("L", (w, h), 255)
        img.paste(src, ((w - src.width) // 2, (h - src.height) // 2))
    else:
        img = Image.new("L", (w, h), 255)
        font_file = subprocess.run(["fc-match", "-f", "%{file}", "sans:bold"], capture_output=True, text=True).stdout
        size = h
        while size > 6:
            font = ImageFont.truetype(font_file, size)
            l, t, r, b = ImageDraw.Draw(img).textbbox((0, 0), a.name, font=font)
            if r - l <= w - 2 and b - t <= h - 2:
                break
            size -= 1
        ImageDraw.Draw(img).text(((w - (r - l)) // 2 - l, (h - (b - t)) // 2 - t), a.name, font=font, fill=0)
    bits = [1 if p < 128 else 0 for p in img.getdata()]
    if a.preview:
        print("\n".join("".join("#" if bits[y * w + x] else "." for x in range(w)) for y in range(h)))
    bits += [0] * (-len(bits) % 8)
    out = bytes(int("".join(map(str, bits[i:i + 8])), 2) for i in range(0, len(bits), 8))
    if len(out) > 800:
        sys.exit(f"a {w}x{h} bitmap is {len(out)} bytes; the field holds 800")
    return out.ljust(800, b"\0")


def user_record(a):
    """The 983-byte user record of docs/protocol.md §3.2 (`rq9.m`), with no history."""
    ident = lambda t: t.encode().ljust(64, b"\0")
    u16 = lambda kg: struct.pack("<H", int((kg + 0.005) * 100))
    r = ident(a.user_id) + ident(a.member_id)
    r += bytes([a.age, 1 if a.sex == "m" else 0]) + struct.pack("<H", a.height) + b"\0"
    r += u16(a.weight) + bytes([a.avatar]) + u16(0) + u16(0)   # avatar, target, ideal
    r += bytes(1 + 14 + 28)                                    # history count, 7 weights, 7 timestamps
    r += name_bitmap(a)
    assert len(r) == 983
    return r


class Scale:
    def __init__(self, client, log):
        self.c, self.log = client, log
        self.q = {FFF1: asyncio.Queue(), FFF2: asyncio.Queue()}
        self.fff3 = []
        self.complete = asyncio.Event()
        self.gone = asyncio.Event()

    def event(self, kind, **f):
        self.log.write(json.dumps({"t": dt.datetime.now(dt.timezone.utc).isoformat(timespec="milliseconds"),
                                   "kind": kind, **f}) + "\n")
        self.log.flush()

    def on(self, uuid):
        def h(_s, data):
            data = bytes(data)
            note = describe_fff3(data) if uuid == FFF3 else ""
            print(f"{time.strftime('%H:%M:%S')} {uuid[4:8]} <- {data.hex(' ')}" + (f"   | {note}" if note else ""), flush=True)
            self.event("rx", char=uuid[4:8], hex=data.hex())
            if uuid == FFF3:
                self.fff3.append(data)
                if data[0] in (0x01, 0x11, 0x19) and len(data) > 3 and data[3] & 0x80:
                    self.complete.set()
            else:
                self.q[uuid].put_nowait(data)
        return h

    async def write(self, uuid, data, note=""):
        print(f"{time.strftime('%H:%M:%S')} {uuid[4:8]} -> {data.hex(' ')}" + (f"   | {note}" if note else ""), flush=True)
        self.event("tx", char=uuid[4:8], hex=data.hex(), note=note)
        await self.c.write_gatt_char(uuid, data, response=True)

    async def recv(self, uuid, timeout=3.0):
        try:
            return await asyncio.wait_for(self.q[uuid].get(), timeout)
        except asyncio.TimeoutError:
            print(f"         {uuid[4:8]}    (no reply in {timeout:.0f} s)", flush=True)
            return None

    async def ask(self, uuid, hexcmd, note="", timeout=3.0):
        while not self.q[uuid].empty():
            self.q[uuid].get_nowait()
        await self.write(uuid, bytes.fromhex(hexcmd), note)
        return await self.recv(uuid, timeout)

    async def data(self, payload, mtu, quiet=False):
        n = mtu - 2
        chunks = [bytes([0, seq]) + payload[o:o + n] for seq, o in enumerate(range(0, len(payload), n))]
        if quiet:
            print(f"         fff2 -> {len(chunks)} data chunks, {len(payload)} bytes", flush=True)
        for ch in chunks:
            if quiet:
                self.event("tx", char="fff2", hex=ch.hex(), note="data")
                await self.c.write_gatt_char(FFF2, ch, response=True)
            else:
                await self.write(FFF2, ch, "data")

    async def authenticate(self, mac):
        key, nonce = auth_key(mac), str(uuid.uuid4())[:15]
        for p in auth_packets(key, nonce, 0xC0):
            await self.write(FFF2, p, "auth challenge")
        buf = b""
        while True:
            f = await self.recv(FFF2, 5)
            if f is None:
                return False
            if f[0] == 0xC3:
                return b"\xc3\x01\x00\x01\x00" in f
            if f[0] != 0xC1:
                continue
            buf += f[4:-1]
            if f[2] == f[1] - 1:
                break
        dev = aes(key, base64.b64decode(buf), decrypt=True).decode()
        print(f"         device uuid {dev!r}")
        self.event("auth", device_uuid=dev)
        for p in auth_packets(key, f"{nonce}_{dev}", 0xC2):
            await self.write(FFF2, p, "auth confirm")
        while True:
            f = await self.recv(FFF2, 5)
            if f is None:
                return False
            if f[0] == 0xC3:
                return b"\xc3\x01\x00\x01\x00" in f


def decode_impedance(w):
    n = [(w >> (4 * i)) & 15 for i in range(8)]
    a, b = (n[3] << 4) | n[1], n[5]
    c = (n[6] << 12) | (n[4] << 8) | (n[2] << 4) | n[0]
    return (((c - a * b) ^ a) & 0xFFFF) / 10


async def history(s, user_id, mtu, label):
    """Pull the readings the scale stored for one user (docs/protocol.md §3.2, "History stored on the scale")."""
    uid = user_id.ljust(64, b"\0")
    if not await s.ask(FFF2, "0203074000", f"history for {label}"):
        return None
    await s.data(uid, mtu, quiet=True)
    r = await s.ask(FFF2, "020108", "history: id sent (00 ok, 02 user not found)")
    if not r or len(r) < 4 or r[3] != 0:
        return []
    await s.write(FFF2, bytes.fromhex("020109"), "history: send")
    records, buf, seen = [], b"", set()
    while True:
        f = await s.recv(FFF2, 6)
        if f is None:
            break
        if f[0] == 0x00:
            if f[1] not in seen:
                seen.add(f[1])
                buf += f[2:]
            continue
        if f[0] == 0x02 and len(f) > 2 and f[2] == 0x0A:
            member, body = buf[:64].rstrip(b"\0").decode("ascii", "replace"), buf[64:]
            for o in range(0, len(body) - 47, 48):
                t, w = struct.unpack_from("<IH", body, o)
                z = [decode_impedance(v) for v in struct.unpack_from("<10I", body, o + 8)]
                records.append({"user": label, "member": member, "time": t, "weight_kg": w / 100, "heart": body[o + 6],
                                "imp_kind": body[o + 7], "ohm_20_100_pairs_RA_LA_trunk_RL_LL": z, "raw": body[o:o + 48].hex()})
            more = len(f) > 3 and f[3] == 0 and buf
            buf, seen = b"", set()
            if not more:
                await s.ask(FFF2, "02020A00", "history: finished", 2)
                break
    for r in records:
        z = r["ohm_20_100_pairs_RA_LA_trunk_RL_LL"]
        print(f"         {label:12} {dt.datetime.fromtimestamp(r['time']):%Y-%m-%d %H:%M:%S}  {r['weight_kg']:6.2f} kg  hr {r['heart']:3}  "
              + " ".join(f"{v:5.1f}" for v in z))
        s.event("history", **r)
    return records


async def keepalive(s):
    while True:
        await asyncio.sleep(4)
        try:
            await s.c.write_gatt_char(FFF1, bytes.fromhex("1000"), response=True)
        except Exception:  # noqa: BLE001 - the connection went away; the main task reports it
            return


async def use_proxy(host, key):
    """Route bleak through an ESPHome Bluetooth proxy instead of this machine's adapter (no Home Assistant
    needed): habluetooth supplies the manager, bleak-esphome the proxy's scanner and connections."""
    import habluetooth
    from habluetooth.usage import install_multiple_bleak_catcher
    from bleak_esphome import APIConnectionManager, ESPHomeDeviceConfig
    mgr = habluetooth.BluetoothManager()
    habluetooth.set_manager(mgr)
    await mgr.async_setup()
    install_multiple_bleak_catcher()
    conn = APIConnectionManager(ESPHomeDeviceConfig(address=host, noise_psk=key))
    await asyncio.wait_for(conn.start(), 20)
    print(f"using ESPHome proxy {host}")
    return conn


async def run(args):
    if args.proxy:
        key = os.environ.get("ESPHOME_KEY")
        if not key:
            sys.exit("--proxy needs the proxy's API encryption key in the ESPHOME_KEY environment variable")
        await use_proxy(args.proxy, key)
    print("scanning for the advertisement ...")
    found = {}

    def on_adv(dev, adv):
        if dev.address.upper() == args.address.upper():
            found["adv"] = adv
    target = args.address
    if args.proxy:
        import habluetooth
        mgr = habluetooth.get_manager()
        for _ in range(150):   # the proxy feeds the manager; ask it rather than running our own scanner
            info = mgr.async_last_service_info(args.address.upper(), True)
            if info:
                found["adv"], target = info, info.device
                break
            await asyncio.sleep(0.1)
    else:
        async with bleak.BleakScanner(on_adv):
            for _ in range(100):
                if found:
                    break
                await asyncio.sleep(0.1)
    if not found:
        sys.exit("scale not advertising: step on it briefly to wake it, then retry")
    mfr = b"".join(found["adv"].manufacturer_data.values())
    flags = mfr[-1] if mfr else 0
    need_auth = bool(flags & 0x20) if args.auth is None else args.auth
    print(f"advert flags {flags:#04x}: needAuth={bool(flags & 0x20)} https={bool(flags & 0x40)}")

    logname = f"scale-drive-{dt.datetime.now(dt.timezone.utc):%Y%m%dT%H%M%SZ}.jsonl"
    with open(logname, "a") as log:
        gone = asyncio.Event()
        async with bleak.BleakClient(target, disconnected_callback=lambda _c: (print("** disconnected **", flush=True), gone.set()), timeout=20) as c:
            s = Scale(c, log)
            s.event("connected", cmd=args.cmd, mtu=c.mtu_size, adv=mfr.hex())
            await c.start_notify(FFF1, s.on(FFF1))
            print("FFF1 reads", bytes(await c.read_gatt_char(FFF1)))
            await c.start_notify(FFF2, s.on(FFF2))
            await c.start_notify(FFF3, s.on(FFF3))
            if need_auth:
                ok = await s.authenticate(args.address)
                print("auth", "OK" if ok else "FAILED / no answer")
                s.event("auth_result", ok=ok)
            r = await s.ask(FFF1, "0200", "get MTU")
            mtu = struct.unpack_from("<H", r, 2)[0] if r and len(r) >= 4 else 20
            mtu = min(mtu or 20, c.mtu_size - 3)
            print(f"         chunk size {mtu}")
            ka = asyncio.create_task(keepalive(s))
            await s.ask(FFF1, "1C020200", "get bind state")
            await s.ask(FFF1, "05020200", "get unit")
            await s.ask(FFF1, "07020200", "get impedance switch")
            await s.ask(FFF1, "06020200", "get heart-rate switch")
            await s.ask(FFF1, "0E0100", "get WiFi config state")
            await s.ask(FFF2, "05020500", "list stored users", 4)
            await asyncio.sleep(1.5)
            if args.cmd == "history":
                users = []
                while (f := await s.recv(FFF2, 0.2)) is not None:
                    pass
                await s.write(FFF2, bytes.fromhex("05020500"), "list stored users")
                buf = b""
                while (f := await s.recv(FFF2, 4)) is not None and f[0] == 0:
                    buf += f[2:]
                users = [buf[1 + i * 64:65 + i * 64] for i in range(buf[0] if buf else 0)]
                total = 0
                for u in users + [b"0" * 64]:
                    label = "(unassigned)" if u == b"0" * 64 else u.rstrip(b"\0").decode()
                    recs = await history(s, u, mtu, label)
                    print(f"         => {label}: {len(recs or [])} record(s)")
                    total += len(recs or [])
                print(f"         TOTAL {total} stored record(s)")
            if args.cmd == "store":
                rec = user_record(args)
                if await s.ask(FFF2, "050301" + struct.pack("<H", len(rec)).hex(), f"store user, {len(rec)} bytes"):
                    await s.data(rec, mtu, quiet=True)
                    await s.ask(FFF2, "050102", "store user: done (00 ok, 03 name bitmap, 04 full, ff length)", 6)
            if args.cmd == "measure":
                now = int(time.time())
                off = -time.timezone if not time.localtime().tm_isdst else -time.altzone
                hours, rem = divmod(abs(off), 3600)
                tz = hours | (0x80 if off < 0 else 0)
                await s.ask(FFF1, "0406" + struct.pack("<I", now + rem).hex() + f"{tz:02x}00", "sync time")
                await s.ask(FFF1, "2400", "start measurement")
                ids = bytes(128)
                if args.age:
                    rec = user_record(args)
                    ids = rec[:128]
                    if await s.ask(FFF2, "050301" + struct.pack("<H", len(rec)).hex(), f"store user, {len(rec)} bytes"):
                        await s.data(rec, mtu, quiet=True)
                        await s.ask(FFF2, "050102", "store user: done (00 ok, 03 name bitmap, 04 full, ff length)", 6)
                if await s.ask(FFF2, "0503068000", "select user"):
                    await s.data(ids, mtu, quiet=True)
                    await s.ask(FFF2, "050107", "select user: done (00 ok)")
                print(f"\n>>> STEP ON NOW, bare feet, hold the grips. Listening up to {args.seconds} s.\n", flush=True)
                waits = [asyncio.create_task(s.complete.wait()), asyncio.create_task(gone.wait())]
                await asyncio.wait(waits, timeout=args.seconds, return_when=asyncio.FIRST_COMPLETED)
                if s.complete.is_set():
                    await asyncio.sleep(3)
                    if not gone.is_set():
                        await s.ask(FFF1, "2800", "stop measurement")
            else:
                waits = [asyncio.create_task(gone.wait())]
                await asyncio.wait(waits, timeout=args.seconds)
            ka.cancel()
    print("log:", logname)


TEST_MAC, TEST_NONCE = "88:4A:18:80:31:49", "123e4567-e89b-1"  # same vector as AuthAndReplyTests.cs
TEST_EXPECT = ["C00200186A723332524B684443515575324A41FD", "C00201187A515839624E513D3DEC"]

if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("cmd", choices=["hello", "store", "measure", "history", "preview"])
    ap.add_argument("address")
    ap.add_argument("--seconds", type=int, default=None)
    ap.add_argument("--age", type=int, help="give a profile to store and select a user instead of the guest")
    ap.add_argument("--sex", choices=("m", "f"), default="m")
    ap.add_argument("--height", type=int, help="cm")
    ap.add_argument("--weight", type=float, default=0.0, help="kg, last known")
    ap.add_argument("--avatar", type=int, default=0)
    ap.add_argument("--user-id", default="ru-user-1")
    ap.add_argument("--member-id", default="ru-member-1")
    ap.add_argument("--name", help="text to show as the user's name")
    ap.add_argument("--name-image", help="a picture to show instead of text (scaled to fit, thresholded)")
    ap.add_argument("--canvas", type=lambda t: tuple(map(int, t.split("x"))), default=(104, 32),
                    help="name bitmap size, WxH (SDK default 104x32; the real value is per-device)")
    ap.add_argument("--preview", action="store_true", help="print the bitmap as text")
    ap.add_argument("--proxy", default=os.environ.get("ESPHOME_HOST"),
                    help="ESPHome Bluetooth proxy host; key in $ESPHOME_KEY (default: $ESPHOME_HOST, else local adapter)")
    ap.add_argument("--auth", action=argparse.BooleanOptionalAction, default=None, help="force auth on/off")
    a = ap.parse_args()
    self_test()
    if a.cmd == "preview":
        a.preview = True
        name_bitmap(a)
        sys.exit()
    a.seconds = a.seconds or (90 if a.cmd == "measure" else 8)
    asyncio.run(run(a))
