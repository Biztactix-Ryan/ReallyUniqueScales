# ReallyUniqueScales

Own your own scale. This talks to a **Lefu CF577** 8-electrode body-composition scale (sold as "Unique
Scales", among other brands) without the vendor's app or cloud, and keeps the readings locally.

Three ways in, in increasing order of independence:

1. **Bluetooth** — an Android app connects to the scale, sends a user profile to trigger a measurement, and
   reads the result. Works regardless of network.
2. **WiFi** — the scale is told, over Bluetooth during setup, which **hostname** to upload to. Point it at our
   own server and it reports directly, with no phone involved. This is a runtime setting, not firmware, so it
   needs no modification to the scale. It posts JSON to four known endpoints (`docs/protocol.md` §7.0), all ten
   impedances included — but its `register` call also posts the WiFi password to that server.
3. **Custom firmware** — our own ESP8266 image inside the scale, replacing only the WiFi half and keeping the
   stock measurement side. Standalone: no phone, all ten impedances, and the WiFi password never leaves the
   device. **This is the destination**; not started, see `docs/protocol.md` §8.3.

Non-negotiables: no measurement data goes to the vendor's cloud, and once the scale is set up its WiFi
credentials stay on the device. Stock firmware breaks the second one — its `register` call uploads the SSID
and password to whichever host it was pointed at.

Everything known about the hardware, the BLE protocol candidates, the vendor app's API, the firmware-update
path and the body-composition algorithm is written up in **[`docs/protocol.md`](docs/protocol.md)**. Read that
first; it is the working document.

> **Status (2026-12-02): the Bluetooth route works.** The scale has been driven end to end without the
> vendor app: login, users, name pictures, live weigh-ins and stored history, with body composition
> reproduced to match the scale's own screen (body age excepted). The WiFi protocol is documented from an
> older firmware build than the unit's and is not confirmed against the device; custom firmware is not started.

## Layout

| Path | What |
|---|---|
| `docs/protocol.md` | The reverse-engineering write-up and the plan. Start here. |
| `server/RuScales.Protocol` | The Torre protocol as a library: command builders, the user record, MTU chunking, the auth handshake, measurement-frame and stored-history parsing, and the impedance decode. **Working** — 170 tests. The Python tools, not this library, are what has been run against the real scale. |
| `server/RuScales.Capture` | First-contact capture listener (§7.1 stage A1): answers whatever the scale connects to and records it. **Working.** |
| `tools/scale-probe.py` | BLE probe from a desktop: find the scale, map its GATT table, log every notification. **Working.** |
| `tools/btsnoop.py` | Turns an Android HCI snoop log into the GATT operations exchanged (JSONL). **Working.** |
| `tools/find_fields.py` | Finds a known weight and impedance-like runs inside unknown frames, scored by how much they match a real reading. **Working.** |
| `tools/bodycomp_ref.py` | Reference oracle for the body-composition algorithm: runs the vendor's own ARM64 core under emulation, no licence key needed. **Working, verified.** |
| `tools/cf577-fields.json` | Output slot → field-name map for that algorithm (104 named fields). |
| `tools/scale-drive.py` | Drives the scale over BLE without the vendor app: login, users, name pictures, a live weigh-in, stored history. Works directly or through an ESPHome Bluetooth proxy. **Working, confirmed on the device.** |
| `tools/ghidra/` | The headless Ghidra scripts used on the vendor library and the firmware images (`DecompileFns.java`, `DecompileAll.java`, `esp2elf.py`). |
| `tools/res_extract.py` | Unpacks the screen-resource firmware image into its bitmaps. |
| `android/` | Kotlin + Compose app: scale setup (BLE pairing, WiFi config pointed at our server) and BLE readings. **Not started** — waiting on the protocol. |

## Quick start

Python tools need one venv:

```sh
python3 -m venv ~/.venvs/scale
~/.venvs/scale/bin/pip install bleak unicorn capstone
```

**Find the scale and watch what it does over BLE:**

```sh
P="$HOME/.venvs/scale/bin/python -I tools/scale-probe.py"
$P scan                 # step on the scale to wake it
$P gatt <address>       # GATT map plus every notification
```

**Catch what the scale sends over WiFi** (point its hostname here with a static DNS entry on the AP):

```sh
dotnet run --project server/RuScales.Capture -- --ports 80,443 --out ./captures
```

It answers plain HTTP and TLS alike. The TLS certificate is self-signed on purpose: if the scale accepts it,
the scale does not validate certificates, which is itself a useful finding. Each connection is recorded to a
JSONL log plus a raw `.bin` dump.

**Decode a capture** (the method is `docs/protocol.md` §3.1):

```sh
adb bugreport bug.zip && unzip -j bug.zip 'FS/data/misc/bluetooth/logs/btsnoop_hci.log'
python3 -I tools/btsnoop.py btsnoop_hci.log --handles
python3 -I tools/btsnoop.py btsnoop_hci.log --only notify,indicate,write_cmd --jsonl frames.jsonl
python3 -I tools/find_fields.py --jsonl frames.jsonl --weight 95.0 --impedances --checksum
```

**Compute body composition from raw impedances** (needs `libbh2BodyComposition.so`, extracted from the vendor
APK; it is deliberately not in this repo):

```sh
~/.venvs/scale/bin/python -I tools/bodycomp_ref.py --lib <path>/libbh2BodyComposition.so \
    --sex m --age 41 --height 185 --weight 95.0 \
    --z20 520,515,48,300,302 --z100 455,450,42,265,266
~/.venvs/scale/bin/python -I tools/bodycomp_ref.py --lib <path> --selftest   # 162 identity checks
```

## Ground rules

- **The scale's raw measurement is weight plus 10 impedances** (5 body segments × 2 frequencies). Store those.
  Everything else — fat, muscle, water, bone — is a function of them and can be recomputed later.
- **Compute body composition in one place.** Two implementations drift.
- **Don't commit captures or vendor artefacts.** `.gitignore` covers `*.so`, `*.apk`, `captures/`, `*.pcap`
  and `btsnoop*.log`. The decompiled vendor code is Lefu's, not ours, and is not published here;
  `docs/protocol.md` §2 says how to regenerate it from the vendor's app.
- **Don't let the scale reach the internet** until the Bluetooth captures are done — it may fetch a firmware
  update. See `docs/protocol.md` §7.1 and §8.

## Related

The Home Assistant integration built on this research is **[Tare](https://github.com/Biztactix-Ryan/ha-tare)**:
it collects weigh-ins over Bluetooth and computes body composition locally.
