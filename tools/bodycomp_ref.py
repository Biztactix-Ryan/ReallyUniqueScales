#!/usr/bin/env python3
"""Reference oracle for the CF577 body-composition algorithm: runs the vendor's own ARM64 core under emulation.

See docs/scale-cf577.md §5. The scale sends raw impedances; the numbers the app shows are computed on the
phone by BestHealth's `libbh*BodyComposition.so`. The licence check (`checkAuthorization`) lives only in the
JNI wrapper, so the core function `Bh2GetBodyComposition270` can be called directly with no key.

This loads that .so into a Unicorn ARM64 emulator and calls the core function. It exists to be the *reference*
a native Python port is checked against (`--selftest` compares the two over a sweep of inputs), and as a
working fallback until that port is exact.

The .so is vendor code and is NOT in this repo. Extract it from the app and pass its path:

    unzip -j config.arm64_v8a.apk 'lib/arm64-v8a/libbh2BodyComposition.so' -d /some/dir
    python3 -I tools/bodycomp_ref.py --lib /some/dir/libbh2BodyComposition.so \\
        --sex m --age 41 --height 185 --weight 95.0 \\
        --z20 520,515,48,300,302 --z100 455,450,42,265,266

Impedances are ohms, in the order right arm, left arm, trunk, right leg, left leg (§5.2). Pass `--encoded` if
the values are the raw encoded words straight off the scale rather than ohms.

Needs: python3 -m venv ~/.venvs/scale && ~/.venvs/scale/bin/pip install unicorn
"""

import argparse
import json
import os
import struct
import sys

try:
    from unicorn import Uc, UC_ARCH_ARM64, UC_MODE_LITTLE_ENDIAN, UC_PROT_ALL, UcError
    from unicorn.arm64_const import (
        UC_ARM64_REG_LR, UC_ARM64_REG_PC, UC_ARM64_REG_SP, UC_ARM64_REG_TPIDR_EL0,
        UC_ARM64_REG_W0, UC_ARM64_REG_X0, UC_ARM64_REG_X1, UC_ARM64_REG_X2, UC_ARM64_REG_X3,
    )
except ImportError:  # pragma: no cover - environment problem, explained to the user
    sys.exit("unicorn is not installed: ~/.venvs/scale/bin/pip install unicorn")

PAGE = 0x1000
BASE = 0x0040_0000      # where the .so is mapped
STUBS = 0x0030_0000     # imported functions land here (each just returns)
STUBS_ABS = STUBS + 0x800   # ...except abs(), which gets a real implementation
HEAP = 0x0020_0000      # argument structs
STACK = 0x7FF0_0000
STACK_SIZE = 0x40000
TLS = 0x0010_0000       # tpidr_el0 target (stack canary is read from +0x28)
RETURN_MAGIC = 0x0F00_0000

R_AARCH64_ABS64 = 257
R_AARCH64_GLOB_DAT = 1025
R_AARCH64_JUMP_SLOT = 1026
R_AARCH64_RELATIVE = 1027

# Output slot -> field name and scale, extracted from the JNI wrapper (docs/scale-cf577.md §5.3).
_FIELD_MAP = os.path.join(os.path.dirname(os.path.abspath(__file__)), "cf577-fields.json")
try:
    with open(_FIELD_MAP) as _f:
        FIELDS = json.load(_f)
except OSError:
    FIELDS = {}

# Segment order for the 10 impedances, as the core struct expects them (§5.2).
SEGMENTS = ("right_arm", "left_arm", "trunk", "right_leg", "left_leg")

# Error codes the core returns in w0 (§5.2); 0 means success.
ERRORS = {
    0: "ok",
    2: "height out of range (90-220 cm)",
    3: "weight out of range (10.0-200.0 kg)",
    1: "age out of range (6-99)",
    9: "right/left arm impedance out of range at one frequency",
    10: "right arm impedance out of range",
    11: "right leg impedance out of range",
    12: "left leg impedance out of range",
    13: "trunk impedance out of range (5-100 ohm)",
    15: "unknown product id",
}


def decode_impedance(word):
    """§5.1 Bh22DecodeImpedance: obfuscation with no key. Returns tenths of an ohm."""
    n = [(word >> (4 * i)) & 0xF for i in range(8)]
    a = (n[3] << 4) | n[1]
    b = n[5]
    c = (n[6] << 12) | (n[4] << 8) | (n[2] << 4) | n[0]
    return ((c - a * b) ^ a) & 0xFFFF


def encode_impedance(tenths):
    """Inverse of decode_impedance. Picks a=0, b=0 so the value passes through unchanged."""
    if not 0 <= tenths <= 0xFFFF:
        raise ValueError(f"impedance {tenths} out of range for encoding")
    # With a = 0 and b = 0: value = ((c - 0) ^ 0) = c, and c's nibbles are n6,n4,n2,n0.
    n0 = tenths & 0xF
    n2 = (tenths >> 4) & 0xF
    n4 = (tenths >> 8) & 0xF
    n6 = (tenths >> 12) & 0xF
    return (n6 << 24) | (n4 << 16) | (n2 << 8) | n0


class Library:
    """A stripped ARM64 .so mapped into Unicorn, with relocations applied and imports stubbed."""

    def __init__(self, path):
        self.data = open(path, "rb").read()
        if self.data[:4] != b"\x7fELF" or self.data[4] != 2:
            raise ValueError(f"{path}: not a 64-bit ELF")
        self.uc = Uc(UC_ARCH_ARM64, UC_MODE_LITTLE_ENDIAN)
        self._map_segments()
        self._read_dynamic()
        self._relocate()
        self._setup_runtime()

    # -- loading ----------------------------------------------------------

    def _map_segments(self):
        e_phoff = struct.unpack_from("<Q", self.data, 0x20)[0]
        e_phentsize, e_phnum = struct.unpack_from("<HH", self.data, 0x36)
        span = 0
        self.segments = []
        for i in range(e_phnum):
            o = e_phoff + i * e_phentsize
            p_type = struct.unpack_from("<I", self.data, o)[0]
            p_off, p_vaddr, _, p_filesz, p_memsz, _ = struct.unpack_from("<QQQQQQ", self.data, o + 8)
            if p_type == 1:  # PT_LOAD
                self.segments.append((p_off, p_vaddr, p_filesz, p_memsz))
                span = max(span, p_vaddr + p_memsz)
            elif p_type == 2:  # PT_DYNAMIC
                self.dynamic_vaddr = p_vaddr
        size = (span + PAGE - 1) & ~(PAGE - 1)
        self.uc.mem_map(BASE, size, UC_PROT_ALL)
        for p_off, p_vaddr, p_filesz, _ in self.segments:
            self.uc.mem_write(BASE + p_vaddr, self.data[p_off:p_off + p_filesz])
        self.size = size

    def _vaddr_to_off(self, vaddr):
        for p_off, p_vaddr, p_filesz, _ in self.segments:
            if p_vaddr <= vaddr < p_vaddr + p_filesz:
                return p_off + (vaddr - p_vaddr)
        raise ValueError(f"vaddr 0x{vaddr:x} is not in any loaded segment")

    def _read_dynamic(self):
        off = self._vaddr_to_off(self.dynamic_vaddr)
        self.dyn = {}
        while True:
            tag, val = struct.unpack_from("<Qq", self.data, off)
            off += 16
            if tag == 0:
                break
            self.dyn.setdefault(tag, val)

    def _sym(self, index):
        """(name, st_value, st_shndx) for a .dynsym index."""
        symtab, strtab = self.dyn.get(6), self.dyn.get(5)
        sym_off = self._vaddr_to_off(symtab) + index * 24
        st_name, _, _, st_shndx, st_value, _ = struct.unpack_from("<IBBHQQ", self.data, sym_off)
        str_off = self._vaddr_to_off(strtab)
        end = self.data.index(b"\x00", str_off + st_name)
        return self.data[str_off + st_name:end].decode("ascii", "replace"), st_value, st_shndx

    def _relocate(self):
        """Apply RELA relocations.

        Symbols this library defines itself resolve to their real addresses: the algorithm calls its own
        helpers (Bh22DecodeImpedance and friends) through the PLT, and stubbing those would silently turn
        them into identity functions. Only genuinely undefined imports get the stub.
        """
        self.uc.mem_map(STUBS, PAGE, UC_PROT_ALL)
        self.uc.mem_write(STUBS, b"\xc0\x03\x5f\xd6" * (PAGE // 4))  # ret, repeated
        # abs() is a libc import the core really depends on (the left/right balance levels): a bare `ret`
        # would make it the identity and every negative difference would read as "balanced".
        #   cmp w0, #0 ; cneg w0, w0, mi ; ret
        self.uc.mem_write(STUBS_ABS, struct.pack("<3I", 0x7100001F, 0x5A805400, 0xD65F03C0))
        self.stubbed = set()

        for rela_tag, size_tag in ((7, 8), (23, 2)):  # DT_RELA/DT_RELASZ, DT_JMPREL/DT_PLTRELSZ
            if rela_tag not in self.dyn or size_tag not in self.dyn:
                continue
            off = self._vaddr_to_off(self.dyn[rela_tag])
            for i in range(self.dyn[size_tag] // 24):
                r_offset, r_info, r_addend = struct.unpack_from("<QQq", self.data, off + i * 24)
                r_type = r_info & 0xFFFFFFFF
                sym_index = r_info >> 32
                if r_type == R_AARCH64_RELATIVE:
                    value = BASE + r_addend
                elif r_type in (R_AARCH64_GLOB_DAT, R_AARCH64_JUMP_SLOT, R_AARCH64_ABS64):
                    name, st_value, st_shndx = self._sym(sym_index)
                    if st_shndx != 0:
                        value = BASE + st_value + (r_addend if r_type == R_AARCH64_ABS64 else 0)
                    elif name == "abs":
                        value = STUBS_ABS
                    else:
                        value = STUBS  # a real import: "return immediately"
                        self.stubbed.add(name)
                else:
                    continue
                self.uc.mem_write(BASE + r_offset, struct.pack("<Q", value))

    def _setup_runtime(self):
        self.uc.mem_map(STACK - STACK_SIZE, STACK_SIZE, UC_PROT_ALL)
        self.uc.mem_map(HEAP, PAGE * 16, UC_PROT_ALL)
        self.uc.mem_map(TLS, PAGE, UC_PROT_ALL)
        self.uc.mem_map(RETURN_MAGIC & ~(PAGE - 1), PAGE, UC_PROT_ALL)
        # The compiler reads the stack canary from tpidr_el0 + 0x28.
        self.uc.reg_write(UC_ARM64_REG_TPIDR_EL0, TLS)
        self.uc.mem_write(TLS + 0x28, struct.pack("<Q", 0xDEADBEEFCAFEBABE))

    # -- symbols ----------------------------------------------------------

    def symbol(self, name):
        """Address of a function this library defines, from .dynsym."""
        if self.dyn.get(6) is None or self.dyn.get(5) is None:
            raise ValueError("no .dynsym")
        strsz = self.dyn.get(10, 0x10000)
        for i in range(20000):
            try:
                sym_name, st_value, st_shndx = self._sym(i)
            except (ValueError, IndexError, struct.error):
                break
            if sym_name == name and st_shndx != 0:
                return BASE + st_value
        raise KeyError(f"symbol {name!r} not found")

    # -- calling ----------------------------------------------------------

    def call(self, addr, args, timeout_s=10):
        uc = self.uc
        uc.reg_write(UC_ARM64_REG_SP, STACK - 0x1000)
        uc.reg_write(UC_ARM64_REG_LR, RETURN_MAGIC)
        for reg, value in zip((UC_ARM64_REG_X0, UC_ARM64_REG_X1, UC_ARM64_REG_X2, UC_ARM64_REG_X3), args):
            uc.reg_write(reg, value)
        uc.emu_start(addr, RETURN_MAGIC, timeout=timeout_s * 1_000_000)
        return uc.reg_read(UC_ARM64_REG_W0)


class BodyComposition:
    """Calls Bh2GetBodyComposition270 (§5.2-5.3)."""

    IN = HEAP                  # input struct, 72 bytes
    OUT_A = HEAP + 0x100       # param_2: 104 bytes of int16
    OUT_B = HEAP + 0x200       # param_3: 56 bytes
    OUT_C = HEAP + 0x300       # param_4
    CORE = "Bh2GetBodyComposition270"

    def __init__(self, path):
        self.lib = Library(path)
        self.addr = self.lib.symbol(self.CORE)

    def run(self, *, sex, age, height_cm, weight_kg, z20, z100, product=1, trimming=1.0,
            is_home=True, enhanced_repeat=False, encoded=False):
        """z20/z100: 5 values each, ohms (or encoded words if encoded=True), in SEGMENTS order."""
        if len(z20) != 5 or len(z100) != 5:
            raise ValueError("z20 and z100 each need 5 values (right arm, left arm, trunk, right leg, left leg)")

        flags = 0
        if sex == "m":
            flags |= 1 << 6
        if is_home:
            flags |= 1 << 5
        if enhanced_repeat:
            flags |= 1 << 4

        buf = bytearray(72)
        buf[0] = product
        struct.pack_into("<f", buf, 4, trimming)
        buf[8] = flags
        buf[9] = int(height_cm)
        buf[10] = int(age)
        struct.pack_into("<H", buf, 0xC, int(round(weight_kg * 10)))
        words = list(z20) + list(z100)
        for i, value in enumerate(words):
            word = int(value) if encoded else encode_impedance(int(round(float(value) * 10)))
            struct.pack_into("<I", buf, 0x10 + 4 * i, word)

        uc = self.lib.uc
        uc.mem_write(self.IN, bytes(buf))
        for addr, size in ((self.OUT_A, 0x100), (self.OUT_B, 0x100), (self.OUT_C, 0x100)):
            uc.mem_write(addr, b"\x00" * size)

        code = self.lib.call(self.addr, (self.IN, self.OUT_A, self.OUT_B, self.OUT_C)) & 0xFF

        raw = {
            "A": list(struct.unpack_from("<64h", uc.mem_read(self.OUT_A, 128))),
            "B": list(struct.unpack_from("<64h", uc.mem_read(self.OUT_B, 128))),
            "C": list(struct.unpack_from("<64h", uc.mem_read(self.OUT_C, 128))),
        }
        after = uc.mem_read(self.IN, 72)
        calibrated = {
            f"{name}_{freq}": struct.unpack_from("<I", after, 0x10 + 4 * (i + off))[0] / 10.0
            for off, freq in ((0, "20khz"), (5, "100khz"))
            for i, name in enumerate(SEGMENTS)
        }

        # Named outputs, from the slot map extracted from the JNI wrapper (see docs §5.3).
        # Where extraction gave the same name to several slots the lowest slot is the value
        # (the others are its ListMin/ListMax); those names are reported in "ambiguous".
        values, claimed, ambiguous = {}, {}, set()
        for slot in sorted(FIELDS, key=lambda s: (s[0], int(s[2:-1]))):
            meta = FIELDS[slot]
            buf, idx = slot[0], int(slot[2:-1])
            if idx >= len(raw[buf]):
                continue
            name = meta["field"]
            if name in claimed:
                ambiguous.add(name)
                continue
            claimed[name] = slot
            v = raw[buf][idx]
            values[name] = v / meta["div"] if meta["div"] != 1 else v

        return {
            "code": code,
            "status": ERRORS.get(code, f"error {code}"),
            "ok": code == 0,
            "weight_kg": raw["A"][0] / 10.0,
            "total_body_water_kg": raw["A"][3] / 10.0,
            "fat_mass_kg": raw["A"][6] / 10.0,
            "fat_free_mass_kg": raw["A"][15] / 10.0,
            "bmi": raw["B"][8] / 10.0,
            "ideal_weight_kg": raw["B"][18] / 10.0,
            "impedances_calibrated_ohm": calibrated,
            "fields": values,
            "fields_ambiguous": sorted(ambiguous),
            "raw": raw,
        }


def selftest(lib_path):
    """Sweep inputs and check the algorithm's internal identities hold (docs §5.3)."""
    import itertools, random
    bc = BodyComposition(lib_path)
    random.seed(7)
    cases, failures, skipped = 0, [], 0
    for sex, age, height, weight in itertools.product(("m", "f"), (18, 41, 70), (160, 185, 200), (55.0, 95.0, 140.0)):
        for _ in range(3):
            arm = random.uniform(150, 650)
            leg = random.uniform(150, 450)
            trunk = random.uniform(12, 90)
            z20 = [arm, arm * random.uniform(0.97, 1.03), trunk, leg, leg * random.uniform(0.97, 1.03)]
            z100 = [z * random.uniform(0.82, 0.92) for z in z20]
            r = bc.run(sex=sex, age=age, height_cm=height, weight_kg=weight, z20=z20, z100=z100)
            cases += 1
            if not r["ok"]:
                skipped += 1
                continue
            f, tag = r["fields"], f"{sex} age{age} h{height} w{weight}"
            def near(a, b, tol=0.15):
                return abs(a - b) <= tol
            checks = [
                ("bmi == weight/h^2", near(r["bmi"], weight / (height / 100.0) ** 2)),
                # FFM = water/0.733, capped at 97% of weight (§5.3 step 6).
                ("ffm == min(water/0.733, 0.97*weight)",
                 near(f["bhBodyFatFreeMassKg"], min(f["bhWaterKg"] / 0.733, 0.97 * weight))),
                # Water itself is clamped to 25%-72.5% of weight.
                ("water within 25%-72.5% of weight",
                 0.25 * weight - 0.15 <= f["bhWaterKg"] <= 0.725 * weight + 0.15),
                ("fat == weight - ffm", near(f["bhBodyFatKg"], weight - f["bhBodyFatFreeMassKg"])),
                ("water+protein+mineral == ffm",
                 near(f["bhWaterKg"] + f["bhProteinKg"] + f["bhMineralKg"], f["bhBodyFatFreeMassKg"], 0.2)),
                ("icw+ecw == water", near(f["bhWaterICWKg"] + f["bhWaterECWKg"], f["bhWaterKg"], 0.2)),
                ("fat rate == fat/weight*100", near(f["bhBodyFatRate"], f["bhBodyFatKg"] / weight * 100, 0.2)),
                ("ideal == (22|21)*h^2",
                 near(r["ideal_weight_kg"], (22 if sex == "m" else 21) * (height / 100.0) ** 2, 0.2)),
            ]
            for name, ok in checks:
                if not ok:
                    failures.append(f"{tag}: {name}")
    print(f"{cases} cases, {skipped} rejected by input validation, {len(failures)} identity failures")
    for x in failures[:10]:
        print("  FAIL", x)
    return 1 if failures else 0


def parse_list(text, name):
    parts = [p for p in text.replace(",", " ").split() if p]
    if len(parts) != 5:
        sys.exit(f"--{name} needs 5 comma-separated values (right arm, left arm, trunk, right leg, left leg)")
    return [float(p) for p in parts]


def main():
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0],
                                     formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--lib", required=True, help="path to libbh2BodyComposition.so (not in this repo)")
    parser.add_argument("--selftest", action="store_true", help="sweep inputs and check internal identities")
    parser.add_argument("--sex", choices=("m", "f"))
    parser.add_argument("--age", type=int)
    parser.add_argument("--height", type=float, help="cm")
    parser.add_argument("--weight", type=float, help="kg")
    parser.add_argument("--z20", help="5 impedances at 20 kHz: RA,LA,trunk,RL,LL")
    parser.add_argument("--z100", help="5 impedances at 100 kHz")
    parser.add_argument("--product", type=int, default=5,
                        help="5 = CF577_2 (default; matches the unit tested, firmware 127.305.303.520), 1 = CF577")
    parser.add_argument("--trimming", type=float, default=1.0)
    parser.add_argument("--encoded", action="store_true", help="z values are raw encoded words, not ohms")
    parser.add_argument("--raw", action="store_true", help="include the full output slots")
    parser.add_argument("--all-fields", action="store_true", help="print every named output field")
    args = parser.parse_args()

    if args.selftest:
        return selftest(args.lib)
    missing = [n for n in ("sex", "age", "height", "weight", "z20", "z100") if getattr(args, n) is None]
    if missing:
        parser.error("missing required arguments: " + ", ".join("--" + m for m in missing))

    bc = BodyComposition(args.lib)
    try:
        result = bc.run(sex=args.sex, age=args.age, height_cm=args.height, weight_kg=args.weight,
                        z20=parse_list(args.z20, "z20"), z100=parse_list(args.z100, "z100"),
                        product=args.product, trimming=args.trimming, encoded=args.encoded)
    except UcError as e:
        sys.exit(f"emulation failed: {e}")
    if not args.raw:
        result.pop("raw")
    if not args.all_fields:
        result.pop("fields")
        result.pop("fields_ambiguous")
    print(json.dumps(result, indent=2))
    return 0 if result["ok"] else 1


if __name__ == "__main__":
    sys.exit(main())
