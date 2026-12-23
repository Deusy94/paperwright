using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Paperwright.Core;

/// <summary>A page of a new file: where it comes from, and how many quarter turns clockwise it gets.</summary>
internal readonly record struct ArrangedPage(int Source, int Number, int Turns);

/// <summary>
/// Writes a new PDF from pages of one or more others. Only what the chosen pages need is copied, so what was removed is really gone.
/// The first file is the main one: its bookmarks, form and properties are kept. Fields on pages of the others become fixed pictures.
/// </summary>
internal sealed class PdfArranger
{
    private const int PerContainer = 100;

    private readonly PdfObjects[] _sources;
    private readonly List<PdfObjects.Page>[] _pages;
    private readonly Dictionary<(int Source, int Number), int> _numbers = [];
    private readonly Queue<(int Source, int Number)> _pending = [];
    /// <summary>Objects that must not be copied: removed pages, what lies on them, and the old page tree.</summary>
    private readonly HashSet<(int Source, int Number)> _left = [];
    /// <summary>New versions of objects.</summary>
    private readonly Dictionary<(int Source, int Number), Dictionary<string, Raw>> _changed = [];
    private readonly MemoryStream _file = new();
    private readonly List<(int Number, string Value)> _small = [];
    private readonly SortedDictionary<int, (byte Kind, long Place, int Within)> _index = [];
    private int _next = 1;

    private PdfArranger(IEnumerable<byte[]> sources)
    {
        _sources = [.. sources.Select(s => new PdfObjects(s))];
        _pages = [.. _sources.Select(s => s.ReadPages())];
    }

    /// <exception cref="FormatException">A file is built in a way this code does not handle. PDFium can store it again in a plain way.</exception>
    public static byte[] Arrange(IReadOnlyList<byte[]> sources, IReadOnlyList<ArrangedPage> pages)
    {
        try { return new PdfArranger(sources).Write(pages); }
        catch (Exception e) when (e is OverflowException or IndexOutOfRangeException or ArgumentException
            or KeyNotFoundException or InvalidOperationException or InvalidDataException) { throw new FormatException(e.Message, e); }
    }

    private byte[] Write(IReadOnlyList<ArrangedPage> pages)
    {
        var main = _sources[0];
        var root = main.Dictionary(main.Trailer["Root"]);
        for (var source = 0; source < _sources.Length; source++)
        {
            foreach (var node in _sources[source].PageTreeNodes) _left.Add((source, node));
            var kept = pages.Where(p => p.Source == source).Select(p => p.Number).ToHashSet();
            foreach (var page in _pages[source].Where((_, i) => !kept.Contains(i)))
            {
                _left.Add((source, page.Id.Number));
                foreach (var note in Annotations(source, page)) if (PdfObjects.AsReference(note) is { } id) _left.Add((source, id.Number));
            }
            // A note may be on more than one page.
            foreach (var number in kept)
                foreach (var note in Annotations(source, _pages[source][number])) if (PdfObjects.AsReference(note) is { } id) _left.Remove((source, id.Number));
        }

        Bytes("%PDF-1.7\n%\u00E2\u00E3\u00CF\u00D3\n");
        int rootNumber = _next++, treeNumber = _next++;
        // First all numbers, as pages can refer to each other.
        foreach (var page in pages)
            if (!_numbers.TryAdd((page.Source, _pages[page.Source][page.Number].Id.Number), _next++)) throw new FormatException("A page is there twice.");

        var some = pages.Count(p => p.Source == 0) < _pages[0].Count;
        var sameOrder = pages.Count == _pages[0].Count && pages.Select((p, i) => p.Source == 0 && p.Number == i).All(same => same);
        root["Pages"] = Raw.From("null");
        root.Remove("Perms"); // About a certificate signature, which does not survive this.
        if (!sameOrder)
        {
            root.Remove("PageLabels");
            root.Remove("Threads");
        }
        if (some)
        {
            // The outline for screen readers can hold the text of any page.
            root.Remove("StructTreeRoot");
            root.Remove("MarkInfo");
            root.Remove("OpenAction");
            PruneBookmarks(root);
            PruneForm(root);
        }
        var untagged = !root.ContainsKey("StructTreeRoot");

        foreach (var page in pages) WritePage(page, treeNumber, untagged);
        var kids = string.Join(' ', pages.Select(p => $"{_numbers[(p.Source, _pages[p.Source][p.Number].Id.Number)]} 0 R"));
        Small(treeNumber, $"<</Type/Pages/Count {pages.Count}/Kids[{kids}]>>");
        root.Remove("Pages");
        Small(rootNumber, $"<<{Entries(0, root)}/Pages {treeNumber} 0 R>>");
        var trailer = new StringBuilder($"/Root {rootNumber} 0 R");
        if (main.Trailer.TryGetValue("Info", out var info)) trailer.Append($"/Info {Copy(0, info)}");
        if (main.Trailer.TryGetValue("ID", out var identity)) trailer.Append($"/ID {Copy(0, identity)}");

        while (_pending.TryDequeue(out var next)) CopyObject(next.Source, next.Number);
        WriteContainers();
        WriteIndex(trailer.ToString());
        return _file.ToArray();
    }

    private List<Raw> Annotations(int source, PdfObjects.Page page) =>
        page.Values.TryGetValue("Annots", out var notes) && _sources[source].Resolve(notes) is not null ? _sources[source].Array(notes) : [];

    private void WritePage(ArrangedPage page, int tree, bool untagged)
    {
        var (id, values, inherited) = _pages[page.Source][page.Number];
        foreach (var (name, value) in inherited) values.TryAdd(name, value);
        var turn = values.TryGetValue("Rotate", out var rotate) && _sources[page.Source].Resolve(rotate) is { } known ? PdfObjects.ToInt(known) : 0;
        values["Rotate"] = Raw.From(((turn + 90 * page.Turns) % 360 + 360) % 360 + "");
        values.Remove("Parent");
        values.Remove("B"); // Part of an article that runs over several pages.
        if (untagged || page.Source > 0) values.Remove("StructParents");
        var notes = Annotations(page.Source, _pages[page.Source][page.Number]).Select(n => page.Source == 0 ? Copy(0, n) : CopyNote(page.Source, n)).Where(n => n != "null").ToList();
        values.Remove("Annots");
        var list = notes.Count > 0 ? $"/Annots[{string.Join(' ', notes)}]" : "";
        Small(_numbers[(page.Source, id.Number)], $"<<{Entries(page.Source, values)}{list}/Parent {tree} 0 R>>");
    }

    /// <summary>Copies a note from a file that is not the main one. A form field has no form there, so it becomes a stamp that looks the same.</summary>
    private string CopyNote(int source, Raw note)
    {
        var objects = _sources[source];
        if (objects.Resolve(note) is null) return "null";
        var values = objects.Dictionary(note);
        if (!Is(source, values, "Subtype", "/Widget")) return Copy(source, note);
        if (!values.TryGetValue("AP", out var looks) || !objects.Dictionary(looks).TryGetValue("N", out var look) || objects.Resolve(look) is null) return "null";
        if (!objects.Dictionary(look).ContainsKey("Length")) // One picture for each state.
        {
            if (!values.TryGetValue("AS", out var state) || !objects.Dictionary(look).TryGetValue(PdfObjects.DecodeName(state), out look)) return "null";
        }
        var flags = (values.TryGetValue("F", out var set) ? PdfObjects.ToInt(set) : 0) | Pdfium.AnnotationReadOnly | Pdfium.AnnotationLocked;
        var number = _next++;
        Small(number, $"<</Type/Annot/Subtype/Stamp/Rect {Copy(source, values["Rect"])}/F {flags}/AP<</N {Copy(source, look)}>>>>");
        return $"{number} 0 R";
    }

    private bool Is(int source, Dictionary<string, Raw> values, string key, string expected) =>
        values.TryGetValue(key, out var value) && _sources[source].Resolve(value) is { } found && Text(found) == expected;

    // ---- What refers to removed pages

    private bool IsLeft(Raw value) => PdfObjects.AsReference(value) is { } id && _left.Contains((0, id.Number));

    /// <summary>Removes fields that were only on removed pages, with their values.</summary>
    private void PruneForm(Dictionary<string, Raw> root)
    {
        var main = _sources[0];
        if (!root.TryGetValue("AcroForm", out var place) || main.Resolve(place) is null) return;
        var form = main.Dictionary(place);
        form.Remove("XFA"); // Holds the values of all fields.
        form.Remove("CO"); // The order to work out totals in.
        if (form.TryGetValue("Fields", out var fields) && main.Resolve(fields) is not null)
            form["Fields"] = Raw.From($"[{string.Join(' ', main.Array(fields).Where(f => Keep(f, 0)).Select(Text))}]");
        root["AcroForm"] = Raw.From($"<<{string.Concat(form.Select(e => $"{PdfObjects.EncodeName(e.Key)} {Text(e.Value)}"))}>>");

        bool Keep(Raw field, int depth)
        {
            if (depth > 50) throw new FormatException("Fields are nested too deeply.");
            if (PdfObjects.AsReference(field) is not { } id || IsLeft(field) || main.Resolve(field) is null) return false;
            var values = main.Dictionary(field);
            if (!values.TryGetValue("Kids", out var kids) || main.Resolve(kids) is null) return true;
            var all = main.Array(kids);
            var kept = all.Where(k => Keep(k, depth + 1)).ToList();
            if (kept.Count == 0 && all.Count > 0)
            {
                _left.Add((0, id.Number));
                return false;
            }
            values["Kids"] = Raw.From($"[{string.Join(' ', kept.Select(Text))}]");
            _changed[(0, id.Number)] = values;
            return true;
        }
    }

    /// <summary>Removes bookmarks to removed pages, as their titles tell what was there.</summary>
    private void PruneBookmarks(Dictionary<string, Raw> root)
    {
        var main = _sources[0];
        if (!root.TryGetValue("Outlines", out var place) || main.Resolve(place) is null) return;
        if (PdfObjects.AsReference(place) is not { } top) throw new FormatException("Unusual bookmarks.");
        var named = NamedPlaces(root);
        var seen = new HashSet<int>();
        if (Prune(top) == 0) root.Remove("Outlines");

        // Returns how many bookmarks below this one stay.
        int Prune(Reference parent)
        {
            var values = main.Dictionary(Raw.From(parent.ToString()));
            var kept = new List<(Reference Id, Dictionary<string, Raw> Values)>();
            var next = values.TryGetValue("First", out var first) ? PdfObjects.AsReference(first) : null;
            while (next is { } id && main.Resolve(Raw.From(id.ToString())) is not null)
            {
                if (!seen.Add(id.Number)) throw new FormatException("Bookmarks go round in circles.");
                var below = Prune(id);
                var item = _changed.TryGetValue((0, id.Number), out var pruned) ? pruned : main.Dictionary(Raw.From(id.ToString()));
                next = item.TryGetValue("Next", out var following) ? PdfObjects.AsReference(following) : null;
                var gone = PointsToRemoved(item);
                if (gone && below == 0) continue;
                if (gone) { item.Remove("Dest"); item.Remove("A"); }
                item.Remove("SE"); // The matching part of the outline for screen readers.
                kept.Add((id, item));
            }
            for (var i = 0; i < kept.Count; i++)
            {
                var (id, item) = kept[i];
                Link(item, "Prev", i > 0 ? kept[i - 1].Id : null);
                Link(item, "Next", i + 1 < kept.Count ? kept[i + 1].Id : null);
                _changed[(0, id.Number)] = item;
            }
            Link(values, "First", kept.Count > 0 ? kept[0].Id : null);
            Link(values, "Last", kept.Count > 0 ? kept[^1].Id : null);
            if (kept.Count == 0) values.Remove("Count");
            else if (values.TryGetValue("Count", out var count))
                values["Count"] = Raw.From((PdfObjects.ToInt(count) < 0 ? -kept.Count : kept.Count) + "");
            _changed[(0, parent.Number)] = values;
            return kept.Count;
        }

        static void Link(Dictionary<string, Raw> item, string name, Reference? to)
        {
            if (to is { } id) item[name] = Raw.From(id.ToString());
            else item.Remove(name);
        }

        bool PointsToRemoved(Dictionary<string, Raw> item)
        {
            Raw? target = item.TryGetValue("Dest", out var dest) ? dest : null;
            if (target is null && item.TryGetValue("A", out var action) && main.Resolve(action) is { IsDictionary: true } found && main.Dictionary(found).TryGetValue("D", out var to)) target = to;
            return target is { } value && Page(value, named) is { } page && IsLeft(page);
        }
    }

    /// <summary>The page that a destination leads to.</summary>
    private Raw? Page(Raw destination, Dictionary<string, Raw> named)
    {
        var main = _sources[0];
        if (main.Resolve(destination) is not { } found) return null;
        if (found.Span[0] is (byte)'/' or (byte)'(' || found is { IsDictionary: false } && found.Span[0] == '<')
        {
            var name = found.Span[0] == '/' ? PdfObjects.DecodeName(found) : PdfObjects.DecodeString(found);
            if (!named.TryGetValue(name, out var place) || main.Resolve(place) is not { } target) return null;
            found = target;
        }
        if (found.IsDictionary)
        {
            if (!main.Dictionary(found).TryGetValue("D", out var inside) || main.Resolve(inside) is not { } target) return null;
            found = target;
        }
        return found.IsArray && main.Array(found) is [var page, ..] ? page : null;
    }

    private Dictionary<string, Raw> NamedPlaces(Dictionary<string, Raw> root)
    {
        var main = _sources[0];
        var found = new Dictionary<string, Raw>();
        if (root.TryGetValue("Dests", out var old) && main.Resolve(old) is not null)
            foreach (var (name, place) in main.Dictionary(old)) found[name] = place;
        if (root.TryGetValue("Names", out var names) && main.Resolve(names) is not null && main.Dictionary(names).TryGetValue("Dests", out var tree))
        {
            var pending = new Stack<Raw>([tree]);
            var seen = new HashSet<Reference>();
            while (pending.TryPop(out var next))
            {
                if (PdfObjects.AsReference(next) is { } id && !seen.Add(id) || main.Resolve(next) is null) continue;
                var node = main.Dictionary(next);
                if (node.TryGetValue("Kids", out var kids)) foreach (var kid in main.Array(kids)) pending.Push(kid);
                if (node.TryGetValue("Names", out var list) && main.Array(list) is var pairs)
                    for (var i = 0; i + 1 < pairs.Count; i += 2) if (main.Resolve(pairs[i]) is { } name) found[PdfObjects.DecodeString(name)] = pairs[i + 1];
            }
        }
        return found;
    }

    // ---- Copying

    /// <summary>A value with new object numbers. What it refers to is copied too, unless that was removed.</summary>
    private string Copy(int source, Raw value)
    {
        var result = new StringBuilder();
        Copy(source, value, result, 0);
        return result.ToString();
    }

    private void Copy(int source, Raw value, StringBuilder result, int depth)
    {
        if (depth > 100) throw new FormatException("Nested too deeply.");
        if (PdfObjects.AsReference(value) is { } id)
        {
            var key = (source, id.Number);
            if (_left.Contains(key) || !_sources[source].Exists(id.Number)) { result.Append("null"); return; }
            if (!_numbers.TryGetValue(key, out var number))
            {
                _numbers[key] = number = _next++;
                _pending.Enqueue(key);
            }
            result.Append(CultureInfo.InvariantCulture, $"{number} 0 R");
        }
        else if (value.IsDictionary)
        {
            result.Append("<<");
            foreach (var (name, entry) in _sources[source].Dictionary(value))
            {
                result.Append(PdfObjects.EncodeName(name)).Append(' ');
                Copy(source, entry, result, depth + 1);
            }
            result.Append(">>");
        }
        else if (value.IsArray)
        {
            result.Append('[');
            foreach (var item in _sources[source].Array(value))
            {
                Copy(source, item, result, depth + 1);
                result.Append(' ');
            }
            result.Append(']');
        }
        else result.Append(Text(value));
    }

    private string Entries(int source, Dictionary<string, Raw> values) => string.Concat(values.Select(v => $"{PdfObjects.EncodeName(v.Key)} {Copy(source, v.Value)}"));

    private void CopyObject(int source, int number)
    {
        var place = _numbers[(source, number)];
        var (value, data) = _sources[source].LoadWithData(number);
        if (data is not { } bytes)
        {
            Small(place, _changed.TryGetValue((source, number), out var changed) ? $"<<{Entries(source, changed)}>>" : Copy(source, value));
            return;
        }
        var header = _sources[source].Dictionary(value);
        header.Remove("Length");
        _index[place] = (1, _file.Length, 0);
        Bytes($"{place} 0 obj\n<<{Entries(source, header)}/Length {bytes.Length}>>\nstream\n");
        _file.Write(bytes.Span);
        Bytes("\nendstream\nendobj\n");
    }

    // ---- Writing

    /// <summary>Objects without data go into compressed containers at the end.</summary>
    private void Small(int number, string value) => _small.Add((number, value));

    private void WriteContainers()
    {
        foreach (var part in _small.Chunk(PerContainer))
        {
            var container = _next++;
            StringBuilder places = new(), values = new();
            for (var i = 0; i < part.Length; i++)
            {
                places.Append(CultureInfo.InvariantCulture, $"{part[i].Number} {values.Length} ");
                values.Append(part[i].Value).Append('\n');
                _index[part[i].Number] = (2, container, i);
            }
            WriteStream(container, $"/Type/ObjStm/N {part.Length}/First {places.Length}", Encoding.Latin1.GetBytes(places.Append(values).ToString()));
        }
    }

    private void WriteStream(int number, string header, byte[] data)
    {
        using var packed = new MemoryStream();
        using (var deflate = new ZLibStream(packed, CompressionLevel.Optimal, true)) deflate.Write(data);
        _index[number] = (1, _file.Length, 0);
        Bytes($"{number} 0 obj\n<<{header}/Filter/FlateDecode/Length {packed.Length}>>\nstream\n");
        packed.WriteTo(_file);
        Bytes("\nendstream\nendobj\n");
    }

    private void WriteIndex(string trailer)
    {
        var number = _next++;
        var start = _file.Length;
        _index[number] = (1, start, 0);
        var entries = new byte[_next * 7];
        BinaryPrimitives.WriteUInt16BigEndian(entries.AsSpan(5), ushort.MaxValue); // Object 0 is always free.
        foreach (var (id, (kind, place, within)) in _index)
        {
            var entry = entries.AsSpan(id * 7);
            entry[0] = kind;
            BinaryPrimitives.WriteUInt32BigEndian(entry[1..], checked((uint)place));
            BinaryPrimitives.WriteUInt16BigEndian(entry[5..], checked((ushort)within));
        }
        WriteStream(number, $"/Type/XRef/W[1 4 2]/Size {_next}{trailer}", entries);
        Bytes($"startxref\n{start}\n%%EOF\n");
    }

    private void Bytes(string text) => _file.Write(Encoding.Latin1.GetBytes(text));

    private static string Text(Raw value) => Encoding.Latin1.GetString(value.Span);
}
