#!/usr/bin/env python3
"""Host-side tests for cpu6asm and (if dotnet is available) the emulator's MULU/DIVU.

  python3 scripts/test_cpu6asm.py
"""
import os, re, shutil, subprocess, sys, tempfile, unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
from cpu6asm import Asm, AsmError

ROOT = Path(__file__).parent.parent


class AsmTests(unittest.TestCase):
    def test_short_branch(self):
        a = Asm(0x100); a.label("t").bz("t")
        self.assertEqual(a.bytes(), bytes([0x14, 0xFE]))

    def test_branch_relaxes_when_far(self):
        a = Asm(0x100)
        a.bz("far").ds(200).label("far").hlt()
        out = a.bytes()
        self.assertEqual(out[:3], bytes([0x15, 3, 0x71]))      # BNZ +3 ; JMP far
        target = (out[3] << 8) | out[4]
        self.assertEqual(target, a.labels["far"])
        self.assertEqual(out[target - 0x100], 0x00)            # lands on HLT

    def test_backward_far_branch_and_jmp_jsr(self):
        a = Asm(0x100)
        a.label("top").ds(300).jmp("top").jsr("top").bl("top")
        out = a.bytes()
        self.assertEqual(out[300], 0x71)                  # jmp -> jmp abs
        self.assertEqual(out[303], 0x79)                  # jsr -> jsr abs
        self.assertEqual(out[306], 0x11)                  # bl -> bnc over jmp abs
        self.assertEqual(out[307], 3)

    def test_relaxation_cascades(self):
        # The first branch fits while the second is short; the second must relax
        # (far target), which pushes "x" out of the first branch's range.
        a = Asm(0)
        a.bz("x").ds(123).bz("far").label("x").ds(200).label("far").hlt()
        out = a.bytes()
        self.assertEqual(out[0], 0x15)                         # first branch relaxed (BNZ over JMP)
        self.assertEqual(out[2], 0x71)

    def test_symbol_offsets(self):
        a = Asm(0x100)
        a.ldb_i("t-2").label("t").hlt()
        self.assertEqual(a.bytes(), bytes([0xD0, 0x01, 0x01, 0x00]))

    def test_symbols_and_vars(self):
        a = Asm(0x200).vars_at(0x2400)
        self.assertEqual(a.var("V1"), 0x2400)
        self.assertEqual(a.var("V2", 4), 0x2402)
        a.equ("K", 0x1234)
        a.lda_d("V2").ldb_i("K").lda_label("end").label("end")
        self.assertEqual(a.bytes(), bytes([0x91, 0x24, 0x02, 0xD0, 0x12, 0x34, 0x90, 0x02, 0x09]))

    def test_errors(self):
        with self.assertRaises(AsmError):
            Asm(0).jmp_abs("nowhere").bytes()
        with self.assertRaises(AsmError):
            Asm(0).label("a").label("a")

    def test_data_directives(self):
        a = Asm(0x10)
        a.db(1, 2).dw(0xABCD).asciz("hi").align(4, 0xEE).db(b"\x07")
        self.assertEqual(a.bytes(), bytes([1, 2, 0xAB, 0xCD, 0x68, 0x69, 0, 0xEE, 7]))

    def test_register_encodings(self):
        a = Asm(0)
        a.mulu("A", "B").divu("A", "B").xfr("A", "Z").inr("Z", 16).dcrb("BL").push("AL", 2).pop("AL", 2)
        self.assertEqual(a.bytes(), bytes([0x77, 0x02, 0x78, 0x02, 0x55, 0x08, 0x30, 0x8F, 0x21, 0x30, 0x7E, 0x11, 0x7F, 0x11]))

    def test_indexed_encodings(self):
        a = Asm(0)
        a.ldab_x("Z", "+").stab_x("Y", "+").ldab_x("Z", disp=5).lda_x("Y", "-", 2, indirect=True)
        self.assertEqual(a.bytes(), bytes([0x85, 0x81, 0xA5, 0x61, 0x85, 0x88, 5, 0x95, 0x6E, 2]))
        self.assertEqual(Asm(0).ldab_zinc().bytes(), bytes([0x85, 0x81]))

    def test_compare_helpers(self):
        self.assertEqual(Asm(0).cmp_al(0x0D).bytes(), bytes([0xC0, 0x0D, 0x49]))
        self.assertEqual(Asm(0).cmp_ax(0x1234).bytes(), bytes([0xD0, 0x12, 0x34, 0x59]))

    def test_listing_and_symbols(self):
        a = Asm(0x100)
        a.label("start").nop().bz("start")
        self.assertIn("start:", a.listing())
        self.assertEqual(a.symbols(), [(0x100, "start")])

    def test_asm_export_basic(self):
        a = Asm(0x5000).vars_at(0x2400)
        a.var("COUNT")
        a.lda_label("msg").xaz().ldbb_i(2).svc(0x40)
        a.label("done").rsr()
        a.label("msg").asciz("HELLO" + chr(13) + chr(10))
        text = a.asm("demo")
        self.assertIn("COUNT     EQU", text)
        self.assertIn("LDA= msg", text)
        self.assertIn("SVC X'40'", text)
        self.assertIn("done      RSR", text)
        self.assertIn("DB 'HELLO',X'0D',X'0A',0", text)

    def test_asm_export_long_branch_and_ds(self):
        a = Asm(0x1000)
        a.bz("far").ds(200, 0)
        a.label("far").hlt()
        text = a.asm()
        self.assertIn("BZ far  ; long form", text)
        self.assertIn("DS 200", text)
        self.assertIn("far       HLT", text)

    def test_asm_export_mul_div_forms(self):
        a = Asm(0x100)
        a.mulu("B", "A").div_imm(6, "A").mul_mem("COUNT", "A")
        a.equ("COUNT", 0x2400)
        text = a.asm()
        self.assertIn("MUL B,A", text)
        self.assertIn("DIV= 6,A", text)
        self.assertIn("MUL/ COUNT,A", text)


@unittest.skipUnless(shutil.which("dotnet"), "dotnet not available")
class EmuTests(unittest.TestCase):
    @staticmethod
    def run_prog(build, extra=(), address=0x100):
        a = Asm(address); build(a); a.hlt()
        with tempfile.NamedTemporaryFile(suffix=".bin", delete=False) as f:
            f.write(a.bytes())
        env = dict(os.environ, DOTNET_ROLL_FORWARD="Major")
        addr = f"{address:04X}"
        out = subprocess.run(["dotnet", "run", "--project", str(ROOT), "--", "--load", f.name, addr,
                              "--pc", addr, "--run", "--regs", "--max", "1000", *extra],
                             capture_output=True, text=True, env=env).stdout
        os.unlink(f.name)
        regs = dict(re.findall(r"\b([A-Z]{2})=([0-9A-F]{4})", out))
        return {k: int(v, 16) for k, v in regs.items()}, out

    # Expected values follow the Centurion optest07.asm comments for MUL (0x77) and DIV (0x78).
    def regs(self, build, extra=()):
        r, out = self.run_prog(build, extra)
        return r, re.search(r"FLAGS=(\S+)", out).group(1)

    def test_add_and_sub_replace_fault_with_signed_overflow(self):
        def prog(a):
            a.lda_i(0x7FFF).ldb_i(1).raw(0x58)
            a.raw(0x6F).u16(0x3000)
            a.lda_i(0x80).ldb_i(1).raw(0x49)
            a.raw(0x6F).u16(0x3001)
            a.lda_i(2).ldb_i(1).raw(0x58)
        regs, out = self.run_prog(prog, ("--sense", "F", "--dump", "3000", "2"))
        self.assertEqual(regs["BX"], 3)
        self.assertIn("3000: 60 30", out)
        self.assertIn("FLAGS=----", out)

    def test_store_word_updates_sign_and_zero(self):
        def prog(a):
            # STB relative to PC, followed by the same BZ as the CENTOS kernel.
            a.ldb_i(0xB2C3).lda_i(0).raw(0x06, 0xF3, 0x20)
            a.bz("done").lda_i(1).label("done")
        regs, _ = self.regs(prog)
        self.assertEqual(regs["AX"], 1)
        _, flags = self.regs(lambda a: a.ldb_i(0xB2C3).lda_i(0).raw(0x06, 0xF3, 0x20))
        self.assertEqual(flags, "C-N-")

    def test_arithmetic_right_shift_updates_link_and_preserves_fault(self):
        regs, flags = self.regs(lambda a: a.ldb_i(0xF022).raw(0x02, 0x24, 0x31))
        self.assertEqual((regs["BX"], flags), (0xF008, "CI--"))
        regs, flags = self.regs(lambda a: a.ldb_i(0x8001).raw(0x06, 0x34, 0x21))
        self.assertEqual((regs["BX"], flags), (0xE000, "--N-"))

    def test_accumulator_shifts_set_fresh_link_and_keep_right_shift_sign(self):
        regs, flags = self.regs(lambda a: a.raw(0x06, 0x02).lda_i(0).raw(0x2D))
        self.assertEqual((regs["AX"], flags), (0, "---Z"))
        regs, flags = self.regs(lambda a: a.raw(0x02).lda_i(0x80).raw(0x2C))
        self.assertEqual((regs["AX"], flags), (0xC0, "-IN-"))

    def test_increment_and_decrement_preserve_link(self):
        regs, flags = self.regs(lambda a: a.lda_i(2).raw(0x07, 0x21, 0x10))
        self.assertEqual((regs["AX"], flags), (1, "----"))
        regs, flags = self.regs(lambda a: a.lda_i(0).raw(0x06, 0x21, 0x10))
        self.assertEqual((regs["AX"], flags), (0xFF, "C-N-"))

    def test_increment_immediate_detects_overflow_for_the_whole_adjustment(self):
        regs, flags = self.regs(lambda a: a.lda_i(0x7FF0).raw(0x07, 0x30, 0x0F))
        self.assertEqual((regs["AX"], flags), (0x8000, "-IN-"))

    def test_invert_with_immediate_adds_the_encoded_value(self):
        regs, flags = self.regs(lambda a: a.lda_i(0xFFF1).raw(0x33, 0x02))
        self.assertEqual((regs["AX"], flags), (0x0010, "----"))
        regs, flags = self.regs(lambda a: a.lda_i(0).raw(0x23, 0x12))
        self.assertEqual((regs["AX"], flags), (1, "C---"))

    def test_mux_terminal_status_addresses(self):
        regs, _ = self.regs(lambda a: a.ldab_d(0xF200).ldbb_d(0xF202))
        self.assertEqual((regs["AX"], regs["BX"]), (0x22, 0x22))
        regs, _ = self.regs(lambda a: a.ldab_d(0xF208))
        self.assertEqual(regs["AX"], 0)

    def test_mux_transmit_interrupt_restores_interrupted_context(self):
        def prog(a):
            a.lda_label("irq").raw(0xD7, 0x6E)
            a.lda_i(0x0030).raw(0xD7, 0x6C)
            a.ldab_i(6).stab_d(0xF20A).stab_d(0xF20E)
            a.ldab_i(2).stab_d(0xF20C).raw(0x06).lda_i(0).raw(0x04)
            a.bz("resumed").hlt()
            a.label("resumed").lda_d(0x3000).ldbb_d(0xF20F).hlt()
            a.label("irq").lda_i(0).ldab_d(0xF20F).sta_d(0x3000).raw(0x0A)
        regs, out = self.run_prog(prog)
        self.assertEqual((regs["AX"], regs["BX"]), (3, 0xFF))
        self.assertIn("IPL=0", out)

    def test_branch_on_interrupt_enable_is_independent_of_fault(self):
        def prog(a):
            a.lda_i(0).raw(0x02, 0x05, 0x1E, 0x04)
            a.raw(0x03, 0x04, 0x1E, 0x01).hlt()
            a.lda_i(1)
        regs, _ = self.regs(prog)
        self.assertEqual(regs["AX"], 1)

    def test_supervisor_call_packs_context_and_returns_handler_flags(self):
        def prog(a):
            a.ldab_i(0x71).stab_d(0x0100).lda_label("handler").sta_d(0x0101)
            a.lda_i(0x3200).raw(0x5F, 0x60, 0x12, 0x34)
            a.raw(0x06, 0x02).lda_i(0x8000).raw(0x66, 0x41).hlt()
            a.label("handler").raw(0x95, 0xA8, 3).sta_d(0x4000)
            a.lda_i(0x8000).raw(0x0F)
        regs, out = self.run_prog(prog, ("--bare-metal", "--dump", "4000", "2"), address=0x2000)
        self.assertEqual((regs["RT"], regs["SP"]), (0x1234, 0x3200))
        self.assertIn("FLAGS=--N-", out)
        self.assertIn("4000: 05 70", out)

    def test_or_memory_block(self):
        def prog(a):
            a.lda_i(0x8001).sta_d(0x3000).lda_i(0x3000)
            a.raw(0x47, 0x6D, 0x01, 0x04, 0x0A, 0x00, 0x00)
        _, out = self.run_prog(prog, ("--dump", "3000", "2"))
        self.assertIn("3000: 84 0B", out)
        self.assertIn("FLAGS=--N-", out)

    def test_or_memory_block_length_from_al(self):
        def prog(a):
            a.lda_i(0x8001).sta_d(0x3000).lda_i(0x3000).xay().lda_i(1)
            a.raw(0x67, 0x6D, 0x04, 0x0A, 0x60, 0x00)
        _, out = self.run_prog(prog, ("--dump", "3000", "2"))
        self.assertIn("3000: 84 0B", out)
        self.assertIn("FLAGS=--N-", out)

    def test_move_through_terminator(self):
        def prog(a):
            a.lda_i(0x2180).sta_d(0x3000).ldab_i(0xAE).stab_d(0x3002)
            a.raw(0x47, 0x20, 0x04, 0xAE).u16(0x3000).u16(0x4000)
        regs, out = self.run_prog(prog, ("--dump", "4000", "4"))
        self.assertEqual((regs["DX"], regs["EX"]), (0x3002, 0x4002))
        self.assertIn("4000: 21 80 AE 00", out)

    def test_move_without_terminator_sets_fault(self):
        def prog(a):
            a.lda_i(0x2180).sta_d(0x3000).lda_i(0xAE01)
            a.raw(0x67, 0x20).u16(0x3000).u16(0x4000)
        regs, out = self.run_prog(prog, ("--dump", "4000", "4"))
        self.assertEqual((regs["DX"], regs["EX"]), (0x3002, 0x4002))
        self.assertIn("FLAGS=-IN-", out)
        self.assertIn("4000: 21 80 00 00", out)

    def test_compare_strings_folds_letters_and_stops_at_terminator(self):
        def prog(a):
            a.lda_i(0x21E7).raw(0x06, 0x02, 0x67, 0x10).u16("first").u16("second").hlt()
            a.label("first").raw(0xE1, ord('!'), ord('X'))
            a.label("second").raw(0xC1, 0xA1, ord('Y'))
        asm = Asm(0x100)
        prog(asm)
        regs, flags = self.regs(prog)
        self.assertEqual(regs["AX"], 0x21E7)
        self.assertEqual((regs["DX"], regs["EX"]), (asm.labels["first"] + 2, asm.labels["second"] + 2))
        self.assertEqual(flags, "C--Z")

    def test_and_blocks_combines_bytes_and_preserves_link_and_fault(self):
        def prog(a):
            a.lda_i(0x80AA).sta_d(0x3000).lda_i(0x1234).xay().xaz()
            a.raw(0x06, 0x02)
            a.raw(0x47, 0x5C, 1, 0xFF, 0).u16(0x3000)
        regs, out = self.run_prog(prog, ("--dump", "3000", "2"))
        self.assertEqual((regs["DX"], regs["EX"]), (0x1234, 0x1234))
        self.assertIn("3000: 80 00", out)
        self.assertIn("FLAGS=CIN-", out)

    def test_compare_blocks_orders_unsigned_destination_against_source(self):
        def prog(a, value):
            a.lda_i(value).sta_d(0x3000).raw(0x06, 0x02)
            a.raw(0x47, 0x8C, 0x01, 0x00, 0x80).u16(0x3000)
        for dest, expected in [(0x00FF, "CI--"), (0x0000, "CIN-"), (0x0080, "CI-Z")]:
            _, flags = self.regs(lambda a: prog(a, dest))
            self.assertEqual(flags, expected)

    def test_cvx_loads_and_relocates_a_binary_record(self):
        def prog(a):
            a.lda_i(0x4000).sta_d(0x3000)
            a.raw(0x47, 0x00).u16(0x3000).u16("data")
            a.raw(0x47, 0x00).u16(0x3000).u16("fixup").hlt()
            a.label("data").raw(0x00, 0x02, 0x00, 0x10, 0x12, 0x34, 0xA8)
            a.label("fixup").raw(0xFF, 0x02, 0x00, 0x10, 0x00, 0x10, 0xDF)
        regs, out = self.run_prog(prog, ("--dump", "4010", "2"))
        self.assertEqual(regs["AX"], 0x4010)
        self.assertIn("4010: D2 24", out)
        self.assertIn("FLAGS=----", out)

    def test_cvx_bad_checksum_preserves_z_register(self):
        def prog(a):
            a.lda_i(0x4000).sta_d(0x3000).lda_i(0x4321).xaz()
            a.raw(0x47, 0x00).u16(0x3000).u16("data").hlt()
            a.label("data").raw(0x00, 0x01, 0x00, 0x10, 0x12, 0x00)
        regs, out = self.run_prog(prog, ("--dump", "4010", "1"))
        self.assertEqual(regs["EX"], 0x4321)
        self.assertIn("4010: 12", out)
        self.assertIn("FLAGS=-I-Z", out)

    def test_load_and_store_cpu6_status_use_one_byte(self):
        def prog(a):
            a.lda_i(0xAFFF).sta_d(0x3000).lda_i(0xABCD).ldb_i(0x1234)
            a.raw(0x6E).u16(0x3000).raw(0x6F).u16(0x3001)
        regs, out = self.run_prog(prog, ("--sense", "A", "--dump", "3000", "3"))
        self.assertEqual((regs["AX"], regs["BX"], regs["RT"]), (0xABCD, 0x1234, 0))
        self.assertIn("FLAGS=-I-Z", out)
        self.assertIn("3000: AF A5 00", out)

    def test_branch_on_front_panel_switch(self):
        def prog(a):
            a.lda_i(0).raw(0x1B, 0x03).lda_i(1)
        off, _ = self.regs(prog, ("--sense", "0"))
        on, _ = self.regs(prog, ("--sense", "A"))
        self.assertEqual((off["AX"], on["AX"]), (1, 0))

    def test_interlevel_registers_bypass_page_zero_mapping(self):
        def prog(a):
            a.ldab_i(0x16).stab_d(0xB020).ldab_i(0).stab_d(0xB021)
            a.lda_i(0x1234).raw(0xD7, 0x64)
            a.raw(0x2E, 0x2C, 0, 0xB0, 0x20).raw(0xE6, 0x64).xay()
            a.lda_i(0x5678).raw(0xD7, 0x64)
            a.raw(0x2E, 0x2C, 0, 0xB0, 0x21).raw(0xE6, 0x64)
        regs, _ = self.run_prog(prog, address=0x2000)
        self.assertEqual((regs["DX"], regs["AX"]), (0x1234, 0x5678))

    def test_hawk_drive_status_reports_the_selected_platter_write_enable(self):
        def prog(a):
            a.ldab_i(1).stab_d(0xF143)
            a.ldab_i(0).stab_d(0xF140).ldab_d(0xF145).stab_d(0x3000)
            a.ldab_i(1).stab_d(0xF140).ldab_d(0xF145).stab_d(0x3001)
            a.ldab_i(2).stab_d(0xF143).ldab_d(0xF145).stab_d(0x3002)
        with tempfile.TemporaryDirectory() as directory:
            image = Path(directory) / "hawk.img"
            image.write_bytes(bytes(512))
            _, out = self.run_prog(prog, ("--hawk0", str(image), "--hawk1", str(image), "--dump", "3000", "3"))
        status = bytes.fromhex(re.search(r"^3000: (.*)$", out, re.M).group(1))
        self.assertEqual([value & 0x40 for value in status], [0x40, 0, 0x40])

    def test_hawk_dma_uses_its_own_map_across_a_page_boundary(self):
        def prog(a):
            a.ldab_i(0x0A).stab_d(0x4000).ldab_i(0x12).stab_d(0x4001)
            a.raw(0x2E, 0x2C, 0x42, 0x40, 0x00)
            a.raw(0x2E, 0x2C, 0x4A, 0x40, 0x01)
            a.lda_i(0x47FF).dma_sad_a().lda_i(0xFFFB).dma_sct_a()
            a.ldb_i(0x120A).raw(0x2F, 0x28).dma_sdv_0().dma_eab()
            a.ldab_i(0).stab_d(0xF148)
        with tempfile.TemporaryDirectory() as directory:
            image = Path(directory) / "hawk.img"
            image.write_bytes(bytes.fromhex("11 22 33 44") + bytes(508))
            _, out = self.run_prog(prog, ("--hawk", str(image), "--dump", "57FF", "2",
                                         "--dump", "9000", "3", "--dump", "47FF", "2"))
        self.assertIn("57FF: 11 00", out)
        self.assertIn("9000: 22 33 44", out)
        self.assertIn("47FF: 00 00", out)

    def test_hawk_verify_consumes_dma_and_leaves_both_copies_unchanged(self):
        def prog(a):
            a.lda_i(0x1122).sta_d(0x3000)
            a.lda_i(0x3000).dma_sad_a().lda_i(0xFFFD).dma_sct_a()
            a.dma_sdv_0().dma_eab().ldab_i(4).stab_d(0xF148)
            a.ldab_d(0xF144).stab_d(0x4000)
            a.raw(0x2F, 0x03, 0x2F, 0x21)
        with tempfile.TemporaryDirectory() as directory:
            image = Path(directory) / "hawk.img"
            for data, status in ((b"\x11\x22", "00"), (b"\x11\x33", "40")):
                original = data + bytes(510)
                image.write_bytes(original)
                regs, out = self.run_prog(prog, ("--hawk", str(image), "--dump", "4000", "1",
                                                 "--dump", "3000", "2"))
                self.assertEqual((regs["AX"], regs["BX"]), (0xFFFF, 0x3002))
                self.assertIn(f"4000: {status}", out)
                self.assertIn("3000: 11 22", out)
                self.assertEqual(image.read_bytes(), original)

    def test_hawk_dma_completion_interrupt_and_registers(self):
        def prog(a):
            a.lda_label("irq").raw(0xD7, 0x2E)
            a.lda_i(0x3000).dma_sad_a().lda_i(0xFFFB).dma_sct_a()
            a.dma_sdv_0().dma_eab().ldab_i(0).stab_d(0xF14E).stab_d(0xF148)
            a.raw(0x04, 0x2F, 0x03, 0x2F, 0x21).hlt()
            a.label("irq").ldab_i(1).stab_d(0x4000).stab_d(0xF14F).raw(0x0A)
        with tempfile.TemporaryDirectory() as directory:
            image = Path(directory) / "hawk.img"
            image.write_bytes(bytes.fromhex("11 22 33 44") + bytes(508))
            regs, out = self.run_prog(prog, ("--hawk", str(image), "--dump", "4000", "1"))
        self.assertEqual((regs["AX"], regs["BX"]), (0xFFFF, 0x3004))
        self.assertIn("4000: 01", out)
        self.assertIn("IPL=0", out)

    def test_bad_page_write_traps_after_the_bus_write(self):
        def prog(a):
            a.lda_label("abort").raw(0xD7, 0xFE)
            a.ldab_i(0x8A).stab_d(0x3000).raw(0x2E, 0x2C, 0x40, 0x30, 0)
            a.ldab_i(0x6A).stab_d(0x4000)
            a.lda_i(0).ldab_d(0x5000).hlt()
            a.label("abort").stab_d(0x6000).raw(0x0A)
        regs, out = self.run_prog(prog, ("--dump", "6000", "1"))
        self.assertEqual(regs["AX"], 0x6A)
        self.assertIn("6000: 02", out)
        self.assertIn("IPL=0", out)

    def test_ram_parity_fault_traps_before_updating_the_destination(self):
        def prog(a):
            a.lda_label("abort").raw(0xD7, 0xFE)
            a.raw(0xA6).ldab_i(0x37).stab_d(0xB001).raw(0x96)  # SEP, write, SOP
            a.raw(0x86).ldab_d(0xB001).stab_d(0xB003)           # DPE accepts the byte
            a.raw(0x76).ldab_i(0x53).ldab_d(0xB001)             # EPE traps on the same byte
            a.stab_d(0xB004)
            a.ldab_i(0x37).stab_d(0xB001).ldab_d(0xB001).hlt()  # SOP rewrites good parity
            a.label("abort").stab_d(0xB002).raw(0x0A)
        regs, out = self.run_prog(prog, ("--dump", "B002", "3"))
        self.assertEqual(regs["AX"] & 0xFF, 0x37)
        self.assertIn("B002: 04 37 53", out)
        self.assertIn("IPL=0", out)

    def test_ram_parity_fault_on_opcode_fetch_resumes_at_the_next_byte(self):
        def prog(a):
            a.lda_label("abort").raw(0xD7, 0xFE)
            a.raw(0xA6).ldab_i(0x01).stab_d(0xB000).raw(0x96)
            a.ldab_i(0x71).stab_d(0xB001).lda_label("resumed").sta_d(0xB002)
            a.raw(0x76).jmp_abs(0xB000)
            a.label("resumed").ldab_i(0x5A).hlt()
            a.label("abort").stab_d(0xB005).raw(0x0A)
        regs, out = self.run_prog(prog, ("--dump", "B005", "1"))
        self.assertEqual(regs["AX"] & 0xFF, 0x5A)
        self.assertIn("B005: 04", out)
        self.assertIn("IPL=0", out)

    def test_load_and_store_map_count_is_encoded_minus_one(self):
        def prog(a):
            a.lda_i(0x1617).sta_d(0x4000)
            a.raw(0x2E, 0x0C, 0x03, 0x40, 0x00)
            a.raw(0x2E, 0x1C, 0x0B, 0x50, 0x00)
            a.ldab_i(0x44).stab_d(0x401F)
            a.raw(0x2E, 0x0C, 0xFB, 0x40, 0x00)
            a.raw(0x2E, 0x3C, 0xFB, 0x50, 0x02)
        _, out = self.run_prog(prog, ("--dump", "5000", "3"))
        self.assertIn("5000: 16 01 44", out)

    def test_format_bignum_uses_centurion_template_and_pad(self):
        def prog(a):
            a.lda_i(6).ldb_i(0x9900).raw(0x06, 0x02)
            a.raw(0x46, 0x81, 0x90).u16("field").u16("value")
            a.label("done").hlt()
            a.label("field").raw(0xC0, 0xC0, 0xC0, 0xC0, 0xA3, 0xC0, 0)
            a.label("value").dw(1)
        asm = Asm(0x100)
        prog(asm)
        field = asm.labels["field"]
        regs, out = self.run_prog(prog, ("--dump", f"{field:04X}", "9"))
        self.assertEqual((regs["AX"], regs["BX"], regs["HX"]), (field + 4, 0x9900, asm.labels["done"]))
        self.assertIn(f"{field:04X}: 00 00 00 00 00 B1 00 00 01", out)
        self.assertIn("FLAGS=----", out)

    def test_parse_bignum_uses_al_characters_and_keeps_ax(self):
        def prog(a):
            a.lda_i(0xAB06).raw(0x46, 0x83, 0x80)
            a.u16("digits").u16(0x3000).hlt()
            a.label("digits").db(b"1200009")
        regs, out = self.run_prog(prog, ("--dump", "3000", "5"))
        self.assertEqual(regs["AX"], 0xAB06)
        self.assertIn("3000: 00 01 D4 C0 00", out)
        self.assertIn("FLAGS=--N-", out)

    def test_format_bignum_treats_the_full_source_as_unsigned(self):
        def prog(a):
            a.lda_i(4).raw(0x46, 0x8F, 0x90).u16("field").u16("value").hlt()
            a.label("field").raw(0xC0, 0xC0, 0xC0, 0xC0)
            a.label("value").db(bytes([0xFF] * 16))
        asm = Asm(0x100)
        prog(asm)
        field = asm.labels["field"]
        regs, out = self.run_prog(prog, ("--dump", f"{field:04X}", "4"))
        self.assertEqual(regs["AX"], field - 1)
        self.assertIn(f"{field:04X}: B1 B4 B5 B5", out)  # 2^128 - 1 ends in 1455
        self.assertIn("FLAGS=-I--", out)

    def test_bignum_division_stores_signed_remainder_at_ax(self):
        def prog(a):
            a.lda_i(0xFFED).sta_d(0x3000).lda_i(0x4000)
            a.raw(0x46, 0x01, 0x7C, 3).u16(0x3000)
        regs, out = self.run_prog(prog, ("--dump", "3000", "2", "--dump", "4000", "3"))
        self.assertEqual(regs["AX"], 0x4000)
        self.assertIn("3000: FF FA", out)
        self.assertIn("4000: FF 00 00", out)
        self.assertIn("FLAGS=--N-", out)

    def test_bignum_divide_by_zero_preserves_operands(self):
        def prog(a):
            a.lda_i(0x1234).sta_d(0x3000).sta_d(0x4000).lda_i(0x4000)
            a.raw(0x46, 0x01, 0x7C, 0).u16(0x3000)
        _, out = self.run_prog(prog, ("--dump", "3000", "2", "--dump", "4000", "2"))
        self.assertIn("3000: 12 34", out)
        self.assertIn("4000: 12 34", out)
        self.assertIn("FLAGS=-IN-", out)

    def test_bignum_multiply_stores_result_and_sets_overflow(self):
        def prog(a):
            a.ldab_i(100).stab_d(0x3000)
            a.raw(0x46, 0, 0x5C, 2).u16(0x3000)
        _, out = self.run_prog(prog, ("--dump", "3000", "1"))
        self.assertIn("3000: C8", out)
        self.assertIn("FLAGS=-IN-", out)

    def test_bignum_zero_add_sign_extends_and_reports_truncation(self):
        def prog(a):
            a.lda_i(0xABCD).sta_d(0x3000).sta_d(0x3002)
            a.raw(0x46, 0x01, 0x3C, 0x81).u16(0x3000)
            a.raw(0x46, 0x10, 0x3C).u16(0x0100).u16(0x3003)
        _, out = self.run_prog(prog, ("--dump", "3000", "4"))
        self.assertIn("3000: FF 81 AB 00", out)
        self.assertIn("FLAGS=-I--", out)

    def test_bignum_compare_literal_against_indexed_byte(self):
        def prog(a):
            a.lda_i(0x4000).xay().ldab_i(2).stab_d(0x4001)
            a.raw(0x46, 0x00, 0x2D, 0x04, 0x60, 0x01)
        _, out = self.run_prog(prog, ("--dump", "4001", "1"))
        self.assertIn("FLAGS=--N-", out)
        self.assertIn("HX=010F", out)
        self.assertIn("4001: 02", out)

    def test_bignum_compare_wider_source_sets_destination_overflow(self):
        def prog(a):
            a.lda_i(0x00FF).sta_d(0x4000).stab_d(0x5000)
            a.lda_i(0x4000).ldb_i(0x5000).raw(0x46, 0x10, 0x2A, 0x02)
        _, flags = self.regs(prog)
        self.assertEqual(flags, "CIN-")

    def test_bignum_compare_uses_all_sixteen_bytes(self):
        high = b"\x01" + b"\x00" * 15
        _, flags = self.regs(lambda a: a.raw(0x46, 0xFF, 0x2F).db(high, bytes(16)))
        self.assertEqual(flags, "--N-")

    def test_bignum_subtract_reads_overlapping_operands_low_byte_first(self):
        def prog(a):
            a.lda_i(0x1001).sta_d(0x3000).ldab_i(2).stab_d(0x3002)
            a.raw(0x46, 0x11, 0x10).u16(0x3001).u16(0x3000)
        _, out = self.run_prog(prog, ("--dump", "3000", "3"))
        self.assertIn("3000: 10 FF 02", out)
        self.assertIn("FLAGS=----", out)

    def test_bignum_add_sets_overflow_when_result_exceeds_destination(self):
        def prog(a):
            a.ldab_i(0x80).stab_d(0x3000)
            a.raw(0x46, 0x10, 0x0C, 0xFF, 0xFF).u16(0x3000)
        _, out = self.run_prog(prog, ("--dump", "3000", "1"))
        self.assertIn("3000: 7F", out)
        self.assertIn("FLAGS=CIN-", out)

    def test_mul_reg_reg_even_dst(self):          # MUL B,A: B*A -> A,B
        r, _ = self.regs(lambda a: a.lda_i(0x3003).ldb_i(6).mulu("B", "A"))
        self.assertEqual((r["AX"], r["BX"]), (0x0001, 0x2012))

    def test_mul_reg_reg_odd_dst_keeps_low_only(self):   # MUL A,B: A*B -> B
        r, _ = self.regs(lambda a: a.lda_i(0x3003).ldb_i(6).mulu("A", "B"))
        self.assertEqual((r["AX"], r["BX"]), (0x3003, 0x2012))

    def test_mul_imm(self):                       # MUL= 6,A ; MUL= 0x3003,A,B
        r, _ = self.regs(lambda a: a.lda_i(0x3003).mul_imm(6, "A"))
        self.assertEqual((r["AX"], r["BX"]), (0x0001, 0x2012))
        r, _ = self.regs(lambda a: a.lda_i(6).mul_imm(0x3003, "A", "B"))
        self.assertEqual((r["AX"], r["BX"]), (6, 0x2012))

    def test_mul_mem_and_indexed(self):
        def prog(a):
            a.lda_i(256).mul_mem("W", "A").jmp("end").label("W").dw(0x3003).label("end")
        r, _ = self.regs(prog)
        self.assertEqual((r["AX"], r["BX"]), (0x0030, 0x0300))
        def prog2(a):                                         # MUL- B,7,A: *(B+7) * A
            a.lda_i(256).ldb_i("W-7").mul_idx("B", 7, "A").jmp("end").label("W").dw(0x3003).label("end")
        r, _ = self.regs(prog2)
        self.assertEqual((r["AX"], r["BX"]), (0x0030, 0x0300))

    def test_div_reg_reg(self):                   # DIV B,A: A / B -> B, A % B -> A
        r, _ = self.regs(lambda a: a.lda_i(13).ldb_i(6).divu("B", "A"))
        self.assertEqual((r["AX"], r["BX"]), (1, 2))

    def test_div_reg_reg_odd_dst(self):           # DIV A,B: B / A -> B
        r, _ = self.regs(lambda a: a.lda_i(6).ldb_i(13).divu("A", "B"))
        self.assertEqual((r["AX"], r["BX"]), (6, 2))

    def test_div_imm(self):                       # DIV= 6,A ; DIV= 6,A,B
        r, _ = self.regs(lambda a: a.lda_i(13).div_imm(6, "A"))
        self.assertEqual((r["AX"], r["BX"]), (1, 2))
        r, _ = self.regs(lambda a: a.lda_i(13).div_imm(6, "A", "B"))
        self.assertEqual((r["AX"], r["BX"]), (13, 2))

    def test_div_exact_sets_link(self):
        r, flags = self.regs(lambda a: a.lda_i(12).div_imm(6, "A"))
        self.assertEqual((r["AX"], r["BX"]), (0, 2))
        self.assertIn("C", flags)
        _, flags = self.regs(lambda a: a.lda_i(13).div_imm(6, "A"))
        self.assertNotIn("C", flags)

    def test_div_mem_and_indexed(self):
        def prog(a):
            a.lda_i(0x0205).div_mem("W", "A").jmp("end").label("W").dw(0x0100).label("end")
        r, _ = self.regs(prog)
        self.assertEqual((r["AX"], r["BX"]), (5, 2))          # 0x205 / 0x100
        def prog2(a):                                         # DIV- B,7,A: A / *(B+7)
            a.lda_i(0x0608).ldb_i("W-7").div_idx("B", 7, "A").jmp("end").label("W").dw(0x0100).label("end")
        r, _ = self.regs(prog2)
        self.assertEqual((r["AX"], r["BX"]), (8, 6))

    def test_memcpy_literal_to_direct(self):       # 47 4C n  <n+1 literal bytes> <dest>
        def prog(a):
            a.raw(0x47, 0x4C, 0x03, 0x12, 0x34, 0x56, 0x78).u16(0x4000).lda_d(0x4000)
        r, _ = self.regs(prog)
        self.assertEqual(r["AX"], 0x1234)

    def test_memcpy_register_form(self):           # 67 4A 86: AL+1 bytes from [Z] to [Y]
        def prog(a):
            a.lda_i(0x1234).sta_d(0x4000).lda_i(0x4000).xaz().lda_i(0x4100).xay()
            a.ldab_i(1).raw(0x67, 0x4A, 0x86).lda_d(0x4100)
        r, _ = self.regs(prog)
        self.assertEqual(r["AX"], 0x1234)

    def test_memset_literal(self):                 # 47 9C n <byte> <dest>
        r, _ = self.regs(lambda a: a.raw(0x47, 0x9C, 0x01, 0xAB).u16(0x4000).lda_d(0x4000))
        self.assertEqual(r["AX"], 0xABAB)

    def test_page_table_roundtrip(self):           # 2E: WPF1 (sel 2) then RPF1 (sel 3)
        def prog(a):
            a.raw(0x47, 0x4C, 0x00, 0x5A).u16(0x4000)                 # [4000] = 5A
            a.raw(0x2E, 0x2C, 0x00 | (3 << 3)).u16(0x4000)           # WPF1 map0 index3 <- [4000]
            a.raw(0x2E, 0x3C, 0x00 | (3 << 3)).u16(0x4001)           # RPF1 -> [4001]
            a.ldab_d(0x4001)
        r, _ = self.regs(prog)
        self.assertEqual(r["AX"] & 0xFF, 0x5A)

    def test_mmu_remap_and_missing_memory(self):
        def setpage(a, page, phys):                  # WPF1 map0: logical page <- physical page (from a byte at 0x4000)
            a.raw(0x47, 0x4C, 0x00, phys).u16(0x4000)
            a.raw(0x2E, 0x2C, page << 3).u16(0x4000)
        def prog(a):
            setpage(a, 16, 16)                       # identity (logical 0x8000)
            a.ldab_i(0x11).stab_d(0x8000)
            setpage(a, 16, 32)                       # logical 0x8000 -> physical 0x10000
            a.ldab_i(0x22).stab_d(0x8000)
            a.ldab_d(0x8000).stab_d(0x4010)          # 0x22
            setpage(a, 16, 16)
            a.ldab_d(0x8000).stab_d(0x4011)          # 0x11 (first page untouched)
            setpage(a, 16, 100)                      # beyond installed RAM: reads 0xFF
            a.ldab_d(0x8000).stab_d(0x4012)
            a.lda_d(0x4010).ldb_d(0x4012)
        r, _ = self.regs(prog, ("--ram-kb", "128"))
        self.assertEqual(r["AX"], 0x2211)
        self.assertEqual(r["BX"] >> 8, 0xFF)

    # Opcode details from Meisaka's opcode table (see docs/centos-notes.md).
    def test_inr_memory_direct_with_count(self):         # 30 1c aaaa = INR [aaaa], c+1
        def prog(a):
            a.raw(0x47, 0x4C, 0x01, 0x00, 0x1E).u16(0x4000)        # [4000] = 001E
            a.raw(0x30, 0x10).u16(0x4000)                          # INR [4000]
            a.raw(0x30, 0x13).u16(0x4000)                          # INR [4000], 4
            a.lda_d(0x4000)
        r, _ = self.regs(prog)
        self.assertEqual(r["AX"], 0x1E + 1 + 4)

    def test_clr_word_memory_writes_the_encoded_constant(self):
        def prog(a):
            a.lda_i(0xABCD).sta_d(0x3000).lda_i(0xCAFE).sta_d(0x3029)
            a.ldb_i(0x3000).raw(0x06, 0x02)
            a.raw(0x32, 0x1F).u16(0x3000)
            a.raw(0x06, 0x02, 0x32, 0x32).u16(0x29)
        regs, out = self.run_prog(prog, ("--dump", "3000", "2", "--dump", "3029", "2"))
        self.assertEqual((regs["AX"], regs["BX"]), (0xCAFE, 0x3000))
        self.assertIn("3000: 00 0F", out)
        self.assertIn("3029: 00 02", out)
        self.assertIn("FLAGS=----", out)

    def test_clr_register_with_value(self):              # CLR C,13 loads the constant
        r, _ = self.regs(lambda a: a.raw(0x32, 0xCD))
        self.assertEqual(r["GX"], 13)

    def test_clr_register_replaces_the_condition_codes(self):
        def prog(a):
            a.lda_i(0xABCD).ldb_i(0x1234).raw(0x06, 0x02, 0x22, 0x32)
            a.raw(0x6F).u16(0x3000).raw(0x06, 0x02, 0x3A)
        regs, out = self.run_prog(prog, ("--sense", "F", "--dump", "3000", "1"))
        self.assertEqual((regs["AX"], regs["BX"]), (0, 0x1202))
        self.assertIn("3000: 00", out)
        self.assertIn("FLAGS=---Z", out)

    def test_mvl_copies_a_plus_one_bytes(self):          # F7: copy A+1 bytes from [B] to [Y]
        def prog(a):
            a.raw(0x47, 0x4C, 0x03, 0x12, 0x34, 0x56, 0x78).u16(0x4000)
            a.lda_i(3).ldb_i(0x4000).ldb_i(0x4000).lda_i(0x4100).xay().lda_i(3).raw(0xF7)
            a.lda_d(0x4100).ldb_d(0x4102)
        r, _ = self.regs(prog)
        self.assertEqual((r["AX"], r["BX"]), (0x1234, 0x5678))

    def test_mvl_preserves_registers_and_flags(self):
        def prog(a):
            a.lda_i(0x4100).xay().ldb_i(0x4000).raw(0x06, 0x02)
            a.lda_i(3).raw(0xF7)
        regs, flags = self.regs(prog)
        self.assertEqual((regs["AX"], regs["BX"], regs["DX"]), (3, 0x4000, 0x4100))
        self.assertEqual((regs["HX"], flags), (0x010D, "CI--"))

    def test_str_direct_store(self):                     # D6 01 aaaa = STR A,[aaaa]
        def prog(a):
            a.lda_i(0x1234).raw(0xD6, 0x01).u16(0x4000).lda_i(0).lda_d(0x4000)
        r, _ = self.regs(prog)
        self.assertEqual(r["AX"], 0x1234)

    def test_relaxed_branch_runs(self):
        def prog(a):
            a.lda_i(0).bz("far").ds(200, 0x01).label("far").lda_i(0x55)   # skipped NOP padding
        r, _ = self.run_prog(prog)
        self.assertEqual(r["AX"], 0x55)


if __name__ == "__main__":
    unittest.main()
