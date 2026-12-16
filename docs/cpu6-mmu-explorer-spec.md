# CPU6 MMU Explorer — Spec

_Written 2026-12-15 (Eli, at Randall's direction). Status: M1–M4 implemented in biscvit._
_Home: biscvit/docs/ (moved here 2026-12-15 at Randall’s word)._

## Purpose

Make CPU6 memory management **visible and comparable**: show the page tables as a
picture, walk any single translation out loud, answer the reverse question (who
aliases this physical frame?), and record how the mapping changes while a program
runs. The recurring CPU6 work — emulator parity (biscvit vs cpu6.c vs Meisaka's)
and layout-dependent faults of the ME-5 class — keeps asking these questions by
hand. This tool answers them directly.

Non-goals: it is not a new emulator, not a debugger for guest code (breakpoints,
single-step belong to the monitors), and it does not change any emulator's MMU
behaviour. It observes and renders state that already exists.

## Ground truth — the MMU model as implemented

Verified 2026-12-15 against `~/build/cpu6/cpu6.c` / `cpu6.h` (Randall's C port,
whose register model matches biscvit) and the 2026-10-13 CVIT scoping notes:

- Physical memory: **256 KB**, in **128 frames of 2 KB**.
- Page table: **256 bytes = 8 maps × 32 entries**, one byte per logical page.
  Logical address bits 15–11 select the entry; bits 10–0 are the in-page offset.
- Translation: `phys = ((entry & 0x7F) << 11) | (addr & 0x7FF)`.
  The frame number is the entry's low 7 bits.
- Current map: a register, 0–7. It is **saved and restored on the SVC frame**
  (the return path pops the old map), so the active map changes at syscall
  boundaries.
- Reset state: identity for pages 0–29 in every map; page 30 → frame 0x7E,
  page 31 → frame 0x7F. Logical 0xF000–0xFFFF therefore lands on physical
  0x3F000–0x3FFFF, the I/O page (Hawk at phys 0x3F140, MUX at 0x3F200,
  boot ROM at 0x3FC00).
- Worked check: logical 0xF140 in any map → page 30 → frame 0x7E →
  phys 0x3F000 + 0x140 = **0x3F140**, the Hawk register block. The explorer's
  tests must reproduce this by construction.

## Unverified — marked, not guessed

- **Bit 7 of a page-table entry.** cpu6.c masks it off and never reads it.
  Whether real CPU6 hardware gives it a meaning (protection? presence?) is
  **not established**. The explorer displays it as a raw flag bit named `b7`
  and never interprets it until hardware evidence exists.
- **Where the table lives on real hardware, and how an OS loads it.** In both
  of Randall's emulators the table is host-side state, not guest memory.
  The explorer therefore treats "read the table" as an interface each host
  implements, not as a memory read.
- **DMA addressing.** The Hawk's transfers step through the CPU work-address
  register; whether a transfer is translated once, per byte, or runs in a
  fixed map is **not established** for all three models. Trace mode (below)
  records the map active at transfer start and flags the question rather
  than answering it.
- **Meisaka's table semantics.** Assumed identical (it is the reference the
  others align to) but a bit-for-bit comparison has never been run. The
  snapshot diff (§Commands) is precisely the instrument for that check.

## Shape

Phase 1 is **monitor commands inside biscvit** — the state is already there,
the commands are testable like the rest of the monitor, and no new program
has to learn to boot anything. Later phases add tracing and rendering on the
same data model.

### Data model

A **snapshot** is the unit everything works on:

```
{ source: "biscvit" | "cpu6.c" | "meisaka" | "file",
  label: string,            # e.g. "after stage2 boot", "reset"
  taken: ISO-8601 timestamp,
  current_map: 0..7,
  table: 256 bytes }        # map-major: table[map*32 + page]
```

Snapshots serialize as a small text file: a header of `key: value` lines, a
blank line, then 8 lines of 32 two-digit hex bytes. Human-diffable in git,
loadable by every phase. A snapshot never contains guest memory contents —
tables only.

### Commands (Phase 1)

All commands read the live table unless given a snapshot file.

**`mmu [--cvit] [snapshot]`** — the grid. One row per map, one column per logical
page; each cell is the frame number in hex. Cells are annotated, not
coloured, in text mode:

- `7E`/`7F` in pages 30/31 render as-is; the I/O window is recognisable by
  position.
- A frame that appears in **more than one cell across all maps** gets a
  `*` suffix — an interchange station. (The reset table lights up heavily:
  identity in all 8 maps means every frame is shared 8 ways. That is
  honest, and it makes a real OS table — where maps diverge — read clearly
  by contrast.)
- A frame that appears **twice within one map** gets a `!` suffix — an
  intra-map alias, the sharper smell. `!` takes precedence over `*` in that row.

The grid identifies the active map. `--cvit` adds reference translations for
stage-2 addresses in map 0 (kernel, FOCAL, workspace and the four slot pages).
Snapshots contain no guest memory, so these labels are opt-in, not detection.

Example (reset table, abbreviated):

```
     p00 01 02 ... 1C 1D 1E 1F
m0    00* 01* ... 1C* 1D* 7E* 7F*
...
```

**`xlate <map> <logical> [snapshot]`** — walk one translation, every step shown:

```
map 0, logical F140: page 30 (F140 >> 11), entry 7E, b7=0, frame 7E, offset 140
-> physical 3F140  (I/O page: Hawk registers)
```

The physical annotation names known regions (I/O page devices, boot ROM)
from a small built-in region table; unknown regions print as `RAM`.

**`alias <frame> [snapshot]`** — the reverse lookup. Lists every (map, page, logical
range) whose entry names the frame, across the whole table:

```
frame 42: map 0 page 09 (logical 4800-4FFF), map 3 page 09 (logical 4800-4FFF)
```

No hits: `frame 42: unmapped`.

**`mmudump <file> [label]`** — write a snapshot of the live table.
**`mmudiff <snapshot-a> <snapshot-b>`** — cell-by-cell diff, one line per
differing cell (`map 2 page 17: 40 -> 09`), header line with the count.
Identical tables print `no differences`. Either side may be `live`.

### Trace mode (Phase 2)

`mmutrace on [file]` starts a fresh first-touch history and appends to the
file (default `mmutrace.log`). `mmutrace reset` clears only the history;
`mmutrace off` closes the log. `--mmutrace file` enables tracing before the
first instruction.

- **MAPSWITCH** — old map, new map, PC, and cause (SVC entry / return /
  interrupt entry / return: `svc`, `rsv`, `interrupt`, `ri`). Context loads
  are logged even if the old and new map are identical. Hosted shortcuts
  that do not load a context do not emit a switch.
- **FIRSTTOUCH** — first access (read/write/execute, distinguished) to each
  (map, page) since trace start or last `mmutrace reset`.
- **ALIASWRITE** — a write to a frame that is mapped in more than one
  place in the *current* table, with the writing (map, logical) and the
  other mappings listed. This is the ME-5-shaped event: a byte changed
  somewhere it is visible through more than one window.
- **DMASTART** — CPU map and emulator DMA map at transfer start. DMA
  reads and writes also contribute touches and writes under the emulator's
  DMA map. This records biscvit behavior, not a hardware conclusion.

Events append to a text log, one per line, in a stable format:

```
MAPSWITCH 0->3 pc=0A42 cause=rsv
FIRSTTOUCH map=3 page=09 write pc=1C77
ALIASWRITE frame=42 via map=3 logical=4800 pc=1C80 also: map0 page09
DMASTART map=0 dma_map=0 logical=0800 bytes=400 pc=0139 hardware=unverified
```

Trace overhead is accepted; correctness of the log over speed.

### Rendering (Phase 3)

`mmu` gains an `svg` verb: `mmu svg [snapshot] [file]` writes a standalone
SVG grid — maps as horizontal lines, pages as stations, frames shared
across maps joined as interchanges, the I/O window as the terminus.
Colours come from the frame's region (RAM / I/O / shared), not decoration.
The SVG is an export of the same snapshot data; it is never the source of
truth. The default output is `mmu.svg`. A single `.svg` argument names
an output for the live table; another single argument names an input
snapshot. `live` is also accepted explicitly as the input. The shaded
terminus marks the reset window, while station colour follows the frame.

## Acceptance tests

1. **Reset vectors.** A snapshot of the reset table translates: 0x0000→0x00000,
   0xF140→0x3F140, 0xFFFF→0x3FFFF, in all 8 maps.
2. **Grid fidelity.** `mmu` on the reset table shows identity frames with
   `*` annotations and 7E/7F at pages 30/31 in every row.
3. **Alias.** A synthetic table with frame 0x42 planted in exactly two
   cells returns exactly those two from `alias 42`; a frame planted twice
   in one map is flagged `!` by `mmu`.
4. **Diff.** A snapshot diffed against itself prints `no differences`;
   flipping one byte produces exactly one diff line naming that cell.
5. **CVIT reality check.** A snapshot taken after the stage-2 image boots
   shows CVIT's working set in map 0 (per the 2026-11-26 memory map:
   kernel 0x0800, FOCAL 0x5000, workspace 0x7C00, slots 0x8000–0xA000)
   and the explorer's region annotations agree with it.
6. **Trace (Phase 2).** Booting stage-2 with trace on produces at least
   one MAPSWITCH at the first SVC, and the log parses line-by-line
   against the format above.
7. **SVG (Phase 3).** The reset export has 256 stations and 224 links.
   A remapped snapshot preserves raw `b7` in tooltips, groups equal frames
   across maps, marks aliases within a map, and colours relocated I/O frames.

## Milestones

- **M1** — Snapshot format + `mmudump`, `xlate`, `alias`, `mmudiff` in the
  biscvit monitor. Tests 1, 3 (lookup), 4.
- **M2** — `mmu` text grid. Tests 2, 3 (`!` annotation), 5.
- **M3** — Trace mode. Test 6.
- **M4** — SVG export. Test 7. The picture Randall can pin to a board.

## Choices left to Randall

- Whether the page table's `b7` bit gets a name if hardware evidence turns
  up, or stays a raw flag permanently.
- Whether snapshots from Meisaka's are captured by hand (export from its
  UI) or the tool grows a small importer for its save-state format.
- Whether Phase 3's SVG is a one-off export or a living board (Treetop)
  fed by `mmudump` files.
- Home for the eventual code: biscvit repo, or the cpu6
  repo (which holds the C model the table semantics were verified against).
