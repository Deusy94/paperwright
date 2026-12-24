using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Paperwright.Core;

/// <summary>A piece of PDF source text: one value, exactly as the file spells it.</summary>
internal readonly record struct Raw(byte[] Source, int Start, int End)
{
    public ReadOnlySpan<byte> Span => Source.AsSpan(Start, End - Start);
    public bool IsDictionary => Span.StartsWith("<<"u8);
    public bool IsArray => Span.StartsWith("["u8);
    public static Raw From(string text) { var bytes = Encoding.Latin1.GetBytes(text); return new Raw(bytes, 0, bytes.Length); }
}

internal readonly record struct Reference(int Number, int Generation)
{
    public override string ToString() => $"{Number} {Generation} R";
}

/// <summary>
/// Reads just enough of a PDF's structure to add to it. Values are kept as source text, so what is written back is what was there.
/// Anything unusual throws <see cref="FormatException"/>, and the caller then lets PDFium, which repairs damaged files, do the work.
/// </summary>
internal sealed class PdfObjects
{
    private const int MaxNesting = 100, MaxUnpacked = 256 << 20, Deleted = -1;

    private readonly record struct Entry(bool Packed, int Position, int Generation); // Position: an offset, or the number of the object stream.

    private readonly byte[] _file;
    private readonly Dictionary<int, Entry> _index = [];
    private readonly Dictionary<int, Dictionary<int, Raw>> _packed = [];

    public Dictionary<string, Raw> Trailer { get; }
    /// <summary>Where the newest index starts, and whether it is a stream or a plain table.</summary>
    public int IndexStart { get; }
    public bool IndexIsStream { get; }
    public int NextNumber { get; }

    public PdfObjects(byte[] file)
    {
        _file = file;
        if (!file.AsSpan().StartsWith("%PDF-"u8)) throw new FormatException("Something comes before the header, so positions are shifted.");
        var tailStart = Math.Max(0, file.Length - 2048);
        var marker = file.AsSpan(tailStart).LastIndexOf("startxref"u8);
        if (marker < 0) throw new FormatException("No index.");
        var at = tailStart + marker + 9;
        IndexStart = ReadInt(file, ref at);

        Dictionary<string, Raw>? newest = null;
        var visited = new HashSet<int>();
        var pending = new Queue<int>([IndexStart]);
        while (pending.TryDequeue(out var start))
        {
            if (!visited.Add(start)) continue;
            var position = SkipSpace(file, start);
            var isTable = StartsWith(file, position, "xref"u8);
            var trailer = isTable ? ReadTable(position + 4) : ReadIndexStream(position);
            if (newest is null)
            {
                newest = trailer;
                IndexIsStream = !isTable;
            }
            if (trailer.ContainsKey("Encrypt")) throw new FormatException("Encrypted.");
            if (isTable && trailer.TryGetValue("XRefStm", out var hybrid)) pending.Enqueue(ToInt(hybrid));
            if (trailer.TryGetValue("Prev", out var previous)) pending.Enqueue(ToInt(previous));
        }
        Trailer = newest!;
        NextNumber = Math.Max(ToInt(Trailer["Size"]), _index.Count == 0 ? 1 : _index.Keys.Max() + 1);
    }

    // ---- Objects

    /// <summary>Follows references until there is a plain value. Null when it leads nowhere.</summary>
    public Raw? Resolve(Raw value)
    {
        for (var i = 0; i < 20; i++)
        {
            if (AsReference(value) is not { } reference) return value.Span.SequenceEqual("null"u8) ? null : value;
            if (Load(reference.Number) is not { } target) return null;
            value = target;
        }
        throw new FormatException("References go round in circles.");
    }

    public Dictionary<string, Raw> Dictionary(Raw value) =>
        Resolve(value) is { IsDictionary: true } found ? ReadDictionary(found.Source, found.Start, out _) : throw new FormatException("Not a dictionary.");

    /// <summary>What is in a dictionary that is written out here, not a reference to one.</summary>
    public static Dictionary<string, Raw> Entries(Raw dictionary) => ReadDictionary(dictionary.Source, dictionary.Start, out _);

    /// <summary>The object's number and the generation it really has.</summary>
    public Reference AsStored(Reference id) => id with { Generation = _index[id.Number].Packed ? 0 : _index[id.Number].Generation };

    private Raw? Load(int number)
    {
        if (!_index.TryGetValue(number, out var entry) || entry.Position == Deleted) return null;
        if (entry.Packed) return Unpack(entry.Position).TryGetValue(number, out var inside) ? inside : null;
        var position = entry.Position;
        if (ReadInt(_file, ref position) != number || ReadInt(_file, ref position) != entry.Generation) throw new FormatException("The index is wrong.");
        Expect(_file, ref position, "obj"u8);
        position = SkipSpace(_file, position);
        return new Raw(_file, position, SkipValue(_file, position, 0));
    }

    /// <summary>The numbers of all objects that are not deleted.</summary>
    public IEnumerable<int> Numbers => _index.Where(e => e.Value.Position != Deleted).Select(e => e.Key);

    /// <summary>Whether both have the object at the same place. This is for a file and an earlier version that it starts with.</summary>
    public bool HasSamePlace(PdfObjects earlier, int number) =>
        _index.TryGetValue(number, out var here) && earlier._index.TryGetValue(number, out var there) && here == there
            && (!here.Packed || _index[here.Position] == earlier._index[there.Position]);

    public bool Exists(int number) => _index.TryGetValue(number, out var entry) && entry.Position != Deleted;

    /// <summary>An object with, for a stream, its data exactly as stored.</summary>
    public (Raw Value, ReadOnlyMemory<byte>? Data) LoadWithData(int number)
    {
        var value = Load(number) ?? Raw.From("null");
        if (!value.IsDictionary || _index[number].Packed) return (value, null);
        var at = SkipSpace(_file, value.End);
        if (!StartsWith(_file, at, "stream"u8)) return (value, null);
        at += 6;
        if (_file[at] == '\r') at++;
        if (_file[at] == '\n') at++;
        var length = ToInt(Resolve(Dictionary(value)["Length"]) ?? throw new FormatException("No length."));
        if (!StartsWith(_file, SkipSpace(_file, checked(at + length)), "endstream"u8)) throw new FormatException("The length is wrong.");
        return (value, _file.AsMemory(at, length));
    }

    private Dictionary<int, Raw> Unpack(int container)
    {
        if (_packed.TryGetValue(container, out var objects)) return objects;
        if (!_index.TryGetValue(container, out var entry) || entry.Packed) throw new FormatException("Missing object stream.");
        var (header, data) = ReadStream(entry.Position);
        var first = ToInt(header["First"]);
        var at = 0;
        objects = [];
        for (var i = ToInt(header["N"]); i > 0; i--)
        {
            var number = ReadInt(data, ref at);
            var start = SkipSpace(data, checked(first + ReadInt(data, ref at)));
            objects[number] = new Raw(data, start, SkipValue(data, start, 0));
        }
        return _packed[container] = objects;
    }

    // ---- Pages

    /// <param name="Inherited">What it does not set itself but gets from the page tree.</param>
    public sealed record Page(Reference Id, Dictionary<string, Raw> Values, IReadOnlyDictionary<string, Raw> Inherited);

    /// <summary>The nodes of the page tree, which are not pages themselves.</summary>
    public HashSet<int> PageTreeNodes { get; } = [];

    public List<Page> ReadPages()
    {
        var pages = new List<Page>();
        var visited = new HashSet<int>();
        var pending = new Stack<(Raw Node, Dictionary<string, Raw> Inherited)>();
        pending.Push((Dictionary(Trailer["Root"])["Pages"], []));
        while (pending.TryPop(out var next))
        {
            if (AsReference(next.Node) is not { } id || !visited.Add(id.Number)) throw new FormatException("Unusual page tree.");
            var values = Dictionary(next.Node);
            if (values.TryGetValue("Kids", out var kids))
            {
                PageTreeNodes.Add(id.Number);
                var inherited = new Dictionary<string, Raw>(next.Inherited);
                foreach (var name in (string[])["Resources", "MediaBox", "CropBox", "Rotate"])
                    if (values.TryGetValue(name, out var own)) inherited[name] = own;
                foreach (var kid in Enumerable.Reverse(Array(kids))) pending.Push((kid, inherited));
            }
            else pages.Add(new Page(AsStored(id), values, next.Inherited));
        }
        return pages;
    }

    public List<Raw> Array(Raw value) => Resolve(value) is { IsArray: true } array ? Items(array) : throw new FormatException("Not an array.");

    /// <summary>What is in an array that is written out here, not a reference to one.</summary>
    public static List<Raw> Items(Raw array)
    {
        var items = new List<Raw>();
        var at = SkipSpace(array.Source, array.Start + 1);
        while (array.Source[at] != ']')
        {
            var end = SkipValue(array.Source, at, 0);
            items.Add(new Raw(array.Source, at, end));
            at = SkipSpace(array.Source, end);
        }
        return items;
    }

    // ---- The index

    private Dictionary<string, Raw> ReadTable(int at)
    {
        while (true)
        {
            at = SkipSpace(_file, at);
            if (StartsWith(_file, at, "trailer"u8)) break;
            int first = ReadInt(_file, ref at), count = ReadInt(_file, ref at);
            for (var i = 0; i < count; i++)
            {
                int offset = ReadInt(_file, ref at), generation = ReadInt(_file, ref at);
                at = SkipSpace(_file, at);
                var kind = _file[at++];
                if (kind is not ((byte)'n' or (byte)'f')) throw new FormatException("Unusual index.");
                _index.TryAdd(first + i, new Entry(false, kind == 'n' ? offset : Deleted, generation)); // A deletion hides older versions.
            }
        }
        return ReadDictionary(_file, SkipSpace(_file, at + 7), out _);
    }

    private Dictionary<string, Raw> ReadIndexStream(int position)
    {
        var (header, data) = ReadStream(position);
        var widths = Array(header["W"]).Select(ToInt).ToArray();
        if (widths.Length != 3 || widths.Any(w => w is < 0 or > 8)) throw new FormatException("Unusual index.");
        var ranges = header.TryGetValue("Index", out var index) ? Array(index).Select(ToInt).ToArray() : [0, ToInt(header["Size"])];
        var at = 0;
        for (var r = 0; r + 1 < ranges.Length; r += 2)
        for (var number = ranges[r]; number < checked(ranges[r] + ranges[r + 1]); number++)
        {
            var type = widths[0] == 0 ? 1 : Field(widths[0]);
            var second = Field(widths[1]);
            var third = Field(widths[2]);
            _index.TryAdd(number, type switch
            {
                0 => new Entry(false, Deleted, 0),
                1 => new Entry(false, checked((int)second), checked((int)third)),
                2 => new Entry(true, checked((int)second), 0),
                _ => throw new FormatException("Unusual index."),
            });
        }
        return header;

        long Field(int width)
        {
            long value = 0;
            for (var i = 0; i < width; i++) value = value << 8 | data[at++];
            return value;
        }
    }

    // ---- Streams

    private (Dictionary<string, Raw> Header, byte[] Data) ReadStream(int position)
    {
        ReadInt(_file, ref position);
        ReadInt(_file, ref position);
        Expect(_file, ref position, "obj"u8);
        var header = ReadDictionary(_file, SkipSpace(_file, position), out position);
        Expect(_file, ref position, "stream"u8);
        if (_file[position] == '\r') position++;
        if (_file[position] == '\n') position++;
        var length = ToInt(Resolve(header["Length"]) ?? throw new FormatException("No length."));
        var packed = new MemoryStream(_file, position, length); // Throws if it runs past the end.
        if (!header.TryGetValue("Filter", out var filter)) return (header, packed.ToArray());
        if (filter.IsArray) filter = Array(filter).Single();
        if (!filter.Span.SequenceEqual("/FlateDecode"u8)) throw new FormatException("Unusual filter.");

        using var unpacked = new MemoryStream();
        using (var inflate = new ZLibStream(packed, CompressionMode.Decompress))
        {
            var buffer = new byte[81920];
            for (int read; (read = inflate.Read(buffer)) > 0;)
            {
                unpacked.Write(buffer, 0, read);
                if (unpacked.Length > MaxUnpacked) throw new FormatException("Too large.");
            }
        }
        var data = unpacked.ToArray();
        if (header.TryGetValue("DecodeParms", out var found) && Resolve(found) is { } settings)
        {
            if (settings.IsArray) settings = Array(settings).Single();
            if (Resolve(settings) is { IsDictionary: true } dictionary) data = UndoPrediction(data, Dictionary(dictionary));
        }
        return (header, data);
    }

    private static byte[] UndoPrediction(byte[] data, Dictionary<string, Raw> settings)
    {
        int Setting(string name, int normal) => settings.TryGetValue(name, out var value) ? ToInt(value) : normal;
        var predictor = Setting("Predictor", 1);
        if (predictor == 1) return data;
        int columns = Setting("Columns", 1);
        if (predictor < 10 || columns is < 1 or > 1000 || Setting("Colors", 1) != 1 || Setting("BitsPerComponent", 8) != 8) throw new FormatException("Unusual prediction.");
        var rows = data.Length / (columns + 1);
        var result = new byte[rows * columns];
        for (var row = 0; row < rows; row++)
        {
            var kind = data[row * (columns + 1)];
            for (var column = 0; column < columns; column++)
            {
                int left = column > 0 ? result[row * columns + column - 1] : 0;
                int up = row > 0 ? result[(row - 1) * columns + column] : 0;
                int corner = row > 0 && column > 0 ? result[(row - 1) * columns + column - 1] : 0;
                var guess = kind switch { 0 => 0, 1 => left, 2 => up, 3 => (left + up) / 2, 4 => Paeth(left, up, corner), _ => throw new FormatException("Unusual prediction.") };
                result[row * columns + column] = (byte)(data[row * (columns + 1) + 1 + column] + guess);
            }
        }
        return result;

        static int Paeth(int a, int b, int c)
        {
            int pa = Math.Abs(b - c), pb = Math.Abs(a - c), pc = Math.Abs(a + b - 2 * c);
            return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
        }
    }

    // ---- Text

    public static Reference? AsReference(Raw value)
    {
        var span = value.Span;
        if (span.Length < 5 || span[^1] != 'R' || span[0] is < (byte)'0' or > (byte)'9') return null;
        var at = value.Start;
        return new Reference(ReadInt(value.Source, ref at), ReadInt(value.Source, ref at));
    }

    public static int ToInt(Raw value) => int.Parse(value.Span, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);

    private static Dictionary<string, Raw> ReadDictionary(byte[] s, int at, out int end)
    {
        Expect(s, ref at, "<<"u8);
        var result = new Dictionary<string, Raw>();
        while (true)
        {
            at = SkipSpace(s, at);
            if (StartsWith(s, at, ">>"u8)) { end = at + 2; return result; }
            if (s[at] != '/') throw new FormatException("Unusual dictionary.");
            var keyEnd = SkipValue(s, at, 0);
            var key = DecodeName(s.AsSpan(at + 1, keyEnd - at - 1));
            at = SkipSpace(s, keyEnd);
            var valueEnd = SkipValue(s, at, 0);
            if (!result.TryAdd(key, new Raw(s, at, valueEnd))) throw new FormatException("A key is there twice.");
            at = valueEnd;
        }
    }

    private static string DecodeName(ReadOnlySpan<byte> name)
    {
        var text = Encoding.Latin1.GetString(name);
        if (!text.Contains('#')) return text;
        var result = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '#' && i + 2 < text.Length && byte.TryParse(text.AsSpan(i + 1, 2), NumberStyles.HexNumber, null, out var code))
            {
                result.Append((char)code);
                i += 2;
            }
            else result.Append(text[i]);
        }
        return result.ToString();
    }

    /// <summary>The bytes of a string value.</summary>
    public static byte[] DecodeBytes(Raw value)
    {
        var source = value.Span;
        var bytes = new List<byte>();
        if (source.StartsWith("<"u8) && !source.StartsWith("<<"u8))
        {
            var digits = Encoding.ASCII.GetString(source[1..^1]).Where(Uri.IsHexDigit).ToList();
            if (digits.Count % 2 == 1) digits.Add('0');
            bytes.AddRange(Convert.FromHexString(string.Concat(digits)));
        }
        else if (source.StartsWith("("u8))
        {
            for (var i = 1; i < source.Length - 1; i++)
            {
                if (source[i] == '\r') // Any line end counts as one line feed.
                {
                    bytes.Add((byte)'\n');
                    if (source[i + 1] == '\n') i++;
                    continue;
                }
                if (source[i] != '\\') { bytes.Add(source[i]); continue; }
                var next = source[++i];
                if (next is >= (byte)'0' and <= (byte)'7')
                {
                    var code = 0;
                    var digit = 0;
                    for (; digit < 3 && source[i] is >= (byte)'0' and <= (byte)'7'; digit++, i++) code = code * 8 + source[i] - '0';
                    i--;
                    bytes.Add((byte)code);
                }
                else if (next == '\r') { if (source[i + 1] == '\n') i++; } // The line goes on.
                else if (next != '\n') bytes.Add(next switch { (byte)'n' => 10, (byte)'r' => 13, (byte)'t' => 9, (byte)'b' => 8, (byte)'f' => 12, _ => next });
            }
        }
        else throw new FormatException("Not a string.");
        return bytes.ToArray();
    }

    /// <summary>The characters of a string value.</summary>
    public static string DecodeString(Raw value)
    {
        var data = DecodeBytes(value);
        if (data.AsSpan().StartsWith((byte[])[0xFE, 0xFF])) return Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2);
        if (data.AsSpan().StartsWith((byte[])[0xFF, 0xFE])) return Encoding.Unicode.GetString(data, 2, data.Length - 2);
        if (data.AsSpan().StartsWith((byte[])[0xEF, 0xBB, 0xBF])) return Encoding.UTF8.GetString(data, 3, data.Length - 3);
        return string.Concat(data.Select(b => b switch
        {
            // PDF's own character set, where it differs from Latin-1.
            >= 0x80 and <= 0x9E => "•†‡…—–ƒ⁄‹›−‰„“”‘’‚™ﬁﬂŁŒŠŸŽıłœšž"[b - 0x80],
            0xA0 => '€',
            >= 0x18 and <= 0x1F => "˘ˇˆ˙˝˛˚˜"[b - 0x18],
            _ => (char)b,
        }));
    }

    public static string DecodeName(Raw value) =>
        value.Span is [(byte)'/', ..] ? DecodeName(value.Span[1..]) : throw new FormatException("Not a name.");

    public static string EncodeName(string name)
    {
        var result = new StringBuilder("/");
        foreach (var c in name)
            if (c is > ' ' and < (char)127 && !"#/%()<>[]{}".Contains(c)) result.Append(c);
            else result.Append('#').Append(((int)c).ToString("X2"));
        return result.ToString();
    }

    /// <returns>The position just after the value that starts at <paramref name="at"/>.</returns>
    private static int SkipValue(byte[] s, int at, int depth)
    {
        if (depth > MaxNesting) throw new FormatException("Nested too deeply.");
        switch (s[at])
        {
            case (byte)'<' when s[at + 1] == '<':
                at = SkipSpace(s, at + 2);
                while (!StartsWith(s, at, ">>"u8)) at = SkipSpace(s, SkipValue(s, at, depth + 1));
                return at + 2;
            case (byte)'<':
                while (s[at] != '>') at++;
                return at + 1;
            case (byte)'[':
                at = SkipSpace(s, at + 1);
                while (s[at] != ']') at = SkipSpace(s, SkipValue(s, at, depth + 1));
                return at + 1;
            case (byte)'(':
                for (var open = 0; ; at++)
                {
                    if (s[at] == '\\') at++;
                    else if (s[at] == '(') open++;
                    else if (s[at] == ')' && --open == 0) return at + 1;
                }
            case (byte)'/':
                return SkipRegular(s, at + 1);
        }
        var end = SkipRegular(s, at);
        if (end == at) throw new FormatException("Unexpected character.");
        // "12 0 R" is one value.
        if (!IsNumber(s, at, end)) return end;
        var second = SkipSpace(s, end);
        if (second >= s.Length) return end;
        var secondEnd = SkipRegular(s, second);
        if (secondEnd == second || !IsNumber(s, second, secondEnd)) return end;
        var third = SkipSpace(s, secondEnd);
        return third < s.Length && s[third] == 'R' && SkipRegular(s, third) == third + 1 ? third + 1 : end;
    }

    private static bool IsNumber(byte[] s, int start, int end)
    {
        for (var i = start; i < end; i++) if (s[i] is < (byte)'0' or > (byte)'9') return false;
        return true;
    }

    private static int SkipRegular(byte[] s, int at)
    {
        while (at < s.Length && !IsSpace(s[at]) && !"()<>[]{}/%"u8.Contains(s[at])) at++;
        return at;
    }

    private static bool IsSpace(byte c) => c is 0 or 9 or 10 or 12 or 13 or 32;

    private static int SkipSpace(byte[] s, int at)
    {
        while (at < s.Length)
        {
            if (s[at] == '%') while (at < s.Length && s[at] is not (10 or 13)) at++;
            else if (IsSpace(s[at])) at++;
            else break;
        }
        return at;
    }

    private static bool StartsWith(byte[] s, int at, ReadOnlySpan<byte> text) => at <= s.Length && s.AsSpan(at).StartsWith(text);

    private static void Expect(byte[] s, ref int at, ReadOnlySpan<byte> text)
    {
        at = SkipSpace(s, at);
        if (!StartsWith(s, at, text)) throw new FormatException("Unexpected text.");
        at += text.Length;
    }

    private static int ReadInt(byte[] s, ref int at)
    {
        var start = SkipSpace(s, at);
        at = start;
        while (at < s.Length && s[at] is >= (byte)'0' and <= (byte)'9') at++;
        return int.Parse(s.AsSpan(start, at - start), NumberStyles.None, CultureInfo.InvariantCulture);
    }
}
