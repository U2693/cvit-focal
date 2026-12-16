#!/usr/bin/env python3
"""Exercise biscvit's MMU monitor through its line-oriented interface."""
import re
import subprocess
import tempfile
import unittest
import xml.etree.ElementTree as ET
from datetime import datetime
from pathlib import Path
from unittest.mock import patch

import build_stage2

ROOT = Path(__file__).resolve().parents[1]
DLL = ROOT / 'bin/Debug/net9.0/biscvit.dll'


class MonitorTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        subprocess.run(['dotnet', 'build', '--nologo'], cwd=ROOT, check=True)

    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.work = Path(tmp.name)
        self.monitor('mmudump reset.mmu after reset')
        self.reset = (self.work / 'reset.mmu').read_text()

    def monitor(self, commands, *options, error=False):
        result = subprocess.run(['dotnet', DLL, '--monitor', *options], cwd=self.work,
                                input=commands, capture_output=True, text=True)
        self.assertEqual(result.returncode, int(error), result.stderr)
        return result.stdout.splitlines()

    def test_reset(self):
        header, table = self.reset.split('\n\n')
        fields = dict(line.split(': ', 1) for line in header.splitlines())
        self.assertEqual(fields['source'], 'biscvit')
        self.assertEqual(fields['label'], 'after reset')
        self.assertEqual(fields['current_map'], '0')
        datetime.fromisoformat(fields['taken'])
        row = ' '.join(f'{i:02X}' for i in [*range(30), 126, 127])
        self.assertEqual(table.splitlines(), [row] * 8)
        vectors = [('0000', '00000  (RAM)'), ('F140', '3F140  (I/O page: Hawk registers)'),
                   ('FFFF', '3FFFF  (boot ROM)')]
        commands = [f'xlate {m} {addr} reset.mmu' for m in range(8) for addr, _ in vectors]
        lines = self.monitor('\n'.join(commands))
        self.assertEqual(lines[1::2], ['-> physical ' + target for _, target in vectors] * 8)
        self.assertIn('page 30 (F140 >> 11), entry 7E, b7=0, frame 7E, offset 140', lines[2])

    def test_reset_grid(self):
        lines = self.monitor('mmu')
        self.assertEqual(lines, self.monitor('mmu reset.mmu'))
        self.assertEqual(lines[0].split(), ['p', *[f'{i:02X}' for i in range(32)]])
        cells = [f'{i:02X}*' for i in [*range(30), 126, 127]]
        for m in range(8):
            self.assertEqual(lines[m + 1].split(), [f'm{m}', *cells])
        self.assertIn('active: m0', lines[9])

    def test_grid_marks(self):
        rows = self.reset.replace('current_map: 0', 'current_map: 3').splitlines()
        rows[5] = rows[5].replace('00 01 02', '42 C2 43')
        rows[8] = rows[8].replace('00 01', 'C2 81')
        (self.work / 'aliases.mmu').write_text('\n'.join(rows))
        lines = self.monitor('mmu aliases.mmu')
        self.assertEqual(lines[1].split()[1:4], ['42!', '42!', '43'])
        self.assertEqual(lines[4].split()[1:3], ['42*', '01*'])
        self.assertIn('active: m3', lines[9])
        # A layout label describes a logical address, not a fixed physical frame.
        self.assertIn('kernel    0800 -> 21000 (RAM)', self.monitor('mmu --cvit aliases.mmu')[11])

    def test_svg_live(self):
        self.monitor('mmu svg\nmmu svg live.svg\nmmu svg live explicit.svg')
        for file in ('mmu.svg', 'live.svg', 'explicit.svg'):
            root = ET.parse(self.work / file).getroot()
            self.assertEqual(root.tag, '{http://www.w3.org/2000/svg}svg')
            self.assertEqual(len(root.findall(".//*[@class='station']")), 256)
            self.assertEqual(len(root.findall(".//*[@class='interchange']")), 32 * 7)
            self.assertEqual(root.find(".//*[@class='map active']").get('id'), 'map-0')
            for m in range(8):
                for p in range(32):
                    station = root.find(f".//*[@id='m{m}-p{p:02X}']")
                    self.assertEqual(station.find('{*}text').text, f'{p if p < 30 else p + 96:02X}')

    def test_svg_snapshot(self):
        rows = self.reset.replace('current_map: 0', 'current_map: 3').splitlines()
        rows[1] = 'label: <stage> & test'
        rows[5] = rows[5].replace('00 01 02 03', '42 C2 43 7E')
        rows[8] = rows[8].replace(' 09 ', ' 42 ')
        path = self.work / 'test.mmu'
        path.write_text('\n'.join(rows))
        self.monitor('mmu svg test.mmu\nmmu svg test.mmu map.svg')
        self.assertEqual((self.work / 'mmu.svg').read_bytes(), (self.work / 'map.svg').read_bytes())
        root = ET.parse(self.work / 'map.svg').getroot()
        self.assertIn('<stage> & test', root.find('{*}title').text)
        self.assertEqual(root.find(".//*[@class='map active']").get('id'), 'map-3')
        frame = root.find(".//*[@id='frame-42']")
        self.assertEqual([g.get('id') for g in frame], ['m0-p00', 'm0-p01', 'm3-p09'])
        self.assertEqual(len(root.findall(".//*[@data-frame='42']")), 2)
        self.assertIn('b7=1', frame[1].find('{*}title').text)
        self.assertEqual([t.text for t in frame.findall('.//{*}text')].count('!'), 2)

        def color(station):
            return root.find(f".//*[@id='{station}']").findall('{*}circle')[-1].get('fill')
        self.assertEqual(color('m0-p03'), color('m0-p1E'))
        self.assertEqual(len({color(f'm0-p{p:02X}') for p in (0, 2, 3)}), 3)
        self.monitor('mmu svg test.mmu test.mmu', error=True)
        self.assertEqual(path.read_text(), '\n'.join(rows))

    def test_stage2_grid_and_trace(self):
        image = self.work / 'stage2.img'
        with patch.object(build_stage2, 'STAGE', self.work / 'system'), patch.object(build_stage2, 'OUT', image):
            build_stage2.main()
        # A missing ROM selects biscvit's direct Hawk IPL, no private firmware needed.
        boot = self.monitor('mmudump boot.mmu', '--bare-metal', '--hawk', image,
                            '--boot-rom', 'missing.rom', '--run', '--max', '50000', '--mmutrace', 'boot.log')
        self.assertIn('CVIT FOCAL', '\n'.join(boot))
        lines = self.monitor('mmu --cvit boot.mmu')
        self.assertIn('active: m0', lines[9])
        self.assertIn('map 0', lines[10])
        landmarks = [('kernel', '0800'), ('FOCAL', '5000'), ('workspace', '7C00'),
                     *[('slots', addr) for addr in ('8000', '8800', '9000', '9800')]]
        for name, addr in landmarks:
            self.assertIn([name, addr, '->', '0' + addr, '(RAM)'], [line.split() for line in lines[11:]])

        event = re.compile(
            r'MAPSWITCH [0-7]->[0-7] pc=[0-9A-F]{4} cause=(svc|rsv|interrupt|ri)|'
            r'FIRSTTOUCH map=[0-7] page=[01][0-9A-F] (read|write|execute) pc=[0-9A-F]{4}|'
            r'ALIASWRITE frame=[0-7][0-9A-F] via map=[0-7] logical=[0-9A-F]{4} pc=[0-9A-F]{4}'
            r' also:( map[0-7] page[01][0-9A-F])+|'
            r'DMASTART map=[0-7] dma_map=[0-7] logical=[0-9A-F]{4} bytes=\d+ pc=[0-9A-F]{4} hardware=unverified')
        switches, touched = [], set()
        saw_kernel_dma = False
        previous = None
        with (self.work / 'boot.log').open() as log:
            for raw in log:
                line = raw.rstrip('\n')
                self.assertIsNotNone(event.fullmatch(line), line)
                if line.startswith('MAPSWITCH'):
                    switches.append(line)
                if line.startswith('FIRSTTOUCH'):
                    key = tuple(line.split()[1:3])
                    self.assertNotIn(key, touched)
                    touched.add(key)
                if previous and previous.startswith('DMASTART map=0 dma_map=0 logical=0800 '):
                    self.assertTrue(line.startswith('ALIASWRITE frame=01 via map=0 logical=0800 '))
                    saw_kernel_dma = True
                previous = line
        self.assertTrue(saw_kernel_dma)
        self.assertRegex(switches[0], r'^MAPSWITCH 0->0 .* cause=svc$')
        self.assertTrue(switches[1].endswith('cause=rsv'))

    def test_trace_live_aliases(self):
        # WPF1 makes frame 42 unique, then adds a same-map alias with b7 set,
        # then removes it. Only the middle store should produce ALIASWRITE.
        (self.work / 'entries.bin').write_bytes(bytes.fromhex('42 C2 0A'))
        (self.work / 'probe.bin').write_bytes(bytes.fromhex(
            '2E 2C 48 20 00 A1 48 00 2E 2C 50 20 01 A1 48 01 2E 2C 50 20 02 A1 48 02 00'))
        args = ('--ram-kb', '256', '--load', 'entries.bin', '2000', '--load', 'probe.bin', '0100', '--pc', '0100',
                '--run', '--max', '7', '--mmutrace', 'probe.log')
        expected = ['FIRSTTOUCH map=0 page=00 execute pc=0100',
                    'FIRSTTOUCH map=0 page=04 read pc=0100',
                    'FIRSTTOUCH map=0 page=09 write pc=0105',
                    'ALIASWRITE frame=42 via map=0 logical=4801 pc=010D also: map0 page0A']
        for repeat in (1, 2):
            self.monitor('xlate 0 F140\nmmutrace off', *args)
            self.assertEqual((self.work / 'probe.log').read_text().splitlines(), expected * repeat)

    def test_trace_svc_context(self):
        # RSV into map 3 using a prepared frame, then SVC to 0100 and RSV back.
        (self.work / 'rt.bin').write_bytes(bytes.fromhex('08 00'))
        (self.work / 'stack.bin').write_bytes(bytes.fromhex('00 00 00 00 03'))
        (self.work / 'door.bin').write_bytes(bytes.fromhex('0F'))
        (self.work / 'caller.bin').write_bytes(bytes.fromhex('66 40 00'))
        self.monitor('', '--load', 'rt.bin', '0004', '--load', 'stack.bin', '2000', '--sp', '2000',
                     '--load', 'door.bin', '0100', '--load', 'caller.bin', '0800', '--pc', '0100',
                     '--bare-metal', '--run', '--max', '4', '--mmutrace', 'svc.log')
        lines = (self.work / 'svc.log').read_text().splitlines()
        self.assertEqual([line for line in lines if line.startswith('MAPSWITCH')], [
            'MAPSWITCH 0->3 pc=0100 cause=rsv', 'MAPSWITCH 3->0 pc=0800 cause=svc',
            'MAPSWITCH 0->3 pc=0100 cause=rsv'])
        self.assertIn('FIRSTTOUCH map=3 page=01 execute pc=0800', lines)

    def test_trace_monitor(self):
        lines = self.monitor('mmutrace on\nmmutrace reset\nmmutrace off')
        self.assertEqual(lines, ['MMU trace on: mmutrace.log', 'MMU first touches reset', 'MMU trace off'])
        self.assertEqual((self.work / 'mmutrace.log').read_text(), '')

    def test_alias(self):
        rows = self.reset.splitlines()
        for m, value in [(0, '42'), (3, 'C2')]:
            rows[5 + m] = rows[5 + m].replace(' 09 ', f' {value} ')
        (self.work / 'two.mmu').write_text('\n'.join(rows))
        lines = self.monitor('alias 42 two.mmu\nxlate 3 0x4800 two.mmu\nalias 42')
        self.assertEqual(lines[0], 'frame 42: map 0 page 09 (logical 4800-4FFF), '
                                   'map 3 page 09 (logical 4800-4FFF)')
        self.assertIn('entry C2, b7=1, frame 42', lines[1])
        self.assertEqual(lines[2:], ['-> physical 21000  (RAM)', 'frame 42: unmapped'])

    def test_live_diff(self):
        # WPF1: load map 2 page 17 from 0106, changing only b7. Then HALT.
        (self.work / 'probe.bin').write_bytes(bytes.fromhex('2E 2C BA 01 06 00 97'))
        lines = self.monitor('mmudiff reset.mmu reset.mmu\nmmudiff reset.mmu live\n'
                             'mmudump after.mmu\nmmudiff live after.mmu\nmmudiff after.mmu reset.mmu',
                             '--load', 'probe.bin', '0100', '--pc', '0100', '--run', '--max', '2')
        self.assertEqual(lines, ['no differences', 'changed cells: 1', 'map 2 page 17: 17 -> 97',
                                 'saved after.mmu', 'no differences', 'changed cells: 1',
                                 'map 2 page 17: 97 -> 17'])

    def test_invalid_input(self):
        (self.work / 'bad.mmu').write_text(self.reset.replace(' 01 ', ' GG ', 1))
        for command in ['alias 80', 'xlate 8 0', 'xlate 0 10000', 'mmudiff bad.mmu live']:
            self.assertEqual(self.monitor(command + '\nalias 42', error=True), ['frame 42: unmapped'])


if __name__ == '__main__':
    unittest.main()
