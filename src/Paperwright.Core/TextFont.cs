using System.Buffers.Binary;
using System.Text;
using SkiaSharp;

namespace Paperwright.Core;

/// <summary>
/// The font that Paperwright writes with: Liberation Sans, which is as wide as Arial and Helvetica and covers European languages.
/// Measures are in ems, so 1 is the font size. There is no kerning, so that the screen and the PDF agree.
/// </summary>
internal static class TextFont
{
    public const double LineHeight = 1.15, Ascent = 0.905, Descent = 0.212;
    /// <summary>From the top of a line to where the letters stand.</summary>
    public const double Baseline = Ascent + (LineHeight - Ascent - Descent) / 2;

    private static readonly byte[] File = Read();
    private static readonly Dictionary<string, (int Start, int Length)> Tables = ReadTables();
    private static readonly SKTypeface Face = SKTypeface.FromStream(new SKMemoryStream(File)) ?? throw new InvalidOperationException("The font is missing.");
    private static readonly int UnitsPerEm = U16("head", 18);
    private static readonly int GlyphCount = U16("maxp", 4);
    private static readonly int WideCount = U16("hhea", 34);

    private static byte[] Read()
    {
        using var stream = typeof(TextFont).Assembly.GetManifestResourceStream("LiberationSans-Regular.ttf")!;
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    public static ushort Glyph(int character) => character == '\u00A0' ? Face.GetGlyph(' ') : Face.GetGlyph(character);

    public static double Width(ushort glyph) => (double)U16("hmtx", Math.Min(glyph, WideCount - 1) * 4) / UnitsPerEm;

    public static double Measure(string line) => line.EnumerateRunes().Sum(r => Width(Glyph(r.Value)));

    public static SKPath Outline(IReadOnlyList<string> lines, float size)
    {
        var result = new SKPath { FillType = SKPathFillType.Winding };
        using var font = new SKFont(Face, size) { Hinting = SKFontHinting.None, LinearMetrics = true, Subpixel = true };
        for (var i = 0; i < lines.Count; i++)
        {
            double x = 0;
            foreach (var rune in lines[i].EnumerateRunes())
            {
                var glyph = Glyph(rune.Value);
                using var path = font.GetGlyphPath(glyph);
                if (path is { IsEmpty: false }) result.AddPath(path, (float)(x * size), (float)((i * LineHeight + Baseline) * size));
                x += Width(glyph);
            }
        }
        return result;
    }

    /// <param name="width">The room there is, in ems.</param>
    public static List<string> Wrap(string text, double width)
    {
        const double tolerance = 1e-6;
        var lines = new List<string>();
        foreach (var paragraph in text.Split('\n'))
        {
            var line = new StringBuilder();
            double used = 0;
            foreach (var rune in paragraph.EnumerateRunes())
            {
                var step = Width(Glyph(rune.Value));
                if (used + step > width + tolerance && line.Length > 0 && rune.Value != ' ')
                {
                    var full = line.ToString();
                    var space = full.LastIndexOf(' ');
                    line.Clear();
                    if (space > 0) line.Append(full, space + 1, full.Length - space - 1);
                    lines.Add((space > 0 ? full[..space] : full).TrimEnd(' '));
                    used = Measure(line.ToString());
                }
                line.Append(rune);
                used += step;
            }
            lines.Add(line.ToString());
        }
        return lines;
    }

    // ---- For the PDF

    public static (int Left, int Bottom, int Right, int Top) Box => (Thousandths(S16("head", 36)), Thousandths(S16("head", 38)), Thousandths(S16("head", 40)), Thousandths(S16("head", 42)));
    private static int Thousandths(int units) => (int)Math.Round(units * 1000.0 / UnitsPerEm);

    /// <summary>A smaller font file that has only some letters. They keep their numbers.</summary>
    public static byte[] Subset(IEnumerable<ushort> glyphs)
    {
        var keep = new SortedSet<int> { 0 };
        var pending = new Stack<int>(glyphs.Select(g => (int)g));
        while (pending.TryPop(out var glyph))
            if (keep.Add(glyph))
                foreach (var part in Parts(glyph)) pending.Push(part); // An accented letter may be built from others.

        using var outlines = new MemoryStream();
        var positions = new byte[(GlyphCount + 1) * 4];
        for (var glyph = 0; glyph < GlyphCount; glyph++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(positions.AsSpan(glyph * 4), (uint)outlines.Length);
            if (keep.Contains(glyph)) outlines.Write(Outline(glyph));
            while (outlines.Length % 4 != 0) outlines.WriteByte(0);
        }
        BinaryPrimitives.WriteUInt32BigEndian(positions.AsSpan(GlyphCount * 4), (uint)outlines.Length);

        var head = Table("head").ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(8), 0); // The checksum of the whole file, filled in below.
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(50), 1); // Positions are 4 bytes each.
        var tables = new SortedDictionary<string, byte[]>(StringComparer.Ordinal) { ["glyf"] = outlines.ToArray(), ["head"] = head, ["loca"] = positions };
        foreach (var name in (string[])["cvt ", "fpgm", "hhea", "hmtx", "maxp", "prep"])
            if (Tables.ContainsKey(name)) tables[name] = Table(name).ToArray();

        var power = (int)Math.Log2(tables.Count);
        var directory = new byte[12 + 16 * tables.Count];
        BinaryPrimitives.WriteUInt32BigEndian(directory, 0x00010000);
        Put16(4, tables.Count);
        Put16(6, 16 << power);
        Put16(8, power);
        Put16(10, 16 * tables.Count - (16 << power));
        using var file = new MemoryStream();
        file.Write(directory);
        int at = 12, headStart = 0;
        foreach (var (name, data) in tables)
        {
            if (name == "head") headStart = (int)file.Length;
            Encoding.ASCII.GetBytes(name, directory.AsSpan(at));
            BinaryPrimitives.WriteUInt32BigEndian(directory.AsSpan(at + 4), Sum(data));
            BinaryPrimitives.WriteUInt32BigEndian(directory.AsSpan(at + 8), (uint)file.Length);
            BinaryPrimitives.WriteUInt32BigEndian(directory.AsSpan(at + 12), (uint)data.Length);
            file.Write(data);
            while (file.Length % 4 != 0) file.WriteByte(0);
            at += 16;
        }
        var result = file.ToArray();
        directory.CopyTo(result, 0);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(headStart + 8), unchecked(0xB1B0AFBA - Sum(result)));
        return result;

        void Put16(int position, int value) => BinaryPrimitives.WriteUInt16BigEndian(directory.AsSpan(position), (ushort)value);
    }

    private static uint Sum(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        Span<byte> last = stackalloc byte[4];
        for (var i = 0; i < data.Length; i += 4)
        {
            last.Clear();
            data.Slice(i, Math.Min(4, data.Length - i)).CopyTo(last);
            sum = unchecked(sum + BinaryPrimitives.ReadUInt32BigEndian(last));
        }
        return sum;
    }

    private static ReadOnlySpan<byte> Outline(int glyph)
    {
        var wide = U16("head", 50) == 1;
        int Position(int index) => wide ? checked((int)BinaryPrimitives.ReadUInt32BigEndian(Table("loca")[(index * 4)..])) : U16("loca", index * 2) * 2;
        return Table("glyf")[Position(glyph)..Position(glyph + 1)];
    }

    private static List<int> Parts(int glyph)
    {
        const int wide = 1, scaled = 8, more = 32, scaledTwice = 64, matrix = 128;
        var parts = new List<int>();
        var outline = Outline(glyph);
        if (outline.Length < 10 || BinaryPrimitives.ReadInt16BigEndian(outline) >= 0) return parts;
        for (int at = 10, flags = more; (flags & more) != 0;)
        {
            flags = BinaryPrimitives.ReadUInt16BigEndian(outline[at..]);
            parts.Add(BinaryPrimitives.ReadUInt16BigEndian(outline[(at + 2)..]));
            at += 4 + ((flags & wide) != 0 ? 4 : 2) + ((flags & scaled) != 0 ? 2 : (flags & scaledTwice) != 0 ? 4 : (flags & matrix) != 0 ? 8 : 0);
        }
        return parts;
    }

    private static Dictionary<string, (int, int)> ReadTables() =>
        Enumerable.Range(0, BinaryPrimitives.ReadUInt16BigEndian(File.AsSpan(4))).Select(i => 12 + 16 * i).ToDictionary(
            at => Encoding.ASCII.GetString(File, at, 4),
            at => (BinaryPrimitives.ReadInt32BigEndian(File.AsSpan(at + 8)), BinaryPrimitives.ReadInt32BigEndian(File.AsSpan(at + 12))));

    private static ReadOnlySpan<byte> Table(string name) => File.AsSpan(Tables[name].Start, Tables[name].Length);
    private static int U16(string table, int at) => BinaryPrimitives.ReadUInt16BigEndian(Table(table)[at..]);
    private static int S16(string table, int at) => BinaryPrimitives.ReadInt16BigEndian(Table(table)[at..]);
}
