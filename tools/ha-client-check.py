#!/usr/bin/env python3
"""Exercise the Tare Home Assistant integration's Bluetooth session (client.py in the separate ha-tare
repository, expected at ~/Repo/ha-tare or $TARE_REPO) against the real scale, outside Home Assistant, through
an ESPHome proxy.

    ESPHOME_KEY=... ha-client-check.py <scale address> <proxy host> [--delete-test]

Read-only by default apart from the clock. History that it downloads is appended to
ha-client-check-readings.jsonl *before* it is acknowledged, because the scale deletes on acknowledge.
--delete-test stores a throwaway user and deletes it again, to check the delete exchange.
"""
import asyncio, importlib.util, json, logging, os, sys, types
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
TARE = Path(os.environ.get("TARE_REPO", Path.home() / "Repo/ha-tare")) / "custom_components/tare"
pkg = types.ModuleType("tare"); pkg.__path__ = [str(TARE)]
sys.modules["tare"] = pkg
from tare import protocol as p            # noqa: E402
from tare.client import ScaleSession      # noqa: E402

sp = importlib.util.spec_from_file_location("scale_drive", ROOT / "tools/scale-drive.py")
drive = importlib.util.module_from_spec(sp); sp.loader.exec_module(drive)


async def main(address, host, delete_test):
    import bleak, habluetooth
    await drive.use_proxy(host, os.environ["ESPHOME_KEY"])
    mgr = habluetooth.get_manager()
    info = None
    for _ in range(200):
        if info := mgr.async_last_service_info(address.upper(), True):
            break
        await asyncio.sleep(0.1)
    if not info:
        sys.exit("scale not advertising: step on it briefly to wake it")
    mfr = b"".join(info.manufacturer_data.values())
    async with bleak.BleakClient(info.device, timeout=20) as client:
        s = ScaleSession(client, address)
        await s.start(authenticate=p.needs_auth(mfr))
        print("session up; chunk size", s._chunk, "| battery", await s.read_battery(), "| firmware", await s.read_firmware())
        await s.sync_time()
        users = await s.list_users()
        print("users:", [p.id_text(u) for u in users])
        if delete_test:
            await s.store_user(p.Profile("ha-test-user", "ha-test-member", False, 30, 160), b"")
            print("after store:", [p.id_text(u) for u in await s.list_users()])
            print("delete returned", await s.delete_user("ha-test-user"))
            print("after delete:", [p.id_text(u) for u in await s.list_users()])
            print("delete of unknown user returned", await s.delete_user("ha-nobody"))
        for uid in users + [p.UNASSIGNED_USER_ID]:
            readings = await s.fetch_history(uid)
            label = p.id_text(uid) if uid != p.UNASSIGNED_USER_ID else "(unassigned)"
            if readings:
                with open(ROOT / "ha-client-check-readings.jsonl", "a") as f:
                    for r in readings:
                        f.write(json.dumps(r.as_dict()) + "\n")
            await s.ack_history()
            print(f"history {label}: {len(readings)}", [(r.time, r.weight_kg, r.heart_rate) for r in readings])


if __name__ == "__main__":
    logging.basicConfig(level=logging.WARNING)
    asyncio.run(main(sys.argv[1], sys.argv[2], "--delete-test" in sys.argv))
