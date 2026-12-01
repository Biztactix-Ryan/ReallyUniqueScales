# ReallyUniqueScales Android app

**Not started.** Kotlin + Jetpack Compose. Two jobs:

1. **Setup.** Pair with the scale over BLE and run the WiFi-config exchange, passing **our own hostname** so
   the scale uploads to our server instead of Lefu's (see `docs/protocol.md` §7). This is the only way to
   point the scale at our server, so the app is a prerequisite for the WiFi route, not just a fallback.
2. **Readings over BLE.** Send the user profile that triggers a measurement, read back weight and the 10
   impedances, and queue them for upload. Works when WiFi doesn't.

Waiting on the scale: the BLE service and frame format are unconfirmed (`docs/protocol.md` §3). Until then
`tools/scale-probe.py` covers scanning and GATT exploration from a desktop, which is what the app's first
screen would do anyway.

Test device on hand: Galaxy S10 5G (SM-G977B), Android 12.
Note Android 12+ needs the `BLUETOOTH_SCAN` / `BLUETOOTH_CONNECT` runtime permissions.
