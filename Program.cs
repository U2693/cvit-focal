// Simple terminal-based Centurion CPU6 emulator/monitor.
//
// Build/run examples:
//   csc boots/cpu6.cs
//   mono boots/cpu6.exe --load program.bin 0100 --pc 0100
//   mono boots/cpu6.exe --floppy disk.img --boot-floppy --run
//   dotnet new console -o /tmp/cpu6emu && cp boots/cpu6.cs /tmp/cpu6emu/Program.cs && dotnet run --project /tmp/cpu6emu -- --load program.bin 0100 --pc 0100
//
// This is intentionally small and practical rather than cycle accurate.  The
// instruction behaviour is based on the public/experimental Centurion CPU6 notes
// in this repository.  Unknown opcodes stop execution with a diagnostic.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;

public static class BiscvitProgram
{
    public static int Main(string[] args)
    {
        try
        {
            Cpu6 cpu = new Cpu6();
            using var mmuTrace = cpu.MmuTrace;
            bool headless = false;
            bool monitor = false;
            bool halt = false;
            bool printRegs = false;
            var dumps = new List<(ushort, ushort)>();
            int maxSteps = 0;
            string bootRomPath = null;
            bool bootSet = false;
            bool loadSet = false;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--help" || a == "-h") { Usage(); return 0; }
                if (a == "--oracle-server") return RunOracleServer();
                if (a == "--load" && i + 2 < args.Length) { cpu.Load(File.ReadAllBytes(args[++i]), Hex16(args[++i])); loadSet = true; }
                else if (a == "--pc" && i + 1 < args.Length) { cpu.PC = Hex16(args[++i]); bootSet = true; }
                else if (a == "--sp" && i + 1 < args.Length) cpu.SetRegPair(Cpu6.SP, Hex16(args[++i]));
                else if (a == "--boot-rom" && i + 1 < args.Length) { bootRomPath = args[++i]; if (File.Exists(bootRomPath)) { cpu.Load(File.ReadAllBytes(bootRomPath), 0xFC00); cpu.PC = 0xFC00; bootSet = true; } }
                else if (a == "--type" && i + 1 < args.Length) QueueText(cpu, args[++i]);
                else if (a == "--mmutrace" && i + 1 < args.Length) mmuTrace.Start(args[++i]);
                else if (a == "--trace") cpu.Trace = true;
                else if (a == "--floppy-trace") cpu.FloppyTrace = true;
                else if (a == "--ffc-linear-experimental") cpu.FfcLinear = true;
                else if (a == "--bare-metal") cpu.BareMetal = true;
                else if (a == "--floppy" && i + 1 < args.Length) cpu.MountFloppy(args[++i]);
                else if (a == "--hawk" && i + 1 < args.Length) cpu.MountHawk(args[++i]);
                else if (a == "--hawk0" && i + 1 < args.Length) cpu.MountHawk(0, args[++i]);
                else if (a == "--hawk1" && i + 1 < args.Length) cpu.MountHawk(1, args[++i]);
                else if (a == "--hawk-sector-size" && i + 1 < args.Length) cpu.HawkSectorSize = Int32.Parse(args[++i], CultureInfo.InvariantCulture);
                else if (a == "--hawk-sector-stride" && i + 1 < args.Length) cpu.HawkSectorStride = Int32.Parse(args[++i], CultureInfo.InvariantCulture);
                else if (a == "--hawk-sectors-per-track" && i + 1 < args.Length) cpu.HawkSectorsPerTrack = Int32.Parse(args[++i], CultureInfo.InvariantCulture);
                else if (a == "--hawk-heads" && i + 1 < args.Length) cpu.HawkHeads = Int32.Parse(args[++i], CultureInfo.InvariantCulture);
                else if (a == "--hawk-image-offset" && i + 1 < args.Length) cpu.HawkImageOffset = Int32.Parse(args[++i], CultureInfo.InvariantCulture);
                else if (a == "--floppy-sector-size" && i + 1 < args.Length) cpu.FloppySectorSize = Int32.Parse(args[++i], CultureInfo.InvariantCulture);
                else if (a == "--floppy-sectors-per-track" && i + 1 < args.Length) cpu.FloppySectorsPerTrack = Int32.Parse(args[++i], CultureInfo.InvariantCulture);
                else if (a == "--floppy-heads" && i + 1 < args.Length) cpu.FloppyHeads = Int32.Parse(args[++i], CultureInfo.InvariantCulture);
                else if (a == "--floppy-tracks" && i + 1 < args.Length) cpu.FloppyTracks = Int32.Parse(args[++i], CultureInfo.InvariantCulture);
                else if (a == "--boot-floppy") { cpu.BootFloppy(); bootSet = true; }
                else if (a == "--monitor") monitor = true;
                else if (a == "--run") headless = true;
                else if (a == "--halt") halt = true;
                else if (a == "--regs") printRegs = true;
                else if (a == "--watch" && i + 2 < args.Length) { cpu.WatchLo = Hex16(args[++i]); cpu.WatchHi = Hex16(args[++i]); }
                else if (a == "--ram-kb" && i + 1 < args.Length) cpu.RamBytes = int.Parse(args[++i]) * 1024;
                else if (a == "--sense" && i + 1 < args.Length)
                {
                    ushort sense = Hex16(args[++i]);
                    if (sense > 15) throw new ArgumentException("--sense expects a hexadecimal mask from 0 to F");
                    cpu.SenseSwitches = sense;
                }
                else if (a == "--dump") { dumps.Add((Hex16(args[++i]), Hex16(args[++i]))); }
                else if (a == "--max" && i + 1 < args.Length) maxSteps = Int32.Parse(args[++i], CultureInfo.InvariantCulture);
                else throw new ArgumentException("bad argument: " + a);
            }
            if (bootRomPath != null && !bootSet && !loadSet)
            {
                // Boot ROM file is missing: load and run the attached image
                // directly instead of dying on the missing file.
                if (cpu.IsHawkMounted(0)) { Console.WriteLine("biscvit: boot ROM not found: " + bootRomPath + " -- booting the Hawk image directly"); cpu.BootHawk(0); }
                else if (cpu.IsHawkMounted(1)) { Console.WriteLine("biscvit: boot ROM not found: " + bootRomPath + " -- booting the Hawk image directly"); cpu.BootHawk(1); }
                else if (cpu.FloppyMounted) { Console.WriteLine("biscvit: boot ROM not found: " + bootRomPath + " -- booting the floppy image directly"); cpu.BootFloppy(); }
                else throw new FileNotFoundException("boot ROM not found: " + bootRomPath, bootRomPath);
            }
            if (headless) { try { if (!halt) cpu.Run(maxSteps); } catch (Exception ex) when (printRegs || dumps.Count > 0) { Console.Error.WriteLine("biscvit: " + ex.Message); } if (printRegs) cpu.PrintRegs(); foreach (var (da, dl) in dumps) cpu.DumpMem(da, dl); }
            if (monitor) return MmuMonitor.Run(cpu);
            if (!headless) new Tui(cpu, startRunning: !halt).Run();
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine("biscvit: " + ex.Message); return 1; }
    }

    static void Usage()
    {
        Console.WriteLine("usage: biscvit [--oracle-server] [--load file addr] [--pc addr] [--sp addr] [--boot-rom file] [--type text] [--trace] [--floppy-trace] [--ffc-linear-experimental] [--floppy image] [--hawk image|--hawk0 image] [--hawk1 image] [--boot-floppy] [--halt] [--run] [--regs] [--watch lo hi] [--ram-kb n] [--dump addr len] [--max n] [--bare-metal]");
        Console.WriteLine("       front panel: --sense 0..F (hexadecimal switch mask)");
        Console.WriteLine("       floppy geometry: --floppy-sector-size n --floppy-sectors-per-track n --floppy-heads n --floppy-tracks n");
        Console.WriteLine("       Hawk geometry: --hawk-sector-size n --hawk-sector-stride n --hawk-sectors-per-track n --hawk-heads n --hawk-image-offset n");
        Console.WriteLine("       --mmutrace file: append MMU events from the first instruction");
        Console.WriteLine("       --monitor: read MMU commands from stdin (after execution if --run)");
        Console.WriteLine("TUI keys: terminal focus is normally console; F12 toggles MUX1 focus/overlay; F1 run/pause, F2 step, F3 100 steps, F4 clear HALT, F5 reset CPU, F6 breakpoint, F7 MMU, F10 quit");
    }
    static void QueueText(Cpu6 cpu, string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\\' && i + 1 < text.Length)
            {
                char n = text[++i];
                if (n == 'n') ch = '\n';
                else if (n == 'r') ch = '\r';
                else if (n == 't') ch = '\t';
                else if (n == 'e') ch = '\x1B';
                else ch = n;
            }
            cpu.QueueTerminalInput((byte)ch);
        }
    }

    static int RunOracleServer()
    {
        string line;
        while ((line = Console.In.ReadLine()) != null)
        {
            if (String.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var req = doc.RootElement;
                object resp;
                if (!req.TryGetProperty("op", out var op) || op.GetString() != "step")
                    resp = new Dictionary<string, object> { ["ok"] = false, ["error"] = "only op=step is supported" };
                else
                {
                    var cpu = new Cpu6();
                    byte[] before = cpu.RestoreOracleState(req.TryGetProperty("state", out var st) ? st : default);
                    string error = null;
                    byte instr = cpu.OracleOpcode(before);
                    try { cpu.Step(); }
                    catch (Exception ex) { error = ex.Message; }
                    resp = cpu.OracleResponse(before, error, instr);
                }
                Console.WriteLine(JsonSerializer.Serialize(resp));
            }
            catch (Exception ex)
            {
                Console.WriteLine(JsonSerializer.Serialize(new Dictionary<string, object> { ["ok"] = false, ["error"] = ex.Message }));
            }
            Console.Out.Flush();
        }
        return 0;
    }

    public static ushort Hex16(string s)
    {
        s = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s.Substring(2) : s;
        return UInt16.Parse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    }
}

public sealed class Tui
{
    readonly Cpu6 cpu;
    readonly StringBuilder term = new StringBuilder();
    readonly StringBuilder mux1Term = new StringBuilder();
    readonly StringBuilder cookedInput = new StringBuilder();
    readonly ushort[] lastPairs = new ushort[8];
    ushort lastPc;
    ushort memAt;
    ushort resetPc;
    bool running;
    bool haveLast;
    bool followPc = true;
    bool mux1Visible;
    int stepsPerTick = 250;
    int refreshMs = 100;
    long steps;
    string status = "ready";
    string[] frame = Array.Empty<string>();
    int frameWidth, frameHeight;

    public Tui(Cpu6 cpu, bool startRunning = true)
    {
        this.cpu = cpu;
        running = startRunning;
        memAt = cpu.PC;
        resetPc = cpu.PC;
        Snapshot();
        cpu.TerminalOutput += ch => AppendTerminal(term, ch);
        cpu.Mux1Output += ch => AppendTerminal(mux1Term, ch);
    }

    void AppendTerminal(StringBuilder target, char ch)
    {
        int c = ch;
        if (c >= 0x80) c &= 0x7F; // Centurion terminal strings often carry the high bit.
        if (c == '\r') return;
        if (c == '\b') { if (target.Length > 0) target.Length--; return; }
        if (c == '\f') { target.Clear(); return; }
        if (target.Length > 4096) target.Remove(0, 1024);
        target.Append((char)c);
    }

    public void Run()
    {
        bool oldCursor = true;
        try
        {
            try { Console.CursorVisible = false; } catch { }
            Draw();
            long lastDraw = Environment.TickCount64;
            while (true)
            {
                if (running && !cpu.Halted)
                {
                    for (int i = 0; i < stepsPerTick && running && !cpu.Halted; i++)
                    {
                        if (cpu.Breakpoint >= 0 && cpu.PC == cpu.Breakpoint) { running = false; status = "breakpoint"; break; }
                        if (!StepOne()) break;
                    }
                    if (followPc) memAt = (ushort)(cpu.PC & 0xFFF0);
                    long now = Environment.TickCount64;
                    if (!running || cpu.Halted || now - lastDraw >= refreshMs) { Draw(); lastDraw = now; }
                }
                if (!Console.KeyAvailable) { System.Threading.Thread.Sleep(running ? 1 : 25); continue; }
                var k = Console.ReadKey(true);
                if (k.Key == ConsoleKey.F10) break;
                if (k.Key == ConsoleKey.F12) { mux1Visible = !mux1Visible; status = mux1Visible ? "MUX1 focus" : "console focus"; Draw(); continue; }
                Handle(k); Draw();
            }
        }
        finally { Console.ResetColor(); try { Console.Clear(); } catch { } try { Console.CursorVisible = oldCursor; } catch { } }
    }

    bool StepOne()
    {
        try { cpu.Step(); steps++; return true; }
        catch (Exception ex) { running = false; status = ex.Message; return false; }
    }

    void Handle(ConsoleKeyInfo k)
    {
        try
        {
            switch (k.Key)
            {
                case ConsoleKey.F1:
                    if (cpu.Halted) cpu.ClearHalt();
                    running = !running;
                    status = running ? "running" : "paused";
                    return;
                case ConsoleKey.F2:
                    running = false;
                    if (!cpu.Halted) StepOne();
                    status = "stepped";
                    return;
                case ConsoleKey.F3:
                    running = false;
                    for (int i = 0; i < 100 && !cpu.Halted; i++) if (!StepOne()) break;
                    status = "+100 steps";
                    return;
                case ConsoleKey.F4:
                    cpu.ClearHalt();
                    status = "HALT cleared";
                    return;
                case ConsoleKey.F5:
                    ResetCpu();
                    return;
                case ConsoleKey.F6:
                    string s = Prompt("breakpoint hex (blank clears)");
                    cpu.Breakpoint = s.Length == 0 ? -1 : BiscvitProgram.Hex16(s);
                    status = cpu.Breakpoint < 0 ? "breakpoint cleared" : "breakpoint " + cpu.Breakpoint.ToString("X4");
                    return;
                case ConsoleKey.F7:
                    running = false;
                    status = "paused";
                    try
                    {
                        Console.Clear();
                        Console.CursorVisible = true;
                        MmuMonitor.Run(cpu);
                    }
                    finally
                    {
                        frame = Array.Empty<string>();
                        Console.CursorVisible = false;
                    }
                    return;
                default:
                    if (mux1Visible) SendMux1Key(k);
                    else SendTerminalKey(k);
                    return;
            }
        }
        catch (Exception ex) { running = false; status = ex.Message; }
    }

    void ResetCpu()
    {
        string s = Prompt("reset PC (blank default " + resetPc.ToString("X4") + ")");
        ushort pc = s.Length == 0 ? resetPc : BiscvitProgram.Hex16(s);
        cpu.Reset(pc);
        resetPc = pc;
        running = false;
        followPc = true;
        memAt = (ushort)(cpu.PC & 0xFFF0);
        Snapshot();
        status = "CPU reset PC=" + pc.ToString("X4");
    }

    void SendMux1Key(ConsoleKeyInfo k)
    {
        if ((k.Modifiers & ConsoleModifiers.Control) != 0 && k.Key >= ConsoleKey.A && k.Key <= ConsoleKey.Z)
        {
            cpu.QueueMux1Input((byte)(k.Key - ConsoleKey.A + 1));
            return;
        }
        if (!char.IsControl(k.KeyChar)) cpu.QueueMux1Input((byte)k.KeyChar);
        else if (k.Key == ConsoleKey.Enter) cpu.QueueMux1Input((byte)'\r');
        else if (k.Key == ConsoleKey.Backspace) cpu.QueueMux1Input(0x08);
        else if (k.Key == ConsoleKey.Tab) cpu.QueueMux1Input(0x09);
        else if (k.Key == ConsoleKey.Escape) cpu.QueueMux1Input(0x1B);
    }

    void SendTerminalKey(ConsoleKeyInfo k)
    {
        // COMMAND is line-oriented and its tiny parser dispatches on the first
        // character.  Do local cooking there so "s<backspace>.sta" reaches cvit
        // as just ".sta" instead of being rejected before backspace arrives.
        if (cpu.CvitMode == "COMMAND")
        {
            if (k.Key == ConsoleKey.Enter)
            {
                foreach (char ch in cookedInput.ToString()) cpu.QueueTerminalInput((byte)ch);
                cpu.QueueTerminalInput((byte)'\r');
                cookedInput.Clear();
                return;
            }
            if (k.Key == ConsoleKey.Backspace) { if (cookedInput.Length > 0) cookedInput.Length--; return; }
            if (k.Key == ConsoleKey.Escape) { cookedInput.Clear(); return; }
            if (!char.IsControl(k.KeyChar)) cookedInput.Append(k.KeyChar);
            return;
        }
        if ((k.Modifiers & ConsoleModifiers.Alt) != 0) cpu.QueueTerminalInput(0x1B);
        if ((k.Modifiers & ConsoleModifiers.Control) != 0 && k.Key >= ConsoleKey.A && k.Key <= ConsoleKey.Z)
        {
            cpu.QueueTerminalInput((byte)(k.Key - ConsoleKey.A + 1));
            return;
        }
        if (!char.IsControl(k.KeyChar)) cpu.QueueTerminalInput((byte)k.KeyChar);
        else if (k.Key == ConsoleKey.Enter) cpu.QueueTerminalInput((byte)'\r');
        else if (k.Key == ConsoleKey.Backspace) cpu.QueueTerminalInput(0x08);
        else if (k.Key == ConsoleKey.Tab) cpu.QueueTerminalInput(0x09);
        else if (k.Key == ConsoleKey.Escape) cpu.QueueTerminalInput(0x1B);
    }

    void EditMemory()
    {
        string a = Prompt("edit address");
        if (a.Length == 0) return;
        ushort addr = BiscvitProgram.Hex16(a);
        string bytes = Prompt("hex bytes");
        if (bytes.Length == 0) return;
        string[] parts = bytes.Split(new char[] { ' ', '\t', ',' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            int v = Int32.Parse(parts[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if (v < 0 || v > 0xFF) throw new ArgumentException("byte out of range: " + parts[i]);
            cpu.Poke((ushort)(addr + i), (byte)v);
        }
        memAt = (ushort)(addr & 0xFFF0);
        followPc = false;
        status = $"wrote {parts.Length} byte(s) at {addr:X4}";
    }

    string Prompt(string label)
    {
        int h = SafeHeight(), w = SafeWidth();
        var input = new StringBuilder();
        string prefix = label + ": ";
        try { Console.CursorVisible = true; } catch { }
        while (true)
        {
            string text = prefix + input;
            if (text.Length >= w) text = text.Substring(text.Length - w + 1);
            Put(0, h - 1, Pad(text, w));
            int cx = Math.Min(w - 1, text.Length);
            try { Console.SetCursorPosition(cx, h - 1); } catch { }

            var k = Console.ReadKey(true);
            if (k.Key == ConsoleKey.Enter) break;
            if (k.Key == ConsoleKey.Escape) { input.Clear(); break; }
            if (k.Key == ConsoleKey.Backspace) { if (input.Length > 0) input.Length--; continue; }
            if (!char.IsControl(k.KeyChar)) input.Append(k.KeyChar);
        }
        try { Console.CursorVisible = false; } catch { }
        return input.ToString().Trim();
    }

    void Draw()
    {
        int w = SafeWidth(), h = SafeHeight();
        if (w < 40 || h < 5) return;
        EnsureFrame(w, h);
        Console.SetCursorPosition(0, 0);
        Console.ForegroundColor = ConsoleColor.White; Console.BackgroundColor = ConsoleColor.DarkBlue;
        Put(0, 0, Pad($" biscvit console  PC {cpu.PC:X4}  {(cpu.Halted ? "HALT" : running ? "RUN" : "PAUSE")}  {(cpu.MmuTrace.Enabled ? "[MMU trace] " : "")}{status}", w));
        Console.ResetColor();

        DrawTerminal(0, 2, w, Math.Max(1, h - 3));
        if (mux1Visible) DrawMux1Overlay(w, h);
        DrawButtons(0, h - 1, w);
        Snapshot();
    }


    void DrawMux1Overlay(int screenWidth, int screenHeight)
    {
        const int preferredWidth = 80;
        const int preferredBodyHeight = 24;
        const int consoleGutter = 8;

        int width = screenWidth >= preferredWidth + consoleGutter
            ? preferredWidth
            : Math.Max(20, screenWidth - consoleGutter);
        int x = Math.Max(0, screenWidth - width); // keep MUX1 pinned to the far right.
        int y = 2;
        int availableHeight = screenHeight - y - 1; // leave the function-key row visible.
        int height = Math.Min(preferredBodyHeight + 1, availableHeight); // title + body.
        if (width < 20 || height < 6) return;

        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.BackgroundColor = ConsoleColor.DarkBlue;
        Put(x, y, BoxTitle(" MUX1 MMIO F202/F203 - F12 closes ", width));
        string[] lines = mux1Term.ToString().Replace("\r", "").Split('\n');
        int body = height - 1;
        int start = Math.Max(0, lines.Length - body);
        for (int i = 0; i < body; i++)
        {
            string line = start + i < lines.Length ? lines[start + i] : "";
            if (line.Length > width) line = line.Substring(line.Length - width);
            Put(x, y + 1 + i, Pad(line, width));
        }
        Console.ResetColor();
    }

    void DrawButtons(int x, int y, int width)
    {
        string run = running ? "Pause" : "Run";
        string brk = cpu.Breakpoint < 0 ? "BRK ----" : $"BRK {cpu.Breakpoint:X4}";
        string[] buttons = new[]
        {
            $"[F1 {run}]",
            "[F2 Step]",
            "[F3 +100]",
            "[F4 ClrHalt]",
            "[F5 Reset]",
            $"[F6 {brk}]",
            "[F7 MMU]",
            $"[F12 MUX1 {(mux1Visible ? "On" : "Off")}]",
            "[F10 Quit]"
        };
        string line = string.Join(" ", buttons);
        if (line.Length > width) line = line.Substring(0, width);
        Console.ForegroundColor = ConsoleColor.Black;
        Console.BackgroundColor = ConsoleColor.Gray;
        Put(x, y, Pad(line, width));
        Console.ResetColor();
    }

    void DrawDivider(int x, int y, int height)
    {
        Console.ForegroundColor = ConsoleColor.DarkGray;
        for (int i = 0; i < height; i++) PutRaw(x, y + i, "│");
        Console.ResetColor();
    }

    void DrawRegs(int x, int y, int width)
    {
        Put(x, y-1, BoxTitle(" CPU ", width));
        Put(x, y, Pad($"PC {cpu.PC:X4}  FLAGS {cpu.Flags}  IPL {cpu.Ipl:X1}  {(cpu.Halted ? "HALT" : running ? "RUN " : "PAUSE")}  BRK {(cpu.Breakpoint < 0 ? "----" : cpu.Breakpoint.ToString("X4"))}", width));
        DrawRegLine(x, y+1, new[] { Cpu6.AX, Cpu6.BX, Cpu6.RT, Cpu6.DX }, new[] { "AX", "BX", "RT", "DX" });
        DrawRegLine(x, y+2, new[] { Cpu6.EX, Cpu6.SP, Cpu6.GX, Cpu6.HX }, new[] { "EX", "SP", "GX", "HX" });
        Put(x, y+3, Pad("OP " + DecodeAt(cpu.PC), width));
    }

    string DecodeAt(ushort pc)
    {
        byte op = cpu.Peek(pc), b1 = cpu.Peek((ushort)(pc + 1)), b2 = cpu.Peek((ushort)(pc + 2));
        string bytes = $"{op:X2}";
        string inst, args = "";
        if (op < 0x10)
        {
            inst = op switch { 0x00 => "HALT", 0x01 => "NOP", 0x02 => "SF", 0x03 => "RF", 0x04 => "EI", 0x05 => "DI", 0x06 => "SL", 0x07 => "RL", 0x08 => "CL", 0x09 => "RSR", 0x0A => "RI", 0x0B => "RIM", 0x0D => "PCX", 0x0E => "DLY", 0x0F => "RSV", _ => "LOW" };
        }
        else if (op < 0x20)
        {
            sbyte off = unchecked((sbyte)b1);
            bytes += $" {b1:X2}";
            inst = BranchName(op & 15);
            args = $"{(ushort)(pc + 2 + off):X4}";
        }
        else if (op < 0x30)
        {
            inst = (op & 7) switch { 0 => "INRB", 1 => "DCRB", 2 => "CLRB", 3 => "NOTB", 4 => "SRLB", 5 => "SLLB", 6 => "RRCB", 7 => "RLCB", _ => "MISC8" };
            if ((op & 8) == 0) { bytes += $" {b1:X2}"; args = $"{ByteReg(b1 >> 4)}" + ((b1 & 15) != 0 ? $",#{(b1 & 15) + 1}" : ""); }
            else args = "AL";
            if (op == 0x2E) { bytes += $" {b1:X2}"; inst = new[] { "WPF", "RPF", "WPF1", "RPF1", "WPFH", "RPFH" }.ElementAtOrDefault(b1 >> 4) ?? "PAGE?"; args = $"mode {(b1 >> 2) & 3},{b1 & 3}"; }
            if (op == 0x2F) { bytes += $" {b1:X2}"; inst = "DMA"; args = $"{b1:X2}"; }
        }
        else if (op < 0x40)
        {
            inst = (op & 7) switch { 0 => "INR", 1 => "DCR", 2 => "CLR", 3 => "NOT", 4 => "SRL", 5 => "SLL", 6 => "RRC", 7 => "RLC", _ => "MISC16" };
            if ((op & 8) == 0) { bytes += $" {b1:X2}"; args = $"{PairReg((b1 >> 4) >> 1)}" + ((b1 & 15) != 0 ? $",#{(b1 & 15) + 1}" : ""); }
            else args = (op == 0x3E || op == 0x3F) ? "RT" : "AX";
        }
        else if (op < 0x50)
        {
            inst = (op & 7) switch { 0 => "ADDB", 1 => "SUBB", 2 => "ANDB", 3 => "ORB", 4 => "XORB", 5 => "XFRB", 7 => "MEM", _ => "ALU8" };
            if (op == 0x47) { bytes += $" {b1:X2} {b2:X2} ..."; args = MemArgs(pc); }
            else if ((op & 8) == 0) { bytes += $" {b1:X2}"; args = $"{ByteReg(b1 >> 4)},{ByteReg(b1 & 15)}"; }
            else args = $"AL,{ImplicitByteDest(op)}";
        }
        else if (op < 0x60)
        {
            inst = (op & 7) switch { 0 => "ADD", 1 => "SUB", 2 => "AND", 3 => "OR", 4 => "XOR", 5 => "XFR", _ => "ALU16" };
            if ((op & 8) == 0)
            {
                bytes += $" {b1:X2}";
                int mode = b1 & 0x11;
                if (mode != 0) bytes += $" {b2:X2} {cpu.Peek((ushort)(pc + 3)):X2}";
                args = Alu16Args(pc, b1, mode);
            }
            else args = $"AX,{ImplicitWordDest(op)}";
        }
        else if (op == 0x66)
        {
            bytes += $" {b1:X2}";
            inst = "SVC";
            args = $"#{b1:X2}";
        }
        else if (op == 0x67 && b1 == 0x4A && b2 == 0x86)
        {
            bytes += $" {b1:X2} {b2:X2}";
            inst = "MEMCPY";
            args = "AL+1,[EX],[DX]";
        }
        else if (op == 0x6E || op == 0x6F)
        {
            bytes += $" {b1:X2} {b2:X2}";
            inst = op == 0x6E ? "LST" : "SST";
            args = $"[{(b1 << 8) | b2:X4}]";
        }
        else if (op < 0x70)
        {
            var a = AddrArg(pc, 2, op & 7, out int len);
            bytes += Bytes(pc, 1, len - 1);
            inst = (op & 8) != 0 ? "STR" : "LDR";
            args = (op & 8) != 0 ? $"RT,{a}" : $"RT,{a}";
        }
        else if (op < 0x80)
        {
            if (op == 0x7E || op == 0x7F) { bytes += $" {b1:X2}"; inst = op == 0x7E ? "PUSH" : "POP"; args = ByteRange(b1); }
            else if (op == 0x77 || op == 0x78) { bytes += $" {b1:X2}"; inst = op == 0x77 ? "MULU" : "DIVU"; args = $"{PairReg((b1 >> 4) >> 1)},{PairReg((b1 & 15) >> 1)}"; }
            else
            {
                var a = JumpArg(pc, op & 7, out int len);
                bytes += Bytes(pc, 1, len - 1);
                inst = (op & 8) != 0 ? "CALL" : "JMP";
                args = a;
            }
        }
        else if (op == 0xD7 || op == 0xE6)
        {
            bytes += $" {b1:X2}";
            inst = op == 0xD7 ? "ILST" : "ILLD";
            args = $"IL{b1 >> 4}({PairReg((b1 & 15) >> 1)}),AX";
        }
        else if (op == 0xF6)
        {
            bytes += $" {b1:X2} {b2:X2}";
            inst = "XIO";
            args = $"{ByteReg((b1 & 0x20) != 0 ? Cpu6.BL : Cpu6.AL)},[EX{unchecked((sbyte)b2):+0;-0;0}]";
        }
        else
        {
            int m = op & 15;
            var a = AddrArg(pc, ((op & 0x10) != 0) ? 2 : 1, m, out int len);
            bytes += Bytes(pc, 1, len - 1);
            bool word = (op & 0x10) != 0, b = (op & 0x40) != 0;
            bool store = (op & 0x20) != 0;
            inst = (store ? "ST" : "LD") + (word ? "" : "B");
            string r = word ? (b ? "BX" : "AX") : (b ? "BL" : "AL");
            args = store ? $"{r},{a}" : $"{r},{a}";
        }
        return $"{pc:X4}: {bytes,-14} {inst} {args}".TrimEnd();
    }

    string BranchName(int n) => n switch { 0 => "BC", 1 => "BNC", 2 => "BN", 3 => "BP", 4 => "BZ", 5 => "BNZ", 6 => "BLT", 7 => "BGE", 8 => "BGT", 9 => "BLE", 10 => "BS1", 11 => "BS2", 12 => "BS3", 13 => "BS4", _ => "BR" };
    string PairReg(int r) => (r & 7) switch { 0 => "AX", 1 => "BX", 2 => "RT", 3 => "DX", 4 => "EX", 5 => "SP", 6 => "GX", _ => "HX" };
    string ByteReg(int r) => (r & 15) switch { 0 => "AH", 1 => "AL", 2 => "BH", 3 => "BL", 4 => "RH", 5 => "RL", 6 => "DH", 7 => "DL", 8 => "EH", 9 => "EL", 10 => "SH", 11 => "SL", 12 => "GH", 13 => "GL", 14 => "HH", _ => "HL" };
    string ImplicitWordDest(int op) => op switch { 0x5B => "RT", 0x5C => "DX", 0x5D => "BX", 0x5E => "EX", 0x5F => "SP", _ => "BX" };
    string ImplicitByteDest(int op) => op switch { 0x4B => "RL", 0x4C => "DL", 0x4D => "BL", 0x4E => "EL", 0x4F => "SL", _ => "BL" };
    string Bytes(ushort pc, int start, int count) { var s = new StringBuilder(); for (int i = 0; i < count; i++) s.Append($" {cpu.Peek((ushort)(pc + start + i)):X2}"); return s.ToString(); }
    ushort WordAt(ushort a) => (ushort)((cpu.Peek(a) << 8) | cpu.Peek((ushort)(a + 1)));
    string JumpArg(ushort pc, int mode, out int len)
    {
        len = 1;
        if (mode == 1) { len = 3; return $"{WordAt((ushort)(pc + 1)):X4}"; }
        if (mode == 2) { len = 3; return $"[{WordAt((ushort)(pc + 1)):X4}]"; }
        if (mode == 3) { len = 2; return $"{(ushort)(pc + 2 + unchecked((sbyte)cpu.Peek((ushort)(pc + 1)))):X4}"; }
        if (mode == 4) { len = 2; return $"[{(ushort)(pc + 2 + unchecked((sbyte)cpu.Peek((ushort)(pc + 1)))):X4}]"; }
        if (mode == 5) { len = 2; return $"[AX{unchecked((sbyte)cpu.Peek((ushort)(pc + 1))):+0;-0;0}]"; }
        return "?";
    }
    string AddrArg(ushort pc, int size, int mode, out int len)
    {
        len = 1;
        if (mode == 0) { len = 1 + size; return size == 1 ? $"#{cpu.Peek((ushort)(pc + 1)):X2}" : $"#{WordAt((ushort)(pc + 1)):X4}"; }
        if (mode == 1) { len = 3; return $"{WordAt((ushort)(pc + 1)):X4}"; }
        if (mode == 2) { len = 3; return $"[{WordAt((ushort)(pc + 1)):X4}]"; }
        if (mode == 3) { len = 2; return $"{(ushort)(pc + 2 + unchecked((sbyte)cpu.Peek((ushort)(pc + 1)))):X4}"; }
        if (mode == 4) { len = 2; return $"[{(ushort)(pc + 2 + unchecked((sbyte)cpu.Peek((ushort)(pc + 1)))):X4}]"; }
        if (mode == 5) return IndexedArg(pc, size, out len);
        return PairReg(mode & 7);
    }
    string IndexedArg(ushort pc, int size, out int len)
    {
        byte idx = cpu.Peek((ushort)(pc + 1));
        len = ((idx & 8) != 0) ? 3 : 2;
        string r = PairReg((idx >> 4) >> 1);
        string pre = (idx & 3) == 2 ? "-" : "";
        string post = (idx & 3) == 1 ? "+" : "";
        string disp = (idx & 8) != 0 ? $"{unchecked((sbyte)cpu.Peek((ushort)(pc + 2))):+0;-0;0}" : "";
        string s = $"[{pre}{r}{post}{disp}]";
        return (idx & 4) != 0 ? $"@{s}" : s;
    }
    string Alu16Args(ushort pc, byte e, int mode)
    {
        string s = PairReg((e >> 4) >> 1), d = PairReg((e & 15) >> 1);
        if (mode == 0) return $"{s},{d}";
        ushort w = WordAt((ushort)(pc + 2));
        string src = (mode & 1) != 0 ? $"[{w:X4}]" : $"#{w:X4}";
        if (mode == 0x11) src = $"[{s}+{w:X4}]";
        return $"{src},{d}";
    }
    string ByteRange(byte e) => $"{ByteReg(e >> 4)}..{ByteReg(((e >> 4) + (e & 15)) & 15)}";
    string MemArgs(ushort pc)
    {
        byte ib = cpu.Peek((ushort)(pc + 1));
        int selector = ib >> 4;
        if (selector == 4 || selector == 9) return $"#{cpu.Peek((ushort)(pc + 3)):X2},{WordAt((ushort)(pc + 4)):X4},len {cpu.Peek((ushort)(pc + 2)) + 1}";
        return $"{ib:X2}";
    }

    void DrawRegLine(int x, int y, int[] regs, string[] names)
    {
        int col = x;
        for (int i = 0; i < regs.Length; i++)
        {
            ushort v = cpu.GetRegPair(regs[i]);
            bool changed = haveLast && v != lastPairs[regs[i]];
            Console.ForegroundColor = changed ? ConsoleColor.Cyan : ConsoleColor.Gray;
            PutRaw(col, y, $"{names[i]} {v:X4}  ");
            col += 9;
        }
        Console.ResetColor();
    }

    void DrawMemory(int x, int y, int rows, int width)
    {
        Put(x, y-1, BoxTitle(" Memory ", width));
        for (int r = 0; r < rows; r++)
        {
            ushort a = (ushort)(memAt + r * 16);
            var line = new StringBuilder(); line.AppendFormat("{0:X4}: ", a);
            for (int i = 0; i < 16; i++) line.AppendFormat("{0:X2} ", cpu.Peek((ushort)(a + i)));
            line.Append(' ');
            for (int i = 0; i < 16; i++) { byte b = cpu.Peek((ushort)(a + i)); line.Append(b >= 32 && b < 127 ? (char)b : '.'); }
            bool pcRow = cpu.PC >= a && cpu.PC < (ushort)(a + 16);
            if (pcRow) { Console.ForegroundColor = ConsoleColor.Black; Console.BackgroundColor = ConsoleColor.DarkYellow; }
            Put(x, y+r, Pad(line.ToString(), width));
            if (pcRow) Console.ResetColor();
        }
    }

    void DrawHelp(int x, int y, int width)
    {
        if (width <= 0) return;
        Put(x, y - 1, BoxTitle(" Help ", width));
        Console.ForegroundColor = ConsoleColor.Yellow;
        Put(x, y,     Pad("Alt-= focus terminal   s step   r run/pause   n +100", width));
        Put(x, y + 1, Pad("c clear HALT   Ctrl-R reset   +/- speed   [/ ] refresh", width));
        Put(x, y + 2, Pad("arrows/page memory   g goto   m edit   p PC   b break   q quit", width));
        Console.ResetColor();
    }

    void DrawTerminal(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        Put(x, y-1, BoxTitle(" Console MMIO F201 ", width));
        string display = term.ToString();
        if (cpu.CvitMode == "COMMAND" && cookedInput.Length != 0) display += cookedInput.ToString();
        string[] lines = display.Replace("\r", "").Split('\n');
        int start = Math.Max(0, lines.Length - height);
        for (int i = 0; i < height; i++)
        {
            string line = start + i < lines.Length ? lines[start + i] : "";
            if (line.Length > width) line = line.Substring(line.Length - width);
            Put(x, y+i, Pad(line, width));
        }
    }

    void DrawDevices(int x, int y, int width, int rows)
    {
        if (width <= 0 || rows <= 0) return;
        Put(x, y-1, BoxTitle(" Devices ", width));
        string[] lines = new string[]
        {
            $"Terminal F201  inq {cpu.TerminalInputCount}  out {term.Length} chars",
            $"MUX1 F202/F203 inq {cpu.Mux1InputCount}  out {mux1Term.Length} chars  {(mux1Visible ? "focus" : "idle")}",
            $"Floppy F140    {(cpu.FloppyMounted ? "mounted" : "not mounted")}",
            $"  cmd {cpu.FloppyCommand:X2}  status {cpu.FloppyStatus:X2}  unit {cpu.FloppyUnit:X2}",
            $"  track {cpu.FloppyTrack:D2}  sector {cpu.FloppySector:D2}  head {cpu.FloppyHead:D1}  size {cpu.FloppySectorSize}",
            $"  geometry {cpu.FloppyTracks}T/{cpu.FloppyHeads}H/{cpu.FloppySectorsPerTrack}S",
            $"DMA            addr {cpu.DmaAddr:X4}  count {cpu.DmaCount:X4}  mode {cpu.DmaMode:X2}",
            $"FFC F800       cmd {cpu.FfcCommand:X2}  status {cpu.FfcStatus:X2}  result {cpu.FfcResult:X2}  buflen {cpu.FfcCommandLength}",
            $"Hawk F140      {(cpu.HawkMounted ? "mounted" : "not mounted")} cmd {cpu.HawkCommand:X2} status {cpu.HawkStatus:X2}/{cpu.HawkDriveStatus:X2}",
            $"  unit {cpu.HawkUnit:X2} addr {cpu.HawkSectorAddress:X4} cyl {cpu.HawkCylinder} head {cpu.HawkHead} sec {cpu.HawkSector}",
            $"Memory         64K RAM",
            $"Interrupts     IPL {cpu.Ipl:X1}  depth {cpu.InterruptDepth}  FLAGS {cpu.Flags}",
            $"Breakpoint     {(cpu.Breakpoint < 0 ? "----" : cpu.Breakpoint.ToString("X4"))}"
        };
        for (int i = 0; i < rows; i++)
            Put(x, y + i, Pad(i < lines.Length ? lines[i] : "", width));
    }

    void Snapshot()
    {
        for (int i = 0; i < lastPairs.Length; i++) lastPairs[i] = cpu.GetRegPair(i);
        lastPc = cpu.PC;
        haveLast = true;
    }

    static string BoxTitle(string s, int width)
    {
        if (width <= s.Length) return Pad(s, width);
        return s + new string('─', width - s.Length);
    }
    static int SafeWidth() { try { return Math.Max(1, Console.WindowWidth); } catch { return 80; } }
    static int SafeHeight() { try { return Math.Max(1, Console.WindowHeight); } catch { return 24; } }
    static string Pad(string s, int width) { if (width <= 0) return ""; if (s.Length > width) return s.Substring(0, width); return s + new string(' ', width - s.Length); }
    void EnsureFrame(int w, int h)
    {
        if (frameWidth == w && frameHeight == h && frame.Length == h) return;
        frameWidth = w;
        frameHeight = h;
        frame = new string[h];
        for (int i = 0; i < h; i++) frame[i] = new string('\0', w);
        try { Console.Clear(); } catch { }
    }
    void InvalidateFrameRow(int y)
    {
        if (y >= 0 && y < frame.Length) frame[y] = new string('\0', frameWidth);
    }
    void Put(int x, int y, string s)
    {
        int w = SafeWidth(), h = SafeHeight();
        if (x < 0 || y < 0 || x >= w || y >= h) return;
        string text = Pad(s, Math.Min(s.Length, w - x));
        if (frame.Length == h && y < frame.Length && frame[y].Length == w)
        {
            string old = frame[y].Substring(x, text.Length);
            if (old == text) return;
            var row = new StringBuilder(frame[y]);
            row.Remove(x, text.Length);
            row.Insert(x, text);
            frame[y] = row.ToString();
        }
        try { Console.SetCursorPosition(x, y); Console.Write(text); } catch { }
    }
    void PutRaw(int x, int y, string s) => Put(x, y, s);
}

public sealed class CvitFileSystem
{
    public const int PageSize = 200;
    public const int SystemDataSector = 0x20;
    public const int SystemUalSector = 0x12;
    public const int HelpDataSector = 0x100;
    public const int HelpUalSector = 0x18;
    const int DirectoryRowSize = 16;
    const int DirectoryFirstRow = 16;
    const int DirectoryPageBytes = PageSize;
    const int MemberNameLength = 10;

    readonly byte[] image;
    readonly Func<int, int> imageOffsetForSector;
    readonly int sectorSize;
    readonly Action save;

    public CvitFileSystem(byte[] image, Func<int, int> imageOffsetForSector, int sectorSize, Action save)
    {
        this.image = image;
        this.imageOffsetForSector = imageOffsetForSector;
        this.sectorSize = sectorSize;
        this.save = save;
    }

    public bool TryReadMember(string name, out byte[] data) => TryReadMember("/SYSTEM", name, out data);

    public bool TryReadMember(string prefix, string name, out byte[] data)
    {
        data = Array.Empty<byte>();
        if (!TryFindMember(prefix, name, out int page, out int capacity)) return false;
        if (!TryLibrary(prefix, out int dataSector, out _)) return false;
        byte[] raw = ReadLibraryPages(dataSector, page, capacity);
        int end = raw.Length;
        if (raw.Length >= 9 && raw[0] == (byte)'C' && raw[1] == (byte)'V')
        {
            int declared = 9 + ((raw[6] << 8) | raw[7]);
            if (declared <= raw.Length) end = declared;
        }
        else while (end > 0 && (raw[end - 1] == 0 || raw[end - 1] == 0x20)) end--;
        data = new byte[end];
        Buffer.BlockCopy(raw, 0, data, 0, end);
        return true;
    }

    public bool TryReadTextMember(string name, out string text) => TryReadTextMember("/SYSTEM", name, out text);

    public bool TryReadTextMember(string prefix, string name, out string text)
    {
        text = "";
        if (!TryReadMember(prefix, name, out byte[] data)) return false;
        text = Encoding.ASCII.GetString(data);
        return true;
    }

    public bool WriteTextMember(string name, string text, bool createIfMissing, out string error) => WriteTextMember("/SYSTEM", name, text, createIfMissing, out error);

    public bool WriteTextMember(string prefix, string name, string text, bool createIfMissing, out string error)
    {
        error = "";
        byte[] data = Encoding.ASCII.GetBytes(text);
        if (!TryFindMember(prefix, name, out int page, out int capacity))
        {
            if (!createIfMissing) { error = "?NO FILE"; return false; }
            if (!CreateFixedMember(prefix, name, "TXT", data.Length)) { error = data.Length > sectorSize ? "?TOO BIG" : "?NO FILE"; return false; }
            if (!TryFindMember(prefix, name, out page, out capacity)) { error = "?NO FILE"; return false; }
        }
        else if (data.Length > capacity && !RelocateMember(prefix, name, data.Length, out page, out capacity))
        {
            error = "?TOO BIG"; return false;
        }
        if (!TryLibrary(prefix, out int dataSector, out _)) { error = "?NO LIBRARY"; return false; }
        if (data.Length > capacity) { error = "?TOO BIG"; return false; }
        for (int pos = 0; pos < capacity; pos += PageSize)
        {
            int offset = MemberOffset(dataSector, page + pos / PageSize);
            int count = Math.Min(PageSize, capacity - pos);
            if (!RangeOk(offset, count)) { error = "?TOO BIG"; return false; }
            Array.Fill<byte>(image, 0x20, offset, count);
            int copy = Math.Min(count, Math.Max(0, data.Length - pos));
            if (copy > 0) Buffer.BlockCopy(data, pos, image, offset, copy);
        }
        save();
        return true;
    }

    public bool CreateFixedMember(string name, string type = "TXT") => CreateFixedMember("/SYSTEM", name, type);

    public bool CreateFixedMember(string prefix, string name, string type = "TXT") => CreateFixedMember(prefix, name, type, 0);

    public bool CreateFixedMember(string prefix, string name, string type, int minBytes)
    {
        if (String.IsNullOrWhiteSpace(name) || name.Length > MemberNameLength) return false;
        if (!TryLibrary(prefix, out int dataSector, out int ualSector)) return false;
        if (TryFindMember(prefix, name, out _, out _)) return true;
        int dir = imageOffsetForSector(dataSector);
        if (!RangeOk(dir, sectorSize)) return false;
        int dirBytes = LibraryDirectoryBytes(dataSector);
        int term = -1;
        for (int row = DirectoryFirstRow; row + DirectoryRowSize + 1 < dirBytes; row += DirectoryRowSize)
        {
            int off = DirectoryOffset(dataSector, row);
            if (!RangeOk(off, DirectoryRowSize)) return false;
            if (image[off] == 0x84 && image[off + 1] == 0x8D) { term = row; break; }
        }
        if (term < 0) return false;
        int sectors = Math.Max(1, (Math.Max(0, minBytes) + sectorSize - 1) / sectorSize);
        if (!AllocateExtent(dataSector, ualSector, sectors, out int newPage)) return false;
        WriteDirectoryRow(DirectoryOffset(dataSector, term), name, newPage, TypeCode(type));
        int nextRow = DirectoryOffset(dataSector, term + DirectoryRowSize);
        image[nextRow] = 0x84;
        image[nextRow + 1] = 0x8D;
        save();
        return true;
    }

    // Append fresh sectors at the end of a library data area and
    // return the page number of the first one.  Allocation is append-only:
    // the UAL high-water mark only ever moves up.
    bool AllocateExtent(int dataSector, int ualSector, int sectors, out int newPage)
    {
        newPage = 0;
        int ual = imageOffsetForSector(ualSector);
        if (!RangeOk(ual, sectorSize)) return false;
        int nsec = ((image[ual] << 8) | image[ual + 1]) + 1;
        int newSector = dataSector + nsec;
        if (dataSector == SystemDataSector && newSector + sectors > HelpDataSector) return false;
        for (int s = 0; s < sectors; s++)
            if (!RangeOk(imageOffsetForSector(newSector + s), sectorSize)) return false;
        for (int s = 0; s < sectors; s++)
        {
            Array.Fill<byte>(image, 0x20, imageOffsetForSector(newSector + s), sectorSize);
            AppendUalSector(ualSector, newSector + s);
        }
        int last = nsec + sectors - 1;
        image[ual] = (byte)(last >> 8);
        image[ual + 1] = (byte)last;
        newPage = nsec * 2;
        return true;
    }

    // Move an existing member to a fresh extent of at least minBytes.  The
    // old extent is orphaned (append-only allocation; a compaction pass
    // reclaims it).  Only the page field of the directory row changes.
    bool RelocateMember(string prefix, string name, int minBytes, out int page, out int capacity)
    {
        page = 0; capacity = 0;
        if (!TryLibrary(prefix, out int dataSector, out int ualSector)) return false;
        int dirBytes = LibraryDirectoryBytes(dataSector);
        int rowOff = -1;
        for (int row = DirectoryFirstRow; row + DirectoryRowSize + 1 < dirBytes; row += DirectoryRowSize)
        {
            int off = DirectoryOffset(dataSector, row);
            if (!RangeOk(off, DirectoryRowSize)) return false;
            if (image[off] == 0x84 && image[off + 1] == 0x8D) break;
            if (String.Equals(DecodeMemberName(off), name, StringComparison.OrdinalIgnoreCase)) { rowOff = off; break; }
        }
        if (rowOff < 0) return false;
        int sectors = Math.Max(1, (Math.Max(0, minBytes) + sectorSize - 1) / sectorSize);
        if (!AllocateExtent(dataSector, ualSector, sectors, out int newPage)) return false;
        image[rowOff + 10] = (byte)(newPage % 128);
        image[rowOff + 12] = (byte)(0x08 + newPage / 128);
        return TryFindMember(prefix, name, out page, out capacity);
    }

    public IReadOnlyList<(string Name, string Type)> ListMembers() => ListMembers("/SYSTEM");

    public IReadOnlyList<(string Name, string Type)> ListMembers(string prefix)
    {
        if (!TryLibrary(prefix, out int dataSector, out _)) return Array.Empty<(string, string)>();
        int dir = imageOffsetForSector(dataSector);
        if (!RangeOk(dir, sectorSize)) return Array.Empty<(string, string)>();
        var entries = new List<(string Name, string Type)>();
        foreach (var entry in LibraryDirectoryEntries(dataSector)) entries.Add((entry.Name, TypeName(entry.Type)));
        return entries;
    }

    public IReadOnlyList<(string Name, string Type)> ListRootEntries()
    {
        int dir = imageOffsetForSector(0x10);
        if (!RangeOk(dir, sectorSize)) return Array.Empty<(string, string)>();
        var entries = new List<(string Name, string Type)>();
        foreach (var entry in DirectoryEntries(dir)) entries.Add((entry.Name, TypeName(entry.Type)));
        return entries;
    }

    public bool LooksLikeSystemVolume()
    {
        return TryFindMember("KERNEL", out _, out _) && TryFindMember("COMMAND", out _, out _);
    }

    public bool TryFindMember(string name, out int page, out int capacity) => TryFindMember("/SYSTEM", name, out page, out capacity);

    public bool TryFindMember(string prefix, string name, out int page, out int capacity)
    {
        page = 0; capacity = 0;
        if (!TryLibrary(prefix, out int dataSector, out int ualSector)) return false;
        int dir = imageOffsetForSector(dataSector);
        int ual = imageOffsetForSector(ualSector);
        if (!RangeOk(dir, sectorSize) || !RangeOk(ual, sectorSize)) return false;
        int libraryPages = (((image[ual] << 8) | image[ual + 1]) + 1) * 2;
        int found = -1, next = libraryPages;
        foreach (var entry in LibraryDirectoryEntries(dataSector))
        {
            if (String.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase)) found = entry.Page;
        }
        if (found < 0) return false;
        foreach (var entry in LibraryDirectoryEntries(dataSector))
            if (entry.Page > found && entry.Page < next) next = entry.Page;
        page = found;
        capacity = (next - found) * PageSize;
        return capacity > 0;
    }

    static bool IsHelpPrefix(string prefix) => String.Equals(prefix, "/HELP", StringComparison.OrdinalIgnoreCase);
    static bool IsSystemPrefixName(string prefix) => String.Equals(prefix, "/SYSTEM", StringComparison.OrdinalIgnoreCase) || prefix == "/";
    bool TryLibrary(string prefix, out int dataSector, out int ualSector)
    {
        if (IsHelpPrefix(prefix)) { dataSector = HelpDataSector; ualSector = HelpUalSector; return true; }
        if (IsSystemPrefixName(prefix)) { dataSector = SystemDataSector; ualSector = SystemUalSector; return true; }
        dataSector = ualSector = 0;
        return false;
    }

    byte[] ReadLibraryPages(int dataSector, int page, int count)
    {
        byte[] data = new byte[count];
        for (int done = 0; done < count;)
        {
            int p = page + done / PageSize;
            int offset = MemberOffset(dataSector, p);
            int n = Math.Min(PageSize, count - done);
            if (!RangeOk(offset, n)) break;
            Buffer.BlockCopy(image, offset, data, done, n);
            done += n;
        }
        return data;
    }
    int MemberOffset(int dataSector, int page) => imageOffsetForSector(dataSector + page / 2) + (page & 1) * PageSize;
    bool RangeOk(int offset, int count) => offset >= 0 && offset + count <= image.Length;

    int DirectoryOffset(int dataSector, int row) => imageOffsetForSector(dataSector + row / sectorSize) + row % sectorSize;

    int LibraryDirectoryBytes(int dataSector)
    {
        int dir = imageOffsetForSector(dataSector);
        if (!RangeOk(dir, sectorSize)) return 0;
        if (image[dir + 10] != (byte)'D' || image[dir + 11] != (byte)'X') return DirectoryPageBytes;
        int sectors = (image[dir + 12] << 8) | image[dir + 13];
        int limit = dataSector == SystemDataSector ? HelpDataSector - SystemDataSector : 0x32C0 - dataSector;
        return sectors > 0 && sectors <= limit ? sectors * sectorSize : 0;
    }

    IEnumerable<(string Name, int Page, byte Type)> LibraryDirectoryEntries(int dataSector)
    {
        int length = LibraryDirectoryBytes(dataSector);
        for (int row = DirectoryFirstRow; row + DirectoryRowSize <= length; row += DirectoryRowSize)
        {
            int off = DirectoryOffset(dataSector, row);
            if (!RangeOk(off, DirectoryRowSize)) yield break;
            if (image[off] == 0x84 && image[off + 1] == 0x8D) yield break;
            yield return (DecodeMemberName(off), image[off + 10] + Math.Max(0, image[off + 12] - 0x08) * 128, image[off + 13]);
        }
    }

    IEnumerable<(string Name, int Page, byte Type)> DirectoryEntries(int dir)
    {
        for (int row = DirectoryFirstRow; row < sectorSize; row += DirectoryRowSize)
        {
            if (image[dir + row] == 0x84 && image[dir + row + 1] == 0x8D) yield break;
            yield return (DecodeMemberName(dir + row), image[dir + row + 10] + Math.Max(0, image[dir + row + 12] - 0x08) * 128, image[dir + row + 13]);
        }
    }

    static byte TypeCode(string type) => String.Equals(type, "TXT", StringComparison.OrdinalIgnoreCase) ? (byte)0x04 : (byte)0x14;
    static string TypeName(byte type) => type == 0x04 ? "TXT" : type == 0x15 ? "LIB" : "SYS";

    void WriteDirectoryRow(int offset, string name, int page, byte type)
    {
        for (int i = 0; i < MemberNameLength; i++)
            image[offset + i] = (byte)(((i < name.Length ? name[i] : ' ') & 0x7F) | 0x80);
        image[offset + 10] = (byte)(page % 128);
        image[offset + 11] = 0;
        image[offset + 12] = (byte)(0x08 + page / 128);
        image[offset + 13] = type;
        image[offset + 14] = 0;
        image[offset + 15] = 0;
    }

    string DecodeMemberName(int offset)
    {
        var b = new StringBuilder();
        for (int i = 0; i < MemberNameLength; i++)
        {
            char c = (char)(image[offset + i] & 0x7F);
            if (c != ' ') b.Append(c);
        }
        return b.ToString();
    }

    void AppendUalSector(int ualSector, int sector)
    {
        for (int us = 0; us < 6; us++)
        {
            int off = imageOffsetForSector(ualSector + us);
            int start = us == 0 ? 6 : 0;
            for (int p = start; p <= sectorSize - 3; p += 3)
            {
                if (image[off + p] == 0xFF && image[off + p + 1] == 0xFF && image[off + p + 2] == 0xFF)
                {
                    image[off + p] = (byte)(sector >> 16);
                    image[off + p + 1] = (byte)(sector >> 8);
                    image[off + p + 2] = (byte)sector;
                    if (p + 5 < sectorSize)
                    {
                        image[off + p + 3] = 0xFF;
                        image[off + p + 4] = 0xFF;
                        image[off + p + 5] = 0xFF;
                    }
                    return;
                }
            }
        }
    }
}

public sealed class Disk6Catalog
{
    readonly byte[] image;
    readonly Func<int, int> imageOffsetForSector;
    readonly int sectorSize;
    static readonly string[] TypeNames = { "D", "B", "A", "C", "E", "L", "I", "S", "Q", "X", "X", "X", "X", "X", "X", " " };

    public string Name { get; private set; } = "";
    public int Code { get; private set; }
    public int DirectorySector { get; private set; } = 0x10;
    public int UalSector { get; private set; }
    public string Status { get; private set; } = "";

    public Disk6Catalog(byte[] image, Func<int, int> imageOffsetForSector, int sectorSize)
    {
        this.image = image;
        this.imageOffsetForSector = imageOffsetForSector;
        this.sectorSize = sectorSize;
    }

    struct Entry
    {
        public string Name;
        public int MapSector, MapIndex, Attr, LengthSectors, Fsi;
        public List<int> Sectors;
        public string Type => TypeNames[Attr & 0x0F];
    }

    public bool TryListRoot(out IReadOnlyList<(string Name, string Type)> entries)
    {
        entries = Array.Empty<(string, string)>();
        if (!TryReadRootEntries(out var root)) return false;
        entries = root.Select(e => (e.Name, e.Type)).ToList();
        return entries.Count != 0;
    }

    public bool TryListLibrary(string library, out IReadOnlyList<(string Name, string Type)> entries)
    {
        entries = Array.Empty<(string, string)>();
        if (!TryReadLibrary(library, out byte[] data, out _)) return false;
        entries = ParseLibraryRows(data).Select(e => (e.Name, e.Type)).ToList();
        return entries.Count != 0;
    }

    public bool TryReadLibraryText(string library, string member, out string text)
    {
        text = "";
        if (!TryReadLibrary(library, out byte[] data, out _)) return false;
        var rows = ParseLibraryRows(data);
        var found = rows.FirstOrDefault(e => String.Equals(e.Name, member, StringComparison.OrdinalIgnoreCase));
        if (String.IsNullOrEmpty(found.Name)) return false;
        int nextPage = rows.Where(e => e.Page > found.Page).Select(e => e.Page).DefaultIfEmpty(found.Page + 2).Min();
        int start = found.Page * CvitFileSystem.PageSize;
        int end = Math.Min(data.Length, nextPage * CvitFileSystem.PageSize);
        while (end > start && (data[end - 1] == 0 || data[end - 1] == 0x20 || data[end - 1] == 0x7F)) end--;
        var b = new StringBuilder();
        for (int i = start; i < end; i++)
        {
            int ch = data[i] & 0x7F;
            if (ch == 0) continue;
            if (ch == '\n') continue;
            if (ch == '\r') b.Append("\r\n");
            else if (ch >= 32 && ch < 127) b.Append((char)ch);
        }
        text = b.ToString();
        return true;
    }

    bool TryReadLibrary(string library, out byte[] data, out Entry lib)
    {
        data = Array.Empty<byte>();
        lib = default;
        if (!TryReadRootEntries(out var root)) return false;
        lib = root.FirstOrDefault(e => String.Equals(e.Name, library, StringComparison.OrdinalIgnoreCase));
        if (String.IsNullOrEmpty(lib.Name) || lib.Type != "L") return false;
        data = ReadEntryBytes(lib, maxSectors: lib.LengthSectors);
        return data.Length != 0;
    }

    List<(string Name, string Type, int Page)> ParseLibraryRows(byte[] data)
    {
        var list = new List<(string Name, string Type, int Page)>();
        for (int row = 16; row + 15 < data.Length && row < sectorSize; row += 16)
        {
            if (data[row] == 0x84 && data[row + 1] == 0x8D) break;
            if (data[row] == 0 || data[row] == 0xFF) continue;
            string name = FixedString(data, row, 10);
            if (String.IsNullOrWhiteSpace(name) || !IsPrintableName(name)) continue;
            int page = data[row + 10] + Math.Max(0, data[row + 12] - 0x08) * 128;
            list.Add((name, TypeNames[data[row + 13] & 0x0F], page));
        }
        return list;
    }

    bool TryReadRootEntries(out List<Entry> entries)
    {
        entries = new List<Entry>();
        if (!DecodeVolume()) return false;
        int row = 16;
        for (int guard = 0; guard < 800 && DirectorySector + row / sectorSize < image.Length / Math.Max(1, sectorSize); guard++, row += 16)
        {
            int off = imageOffsetForSector(DirectorySector + row / sectorSize) + (row % sectorSize);
            if (!RangeOk(off, 16)) break;
            if (image[off] == 0x84 && image[off + 1] == 0x8D) break;
            if (image[off] == 0 || image[off] == 0xFF) continue;
            if (TryParseEntry(off, out var ent)) entries.Add(ent);
        }
        return entries.Count != 0;
    }

    bool TryParseEntry(int off, out Entry ent)
    {
        ent = new Entry { Name = FixedString(off, 10), Sectors = new List<int>() };
        if (String.IsNullOrWhiteSpace(ent.Name)) return false;
        ent.MapIndex = image[off + 10] * 3;
        ent.MapSector = U16(off + 11);
        ent.Attr = image[off + 13];
        int ualBase = UalSector + ent.MapSector;
        int ual = imageOffsetForSector(ualBase);
        if (!RangeOk(ual, sectorSize) || ent.MapIndex + 5 >= sectorSize) return false;
        ent.LengthSectors = U16(ual + ent.MapIndex) + 1;
        int fsiShift = image[ual + ent.MapIndex + 4];
        if (fsiShift > 15) return false;
        ent.Fsi = 1 << fsiShift;
        ent.Sectors = ReadUalSectors(ualBase, ent.MapIndex + 6, ent.LengthSectors);
        return ent.Sectors.Count != 0;
    }

    List<int> ReadUalSectors(int ualSector, int offset, int lengthSectors)
    {
        var sectors = new List<int>();
        int currentUal = ualSector, ofs = offset;
        for (int guard = 0; guard < 100 && sectors.Count < lengthSectors; guard++)
        {
            int baseOff = imageOffsetForSector(currentUal);
            if (!RangeOk(baseOff, sectorSize) || ofs + 2 >= sectorSize) break;
            int si = U24(baseOff + ofs);
            if (si == 0xFFFFFF) break;
            if (si > 0x800000)
            {
                currentUal = UalSector + (U16(baseOff + ofs) ^ 0xFFFF);
                ofs = image[baseOff + ofs + 2] * 3;
            }
            else
            {
                sectors.Add(si);
                ofs += 3;
            }
        }
        return sectors;
    }

    byte[] ReadEntryBytes(Entry ent, int maxSectors)
    {
        var data = new byte[Math.Max(0, maxSectors) * sectorSize];
        int outOff = 0, remaining = maxSectors;
        foreach (int start in ent.Sectors)
        {
            for (int i = 0; i < ent.Fsi && remaining > 0; i++, remaining--)
            {
                int off = imageOffsetForSector(start + i);
                if (!RangeOk(off, sectorSize)) return data;
                Buffer.BlockCopy(image, off, data, outOff, sectorSize);
                outOff += sectorSize;
            }
            if (remaining <= 0) break;
        }
        return data;
    }

    bool DecodeVolume()
    {
        int v = imageOffsetForSector(14);
        if (!RangeOk(v, sectorSize)) return false;
        int flag = U16(v + 8);
        DirectorySector = 0x10;
        Code = 100;
        Status = "";
        if (flag == 0xFFFF)
        {
            int key = U16(v + 6) ^ 0xFFFF;
            key = ((key >> 1) | (key << 15)) & 0xFFFF;
            key ^= 0x8DB1;
            Code = key;
            int dvo = image[v + 5];
            int pre = (((image[v + 4] ^ dvo) << 8) | dvo) ^ 0x3CB1;
            DirectorySector = ((pre + key) & 0xFFF) << 4;
        }
        else if (flag == 0xFDFD) Status = "INIT";
        else if (flag != 0) return false;
        int d = imageOffsetForSector(DirectorySector);
        if (!RangeOk(d, sectorSize)) return false;
        UalSector = U24(d + 13);
        Name = FixedString(d, 10);
        return UalSector != 0;
    }

    int U16(int off) => (image[off] << 8) | image[off + 1];
    int U24(int off) => (image[off] << 16) | (image[off + 1] << 8) | image[off + 2];
    bool RangeOk(int offset, int count) => offset >= 0 && offset + count <= image.Length;
    string FixedString(int off, int count) => FixedString(image, off, count);
    static string FixedString(byte[] bytes, int off, int count)
    {
        var b = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            int c = bytes[off + i] & 0x7F;
            if (c == 0) break;
            if (c >= 32 && c < 127) b.Append((char)c);
        }
        return b.ToString().TrimEnd();
    }
    static bool IsPrintableName(string name)
    {
        foreach (char c in name) if (c < 32 || c >= 127) return false;
        return true;
    }
}

public sealed class Cpu6
{
    public const int AH = 0, AL = 1, BH = 2, BL = 3, RH = 4, RL = 5, DH = 6, DL = 7, EH = 8, EL = 9, SH = 10, SL = 11, GH = 12, GL = 13, HH = 14, HL = 15;
    public const int AX = 0, BX = 1, RT = 2, DX = 3, EX = 4, SP = 5, GX = 6, HX = 7;
    const byte C = 1, N = 2, Z = 4, I = 8;

    const ushort CommandLineBuffer = 0x2F00;

    // Physical memory: 256K address space (18 bits).  RAM occupies [0, RamBytes); physical 0x3F000-0x3FFFF is the
    // I/O + boot-ROM window (logical F000-FFFF under the default map).  Nonexistent memory reads 0xFF.
    readonly byte[] mem = new byte[0x40000];
    // RAM stores a ninth bit. Track whether it differs from the odd parity of its byte.
    readonly bool[] evenRamParity = new bool[0x40000];
    bool writeEvenParity, checkParity;
    public int RamBytes = 0x10000;
    public int SenseSwitches { get; set; }
    public int WatchLo = -1, WatchHi = -1;   // --watch lo hi: log writes to this physical range
    ushort curPc;
    public byte MemStatus;                    // MSR: bit 7 is returned in the top bit of page-table reads (not driven yet)
    int mmuMap;                               // active page-table map (0 = system)
    internal int CurrentMap => mmuMap;
    internal MmuTrace MmuTrace { get; } = new();
    void SelectMap(int map, string cause, ushort pc)
    {
        MmuTrace.Switch(mmuMap, map, pc, cause);
        mmuMap = map;
    }
    int Phys(ushort address) => Phys(address, mmuMap);
    int Phys(ushort address, int map) =>
        ((pageTable[(map << 5) | (address >> 11)] & 0x7F) << 11) | (address & 0x7FF);
    public int Translate(ushort a) { return Phys(a); }
    readonly Queue<byte> terminalInput = new Queue<byte>();
    readonly Queue<byte> mux1Input = new Queue<byte>();
    byte flags, ipl, op;
    byte lastTerminalKey;
    bool haveLastTerminalKey;
    bool debugDepositActive;
    ushort debugDepositAddr;
    readonly StringBuilder debugDepositInput = new StringBuilder();
    bool cedActive;
    bool keyTraceActive;
    readonly StringBuilder cedInput = new StringBuilder();
    readonly SortedDictionary<int, string> cedLines = new SortedDictionary<int, string>();
    bool cedAppendActive;
    int cedAppendLine;
    string cedActiveFile = "TEST";
    string cedActiveDisplay = "H0:/SYSTEM/TEST";
    int cedDisplayTerminal;
    int currentCvitDevice;
    string currentCvitPrefix = "/SYSTEM";
    int interruptDepth;
    bool interruptsEnabled;
    ushort dmaAddr, dmaCount;
    byte dmaMode, dmaMap;
    bool dmaEnabled, hawkInterruptEnabled, hawkInterruptPending;
    byte floppyCommand, floppyStatus = 1, floppyUnit, floppyTrack, floppySector, floppyHead;
    byte ffcCommand, ffcStatus = 1, ffcResult;
    byte hawkUnit, hawkWriteMask, hawkCommand, hawkStatus, hawkDriveStatus = 0x3F;
    ushort hawkSectorAddress;
    byte[] ffcCommandBuffer = new byte[0];
    byte[] floppyImage, hawkImage;
    readonly byte[][] hawkImages = new byte[2][];
    bool muxInterruptEnabled, muxInterruptPending;
    int muxInterruptLevel, muxTransmitPending;
    string floppyPath, hawkPath;
    readonly string[] hawkPaths = new string[2];
    CvitFileSystem cvitFs;
    readonly CvitFileSystem[] cvitFileSystems = new CvitFileSystem[2];
    public int FloppyTracks { get; set; } = 77;
    public int FloppyHeads { get; set; } = 2;
    public int FloppySectorsPerTrack { get; set; } = 26;
    public int FloppySectorSize { get; set; } = 128;
    public int HawkSectorSize { get; set; } = 400;
    public int HawkSectorStride { get; set; } = 512;
    public int HawkSectorsPerTrack { get; set; } = 16;
    public int HawkHeads { get; set; } = 2;
    public int HawkImageOffset { get; set; } = -1;
    public ushort PC { get; set; }
    public bool Halted { get; private set; }
    public bool Trace { get; set; }
    public bool FloppyTrace { get; set; }
    public bool FfcLinear { get; set; }
    public bool BareMetal { get; set; }
    public int Breakpoint = -1;
    public event Action<char> TerminalOutput;
    public event Action<char> Mux1Output;

    public Cpu6() { Reset(); }
    public void ClearHalt() { Halted = false; }
    public void Reset() { Reset(0x0100); }
    public void Reset(ushort pc)
    {
        Array.Clear(mem, 0, 0x100); // CPU6 interlevel registers live in low memory.
        flags = 0;
        ipl = 0;
        op = 0;
        interruptDepth = 0;
        interruptsEnabled = false;
        writeEvenParity = checkParity = false;
        dmaAddr = 0;
        dmaCount = 0;
        dmaMode = dmaMap = 0;
        dmaEnabled = hawkInterruptEnabled = hawkInterruptPending = false;
        ResetMux();
        PC = pc;
        SetRegPair(SP, 0xFFFE);
        Halted = false;
    }
    public void Load(byte[] bytes, ushort address)
    {
        if (address + bytes.Length > 65536) throw new ArgumentException("load does not fit memory");
        int ramLength = Math.Min(bytes.Length, Math.Max(0, 0xF000 - address));
        if (ramLength > 0) LoadPhysicalRam(bytes, 0, address, ramLength);
        for (int i = ramLength; i < bytes.Length; i++) mem[0x30000 | (address + i)] = bytes[i];
    }

    public byte[] RestoreOracleState(JsonElement state)
    {
        Array.Clear(mem, 0, mem.Length);
        Array.Clear(evenRamParity);
        byte[] initPt = InitPageTable(); Array.Copy(initPt, pageTable, initPt.Length);
        terminalInput.Clear(); mux1Input.Clear();
        interruptDepth = 0;
        interruptsEnabled = false;
        writeEvenParity = checkParity = false;
        flags = 0; ipl = 0; op = 0; mmuMap = 0; MemStatus = 0; Halted = false;
        clockEnabled = false; clockTick = false; clockCycles = 0;
        dmaAddr = dmaCount = 0; dmaMode = dmaMap = 0;
        dmaEnabled = hawkInterruptEnabled = hawkInterruptPending = false;
        ResetMux();
        PC = 0;
        RamBytes = Math.Max(RamBytes, 0x10000);
        if (state.ValueKind == JsonValueKind.Undefined || state.ValueKind == JsonValueKind.Null) return (byte[])mem.Clone();
        if (state.TryGetProperty("pc", out var pcv)) PC = (ushort)OracleNum(pcv);
        if (state.TryGetProperty("ipl", out var iv)) ipl = (byte)(OracleNum(iv) & 15);
        if (state.TryGetProperty("flags", out var fv)) flags = (byte)(OracleNum(fv) & 15);
        if (state.TryGetProperty("regs", out var regs) && regs.ValueKind == JsonValueKind.Array)
        {
            int r = 0;
            foreach (var v in regs.EnumerateArray()) { if (r >= 8) break; SetRegPair(r++, (ushort)OracleNum(v)); }
        }
        if (state.TryGetProperty("memory", out var memory) && memory.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in memory.EnumerateArray())
            {
                int a = item.TryGetProperty("address", out var av) ? OracleNum(av) & 0xffff : 0;
                if (!item.TryGetProperty("bytes", out var bv)) continue;
                byte[] bytes = OracleBytes(bv);
                for (int i = 0; i < bytes.Length; i++) mem[Phys((ushort)(a + i))] = bytes[i];
            }
        }
        return (byte[])mem.Clone();
    }

    public byte OracleOpcode(byte[] before) => before[Phys(PC)];

    public Dictionary<string, object> OracleResponse(byte[] before, string error, byte instr)
    {
        var regs = new List<string>();
        for (int r = 0; r < 8; r++) regs.Add(RegPair(r).ToString("X4", CultureInfo.InvariantCulture));
        var writes = new List<Dictionary<string, object>>();
        for (int a = 0x100; a < 0x10000; a++)
        {
            int p = Phys((ushort)a);
            if (before[p] != mem[p]) writes.Add(new Dictionary<string, object> { ["address"] = a, ["old"] = before[p], ["new"] = mem[p] });
        }
        var outp = new Dictionary<string, object>
        {
            ["ok"] = error == null,
            ["backend"] = "implementation",
            ["source"] = "biscvit Cpu6.Step",
            ["instruction"] = instr.ToString("X2", CultureInfo.InvariantCulture),
            ["state"] = new Dictionary<string, object> { ["pc"] = PC, ["ipl"] = ipl, ["flags"] = flags, ["regs"] = regs, ["writes"] = writes, ["halted"] = Halted }
        };
        if (error != null) outp["error"] = error;
        return outp;
    }

    static int OracleNum(JsonElement v)
    {
        if (v.ValueKind == JsonValueKind.Number) return v.GetInt32();
        if (v.ValueKind == JsonValueKind.String)
        {
            string s = v.GetString() ?? "0";
            s = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s.Substring(2) : s;
            return Int32.Parse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }
        return 0;
    }
    static byte[] OracleBytes(JsonElement v)
    {
        if (v.ValueKind == JsonValueKind.Array) return v.EnumerateArray().Select(x => (byte)OracleNum(x)).ToArray();
        string s = (v.GetString() ?? "").Replace(" ", "").Replace("\t", "");
        return s.Length == 0 ? Array.Empty<byte>() : Convert.FromHexString(s);
    }
    public void MountFloppy(string path)
    {
        floppyPath = path;
        floppyImage = File.Exists(path) ? File.ReadAllBytes(path) : new byte[FloppyTracks * FloppyHeads * FloppySectorsPerTrack * FloppySectorSize];
        floppyStatus = 1;
        Console.WriteLine("mounted 8-inch floppy: {0} ({1} bytes{2})", path, floppyImage.Length, IsAllZero(floppyImage) ? ", blank" : "");
    }
    public void MountHawk(string path) => MountHawk(0, path);
    public void MountHawk(int unit, string path)
    {
        if (unit < 0 || unit >= hawkImages.Length) throw new ArgumentException("bad Hawk unit: " + unit);
        byte[] image = File.Exists(path) ? File.ReadAllBytes(path) : new byte[HawkSectorStride * HawkSectorsPerTrack * HawkHeads * 203];
        if (HawkImageOffset < 0) HawkImageOffset = DetectHawkImageOffset(image);
        hawkImages[unit] = image;
        hawkPaths[unit] = path;
        cvitFileSystems[unit] = new CvitFileSystem(image, HawkImageOffsetForLogicalSector, HawkSectorSize, () => SaveHawk(unit));
        if (unit == 0)
        {
            hawkImage = image;
            hawkPath = path;
            cvitFs = cvitFileSystems[unit];
        }
        hawkStatus = 0;
        hawkDriveStatus = 0x3F;
        Console.WriteLine("mounted Hawk H{0}: {1} ({2} bytes, data offset {3}{4})", unit, path, image.Length, HawkImageOffset, IsAllZero(image) ? ", blank" : "");
    }
    int DetectHawkImageOffset(byte[] image)
    {
        // Most known platter dumps have the HDIPL sector at byte 0 and a 304-byte
        // trailer.  Some dump formats have a short textual/header prefix.  Prefer
        // the recognizable WIPL/HDIPL entry bytes over the old modulo heuristic,
        // which mistook CENTOS_*.IMG's trailer for a leading header.
        int[] candidates = { 0, 12, 304 };
        foreach (int offset in candidates)
            if (LooksLikeHawkIpl(image, offset)) return offset;
        return 0;
    }
    bool LooksLikeHawkIpl(byte[] image, int offset)
    {
        return image.Length >= offset + 8 && image[offset] == 0x01 && image[offset + 1] == 0x01 && image[offset + 2] == 0x01 && image[offset + 3] == 0x73;
    }
    public void BootFloppy()
    {
        EnsureFloppy();
        if (IsAllZero(floppyImage)) throw new InvalidOperationException("floppy image is blank/all zero; nothing to boot");
        int n = Math.Min(floppyImage.Length, 0x10000 - 0x0100);
        LoadPhysicalRam(floppyImage, 0, 0x0100, n);
        PC = 0x0103;
        Halted = false;
        Console.WriteLine("booted floppy: loaded {0} bytes at 0100, PC=0103", n);
    }
    public bool IsHawkMounted(int unit) => unit >= 0 && unit < hawkImages.Length && hawkImages[unit] != null;
    public void BootHawk(int unit)
    {
        if (!IsHawkMounted(unit)) throw new InvalidOperationException("no Hawk image on unit " + unit);
        byte[] image = hawkImages[unit];
        if (IsAllZero(image)) throw new InvalidOperationException("Hawk image is blank/all zero; nothing to boot");
        // Do the one job the boot ROM does for a Hawk IPL: DMA 5600 bytes
        // (14 sectors of 400) from sector 0 to 0100 and enter at 0103 with
        // the register state the ROM hands over (SP=1000, AX=EA00, BX=0020).
        int total = 5600;
        for (int off = 0; off < total; off += HawkSectorSize)
        {
            int src = HawkImageOffsetForLogicalSector(off / HawkSectorSize);
            int n = Math.Min(HawkSectorSize, Math.Min(total - off, image.Length - src));
            if (n <= 0) break;
            LoadPhysicalRam(image, src, 0x0100 + off, n);
        }
        SetRegPair(AX, 0xEA00);
        SetRegPair(BX, 0x0020);
        SetRegPair(SP, 0x1000);
        PC = 0x0103;
        Halted = false;
        Console.WriteLine("booted Hawk H" + unit + " directly: IPL loaded at 0100, PC=0103");
    }

    byte Read8(ushort la, bool cpuRead = true, bool fetch = false)
    {
        if (cpuRead && MmuTrace.Enabled) MmuTrace.Touch(mmuMap, la, fetch ? "execute" : "read", curPc);
        int phys = Phys(la);
        if (phys >= 0x3F000) return ReadDev((ushort)phys);
        if (phys >= RamBytes) return 0xFF;
        if (cpuRead && checkParity && phys >= 0x100 && evenRamParity[phys])
            throw new CpuAbort(4);
        return mem[phys];
    }
    byte ReadDev(ushort a)     // I/O + ROM window: physical 0x3F000-0x3FFFF (address given as F000-FFFF)
    {
        // Attached terminals assert CTS (bit 5). Idle UARTs keep TX ready.
        if (a >= 0xF200 && a <= 0xF207)
        {
            int port = (a - 0xF200) >> 1;
            Queue<byte> input = port == 0 ? terminalInput : port == 1 ? mux1Input : null;
            if ((a & 1) == 0)
            {
                if (muxTransmitPending != 0) RefreshMuxInterrupt();
                return (byte)(0x02 | (input != null ? 0x20 : 0) | (input?.Count > 0 ? 1 : 0));
            }
            return ReadMuxInput(input);
        }
        if (a == 0xF20F) return ReadMuxCause();
        if (a >= 0xF208 && a <= 0xF20E) return 0;
        if (AnyHawkMounted && a >= 0xF140 && a <= 0xF14F) return ReadHawkReg(a);
        if (a >= 0xF140 && a <= 0xF145) return ReadFloppyReg(a);
        if (a == 0xF800) return ffcResult;
        if (a == 0xF801) return ffcStatus;
        return mem[0x30000 | a];
    }
    byte ReadMuxInput(Queue<byte> input)
    {
        byte value = input != null && input.TryDequeue(out byte next) ? next : (byte)0;
        RefreshMuxInterrupt();
        return value;
    }
    void RefreshMuxInterrupt()
    {
        muxInterruptPending = muxTransmitPending != 0 ||
            terminalInput.Count != 0 || mux1Input.Count != 0;
    }
    void ResetMux()
    {
        muxInterruptEnabled = false;
        muxInterruptLevel = muxTransmitPending = 0;
        RefreshMuxInterrupt();
    }
    byte ReadMuxCause()
    {
        if (!muxInterruptPending) return 0xFF;
        muxInterruptPending = false;
        if (terminalInput.Count != 0) return 0;
        if (mux1Input.Count != 0) return 2;
        for (int port = 0; port < 4; port++)
        {
            int bit = 1 << port;
            if ((muxTransmitPending & bit) == 0) continue;
            muxTransmitPending &= ~bit;
            RefreshMuxInterrupt();
            return (byte)(port * 2 + 1);
        }
        return 0xFF;
    }
    sealed class CpuAbort(byte code) : Exception
    {
        public byte Code { get; } = code;
    }

    void LoadPhysicalRam(byte[] source, int offset, int physical, int count, bool evenParity = false)
    {
        Buffer.BlockCopy(source, offset, mem, physical, count);
        Array.Fill(evenRamParity, evenParity, physical, count);
    }

    void Write8(ushort la, int v, bool cpuWrite = true)
    {
        byte b = (byte)v;
        int phys = Phys(la);
        if (cpuWrite && MmuTrace.Enabled)
        {
            if (phys < RamBytes || phys >= 0x3F000) MmuTrace.Write(pageTable, mmuMap, la, 1, curPc);
            else MmuTrace.Touch(mmuMap, la, "write", curPc);
        }
        if (WatchLo >= 0 && phys >= WatchLo && phys <= WatchHi) Console.Error.WriteLine("WATCH {0:X5} <= {1:X2}  pc={2:X4} (logical {3:X4}) ipl={4:X}", phys, b, curPc, la, ipl);
        if (phys < 0x3F000)
        {
            if (phys < RamBytes)
            {
                mem[phys] = b;
                evenRamParity[phys] = cpuWrite && writeEvenParity;
            }
            // The bus write precedes the CPU6 bad-page abort.
            if (cpuWrite && (pageTable[(mmuMap << 5) | (la >> 11)] & 0x80) != 0)
                throw new CpuAbort(2);
            return;
        }
        WriteDev((ushort)phys, b);
    }
    void WriteDev(ushort a, byte b)
    {
        if (a >= 0xF200 && a <= 0xF20F)
        {
            switch (a)
            {
                case 0xF20A: muxInterruptLevel = b & 15; break;
                case 0xF20C: muxTransmitPending |= b & 15; RefreshMuxInterrupt(); break;
                case 0xF20D: muxInterruptEnabled = false; break;
                case 0xF20E: muxInterruptEnabled = true; break;
                case 0xF20F: ResetMux(); break;
            }
            if (a >= 0xF208 || (a & 1) == 0) return;
            muxTransmitPending |= 1 << ((a - 0xF200) >> 1);
            RefreshMuxInterrupt();
        }
        if (a == 0xF201)
        {
            var h = TerminalOutput;
            if (h != null) h((char)b);
            else
            {
                int c = b;
                if (c >= 0x80) c &= 0x7F; // keep headless boot logs readable too
                if (c == '\r') return;
                if (c == '\b') { Console.Write("\b \b"); return; }
                if (c == '\f') Console.WriteLine();
                else Console.Write((char)c);
            }
            return;
        }
        if (a == 0xF203)
        {
            var h = Mux1Output;
            if (h != null) h((char)b);
            return;
        }
        if (AnyHawkMounted && a >= 0xF140 && a <= 0xF14F) { WriteHawkReg(a, b); return; }
        if (a >= 0xF140 && a <= 0xF145) { WriteFloppyReg(a, b); return; }
        if (a == 0xF800) { WriteFfcCommand(b); return; }
        mem[0x30000 | a] = b;
    }
    ushort Read16(ushort a) { return (ushort)((Read8(a) << 8) | Read8((ushort)(a + 1))); }
    void Write16(ushort a, int v) { Write8(a, v >> 8); Write8((ushort)(a + 1), v); }
    byte Fetch() { return Read8(PC++, fetch: true); }
    ushort Fetch16() { int hi = Fetch(); return (ushort)((hi << 8) | Fetch()); }

    byte Reg(int r) { return mem[(ipl << 4) | (r & 15)]; }   // register file: physical 0x00-0xFF, not subject to the page tables
    void Reg(int r, int v) { mem[(ipl << 4) | (r & 15)] = (byte)v; }
    ushort RegPair(int r) { r = (r & 7) << 1; return (ushort)((Reg(r) << 8) | Reg(r + 1)); }
    public void SetRegPair(int r, ushort v) { r = (r & 7) << 1; Reg(r, v >> 8); Reg(r + 1, v); }
    void Push(ushort v) { ushort sp = (ushort)(RegPair(SP) - 2); Write16(sp, v); SetRegPair(SP, sp); }
    ushort Pop() { ushort sp = RegPair(SP); ushort v = Read16(sp); SetRegPair(SP, (ushort)(sp + 2)); return v; }

    void Flag8(int r, bool carryKnown, int carry)
    {
        flags = (byte)(flags & ~(N | Z | (carryKnown ? C : 0)));
        byte b = (byte)r; if (b == 0) flags |= Z; if ((b & 0x80) != 0) flags |= N; if (carryKnown && carry != 0) flags |= C;
    }
    void Flag16(int r, bool carryKnown, int carry)
    {
        flags = (byte)(flags & ~(N | Z | (carryKnown ? C : 0)));
        ushort w = (ushort)r; if (w == 0) flags |= Z; if ((w & 0x8000) != 0) flags |= N; if (carryKnown && carry != 0) flags |= C;
    }

    public void Run(int maxSteps)
    {
        int n = 0; Halted = false;
        while (!Halted)
        {
            if (Breakpoint >= 0 && PC == Breakpoint) { Console.WriteLine("break at {0:X4}", PC); break; }
            Step();
            if (maxSteps > 0 && ++n >= maxSteps) break;
        }
    }

    public void Step()
    {
        if (debugDepositActive || cedActive || keyTraceActive)
        {
            if (terminalInput.Count != 0)
            {
                byte b = terminalInput.Dequeue();
                if (debugDepositActive) DebugDepositKey(b);
                else if (cedActive) CedKey(b);
                else KeyTraceKey(b);
            }
            return;
        }
        ServiceInterrupts();
        if (clockEnabled && ++clockCycles >= ClockPeriod) { clockCycles = 0; clockTick = true; }
        try
        {
            curPc = PC;
            op = Fetch();
            if (Trace) Console.Error.WriteLine("{0:X4}: {1:X2} {2} AX={3:X4} BX={4:X4} RT={5:X4} DX={6:X4} EX={7:X4} SP={8:X4} GX={9:X4} HX={10:X4}", curPc, op, FlagString(), RegPair(AX), RegPair(BX), RegPair(RT), RegPair(DX), RegPair(EX), RegPair(SP), RegPair(GX), RegPair(HX));
            if (op < 0x10) Low(); else if (op < 0x20) Branch(); else if (op < 0x30) Misc8(); else if (op < 0x40) Misc16(); else if (op < 0x50) Alu8(); else if (op < 0x60) Alu16(); else if (op == 0x66) Svc(); else if (op == 0x67) MemOp(); else if (op < 0x70) Rt(); else if (op < 0x80) Jump(); else LoadStore();
        }
        catch (CpuAbort abort)
        {
            if (ipl == 15) Halted = true;
            else
            {
                EnterInterrupt(15, MachineStatus(HawkDmaInterruptRequested()));
                Reg(AL, abort.Code);
            }
        }
    }

    void ServiceInterrupts()
    {
        if (!interruptsEnabled) return;
        bool disk = HawkDmaInterruptRequested();
        bool mux = muxInterruptPending && muxInterruptEnabled && muxInterruptLevel > ipl;
        if (!disk && !mux) return;

        EnterInterrupt(mux ? muxInterruptLevel : 2, MachineStatus(disk));
    }

    void EnterInterrupt(int level, byte machineStatus)
    {
        SaveInterruptContext();
        ipl = (byte)level;
        ushort context = RegPair(GX);
        SetRegPair(GX, (ushort)((machineStatus << 8) | (context & 0xFF)));
        RestoreInterruptContext("interrupt", PC);
        interruptDepth++;
        Halted = false;
    }
    bool HawkDmaInterruptRequested() =>
        hawkInterruptPending && hawkInterruptEnabled && dmaEnabled && dmaMode == 0 && ipl < 2;

    byte MachineStatus(bool dmaInterrupt)
    {
        int validPageBit = (pageTable[(mmuMap << 5) | (PC >> 11)] & 0x80) == 0 ? 1 : 0;
        return (byte)((ipl << 4) | 4 | validPageBit | (dmaInterrupt ? 8 : 0));
    }

    byte ConditionByte() =>
        (byte)(((flags & C) << 4) | ((flags & (N | Z)) << 5) | ((flags & I) << 2));

    byte ContextLowByte() => (byte)(mmuMap | ConditionByte());

    void LoadConditionByte(int value) =>
        flags = (byte)(((value >> 4) & C) | ((value >> 5) & (N | Z)) | ((value >> 2) & I));

    void SaveInterruptContext()
    {
        SetRegPair(GX, (ushort)((RegPair(GX) & 0xFF00) | ContextLowByte()));
        SetRegPair(HX, PC);
    }
    void RestoreInterruptContext(string cause, ushort pc)
    {
        int context = RegPair(GX);
        LoadConditionByte(context);
        SelectMap(context & 7, cause, pc);
        PC = RegPair(HX);
    }

    void Low()
    {
        switch (op)
        {
            case 0x00: Halted = true; break; case 0x01: break;
            // Meisaka's CPU6 condition-code names are V/M/F/L: zero, minus,
            // fault/flag, and link.  Our storage names remain Z/N/I/C, so SF/RF
            // operate on I rather than N, while SL/RL operate on carry/link.
            case 0x02: flags |= I; break; case 0x03: flags &= unchecked((byte)~I); break;
            case 0x04: interruptsEnabled = true; break;
            case 0x05: interruptsEnabled = false; break;
            case 0x06: flags |= C; break; case 0x07: flags &= unchecked((byte)~C); break;
            case 0x08: flags = (byte)(flags ^ C); break;
            case 0x09: PC = RegPair(RT); SetRegPair(RT, Pop()); break;
            case 0x0A: ReturnInterrupt(); break;
            case 0x0D: SetRegPair(RT, PC); break;
            case 0x0E: break;
            case 0x0F: ReturnSvc(); break;
            default: Unknown(); break;
        }
    }
    void Branch()
    {
        bool t;
        switch (op & 15)
        {
            // Match Meisaka's branch table: BL/BF branch when link/F is set;
            // BNL/BNF branch when the corresponding condition is clear.
            case 0: t = (flags & C) != 0; break; case 1: t = (flags & C) == 0; break;
            case 2: t = (flags & I) != 0; break; case 3: t = (flags & I) == 0; break;
            case 4: t = (flags & Z) != 0; break; case 5: t = (flags & Z) == 0; break;
            case 6: t = (flags & N) != 0; break; // BM: branch on minus
            case 7: t = (flags & N) == 0; break; // BP: branch on plus
            case 8: t = (flags & (N | Z)) == 0; break; // BGZ: not minus and not zero
            case 9: t = (flags & (N | Z)) != 0; break; // BLE: less-or-equal zero
            case 10: case 11: case 12: case 13: t = (SenseSwitches & (1 << ((op & 15) - 10))) != 0; break;
            case 14: t = interruptsEnabled; break;
            case 15: t = clockTick; clockTick = false; break; // BCK: branch if the clock ticked (and consume the tick)
            default: t = false; break;
        }
        sbyte off = unchecked((sbyte)Fetch()); if (t) PC = (ushort)(PC + off);
    }

    void ReturnInterrupt()
    {
        int previousLevel = RegPair(GX) >> 12;
        SaveInterruptContext();
        ipl = (byte)previousLevel;
        RestoreInterruptContext("ri", curPc);
        if (interruptDepth > 0) interruptDepth--;
    }
    ushort Indexed(int size)
    {
        byte idx = Fetch();
        if ((idx & 0x10) != 0) Unknown();
        int r = (idx >> 4) >> 1;
        int transferSize = (idx & 4) != 0 ? 2 : size; // indirect forms point at word pointers
        ushort reg = RegPair(r);
        if ((idx & 3) == 2) reg = (ushort)(reg - transferSize);
        ushort a = reg;
        if ((idx & 3) == 1) reg = (ushort)(reg + transferSize);
        else if ((idx & 3) != 0 && (idx & 3) != 2) Unknown();
        SetRegPair(r, reg);
        if ((idx & 8) != 0) a = (ushort)(a + unchecked((sbyte)Fetch()));
        if ((idx & 4) != 0) a = Read16(a);
        return a;
    }
    ushort Addr(int size, int mode)
    {
        ushort a;
        switch (mode & 15)
        {
            case 0: a = PC; PC += (ushort)size; break;
            case 1: a = Fetch16(); break;
            case 2: a = Read16(Fetch16()); break;
            case 3: { sbyte off = unchecked((sbyte)Fetch()); a = (ushort)(PC + off); break; }
            case 4: { sbyte off = unchecked((sbyte)Fetch()); a = Read16((ushort)(PC + off)); break; }
            case 5: a = Indexed(size); break; default: a = RegPair(mode & 7); break;
        }
        return a;
    }
    void LoadStore()
    {
        if (op == 0xD7) { InterLevelStore(); return; }
        if (op == 0xE6) { InterLevelLoad(); return; }
        if (op == 0xF6) { Xio(); return; }
        if ((op & 15) == 6 || (op & 15) == 7)
        {
            // Opcodes 86..F7 with a low nibble of 6/7 are not addressing modes (Meisaka's opcode table):
            //   86 DPE, 96 SOP, A6 SEP (parity modes), B6 ECK, C6 DCK, D6 STR, F7 MVL; 87 97 A7 B7 C7 E7 are illegal.
            switch (op)
            {
                case 0x86: checkParity = false; return;
                case 0x96: writeEvenParity = false; return;
                case 0xA6: writeEvenParity = true; return;
                case 0xB6: clockEnabled = true; return;
                case 0xC6: clockEnabled = false; clockTick = false; return;
                case 0xD6: Str(); return;
                case 0xF7: Mvl(); return;
                default: Unknown(); return;
            }
        }
        int mode = op & 15;
        int byteRegister = (op & 0x40) != 0 ? BL : AL;
        int wordRegister = byteRegister >> 1;
        switch (op & 0x30)
        {
            case 0x00:
                Reg(byteRegister, Read8(Addr(1, mode)));
                Flag8(Reg(byteRegister), false, 0);
                break;
            case 0x10:
                SetRegPair(wordRegister, Read16(Addr(2, mode)));
                Flag16(RegPair(wordRegister), false, 0);
                break;
            case 0x20:
            {
                ushort address = Addr(1, mode);
                byte value = Reg(byteRegister);
                Write8(address, value);
                Flag8(value, false, 0);
                break;
            }
            case 0x30:
            {
                ushort address = Addr(2, mode);
                ushort value = RegPair(wordRegister);
                Write16(address, value);
                Flag16(value, false, 0);
                break;
            }
        }
    }
    ushort InterLevelAddr(int level, int reg) { return (ushort)((level << 4) | (reg & 14)); }
    ushort ReadInterLevelWord(int level, int reg)
    {
        int address = InterLevelAddr(level, reg);
        return (ushort)((mem[address] << 8) | mem[address + 1]);
    }
    ushort ReadInterLevelPair(int level, int pair) => ReadInterLevelWord(level, pair << 1);
    void WriteInterLevelWord(int level, int reg, int value)
    {
        int address = InterLevelAddr(level, reg);
        mem[address] = (byte)(value >> 8);
        mem[address + 1] = (byte)value;
    }
    void InterLevelStore()
    {
        byte e = Fetch();
        int level = e >> 4, reg = e & 15;
        WriteInterLevelWord(level, reg, RegPair(AX));
    }
    void InterLevelLoad()
    {
        byte e = Fetch();
        int level = e >> 4, reg = e & 15;
        // Compatibility path for code that polls IL6(A) before it has enabled
        // the real interrupt path.
        if (e == 0x60 && ReadInterLevelPair(6, AX) == 0 && terminalInput.Count != 0 &&
            (!interruptsEnabled || ReadInterLevelPair(6, HX) == 0))
            WriteInterLevelWord(6, AX, ReadMuxInput(terminalInput));
        SetRegPair(AX, ReadInterLevelWord(level, reg));
        Flag16(RegPair(AX), false, 0);
    }
    // F6 jk dd: LIO/SIO (system mode).  j = data register nibble, k&14 = base register, bit 0 of k selects SIO (store),
    // bit 4 of the byte (j odd) selects the byte form.  EA = (base + signed dd) | 0x3F000: always the I/O area.
    void Xio()
    {
        byte rvc = Fetch(); sbyte off = unchecked((sbyte)Fetch());
        ushort ea = (ushort)(RegPair((rvc & 14) >> 1) + off);
        ushort a = (ushort)(0xF000 | ea);
        int j = rvc >> 4; bool store = (rvc & 1) != 0, byteForm = (rvc & 0x10) != 0;
        if (byteForm)
        {
            if (store) WriteDev(a, Reg(j)); else { Reg(j, ReadDev(a)); Flag8(Reg(j), false, 0); }
        }
        else
        {
            if (store) { WriteDev(a, (byte)(RegPair(j >> 1) >> 8)); WriteDev((ushort)(a + 1), (byte)RegPair(j >> 1)); }
            else { SetRegPair(j >> 1, (ushort)((ReadDev(a) << 8) | ReadDev((ushort)(a + 1)))); Flag16(RegPair(j >> 1), false, 0); }
        }
    }
    void Rt()
    {
        if (op >= 0x6E)
        {
            ushort address = Fetch16();
            if (op == 0x6E) LoadConditionByte(Read8(address));
            else Write8(address, ConditionByte() | (~SenseSwitches & 15));
            return;
        }
        ushort a = Addr(2, op & 7);
        if ((op & 8) != 0) Write16(a, RegPair(RT));
        else SetRegPair(RT, Read16(a));
        Flag16(RegPair(RT), false, 0);
    }
    void Svc()
    {
        byte svc = Fetch();
        if (!BareMetal)
        {
            if (svc == 0x40) { CvitConsoleSvc(); return; }
            if (svc == 0x41) { DebugRegs(); return; }
            if (svc == 0x42) { DebugDump(ReadDebugAddress(0x0800)); return; }
            if (svc == 0x43) { DebugDisasm(ReadDebugAddress(0x0800)); return; }
            if (svc == 0x44) { StartDebugDeposit(ReadDebugAddress(0x0800)); return; }
            if (svc == 0x50) { StartCed(); return; }
            if (svc == 0x51) { TypeSystemMember(); return; }
            if (svc == 0x52) { CatalogSystem(); return; }
            if (svc == 0x53) { PrintCvitStatus(); return; }
            if (svc == 0x54) { StartKeyTrace(); return; }
            if (svc == 0x55) { PrefixCommand(); return; }
            if (svc == 0x56) { RunSystemMember(); return; }
            if (svc == 0x57) { FocalLoad(); return; }
            if (svc == 0x58) { FocalSave(); return; }
            if (svc == 0x59) { PrintCvitPanel(); return; }
        }

        // The caller's stack holds the argument, X and a packed context word.
        PushB(ContextLowByte());
        PushB(MachineStatus(HawkDmaInterruptRequested()));
        Push(RegPair(RT));
        SetRegPair(RT, PC);
        PushB(svc);
        flags = 0;
        SelectMap(0, "svc", curPc);
        PC = 0x0100;
    }
    string ReadCvitMemoryString(ushort p, int max = 256)
    {
        var s = new StringBuilder();
        for (int i = 0; i < max; i++)
        {
            byte ch = Read8((ushort)(p + i));
            if (ch == 0 || ch == 0x0D || ch == 0x0A) break;
            s.Append((char)(ch & 0x7F));
        }
        return s.ToString();
    }
    void FocalFileError(string message) => DebugOut("\r\n" + message + "\r\n");
    void FocalLoad()
    {
        var parsed = ParseCvitPath(ReadCvitMemoryString(RegPair(BX)), "", "LOAD", "OAD");
        if (String.IsNullOrEmpty(parsed.Member)) { FocalFileError("?LOAD WHAT"); return; }
        CvitFileSystem fs = CvitFsForDevice(parsed.Device);
        if (fs == null || !fs.TryReadTextMember(parsed.Prefix, parsed.Member, out string text)) { FocalFileError("?NO FILE"); return; }
        if (!IsKnownLibraryPrefix(parsed.Prefix)) { FocalFileError("?NO LIBRARY"); return; }
        // Clear the resident program and install the conventional numbered source.
        for (ushort p = 0x8000; p < 0xA000; p += 64) Write8(p, 0);
        int count = 0;
        foreach (string raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            string line = raw.TrimEnd();
            if (line.Length == 0) continue;
            int dot = line.IndexOf('.');
            if (dot <= 0 || !Int32.TryParse(line.Substring(0, dot), out int group)) continue;
            int end = dot + 1;
            while (end < line.Length && Char.IsDigit(line[end])) end++;
            if (!Int32.TryParse(line.Substring(dot + 1, end - dot - 1), out int sub)) continue;
            if (sub < 0 || sub > 99) continue;
            int key = group * 100 + sub;
            if (key <= 0 || key >= 10000 || count >= 128) continue;
            string body = end < line.Length ? line.Substring(end).TrimStart() : "";
            if (body.Length > 61) body = body.Substring(0, 61);
            ushort slot = (ushort)(0x8000 + count * 64);
            Write8(slot, (byte)(key >> 8)); Write8((ushort)(slot + 1), (byte)key);
            for (int i = 0; i < body.Length; i++) Write8((ushort)(slot + 2 + i), (byte)body[i]);
            Write8((ushort)(slot + 2 + body.Length), 0x0D);
            count++;
        }
        DebugOut($"\r\nLoaded {parsed.Display}\r\n");
    }
    void FocalSave()
    {
        var parsed = ParseCvitPath(ReadCvitMemoryString(RegPair(BX)), "", "SAVE", "AVE");
        if (String.IsNullOrEmpty(parsed.Member)) { FocalFileError("?SAVE WHAT"); return; }
        CvitFileSystem fs = CvitFsForDevice(parsed.Device);
        if (fs == null || !IsKnownLibraryPrefix(parsed.Prefix)) { FocalFileError("?NO LIBRARY"); return; }
        var lines = new List<(int Key, string Body)>();
        for (ushort slot = 0x8000; slot < 0xA000; slot += 64)
        {
            int key = (Read8(slot) << 8) | Read8((ushort)(slot + 1));
            if (key == 0) continue;
            var body = new StringBuilder();
            for (int i = 2; i < 64; i++)
            {
                byte ch = Read8((ushort)(slot + i));
                if (ch == 0 || ch == 0x0D) break;
                body.Append((char)(ch & 0x7F));
            }
            lines.Add((key, body.ToString()));
        }
        var text = new StringBuilder();
        foreach (var line in lines.OrderBy(x => x.Key))
            text.Append(line.Key / 100).Append('.').Append((line.Key % 100).ToString("00")).Append(' ').Append(line.Body).Append("\r\n");
        if (!fs.WriteTextMember(parsed.Prefix, parsed.Member, text.ToString(), true, out string error)) { FocalFileError(error); return; }
        DebugOut($"\r\nSaved {parsed.Display}\r\n");
    }
    void CvitConsoleSvc()
    {
        byte fn = Reg(BL);
        if (fn == 1) { Write8(0xF201, Reg(AL)); return; }
        if (fn == 2)
        {
            ushort p = RegPair(EX);
            for (int i = 0; i < 4096; i++)
            {
                byte ch = Read8((ushort)(p + i));
                if (ch == 0) break;
                Write8(0xF201, ch);
            }
            return;
        }
        if (fn == 3) { Reg(AL, terminalInput.Count != 0 ? terminalInput.Dequeue() : 0); Flag8(Reg(AL), false, 0); return; }
        if (Read8(0x0806) == 0x71)
        {
            Push(RegPair(RT));
            SetRegPair(RT, PC);
            PC = 0x0806;
            return;
        }
        Unknown();
    }
    void PushB(byte v) { ushort sp = (ushort)(RegPair(SP) - 1); Write8(sp, v); SetRegPair(SP, sp); }
    byte PopB() { ushort sp = RegPair(SP); byte v = Read8(sp); SetRegPair(SP, (ushort)(sp + 1)); return v; }
    void ReturnSvc()
    {
        SetRegPair(HX, PC);
        PopB(); // Skip the argument.
        ushort callerX = Pop();
        byte callerStatus = PopB();
        byte callerContext = PopB();
        PC = RegPair(RT);
        SetRegPair(RT, callerX);
        ipl = (byte)(callerStatus >> 4);
        SelectMap(callerContext & 7, "rsv", curPc);
    }
    void DebugOut(string s) { foreach (char ch in s) Write8(0xF201, ch); }
    void CedDisplayOut(string s)
    {
        ushort port = cedDisplayTerminal == 1 ? (ushort)0xF203 : (ushort)0xF201;
        foreach (char ch in s) Write8(port, ch);
    }
    ushort ReadDebugAddress(ushort defaultAddr)
    {
        const ushort line = CommandLineBuffer;
        ushort addr = 0;
        int digits = 0;
        bool started = false;
        for (int i = 0; i < 8; i++)
        {
            byte ch = (byte)(mem[(ushort)(line + i)] & 0x7F);
            if (ch == '\r' || ch == '\n') break;
            if (!started && (ch == ' ' || ch == '\t')) continue;
            if (!started && ch == '$') { started = true; continue; }
            int v = HexValue(ch);
            if (v >= 0 && digits < 4)
            {
                started = true;
                addr = (ushort)((addr << 4) | v);
                digits++;
            }
        }
        return digits == 0 ? defaultAddr : addr;
    }
    int HexValue(byte ch)
    {
        if (ch >= '0' && ch <= '9') return ch - '0';
        if (ch >= 'A' && ch <= 'F') return ch - 'A' + 10;
        if (ch >= 'a' && ch <= 'f') return ch - 'a' + 10;
        return -1;
    }
    void StartKeyTrace()
    {
        keyTraceActive = true;
        DebugOut("\r\nKEY TRACE: press keys; ESC exits.\r\n");
    }
    void KeyTraceKey(byte raw)
    {
        byte ch = (byte)(raw & 0x7F);
        if (ch == 0x1B) { keyTraceActive = false; DebugOut("\r\nLEAVING KEY TRACE\r\n"); return; }
        string name = ch switch { 0x08 => "BS", 0x09 => "TAB", 0x0A => "LF", 0x0D => "CR", 0x7F => "DEL", _ => ch >= 32 && ch < 127 ? ((char)ch).ToString() : "CTRL" };
        DebugOut($"${ch:X2} {name}\r\n");
    }
    void StartDebugDeposit(ushort addr)
    {
        debugDepositActive = true;
        debugDepositAddr = addr;
        debugDepositInput.Clear();
        DebugOut("Use '.' to end.\r\n");
        DebugDepositPrompt();
    }
    void DebugDepositPrompt()
    {
        DebugOut($"{debugDepositAddr:X4}: {mem[debugDepositAddr]:X2} __\b\b");
    }
    void DebugDepositKey(byte raw)
    {
        byte ch = (byte)(raw & 0x7F);
        if (ch == '\n') return;
        if (ch == '\r')
        {
            string s = debugDepositInput.ToString().Trim();
            DebugOut("\r\n");
            if (s == ".") { debugDepositActive = false; return; }
            if (s.Length > 0)
            {
                int v = 0, digits = 0;
                foreach (char c in s)
                {
                    int h = HexValue((byte)c);
                    if (h < 0 || digits >= 2) { digits = -1; break; }
                    v = (v << 4) | h;
                    digits++;
                }
                if (digits > 0)
                {
                    mem[debugDepositAddr] = (byte)v;
                    evenRamParity[debugDepositAddr++] = false;
                }
                else DebugOut("?HEX\r\n");
            }
            debugDepositInput.Clear();
            DebugDepositPrompt();
            return;
        }
        if (ch == 0x08 || ch == 0x7F)
        {
            if (debugDepositInput.Length > 0) { debugDepositInput.Length--; DebugOut("\b_\b"); }
            return;
        }
        if (ch == '.' || HexValue(ch) >= 0)
        {
            if (debugDepositInput.Length < 2 || (ch == '.' && debugDepositInput.Length == 0))
            {
                debugDepositInput.Append((char)ch);
                Write8(0xF201, ch);
            }
        }
    }
    CvitFileSystem CvitFsForDevice(int unit) => unit == 0 ? (cvitFileSystems[0] ?? cvitFs) : cvitFileSystems[unit];
    (int Device, string Prefix, string Member, string Display) ParseCvitPath(string spec, string defaultMember, params string[] commandPrefixes)
    {
        string s = RemoveWhitespace(spec).ToUpperInvariant();
        foreach (string cmdPrefix in commandPrefixes)
            if (s.StartsWith(cmdPrefix, StringComparison.Ordinal)) { s = s.Substring(cmdPrefix.Length); break; }
        int dev = currentCvitDevice;
        int colon = s.IndexOf(':');
        if (colon >= 0)
        {
            string d = s.Substring(0, colon);
            if (d == "H0") dev = 0; else if (d == "H1") dev = 1;
            s = s.Substring(colon + 1);
        }
        string prefix = currentCvitPrefix;
        string member = defaultMember;
        if (s.Length != 0)
        {
            if (s.StartsWith("/", StringComparison.Ordinal))
            {
                int slash = s.LastIndexOf('/');
                prefix = slash <= 0 ? "/" : s.Substring(0, slash);
                member = slash == s.Length - 1 ? "" : s.Substring(slash + 1);
            }
            else if (s.Contains('/'))
            {
                int slash = s.LastIndexOf('/');
                prefix = "/" + s.Substring(0, slash);
                member = slash == s.Length - 1 ? "" : s.Substring(slash + 1);
            }
            else member = s;
        }
        if (member.Length > 10) member = member.Substring(0, 10);
        string display = $"H{dev}:{prefix}" + (String.IsNullOrEmpty(member) ? "" : "/" + member);
        return (dev, prefix, member, display);
    }
    bool IsSystemPrefix(string prefix) => String.Equals(prefix, "/SYSTEM", StringComparison.OrdinalIgnoreCase) || prefix == "/";
    bool IsKnownLibraryPrefix(string prefix) => IsSystemPrefix(prefix) || String.Equals(prefix, "/HELP", StringComparison.OrdinalIgnoreCase);
    void TypeSystemMember()
    {
        var parsed = ParseCvitPath(ReadDebugLine(), "WELCOME", "YPE", "TYPE");
        CvitFileSystem fs = CvitFsForDevice(parsed.Device);
        if (fs == null) { DebugOut("?NO HAWK\r\n"); return; }
        if (!fs.LooksLikeSystemVolume())
        {
            if (TryTypeDisk6(parsed.Device, parsed.Prefix, parsed.Member)) return;
            DebugOut("?NO FILE\r\n");
            return;
        }
        if (!IsKnownLibraryPrefix(parsed.Prefix)) { DebugOut("?NO LIBRARY\r\n"); return; }
        if (!fs.TryReadTextMember(parsed.Prefix, parsed.Member, out string text)) { DebugOut("?NO FILE\r\n"); return; }
        DebugOut("\r\n");
        foreach (char ch in text) Write8(0xF201, ch);
        DebugOut("\r\n");
    }
    void RunSystemMember()
    {
        var parsed = ParseCvitPath(ReadDebugLine(), "", "UN", "RUN");
        if (String.IsNullOrEmpty(parsed.Member)) { DebugOut("?RUN WHAT\r\n"); return; }
        if (!IsSystemPrefix(parsed.Prefix)) { DebugOut("?NO LIBRARY\r\n"); return; }
        CvitFileSystem fs = CvitFsForDevice(parsed.Device);
        if (fs == null) { DebugOut("?NO HAWK\r\n"); return; }
        if (!fs.TryReadMember(parsed.Member, out byte[] data)) { DebugOut("?NO FILE\r\n"); return; }
        if (data.Length >= 9 && data[0] == (byte)'C' && data[1] == (byte)'V')
        {
            ushort load = (ushort)((data[2] << 8) | data[3]);
            ushort entry = (ushort)((data[4] << 8) | data[5]);
            int len = (data[6] << 8) | data[7];
            if (9 + len > data.Length || load + len > RamBytes) { DebugOut("?TOO BIG\r\n"); return; }
            LoadPhysicalRam(data, 9, load, len);
            Push(RegPair(RT));
            SetRegPair(RT, PC);
            PC = entry;
            return;
        }
        if (0x0100 + data.Length > RamBytes) { DebugOut("?TOO BIG\r\n"); return; }
        int clear = Math.Min(0x1000, RamBytes - 0x0100);
        Array.Clear(mem, 0x0100, clear);
        Array.Clear(evenRamParity, 0x0100, clear);
        LoadPhysicalRam(data, 0, 0x0100, data.Length);
        Push(RegPair(RT));
        SetRegPair(RT, PC);
        PC = 0x0100;
    }
    void CatalogSystem()
    {
        string line = ReadDebugLine();
        string s = RemoveWhitespace(line).ToUpperInvariant();
        foreach (string prefix in new[] { "ATALOG", "CATALOG", "AT", "CAT" })
            if (s.StartsWith(prefix, StringComparison.Ordinal)) { s = s.Substring(prefix.Length); break; }
        bool rootCatalog = s == "/" || s == "H0:" || s == "H1:" || s == "H0:/" || s == "H1:/";
        var parsed = ParseCvitPath(line, "", "ATALOG", "CATALOG", "AT", "CAT");
        string catalogPrefix = parsed.Prefix;
        if (IsSystemPrefix(parsed.Prefix) && String.Equals(parsed.Member, "SYSTEM", StringComparison.OrdinalIgnoreCase)) catalogPrefix = "/SYSTEM";
        if (IsSystemPrefix(parsed.Prefix) && String.Equals(parsed.Member, "HELP", StringComparison.OrdinalIgnoreCase)) catalogPrefix = "/HELP";
        CvitFileSystem fs = CvitFsForDevice(parsed.Device);
        if (fs == null) { DebugOut("?NO HAWK\r\n"); return; }
        if (!fs.LooksLikeSystemVolume())
        {
            if (TryCatalogDisk6(parsed.Device, rootCatalog ? "" : parsed.Member)) return;
            // Stage-2 images contain a valid /SYSTEM library and KERNEL but
            // intentionally omit COMMAND, so they are not full cvit volumes.
            if (fs.TryFindMember("/SYSTEM", "KERNEL", out _, out _))
            {
                DebugOut("\r\nNAME       TYPE\r\n");
                foreach (var entry in fs.ListMembers("/SYSTEM"))
                    DebugOut($"{entry.Name.PadRight(10)} {entry.Type}\r\n");
                return;
            }
            DebugOut("\r\n?NOT CVIT VOLUME\r\n");
            return;
        }
        if (!rootCatalog && !IsKnownLibraryPrefix(catalogPrefix)) { DebugOut("\r\n?NO LIBRARY\r\n"); return; }
        DebugOut("\r\nNAME       TYPE\r\n");
        foreach (var entry in rootCatalog ? fs.ListRootEntries() : fs.ListMembers(catalogPrefix))
            DebugOut($"{entry.Name.PadRight(10)} {entry.Type}\r\n");
    }
    bool TryCatalogDisk6(int device, string library)
    {
        if (device < 0 || device >= hawkImages.Length || hawkImages[device] == null) return false;
        var disk = new Disk6Catalog(hawkImages[device], HawkImageOffsetForLogicalSector, HawkSectorSize);
        bool ok = String.IsNullOrEmpty(library) ? disk.TryListRoot(out var entries) : disk.TryListLibrary(library, out entries);
        if (!ok) return false;
        DebugOut($"\r\nDISK6 {disk.Name}" + (String.IsNullOrEmpty(library) ? "" : $"/{library.ToUpperInvariant()}") + $" CODE {disk.Code}\r\n");
        DebugOut("NAME       TYPE\r\n");
        foreach (var entry in entries) DebugOut($"{entry.Name.PadRight(10)} {entry.Type}\r\n");
        return true;
    }
    bool TryTypeDisk6(int device, string prefix, string member)
    {
        if (device < 0 || device >= hawkImages.Length || hawkImages[device] == null) return false;
        string library = prefix.Trim('/');
        if (String.IsNullOrEmpty(library) || String.IsNullOrEmpty(member)) return false;
        var disk = new Disk6Catalog(hawkImages[device], HawkImageOffsetForLogicalSector, HawkSectorSize);
        if (!disk.TryReadLibraryText(library, member, out string text)) return false;
        DebugOut("\r\n");
        foreach (char ch in text) Write8(0xF201, ch);
        DebugOut("\r\n");
        return true;
    }
    void PrefixCommand()
    {
        string arg = ReadDebugLine();
        string s = RemoveWhitespace(arg).ToUpperInvariant();
        foreach (string prefix in new[] { "REFIX", "PREFIX" })
            if (s.StartsWith(prefix, StringComparison.Ordinal)) { s = s.Substring(prefix.Length); break; }
        if (s.Length == 0)
        {
            DebugOut($"\r\nH{currentCvitDevice}:{currentCvitPrefix}\r\n");
            return;
        }
        int dev = currentCvitDevice;
        int colon = s.IndexOf(':');
        if (colon >= 0)
        {
            string d = s.Substring(0, colon);
            if (d == "H0") dev = 0; else if (d == "H1") dev = 1;
            s = s.Substring(colon + 1);
        }
        if (s.Length == 0) s = currentCvitPrefix;
        if (!s.StartsWith("/", StringComparison.Ordinal)) s = "/" + s;
        currentCvitDevice = dev;
        currentCvitPrefix = s;
        DebugOut($"\r\nPREFIX H{currentCvitDevice}:{currentCvitPrefix}\r\n");
    }
    void PrintCvitPanel()
    {
        DebugOut("\r\n+------------------------------------------+\r\n");
        DebugOut("|       CENTURION CPU6  -  FRONT PANEL     |\r\n");
        DebugOut("+------------------------------------------+\r\n");
        DebugOut($"| POWER  ON       RUN {(Halted ? "HALT" : "ON  ")}       IPL {ipl:X1}              |\r\n");
        DebugOut($"| PC     {PC:X4}      FLAGS [{FlagString()}]                       |\r\n");
        DebugOut($"| AX     {RegPair(AX):X4}      BX     {RegPair(BX):X4}                |\r\n");
        DebugOut($"| RT     {RegPair(RT):X4}      DX     {RegPair(DX):X4}                |\r\n");
        DebugOut($"| EX     {RegPair(EX):X4}      SP     {RegPair(SP):X4}                |\r\n");
        DebugOut($"| GX     {RegPair(GX):X4}      HX     {RegPair(HX):X4}                |\r\n");
        DebugOut("+------------------------------------------+\r\n");
    }
    void PrintCvitStatus()
    {
        DebugOut("\r\nCPU6\r\n");
        DebugOut("MEM  128K\r\n\r\n");
        DebugOut("DISKS\r\n");
        DebugOut($" F0:  8\" FLOPPY   {(floppyImage == null ? "EMPTY" : "READY")}\r\n");
        DebugOut(" F1:  8\" FLOPPY   EMPTY\r\n");
        DebugOut(HawkStatusLine(0));
        DebugOut(HawkStatusLine(1));
        DebugOut("\r\nTERMINALS\r\n");
        DebugOut(" T0:  CONSOLE     9600\r\n");
        DebugOut(" T1:  MUX1        9600\r\n");
        DebugOut(" T2:  MUX2        OFFLINE\r\n");
        DebugOut(" T3:  MUX3        OFFLINE\r\n");
    }
    string HawkStatusLine(int unit)
    {
        if (unit < 0 || unit >= hawkImages.Length || hawkImages[unit] == null) return $" H{unit}:  HAWK        EMPTY\r\n";
        string kind = cvitFileSystems[unit] != null && cvitFileSystems[unit].LooksLikeSystemVolume() ? "CVIT" : "FOREIGN";
        return $" H{unit}:  HAWK        READY  {kind}\r\n";
    }
    void StartCed()
    {
        SetCedActiveFile(ReadDebugLine().Trim());
        CedLoadActiveFile();
        cedActive = true;
        cedAppendActive = false;
        cedDisplayTerminal = 0;
        cedInput.Clear();
        DebugOut("\r\nSYSTEM.CED V0.1\r\n");
        DebugOut($"ProDOS paths; active file {cedActiveDisplay}; DISPLAY defaults to current terminal. Q exits.\r\n");
        CedPrompt();
    }
    string ReadDebugLine()
    {
        const ushort line = CommandLineBuffer;
        var s = new StringBuilder();
        for (int i = 0; i < 32; i++)
        {
            byte ch = (byte)(mem[(ushort)(line + i)] & 0x7F);
            if (ch == '\r' || ch == '\n') break;
            s.Append((char)ch);
        }
        return s.ToString();
    }
    void SetCedActiveFile(string spec)
    {
        var parsed = ParseCvitPath(spec, "TEST", "ED", "CED");
        cedActiveFile = parsed.Member;
        cedActiveDisplay = parsed.Display;
    }
    void CedPrompt() { DebugOut(cedAppendActive ? $"{cedAppendLine,5} " : "CED:"); }
    void CedKey(byte raw)
    {
        byte ch = (byte)(raw & 0x7F);
        if (ch == '\n') return;
        if (ch == '\r')
        {
            string line = cedInput.ToString();
            cedInput.Clear();
            DebugOut("\r\n");
            CedCommand(line);
            if (cedActive) CedPrompt();
            return;
        }
        if (ch == 0x08 || ch == 0x7F)
        {
            if (cedInput.Length > 0) { cedInput.Length--; DebugOut("\b \b"); }
            return;
        }
        if (ch >= 32 && ch < 127)
        {
            cedInput.Append((char)ch);
            Write8(0xF201, ch);
        }
    }
    void CedCommand(string input)
    {
        string trimmed = input.Trim();
        string compact = RemoveWhitespace(trimmed).ToUpperInvariant();
        if (cedAppendActive)
        {
            if (trimmed.Length == 0 || trimmed == ".") { cedAppendActive = false; return; }
            cedLines[cedAppendLine] = trimmed;
            do { cedAppendLine++; } while (cedLines.ContainsKey(cedAppendLine));
            return;
        }
        if (compact.Length == 0) return;
        if (compact == "Q" || compact == "QUIT" || compact == "EXIT") { cedActive = false; DebugOut("LEAVING CED\r\n"); return; }
        if (compact == "HELP" || compact == "?") { DebugOut("A appends text; L lists all; Pfirst,last prints; W writes; DISPLAY T0/T1 selects output; Q quits\r\n"); return; }
        if (compact == "DISPLAY") { DebugOut($"DISPLAY T{cedDisplayTerminal}\r\n"); return; }
        if (compact.StartsWith("DISPLAY", StringComparison.Ordinal)) { CedSetDisplay(compact.Substring(7)); return; }
        if (compact == "L" || compact == "LIST") { CedList(); return; }
        if (compact == "A") { CedStartAppend(null); return; }
        if (compact[0] == 'A' && compact.Length > 1) { CedStartAppend(compact.Substring(1)); return; }
        if (compact == "W" || compact == "WRITE") { CedWriteActiveFile(); return; }
        if (compact.StartsWith("WRITE", StringComparison.Ordinal) && compact.Length > 5) { SetCedActiveFile(compact.Substring(5)); CedWriteActiveFile(); return; }
        if (compact[0] == 'W' && compact.Length > 1) { SetCedActiveFile(compact.Substring(1)); CedWriteActiveFile(); return; }
        if (compact[0] == 'P') { CedPrint(compact.Substring(1)); return; }
        if (compact.EndsWith("P", StringComparison.Ordinal) && compact.Length > 1) { CedPrint(compact.Substring(0, compact.Length - 1)); return; }
        if (Char.IsDigit(trimmed[0])) { CedSetLine(trimmed); return; }
        DebugOut("?CED\r\n");
    }
    string RemoveWhitespace(string s)
    {
        var b = new StringBuilder();
        foreach (char c in s) if (!Char.IsWhiteSpace(c)) b.Append(c);
        return b.ToString();
    }
    bool ParseNumber(string s, ref int i, out int n)
    {
        n = 0; int start = i;
        while (i < s.Length && Char.IsDigit(s[i])) { n = n * 10 + (s[i] - '0'); i++; }
        return i != start;
    }
    void CedStartAppend(string spec)
    {
        int start = 1;
        foreach (int n in cedLines.Keys) if (n >= start) start = n + 1;
        if (!String.IsNullOrEmpty(spec))
        {
            int i = 0;
            if (!ParseNumber(spec, ref i, out start) || i != spec.Length || start <= 0) { DebugOut("?LINE\r\n"); return; }
        }
        cedAppendLine = start;
        while (cedLines.ContainsKey(cedAppendLine)) cedAppendLine++;
        cedAppendActive = true;
    }
    void CedSetDisplay(string spec)
    {
        if (spec == "T0" || spec == "0" || spec == "CONSOLE") cedDisplayTerminal = 0;
        else if (spec == "T1" || spec == "1" || spec == "MUX1") cedDisplayTerminal = 1;
        else { DebugOut("?DISPLAY\r\n"); return; }
        DebugOut($"DISPLAY T{cedDisplayTerminal}\r\n");
    }
    void CedList()
    {
        foreach (var kv in cedLines) CedDisplayOut($"{kv.Key,5} {kv.Value}\r\n");
    }
    void CedPrint(string spec)
    {
        int i = 0;
        if (!ParseNumber(spec, ref i, out int first)) { DebugOut("?RANGE\r\n"); return; }
        int last = first;
        if (i < spec.Length && spec[i] == ',') { i++; if (!ParseNumber(spec, ref i, out last)) last = first; }
        foreach (var kv in cedLines)
            if (kv.Key >= first && kv.Key <= last) CedDisplayOut($"{kv.Key,5} {kv.Value}\r\n");
    }
    void CedSetLine(string input)
    {
        int i = 0;
        if (!ParseNumber(input, ref i, out int n)) { DebugOut("?LINE\r\n"); return; }
        string text = i < input.Length ? input.Substring(i).TrimStart() : "";
        if (text.Length == 0) cedLines.Remove(n);
        else cedLines[n] = text;
    }
    void CedLoadActiveFile()
    {
        cedLines.Clear();
        var path = ParseCvitPath(cedActiveDisplay, cedActiveFile);
        if (!IsKnownLibraryPrefix(path.Prefix)) return;
        CvitFileSystem fs = CvitFsForDevice(path.Device);
        if (fs == null || !fs.TryReadTextMember(path.Prefix, cedActiveFile, out string text)) return;
        int lineNo = 1;
        var line = new StringBuilder();
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\r' || ch == '\n')
            {
                if (line.Length != 0) cedLines[lineNo] = line.ToString();
                lineNo++;
                line.Clear();
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
            }
            else if (ch >= 32 && ch < 127) line.Append(ch);
        }
        if (line.Length != 0) cedLines[lineNo] = line.ToString();
    }
    void CedWriteActiveFile()
    {
        var path = ParseCvitPath(cedActiveDisplay, cedActiveFile);
        if (!IsKnownLibraryPrefix(path.Prefix)) { DebugOut("?NO LIBRARY\r\n"); return; }
        CvitFileSystem fs = CvitFsForDevice(path.Device);
        if (fs == null) { DebugOut("?NO HAWK\r\n"); return; }
        var text = new StringBuilder();
        foreach (var kv in cedLines) text.Append(kv.Value).Append("\r\n");
        if (!fs.WriteTextMember(path.Prefix, cedActiveFile, text.ToString(), createIfMissing: true, out string error)) { DebugOut(error + "\r\n"); return; }
        DebugOut($"Wrote {cedActiveDisplay}\r\n");
    }
    void DebugRegs()
    {
        DebugOut($"PC={PC:X4} FLAGS={FlagString(),-4} IPL={ipl:X1} AX={RegPair(AX):X4} BX={RegPair(BX):X4} RT={RegPair(RT):X4} DX={RegPair(DX):X4}\r\n");
        DebugOut($"EX={RegPair(EX):X4} SP={RegPair(SP):X4} GX={RegPair(GX):X4} HX={RegPair(HX):X4}\r\n");
    }
    void DebugDump(ushort a)
    {
        for (int row = 0; row < 4; row++)
        {
            ushort baseAddr = (ushort)(a + row * 16);
            var sb = new StringBuilder();
            sb.Append($"{baseAddr:X4}:");
            for (int i = 0; i < 16; i++) sb.Append($" {mem[(ushort)(baseAddr + i)]:X2}");
            sb.Append("  ");
            for (int i = 0; i < 16; i++) { byte b = mem[(ushort)(baseAddr + i)]; sb.Append(b >= 32 && b < 127 ? (char)b : '.'); }
            sb.Append("\r\n");
            DebugOut(sb.ToString());
        }
    }
    void DebugDisasm(ushort a)
    {
        for (int i = 0; i < 8; i++)
        {
            string text = MiniDisasm(a, out int len);
            DebugOut(text + "\r\n");
            a = (ushort)(a + len);
        }
    }
    string MiniDisasm(ushort pc, out int len)
    {
        byte op = mem[pc], b1 = mem[(ushort)(pc + 1)], b2 = mem[(ushort)(pc + 2)];
        len = 1;
        switch (op)
        {
            case 0x00: return $"{pc:X4}: 00       HLT";
            case 0x01: return $"{pc:X4}: 01       NOP";
            case 0x09: return $"{pc:X4}: 09       RSR";
            case 0x66: len = 2; return $"{pc:X4}: 66 {b1:X2}    SVC ${b1:X2}";
            case 0x71: len = 3; return $"{pc:X4}: 71 {b1:X2} {b2:X2} JMP ${((b1 << 8) | b2):X4}";
            case 0x79: len = 3; return $"{pc:X4}: 79 {b1:X2} {b2:X2} JSR ${((b1 << 8) | b2):X4}";
            case 0x80: len = 2; return $"{pc:X4}: 80 {b1:X2}    LDAB #${b1:X2}";
            case 0x81: len = 3; return $"{pc:X4}: 81 {b1:X2} {b2:X2} LDAB ${((b1 << 8) | b2):X4}";
            case 0x90: len = 3; return $"{pc:X4}: 90 {b1:X2} {b2:X2} LDA #${((b1 << 8) | b2):X4}";
            case 0x91: len = 3; return $"{pc:X4}: 91 {b1:X2} {b2:X2} LDA ${((b1 << 8) | b2):X4}";
            case 0xA1: len = 3; return $"{pc:X4}: A1 {b1:X2} {b2:X2} STAB ${((b1 << 8) | b2):X4}";
            case 0xB1: len = 3; return $"{pc:X4}: B1 {b1:X2} {b2:X2} STA ${((b1 << 8) | b2):X4}";
            case 0xC0: len = 2; return $"{pc:X4}: C0 {b1:X2}    LDBB #${b1:X2}";
            case 0xD0: len = 3; return $"{pc:X4}: D0 {b1:X2} {b2:X2} LDB #${((b1 << 8) | b2):X4}";
            case 0xE1: len = 3; return $"{pc:X4}: E1 {b1:X2} {b2:X2} STBB ${((b1 << 8) | b2):X4}";
            case 0xF1: len = 3; return $"{pc:X4}: F1 {b1:X2} {b2:X2} STB ${((b1 << 8) | b2):X4}";
            default: return $"{pc:X4}: {op:X2}       DB ${op:X2}";
        }
    }
    // MUL (0x77) / DIV (0x78), semantics from the Centurion optest07.asm ("Test MUL" / "Test DIV").
    // Operand byte e: high nibble = src, low nibble = dst; each nibble is pair*2 with bit 0 = "memory form".
    //   0x00  reg,reg    MUL s,d: s*d        DIV s,d: d / s
    //   0x10  literal    MUL= imm,s[,d]: imm*s     DIV= imm,s[,d]: s / imm     (imm word follows)
    //   0x01  direct     MUL/ addr,s[,d]: [addr]*s DIV/ addr,s[,d]: s / [addr] (address word follows)
    //   0x11  indexed    MUL- s,disp,d: [s+disp]*d DIV- s,disp,d: d / [s+disp] (word displacement follows)
    // Results go to d: MUL = upper 16 bits in d and lower 16 in the next pair when d is even (A,X,Z,C -> B,Y,S,P),
    // lower 16 only in d when d is odd.  DIV = remainder in d and quotient in the next pair when d is even,
    // quotient only in d when d is odd.  L is set when the division leaves a zero remainder.
    void MulDiv()
    {
        byte e = Fetch();
        bool so = (e & 0x10) != 0, dofl = (e & 0x01) != 0;
        int sp = (e >> 4) >> 1, dp = (e & 15) >> 1;
        uint x, y;                       // MUL: x*y.  DIV: dividend x, divisor y.
        bool mul = op == 0x77;
        if (!so && !dofl) { if (mul) { x = RegPair(sp); y = RegPair(dp); } else { x = RegPair(dp); y = RegPair(sp); } }
        else if (so && !dofl) { ushort imm = Fetch16(); if (mul) { x = imm; y = RegPair(sp); } else { x = RegPair(sp); y = imm; } }
        else if (!so && dofl) { ushort m = Read16(Fetch16()); if (mul) { x = m; y = RegPair(sp); } else { x = RegPair(sp); y = m; } }
        else { ushort disp = Fetch16(); ushort m = Read16((ushort)(RegPair(sp) + disp)); if (mul) { x = m; y = RegPair(dp); } else { x = RegPair(dp); y = m; } }
        bool wide = (dp & 1) == 0, hasNext = wide;
        int dn = (dp + 1) & 7;
        flags = (byte)(flags & ~(N | Z | C));
        if (mul)
        {
            uint r = x * y;
            if (hasNext) { SetRegPair(dp, (ushort)(r >> 16)); SetRegPair(dn, (ushort)r); } else SetRegPair(dp, (ushort)r);
            if (r == 0) flags |= Z; if ((r & 0x80000000) != 0) flags |= N;
        }
        else
        {
            if (y == 0) return;           // divide by zero: registers unchanged, L clear (behaviour unverified)
            uint q = x / y, rem = x % y;
            if (hasNext) { SetRegPair(dp, (ushort)rem); SetRegPair(dn, (ushort)q); } else SetRegPair(dp, (ushort)q);
            if ((ushort)q == 0) flags |= Z; if (((ushort)q & 0x8000) != 0) flags |= N; if (rem == 0) flags |= C;
        }
    }
    void Jump()
    {
        if (op == 0x77 || op == 0x78) { MulDiv(); return; }
        if (op == 0x76) { checkParity = true; return; }
        if (op == 0x7E) { PushBytes(); return; }
        if (op == 0x7F) { PopBytes(); return; }
        ushort n; switch (op & 7) { case 0: n = RegPair(AX); break; case 1: n = Fetch16(); break; case 2: n = Read16(Fetch16()); break; case 3: { sbyte off = unchecked((sbyte)Fetch()); n = (ushort)(PC + off); break; } case 4: { sbyte off = unchecked((sbyte)Fetch()); n = Read16((ushort)(PC + off)); break; } case 5: n = Indexed(2); break; default: Unknown(); return; }
        if ((op & 8) != 0) { Push(RegPair(RT)); SetRegPair(RT, PC); } PC = n;
    }
    void PushBytes()
    {
        byte e = Fetch();
        int r = e >> 4, count = (e & 15) + 1;
        ushort sp = RegPair(SP);
        r += count;
        while (count-- > 0) { sp--; r--; Write8(sp, Reg(r & 15)); }
        SetRegPair(SP, sp);
    }
    void PopBytes()
    {
        byte e = Fetch();
        int r = e >> 4, count = (e & 15) + 1;
        ushort sp = RegPair(SP);
        while (count-- > 0) { Reg(r & 15, Read8(sp)); sp++; r++; }
        SetRegPair(SP, sp);
    }
    // Real-time clock: ECK/DCK enable/disable it; while enabled it ticks (~60 Hz on hardware); BCK branches on the tick.
    bool clockEnabled, clockTick;
    int clockCycles;
    public int ClockPeriod = 20000;           // instructions per tick (hardware: 83333 microcycles)
    // STR (0xD6): 16-bit store with the inverse of the 5x extended modes.  e = left/right register nibbles:
    //   even,even  left <- right        even,odd  [addr16] <- right
    //   odd,even   literal word at PC <- right (self-modifying form)       odd,odd  [left+disp16] <- right
    void Str()
    {
        byte e = Fetch(); int l = (e >> 4) >> 1, r = (e & 15) >> 1; bool lo = (e & 0x10) != 0, ro = (e & 1) != 0;
        if (!lo && !ro) { SetRegPair(l, RegPair(r)); Flag16(RegPair(l), false, 0); return; }
        ushort a;
        if (!lo && ro) a = Fetch16();
        else if (lo && !ro) { a = PC; PC += 2; }
        else { ushort d = Fetch16(); a = (ushort)(RegPair(l) + d); }
        Write16(a, RegPair(r));
    }
    // MVL (0xF7): copy A+1 bytes from [B] to [Y] and save the next PC in P.
    void Mvl()
    {
        int length = RegPair(AX) + 1;
        ushort source = RegPair(BX), dest = RegPair(DX);
        SetRegPair(HX, PC);
        for (int i = 0; i < length; i++) Write8((ushort)(dest + i), Read8((ushort)(source + i)));
    }
    // 0x2E PageTable (MMU page file) instructions: 2E ssssmmnn, per the Centurion wiki (OpC_20-2F).
    // Map-major page table: 8 maps x 32 one-byte entries.
    public readonly byte[] pageTable = InitPageTable();
    static byte[] InitPageTable()
    {
        var t = new byte[8 * 32];
        for (int m = 0; m < 8; m++) { for (int i = 0; i < 30; i++) t[m * 32 + i] = (byte)i; t[m * 32 + 30] = 0x7E; t[m * 32 + 31] = 0x7F; }
        return t;
    }
    void PageTable()
    {
        byte sel = Fetch();
        int s = sel >> 4, mm = (sel >> 2) & 3, nn = sel & 3;
        if (mm != 3 || s > 5) { Unknown(); return; }
        byte o1 = Fetch();
        ushort ea;
        if (nn == 0) ea = Fetch16();
        else if (nn == 1)
        {
            byte rr = Fetch(); int r1 = rr >> 4, r2 = rr & 15;
            int imm = (r1 & 1) != 0 ? (short)Fetch16() : unchecked((sbyte)Fetch());
            ea = (ushort)(imm + RegPair(r1 >> 1) + ((r2 >> 1) != 0 ? RegPair(r2 >> 1) : 0));
        }
        else { Unknown(); return; }
        int map = o1 & 7, idx = o1 >> 3, n = (s <= 1) ? (idx + 1) : (s <= 3 ? 1 : 32 - idx), first = (s <= 1) ? 0 : idx;
        for (int i = 0; i < n; i++)
        {
            int slot = map * 32 + ((first + i) & 31);
            if ((s & 1) == 0) pageTable[slot] = Read8((ushort)(ea + i)); else Write8((ushort)(ea + i), (byte)((pageTable[slot] & 0x7F) | (MemStatus & 0x80)));
        }
    }
    void Misc8()
    {
        int r = AL, count = 1;
        if ((op & 8) == 0)
        {
            byte enc = Fetch();
            r = enc >> 4;
            int value = enc & 15;
            if (op == 0x22)
            {
                Reg(r, value);
                flags = (byte)(value == 0 ? Z : 0);
                return;
            }
            count = value + 1;
        }
        switch (op) { case 0x20: AdjustByteRegister(r, count); break; case 0x21: AdjustByteRegister(r, -count); break; case 0x23: Reg(r, Invert(Reg(r), 8, count - 1)); break; case 0x24: Reg(r, ShiftRightArithmetic(Reg(r), 8, count)); break; case 0x25: Reg(r, ShiftLeft(Reg(r), 8, count)); break; case 0x26: while (count-- > 0) Rrc8(r); break; case 0x27: while (count-- > 0) Rlc8(r); break; case 0x28: AdjustByteRegister(AL, 1); break; case 0x29: AdjustByteRegister(AL, -1); break; case 0x2A: Reg(AL, 0); flags = Z; break; case 0x2B: Reg(AL, ~Reg(AL)); Flag8(Reg(AL), false, 0); break; case 0x2C: Reg(AL, ShiftRightArithmetic(Reg(AL), 8, 1)); break; case 0x2D: Reg(AL, ShiftLeft(Reg(AL), 8, 1)); break; case 0x2E: PageTable(); break; case 0x2F: Dma(); break; default: Unknown(); break; }
    }
    // INR/DCR/CLR/IVR/SRR/SLR/RRR/RLR (0x30-0x37) with an odd register nibble operate on a memory word:
    //   3x 1c aaaa      op [aaaa]            (nibble 1 = "A" slot = direct address)
    //   3x rc dddd      op [reg + dddd]      (r odd, register = r&14; dddd is a 16-bit displacement)
    // c = count-1 for INR/DCR/shifts/rotates (Meisaka's opcode table; Centurion wiki OpC_30-3F).
    void MemRc(byte enc)
    {
        int pair = ((enc >> 4) & 14) >> 1;
        ushort ea = pair == 0 ? Fetch16() : (ushort)(RegPair(pair) + (short)Fetch16());
        if (op == 0x32)
        {
            int value = enc & 15;
            // CLR reads the destination and writes the low byte first.
            _ = Read16(ea);
            Write8((ushort)(ea + 1), value);
            Write8(ea, 0);
            flags = (byte)(value == 0 ? Z : 0);
            return;
        }
        int n = (enc & 15) + 1;
        ushort save = RegPair(AX);
        SetRegPair(AX, Read16(ea));
        switch (op)
        {
            case 0x30: AdjustWordRegister(AX, n); break;
            case 0x31: AdjustWordRegister(AX, -n); break;
            case 0x33: SetRegPair(AX, (ushort)Invert(RegPair(AX), 16, enc & 15)); break;
            case 0x34: SetRegPair(AX, (ushort)ShiftRightArithmetic(RegPair(AX), 16, n)); break;
            case 0x35: SetRegPair(AX, (ushort)ShiftLeft(RegPair(AX), 16, n)); break;
            case 0x36: while (n-- > 0) Rrc16(AX); break;
            case 0x37: while (n-- > 0) Rlc16(AX); break;
        }
        Write16(ea, RegPair(AX));
        SetRegPair(AX, save);
    }
    void Misc16()
    {
        int r = AX, count = 1;
        if ((op & 8) == 0)
        {
            byte enc = Fetch();
            if ((enc & 0x10) != 0) { MemRc(enc); return; }
            r = enc >> 5;
            int value = enc & 15;
            if (op == 0x32)
            {
                SetRegPair(r, (ushort)value);
                flags = (byte)(value == 0 ? Z : 0);
                return;
            }
            count = value + 1;
        }
        switch (op) { case 0x30: AdjustWordRegister(r, count); break; case 0x31: AdjustWordRegister(r, -count); break; case 0x33: SetRegPair(r, (ushort)Invert(RegPair(r), 16, count - 1)); break; case 0x34: SetRegPair(r, (ushort)ShiftRightArithmetic(RegPair(r), 16, count)); break; case 0x35: SetRegPair(r, (ushort)ShiftLeft(RegPair(r), 16, count)); break; case 0x36: while (count-- > 0) Rrc16(r); break; case 0x37: while (count-- > 0) Rlc16(r); break; case 0x38: AdjustWordRegister(AX, 1); break; case 0x39: AdjustWordRegister(AX, -1); break; case 0x3A: SetRegPair(AX, 0); flags = Z; break; case 0x3B: SetRegPair(AX, (ushort)~RegPair(AX)); Flag16(RegPair(AX), false, 0); break; case 0x3C: SetRegPair(AX, (ushort)ShiftRightArithmetic(RegPair(AX), 16, 1)); break; case 0x3D: SetRegPair(AX, (ushort)ShiftLeft(RegPair(AX), 16, 1)); break; case 0x3E: AdjustWordRegister(RT, 1); break; case 0x3F: AdjustWordRegister(RT, -1); break; }
    }
    void Alu8()
    {
        if (op == 0x46) { BigNum(); return; }
        if (op == 0x47) { MemOp(); return; }
        int s = AL, d = BL;
        if ((op & 8) == 0) { byte e = Fetch(); s = e >> 4; d = e & 15; }
        else if (op >= 0x4B)
        {
            d = op == 0x4B ? RL : op == 0x4C ? DL : op == 0x4D ? BL : op == 0x4E ? EL : SL;
            Reg(d, Reg(s)); Flag8(Reg(d), false, 0); return;
        }
        switch (op & 7) { case 0: Add8(d, s); break; case 1: Sub8(d, s); break; case 2: And8(d, s); break; case 3: Or8(d, s); break; case 4: Xor8(d, s); break; case 5: Reg(d, Reg(s)); Flag8(Reg(d), false, 0); break; default: Unknown(); break; }
    }
    void Alu16()
    {
        int s = AX, d = BX;
        bool extended = false;
        ushort src = 0, dst = 0;
        if ((op & 8) == 0)
        {
            byte e = Fetch();
            int mode = e & 0x11;
            s = (e >> 4) >> 1;
            d = (e & 15) >> 1;
            if (mode != 0)
            {
                ushort a = PC; PC += 2;
                if ((mode & 1) != 0) a = Read16(a);
                if (mode == 0x11) { a = (ushort)(a + RegPair(s)); s = d; }
                src = Read16(a);
                dst = RegPair(s);
                extended = true;
            }
        }
        else if (op >= 0x5B)
        {
            d = op == 0x5B ? RT : op == 0x5C ? DX : op == 0x5D ? BX : op == 0x5E ? EX : SP;
            SetRegPair(d, RegPair(s)); Flag16(RegPair(d), false, 0); return;
        }
        if (!extended) { src = RegPair(s); dst = RegPair(d); }
        ushort result;
        switch (op & 7)
        {
            case 0:
            {
                int r = dst + src;
                SetRegPair(d, (ushort)r);
                Flag16(r, true, r & 0x10000);
                SetArithmeticFault(~(src ^ dst) & (src ^ r), 0x8000);
                break;
            }
            case 1:
            {
                int r = src - dst;
                SetRegPair(d, (ushort)r);
                Flag16(r, true, r >= 0 ? 1 : 0);
                SetArithmeticFault((src ^ dst) & (src ^ r), 0x8000);
                break;
            }
            case 2: result = (ushort)(dst & src); SetRegPair(d, result); Flag16(result, false, 0); break;
            case 3: result = (ushort)(dst | src); SetRegPair(d, result); Flag16(result, false, 0); break;
            case 4: result = (ushort)(dst ^ src); SetRegPair(d, result); Flag16(result, false, 0); break;
            case 5: SetRegPair(d, src); Flag16(src, false, 0); break;
            default: Unknown(); break;
        }
    }
    ushort ExtendedOperandAddress(int mode, int length, bool first, byte? sharedRegisters)
    {
        switch (mode & 3)
        {
            case 0: return Fetch16();
            case 1:
            {
                byte regs = Fetch();
                int r1 = (regs >> 4) >> 1, r2 = (regs & 15) >> 1;
                int disp = (regs & 0x10) != 0 ? Fetch16() : unchecked((sbyte)Fetch());
                return (ushort)(disp + RegPair(r1) + (r2 == AX ? 0 : RegPair(r2)));
            }
            case 2:
            {
                byte registers = sharedRegisters ?? Fetch();
                int register = first ? registers >> 4 : registers & 15;
                if ((register & 1) != 0) Unknown();
                return RegPair(register >> 1);
            }
            case 3:
            {
                ushort address = PC;
                PC += (ushort)length;
                return address;
            }
            default: return 0;
        }
    }

    void BigNumberArithmetic(ushort source, int sourceLength, ushort dest, int destLength,
                             bool subtract, bool store, bool zeroDestination)
    {
        int width = Math.Max(sourceLength, destLength);
        int sourceByte = 0, destByte = 0, result = 0, destSignExtension = 0;
        int sourceMask = subtract ? 0xFF : 0;
        int carry = subtract ? 1 : 0;
        bool overflow = false, zero = true;
        // The original instruction reads and writes from the low byte up.
        // This matters when a destination byte aliases an unread source byte.
        for (int i = 1; i <= width; i++)
        {
            int sourceIndex = sourceLength - i;
            int destIndex = destLength - i;
            sourceByte = sourceIndex >= 0 ? Read8((ushort)(source + sourceIndex))
                : ((sourceByte & 0x80) != 0 ? 0xFF : 0);
            destByte = destIndex >= 0 ? Read8((ushort)(dest + destIndex))
                : ((destByte & 0x80) != 0 ? 0xFF : 0);
            if (zeroDestination) destByte = 0;

            int sum = destByte + (sourceByte ^ sourceMask) + carry;
            result = sum & 0xFF;
            carry = sum >> 8;
            zero &= result == 0;
            if (store && destIndex >= 0) Write8((ushort)(dest + destIndex), result);
            if (destIndex == 0) destSignExtension = (result & 0x80) != 0 ? 0xFF : 0;
            if (destIndex < 0 && result != destSignExtension) overflow = true;
        }

        overflow |= (~(sourceByte ^ sourceMask ^ destByte) & (destByte ^ result) & 0x80) != 0;
        flags = (byte)((carry != 0 ? C : 0) | (overflow ? I : 0)
            | ((result & 0x80) != 0 ? N : 0) | (zero ? Z : 0));
    }

    void BigNum()
    {
        byte lengths = Fetch();
        byte spec = Fetch();
        int selector = spec >> 4, m = (spec >> 2) & 3, n = spec & 3;
        int sourceLength = (lengths >> 4) + 1;
        int destLength = (lengths & 15) + 1;
        int firstLength = selector == 8 || selector == 9 ? Reg(AL) + 1 : sourceLength;
        byte? registers = m == 2 && n == 2 ? Fetch() : null;
        ushort op1 = ExtendedOperandAddress(m, firstLength, true, registers);
        ushort op2 = ExtendedOperandAddress(n, destLength, false, registers);
        if (selector <= 4) // A, S, C, ZAD and ZSU
        {
            SetRegPair(HX, PC);
            BigNumberArithmetic(op1, sourceLength, op2, destLength,
                subtract: selector == 1 || selector == 2 || selector == 4,
                store: selector != 2, zeroDestination: selector >= 3);
            return;
        }
        if (selector >= 5 && selector <= 7) // M, D, DRM
        {
            SetRegPair(HX, PC);
            MultiplyOrDivideBigNumber(selector, op1, sourceLength, op2, destLength);
            return;
        }
        if (selector == 8) // CTB/IBASECONV: base string to big number.
        {
            SetRegPair(HX, PC);
            ParseBigNumber(op1, op2, destLength, sourceLength + 1);
            return;
        }
        if (selector == 9) // CFB/OBASECONV: big number to formatted base string.
        {
            SetRegPair(HX, PC);
            FormatBigNumber(op1, op2, destLength, sourceLength + 1);
            return;
        }
        throw new InvalidOperationException($"unsupported bignum selector {selector:X} modes={m},{n} at ${(ushort)(PC - 1):X4}");
    }

    void ParseBigNumber(ushort source, ushort dest, int destLength, int radix)
    {
        int length = Reg(AL);
        BigInteger value = 0;
        BigInteger limit = BigInteger.One << (destLength * 8);
        for (int i = 0; i < length; i++)
        {
            int character = Read8((ushort)(source + i)) & 0x7F;
            if (character < '0' || (character > '9' && character < 'A'))
            {
                flags = I | N;
                return;
            }
            int digit = character <= '9' ? character - '0' : character - 'A' + 10;
            if (digit >= radix)
            {
                flags = (byte)(I | (digit == radix ? Z : 0));
                return;
            }
            value = value * radix + digit;
            if (value >= limit)
            {
                flags = (byte)(I | (i + 1 == length ? Z : 0));
                return;
            }
        }

        int combined = 0;
        for (int i = 0; i < destLength; i++)
        {
            int current = (int)((value >> (8 * (destLength - i - 1))) & 0xFF);
            Write8((ushort)(dest + i), current);
            combined |= current;
        }
        flags = 0;
        Flag8(combined, false, 0);
    }

    BigInteger ReadSignedBigNumber(ushort address, int length)
    {
        BigInteger value = unchecked((sbyte)Read8(address));
        for (int i = 1; i < length; i++)
            value = (value << 8) | Read8((ushort)(address + i));
        return value;
    }

    void WriteBigNumber(ushort address, int length, BigInteger value, bool lowByteFirst)
    {
        if (lowByteFirst)
        {
            for (int i = length - 1; i >= 0; i--)
            {
                Write8((ushort)(address + i), (int)(value & 0xFF));
                value >>= 8;
            }
        }
        else
        {
            for (int i = 0; i < length; i++)
                Write8((ushort)(address + i), (int)((value >> (8 * (length - i - 1))) & 0xFF));
        }
    }

    void MultiplyOrDivideBigNumber(int selector, ushort source, int sourceLength, ushort dest, int destLength)
    {
        bool multiply = selector == 5;
        BigInteger operand = ReadSignedBigNumber(source, sourceLength);
        if (!multiply && operand.IsZero)
        {
            flags = I | N;
            return;
        }
        BigInteger original = ReadSignedBigNumber(dest, destLength);
        bool negative = (original.Sign < 0) != (operand.Sign < 0);
        BigInteger magnitude = BigInteger.Abs(original);
        if (original.Sign < 0)
            WriteBigNumber(dest, destLength, magnitude, lowByteFirst: false);

        BigInteger remainder = 0;
        BigInteger result = multiply
            ? magnitude * BigInteger.Abs(operand)
            : BigInteger.DivRem(magnitude, BigInteger.Abs(operand), out remainder);
        if (!multiply)
        {
            WriteBigNumber(dest, destLength, result, lowByteFirst: false);
            if (selector == 7)
            {
                WriteBigNumber(RegPair(AX), sourceLength, original.Sign < 0 ? -remainder : remainder, lowByteFirst: false);
                // The ROM normalizes the quotient in place after writing the remainder.
                result = ReadSignedBigNumber(dest, destLength);
            }
        }
        if (negative) result = -result;
        WriteBigNumber(dest, destLength, result, lowByteFirst: true);

        BigInteger sign = BigInteger.One << (destLength * 8 - 1);
        BigInteger stored = result & ((sign << 1) - 1);
        bool overflow = multiply && (result < -sign || result >= sign || (result.IsZero && negative));
        flags = (byte)((stored >= sign ? N : 0) | (stored.IsZero && !(negative && multiply) ? Z : 0)
            | (overflow ? I : 0) | (selector == 7 && remainder.IsZero ? C : 0));
    }

    void FormatBigNumber(ushort field, ushort source, int sourceLength, int radix)
    {
        UInt128 value = 0;
        for (int i = 0; i < sourceLength; i++)
            value = (value << 8) | Read8((ushort)(source + i));

        int size = Reg(AL);
        if (size == 0) size = 256;
        int remaining = size;
        ushort cursor = (ushort)(field + size - 1);
        bool padding = false;
        bool repeatedMarker = false;
        while (remaining > 0)
        {
            if (value == 0 && (padding || size == 1)) break;
            int marker = Read8(cursor) & 0x7F;
            if (marker == '#')
            {
                if (padding)
                {
                    // A second # consumes digits and count at the same address.
                    if (remaining == 1) break;
                    repeatedMarker = true;
                    value /= (uint)radix;
                    remaining--;
                    continue;
                }
                padding = true;
                if (value == 0) break;
            }
            if (marker == '@' || marker == '#')
            {
                int digit = (int)(value % (uint)radix);
                value /= (uint)radix;
                Write8(cursor, 0x80 | (digit < 10 ? '0' + digit : 'A' + digit - 10));
            }
            cursor--;
            remaining--;
        }

        SetRegPair(AX, cursor);
        flags = (byte)(value != 0 ? I : 0);
        Flag16(cursor, false, 0);
        // If repeated markers leave just the current slot, the ROM skips padding.
        if (padding && value == 0 && (!repeatedMarker || remaining > 1))
        {
            byte pad = Reg(BL);
            while (remaining-- > 0) Write8(cursor--, pad);
        }
    }

    // The 0x67 form takes the length from AL and, for MVV, the terminator from AH.
    void MemOp()
    {
        byte spec = Fetch();
        int selector = spec >> 4;
        int sourceMode = (spec >> 2) & 3;
        int destMode = spec & 3;
        if (selector != 0 && selector != 1 && selector != 2 && selector != 4 && selector != 5 && selector != 6 && selector != 8 && selector != 9)
        {
            Unknown();
            return;
        }

        if (selector == 1)
        {
            if (sourceMode == 3 || destMode == 3) { Unknown(); return; }
            int end = (op == 0x67 ? Reg(AH) : Fetch()) & 0x7F;
            byte? compareRegisters = sourceMode == 2 && destMode == 2 ? Fetch() : null;
            ushort first = ExtendedOperandAddress(sourceMode, 0, true, compareRegisters);
            ushort second = ExtendedOperandAddress(destMode, 0, false, compareRegisters);
            SetRegPair(HX, PC);
            CompareTerminatedStrings(first, second, end);
            return;
        }

        if (selector == 0)
        {
            if (sourceMode == 3 || destMode == 3) { Unknown(); return; }
            byte? cvxRegisters = sourceMode == 2 && destMode == 2 ? Fetch() : null;
            ushort baseWord = ExtendedOperandAddress(sourceMode, 2, true, cvxRegisters);
            ushort record = ExtendedOperandAddress(destMode, 0, false, cvxRegisters);
            SetRegPair(HX, PC);
            ConvertExecutable(Read16(baseWord), record);
            return;
        }

        int length = (op == 0x67 ? Reg(AL) : Fetch()) + 1;
        byte terminator = 0;
        if (selector == 2) terminator = op == 0x67 ? Reg(AH) : Fetch();
        byte? registers = sourceMode == 2 && destMode == 2 ? Fetch() : null;
        ushort source = ExtendedOperandAddress(sourceMode, selector == 9 ? 1 : length, true, registers);
        ushort dest = ExtendedOperandAddress(destMode, length, false, registers);
        SetRegPair(HX, PC);

        if (selector == 2) // MVV: include the matching byte in the copy.
        {
            flags &= C | N;
            for (int i = 0; i < length; i++)
            {
                byte value = Read8(source);
                Write8(dest, value);
                if (value == terminator)
                {
                    SetRegPair(DX, source);
                    SetRegPair(EX, dest);
                    return;
                }
                source++;
                dest++;
            }
            flags |= I;
            SetRegPair(DX, source);
            SetRegPair(EX, dest);
            return;
        }
        if (selector == 4) for (int i = 0; i < length; i++) Write8((ushort)(dest + i), Read8((ushort)(source + i)));
        else if (selector == 5 || selector == 6)
        {
            int result = 0;
            for (int i = 0; i < length; i++)
            {
                ushort destination = (ushort)(dest + i);
                int sourceByte = Read8((ushort)(source + i));
                int destByte = Read8(destination);
                int value = selector == 5 ? sourceByte & destByte : sourceByte | destByte;
                Write8(destination, value);
                result |= value;
            }
            Flag8(result, false, 0);
        }
        else if (selector == 9) { byte v = Read8(source); for (int i = 0; i < length; i++) Write8((ushort)(dest + i), v); Flag8(v, false, 0); }
        else
        {
            int comparison = 0;
            for (int i = 0; i < length; i++)
            {
                int sourceByte = Read8((ushort)(source + i));
                comparison = Read8((ushort)(dest + i)) - sourceByte;
                if (comparison != 0) break;
            }
            flags = (byte)((flags & (C | I)) | (comparison < 0 ? N : 0) | (comparison == 0 ? Z : 0));
        }
    }

    static int FoldCenturionCharacter(byte value)
    {
        int character = value & 0x7F;
        return character >= 'a' && character <= 'z' ? character - ('a' - 'A') : character;
    }

    void CompareTerminatedStrings(ushort source, ushort dest, int terminator)
    {
        int comparison = 0;
        bool ended = false;
        for (int i = 0; i < 256; i++)
        {
            int first = FoldCenturionCharacter(Read8(source++));
            int second = FoldCenturionCharacter(Read8(dest++));
            comparison = second - first;
            if (comparison != 0 || first == terminator)
            {
                ended = true;
                break;
            }
        }
        SetRegPair(DX, source);
        SetRegPair(EX, dest);
        flags = (byte)((flags & C) | (comparison < 0 ? N : 0) | (comparison == 0 ? Z : 0) | (ended ? 0 : I));
    }

    void ConvertExecutable(ushort baseAddress, ushort source)
    {
        int type = Read8(source++);
        if (type == 0x80) // End of sector marker.
        {
            flags = C | Z;
            SetRegPair(EX, source);
            return;
        }

        int length = Read8(source++);
        ushort offset = Read16(source);
        source += 2;
        ushort dest = (ushort)(baseAddress + offset);
        SetRegPair(AX, dest);
        int checksum = type + length + (offset >> 8) + (offset & 0xFF);
        flags = 0;
        if (type == 0)
        {
            for (int i = 0; i < length; i++)
            {
                byte value = Read8(source++);
                checksum += value;
                Write8((ushort)(dest + i), value);
            }
            if (length == 0) flags = Z;
        }
        else
        {
            if ((length & 1) != 0) { flags = I; return; }
            // The relocation loop decrements its byte counter after each word.
            int bytes = length == 0 ? 256 : length;
            int relocation = (sbyte)type * dest;
            for (int i = 0; i < bytes; i += 2)
            {
                ushort fixup = Read16(source);
                source += 2;
                checksum += (fixup >> 8) + (fixup & 0xFF);
                ushort target = (ushort)(baseAddress + fixup);
                Write16(target, Read16(target) + relocation);
            }
        }

        checksum += Read8(source++);
        if ((checksum & 0xFF) != 0) { flags = I | Z; return; }
        SetRegPair(EX, source);
    }

    void Dma()
    {
        byte e = Fetch();
        int hi = e >> 4;
        int rp = hi >> 1; // DMA register operands use byte-register encoding: 0=A, A=S, etc.
        switch (e & 15)
        {
            case 0: dmaAddr = RegPair(rp); break;
            case 1: SetRegPair(rp, dmaAddr); break;
            case 2: dmaCount = RegPair(rp); break;
            case 3: SetRegPair(rp, dmaCount); break;
            case 4: dmaMode = (byte)(hi & 3); break;
            case 5: dmaMode = (byte)(RegPair(rp) & 3); break;
            case 6: dmaEnabled = true; break;
            case 7: dmaEnabled = false; break;
            case 8: dmaMap = (byte)(RegPair(rp) & 7); break;
            default: Unknown(); break;
        }
    }

    byte ReadHawkReg(ushort a)
    {
        switch (a - 0xF140)
        {
            case 0: return (byte)(0xF0 | (hawkUnit & 0x0F));
            case 1: return (byte)(hawkSectorAddress >> 8);
            case 2: return (byte)hawkSectorAddress;
            case 3: return hawkWriteMask;
            case 4: return hawkStatus;
            case 5: return HawkDriveStatus;
            case 8: return hawkCommand;
            default: return 0;
        }
    }
    void WriteHawkReg(ushort a, byte v)
    {
        switch (a - 0xF140)
        {
            case 0: hawkUnit = v; break;
            case 1: hawkSectorAddress = (ushort)((hawkSectorAddress & 0x00FF) | (v << 8)); break;
            case 2: hawkSectorAddress = (ushort)((hawkSectorAddress & 0xFF00) | v); break;
            case 3: hawkWriteMask = v; break;
            case 4: hawkStatus = v; break;
            case 5: hawkDriveStatus = v; break;
            case 8: hawkCommand = v; ExecuteHawkCommand(v); break;
            case 11:
                hawkUnit = (byte)(v & 15);
                hawkWriteMask = hawkCommand = hawkStatus = 0;
                hawkDriveStatus = 0x3F;
                hawkInterruptEnabled = hawkInterruptPending = false;
                break;
            case 12: hawkInterruptPending = true; break;
            case 13: hawkInterruptEnabled = false; break;
            case 14: hawkInterruptEnabled = true; break;
            case 15: hawkInterruptPending = false; break;
        }
    }
    void ExecuteHawkCommand(byte cmd)
    {
        EnsureHawk();
        hawkStatus = 0;
        hawkDriveStatus = 0x30;
        try
        {
            switch (cmd)
            {
                case 0: HawkTransfer(HawkOperation.Read); break;
                case 1: HawkTransfer(HawkOperation.Write); break;
                case 2: break; // seek: address register already names the target sector
                case 3: hawkSectorAddress = 0; break; // return to zero
                case 4: HawkTransfer(HawkOperation.Verify); break;
                case 5:
                case 6: break; // format steps: acknowledge only
                default: throw new InvalidOperationException("bad Hawk command");
            }
            hawkDriveStatus = 0x3F;
            if (cmd <= 4) hawkInterruptPending = true;
        }
        catch
        {
            hawkStatus = 0x80;
            hawkDriveStatus = 0x10;
            throw;
        }
    }
    int HawkLogicalSectorForAddress()
    {
        int cylinder = (hawkSectorAddress >> 5) & 0x7FF;
        int head = (hawkSectorAddress >> 4) & 1;
        int sector = hawkSectorAddress & 0x0F;
        return ((cylinder * HawkHeads) + head) * HawkSectorsPerTrack + sector;
    }
    int HawkImageOffsetForLogicalSector(int logicalSector) => HawkImageOffset + logicalSector * HawkSectorStride;
    enum HawkOperation { Read, Write, Verify }

    void HawkTransfer(HawkOperation operation)
    {
        bool read = operation == HawkOperation.Read;
        int unit = ActiveHawkUnit;
        byte[] image = ActiveHawkImage();
        int logicalSector = HawkLogicalSectorForAddress();
        int imageOffset = HawkImageOffsetForLogicalSector(logicalSector);
        int count = DmaTransferCount();
        if (count <= 0) count = HawkSectorSize;
        if (dmaAddr + count > 65536) throw new InvalidOperationException("Hawk DMA transfer crosses memory end");
        if (FloppyTrace)
        {
            int cylinder = (hawkSectorAddress >> 5) & 0x7FF, head = (hawkSectorAddress >> 4) & 1, sector = hawkSectorAddress & 0x0F;
            string first16 = read && imageOffset >= 0 && imageOffset < image.Length ? BitConverter.ToString(image, imageOffset, Math.Min(16, Math.Min(HawkSectorSize, image.Length - imageOffset))).Replace("-", " ") : "";
            Console.Error.WriteLine($"Hawk {operation.ToString().ToUpperInvariant()} unit={unit} cyl={cylinder} head={head} sector={sector} addr=${hawkSectorAddress:X4} bytes={count} dma=${dmaAddr:X4} raw_offset={imageOffset} stride={HawkSectorStride} first16={first16}");
        }
        MmuTrace.DmaStart(mmuMap, dmaMap, dmaAddr, count, curPc);
        byte[] verify = operation == HawkOperation.Verify ? new byte[Math.Min(count, HawkSectorSize)] : null;
        int remaining = count;
        while (remaining > 0)
        {
            int n = Math.Min(HawkSectorSize, remaining);
            int off = HawkImageOffsetForLogicalSector(logicalSector++);
            if (off < 0 || off + n > image.Length) throw new InvalidOperationException($"Hawk address out of range: unit={unit} addr=${hawkSectorAddress:X4} offset={off} count={n}");
            if (verify != null)
            {
                CopyDma(verify, 0, n, fromDevice: false);
                if (!image.AsSpan(off, n).SequenceEqual(verify.AsSpan(0, n))) hawkStatus |= 0x40;
            }
            else CopyDma(image, off, n, read);
            remaining -= n;
        }
        if (operation == HawkOperation.Write) SaveHawk(unit);
    }

    byte ReadFloppyReg(ushort a)
    {
        switch (a - 0xF140)
        {
            case 0: return floppyCommand;
            case 1: return floppyStatus;
            case 2: return floppyUnit;
            case 3: return floppyTrack;
            case 4: return floppySector;
            case 5: return floppyHead;
            default: return 0;
        }
    }
    void WriteFloppyReg(ushort a, byte v)
    {
        switch (a - 0xF140)
        {
            case 0: floppyCommand = v; ExecuteFloppyCommand(v); break;
            case 1: floppyStatus = v; break;
            case 2: floppyUnit = v; break;
            case 3: floppyTrack = v; break;
            case 4: floppySector = v; break;
            case 5: floppyHead = v; break;
        }
    }
    void ExecuteFloppyCommand(byte cmd)
    {
        floppyStatus = 0;
        try
        {
            switch (cmd)
            {
                case 0: floppyStatus = 1; return;
                case 1: FloppyTransfer(read: true); break;
                case 2: FloppyTransfer(read: false); break;
                case 3: floppyTrack = 0; break;
                default: throw new InvalidOperationException("bad floppy command");
            }
            floppyStatus = 1;
        }
        catch
        {
            floppyStatus = 0x81;
            throw;
        }
    }

    void WriteFfcCommand(byte cmd)
    {
        ffcCommand = cmd; ffcStatus = 0; ffcResult = 0;
        try
        {
            switch (cmd)
            {
                case 0x43: FfcLoadCommandBuffer(); break; // DMA command bytes from CPU to FFC
                case 0x45:
                    FfcExecuteCommandBuffer();
                    break; // execute buffered disk command, DMA data
                default: ffcResult = 0x80; break;
            }
        }
        catch
        {
            ffcResult = 0x80;
            throw;
        }
        finally { ffcStatus = 1; }
    }

    void CopyDma(byte[] device, int deviceOffset, int length, bool fromDevice)
    {
        while (length > 0)
        {
            ushort logical = dmaAddr;
            int physical = Phys(logical, dmaMap);
            int count = Math.Min(length, 0x800 - (logical & 0x7FF));
            if (physical < 0x100 || physical + count > Math.Min(RamBytes, 0x3F000))
                throw new InvalidOperationException($"DMA map {dmaMap} addresses unavailable RAM at ${physical:X5}");
            if (MmuTrace.Enabled)
            {
                if (fromDevice) MmuTrace.Write(pageTable, dmaMap, logical, count, curPc);
                else MmuTrace.Touch(dmaMap, logical, "read", curPc);
            }
            if (fromDevice) LoadPhysicalRam(device, deviceOffset, physical, count, writeEvenParity);
            else Buffer.BlockCopy(mem, physical, device, deviceOffset, count);
            dmaAddr = (ushort)(dmaAddr + count);
            dmaCount = (ushort)(dmaCount + count);
            deviceOffset += count;
            length -= count;
        }
    }

    int DmaTransferCount()
    {
        // Centurion boot code programs DMA count as one's-complement-ish FFFF-n;
        // the hardware transfers 0xFFFF-count bytes for these IPL paths.
        return dmaCount >= 0x8000 ? 0xFFFF - dmaCount : dmaCount;
    }

    void FfcLoadCommandBuffer()
    {
        int count = DmaTransferCount();
        if (count <= 0) count = 1;
        if (dmaAddr + count > 65536) throw new InvalidOperationException("FFC command DMA crosses memory end");
        ffcCommandBuffer = new byte[count];
        MmuTrace.DmaStart(mmuMap, dmaMap, dmaAddr, count, curPc);
        CopyDma(ffcCommandBuffer, 0, count, fromDevice: false);
        if (FloppyTrace) Console.Error.WriteLine($"FFC CMDBUF dma=${dmaAddr:X4} count={count} bytes={BitConverter.ToString(ffcCommandBuffer).Replace("-", " ")}");
    }

    void FfcExecuteCommandBuffer()
    {
        EnsureFloppy();
        int unit = 0, track = 0, head = 0, sector = 0, bytes = DmaTransferCount();
        bool read = false, write = false;
        for (int i = 0; i < ffcCommandBuffer.Length; )
        {
            byte c = ffcCommandBuffer[i++];
            if (c == 0xFF) break;
            switch (c)
            {
                case 0x81: if (i < ffcCommandBuffer.Length) unit = ffcCommandBuffer[i++]; break;
                case 0x83: if (i < ffcCommandBuffer.Length) track = ffcCommandBuffer[i++]; break;
                case 0x85: if (i < ffcCommandBuffer.Length) head = ffcCommandBuffer[i++]; break;
                case 0x88: read = true; if (i < ffcCommandBuffer.Length) sector = ffcCommandBuffer[i++]; if (i < ffcCommandBuffer.Length) i++; if (i + 1 < ffcCommandBuffer.Length) { bytes = (ffcCommandBuffer[i++] << 8) | ffcCommandBuffer[i++]; } break;
                case 0x89: write = true; if (i < ffcCommandBuffer.Length) sector = ffcCommandBuffer[i++]; if (i < ffcCommandBuffer.Length) i++; if (i + 1 < ffcCommandBuffer.Length) { bytes = (ffcCommandBuffer[i++] << 8) | ffcCommandBuffer[i++]; } break;
                default: break;
            }
        }
        if (!read && !write) { ffcResult = 0x40; return; }
        if (bytes <= 0) bytes = DmaTransferCount();
        int logicalSector;
        int imageOffset;
        if (FfcLinear)
        {
            // Experimental hard-disk/Hawk-style interpretation.  Normal FFC
            // floppy commands use track/sector addressing in the else branch.
            logicalSector = ((track & 0xff) << 8) | (sector & 0xff);
            imageOffset = logicalSector * FloppySectorSize;
            int maxSectors = FloppyTracks * FloppyHeads * FloppySectorsPerTrack;
            if (head < 0 || head >= FloppyHeads || logicalSector < 0 || logicalSector >= maxSectors) throw new InvalidOperationException($"FFC floppy address out of range: unit={unit} addr=${logicalSector:X4} hi={track} head={head} lo={sector} geometry={FloppyTracks}T/{FloppyHeads}H/{FloppySectorsPerTrack}S");
        }
        else
        {
            logicalSector = sector;
            imageOffset = (((track * FloppyHeads) + head) * FloppySectorsPerTrack + logicalSector) * FloppySectorSize;
            if (track < 0 || track >= FloppyTracks || head < 0 || head >= FloppyHeads || logicalSector < 0 || logicalSector >= FloppySectorsPerTrack) throw new InvalidOperationException($"FFC floppy address out of range: unit={unit} track={track} head={head} sector={sector} geometry={FloppyTracks}T/{FloppyHeads}H/{FloppySectorsPerTrack}S");
        }
        if (imageOffset + bytes > floppyImage.Length) bytes = Math.Max(0, floppyImage.Length - imageOffset);
        if (dmaAddr + bytes > 65536) throw new InvalidOperationException("FFC data DMA crosses memory end");
        if (FloppyTrace)
        {
            int peek = Math.Min(16, Math.Max(0, Math.Min(bytes, floppyImage.Length - imageOffset)));
            string first16 = read && peek > 0 ? BitConverter.ToString(floppyImage, imageOffset, peek).Replace("-", " ") : "";
            string addr = FfcLinear
                ? $"addr=${logicalSector:X4} hi={track:D2} lo={sector:D2}"
                : $"track={track:D2} head={head} sector={sector:D2} disk6=${(track * FloppySectorsPerTrack + sector):X4}";
            Console.Error.WriteLine($"FFC {(read ? "READ" : "WRITE")} unit={unit} {addr} bytes={bytes} dma=${dmaAddr:X4} raw_offset={imageOffset} first16={first16}");
        }
        MmuTrace.DmaStart(mmuMap, dmaMap, dmaAddr, bytes, curPc);
        CopyDma(floppyImage, imageOffset, bytes, read);
        if (!read) SaveFloppy();
        floppyUnit = (byte)unit; floppyTrack = (byte)track; floppySector = (byte)sector; floppyHead = (byte)head; floppyStatus = 1;
        ffcResult = 0;
    }

    void FloppyTransfer(bool read)
    {
        EnsureFloppy();
        int sector = floppySector == 0 ? 0 : floppySector - 1;
        if (floppyTrack >= FloppyTracks || floppyHead >= FloppyHeads || sector < 0 || sector >= FloppySectorsPerTrack) throw new InvalidOperationException("floppy address out of range");
        int imageOffset = (((floppyTrack * FloppyHeads) + floppyHead) * FloppySectorsPerTrack + sector) * FloppySectorSize;
        if (imageOffset + FloppySectorSize > floppyImage.Length) throw new InvalidOperationException("floppy image is too small for requested sector");
        int count = dmaCount == 0 ? FloppySectorSize : Math.Min(dmaCount, (ushort)FloppySectorSize);
        if (dmaAddr + count > 65536) throw new InvalidOperationException("floppy DMA transfer crosses memory end");
        MmuTrace.DmaStart(mmuMap, dmaMap, dmaAddr, count, curPc);
        CopyDma(floppyImage, imageOffset, count, read);
        if (!read) SaveFloppy();
    }
    void EnsureFloppy()
    {
        if (floppyImage == null) throw new InvalidOperationException("no floppy mounted; use --floppy image or monitor command: floppy image");
    }
    bool AnyHawkMounted => hawkImages[0] != null || hawkImages[1] != null;
    int ActiveHawkUnit => (hawkUnit & 0x0F) == 1 ? 1 : 0;
    byte[] ActiveHawkImage()
    {
        int unit = ActiveHawkUnit;
        if (hawkImages[unit] == null) throw new InvalidOperationException($"no Hawk H{unit} mounted; use --hawk{unit} image");
        return hawkImages[unit];
    }
    CvitFileSystem ActiveCvitFs => cvitFileSystems[ActiveHawkUnit] ?? cvitFs;
    void EnsureHawk()
    {
        ActiveHawkImage();
    }
    void SaveFloppy()
    {
        if (String.IsNullOrEmpty(floppyPath)) return;
        File.WriteAllBytes(floppyPath, floppyImage);
    }
    void SaveHawk() => SaveHawk(0);
    void SaveHawk(int unit)
    {
        if (unit < 0 || unit >= hawkImages.Length || String.IsNullOrEmpty(hawkPaths[unit]) || hawkImages[unit] == null) return;
        File.WriteAllBytes(hawkPaths[unit], hawkImages[unit]);
    }
    static bool IsAllZero(byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0) return true;
        for (int i = 0; i < bytes.Length; i++) if (bytes[i] != 0) return false;
        return true;
    }

    int Adjust(int value, int width, int delta)
    {
        int sign = 1 << (width - 1);
        int range = sign << 1;
        int signedResult = (value < sign ? value : value - range) + delta;
        int result = signedResult & (range - 1);
        flags = (byte)((flags & C) | (signedResult < -sign || signedResult >= sign ? I : 0)
            | ((result & sign) != 0 ? N : 0) | (result == 0 ? Z : 0));
        return result;
    }
    int Invert(int value, int width, int immediate)
    {
        int mask = (1 << width) - 1;
        int inverted = ~value & mask;
        if (immediate == 0)
        {
            if (width == 8) Flag8(inverted, false, 0);
            else Flag16(inverted, false, 0);
            return inverted;
        }
        int result = Adjust(inverted, width, immediate);
        flags = (byte)((flags & ~C) | (inverted + immediate > mask ? C : 0));
        return result;
    }
    void AdjustByteRegister(int register, int delta) => Reg(register, Adjust(Reg(register), 8, delta));
    void AdjustWordRegister(int register, int delta) =>
        SetRegPair(register, (ushort)Adjust(RegPair(register), 16, delta));
    void SetArithmeticFault(int overflowBits, int signBit) =>
        flags = (byte)((flags & ~I) | ((overflowBits & signBit) != 0 ? I : 0));

    void Add8(int d, int s)
    {
        int source = Reg(s), dest = Reg(d);
        int result = source + dest;
        Reg(d, result);
        Flag8(result, true, result & 0x100);
        SetArithmeticFault(~(source ^ dest) & (source ^ result), 0x80);
    }

    void Sub8(int d, int s)
    {
        int source = Reg(s), dest = Reg(d);
        int result = source - dest;
        Reg(d, result);
        Flag8(result, true, result >= 0 ? 1 : 0);
        SetArithmeticFault((source ^ dest) & (source ^ result), 0x80);
    }
    void And8(int d, int s) { int v = Reg(d) & Reg(s); Reg(d, v); Flag8(v, true, 0); } void Or8(int d, int s) { int v = Reg(d) | Reg(s); Reg(d, v); Flag8(v, true, 0); } void Xor8(int d, int s) { int v = Reg(d) ^ Reg(s); Reg(d, v); Flag8(v, true, 0); }
    int ShiftLeft(int value, int width, int count)
    {
        int sign = 1 << (width - 1);
        int range = sign << 1;
        long unsignedResult = (long)value << count;
        long signedResult = (long)(value < sign ? value : value - range) << count;
        int result = (int)(unsignedResult & (range - 1));
        flags = (byte)(((unsignedResult & range) != 0 ? C : 0)
            | (signedResult < -sign || signedResult >= sign ? I : 0)
            | ((result & sign) != 0 ? N : 0) | (result == 0 ? Z : 0));
        return result;
    }
    int ShiftRightArithmetic(int value, int width, int count)
    {
        int signed = width == 8 ? (sbyte)value : (short)value;
        int result = signed >> count;
        flags = (byte)((flags & I) | (((signed >> (count - 1)) & 1) != 0 ? C : 0)
            | (result < 0 ? N : 0) | (result == 0 ? Z : 0));
        return result;
    }
    void Rlc8(int r) { int v = Reg(r); int c = v & 0x80; v = ((v << 1) | ((flags & C) != 0 ? 1 : 0)) & 0xFF; Reg(r, v); Flag8(v, true, c); } void Rrc8(int r) { int v = Reg(r); int c = v & 1; v = (v >> 1) | ((flags & C) != 0 ? 0x80 : 0); Reg(r, v); Flag8(v, true, c); }
    void Add16(int d, int s) { int v = RegPair(d) + RegPair(s); SetRegPair(d, (ushort)v); Flag16(v, true, v & 0x10000); } void Sub16(int d, int s) { int v = RegPair(s) - RegPair(d); SetRegPair(d, (ushort)v); Flag16(v, true, v >= 0 ? 1 : 0); }
    void And16(int d, int s) { int v = RegPair(d) & RegPair(s); SetRegPair(d, (ushort)v); Flag16(v, true, 0); } void Or16(int d, int s) { int v = RegPair(d) | RegPair(s); SetRegPair(d, (ushort)v); Flag16(v, true, 0); } void Xor16(int d, int s) { int v = RegPair(d) ^ RegPair(s); SetRegPair(d, (ushort)v); Flag16(v, true, 0); }
    void Rlc16(int r) { int v = RegPair(r); int c = v & 0x8000; v = ((v << 1) | ((flags & C) != 0 ? 1 : 0)) & 0xFFFF; SetRegPair(r, (ushort)v); Flag16(v, true, c); } void Rrc16(int r) { int v = RegPair(r); int c = v & 1; v = (v >> 1) | ((flags & C) != 0 ? 0x8000 : 0); SetRegPair(r, (ushort)v); Flag16(v, true, c); }

    void Unknown() { throw new InvalidOperationException(String.Format("unknown/unsupported opcode {0:X2} near {1:X4} next={2:X2} {3:X2} {4:X2} {5:X2} {6:X2} {7:X2}", op, (ushort)(PC - 1), Peek(PC), Peek((ushort)(PC + 1)), Peek((ushort)(PC + 2)), Peek((ushort)(PC + 3)), Peek((ushort)(PC + 4)), Peek((ushort)(PC + 5)))); }
    string FlagString() { char[] s = new char[] { '-', '-', '-', '-' }; if ((flags & C) != 0) s[0] = 'C'; if ((flags & I) != 0) s[1] = 'I'; if ((flags & N) != 0) s[2] = 'N'; if ((flags & Z) != 0) s[3] = 'Z'; return new string(s); }
    public void DumpMem(ushort a, ushort n) { for (int i = 0; i < n; i += 16) { var sb = new StringBuilder(); sb.Append($"{(ushort)(a + i):X4}:"); for (int j = 0; j < 16 && i + j < n; j++) sb.Append($" {Peek((ushort)(a + i + j)):X2}"); Console.WriteLine(sb.ToString()); } }
    public void PrintRegs() { Console.WriteLine("PC={0:X4} FLAGS={1} IPL={2:X1} AX={3:X4} BX={4:X4} RT={5:X4} DX={6:X4} EX={7:X4} SP={8:X4} GX={9:X4} HX={10:X4}", PC, FlagString(), ipl, RegPair(AX), RegPair(BX), RegPair(RT), RegPair(DX), RegPair(EX), RegPair(SP), RegPair(GX), RegPair(HX)); }
    public void Dump(ushort a, int len) { for (int i = 0; i < len; i += 16) { Console.Write("{0:X4}: ", (ushort)(a + i)); for (int j = 0; j < 16 && i + j < len; j++) Console.Write("{0:X2} ", Read8((ushort)(a + i + j), cpuRead: false)); Console.WriteLine(); } }
    public void Modify(ushort a)
    {
        Console.WriteLine("memory modify: hex byte(s), blank=next, -=previous, .=done");
        while (true)
        {
            Console.Write("{0:X4} {1:X2}: ", a, Read8(a, cpuRead: false));
            string line = Console.ReadLine();
            if (line == null) return;
            line = line.Trim();
            if (line == "." || line.Equals("q", StringComparison.OrdinalIgnoreCase)) return;
            if (line == "-") { a--; continue; }
            if (line.Length == 0) { a++; continue; }
            string[] bytes = line.Split(new char[] { ' ', '\t', ',' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < bytes.Length; i++)
            {
                int v = Int32.Parse(bytes[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                if (v < 0 || v > 0xFF) throw new ArgumentException("byte out of range: " + bytes[i]);
                Write8(a, v, cpuWrite: false); a++;
            }
        }
    }
    public void SetByName(string name, ushort v) { name = name.ToLowerInvariant(); if (name == "pc") PC = v; else if (name == "ax") SetRegPair(AX, v); else if (name == "bx") SetRegPair(BX, v); else if (name == "rt") SetRegPair(RT, v); else if (name == "dx") SetRegPair(DX, v); else if (name == "ex") SetRegPair(EX, v); else if (name == "sp") SetRegPair(SP, v); else if (name == "gx") SetRegPair(GX, v); else if (name == "hx") SetRegPair(HX, v); else throw new ArgumentException("unknown register " + name); }
    public ushort GetRegPair(int r) { return RegPair(r); }
    public byte Peek(ushort a) { int p = Phys(a); return p >= 0x3F000 ? mem[0x30000 | (p & 0xFFFF)] : p < RamBytes ? mem[p] : (byte)0xFF; }
    public void Poke(ushort a, byte v) { Write8(a, v, cpuWrite: false); }
    public string Flags { get { return FlagString(); } }
    public byte Ipl { get { return ipl; } }
    public int TerminalInputCount { get { return terminalInput.Count; } }
    public int Mux1InputCount { get { return mux1Input.Count; } }
    public int InterruptDepth { get { return interruptDepth; } }
    public ushort DmaAddr { get { return dmaAddr; } }
    public ushort DmaCount { get { return dmaCount; } }
    public byte DmaMode { get { return dmaMode; } }
    public bool FloppyMounted { get { return floppyImage != null; } }
    public bool HawkMounted { get { return hawkImage != null; } }
    public byte FfcCommand { get { return ffcCommand; } }
    public byte FfcStatus { get { return ffcStatus; } }
    public byte FfcResult { get { return ffcResult; } }
    public int FfcCommandLength { get { return ffcCommandBuffer == null ? 0 : ffcCommandBuffer.Length; } }
    public byte FloppyCommand { get { return floppyCommand; } }
    public byte FloppyStatus { get { return floppyStatus; } }
    public byte FloppyUnit { get { return floppyUnit; } }
    public byte FloppyTrack { get { return floppyTrack; } }
    public byte FloppySector { get { return floppySector; } }
    public byte FloppyHead { get { return floppyHead; } }
    public byte HawkCommand { get { return hawkCommand; } }
    public byte HawkStatus { get { return hawkStatus; } }
    public byte HawkDriveStatus => (byte)((hawkDriveStatus & ~0x40) |
        ((hawkWriteMask & (1 << (hawkUnit & 7))) != 0 ? 0x40 : 0));
    public byte HawkUnit { get { return hawkUnit; } }
    public ushort HawkSectorAddress { get { return hawkSectorAddress; } }
    public int HawkCylinder { get { return (hawkSectorAddress >> 5) & 0x7FF; } }
    public int HawkHead { get { return (hawkSectorAddress >> 4) & 1; } }
    public int HawkSector { get { return hawkSectorAddress & 0x0F; } }
    public string CvitMode
    {
        get
        {
            if (debugDepositActive) return "DEBUG DEPOSIT";
            if (cedActive) return "CED";
            if (keyTraceActive) return "KEY TRACE";
            return "COMMAND";
        }
    }
    public string CvitPrefixDisplay { get { return $"H{currentCvitDevice}:{currentCvitPrefix}"; } }
    public string CvitActiveFileDisplay { get { return cedActiveDisplay; } }
    public string CommandLineBufferText
    {
        get
        {
            var s = new StringBuilder();
            for (int i = 0; i < 32; i++)
            {
                byte ch = (byte)(mem[(ushort)(CommandLineBuffer + i)] & 0x7F);
                if (ch == 0 || ch == '\r' || ch == '\n') break;
                s.Append(ch >= 32 && ch < 127 ? (char)ch : '.');
            }
            return s.ToString();
        }
    }
    public string LastTerminalKeyDisplay
    {
        get
        {
            if (!haveLastTerminalKey) return "";
            byte ch = (byte)(lastTerminalKey & 0x7F);
            string name = ch switch { 0x08 => "BS", 0x09 => "TAB", 0x0A => "LF", 0x0D => "CR", 0x1B => "ESC", 0x7F => "DEL", _ => ch >= 32 && ch < 127 ? ((char)ch).ToString() : "CTRL" };
            return $"${ch:X2} {name}";
        }
    }
    public void QueueTerminalInput(byte b)
    {
        lastTerminalKey = b;
        haveLastTerminalKey = true;
        if (debugDepositActive) DebugDepositKey(b);
        else if (cedActive) CedKey(b);
        else if (keyTraceActive) KeyTraceKey(b);
        else
        {
            terminalInput.Enqueue(b);
            RefreshMuxInterrupt();
        }
    }

    public void QueueMux1Input(byte b)
    {
        mux1Input.Enqueue(b);
        RefreshMuxInterrupt();
    }
}
