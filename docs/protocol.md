# CF577 body-composition scale

**Goal:** trigger a measurement on the scale and read the results directly, without the vendor cloud, then land
them in `health.db` alongside the Withings data. **Later:** custom scale firmware that is WiFi only, needs no
Bluetooth, and uploads straight to our own server.

**Status (2026-11-25):** the scale is due in a day or two. The app, its firmware-update API and its
body-composition algorithm have been reverse-engineered from the APK, and three tools are built and tested:
the desktop BLE probe (§2.1), the algorithm oracle (§5.4) and the first-contact capture listener (§7.2).
The Torre BLE protocol is documented in full from the SDK (§3.2), including the result frames, and the
scale's own BLE firmware corroborates it (§8.2). The **WiFi upload protocol is known too** (§7.0), read out
of the firmware, which we now have for all four components (§8.1).
**None of it is confirmed against the device yet; that needs the scale.**

> Sections 4 and 5 hold details reverse-engineered from Lefu's app and BestHealth's native library, for
> interoperability with a scale we own. The raw decompiled vendor code those sections cite is the vendor's,
> so it is not published with this repository; §2 says how to regenerate it from the vendor's own app.

---

## 1. The device

From the print proof of the manual (AliExpress file `S71fb23cdcf00410a831d2c324c8a9742j.pdf`: model **CF577**,
part P01.577-0005 V1.1, 2023-08), public listings, and the app's own code:

- **Maker:** 深圳市乐福衡器有限公司, Shenzhen Lefu (FCC listing: Shenzhen Unique Scales, `CF577BLE+WIFI`). It's
  an OEM design sold under several brands (Unique, Lefucloud, and listings pairing it with OKOK/BUZUD/Tuya apps).
- **Measurement:** 8 electrodes (hand grip + feet), dual-frequency BIA at **20 kHz and 100 kHz**, segmental
  results (trunk and each arm and leg).
- **Hardware:** 3.5" colour TFT showing results on the scale, Bluetooth + WiFi, rechargeable 800 mAh Li-ion,
  180 kg capacity, 0.05 kg resolution.
- **App:** "Unique Health" (`com.lefu.xin`, Shenzhen Unique Scales). The algorithm library has CF577-specific
  calibration (`z_trim_leFu_CF577`, `…CF577_2`), so this app is built for this exact hardware.
- **Product family:** Lefu's **"Torre"** line of Bluetooth+WiFi TFT scales. Confirmed from the vendor's own
  device catalogue (`common/getDeviceSettingByVersionPage`, §4.1), which lists **17 CF577 variants** — plain
  `CF577`, `LEFU-CF577`, `LEFU_SCALE_CF577`, `CF577_Mix` and a dozen rebrands (`CF577_BG`, `CF577_ETA`,
  `CF577_Venus`, `RULEYE_CF577`, `eebbl_CF577`, …). Every one of them is `deviceProtocolType: 3`
  = **Torre**, `deviceConnectType: 2` (direct connection, not broadcast) and `deviceAccuracyType: 2`.
  Two `deviceName: "CF577"` rows differ only by `sign` and calculate type: `sign 00` →
  `deviceCalcuteType 4` (`Alternate8`), `sign 01` → `12` (`Alternate8_3`). That is very likely the
  CF577 / CF577_2 split in the algorithm (§5.2), selected by the `sign` byte the scale advertises.
  None of the CF577 entries carries an `advancedConfig`, so the per-device overrides in §3.2 (name-bitmap
  canvas and length) stay at their defaults: 104×32, 800 bytes.
- **Chips (from the firmware, §8):** WiFi is an **ESP8266**; the BLE/application processor is an ARM
  Cortex-M; there is a separate small MCU for the load cells and BIA front end, and the screen artwork lives
  on external flash.

## 2. Capture setup and where things are

| What | Where / state |
|---|---|
| Capture phone | Galaxy S10 5G (SM-G977B), Android 12. Magisk installed, but `su` isn't reachable from adb yet (grant Shell in Magisk to fix). |
| BLE capture | Developer options → **Bluetooth HCI snoop log = Enabled** (full, not "Filtered"). Bluetooth was toggled afterwards and `dumpsys bluetooth_manager` shows `mSnoopLogSettingAtEnable = full`. Without root, pull the log with `adb bugreport`; it's in `FS/data/misc/bluetooth/logs/`. |
| App | Unique Health **4.2.4** (versionCode 281), installed from APKPure as base + `config.arm64_v8a` + `config.en` + `config.xxhdpi`. All splits signed with cert SHA-1 `2475a6d5e9a083cd5f7214aa52a5df90224b12e8`, the key APKPure lists for every version. Logged in to a test account. Permissions: Bluetooth scan/connect/advertise, location, notifications. |
| Install note | adb installs need `verifier_verify_adb_installs` set to 0 for the install and back to 1 afterwards (no Play account on the phone). |
| Getting the APK | APKPure's `d.apkpure.com` host returns 403; **`d.apkpure.net` works**: `curl -L -o x.xapk 'https://d.apkpure.net/b/XAPK/com.lefu.xin?version=latest'`. Take the **XAPK**, not the bare APK — the base alone crashes at launch with `MissingLibraryException: libmmkv.so`, because the native libraries are in the `config.arm64_v8a` split. Install with `adb install-multiple base.apk config.arm64_v8a.apk config.en.apk config.xxhdpi.apk`. Verify every split carries the same signer before installing. |
| Python venv | `~/.venvs/scale`, with `bleak` (BLE), `unicorn` (ARM64 emulation) and `capstone` (disassembly): `python3 -m venv ~/.venvs/scale && ~/.venvs/scale/bin/pip install bleak unicorn capstone` |
| Desktop probe | `tools/scale-probe.py` (§2.1) — uses this PC's own Bluetooth adapter, no dongle needed. |
| Capture listener | `server/RuScales.Capture` (§7.2) — answers whatever the scale connects to and records it. |
| Algorithm oracle | `tools/bodycomp_ref.py` (§5.4) — runs the vendor algorithm under emulation. |
| CF577 firmware | Not in the repo. All four images (BLE, MCU, WiFi, screen resources) are at `~/snap/ghidra/common/rhd/cf577-fw/` with `SHA256SUMS` and `espmap.py`. How they were obtained: §4.1. What they say: §7.0, §8.1, §8.2. |
| Vendor `.so` | Not in the repo. Extract from the APK: `unzip -j config.arm64_v8a.apk 'lib/arm64-v8a/libbh2BodyComposition.so' -d <dir>`. A copy is at `~/snap/ghidra/common/rhd/`. |
| Decompiled app | **Not published** (it is the vendor's code). Regenerate it locally; class and method names cited in this document refer to that output (the vendor's own packages and all of `defpackage`). jadx 1.5.6 at `~/.local/opt/jadx-1.5.6` (SHA-256 checked against the release); re-run with `jadx -j 8 --no-res -d <out> com.lefu.xin.apk`, about 4 minutes. Methods jadx reports as "not decompiled" (the `FFF3` parser `m97.Y` was one) come out with `jadx --single-class m97 --show-bad-code …`, or as raw instructions with `-m fallback`. |
| Native library work | **Decompiler output not published** (`bh2.c` all, `bh2-core.c` algorithm, `bh2-jni.c` wrapper, `bh2-helpers.c`). The headless scripts that produce it are in `tools/ghidra/` (`DecompileFns.java`, `DecompileAll.java`, `esp2elf.py`). Ghidra 12.2 (snap); the project itself and the `.so` files stay at `~/snap/ghidra/common/rhd/`. |

Re-run a decompile:
```sh
W=~/snap/ghidra/common/rhd
ghidra.analyzeHeadless $W/proj bh2 -process libbh2BodyComposition.so -noanalysis \
  -scriptPath $W/scripts -postScript DecompileFns.java $W/out/x.c <FunctionName>...
```

### 2.1 Desktop BLE probe — first thing to run when the scale arrives

No dongle needed; it uses this machine's own adapter. Every run appends to a JSONL log, which is the raw
material, so keep them.

```sh
P="$HOME/.venvs/scale/bin/python -I tools/scale-probe.py"
$P scan                 # step on the scale to wake it; note address, name, services, manufacturer data
$P scan --all           # if nothing scale-like appears
$P watch <address>      # passive: does weight show up in the advertisements alone?
$P gatt <address>       # GATT map, reads every readable characteristic, logs every notification
```

`gatt` also takes `--write UUID=HEX` (repeatable, 150 ms apart) for replaying a captured command sequence.
The scale accepts **one connection at a time**, so don't run this while the phone app is connected.

### 2.2 Phone-side BLE capture (preferred) and the nRF52840 dongle (over the air)

**From the phone** (preferred: it records every GATT operation exactly, with nothing lost to radio conditions):
the HCI snoop log is already enabled. After a measurement, `adb bugreport` and read
`FS/data/misc/bluetooth/logs/btsnoop_hci.log` in Wireshark. With root (Magisk → Superuser → allow Shell) it
can be read live instead.

**Over the air with the nRF52840 dongle** (useful as a cross-check, and the only option if the
phone's log ever looks wrong):

1. `sudo apt install wireshark` and add yourself to the `wireshark` group. *(Not installed yet.)*
2. Download **nRF Sniffer for Bluetooth LE** (4.x) from Nordic.
3. Put the dongle in its bootloader: press the small sideways RESET button; the red LED pulses. Flash
   `hex/sniffer_nrf52840dongle_nrf52840_*.hex` with nRF Connect for Desktop → Programmer.
4. Copy the zip's `extcap/` files to `~/.config/wireshark/extcap/`, install its `requirements.txt` (pyserial)
   into the Python those scripts use, and make `nrf_sniffer_ble.sh` executable.
5. In Wireshark, start the *nRF Sniffer for Bluetooth LE* interface and pick the scale from the device list
   **before** the phone connects, so the sniffer follows the connection. Then do a measurement.

## 3. BLE protocol: candidates (unconfirmed until the scale arrives)

> **First contact, 2026-12-01** (`tools/scale-probe.py scan` and `gatt`, read-only, logs
> `scale-probe-20261201T0818*.jsonl`). Advertises as `CF577`, address `CF:xx:xx:xx:xx:xx`, manufacturer data
> id `0xCF40` followed by the rest of the MAC. **It is the Torre protocol**: service `FFF0` with `FFF1`
> (read/write/notify, reads `V1.1`), `FFF2` (read/write/write-without-response/notify, reads `V1.0`) and
> `FFF3` (indicate) — the roles §3.2 assigns. Device Information: manufacturer `lefu`, model `CF577`,
> hardware `V1.5`, serial = the address as twelve hex digits, **firmware `127.305.303.520`**. That is newer in every component
> than the images analysed in §8 (`126.149.008.417`): BLE 305 vs 149, WiFi 303 vs 008, RES 520 vs 417. So
> §7.0, §8.4 and §8.5 describe an older build and need re-checking against the matching images. MTU 23.
> Battery 64 %. The scale dropped the idle connection after about four seconds.
>
> **First measurement driven by us, 2026-12-01** (`tools/scale-drive.py measure`, log
> `scale-drive-20261201T082326Z.jsonl`; nothing sent to the vendor). Confirmed on the device:
>
> - **Auth is required** (advert flags `0x69`: needAuth and https set; the flag byte is the last byte of the
>   manufacturer data) and the §3.2 exchange works as written. Without it the scale drops the link.
> - `0200` → MTU 244. Fresh from the box: not bound (`1C 02 02 00`), no users, unit kg, WiFi state 0.
> - Guest flow works unbound: `0406` time sync, `2400`, then `050306` with 128 zero bytes. The select
>   answers `05 02 07 02` (not `00`) and the scale measures anyway.
> - The `FFF3` stream is as §3.2 describes: live → stable → impedance measuring (about 10 s) → ok → three
>   `02` frames (masks `03`, `0C`, `10`, kind `00`) → heart rate → the complete frame (state B bit 7),
>   about 30 s after stepping on. Weight is 0.01 kg. Bytes 9–12 of the weight frame carry `14 06 03 64`
>   once impedance is done (not understood).
> - **New: frame `03` carries the impedances in the clear.** `03 0C 1F 01` + five u16 LE (20 kHz) and
>   `03 0C 1F 03` + five (100 kHz), in 0.1 Ω, order right arm, left arm, trunk, right leg, left leg. The SDK
>   ignores this frame. All ten equal the §5.1 decode of the encoded values exactly, which confirms both
>   the nibble decoding and the segment/frequency order of the `02` frames.
> - An idle scale sends `01` frames with weight state "stepped off" and then "powering off" (state B bit 6)
>   before the weigh-in starts; ignore them.
>
> **With a stored user, same day** (log `scale-drive-20261201T082926Z.jsonl`):
>
> - `050301 D703` + the **983-byte** record (no birthday) + `050102` → `05 02 02 00`. A blank name bitmap is
>   accepted. Sending the same ids again updates rather than duplicates.
> - `05020500` then lists it: data = count byte, then the 64-byte userID.
> - `050306` with those ids → `05 02 07 00`, and the scale then shows body composition on its own screen;
>   as a guest it shows weight only. So **the scale computes the results itself** from the stored profile.
> - Run through `tools/bodycomp_ref.py` with product 1 and trim 1.0, the reading gives body fat 34.7 % and
>   BMI 32.8. The owner recalls the screen's body fat and BMI as about that — a recollection of a screen that
>   flips quickly, not a recorded comparison, so product and trim are plausible rather than settled.
> - The link dropped once two seconds after a successful select, before anyone stepped on; a retry worked.
>   Cause unknown.
> - **Our unit is product 5 (`CF577_2`), trim 1.0 — settled.** The owner read the screen after the third
>   weigh-in (computed by the scale with age 42): water 49.2 %, fat 32.8 %, BMI 32.8, trunk fat 16.5 kg,
>   trunk muscle 29.1 kg, arm fat 1.9 / 1.7, leg fat 4.5 / 4.2, arm muscle 3.2 / 3.4, leg muscle
>   9.8 / 10.5 (left / right). `bodycomp_ref.py --product 5` reproduces every one of those from the ten
>   impedances, bar left-leg muscle (9.9 computed, 9.8 recalled). Product 1 gives 34.7 % fat and is wrong
>   for this unit; the tool's default is now 5. The screen also shows a "physical age" (50) that is not in
>   the oracle's output.
> - That reading also fixes part of the slot map: **buffer C `[0..4]` is fat kg and `[10..14]` muscle kg**,
>   each in the order right arm, left arm, trunk, right leg, left leg, in 0.1 kg. `cf577-fields.json` has
>   several of those ten under the wrong names (it reports "right arm fat 360").
> - **Stored history works as §3.2 describes** (`scale-drive.py history`, log `…084815Z`). Two weigh-ins
>   taken with nothing connected, user picked on the scale, came back as one transfer: 64-byte memberID then
>   two 48-byte records (time, weight in 0.01 kg, heart rate, kind `00`, ten encoded impedances in 20/100
>   pairs). Timestamps are right, so the clock we set held. Readings taken *while connected* are not stored.
>   **The download is destructive:** after our `02020A00` the same request returns nothing, so a client
>   must persist the records before acknowledging. With a large link MTU the scale sends the whole buffer
>   in a single 162-byte notification, not 20-byte chunks.
> - Those two records, 68 s apart, have different weights (98.40 and 97.45 kg) but ten identical
>   impedances — the reuse noted below, again, and it applies to impedance independently of weight.
> - **Works through an ESPHome Bluetooth proxy** (`scale-drive.py --proxy <host>`, key in `$ESPHOME_KEY`;
>   needs `bleak-esphome`). Auth and every read-only query ran through an ESPHome Bluetooth proxy with the scale
>   in another room (−66 dBm at the proxy), with no Home Assistant in the path. The proxied link negotiates
>   a large MTU, so data goes in 244-byte chunks rather than 20. Weigh-in and history over the proxy are not
>   yet tried.
> - **Delete works, and its reply is uninformative** (`tools/ha-client-check.py --delete-test`):
>   `0503038000` + userID + 64 × `FF` + `050104` removed a throwaway user, and the same exchange for an id
>   the scale never had also answered `00`, where the SDK expects `02`.
> - **The algorithm is ported** (`custom_components/tare/bodycomp.py` in the separate `ha-tare` repository, the Home Assistant
>   integration): byte-identical
>   to the emulated library over 60,069 cases, products 1, 4, 5, 6, 7. The oracle itself had a bug, now
>   fixed: `abs()` was stubbed as the identity, which broke the four left/right balance levels. The slot map
>   was re-derived from the JNI wrapper (buffers B and C mix bytes and u16; `cf577-fields.json` read them
>   as all-u16 and is wrong). **Body age disagrees with the screen**: the library gives 34 for the case
>   where the scale showed 50 (age 42); the scale's firmware evidently computes it differently.
> - **Name bitmap** (`scale-drive.py --name` / `--name-image`): row by row, most significant bit first,
>   1 = ink, zero-padded to 800 bytes; sent at 104×32 (the SDK default); a four-letter name showed clean on the screen, so that is the right canvas.
> - **Repeat weigh-ins return identical numbers.** The third weigh-in (log `…083355Z`), five minutes after
>   the second and for the same stored user, reported the same weight to 0.01 kg and all ten impedances
>   identical to 0.1 Ω, though the encoded words differ. The guest reading minutes earlier differed by up to
>   12 Ω. Looks like the scale reuses a user's recent result when the new one is close; unverified.

1. **Lefu "Torre", service `FFF0`** (`FFF1` settings, `FFF2` commands and data, `FFF3` measurement stream;
   all in §3.2). This is the most likely match:
   the app's update path is `PPBlutoothPeripheralTorreInstance` and the model is a WiFi+TFT Torre-type scale. A
   Lefu Torre module in a coffee scale needed no pairing or authentication.
2. **Fitdays/Lefu 8-electrode, service `FFB0`** (`FFB1` write, `FFB2` notify live weight, `FFB3` indicate
   ACK/result). Fully documented by dandwhelan/fitdays-lefu-scale:
   - Frames are `SEQ, LEN(u16 BE), PART, TYPE, payload, CHECKSUM`. The checksum is a 5-bit sum of type and
     payload, with bit 5 set except on type `A2`.
   - Live weight (`A2`) streams with no handshake.
   - **Impedance is only measured when the app sends a recognised user profile while someone is standing on
     the scale.** That profile is the trigger:
     `B0 30 → C0 → C1 → C0 → B6(token) → C0 → C1 → C0 → B0 31 → B0 39`, about 150 ms apart.
   - Profiles carry a timestamp, so replayed bytes return the stale previous result.
3. **Standard Bluetooth SIG** Weight Scale `181D` / Body Composition `181B`. Unlikely, but the easy case.

For the CF577 the evidence favours **Torre**, and its whole protocol is already extracted, commands and
result frames both: see §3.2. So step one when the scale arrives is to **identify which service it
advertises** (`scale-probe.py gatt`), then try the matching known protocol, and only fall back to §3.1's
from-scratch decoding if neither fits.

**What we expect it to send** (from the algorithm, §5, and the Torre parser, §3.2): weight, plus **10 encoded
impedances**, as 20/100 kHz pairs for right arm, left arm, trunk, right leg, left leg. The model string and
firmware revision come from the Device Information service (`0x180A`).

### 3.2 Torre protocol reference, from the SDK

Audited 2026-11-25 against the decompiled app: `defpackage/mp9.java` (the Torre peripheral: every command it
sends), `m97.java` (the parser for everything the scale sends back), `rq9.java` (payload builders and state
bits), `np9.java` (thin wrapper), `yra.java` (characteristic binding), `ByteUtil` / `DateUtil` / `UnitUtil`.
`tq6.java` is the app-facing wrapper with readable names. **Every command literal in `mp9` is listed below.**

Not from a capture: all of it still has to be confirmed on the real device. What remains unknown is listed
under "Still open" at the end of §3.3; the order the app runs these exchanges in is in §3.3 too.

#### Characteristics

Bound in `yra.b()` by UUID prefix, so this is certain rather than inferred:

| Characteristic | Field in `mp9` | App writes | Scale sends |
|---|---|---|---|
| `FFF1` | `this.f` | settings and one-shot commands (`p1`, `q1`), write with response | replies to those (`m97.W`). Also **read once** at connect: an ASCII "calculate version" string |
| `FFF2` | `this.g` | the multi-step command set (`s1`, `t1`) **and** bulk data chunks (`u1`), write with response; DFU blocks without response | replies, bulk data, auth packets, DFU acks (`m97.X`) |
| `FFF3` | `this.h` | nothing | **the measurement stream**: live weight, state, impedances (`m97.Y`). Subscribed as notify if the property has `0x10`, otherwise indicate |

If `FFF2` is missing the SDK reports service discovery as failed. `FFF4` is only looked for by the sibling
peripheral classes, not Torre. Also used: Battery `180F`/`2A19` (one byte, percent, valid 1-100) and Device
Information `180A`: `2A24` model, `2A25` serial, `2A26` firmware, `2A27` hardware, `2A28` software. The
firmware revision reads as `mcu.ble.wifi.res`, which is how the DFU code decides which images to skip.

#### Frame format

Everything is assembled as an ASCII-hex string and converted to bytes at the end. There is **no checksum**
on commands or data (only the auth packets carry one).

- **Command, app to scale:** `<cmd> <len> <payload>`, where `len` is the payload length in bytes. `050301
  8700` is command `05`, three payload bytes: sub-command `01` and a 16-bit little-endian length. `2400` is
  command `24` with no payload. (The earlier reading of the second byte as a "phase" was wrong; it just
  happened to be 1, 2 or 3.)
- **Reply, scale to app:** same shape. Byte 0 echoes the command, byte 2 is the sub-command, byte 3 is
  usually a result code with `00` = success. Six `FFF1` replies have no sub-command and put the result
  in byte 2: `04`, `09`, `10`, `16`, `24`, `39`. The same command byte can mean different things on
  `FFF1` and `FFF2` (`02` is the MTU on one and history on the other), so a reply is only readable
  together with the characteristic it came in on.
- **Bulk data, either direction, on `FFF2`:** `00 <seq> <data>`, with `mtu − 2` data bytes per chunk and
  `seq` counting from 0 (`ByteUtil.subAccordToMTU`). The app strips the first two bytes of each incoming
  `00` frame and appends the rest to a buffer; what the buffer means depends on which request is in flight.
- **Lengths announced before data are byte counts**, 16-bit little-endian. `8000` is 128, the size of
  userID + memberID, which is what follows it. (The earlier "bytes or hex characters?" question came from
  misreading that as one 64-byte field.)
- Other encodings: 16- and 32-bit integers are little-endian; text is ASCII, zero-padded; ids are 64 bytes
  (`rq9.c`). An absent id is 64 × `00` in most paths, 64 × `FF` for memberID in delete and fingerprint
  paths. The default MTU request is 244 (`rq9.b`), falling back to 20.

#### Connect sequence

1. Subscribe `FFF1`, read `FFF1` once, subscribe `FFF2` and `FFF3`.
2. **If the device needs auth** (see below), run it now on `FFF2`.
3. Request MTU 244.
4. Write `0200` to `FFF1`. The reply `02 02 <u16 LE>` is the MTU the scale wants used for chunking.
   Until it arrives the app chunks at 20, and it treats a reply of 0 as 20.
5. Connected. A keep-alive `1000` goes to `FFF1` on a timer, skipped during DFU and within 3 s of any
   `FFF2` traffic. Reply `10 xx 00`.

**Auth.** `needAuth` is **bit 5 (`0x20`) of the last byte of the advertisement data**
(`u12.c`, "DeviceFilterHelper Torre"; which advertisement field that byte array is was not traced, most
likely the manufacturer data), so `scale-probe.py scan` can tell us before we connect. The same
byte carries `httpType` in bit 6 (`0x40`) and an "ADN" flag in bit 7. If set:

- Key = MD5 of the MAC (uppercase, no colons), as 32 hex characters, used as a 16-byte AES key.
  AES-128-CBC, PKCS7, IV = ASCII `2222222222222222`. Ciphertext is Base64 (no wrap) and the Base64 text is
  what goes on the wire.
- Packets: `<type> <count> <index> <total bytes> <up to 15 bytes> <xor of all preceding bytes>`.
- App sends `C0`: encrypt(first 15 characters of a random UUID). Scale answers `C1`: encrypt(device UUID).
  App sends `C2`: encrypt(`<random>_<device UUID>`). Scale answers `C3`; success contains `C301000100`.
- `C5` is a token variant that the app's code path never completes (its auth code is null).

Nothing here needs a server or a per-account secret, so our own client can do it.

#### Measurement stream on `FFF3`

This is the result format. It is in the SDK after all: `m97.Y` did not decompile in the first pass (jadx
gave up on a string switch) and was recovered with `--show-bad-code` and `-m fallback`.

| Byte 0 | Meaning |
|---|---|
| `01`, `11` | weight and state frame |
| `19` | weight and state frame, plus SpO2 in byte 15 |
| `0D` | weight and state frame, plus light level in byte 15 (other models) |
| `02` | **impedance frame** |
| `16` | impedance error, code in byte 4 |
| `05` | scale has new stored history to fetch |
| `06` | a user is being selected on the scale |
| `03`, `04` | unused (`04` logs "G-sensor triggered") |

**Weight and state frame:**

| Byte | Field |
|---|---|
| 1 | length |
| 2 | state A (below) |
| 3 | state B (below) |
| 4-5 | weight, u16 LE, in 0.01 kg: the parser stores it raw and the model's getter (`com.lefu.ppbase.a.k()`) divides by 100. Not taken from an overweight frame |
| 6 | unit shown on the scale: 0 kg, 1 lb, 2 jin, 3 st, 4 st:lb |
| 7 | heart rate, valid when state A says "heart rate success" |
| 10-11 | plain impedance, u16 LE ÷ 10, direct-current 4-electrode models only, and not read from the completing frame |
| 15-16 | foot length, u16 LE, models that measure it |

State A: bit 0 zero captured; bit 1 calibration mode; bits 2-3 weight: `00` live, `01` **stable**, `10`
overweight, `11` stepped off; bits 4-5 impedance: `00` not measured, `01` measuring, `10` success, `11`
failed; bits 6-7 heart rate: `00` none, `01` measuring, `10` success, `11` failed.

State B: bits 0-1 ECG; bits 2-3 foot length (`01` preparing, `10` measuring, `11` done), bit 4 foot length
failed; bit 6 scale is powering off; **bit 7 measurement complete**. That last bit is the app's cue to hand
the accumulated weight and impedances to the algorithm, after which it clears them. The scale repeats
that frame: the app ignores any further one within 2 s of the last (`m97.L`; jadx prints that comparison
inverted, the raw instructions are `<= 2000` → "duplicate").

**Impedance frame (`02`):** byte 3 is the kind: `01` 4-electrode (one u32 at byte 4), `02` 4-electrode
dual frequency (two u32), anything else 8-electrode. For 8-electrode, byte 2 is a bitmask of what this
frame carries, and the values are u32 LE from byte 4 in the Lefu nibble encoding of §5.1 (the SDK's log
calls them "ciphertext impedance"):

| Byte 2 bit | Bytes 4-7 | Bytes 8-11 | Bytes 12-15 | Bytes 16-19 |
|---|---|---|---|---|
| `0x01` (with `0x02`) | 20 kHz right arm | 100 kHz right arm | 20 kHz left arm | 100 kHz left arm |
| `0x04` (with `0x08`) | 20 kHz trunk | 100 kHz trunk | 20 kHz right leg | 100 kHz right leg |
| `0x10` | 20 kHz left leg | 100 kHz left leg | | |

So the ten values arrive as **three 20-byte frames**. Bits `0x01` and `0x04` select the first pair of slots,
`0x02` and `0x08` the second.

**Impedance error (`16`), byte 4:** `80` or `20` right arm, `40` or `10` left arm, `08` or `02` right leg,
`04` or `01` left leg, anything else "other". Poor grip or foot contact, in practice.

#### Commands on `FFF1`

| Command | Function | Reply |
|---|---|---|
| `0200` | get the scale's MTU | `02 02 <u16 LE>` |
| `0406 <t> <tz> <f>` | **sync time.** `t` = unix seconds u32 LE (UTC, plus any sub-hour part of the zone offset); `tz` = whole hours, bit 7 set if negative; `f` = the clock format, from the device's `timeType` setting: type 0 sends `01`, anything else `00` (the app logs it as "syncTime24"; which value is 24-hour is not stated) | `04 xx 00` = ok |
| `050201 <u>` / `05020200` | set / get display unit (0 kg, 1 lb, 2 jin, 3 st, 4 st:lb) | `05 xx 01 <result>` / `05 xx 02 <unit>` |
| `2400` | **start measurement** (`startMeasure`; skipped for one named model) | `24 xx <result>` |
| `2800` | stop measurement | |
| `070201 <s>` / `07020200` | impedance (body-fat) measurement switch: set / get | `07 xx <kind> <value>` |
| `2C0201 <s>` | impedance switch, second form (`controlImpendance2`) | `2C xx <kind> <value>` |
| `060201 <s>` / `06020200` | heart-rate measurement switch: set / get | `06 xx <kind> <value>` |
| `0102 <t> <m>` | switch mode: `t` = `01` or `02`, `m` = `00` or `01` | |
| `2E0501 <m> <s> <w>` | baby mode: mode, step, weight u16 LE ×100 | `2E xx <kind> <value>` |
| `1C0201 <s>` / `1C020200` | set / get device bind status. Get replies `1C xx 02 <state>`, `01` = bound. Set replies `1C xx 01 00` on success. **The app reads this first on every connect** and treats "not bound" as "the scale was factory reset" | `1C xx <kind> <value>` |
| `1000` | keep-alive | `10 xx 00` |
| `2700` | get WiFi MAC | `27 xx <6 bytes>` |
| `0E0100` | get WiFi configuration state (one integer; the app asks at the end of its connect sequence, on WiFi models) | `0E xx xx <value>` |
| `4B0201 <s>` / `4B020200` | privacy ("no-number") mode: set / get | `4B xx 01 <result>` / `4B xx 02 <state>` |
| `420201 <n>` / `42020200` / `42020300` | language: set / get current / get supported (bitmask, 16 bits) | `42 xx <kind> …` |
| `310201 <s>` / `31020200` | demo mode: set / get | `31 xx <kind> <value>` |
| `580201 <n>` / `58020200` | single-indicator display: set / get | `58 xx <value>` |
| `590201 <n>` / `59020200` | gravity acceleration: set / get | `59 xx <kind> <value>` |
| `390B <a> <b> <rgb> <rgb> <rgb>` | RGB display: two flags, then default, gain and loss colours | `39 xx <result>` |
| `030201 <n>` / `03020200` | screen brightness: set / get (`setLight`) | `03 xx <kind> <value>` |
| `510201 <s>` / `51020200` | a boolean device setting, unnamed | `51 xx <kind> <value>` |
| `0900` | **factory reset** (`resetDevice`). Don't send it casually | `09 xx <result>` |
| `160100` | **delete all users on the scale** (used when binding a scale the server knows no accounts for) | `16 xx 00` = ok |
| `160101` | delete all users, on models with "unlimited users"; followed by a sync of the current user | `16 xx 00` = ok |
| `160102` … `160104` | same family, not called by the app | `16 xx <result>` |
| `0B00`, `0F0100`, `0F0101` | **start an OTA: local, user, test.** These make the scale update itself. **Never send them** while §8's "don't update" holds | `0B xx <r>`, `0F xx <r>` |

#### Commands on `FFF2`

Multi-step exchanges. "Data" means `00 <seq>` chunks on `FFF2`.

**Store or update a user** (`syncUserInfo`), once at setup and whenever the profile changes:

1. `050301` + len → reply `05 xx 01 00`.
2. Data: the user record (below).
3. `050102` → reply `05 xx 02 <r>`: `00` ok, `01` failed, `02` a user is being selected on the scale,
   `03` name bitmap needs syncing, `04` **scale's user storage is full**, `FF` length mismatch.

A short form, `0503018700` with the 135-byte record of `rq9.l` (ids, age, sex, height, athlete, weight), is
used for one named model and by `syncUserInfo` variant `f3`.

**Select the user for this measurement** (`currentUserInfo`):

1. `0503068000` → reply `05 xx 06 00`.
2. Data: userID (64) + memberID (64). **128 bytes, not just the user ID.**
3. `050107` → reply `05 xx 07 <r>`: `00` ok, `01` parameter error, anything else user not found.

**Other user commands:** `05020500` list stored users: data = one count byte then 64-byte ids, then
`05 xx 05`, which the app acknowledges with `05020501`. Delete: `0503038000` → `05 xx 03 00` → data
(userID + memberID, memberID all `FF` to delete every member; an empty userID is sent as `DE` then 63 × `00`) → `050104` → `05 xx 04 <r>` (`00` ok, `02` not
found). Seven-day weights on their own: `0A0301AF00` → `0A xx 01 00` → 175-byte record (ids, target, ideal,
`00`, 7 weights, 7 timestamps) → `0A0102` → `0A xx 02 <r>`.

**User record** (`rq9.m`), in order:

| Field | Bytes | Encoding |
|---|---|---|
| userID | 64 | ASCII, zero-padded |
| memberID | 64 | ASCII, zero-padded |
| age | 1 | years |
| sex | 1 | **1 = male, 0 = female** (`UserUtil.getEnumSex`) |
| height | 2 | LE, cm |
| athlete mode | 1 | `00` / `01`. Inert for our model's calculation, see below |
| weight | 2 | LE, `(kg + 0.005) × 100` |
| avatar index | 1 | `deviceHeaderIndex` |
| target weight | 2 | LE, × 100 |
| ideal weight | 2 | LE, × 100 |
| history count | 1 | 0-7 |
| 7 × weight | 14 | each LE u16 × 100, zero-padded |
| 7 × timestamp | 28 | each LE u32 unix seconds, zero-padded |
| **name, as a bitmap** | 800 | 1-bit image, 104×32 by default; size and length are per-device (`typeLen`). All zeros if no name |
| birthday | 0 or 4 | LE u16 year, month, day; only on devices whose config asks for it, and then `00000000` when the user has none |

983 bytes, or 987 with a birthday. `ImageUtil.bitmapToBinary(userName, width, height, fontSize, font)`
renders the name: the scale has a TFT but no font for arbitrary names. We can send any bitmap, or a blank
one. `dk3.u` / `dk3.v` build shorter records for sibling device families and are not used by Torre.

**History stored on the scale** (readings taken with no phone connected; `FFF3` frame `05` announces them):

1. `0203074000` → reply `02 xx 07 00`.
2. Data: userID, 64 bytes. For readings not matched to a user ("tourist"), the id is 64 ASCII `0`
   characters.
3. `020108` → reply `02 xx 08 <r>`: `00` ok, `01` failed, `02` user not found.
4. `020109`, once → data, then `02 xx 0A <r>`. `00` = more to come for this user: the app sends nothing
   and the scale follows with the next batch (data, then another `02 xx 0A`). Anything else = finished,
   and only then does the app send `02020A00`. If no data preceded the `0A`, the app treats it as
   finished whatever `<r>` is. Within a batch the app drops any data chunk whose `seq` it has already
   seen (`m97.h`), which it does for no other transfer.

Each buffer is a 64-byte memberID followed by 48-byte records (50 with foot length):

| Bytes | Field |
|---|---|
| 0-3 | time, u32 LE unix seconds. Records before 2023-02-02 are discarded |
| 4-5 | weight, u16 LE |
| 6 | heart rate (`00` or `FF` = none) |
| 7 | impedance kind: `00` 8-electrode, `01` 4-electrode, `02` 4-electrode dual frequency |
| 8-47 | ten u32 LE encoded impedances, as **20/100 kHz pairs**: right arm, left arm, trunk, right leg, left leg |

Note the order differs from the algorithm's input struct (§5.2), which wants all five at 20 kHz and then
all five at 100 kHz. An older flow uses `0203018000` → ids → `020102` → `020103` → data → `02 xx 04` →
`020104`, and `020105` fetches everything, ending with `02 xx 06`.

**WiFi provisioning** (route 3, §7). The order is fixed by the reply handler, and it is domain first:

1. `030101` → reply `03 xx 01 00`.
2. For each of **domain, then SSID, then password**: announce with `03040202` / `03040200` / `03040201`
   + len → reply `03 xx 02 00` → data: the text as ASCII plus a `00` terminator → `030103` → reply
   `03 xx 03 <which> 00`, where `which` is `02`, `00`, `01` respectively.
3. `030104`, "device registers with the server" → reply `03 xx 04 <r> <code>`: `00` **registered**, `01`
   timeout, `02` could not join the router, `03` HTTP error, `04` HTTPS error, `05` server refused, `06` a
   config step was missed.
4. `030105` leaves config mode; the scale also sends `03 xx 05` when it exits by itself.

Step 3's result codes are worth having: they say whether the scale reached our host, and whether it tried
HTTP or HTTPS. Related: `040101` lists visible networks (data, then `04 xx 02`, acknowledged with `040102`;
entries are `00`-terminated, byte 0 signal, SSID from byte 18); `0303060001` reads back the configured SSID
(data, then `03 xx 06 01`, acknowledged with `0303060100`); `03020601` is defined but unlabelled.

**Device log:** `010101` → reply `01 xx 01 <total length u32 LE> <4 bytes>` → app echoes those 8 bytes in
`010902…` → data (ASCII text) → `01 xx 03` → `010103`. Possibly useful to us: it is the scale's own log.

**Firmware update over BLE** (documented so we recognise it in a capture, and for §8):

1. `0B020100` → reply `0B xx 01 01 xx <max block size u16 LE>`.
2. `0B0102` → reply `0B xx 02 01 <state> <file type> <version, 3 ASCII> <resume offset u32 LE>`.
3. Per file, in the order MCU (`1`), BLE (`0`), WiFi (`2`), resources (`3`), skipping any whose version
   matches: `0B <len> 03 <max block, 3 bytes LE> <state> <file type> <file length u32 LE> <version ASCII>
   <file count> <total length u32 LE>`, then blocks as data **without response**, each block acknowledged.
4. `0B0105` when a file's blocks are all sent; `0B0106` ends the whole update.

Acks are `FFF2` frames whose first byte has bits `0x0B` set: byte 3 `01` = ok (`0A` = busy flashing), byte
2 `03` start accepted, `04` block received, `05` next file, `06` done.

**Fingerprints** (other models): `1203018000` → ids → `120102` deletes; `1203038000` → ids → `120104`
enrols; `12020500` lists (65 bytes per user: id + enrolled flag). Frame `13` on `FFF2` carries live ECG
samples on models that have it.

### 3.3 What this means for our app

#### The order the vendor app runs things in

Traced through the app layer: `DeviceTorreDetailActivity` and `manager/d.java` (every normal connect),
`DeviceBindingConnectActivity` and `bind/c.java` (first-time setup), `j52.java` (guest mode). Each step
waits for the previous one's reply or write callback, so this is a strict sequence, not a burst. The app
also talks to Lefu's server between some steps to decide what to sync; that only chooses a branch, and our
app can pick the branch itself.

**Every connect**, after the BLE-level sequence of §3.2 ends with the MTU callback:

1. Start the keep-alive timer (`1000`) and read the battery level.
2. `1C020200`, get bind state. Not bound: the app assumes a factory reset, unbinds the device and stops.
3. `0406…`, sync time.
4. `050201 <u>`, set the display unit.
5. `05020500`, list the users stored on the scale, and reconcile: delete ids that should not be there
   (`050303`), and store any that are missing or changed (`050301`, one user at a time). The app skips the
   resend when an MD5 of its user list matches what it last sent to this MAC, so normally nothing is written
   here. On "unlimited user" models this step is `160101` then `050301` for the current user instead.
6. `050306`, select the current user. Success or failure, the app carries on.
7. `020307…`, pull the selected user's stored history, then the same again for unmatched ("tourist")
   readings.
8. `0E0100`, get WiFi state (WiFi models). The app now shows the scale as connected.

**When the user opens the measure screen:**

1. `2400`, start measurement.
2. `050306`, select the current user again.
3. `07020200`, read the impedance switch (so the app knows whether to expect body composition).
4. Results stream on `FFF3`: wait for "stable", then "impedance success", then three `02` frames, then a
   frame with **state B bit 7**. Decode the ten impedances (§5.1) and store them with the weight.
5. `2800`, stop measurement, when the screen closes.

If the app is opened straight into measuring, the two measure-screen writes (`2400`, `050306`) come
immediately after step 2 of the connect list, before the time sync, and the rest follows as normal.

So **the app always sends `2400`, and always re-selects the user after it.** That is what to copy. Whether
the scale would measure a selected user without `2400`, as it does for stored readings taken with no phone,
is a question only the device answers, and not one we need answered to build the client.

**First-time setup (binding):**

1. Keep-alive, then `1C020200`.
2. Clear out users: `160100` (delete all) when the scale is new to the account, otherwise `05020500` and a
   `050303` for each stale id. Then `050303` for our own account and `050301` for each of our users.
3. Read Device Information (`180A`), register the device with Lefu's server.
4. `1C020101`, set bound → reply `1C xx 01 00`.
5. `0406…`, sync time. Done.

For our app that reduces to: store our user, set bound, sync time. Setting the bind flag matters only if the
scale behaves differently unbound, which is unknown; it costs one write, so do it.

**Guest mode** is the shortest path and a useful minimal test: keep-alive, `2400`, `050306`, set unit, sync
time.

Unmatched readings stay recoverable through the history commands, which also means **the app does not have
to be connected when someone weighs in**: connect later and pull the stored records, impedances included.

#### Athlete mode does nothing on this model

Worth knowing before we build a UI around it. The flag is in the user record and is sent to the scale, but:

- The **4-electrode** algorithms (`BhTwoLegs140/240`, `BhTwoArms140`) take a `bhPeopleType` input set to
  `ATHLETE` or `NORMAL` — a genuine coefficient swap, because a general-population regression overestimates
  body fat for people carrying more muscle.
- **`BhBody270`, the 8-electrode algorithm this scale uses, has no such field.** Its only flags are male,
  `isHome` and `enhancedRepeat`. Athlete mode is not an input anywhere in the calculation.
- `mp9` forces `isAthleteMode = false` for certain calculation types before sending the user.
- The app keeps it as metadata on the stored reading (`bodyFat.setUserModel(1)`), and the scale may use it
  for its own screen, but the computed numbers are unaffected.

So athlete handling for the CF577 would have to be our own adjustment on top of the raw impedances — another
reason to store those and treat derived values as recomputable (§6 has athlete-variant equations).

#### Still open

- **Whether the CF577 really is a Torre device.** Everything above describes `mp9`. Sibling classes for
  other families (Borre, Dorre, Forre, Korre, Morre) subclass it and override parts. `scale-probe.py gatt`
  settles it: `FFF0` with `FFF1`, `FFF2` and `FFF3`.
- Whether the scale measures without `2400`, and whether it behaves differently when not bound. Neither
  blocks the client; the app's order above works either way.
- Which `0406` flag value means 24-hour. (The `FFF3` weight unit is settled: 0.01 kg, §3.2.)
- Whether our unit sets `needAuth`. Read it off the advertisement.
- The unnamed `FFF1` setting `51`, and `160102`-`160104`. None is needed for measuring.

`find_fields.py` (§3.1) is now a cross-check for the frame layouts above, not a search.

### 3.1 Decoding plan — how we get from captured bytes to numbers

The goal is to read the scale with no third party in the path: our own trigger, our own decode, our own
server. We don't need to guess blindly, because a measurement hands us ground truth.

**Capture with ground truth.** For every capture session write down, at the time:

- the **weight the scale displays**, to 0.05 kg;
- the **profile** given to the app (sex, height, age) — these go into the trigger frame;
- anything the scale shows on its own screen (fat %, muscle, segment values), which tells us whether it
  sends finished results as well as raw impedances;
- the order of events, so frames can be matched to "stepped on", "settled", "grips held", "result shown".

**Pipeline.**

```sh
adb bugreport bug.zip && unzip -j bug.zip 'FS/data/misc/bluetooth/logs/btsnoop_hci.log'

python3 -I tools/btsnoop.py btsnoop_hci.log --handles              # which handles carry traffic
python3 -I tools/btsnoop.py btsnoop_hci.log --only notify,indicate,write_cmd,write_req --jsonl frames.jsonl
python3 -I tools/find_fields.py --jsonl frames.jsonl --weight 95.0 --impedances --checksum
```

**What to establish, in order:**

1. **Which handles do what.** `--handles` shows traffic per handle and direction. Expect three: commands
   written by the phone, a stream of live weight, and a result channel. Map them to UUIDs with
   `scale-probe.py gatt` (§2.1), which is how we tell the `FFF0` and `FFB0` dialects apart (§3).
2. **Find the weight.** `--weight` searches every offset, width (1-4 bytes), byte order and scale factor
   (kg, 0.1 kg, 10 g, grams). Live-weight frames repeat with small changes as you shift about, which makes
   them easy to pick out.
3. **Find the impedances.** `--impedances` looks for runs of plausible values, both as plain integers and
   through Lefu's nibble encoding (§5.1). Candidates are scored on shape, not just length: a genuine set of
   ten has trunk-range values at exactly positions 3 and 8 and limbs elsewhere, and the second block (100
   kHz) should read lower than the first (20 kHz). A run flagged `***` matches that layout, and a hit on the
   Lefu encoding alone is strong evidence of a Lefu-family protocol.
4. **Work out the framing.** With several frames of one type, `--checksum` tests sum, xor and Lefu's 5-bit
   variant against the trailing byte. Length and type fields usually fall out by lining up frames of
   different sizes side by side.
5. **Find the trigger.** The phone's writes immediately before the scale starts reporting impedances are the
   trigger sequence. For the Fitdays dialect that's a user profile plus a short command run (§3); expect
   something similar here. The profile is the part we must be able to synthesise, because impedance is only
   measured for a recognised profile.
6. **Confirm by varying one thing.** Re-capture with a different height, then sex, then age. The byte that
   moves is that field. This is what turns a plausible reading into a certain one.
7. **Check the numbers end to end.** Feed the decoded impedances to `tools/bodycomp_ref.py` (§5.4) and
   compare its output with what the app and the scale's screen showed for that same measurement. If they
   agree, the decode is right, the field map is confirmed, and the 13 ambiguous names (§5.4) can be settled.

**Then we're independent.** Replay the trigger from our own code (desktop `bleak` first, since it's quicker
to iterate than an app), read the result frames, decode, and store raw weight and impedances. From that point
the vendor app is only a cross-check, and the WiFi route (§7) removes the phone as well.

## 4. The app (Unique Health 4.2.4)

- **Built with:** Flutter for the UI (`libapp.so`). Lefu's SDK and data layer are Java/Kotlin (`com.lefu.*`,
  `com.peng.ppscale`) and read cleanly in jadx. There are leftover developer LAN addresses (`192.168.8.x`) in
  the strings.
- **Servers:** the live API base is **`https://uniquehealth.lefuenergy.com/unique-app/`**, picked at runtime
  by `common/whichServer`. The strings also contain `unique.lefuenergy.com`, regional `uhus.` / `uhde.`, and
  web views on `uh-web.`.
- **Auth:** session headers only, with no request signing. `Access-Token` and `accountId` come from login, sent
  with `App-Type`, `App-Version`, `Timestamp`, `Local`, `Timezone` and `tlogTraceId`
  (`com.lefu.network.utils.NetworkCommonUtils`).
- **The app logs all HTTP traffic to logcat**, tag `UHLog`: method, URL and every request/response header, but
  not bodies. That gives us endpoints and our own session token without intercepting TLS. Watch it with
  `adb logcat -s UHLog:I`.
- **Secrets:** `holtekSecret/queryByAppType` (at login) returns `secret4` / `secret8`, each with an expiry
  timestamp. These are **licence keys for the phone-side 4- and 8-electrode algorithms**, not BLE encryption.
  `BodyFatHelper` puts the right one into the algorithm's `secret` field. We don't need them (§5).

### 4.1 Firmware-update API (`com.lefu.mvpbase.api.DeviceApi`)

| Endpoint (POST, JSON) | Returns |
|---|---|
| `app/xinmiaoProductHardwareVersion/judgeVersion` | `DeviceOTAVo {isUpgrade, version, updateTipsList}` |
| `app/xinmiaoProductHardwareVersion/judgeDfu` | `DeviceDFUVo {isUpgrade, productType, version, updateTime, updateTips, zipFilePath}` |
| `app/xinmiaoProductHardwareVersion/bk3432/judgeDfu` | same as `judgeDfu`, for BK3432-based products |

- Request body `DFUOrOTAVo`: `{"type", "versions", "deviceMac", "firmwareRevision"}`.
  - **`type`** = the device's model number, else its BLE device name. For some protocol types it's
    `<deviceName>_<DeviceConfigVo.sign>` (logic in `defpackage/hh6`).
  - **`versions`** = firmware revision, or software revision for some protocol types.
  - **`deviceMac`** = the scale's MAC. **`firmwareRevision`** is left null.
**Done (2026-11-25): we have the firmware.** `judgeVersion` is the endpoint that works for this model, and
it hands back direct download URLs per component rather than a zip. No scale needed: an empty `deviceMac` is
accepted, and a low `versions` makes it report an upgrade.

```sh
# with the app's own session headers (see below)
POST app/xinmiaoProductHardwareVersion/judgeVersion
{"type":"CF577","versions":"1.0.0.0","deviceMac":"","firmwareRevision":""}
```

It answers `isUpgrade: true`, `version: "126.149.008.417"` and a `component` array of four entries, each with
`productComponent` (`MCU`/`BLE`/`WIFI`/`RES`), `url`, `version`, `size` and `crc`. **That combined version
string is `mcu.ble.wifi.res`**, which confirms how §3.2 reads the firmware revision off the scale.

The images are listed in §8 and saved outside the repo at `~/snap/ghidra/common/rhd/cf577-fw/` (with
`SHA256SUMS`). What they told us is in §7 (the WiFi upload protocol) and §8 (the chips).

`judgeDfu` answers `isUpgrade: false` with a null `zipFilePath` for `CF577`; the zip path belongs to other
product families. Older builds can be collected by asking `judgeVersion` with higher `versions` values, which
has not been tried yet.

**Replaying the session.** The app logs every request's headers to logcat (tag `UHLog`), so no TLS
interception is needed: launch the app, `adb logcat -d -s UHLog:I`, and reuse the newest `Access-Token`,
`accountId`, `App-Type`, `App-Version`, `User-Agent`, `Accept-Language`, `Local` and `Timezone` with a fresh
`Timestamp`. Tokens expire and the app silently refreshes them (`RefreshTokenInterceptor`, via
`app/user/refreshToken` with the `refreshToken` header), so a token logged by an earlier run will 401 — grab
a fresh one. `common/getDeviceSettingByVersionPage?pageNum=1&pageSize=200&updateTimestamp=0` returns the
whole device catalogue the same way; the CF577 entries are in §1.
- Update package model (`com.peng.ppscale.business.torre.vo.DfuFileVo`) has four parts: **`BleBean`**,
  **`McuBean`**, **`ResBean`** (screen resources) and **`WifiBean`**. These are separate images for the BLE
  chip, main MCU, display assets and WiFi chip. They're pushed over BLE by `PPBlutoothPeripheralTorreInstance
  startDFU`. The in-app update screen is `com.lefu.device.ui.ota.DeviceUploadActivity`.

## 5. Body-composition algorithm (BestHealth `libbh2BodyComposition.so`)

**It runs on the phone. No server endpoint takes raw impedances;** the app only uploads finished results
(`app/bodyData/...`).

- Vendor: BestHealth (`com.besthealth.*`), one native library per scale type: `BhBody270` (bh2, bh5) for
  8-electrode scales, `BhTwoLegs140/240` for 4-electrode feet, `BhTwoArms140` for handheld. Ours is **bh2**
  (`bh5` has the same layout).
- Java wrapper: set the input fields, call native `getBodyComposition()`, read about 100 output fields back.
- **Licence gate is only in the JNI wrapper.** `checkAuthorization(secret, <app identity>, …)` must return 0
  before the wrapper fills a plain struct and calls the core `Bh2GetBodyComposition270` (6.8 KB, no licence
  logic). Version string `@Best Health_V<ver>_20250902`. **So we can run or port the core without any secret.**

### 5.1 Impedance encoding (`Bh22DecodeImpedance`, no key)

For the 32-bit encoded value with nibbles `n7..n0`:
```c
a = (n3 << 4) | n1;
b = n5;
c = (n6 << 12) | (n4 << 8) | (n2 << 4) | n0;
z = (uint16_t)((c - a * b) ^ a);     // in 0.1 Ω; the wrapper shows z / 10.0 as ohms
```

### 5.2 Core input struct

| Offset | Field |
|---|---|
| `[0]` | product: **1 = CF577**, 5 = CF577_2, 4 = CF597, 6 = CF597_2, 7 = (sets a fixed trimming factor) |
| `[4..7]` | `bhTrimming` (float multiplier on the water estimate) |
| `[8]` | flags: bit 6 = male (`bhSex == 1`), bit 5 = `bhIsHome`, bit 4 = `bhIsEnhancedRepeat` |
| `[9]` | height, cm |
| `[10]` | age |
| `[0xC]` | weight × 10 (u16) |
| `[0x10..0x34]` | 10 encoded impedances (u32 each): R arm, L arm, trunk, R leg, L leg at 20 kHz, then the same at 100 kHz |

**Input checks**, each with its own error code: weight 10.0–200.0 kg, height 90–220 cm, age 6–99, trunk impedance
5–100 Ω, limbs 100–700 Ω, product ≤ 7.

### 5.3 What it computes (CF577 path)

All quantities are in the struct's units: weight and masses in 0.1 kg, impedances in 0.1 Ω. `H²` is height²
in m². Helpers: `Func3(c, x) = c·x`, `Func12(c, x) = round(c·x)`.

1. **Decode** all 10 impedances (§5.1).
2. **Calibrate per measurement path.** `Impedance5To6` turns the 5 segments into the 6 paths an 8-electrode
   scale physically measures: legs (RL+LL), arms (RA+LA), LA+T+LL, RA+T+RL, RA+T+LL, LA+T+RL. Each path at each
   frequency is multiplied by `z_trim_leFu_CF577[12]`, then `Impedance6To5` solves back to segments.
3. **Trunk correction** (always applied for the 8-electrode path):
   `T' = 0.4·T + 48 + 0.006·(RA+LA) + 0.012·(RL+LL)`, at each frequency.
4. **Ideal weight** = `H² × 22` (male) or `× 21` (female). Healthy weight range is 85–115% of ideal.
   BMI normal range is hard-coded as **18.5–23.0**, the Asian cut-off (WHO standard upper limit is 25).
5. **Total body water** (the main regression), clamped to 25–72.5% of weight:
   ```
   TBW = ( 542.736 − 6.152·heightCm + 0.246·W
           − 3350·H²/T20 + 8560·H²/T100
           − 35040·H²/(RA20+LA20)  − 822210·H²/(RL20+LL20)
           + 266460·H²/(RA100+LA100) + 807250·H²/(RL100+LL100)
           + 201.221·H² − 0.445·BMI ) × trimming
   ```
   Age is **not used in any calculation** in the core. It's only range-checked (6–99). (Whether the wrapper or
   the app uses it for outputs like "body age" hasn't been traced yet.)
6. **Fat-free mass** `FFM = TBW / 0.733` (the standard lean-tissue hydration constant), capped at 97% of
   weight. **Fat mass** = W − FFM. Fat % ranges differ by sex (female 18–28%, male 10–20%).
7. **Everything else** is a constant multiple of TBW, FFM, weight or ideal weight, with separate constants for
   men and women: per-segment fat/muscle, bone, minerals, protein, cell mass, BMR-type values, visceral and
   subcutaneous fat, body age and score, balance levels. Mapping each output slot to its `bh*` field name still
   needs reading out of `bh2-jni.c`.

Hex float constants appear as raw hex in the decompile (e.g. `0x40c4dd2f` = 6.152). The rounded decimals
above are for reading; use the exact values when porting.

### 5.4 Reference oracle: `tools/bodycomp_ref.py` (working)

Built and verified 2026-11-25, before the scale arrived. It loads the vendor `.so` into a Unicorn ARM64
emulator and calls `Bh2GetBodyComposition270` directly, so **no licence key is involved**. The `.so` is not in
this repo; pass its path with `--lib`.

```sh
~/.venvs/scale/bin/pip install unicorn
~/.venvs/scale/bin/python -I tools/bodycomp_ref.py --lib <path>/libbh2BodyComposition.so \
    --sex m --age 41 --height 185 --weight 95.0 \
    --z20 520,515,48,300,302 --z100 455,450,42,265,266 [--all-fields] [--raw]
~/.venvs/scale/bin/python -I tools/bodycomp_ref.py --lib <path> --selftest
```

- **Loader gotcha worth remembering:** the library calls its own helpers (`Bh22DecodeImpedance` and friends)
  *through the PLT*. Stubbing every PLT entry with a bare `ret` silently turns them into identity functions —
  impedances come back as raw words and validation then fails. Symbols the library defines itself must
  resolve to their real addresses; only truly undefined imports get a stub.
- **`--selftest`** sweeps sex × age × height × weight with randomised impedances and asserts the algorithm's
  internal identities. 162/162 cases pass:
  - `BMI = weight / h²`
  - `FFM = min(water / 0.733, 0.97 × weight)` — the cap really does bind at low weight
  - `water` clamped to 25%–72.5% of weight
  - `fat = weight − FFM`, `fat% = fat / weight × 100`
  - `water + protein + mineral = FFM` (the four-compartment split)
  - `ICW + ECW = water`
  - `ideal weight = (22 male | 21 female) × h²`
- Our Python `decode_impedance` / `encode_impedance` are checked against the library's own
  `Bh22DecodeImpedance` / `Bh22EncodeImpedance` and agree exactly.

**Output slot map:** `tools/cf577-fields.json`, extracted from the JNI wrapper's
`GetFieldID("bh…")` → `Set*Field(…, local_XX)` pairs (Ghidra's `local_XX` encodes the stack offset, so the
index is `(bufbase − 0xXX) / 2`). 124 slots, 104 distinct names, with the per-field divisor.

- **Buffer A** is triplets of `(value, ListMin, ListMax)` in 0.1 kg: `A[0]` weight, `A[3]` water, `A[6]` fat,
  `A[9]` protein, `A[12]` mineral, `A[15]` fat-free mass, `A[18]` muscle, `A[21]` bone, `A[24]` skeletal
  muscle, `A[27]` ICW, `A[30]` ECW, `A[33]` cell mass. `A[44..62]` step 2 are the ten **calibrated**
  impedances as 32-bit values (trim table and trunk correction already applied).
- **Buffer B** is rates and indices: BMI, body-fat rate, BMR, DCI, SMI, VFAL, obesity, ideal and target
  weight, body type, plus exercise-equivalent estimates.
- **Buffer C** is the segmental results: per-segment fat kg/rate, muscle kg/rate, per-segment levels,
  balance levels and body score.
- 13 names remain **ambiguous** (the extraction gave one name to several slots). The tool takes the lowest
  slot as the value and lists the rest under `fields_ambiguous`. Settle these by comparing against what the
  app and the scale's own screen show for a real measurement.

Remaining: port the CF577 path to Python or C# and diff it against this oracle over the same sweep. The
oracle is already usable in the meantime. Either way, store raw weight and the 10 impedances in `health.db` —
everything else is a function we can re-run.

## 6. Other algorithms (published BIA equations)

The vendor method is ordinary BIA: a regression on height²/impedance, then the hydration constant. Published
alternatives:

| Equation | Predicts | Inputs |
|---|---|---|
| Kyle 2001 (Geneva, vs DXA) | fat-free mass | H²/R at 50 kHz, weight, sex, **reactance Xc** |
| Sun 2003 (NHANES III, multi-ethnic) | fat-free mass, by sex | H²/R at 50 kHz, weight, R |
| Janssen 2000 (vs MRI) | skeletal muscle mass | H²/R, sex, age |
| Sergi 2015 and similar | appendicular lean mass | H²/R, weight, sex, Xc |
| Cole model / Hanai mixture theory | intra- vs extracellular water | several frequencies plus phase |

Caveats for this scale:

- Those equations assume a standard hand-to-foot analyser measuring **resistance and reactance at 50 kHz**.
  The CF577 gives impedance **magnitude** at 20/100 kHz per segment and, as far as we know, no phase.
  Whole-body R can be approximated as arm + trunk + leg on one side, but that adds an unvalidated offset.
- With no phase, Kyle/Sergi (which need Xc), phase angle and proper Cole/Hanai water splits are out. The 20/100
  kHz ratio is only a rough extracellular-water proxy.
- The vendor equation is calibrated to this device (CF577 trim table) but probably on an Asian population (BMI
  ≤ 23 normal), which may not fit everyone.

Approach:

- Store raw impedances.
- Compute the vendor port plus adapted Sun and Janssen side by side, and show the spread.
- Trust trends over absolutes.
- Measure consistently: same time of day, fasted, after the toilet, no exercise beforehand. Hydration moves
  BIA more than the choice of equation.
- **Optional:** one DXA scan (about A$100–150), with a scale reading the same morning, to calibrate whichever
  equation fits best.

These coefficients are from memory. Check every one against the original paper before implementing.

## 7. Route 3: point the scale at our own server (no custom firmware)

**The upload host is a runtime setting, not baked into firmware.** During WiFi setup the app sends the scale a
**domain name** alongside the SSID and password, and the scale then talks to that host.

Chain, from the decompile:

```
GET common/getDeviceServer?httpType=<int>&timeZone=<tz>   →  ContentVo<String>, a bare hostname
   ↓   DeviceDistributionNetworkActivity.initData() → Companion.e(str) sets `dowmain`
configWifi(dowmain, ssid, password)        tq6.e() → np9.i() → mp9.x()
   ↓   BLE, Torre: "030101", then domain, SSID, password in that order, each announced
       ("03040202" / "03040200" / "03040201" + length), sent as text + "00", and confirmed ("030103");
       then "030104" tells the scale to register. Full exchange and result codes: §3.2
scale joins WiFi and registers
   ↓   the config flow has a REGIST state with its own timeout
       (PPConfigStateMenu.CONFIG_STATE_ERROR_TYPE_REGIST_TIMEOUT / _REGIST_ROUTER)
```

So, in principle, we can run the same BLE WiFi-config exchange ourselves and pass **our own hostname**. The
scale would then upload to us directly, with no phone and no vendor cloud, and no firmware change. That also
puts us in the best possible capture position: the traffic terminates on our own box, so we see it in the
clear even if it's TLS.

### 7.0 What the scale speaks, from the WiFi firmware

Read out of `CF577_WIFI_OTA_V008_20240301.bin` (§8) on 2026-11-25. This answers most of what §7 used to
list as unknown. It is read from firmware strings, not from a live exchange, so the field *names* and paths
are certain while the exact bodies are inferred from the key names.

**It is plain HTTP REST with JSON.** The WiFi side is an ESP8266 running ESP8266-RTOS-SDK 3.4 with
`esp_http_client`, lwIP and mbedTLS. No MQTT. Four requests, every one a POST, built from this template:

```
POST <base>lefu/wifi/torre/<endpoint> HTTP/1.1
Host: <host>
Content-Type: application/json
Accept: application/json
Content-Length: <n>
Connection: close
```

`<base>` is a format argument ending in `/`, so the configured hostname is used as given. Both `http` and
`https` appear as scheme strings, matching the `httpType` flag the scale advertises (§3.2). A `url_port_key`
setting and a "get port NULL" error suggest the **port is configurable too**, probably alongside the
hostname — worth trying `host:port` in the BLE domain field.

| Endpoint | JSON keys seen in the firmware |
|---|---|
| `register` | `btmac`, `mac`, `hardwareVersion`, `skuCode`, `scaleType`, **`wifiSsid`**, **`wifiPassword`**, `firmwareInfos` (per component: `pluginName`, `priority`, `version`, for `ble`/`mcu`/`wifi`/`mainFw`), `list` |
| `record` | device identity (`mac`, `type`, a version string, `scaleType`) plus an array of readings: `heartRate`, `timestamp`, `weight`, `memberid`, `userid`, `data` = ten × `{"impedance"}` |
| `config` | `nowTimeSecond` |
| `checkForUpdate` | sends `wifiVersion`, `bleVersion`, `resVersion`, `mcuVersion`; reply is read for `productComponent` (`MCU`/`RES`/`WIFI`), `url`, `crc`, `size`, `errorCode` |

Four things in there matter for us:

- **It tells the server the WiFi password.** `register` uploads `wifiSsid` and `wifiPassword` in clear JSON.
  Over plain HTTP that is on the wire; over TLS it still lands in the vendor's database. Reason enough to
  put the scale on its own SSID (§7.1) regardless of which route we take, and a thing our own server simply
  discards.
- **The time comes from the server.** `config` carries `nowTimeSecond`, and there is no NTP client in the
  image — no NTP strings, no SNTP component. So our server has to answer with the current time, and there's
  no third host to allow. (Over BLE the time comes from `0406…` instead, §3.2.)
- **`record` carries all ten impedances.** *(Corrected 2026-11-25 from the Ghidra decompile, §8.4; this
  bullet used to say five.)* The builder for `lefu/wifi/torre/record` posts up to five readings per request,
  each with `heartRate`, `timestamp`, `weight`, `memberid`, `userid` and a `data` array of **ten**
  `{"impedance":"<n>"}` objects — the ten encoded u32s in the order they arrive over the internal UART.
  The five-slot struct `g_upload_raw_data` (`impedanceRArm`, `impedanceLArm`, `impedance`, `impedanceRLeg`,
  `impedanceLLeg`, `clientId` = `wifi_scale`) belongs to a different function: the **factory test** upload,
  fed by UART command `0x15` and posted to `/demo/upload/weightRecords`. So stock WiFi pointed at our own
  server is already full fidelity; what remains to confirm on a live upload is the order of the ten.
- **There is no trust store.** No certificate is embedded (the only PEM strings are mbedTLS's own
  `-----BEGIN …-----` markers, with no data after them), `global_cacert is NULL` is a log string, and
  `use_crt_bundle configured but not enabled in menuconfig` says the SDK's CA bundle was compiled out. It
  therefore cannot be validating a server against a CA; the image also carries esp-tls's
  `Certificate verification was skipped`. **A self-signed certificate on our own host should be accepted** —
  which is exactly what `server/RuScales.Capture` (§7.2) offers, so that test should pass. Worth confirming
  rather than assuming: if TLS fails outright, fall back to `httpType` 0 and plain HTTP.

Also in the image, and unreferenced from any literal pool (so probably dead or for a sibling product):
`eightcolor.lefuenergy.com` with `/demo/ota/public/getOtaData`, and a `POST /demo/upload/weightRecords`
template with hardcoded test MACs `cf:cd:77:88:99:67` and `ff:ff:ff:ff:ff:ff`. Nothing suggests a hardcoded
production host: the four real endpoints all take the configured base. **That means update checks go to our
host too** — so once the scale points at us, we control whether it is ever offered an update (§8).

Still unknown, and only a live exchange answers them:

- The exact request bodies and what the scale needs back. The replies are parsed for `errorCode` and, for
  `checkForUpdate`, a component list; `register` has its own error and index codes (the BLE firmware logs
  `error register res %d, index 0x%04x, code 0x%04x`). Our server will have to answer plausibly, and the
  BLE register step reports the result code straight back to us (§3.2), which makes this quick to iterate.
- Whether `clientId`/`skuCode` are issued at registration and then expected on `record`, i.e. whether there
  is an identity we have to mint.
- Whether it really skips certificate validation.

### 7.1 Controlled AP (Mikrotik)

Stand up a dedicated SSID on the Mikrotik for the scale, on its own bridge/VLAN, with the router as DHCP and
DNS server and **no route to the internet by default**. That default-deny is the point: it makes configuring
WiFi safe, because the scale cannot reach Lefu to fetch an OTA, and it removes the reason we were avoiding
WiFi altogether (§8).

What that gets us, in stages:

- **Stage A0, blackhole and sniff.** Simplest possible: no route out, nothing listening, just
  `/tool sniffer` streaming to devbox1. Configure WiFi through their app as normal. This already gives the
  DNS name it looks up (so, whether it uses the configured domain), the destination IP and **port** from the
  TCP SYN, whether it resolved DNS or dialled a hardcoded IP, the DHCP fingerprint and MAC OUI, any NTP
  query, and its retry/backoff timing. It does **not** give the payload: with nothing answering the SYN
  there's no handshake, so the scale never sends a request.
  - Caveat: if DNS is blackholed too, it may never get as far as a SYN, and we'd lose the port. Give the
    lookup *an* answer — a static entry pointing anywhere, even a dead LAN address — so it proceeds.
- **Stage A1, answer the SYN.** Point that static DNS entry at devbox1 and accept the connection. Plain HTTP:
  even `nc -l` logging raw bytes yields the full request line, headers and body. TLS: offer a self-signed
  certificate first — if the scale accepts it, it isn't validating, which makes everything after this easy.
  Add a catch-all `dst-nat` if it turns out to ignore DNS and dial a hardcoded IP.
- **Stage B, our domain.** Send our own hostname through the BLE WiFi-config exchange (§7) and serve a real
  certificate for it. If the scale accepts that, no interception is needed at all and this becomes the
  permanent upload path.
- **Stage C, optional, their cloud.** Allow it out to the real servers while mirroring, to see a known-good
  exchange for comparison. Only once we accept the OTA risk, and ideally still blocking the update host.

Mikrotik specifics worth using (check syntax against the RouterOS version; these are from memory):

- `/tool sniffer` with `streaming-enabled=yes streaming-server=<devbox1>` sends mirrored packets as TZSP,
  which Wireshark decodes natively. That's a live over-the-air capture without touching the scale.
- `/ip dns static` entries (RouterOS supports regex) to point `*.lefuenergy.com` at our box, with the router
  handed out as the only DNS server via DHCP.
- `/ip firewall nat` `chain=dstnat src-address=<scale>` `protocol=tcp action=dst-nat` to catch everything.
- `/ip firewall filter` with `log=yes` on the forward chain to see exactly what's being attempted and blocked.

Also capture, while we're here: the **DHCP fingerprint and hostname**, and the **MAC OUI**. Both help identify
the WiFi chip and stack (§8). Watch for an **NTP** query too — the scale has no RTC, so it has to get the time
from somewhere, and that's another host we'd need to serve or allow.

That listener is built: **§7.2**.

Order of work: still do the BLE captures first (§9). They need no network at all, and they're what we most
want from the shipped firmware.

### 7.2 Capture listener: `server/RuScales.Capture` (working)

Built and tested 2026-11-25. Answers whatever the scale connects to and records everything.

```sh
dotnet run --project server/RuScales.Capture -- --ports 80,443 --out ./captures
#   --no-tls        don't attempt a handshake; dump the ClientHello bytes instead
#   --cert x.pfx    present a real certificate instead of a self-signed one
#   --host NAME     subject name for the generated certificate
#   --status N      HTTP status to answer with (default 200)
```

- Detects TLS (`0x16 0x03…`) versus plain text on the first bytes.
- **The self-signed certificate is the test.** If the handshake succeeds, the scale does not validate
  certificates and we can intercept freely. If it fails, that is recorded too, and it means route 3 (§7) needs
  a certificate the scale trusts for our own hostname.
- Parses an HTTP request line, headers and body, and answers `{"code":0,"msg":"ok","data":null}` so the
  exchange continues rather than stopping at the first request. Anything that isn't HTTP is logged as hex.
- Writes `captures/capture-<time>.jsonl` plus a raw `.bin` per connection.
- Ports below 1024 need root or a redirect; it says so rather than failing silently. For a quick local test
  use high ports.


## 8. Firmware plan

- **Don't update the scale yet** (decided 2026-11-25). Do the BLE captures on the shipped firmware first, and
  decline any update prompt the app shows.
- Updates come over **BLE**, or over **WiFi only if WiFi has been configured on the scale** (our
  understanding of the Lefu flow). Until the isolated Mikrotik SSID is up (§7.1), don't configure WiFi at all,
  so any update goes over BLE where the HCI snoop log captures it in full. Once that AP exists with no route
  out, WiFi is safe to configure: the scale can't reach Lefu to fetch an update.
- BLE is the preferred capture path if we ever do watch an update happen.

### 8.1 The firmware we already have

Downloaded 2026-11-25 via `judgeVersion` (§4.1), before the scale arrived. Saved outside the repo at
`~/snap/ghidra/common/rhd/cf577-fw/` with `SHA256SUMS`; `espmap.py` there parses the ESP8266 image and
resolves string references. **None of the four is encrypted or packed** (entropy 3.6-7.1, plain code and
strings), so all of them are readable.

| Component | File | Version | Size | What it is |
|---|---|---|---|---|
| WIFI | `CF577_WIFI_OTA_V008_20240301.bin` | 0.0.8 | 653 KB | **ESP8266**, ESP8266-RTOS-SDK 3.4, built from `/home/scott/esp8266-rtos-sdk-34/`. `esp_http_client` + lwIP + mbedTLS. The upload protocol is §7.0. ESP app image: 5 segments, entry `0x402123f8` |
| BLE | `CF577_Generic_BLE_OTA_V149_20240508.bin` | 1.4.9 | 394 KB | The **application processor**: ARM Cortex-M (initial SP `0x2000e060`, reset `0x00403055`). Speaks our Torre protocol. Full of debug logging (§8.2) |
| MCU | `CF577_MCU_OTA_V126_20240225.bin` | 1.2.6 | 32 KB | The small MCU: load cells and the BIA front end. No strings at all |
| RES | `CF577_Generic_ALL_RES_OTA_V417_20240302.bin` | 4.1.7 | 7.4 MB | Screen artwork, raw bitmaps (no PNG/JPEG signatures). Lives on **external flash** — the BLE image logs "ext flash res version" |

The scale reports these as one revision string, `mcu.ble.wifi.res` — for this set, `126.149.008.417`.
Collecting older builds (higher `versions` values on `judgeVersion`) has not been tried.

### 8.2 The BLE firmware confirms the protocol

Worth knowing before trusting §3.2: the BLE image carries a verbose log framework with per-subsystem tags,
and its strings independently corroborate the protocol read out of the app. **`[CP]` is the control protocol
and `[DP]` the data protocol** — which is exactly the `FFF1` / `FFF2` split §3.2 infers from the SDK, from
the other side of the link. Among the strings:

- `[DP] recv app set user info start`, `recv app set user info:0x%02x-%02x`, and
  `user id len error, total len %d, recv len %d` — the announce-length-then-chunks pattern, and that the
  scale checks the total against what arrived (the `FF` "length mismatch" result in §3.2).
- `[DP] recv app user select start`, `recv app user delete user start`, `recv user id not found error`.
- `[CP] recv app set impedance switch %s`, `recv app request impedance switch %s`,
  `set baby mode %s,step:%d,weight:%d` — the `07` and `2E0501` commands.
- `[DP] wifi register server cmd`, `[DP][WIFI] register succ`, and the register error codes.
- `[US] wait ble user select start`, `[HD] no user info, not save to history`,
  `[WHD] all user history send done!` — the scale really does wait to be told who is standing on it, and
  will not store a reading it cannot attribute.
- `[CP] generate test data no user error` — there is a **test-data generator** in the firmware, which may
  let us exercise the result path without standing on the scale. Worth hunting for its command.

### 8.3 Custom ESP8266 firmware: what it would take

The end goal in the README — a scale that posts to us on its own, with no phone — comes down to replacing
just the WiFi image, and the firmware says that is realistic.

**Why it is worth doing.** Not for the impedances — the stock `record` upload already carries all ten
(§7.0, corrected). The reasons are the credential upload in `register`, the absent certificate validation,
the server-supplied clock and the update client: all vendor choices baked into the image, removable only by
replacing it.

**What has to be reverse-engineered: the internal UART link.** The application processor drives the ESP8266
over a UART (`/dev/uart`, `/dev/uart/1`) with a simple command-and-length framing — the BLE side logs
`[WIFI] cmd=%d,len=%d`, the ESP side complains `first cmd is error cmd=0x%x`,
`data recv is incomplete,wait more data!!!,cmd=0x%x,%d,%d` and `frame data too long!!!!!,cmd=0x%x`. There is
a version handshake (`[WIFI] plat=%d comm ver=%d ver=%s`, `[WIFI] boot ready,%d`) and the app processor
controls the ESP's power (`[WIFI] power on` / `power off` / `power shutdown`).

The ESP's handlers name the whole surface we would have to implement:
`received_wifi_config_data`, `set_wifi_config`, `received_device_info_cmd_set`, `received_app_info_cmd_set`,
`received_wifi_general_info_data_comm`, `received_device_history_upload_set`,
`received_production_device_history_upload_set`, `set_upload_history_data`,
`received_cmd_start_local_ota`, `received_cmd_start_user_ota`.

This is the one piece that is **not** in the app, so it is binary work on the two images — but we have both
ends of the link, and both are full of log strings, which is the best position to do it from.

**Flashing it.** The WiFi image is normally pushed over BLE as DFU file type 2 (§3.2), so in principle we can
install our own build **without opening the scale**, using the same `0B…` commands. Validation looks like
magic byte plus checksum plus the CRC that `judgeVersion` reports, with no cryptographic signature anywhere
in the images — worth confirming before relying on it.

**Risk, and why it is tolerable.** The ESP is a slave: if our image does not boot, the scale should still
weigh and still talk Bluetooth, because the application processor is independent and is the thing that owns
the measurement. Recovery paths, in order of preference: the ESP's own dual OTA slots (the image uses
`esp_ota_ops`, so a rollback may happen by itself), pushing the stock image back over BLE DFU, and finally
the ESP's native serial bootloader if we open the case. **Do none of this until the BLE captures are done**
(§8) and we have read out and backed up what is actually on the chip.

**But note what it does and does not buy.** Both of the obvious motives are already satisfied without it:

- *Full impedances* — both Bluetooth (§3.2) and the stock WiFi `record` upload (§7.0) carry all ten.
- *Not handing our WiFi password to the vendor* — `register` posts to whatever host was configured over
  Bluetooth, so pointing the scale at our own box already keeps the credentials on our network.

What custom firmware uniquely buys is a **standalone scale**: no phone, no app, no BLE session, data pushed
to us the moment someone steps off. **That is the chosen end goal** (decided 2026-11-25) — but it is the last
step, not the next one, because flashing it first would burn our only chance to see the stock behaviour.

#### What our image must do differently

The vendor's choices we are replacing, each already established above:

| Their choice | Ours |
|---|---|
| Posts all ten impedances, as strings in a nested array | Same ten, as the raw encoded u32s in a flat record; decode server-side |
| Posts `wifiSsid` and `wifiPassword` to the configured host | **Never transmit the credentials at all.** They arrive over the internal UART and stop there |
| No trust store, so TLS cannot be validated (§7.0) | Pin our own CA or certificate; or plain HTTP on a LAN-only VLAN, chosen deliberately rather than by accident |
| Takes the wall clock from the server (`nowTimeSecond`) | SNTP against our own host, so a reading is timestamped even if the upload is queued |
| Checks for updates against a configured remote host | No update client, or one that only ever looks at our own host |
| Needs the vendor account and cloud to be useful | No account, no cloud, no dependency beyond our server |

A note on the credentials, since it is the sharpest requirement: in the stock design the password travels
phone → BLE → application processor → UART → ESP8266, and then the ESP8266 uploads it. Only that last hop
leaves the device. The **phone app does not upload it** — there is no API endpoint in the app that takes an
SSID or password, so the leak is the scale's alone. Which means two things: pointing the stock scale at our
own server already keeps the credentials on our network, and our own ESP image removes the transmission
entirely.

#### Scope: replace the WiFi image only

Keep the stock application processor. It owns the TFT, the load cells through the small MCU, the BIA front
end, the electrode handling and the whole Torre BLE protocol — reimplementing that is a different and much
larger project, and we would gain nothing by it. The ESP8266 is a leaf node whose entire job is "receive a
reading over UART, post JSON", and §7.0 shows exactly what it posts. So the contract we have to honour is the
internal UART protocol above, and nothing else.

One consequence worth planning for: the application processor expects its register step to **succeed** (it
has its own timeouts and error codes, reported back over BLE as `03 xx 04 <r>`, §3.2), so our firmware has to
acknowledge over UART in the way the stock one does, even though it talks to a different server. That is part
of the UART work, and the BLE firmware's `[DP][WIFI] error register res %d, index 0x%04x, code 0x%04x`
logging is where to look for the codes it accepts.

### 8.4 The internal UART protocol, from the decompile

Both images were run through Ghidra 12.2 headless on 2026-11-25 (`tools/ghidra/esp2elf.py`
turns the ESP image into an ELF; `DecompileAll.java` dumps every function). Output, not in the repo:
`~/snap/ghidra/common/rhd/out/wifi-all.c` (3281 functions) and `ble-all.c` (782; ARM, load address
`0x403000`). Two loading facts that cost time: the ESP image's flash-mapped segments live at
`0x40210000 + file offset` (the segment headers after the first are 8 bytes out, which is why `espmap.py`
found no references to most strings), and the ARM image is a raw binary at `0x403000`.

Everything below is read from the **ESP side only** and has not been checked against the ARM side or a wire
capture.

**Frame**, both directions:

```
cmd(1)  len(2, little-endian) = payload length + 1   payload   xor(1)
```

`xor` is the XOR of every byte before it. The ESP's receive buffer is 128 bytes; it sends up to 262 bytes of
payload. A reply uses the **same command byte** as the request. Dispatch is a 39-entry table at
`0x3ffe8564` (`{cmd, check-xor flag, handler}`), receive function `0x4023050c`, send `0x4023063c`.

**Multi-packet payloads** start `total(1) index(1)` and are acknowledged per packet with `index(1) status(1)`
(0 = ok, 1 = out of sequence). The ESP sends long data the other way in 60-byte chunks with the same header.

| Cmd | Direction of data | What it is (ESP handler) |
|---|---|---|
| `01` | reply 18 bytes | Version handshake: `01 01`, `"008"`, the ESP's MAC, more. Matches the ARM side's `plat=%d comm ver=%d ver=%s` |
| `02` | in | The other components' versions (3 chars each: mcu, ble, wifi) |
| `03`, `41` | in | Start binding: clears stored credentials and the `BINDING` flag, stores the BLE MAC (NVS `LANYAMAC`) and versions. Reply `mode, error` |
| `0F` | in | Begin network configuration (step 1 of a strict 1→5 step counter, `config_net_step_change`) |
| `10` | in, multi-packet | Device info, as `type(1) len(1) value`: 0 `PROJECT`, 2 `LANYAMAC`, 4 `HARD_VER`, 5–8 mcu/ble/wifi/res versions; 1 and 3 are two more NVS strings (names not resolved) |
| `11` | in, multi-packet | **WiFi credentials and server**, same TLV: 0 SSID (≤32), 1 password (≤64), 2 URL as `scheme:host[:port]`. Reply status 2 = bad string, 5 = no scheme |
| `34` | in, multi-packet | The same three values with a 16-bit length — the long-URL variant |
| `12` | in | "Go": connect and register. This is the step whose result the app sees as `03 xx 04 <r>` (§3.2) |
| `13` | in, multi-packet | **Readings to upload**, up to 5 per batch, each `total(1) index(1) len(1) record` |
| `15` | in, multi-packet | Factory-test reading (battery, scale type, weight, time, heart rate, 5 impedances) → `/demo/upload/weightRecords` |
| `14` | in | Start a user OTA; refused unless `BINDING` is set |
| `04`, `05`, `42`, `06`, `0A` | both | OTA: product name, component select (1–4), progress |
| `09`, `16` | reply | Status: state, error code, scheme in use |
| `0E` | in | Upload flow control (0 abort, 1 continue, 2 resend last, 3) |
| `07`, `08`, `23`, `30`–`40` | — | Not read yet. Four of them (`37`, `39`, `3A`, `3C`) have no handler |

The reading record inside `13`, 177 bytes:

| Offset | Size | Field |
|---|---|---|
| 0 | 1 | version-like byte, posted as `x.y.z` from its decimal digits |
| 1 | 1 | `scaleType` |
| 2 | 64 | `userid` |
| 66 | 64 | `memberid` |
| 130 | 2 | weight, u16 LE, posted as `w/100 . w/10%10 w%10` — so 0.01 kg, as on `FFF3` |
| 132 | 4 | timestamp, u32 LE |
| 136 | 1 | heart rate |
| 137 | 40 | ten encoded impedances, u32 LE each |

The stock image keeps its settings in NVS under `WIFIACCOUNT`, `WIFIPASSWORD`, `URLTYPE`, `URLPORT`,
`CONFIGURL`, `LANYAMAC`, `PROJECT`, `HARD_VER`, `BINDING`.

**Still to do before writing firmware:** the unread handlers; what the ESP sends *unprompted* (WiFi state,
register result, upload result — the ARM side's `[WIFI] cmd=%d,len=%d` handler in `ble-all.c` is where to
read that, and it also cross-checks everything above); the timing the application processor enforces; and
how it powers the ESP up and down around a weigh-in.

### 8.5 The screen artwork is replaceable

Read out of `CF577_Generic_ALL_RES_OTA_V417_20240302.bin` on 2026-11-25 with `tools/res_extract.py`. The
RES image is **547 bitmaps back to back**: ordinary BMP headers (`BM`, 56-byte V3 header, 16-bit RGB565
bitfields, pixel data at offset 70) with two departures from the format — rows are top-down and **not padded
to four bytes**, so each bitmap is 2 bytes or one row-padding's worth shorter than its own size field says.
(§8.1 says "no PNG/JPEG signatures"; true, but they are BMPs.) Everything on the display is in there as a
picture, **text included**: metric names in Chinese and English, the big weight digits, user avatars, the
posture figures, the faces, WiFi and battery icons, `BYE`.

The image has two halves, each starting with a bitmap whose magic is a version byte and `FF` instead of
`BM`: `04 FF` at 0 ("fixed res") and `11 FF` at `0x200000` ("res"). 4 and 17 are the `417` in the file name,
and are what the application processor checks (`res magic error %02x, valid %02x`).

So a reskin is a matter of overwriting bitmaps **in place at the same dimensions** and re-sending the image
as a RES update (DFU over BLE, §3.2; integrity is a CRC, no signature seen). What that cannot do is change
layout, add a screen or show a new number: positions and logic are in the application processor's firmware.
Unverified: whether the ARM side addresses bitmaps by fixed offset (likely, there is no index table in the
image) and exactly which CRC it checks.

## 9. Next steps

**Before the scale arrives:**
- [x] Reference oracle `tools/bodycomp_ref.py`: runs the vendor core under Unicorn, 162/162 identity
      checks pass (§5.4).
- [x] Output slots mapped to `bh*` field names → `tools/cf577-fields.json` (13 names still ambiguous).
- [ ] Port the CF577 path to Python/C# and diff against the oracle.
- [ ] Optional: get root over adb (Magisk → Superuser → allow Shell), so the snoop log can be read live
      instead of via bugreport.
- [x] First-contact capture listener `server/RuScales.Capture` (§7.2), tested against plain HTTP, TLS with
      a validating and a non-validating client, and raw binary.
- [x] Firmware for all four components downloaded and identified (§8.1), before the scale arrived; the WiFi
      upload protocol read out of it (§7.0).
- [ ] Pick a hostname we control for §7 and point it at the capture box. A real certificate looks
      unnecessary — the WiFi image has no trust store (§7.0) — so start self-signed and keep this as the
      fallback.
- [ ] Stand up the four endpoints of §7.0 in `RuScales.Capture` so the scale gets plausible answers
      (`config` must return `nowTimeSecond`), and make `checkForUpdate` always answer "no update".
- [ ] Build the isolated Mikrotik SSID (§7.1): own bridge/VLAN, router as DHCP+DNS, default deny to WAN,
      sniffer streaming to devbox1, DNS logging, catch-all dst-nat.

**When the scale arrives (WiFi not configured; decline updates):**
1. `scale-probe.py scan` / `watch` / `gatt`: services, Device Information (model, firmware revision), live
   weight.
2. Pair in Unique Health. Do one full measurement standing on it with hands on the grips. Pull the snoop log
   (`adb bugreport`) and `UHLog`.
3. Decode the frames: weight, the profile/trigger exchange, and the 10 encoded impedances. Check them against
   §5.1 and against what the scale's screen shows.
4. Vary one profile field at a time (height, age, sex) and re-capture to confirm the profile layout.
5. Call `judgeDfu` ourselves to get the current firmware, then try older versions.
6. Build the BLE client (trigger + read) in the Android app, then the WiFi endpoint, then the sync into
   `health.db`.
7. Settle the 13 ambiguous field names (§5.4) by comparing the oracle's output against what the app and the
   scale's own screen show for that measurement.

## 10. Open questions

- Which service and protocol does the CF577 actually use (§3)?
- Does our unit require the connect-time auth (§3.2)? Does it measure without `2400`, or behave
  differently when not bound (§3.3)?
- Does it send only raw impedances, or also the finished values it shows on its own screen? (The Torre
  parser only ever reads weight, heart rate and impedances, so probably raw only.)
- Which value of `bhProduct` / which trim table does our unit use (CF577 vs CF577_2), and what `bhTrimming`
  value does the app pass for it?
- Is there a debug header on the board (§8.2)? *(Chips: answered — ESP8266 for WiFi, ARM Cortex-M
  application processor, separate small MCU, §8.1. Images are not signed or encrypted.)*
- Does the scale actually accept a self-signed certificate, as §7.0 suggests it must, and does `httpType`
  pick http vs https?
- Do `register`'s replies have to mint an identity (`clientId`, `skuCode`) that `record` then carries (§7.0)?
- Can the firmware's test-data generator be triggered over BLE (§8.2)? It would let us exercise the result
  path without a measurement.

## Sources

- Lefu PPBluetoothKit SDK and demos: https://github.com/LefuHengqi/BluetoothKit-AndroidDemo,
  https://github.com/LefuHengqi/BluetoothKit-iOSDemo, https://github.com/LefuHengqi/PPBluetoothKit
- Fitdays/Lefu 8-electrode BLE protocol: https://github.com/dandwhelan/fitdays-lefu-scale
- Lefu Torre base protocol in practice (FFF0): https://github.com/graphefruit/Beanconqueror/issues/1198
- Device listings: https://device.report/shenzhen-unique-scales/cf577,
  https://manuals.plus/unique/cf577-smart-scales-manual.pdf
- Unique Health app: https://play.google.com/store/apps/details?id=com.lefu.xin
