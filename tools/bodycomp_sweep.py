#!/usr/bin/env python3
"""Sweep the pure-Python body-composition port against the vendor library under emulation.

Compares, byte for byte, the three output buffers and the return code of
`custom_components/tare/bodycomp.py` (in the ha-tare repository) with the real `Bh2GetBodyComposition270` run by
`tools/bodycomp_ref.py` (Unicorn). Also (re)generates the pytest fixture so the test suite needs no .so.

    ~/.venvs/scale/bin/python -I tools/bodycomp_sweep.py --lib ~/snap/ghidra/common/rhd/libbh2BodyComposition.so
    ~/.venvs/scale/bin/python -I tools/bodycomp_sweep.py --lib <path> -n 20000 --seed 3
    ~/.venvs/scale/bin/python -I tools/bodycomp_sweep.py --lib <path> --write-fixture

Exit status is 0 only if every case matched.
"""

import argparse
import importlib.util
import json
import os
import random
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(HERE)
PORT = os.path.join(REPO, "homeassistant", "custom_components", "cf577_scale", "bodycomp.py")
FIXTURE = os.path.join(REPO, "homeassistant", "tests", "fixtures", "bodycomp_vectors.json")
DUMP = 0x80  # bytes compared per buffer: more than the C ever writes (72 / 102 / 56)
SIZES = (72, 104, 56)  # bytes of A, B, C stored in the fixture (= bodycomp.SIZE_A/B/C)

PRODUCTS = (1, 4, 5, 6, 7)

# The measurement the real scale showed on its own screen (docs/protocol.md 5.4).
SCREEN_CASE = dict(sex="m", age=42, height_cm=172, weight_kg=97.15,
                   z20=[324.8, 344.3, 23.4, 239.0, 253.5], z100=[281.7, 302.5, 21.5, 205.7, 219.1],
                   product=5, trimming=1.0)


def load(path, name):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


class Oracle:
    """The vendor library, with the output buffers read back as raw bytes."""

    def __init__(self, lib_path):
        self.ref = load(os.path.join(HERE, "bodycomp_ref.py"), "bodycomp_ref")
        self.bc = self.ref.BodyComposition(lib_path)

    def run(self, case):
        bc = self.bc
        result = bc.run(sex=case["sex"], age=case["age"], height_cm=case["height_cm"],
                        weight_kg=case["weight_kg"], z20=case["z20"], z100=case["z100"],
                        product=case["product"], trimming=case["trimming"])
        uc = bc.lib.uc
        return (result["code"], bytes(uc.mem_read(bc.OUT_A, DUMP)), bytes(uc.mem_read(bc.OUT_B, DUMP)),
                bytes(uc.mem_read(bc.OUT_C, DUMP)))


def run_port(port, case):
    r = port.compute(**case)
    return (r.code, r.raw_a.ljust(DUMP, b"\0"), r.raw_b.ljust(DUMP, b"\0"), r.raw_c.ljust(DUMP, b"\0"))


def valid_case(rng, style):
    """A case inside every input range. `style` picks how the impedances are drawn."""
    if style == "plausible":  # a human: left/right similar, 100 kHz a bit below 20 kHz
        arm = rng.uniform(150, 650)
        leg = rng.uniform(130, 450)
        trunk = rng.uniform(8, 90)
        z20 = [arm, arm * rng.uniform(0.94, 1.06), trunk, leg, leg * rng.uniform(0.94, 1.06)]
        z100 = [z * rng.uniform(0.80, 0.95) for z in z20]
    else:  # independent uniform draws over the whole accepted range, edges included
        def limb():
            return rng.choice((100.0, 700.0)) if rng.random() < 0.05 else rng.uniform(100, 700)

        def trunk():
            return rng.choice((5.0, 100.0)) if rng.random() < 0.05 else rng.uniform(5, 100)

        z20 = [limb(), limb(), trunk(), limb(), limb()]
        z100 = [limb(), limb(), trunk(), limb(), limb()]
    clip = lambda v, lo, hi: round(min(max(v, lo), hi), 1)
    z20 = [clip(v, 5, 100) if i == 2 else clip(v, 100, 700) for i, v in enumerate(z20)]
    z100 = [clip(v, 5, 100) if i == 2 else clip(v, 100, 700) for i, v in enumerate(z100)]
    edge = rng.random() < 0.05
    return dict(
        sex=rng.choice("mf"),
        age=rng.choice((6, 99)) if edge else rng.randint(6, 99),
        height_cm=rng.choice((90, 220)) if edge else rng.randint(90, 220),
        weight_kg=rng.choice((10.0, 200.0)) if edge else round(rng.uniform(10, 200), rng.choice((1, 2))),
        z20=z20, z100=z100,
        product=rng.choice(PRODUCTS),
        trimming=1.0 if rng.random() < 0.8 else round(rng.uniform(0.9, 1.1), 3),
    )


def invalid_cases(rng):
    """Cases that trip each input check, alone and in combination, plus the unlisted product ids."""
    out = []

    def base():
        case = valid_case(rng, "plausible")
        case["trimming"] = 1.0
        return case

    def bad(note, **changes):
        case = base()
        for key, value in changes.items():
            if key.startswith(("z20_", "z100_")):
                name, index = key.split("_")
                case[name][int(index)] = value
            else:
                case[key] = value
        case["note"] = note
        out.append(case)

    for w in (9.9, 0.0, 200.1, 250.0, 5.0):
        bad("weight -> 3", weight_kg=w)
    for h in (89, 0, 221, 255):
        bad("height -> 2", height_cm=h)
    bad("weight and height -> 3", weight_kg=5.0, height_cm=50)
    for age in (5, 0, 100, 255):
        bad("age -> 1", age=age)
    for name in ("z20", "z100"):
        for value in (4.9, 0.0, 100.1, 500.0):
            bad("trunk -> 13", **{f"{name}_2": value})
        for index, code in ((4, 11), (3, 12), (1, 9), (0, 10)):
            for value in (99.9, 0.0, 700.1, 3000.0):
                bad(f"limb {index} -> {code}", **{f"{name}_{index}": value})
    for product in (8, 9, 100, 255):
        bad("product -> 15", product=product)
    # precedence: the last failing check in the C's order wins
    bad("age + trunk -> 13", age=3, z20_2=1.0)
    bad("trunk + left leg -> 11", z20_2=1.0, z100_4=50.0)
    bad("left leg + right leg -> 12", z20_4=50.0, z20_3=50.0)
    bad("right leg + left arm -> 9", z100_3=50.0, z100_1=50.0)
    bad("left arm + right arm -> 10", z20_1=50.0, z20_0=50.0)
    bad("everything + product -> 15", age=3, z20_0=50.0, z20_2=1.0, product=9)
    bad("age + product -> 15", age=120, product=200)
    # product ids the C accepts but has no trim table for
    for product in (0, 2, 3):
        case = base()
        case["product"] = product
        case["note"] = f"product {product}: accepted, no trim"
        out.append(case)
    return out


def diff(expected, got):
    """Human-readable list of differences between two (code, A, B, C) tuples."""
    out = []
    if expected[0] != got[0]:
        out.append(f"code: oracle {expected[0]} port {got[0]}")
    for name, e, g in zip("ABC", expected[1:], got[1:]):
        for off in range(len(e)):
            if e[off] != g[off]:
                out.append(f"{name}[0x{off:02x}]: oracle {e[off]} port {g[off]}")
    return out


def to_vector(case, expected, name=None):
    vector = {k: case[k] for k in ("sex", "age", "height_cm", "weight_kg", "z20", "z100", "product", "trimming")}
    if name or case.get("note"):
        vector["name"] = name or case["note"]
    vector["code"] = expected[0]
    for key, raw, size in zip(("a", "b", "c"), expected[1:], SIZES):
        assert not any(raw[size:]), "the oracle wrote past the documented buffer size"
        vector[key] = raw[:size].hex()
    return vector


def main():
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("--lib", required=True, help="path to libbh2BodyComposition.so")
    parser.add_argument("-n", type=int, default=4000, help="number of valid random cases (default 4000)")
    parser.add_argument("--seed", type=int, default=577)
    parser.add_argument("--write-fixture", action="store_true",
                        help=f"write ~200 oracle vectors to {os.path.relpath(FIXTURE, REPO)}")
    parser.add_argument("--show", type=int, default=10, help="mismatching cases to print")
    args = parser.parse_args()

    oracle = Oracle(os.path.expanduser(args.lib))
    port = load(PORT, "bodycomp")
    rng = random.Random(args.seed)

    cases = [dict(SCREEN_CASE, note="screen ground truth")]
    cases += [valid_case(rng, "plausible" if i % 2 else "uniform") for i in range(args.n)]
    n_valid = len(cases)
    cases += invalid_cases(rng)

    mismatches, codes, per_product, per_sex = [], {}, {}, {}
    results = []
    for i, case in enumerate(cases):
        inputs = {k: v for k, v in case.items() if k != "note"}
        expected = oracle.run(inputs)
        got = run_port(port, inputs)
        results.append(expected)
        codes[expected[0]] = codes.get(expected[0], 0) + 1
        if i < n_valid:
            per_product[case["product"]] = per_product.get(case["product"], 0) + 1
            per_sex[case["sex"]] = per_sex.get(case["sex"], 0) + 1
        if expected != got:
            mismatches.append((case, diff(expected, got)))

    print(f"{len(cases)} cases: {n_valid} drawn inside the input ranges, {len(cases) - n_valid} invalid/special")
    print(f"  valid draws by product: {dict(sorted(per_product.items()))}  by sex: {dict(sorted(per_sex.items()))}")
    print(f"  oracle return codes seen: {dict(sorted(codes.items()))}")
    print(f"  identical (code + {DUMP} bytes of each of A, B, C): {len(cases) - len(mismatches)}")
    print(f"  different: {len(mismatches)}")
    for case, differences in mismatches[:args.show]:
        print("  MISMATCH", json.dumps(case))
        for line in differences[:12]:
            print("     ", line)

    if args.write_fixture:
        if mismatches:
            print("not writing the fixture: the port does not match the oracle")
            return 1
        vectors = [to_vector(cases[0], results[0], "screen_ground_truth")]
        vectors += [to_vector(c, r) for c, r in zip(cases[1:161], results[1:161])]
        vectors += [to_vector(c, r) for c, r in zip(cases[n_valid:], results[n_valid:])]
        os.makedirs(os.path.dirname(FIXTURE), exist_ok=True)
        with open(FIXTURE, "w") as f:
            json.dump({
                "source": "libbh2BodyComposition.so Bh2GetBodyComposition270 under Unicorn (tools/bodycomp_sweep.py)",
                "buffer_bytes": dict(zip("abc", SIZES)),
                "vectors": vectors,
            }, f, indent=0)
            f.write("\n")
        print(f"wrote {len(vectors)} vectors to {FIXTURE}")
    return 1 if mismatches else 0


if __name__ == "__main__":
    sys.exit(main())
