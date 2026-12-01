#!/usr/bin/env python3
"""Find known quantities inside captured scale frames, so an unknown protocol can be decoded systematically.

We don't have to guess blindly. A measurement gives us ground truth: the weight shown on the scale, and ten
impedances that must land in physiological ranges (limbs 100-700 Ω, trunk 5-100 Ω). This searches every
offset, width, byte order and scale factor for values that match, and reports the candidates. Run it on
frames from `btsnoop.py` (BLE) or from `RuScales.Capture` (WiFi).

    # A frame you believe holds a weight of 95.0 kg
    python3 -I tools/find_fields.py --hex 0a0b00170ef2... --weight 95.0

    # Every notification on one handle, from a capture
    python3 -I tools/btsnoop.py btsnoop_hci.log --only notify --jsonl n.jsonl
    python3 -I tools/find_fields.py --jsonl n.jsonl --weight 95.0 --impedances

    # Work out the checksum once you have several frames of the same type
    python3 -I tools/find_fields.py --jsonl n.jsonl --checksum

What it looks for:
  --weight K      an integer equal to K in kg, scaled by 1/10/100/1000 (so kg, 0.1 kg, 10 g or grams),
                  at any offset, width 1-4, little- or big-endian
  --impedances    runs of >=4 values that all sit in a plausible impedance range, both as plain integers
                  and through Lefu's nibble encoding (docs §5.1) - that encoding is the giveaway for a
                  Lefu-family protocol
  --value V       any specific number, same search as --weight
  --checksum      tries sum, xor, and Lefu's 5-bit variant over each frame, against its first/last byte

Nothing here is specific to one protocol: it is a search over encodings, so it works whether the scale turns
out to speak the Torre, Fitdays or some third dialect.
"""

import argparse
import json
import sys
from collections import Counter

# Physiological bounds the vendor algorithm itself enforces (docs §5.2), in ohms.
LIMB_RANGE = (100.0, 700.0)
TRUNK_RANGE = (5.0, 100.0)
SCALES = (1, 10, 100, 1000)


def decode_impedance(word):
    """Lefu's Bh22DecodeImpedance (docs §5.1): obfuscation with no key. Returns tenths of an ohm."""
    n = [(word >> (4 * i)) & 0xF for i in range(8)]
    a = (n[3] << 4) | n[1]
    b = n[5]
    c = (n[6] << 12) | (n[4] << 8) | (n[2] << 4) | n[0]
    return ((c - a * b) ^ a) & 0xFFFF


def integers(data, widths=(1, 2, 3, 4)):
    """Every integer reading of the buffer: (offset, width, 'le'|'be', value)."""
    for width in widths:
        for offset in range(len(data) - width + 1):
            chunk = data[offset:offset + width]
            yield offset, width, "le", int.from_bytes(chunk, "little")
            if width > 1:
                yield offset, width, "be", int.from_bytes(chunk, "big")


def find_value(data, target, tolerance=0.0):
    """Offsets whose integer value equals target x scale, for the usual fixed-point scales."""
    hits = []
    for offset, width, order, value in integers(data):
        for scale in SCALES:
            want = target * scale
            if abs(value - want) <= max(tolerance * scale, 0.5):
                hits.append({
                    "offset": offset, "width": width, "endian": order,
                    "raw": value, "scale": scale,
                    "as_value": value / scale,
                })
    return hits


def find_impedance_runs(data, minimum=4):
    """Runs of consecutive 16-bit values that all look like impedances, plain or Lefu-encoded."""
    runs = []

    def plausible(ohms):
        return LIMB_RANGE[0] <= ohms <= LIMB_RANGE[1] or TRUNK_RANGE[0] <= ohms <= TRUNK_RANGE[1]

    # Plain u16 arrays, as ohms or tenths of an ohm.
    for order in ("le", "be"):
        for scale, unit in ((1, "ohm"), (10, "0.1 ohm")):
            for start in range(len(data) - 2 * minimum + 1):
                values, offset = [], start
                while offset + 2 <= len(data):
                    raw = int.from_bytes(data[offset:offset + 2], "little" if order == "le" else "big")
                    ohms = raw / scale
                    if not plausible(ohms):
                        break
                    values.append(round(ohms, 1))
                    offset += 2
                if len(values) >= minimum:
                    runs.append({"kind": f"u16 {order} {unit}", "offset": start,
                                 "count": len(values), "values": values})

    # Lefu-encoded u32 words (docs §5.1): the strong signal that this is a Lefu-family protocol.
    for order in ("le", "be"):
        for start in range(len(data) - 4 * minimum + 1):
            values, offset = [], start
            while offset + 4 <= len(data):
                word = int.from_bytes(data[offset:offset + 4], "little" if order == "le" else "big")
                ohms = decode_impedance(word) / 10.0
                if not plausible(ohms):
                    break
                values.append(round(ohms, 1))
                offset += 4
            if len(values) >= minimum:
                runs.append({"kind": f"lefu-encoded u32 {order}", "offset": start,
                             "count": len(values), "values": values})

    # Keep the longest run at each offset, then drop runs that are just a shifted tail of a better one.
    best = {}
    for run in runs:
        key = (run["offset"], run["kind"])
        if key not in best or run["count"] > best[key]["count"]:
            best[key] = run
    kept = []
    for run in sorted(best.values(), key=lambda r: (-r["count"], r["offset"])):
        if any(run["kind"] == other["kind"] and run["offset"] > other["offset"] and
               run["values"] == other["values"][-run["count"]:] for other in kept):
            continue
        run["score"], run["note"] = _score_run(run)
        kept.append(run)
    return sorted(kept, key=lambda r: (-r["score"], -r["count"], r["offset"]))


def _score_run(run):
    """Rank a candidate run by how much it looks like a real reading rather than coincidence.

    An 8-electrode scale measures 5 segments at 2 frequencies, in the order right arm, left arm, trunk,
    right leg, left leg (docs §5.2). So a genuine 10-value set has trunk-range values at exactly positions
    2 and 7 and limb-range values everywhere else; a 5-value set has one at position 2. That shape is a far
    stronger signal than length alone.
    """
    values = run["values"]
    score, notes = 0, []
    if "lefu-encoded" in run["kind"]:
        score += 40
        notes.append("Lefu encoding: a Lefu-family protocol")
    if run["count"] in (5, 10):
        score += 20
        notes.append(f"exactly {run['count']} values")

    def trunk(i):
        return TRUNK_RANGE[0] <= values[i] <= TRUNK_RANGE[1]

    def limb(i):
        return LIMB_RANGE[0] <= values[i] <= LIMB_RANGE[1]

    if run["count"] == 10 and trunk(2) and trunk(7) and all(limb(i) for i in (0, 1, 3, 4, 5, 6, 8, 9)):
        score += 60
        notes.append("segment layout matches RA,LA,trunk,RL,LL x2 frequencies")
        if all(values[i + 5] <= values[i] for i in range(5)):
            score += 15
            notes.append("second block lower than the first, as 100 kHz should be")
    elif run["count"] == 5 and trunk(2) and all(limb(i) for i in (0, 1, 3, 4)):
        score += 40
        notes.append("segment layout matches RA,LA,trunk,RL,LL")
    return score, "; ".join(notes)


def check_checksums(frames):
    """Which simple checksum reproduces a frame's first or last byte, across every frame."""
    schemes = {
        "sum of body == last byte": lambda b: sum(b[:-1]) & 0xFF,
        "sum incl. first == last byte": lambda b: sum(b[:-1]) & 0xFF,
        "xor of body == last byte": lambda b: _xor(b[:-1]),
        "sum of body[1:] == last byte": lambda b: sum(b[1:-1]) & 0xFF,
        "lefu 5-bit (type+payload)|0x20": lambda b: ((b[4] + sum(b[5:-1])) & 0x1F) | 0x20 if len(b) > 5 else None,
        "lefu 5-bit, no bit5": lambda b: (b[4] + sum(b[5:-1])) & 0x1F if len(b) > 5 else None,
    }
    results = {}
    for name, fn in schemes.items():
        matched = total = 0
        for frame in frames:
            if len(frame) < 3:
                continue
            try:
                expected = fn(frame)
            except (IndexError, TypeError):
                continue
            if expected is None:
                continue
            total += 1
            if expected == frame[-1]:
                matched += 1
        if total:
            results[name] = (matched, total)
    return results


def _xor(data):
    out = 0
    for b in data:
        out ^= b
    return out


def load_frames(args):
    """(label, bytes) pairs from --hex and/or --jsonl."""
    frames = []
    for raw in args.hex or []:
        try:
            frames.append((f"--hex[{len(frames)}]", bytes.fromhex(raw.replace(" ", "").replace(":", ""))))
        except ValueError:
            sys.exit(f"not valid hex: {raw[:40]}")
    if args.jsonl:
        with open(args.jsonl) as f:
            for i, line in enumerate(f):
                line = line.strip()
                if not line:
                    continue
                try:
                    entry = json.loads(line)
                except json.JSONDecodeError:
                    continue
                if "hex" not in entry:
                    continue
                label = f"{entry.get('t', i)}s {entry.get('op', '?')}"
                if "handle" in entry:
                    label += f" h0x{entry['handle']:04x}"
                try:
                    frames.append((label, bytes.fromhex(entry["hex"])))
                except ValueError:
                    continue
    return frames


def main():
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0],
                                     formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--hex", action="append", help="a frame as hex (repeatable)")
    parser.add_argument("--jsonl", help="frames from btsnoop.py --jsonl")
    parser.add_argument("--weight", type=float, help="the weight shown on the scale, kg")
    parser.add_argument("--value", type=float, action="append", help="any other known value (repeatable)")
    parser.add_argument("--impedances", action="store_true", help="hunt for runs of impedance-like values")
    parser.add_argument("--checksum", action="store_true", help="test checksum schemes across the frames")
    parser.add_argument("--tolerance", type=float, default=0.05, help="match tolerance for --weight (default 0.05)")
    parser.add_argument("--min-run", type=int, default=4, help="shortest impedance run to report (default 4)")
    parser.add_argument("--max-runs", type=int, default=4, help="most impedance runs to show per frame")
    args = parser.parse_args()

    frames = load_frames(args)
    if not frames:
        sys.exit("no frames: pass --hex and/or --jsonl")
    if not (args.weight or args.value or args.impedances or args.checksum):
        sys.exit("nothing to look for: pass --weight, --value, --impedances and/or --checksum")

    print(f"{len(frames)} frame(s), lengths {sorted(Counter(len(f) for _, f in frames).items())}\n")

    targets = []
    if args.weight is not None:
        targets.append(("weight", args.weight))
    for value in args.value or []:
        targets.append((f"value {value}", value))

    for label, data in frames:
        findings = []
        for name, target in targets:
            for hit in find_value(data, target, args.tolerance):
                unit = {1: "units", 10: "0.1", 100: "0.01", 1000: "0.001"}[hit["scale"]]
                findings.append(f"  {name}: offset {hit['offset']:3d} {hit['width']}B {hit['endian']} "
                                f"raw={hit['raw']} (step {unit})")
        if args.impedances:
            runs = find_impedance_runs(data, args.min_run)
            shown = [r for r in runs if r["score"] > 0] or runs[:3]
            for run in shown[:args.max_runs]:
                mark = " ***" if run["score"] >= 60 else ""
                findings.append(f"  impedance run{mark}: offset {run['offset']:3d} {run['kind']} "
                                f"x{run['count']} -> {run['values']}")
                if run["note"]:
                    findings.append(f"      {run['note']}")
            hidden = len(runs) - len(shown[:args.max_runs])
            if hidden > 0:
                findings.append(f"      ({hidden} lower-scoring run(s) hidden; --max-runs to see more)")
        if findings:
            print(f"{label}  ({len(data)} bytes)")
            print(f"  {data.hex()}")
            for line in findings:
                print(line)
            print()

    if args.checksum:
        print("checksum schemes (matched/total frames):")
        for name, (matched, total) in sorted(check_checksums([f for _, f in frames]).items(),
                                             key=lambda kv: -kv[1][0]):
            mark = "  <-- consistent" if matched == total and total > 1 else ""
            print(f"  {name:38s} {matched}/{total}{mark}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
