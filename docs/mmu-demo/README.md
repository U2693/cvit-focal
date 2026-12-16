# CPU6 MMU Explorer: one byte, three addresses

*2026-12-16T03:07:24Z by Showboat 0.6.1*
<!-- showboat-id: d25a3324-c162-4490-b557-9fa1e9ae5525 -->

A program stores `5A` at `4800`. A dump of `5000` also shows `5A`. Did the CPU copy the byte, or do both addresses lead to the same place?

We'll start at reset, change the page table with three CPU6 instructions, and follow the write. Then we'll boot CVIT FOCAL and check what its first system call does to the map.

**Replay:** From the repository root, run `uvx showboat verify docs/mmu-demo/README.md` with the .NET 9 SDK, Python 3 and Bash on your path. No boot ROM is required. The commands rebuild the emulator and replace demo files under `out/mmu-demo/` only. Showboat checks recorded command output; the embedded SVG is a captured illustration.

## 1. Find the Hawk controller

```bash
set -e
mkdir -p out/mmu-demo
dotnet build --nologo >out/mmu-demo/build.log
dotnet bin/Debug/net9.0/biscvit.dll --monitor <<'EOF'
mmudump out/mmu-demo/reset.mmu reset
xlate 0 F140
xlate 0 4800
xlate 0 5000
EOF

```

```output
saved out/mmu-demo/reset.mmu
map 0, logical F140: page 30 (F140 >> 11), entry 7E, b7=0, frame 7E, offset 140
-> physical 3F140  (I/O page: Hawk registers)
map 0, logical 4800: page 9 (4800 >> 11), entry 09, b7=0, frame 09, offset 000
-> physical 04800  (RAM)
map 0, logical 5000: page 10 (5000 >> 11), entry 0A, b7=0, frame 0A, offset 000
-> physical 05000  (RAM)
```

Each page holds `800` hex bytes (2 KiB). The low 11 bits give the offset. For `F140`, page 30 selects frame `7E`, so the physical address is `3F000 + 140 = 3F140`. That's the Hawk register block.

At reset, `4800` and `5000` name **different** frames: `09` and `0A`. The grid below uses hex for both page numbers and frame numbers. `*` means the frame appears more than once in the whole table.

```bash
echo 'mmu out/mmu-demo/reset.mmu' | dotnet bin/Debug/net9.0/biscvit.dll --monitor

```

```output
  p 00  01  02  03  04  05  06  07  08  09  0A  0B  0C  0D  0E  0F  10  11  12  13  14  15  16  17  18  19  1A  1B  1C  1D  1E  1F
m0  00* 01* 02* 03* 04* 05* 06* 07* 08* 09* 0A* 0B* 0C* 0D* 0E* 0F* 10* 11* 12* 13* 14* 15* 16* 17* 18* 19* 1A* 1B* 1C* 1D* 7E* 7F*
m1  00* 01* 02* 03* 04* 05* 06* 07* 08* 09* 0A* 0B* 0C* 0D* 0E* 0F* 10* 11* 12* 13* 14* 15* 16* 17* 18* 19* 1A* 1B* 1C* 1D* 7E* 7F*
m2  00* 01* 02* 03* 04* 05* 06* 07* 08* 09* 0A* 0B* 0C* 0D* 0E* 0F* 10* 11* 12* 13* 14* 15* 16* 17* 18* 19* 1A* 1B* 1C* 1D* 7E* 7F*
m3  00* 01* 02* 03* 04* 05* 06* 07* 08* 09* 0A* 0B* 0C* 0D* 0E* 0F* 10* 11* 12* 13* 14* 15* 16* 17* 18* 19* 1A* 1B* 1C* 1D* 7E* 7F*
m4  00* 01* 02* 03* 04* 05* 06* 07* 08* 09* 0A* 0B* 0C* 0D* 0E* 0F* 10* 11* 12* 13* 14* 15* 16* 17* 18* 19* 1A* 1B* 1C* 1D* 7E* 7F*
m5  00* 01* 02* 03* 04* 05* 06* 07* 08* 09* 0A* 0B* 0C* 0D* 0E* 0F* 10* 11* 12* 13* 14* 15* 16* 17* 18* 19* 1A* 1B* 1C* 1D* 7E* 7F*
m6  00* 01* 02* 03* 04* 05* 06* 07* 08* 09* 0A* 0B* 0C* 0D* 0E* 0F* 10* 11* 12* 13* 14* 15* 16* 17* 18* 19* 1A* 1B* 1C* 1D* 7E* 7F*
m7  00* 01* 02* 03* 04* 05* 06* 07* 08* 09* 0A* 0B* 0C* 0D* 0E* 0F* 10* 11* 12* 13* 14* 15* 16* 17* 18* 19* 1A* 1B* 1C* 1D* 7E* 7F*
active: m0   * shared frame   ! alias within this map
```

## 2. Create an alias with guest instructions

This small program uses `WPF1` (write one page-table entry) to point three logical pages at frame `42`. The data byte at `0115` is the new entry. The CPU then makes **one** store and halts. We request 256 KiB of RAM because frame `42` is beyond the default 64 KiB.

```python3
from pathlib import Path
program = bytes.fromhex('''
    2E 2C 48 01 15
    2E 2C 50 01 15
    2E 2C 63 01 15
    80 5A
    A1 48 00
    00
    42
''')
Path('out/mmu-demo/alias.bin').write_bytes(program)
print('Loaded at 0100; entry at %04X' % (0x0100 + len(program) - 1))

```

```output
Loaded at 0100; entry at 0115
```

```bash
set -e
rm -f out/mmu-demo/write.log
dotnet bin/Debug/net9.0/biscvit.dll --ram-kb 256 \
  --load out/mmu-demo/alias.bin 0100 --pc 0100 --run --max 6 \
  --mmutrace out/mmu-demo/write.log --dump 4800 1 --dump 5000 1 --monitor <<'EOF'
mmudiff out/mmu-demo/reset.mmu live
alias 42
mmudump out/mmu-demo/alias.mmu Three windows into frame 42
EOF

```

```output
4800: 5A
5000: 5A
changed cells: 3
map 0 page 09: 09 -> 42
map 0 page 0A: 0A -> 42
map 3 page 0C: 0C -> 42
frame 42: map 0 page 09 (logical 4800-4FFF), map 0 page 0A (logical 5000-57FF), map 3 page 0C (logical 6000-67FF)
saved out/mmu-demo/alias.mmu
```

## 3. Follow the write

The trace names the instruction that wrote the byte and **only the other mappings** in its `also:` list. We can translate all three addresses from the saved snapshot without running the guest again.

```bash
cat out/mmu-demo/write.log
dotnet bin/Debug/net9.0/biscvit.dll --monitor <<'EOF'
xlate 0 4800 out/mmu-demo/alias.mmu
xlate 0 5000 out/mmu-demo/alias.mmu
xlate 3 6000 out/mmu-demo/alias.mmu
mmu svg out/mmu-demo/alias.mmu out/mmu-demo/alias.svg
EOF

```

```output
FIRSTTOUCH map=0 page=00 execute pc=0100
FIRSTTOUCH map=0 page=09 write pc=0111
ALIASWRITE frame=42 via map=0 logical=4800 pc=0111 also: map0 page0A map3 page0C
map 0, logical 4800: page 9 (4800 >> 11), entry 42, b7=0, frame 42, offset 000
-> physical 21000  (RAM)
map 0, logical 5000: page 10 (5000 >> 11), entry 42, b7=0, frame 42, offset 000
-> physical 21000  (RAM)
map 3, logical 6000: page 12 (6000 >> 11), entry 42, b7=0, frame 42, offset 000
-> physical 21000  (RAM)
saved out/mmu-demo/alias.svg
```

**One physical byte at `21000` explains both dumps.** There's no copy. In row M0, look for the two `42` stations marked `!` under pages `09` and `0A`. Follow the link to M3, page `0C`. That third address shares the frame but isn't duplicated within its own map.

```bash {image}
![Three mappings of frame 42: map 0 pages 09 and 0A, map 3 page 0C](out/mmu-demo/alias.svg)
```

![Three mappings of frame 42: map 0 pages 09 and 0A, map 3 page 0C](794f9668-2026-12-16.svg)

```python3
import xml.etree.ElementTree as ET
svg = ET.parse('out/mmu-demo/alias.svg')
frame = svg.find(".//*[@id='frame-42']")
print('Frame 42 stations:', ', '.join(s.get('id') for s in frame))

```

```output
Frame 42 stations: m0-p09, m0-p0A, m3-p0C
```

## 4. Does CVIT FOCAL change the table?

Start a fresh emulator. Build a private stage-2 image in the demo directory so the regular `out/stage2.img` is untouched. Passing a missing ROM path selects biscvit's direct Hawk boot. Stop after 50,000 instructions: enough to reach the FOCAL prompt without tracing the input loop indefinitely.

```bash
set -e
PYTHONPATH=scripts python3 - <<'PY'
from pathlib import Path
import build_stage2 as stage
stage.STAGE = Path('out/mmu-demo/system')
stage.OUT = Path('out/mmu-demo/stage2.img')
stage.main()
PY

```

```output
wrote out/mmu-demo/stage2.img: 6651904 bytes, stride 512; KERNEL at sector 0x0024 -> 0x0800
FOCAL at sector 0x003E+24 -> 0x5000; wrote out/mmu-demo/stage2.img
```

```bash
set -e
rm -f out/mmu-demo/boot.log
dotnet bin/Debug/net9.0/biscvit.dll --bare-metal \
  --boot-rom out/mmu-demo/no-rom --hawk out/mmu-demo/stage2.img \
  --run --max 50000 --mmutrace out/mmu-demo/boot.log --monitor <<'EOF'
mmudump out/mmu-demo/boot.mmu FOCAL prompt
mmudiff out/mmu-demo/reset.mmu live
EOF

```

```output
mounted Hawk H0: out/mmu-demo/stage2.img (6651904 bytes, data offset 0)
biscvit: boot ROM not found: out/mmu-demo/no-rom -- booting the Hawk image directly
booted Hawk H0 directly: IPL loaded at 0100, PC=0103

cvit V0.7.1
COPYRIGHT (C) 2026 BISCVIT

CVIT FOCAL V0.7.1
*saved out/mmu-demo/boot.mmu
no differences
```

The `*` before `saved` is FOCAL's prompt. The table matches reset, but that comparison alone can't tell us whether the CPU selected a map during execution. Let's read the first DMA transfer and the first pair of map selections in the boot trace.

```bash
grep -m 1 '^DMASTART' out/mmu-demo/boot.log
grep -m 2 '^MAPSWITCH' out/mmu-demo/boot.log

```

```output
DMASTART map=0 dma_map=0 logical=0800 bytes=400 pc=0139 hardware=unverified
MAPSWITCH 0->0 pc=5013 cause=svc
MAPSWITCH 0->0 pc=09F2 cause=rsv
```

The first transfer loads the kernel at `0800`. The trace reports biscvit's DMA map separately from the active CPU map; it makes no claim about physical hardware.

The system call (`svc`) selects map 0 and its return (`rsv`) restores map 0. **A context was loaded, but the map number didn't change.** That's why the trace shows both events while the snapshot diff reports no differences.

For live exploration, press **F7** in biscvit, try `mmu --cvit`, then `quit` and **F1** to resume. See the [monitor commands](../../README.md#cpu6-mmu-monitor) and [MMU Explorer specification](../cpu6-mmu-explorer-spec.md).

