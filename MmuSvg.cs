using System;
using System.Linq;
using System.Xml.Linq;

internal static class MmuSvg
{
    static readonly XNamespace Svg = "http://www.w3.org/2000/svg";
    const string Ink = "#152d40", Paper = "#f8f7f1", Muted = "#516473";
    const string Ram = "#30598a", Shared = "#006e65", Io = "#ad481c";
    const int Width = 1680, Height = 880;
    static int X(int page) => 122 + 47 * page + 7 * (page / 4) + (page >= 30 ? 12 : 0);
    static int Y(int map) => 220 + 74 * map;

    static XElement Rect(int x, int y, int w, int h, string fill, int radius = 0) =>
        new(Svg + "rect", new XAttribute("x", x), new XAttribute("y", y), new XAttribute("width", w),
            new XAttribute("height", h), new XAttribute("rx", radius), new XAttribute("fill", fill));
    static XElement Text(int x, int y, string value, string color = Ink, int size = 16, string anchor = "start") =>
        new(Svg + "text", new XAttribute("x", x), new XAttribute("y", y), new XAttribute("fill", color),
            new XAttribute("font-size", size), new XAttribute("text-anchor", anchor), value);
    static XElement Dot(int x, int y, int r, string color) =>
        new(Svg + "circle", new XAttribute("cx", x), new XAttribute("cy", y), new XAttribute("r", r), new XAttribute("fill", color));

    public static void Save(MmuSnapshot snapshot, string path)
    {
        var frames = Enumerable.Range(0, snapshot.Table.Length).GroupBy(i => snapshot.Table[i] & 0x7F).ToArray();
        var root = new XElement(Svg + "svg", new XAttribute("viewBox", $"0 0 {Width} {Height}"),
            new XAttribute("width", Width), new XAttribute("height", Height),
            new XAttribute("font-family", "DejaVu Sans Mono, monospace"),
            new XElement(Svg + "title", "CPU6 page map — " + snapshot.Label),
            new XElement(Svg + "desc", "Rows are maps, columns are logical pages. Stations show physical frames. Links join identical frames."),
            new XElement(Svg + "style", ".frame:hover .station circle { stroke: #152d40; stroke-width: 3; }"),
            Rect(0, 0, Width, Height, Paper), Rect(0, 0, Width, 110, Ink));
        string label = string.Concat(snapshot.Label.EnumerateRunes().Take(64));
        root.Add(Text(32, 49, "CPU6 / PAGE MAP", Paper, 32),
            Text(32, 85, $"{snapshot.Source}   {snapshot.Taken.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC   {label}", Paper),
            Text(1648, 47, $"{frames.Length} / 128 FRAMES MAPPED", Paper, 21, "end"),
            Text(1648, 84, $"{frames.Count(g => g.Count() > 1)} SHARED   /   2 KiB PER PAGE", Paper, 16, "end"));

        root.Add(Rect(X(30) - 27, 119, 101, 661, "#f9e5d5", 12),
            Text(X(30) + 24, 140, "RESET I/O", Io, 14, "middle"), Text(32, 169, "PAGE", Muted));
        for (int p = 0; p < 32; p++) root.Add(Text(X(p), 169, $"{p:X2}", Muted, 16, "middle"));
        for (int m = 0; m < 8; m++)
        {
            bool active = m == snapshot.CurrentMap;
            var row = new XElement(Svg + "g", new XAttribute("class", active ? "map active" : "map"),
                new XAttribute("id", $"map-{m}"), Rect(33, Y(m) - 19, 51, 38, active ? Ink : "#e1e7e6", 8),
                Text(59, Y(m) + 6, $"M{m}", active ? Paper : Ink, 18, "middle"),
                Rect(84, Y(m) - 3, X(31) - 84, 6, active ? Ink : "#adbcc2"));
            root.Add(row);
        }

        // Keep every link behind every station, including links spanning skipped maps.
        var links = new XElement(Svg + "g", new XAttribute("fill", "none"), new XAttribute("stroke-width", 3),
            new XAttribute("stroke-opacity", "0.52"));
        root.Add(links);
        foreach (var group in frames)
        {
            int frame = group.Key;
            string color = frame >= 0x7E ? Io : group.Count() > 1 ? Shared : Ram;
            var stations = new XElement(Svg + "g", new XAttribute("class", "frame"), new XAttribute("id", $"frame-{frame:X2}"));
            int previous = -1;
            foreach (var row in group.GroupBy(i => i / 32))
            {
                bool alias = row.Count() > 1;
                foreach (int slot in row)
                {
                    int map = row.Key, page = slot % 32, entry = snapshot.Table[slot];
                    int x = X(page), y = Y(map);
                    if (previous >= 0) links.Add(Link(previous, slot, frame, color));
                    previous = slot;
                    var station = new XElement(Svg + "g", new XAttribute("class", "station"),
                        new XAttribute("id", $"m{map}-p{page:X2}"),
                        new XElement(Svg + "title", $"Map {map} · page {page:X2} · logical {page << 11:X4}–{(page << 11) + 0x7FF:X4} · entry {entry:X2} · b7={entry >> 7} · frame {frame:X2}"),
                        Dot(x, y, 21, alias ? Ink : Paper), Dot(x, y, 18, color),
                        Text(x, y + 6, $"{frame:X2}", "white", 17, "middle"));
                    if (alias) station.Add(Text(x, y - 24, "!", Ink, 15, "middle"));
                    stations.Add(station);
                }
            }
            root.Add(stations);
        }
        root.Add(Rect(32, 795, Width - 64, 2, "#cdd6d6"),
            Dot(45, 836, 10, Ram), Text(66, 842, "RAM"), Dot(151, 836, 10, Shared), Text(172, 842, "Shared RAM"),
            Dot(319, 836, 10, Io), Text(340, 842, "I/O + ROM"), Text(490, 842, "!  Alias within map"),
            Text(790, 842, "Links join the same physical frame", Muted),
            Text(1648, 842, $"ACTIVE MAP  M{snapshot.CurrentMap}", Ink, 18, "end"));
        root.Save(path);
    }

    static XElement Link(int from, int to, int frame, string color)
    {
        int x = X(from % 32), y = Y(from / 32), u = X(to % 32), v = Y(to / 32);
        // When a frame skips a row, use the gutter rather than running the
        // connector straight through an unrelated station in that row.
        int bend = y == v ? y + 43 : (y + v) / 2;
        string route = v - y > Y(1) - Y(0)
            ? $"M{x} {y} Q{x + 24} {y + 18} {x + 24} {y + 36} V{v - 37} H{u} V{v}"
            : $"M{x} {y} C{x} {bend} {u} {bend} {u} {v}";
        return new XElement(Svg + "path", new XAttribute("class", "interchange"), new XAttribute("data-frame", $"{frame:X2}"),
            new XAttribute("stroke", color), new XAttribute("d", route));
    }
}
