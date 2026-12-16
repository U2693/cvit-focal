using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

internal sealed record MmuSnapshot(string Source, string Label, DateTimeOffset Taken, int CurrentMap, byte[] Table)
{
    public static MmuSnapshot Capture(Cpu6 cpu, string label = "") =>
        new("biscvit", label, DateTimeOffset.UtcNow, cpu.CurrentMap, cpu.pageTable.ToArray());

    public void Save(string path)
    {
        using var writer = new StreamWriter(path);
        writer.WriteLine($"source: {Source}");
        writer.WriteLine($"label: {Label}");
        writer.WriteLine($"taken: {Taken:O}");
        writer.WriteLine($"current_map: {CurrentMap}");
        writer.WriteLine();
        foreach (var row in Table.Chunk(32))
            writer.WriteLine(string.Join(" ", row.Select(b => b.ToString("X2"))));
    }

    public static MmuSnapshot Load(string path)
    {
        using var reader = File.OpenText(path);
        var header = new Dictionary<string, string>();
        while (reader.ReadLine() is string line && line.Trim().Length != 0)
        {
            var field = line.Split(':', 2);
            if (field.Length != 2 || !header.TryAdd(field[0].Trim(), field[1].Trim()))
                throw new FormatException("invalid snapshot header");
        }
        if (!header.TryGetValue("source", out var source) || source is not ("biscvit" or "cpu6.c" or "meisaka" or "file") ||
            !header.TryGetValue("label", out var label) || !header.TryGetValue("taken", out var timestamp) ||
            !DateTimeOffset.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var taken) ||
            !header.TryGetValue("current_map", out var map) || map.Length != 1 || map[0] < '0' || map[0] > '7')
            throw new FormatException("invalid snapshot metadata (source, label, taken, current_map)");

        var table = new byte[256];
        for (int m = 0; m < 8; m++)
        {
            var row = reader.ReadLine()?.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (row?.Length != 32) throw new FormatException($"expected 32 entries for map {m}");
            for (int p = 0; p < 32; p++)
                if (row[p].Length != 2 || !byte.TryParse(row[p], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out table[m * 32 + p]))
                    throw new FormatException($"invalid entry at map {m} page {p:X2}");
        }
        if (reader.ReadLine() != null) throw new FormatException("extra snapshot rows");
        return new(source, label, taken, map[0] - '0', table);
    }

    static string Region(int address) => address switch
    {
        >= 0x3FC00 => "boot ROM",
        >= 0x3F800 and <= 0x3F801 => "I/O page: FFC registers",
        >= 0x3F200 and <= 0x3F20F => "I/O page: MUX registers",
        >= 0x3F140 and <= 0x3F14F => "I/O page: Hawk registers",
        >= 0x3F000 => "I/O page",
        _ => "RAM"
    };

    public string Grid(bool cvit, int width)
    {
        var total = new int[128];
        var local = new int[8, 128];
        for (int i = 0; i < Table.Length; i++)
        {
            int frame = Table[i] & 0x7F;
            total[frame]++;
            local[i / 32, frame]++;
        }

        var lines = new List<string>();
        int columns = width >= 131 ? 32 : width >= 67 ? 16 : 8;
        for (int first = 0; first < 32; first += columns)
        {
            var pages = Enumerable.Range(first, columns);
            lines.Add("  p " + string.Join("  ", pages.Select(p => p.ToString("X2"))));
            for (int m = 0; m < 8; m++)
            {
                string Cell(int page)
                {
                    int frame = Table[m * 32 + page] & 0x7F;
                    char mark = local[m, frame] > 1 ? '!' : total[frame] > 1 ? '*' : ' ';
                    return $"{frame:X2}{mark}";
                }
                lines.Add($"m{m}  " + string.Join(" ", pages.Select(Cell)).TrimEnd());
            }
        }
        lines.Add($"active: m{CurrentMap}   * shared frame   ! alias within this map");
        if (cvit)
        {
            lines.Add("CVIT stage-2 layout (map 0, logical -> physical):");
            foreach (var (name, address) in new[] { ("kernel", 0x0800), ("FOCAL", 0x5000), ("workspace", 0x7C00),
                                                    ("slots", 0x8000), ("slots", 0x8800), ("slots", 0x9000), ("slots", 0x9800) })
            {
                int physical = Physical(Table[address >> 11], address);
                lines.Add($"  {name,-9} {address:X4} -> {physical:X5} ({Region(physical)})");
            }
        }
        return string.Join("\n", lines);
    }

    static int Physical(int entry, int logical) => ((entry & 0x7F) << 11) | (logical & 0x7FF);

    public string Translate(int map, ushort logical)
    {
        if (map > 7) throw new ArgumentException("map must be 0-7");
        int page = logical >> 11, offset = logical & 0x7FF;
        int entry = Table[map * 32 + page], frame = entry & 0x7F;
        int physical = Physical(entry, logical);
        return $"map {map}, logical {logical:X4}: page {page} ({logical:X4} >> 11), entry {entry:X2}, b7={entry >> 7}, frame {frame:X2}, offset {offset:X3}\n" +
               $"-> physical {physical:X5}  ({Region(physical)})";
    }

    public string Aliases(int frame)
    {
        if (frame > 0x7F) throw new ArgumentException("frame must be 00-7F");
        var hits = new List<string>();
        for (int i = 0; i < Table.Length; i++)
        {
            if ((Table[i] & 0x7F) != frame) continue;
            int page = i % 32, start = page << 11;
            hits.Add($"map {i / 32} page {page:X2} (logical {start:X4}-{start + 0x7FF:X4})");
        }
        return $"frame {frame:X2}: " + (hits.Count == 0 ? "unmapped" : string.Join(", ", hits));
    }

    public string Diff(MmuSnapshot other)
    {
        var changes = new List<string>();
        for (int i = 0; i < Table.Length; i++)
            if (Table[i] != other.Table[i])
                changes.Add($"map {i / 32} page {i % 32:X2}: {Table[i]:X2} -> {other.Table[i]:X2}");
        return changes.Count == 0 ? "no differences" : $"changed cells: {changes.Count}\n" + string.Join("\n", changes);
    }
}

internal static class MmuMonitor
{
    const string Help = "mmu [--cvit] [snapshot] | mmu svg [snapshot|live] [file]\n" +
                        "xlate <map> <logical> [snapshot] | alias <frame> [snapshot]\n" +
                        "mmudump <file> [label] | mmudiff <file|live> <file|live>\n" +
                        "mmutrace on [file] | mmutrace off | mmutrace reset | quit";

    public static int Run(Cpu6 cpu)
    {
        cpu.MmuTrace.Flush();
        bool interactive = !Console.IsInputRedirected;
        if (interactive) Console.WriteLine(Help);
        int result = 0;
        while (true)
        {
            if (interactive) Console.Write("mmu> ");
            string line = Console.ReadLine();
            if (line == null) return result;
            var args = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (args.Length == 0) continue;
            if (args[0] == "quit") return result;
            try { Console.WriteLine(Execute(cpu, args)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or OverflowException or ArgumentException)
            {
                Console.Error.WriteLine("mmu: " + e.Message);
                result = 1;
            }
        }
    }

    static string Execute(Cpu6 cpu, string[] args)
    {
        MmuSnapshot Read(int index) => index >= args.Length || args[index] == "live"
            ? MmuSnapshot.Capture(cpu) : MmuSnapshot.Load(args[index]);
        switch (args[0])
        {
            case "help": return Help;
            case "mmutrace" when args is [_, "on"] or [_, "on", _]:
                string path = args.Length == 3 ? args[2] : "mmutrace.log";
                cpu.MmuTrace.Start(path);
                return "MMU trace on: " + path;
            case "mmutrace" when args is [_, "off"]:
                cpu.MmuTrace.Stop();
                return "MMU trace off";
            case "mmutrace" when args is [_, "reset"]:
                cpu.MmuTrace.Reset();
                return "MMU first touches reset";
            case "mmu" when args.Length >= 2 && args[1] == "svg":
                if (args.Length > 4) throw new ArgumentException(Help);
                bool liveOutput = args.Length == 3 && args[2].EndsWith(".svg", StringComparison.OrdinalIgnoreCase);
                string output = liveOutput ? args[2] : args.Length == 4 ? args[3] : "mmu.svg";
                if (!liveOutput && args.Length >= 3 && Path.GetFullPath(args[2]) == Path.GetFullPath(output))
                    throw new ArgumentException("SVG output must differ from the snapshot");
                MmuSvg.Save(liveOutput ? MmuSnapshot.Capture(cpu) : Read(2), output);
                return "saved " + output;
            case "mmu":
                bool cvit = args.Length > 1 && args[1] == "--cvit";
                int file = cvit ? 2 : 1;
                if (args.Length > file + 1) throw new ArgumentException(Help);
                return Read(file).Grid(cvit, Console.IsOutputRedirected ? int.MaxValue : Console.WindowWidth);
            case "mmudump" when args.Length >= 2:
                MmuSnapshot.Capture(cpu, string.Join(" ", args.Skip(2))).Save(args[1]);
                return "saved " + args[1];
            case "xlate" when args.Length is 3 or 4:
                return Read(3).Translate(BiscvitProgram.Hex16(args[1]), BiscvitProgram.Hex16(args[2]));
            case "alias" when args.Length is 2 or 3:
                return Read(2).Aliases(BiscvitProgram.Hex16(args[1]));
            case "mmudiff" when args.Length == 3:
                return Read(1).Diff(Read(2));
            default: throw new ArgumentException(Help);
        }
    }
}
