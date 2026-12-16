using System;
using System.IO;
using System.Text;

// Shared by the F7 monitor and headless runs. Never read guest memory to trace it.
internal sealed class MmuTrace : IDisposable
{
    StreamWriter log;
    readonly bool[] touched = new bool[256];
    public bool Enabled => log != null;

    public void Start(string path)
    {
        if (Enabled) throw new ArgumentException("MMU trace already on; use mmutrace off first");
        log = new StreamWriter(path, append: true);
        Reset();
    }

    public void Reset() => Array.Clear(touched);
    public void Flush() => log?.Flush();
    public void Stop()
    {
        var writer = log;
        log = null;
        writer?.Dispose();
    }
    public void Dispose() => Stop();

    // A full log disk must not turn a guest write into a failed disk transfer
    // or interrupt a context restore halfway through an instruction.
    void Emit(string line)
    {
        try { log?.WriteLine(line); }
        catch (IOException e)
        {
            try { Stop(); } catch (IOException) { /* already reporting the write failure */ }
            Console.Error.WriteLine("MMU trace stopped: " + e.Message);
        }
    }

    public void Switch(int oldMap, int newMap, ushort pc, string cause)
    {
        // A context load is significant even when stage 2 selects map 0 again.
        if (Enabled) Emit($"MAPSWITCH {oldMap}->{newMap} pc={pc:X4} cause={cause}");
    }

    public void DmaStart(int map, int dmaMap, ushort address, int count, ushort pc)
    {
        if (Enabled) Emit($"DMASTART map={map} dma_map={dmaMap} logical={address:X4} bytes={count} pc={pc:X4} hardware=unverified");
    }

    public void Touch(int map, int address, string kind, ushort pc)
    {
        int page = address >> 11, slot = map * 32 + page;
        if (touched[slot]) return;
        touched[slot] = true;
        Emit($"FIRSTTOUCH map={map} page={page:X2} {kind} pc={pc:X4}");
    }

    // CPU writes are single bytes; CopyDma already splits transfers at page boundaries.
    // Resolve aliases from the live table once per chunk so WPF takes effect immediately.
    public void Write(byte[] table, int map, int address, int count, ushort pc)
    {
        Touch(map, address, "write", pc);
        int slot = map * 32 + (address >> 11), frame = table[slot] & 0x7F;
        StringBuilder others = null;
        for (int i = 0; i < table.Length; i++)
        {
            if (i == slot || (table[i] & 0x7F) != frame) continue;
            others ??= new StringBuilder();
            others.Append($" map{i / 32} page{i % 32:X2}");
        }
        if (others == null) return;
        string aliases = others.ToString();
        for (int i = 0; i < count; i++)
            Emit($"ALIASWRITE frame={frame:X2} via map={map} logical={address + i:X4} pc={pc:X4} also:{aliases}");
    }
}
