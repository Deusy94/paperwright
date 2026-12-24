using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Paperwright.Core;

/// <summary>Something to draw on a page, in PDF space. The matrix maps the unit square to where it goes.</summary>
internal readonly record struct Drawing(Stamp Content, double A, double B, double C, double D, double E, double F, Pdfium.Rect Bounds)
{
    /// <summary>How many objects it becomes in the page content. Each line of text is one, unless it is blank.</summary>
    public int ObjectCount => Content is StampText text ? text.Lines.Count(l => !string.IsNullOrWhiteSpace(l)) : 1;

    /// <summary>Where a point of the content goes. (0, 0) is its top left corner and (1, 1) its bottom right.</summary>
    public (double X, double Y) At(double across, double down) => (A * across + C * (1 - down) + E, B * across + D * (1 - down) + F);
}

/// <summary>What to add to a PDF.</summary>
/// <param name="Drawings">By page.</param>
/// <param name="AsStamps">Pages where drawings become locked stamps, which lie above form fields, instead of page content.</param>
/// <param name="Fields">New values of form fields, by name.</param>
internal sealed record Additions(IReadOnlyDictionary<int, List<Drawing>> Drawings, IReadOnlySet<int> AsStamps, IReadOnlyDictionary<string, FieldValue> Fields)
{
    /// <summary>Highlights and notes, by page.</summary>
    public IReadOnlyDictionary<int, List<Drawing>> Remarks { get; init; } = new Dictionary<int, List<Drawing>>();
    /// <summary>Annotations to take out. Not together with other changes, as it changes the numbers of the rest.</summary>
    public IReadOnlyCollection<RemovedRemark> Removed { get; init; } = [];
    /// <summary>Annotations that are not shown any more but stay in the file.</summary>
    public IReadOnlyCollection<RemovedRemark> Hidden { get; init; } = [];
}

/// <summary>Changes a PDF by writing only what is new after the original bytes. Each image is stored once, however often it is used.</summary>
internal sealed partial class PdfAppender
{
    private readonly byte[] _original;
    private readonly PdfObjects _objects;
    private readonly List<PdfObjects.Page> _pages;
    private readonly MemoryStream _added = new();
    private readonly SortedDictionary<int, (long Offset, int Generation)> _index = [];
    /// <summary>Objects of the original that get a new version.</summary>
    private readonly SortedDictionary<int, (Reference Id, Dictionary<string, Raw> Values)> _edited = [];
    private readonly Dictionary<string, Reference> _images = [];
    private readonly List<string> _newFields = [];
    /// <summary>The letters written so far, with the character each one stands for.</summary>
    private readonly SortedDictionary<ushort, int> _glyphs = [];
    private Reference? _font;
    private Dictionary<string, Raw>? _form;
    /// <summary>What is left to do before the changed objects are written.</summary>
    private Action? _finish;
    private int _next;

    private PdfAppender(byte[] original, int pageCount)
    {
        _original = original;
        _objects = new PdfObjects(original);
        _pages = _objects.ReadPages();
        if (_pages.Count != pageCount) throw new FormatException("PDFium reads this file differently.");
        _next = _objects.NextNumber;
    }

    /// <param name="pageCount">How many pages PDFium sees, as a check that both read the file the same way.</param>
    /// <returns>The new file, or null if the original is built in a way this code does not handle.</returns>
    public static byte[]? Append(byte[] original, int pageCount, Additions additions)
    {
        try { return new PdfAppender(original, pageCount).Write(additions); }
        catch (Exception e) when (e is FormatException or OverflowException or IndexOutOfRangeException or ArgumentException
            or KeyNotFoundException or InvalidOperationException or InvalidDataException) { return null; }
    }

    private byte[] Write(Additions additions)
    {
        Text("\n");
        Remove(additions.Removed);
        if (additions.Fields.Count > 0) Fill(additions.Fields);
        Hide(additions.Hidden);
        Reference? save = null;
        foreach (var (number, items) in additions.Drawings.OrderBy(d => d.Key))
        {
            var page = _pages[number];
            _edited[page.Id.Number] = (page.Id, page.Values);
            if (additions.AsStamps.Contains(number)) AddStamps(page, items);
            else
            {
                save ??= Stream("", "q\n"u8.ToArray());
                AddToContent(page, items, save.Value);
            }
        }
        foreach (var (number, items) in additions.Remarks.OrderBy(d => d.Key))
        {
            var page = _pages[number];
            _edited[page.Id.Number] = (page.Id, page.Values);
            AddRemarks(page, items);
        }
        if (_newFields.Count > 0) AddFields();
        return Finish();
    }

    private byte[] Finish()
    {
        _finish?.Invoke();
        if (_font is { } font) WriteFont(font);
        foreach (var (id, values) in _edited.Values) Object(id, Dictionary(values));
        WriteIndex();
        var result = new byte[checked(_original.Length + (int)_added.Length)];
        _original.CopyTo(result, 0);
        _added.GetBuffer().AsSpan(0, (int)_added.Length).CopyTo(result.AsSpan(_original.Length));
        return result;
    }

    /// <summary>The values of an object of the original, to be changed. They are written at the end.</summary>
    private Dictionary<string, Raw> Edit(Reference id)
    {
        if (!_edited.TryGetValue(id.Number, out var found))
            _edited[id.Number] = found = (_objects.AsStored(id), _objects.Dictionary(Raw.From(id.ToString())));
        return found.Values;
    }

    private void AddToContent(PdfObjects.Page page, List<Drawing> items, Reference save)
    {
        // The page's resources may be shared with other pages, so this page gets its own list, with everything it had.
        var resources = Entries(page.Values.TryGetValue("Resources", out var own) || page.Inherited.TryGetValue("Resources", out own) ? own : null);
        // Shared by all items. Each kind of resource has its own list of names.
        var names = new Dictionary<string, Dictionary<string, Raw>>();

        var content = new StringBuilder("\nQ\n"); // Undo whatever the page left switched on.
        foreach (var item in items) content.Append(Draw(item, Name));
        foreach (var (kind, entries) in names) resources[kind] = Raw.From(Dictionary(entries));
        page.Values["Resources"] = Raw.From(Dictionary(resources));

        var parts = new List<string> { save.ToString() };
        if (page.Values.TryGetValue("Contents", out var contents) && _objects.Resolve(contents) is { } resolved)
        {
            if (resolved.IsArray) parts.AddRange(_objects.Array(resolved).Select(Source));
            else parts.Add(Source(contents));
        }
        parts.Add(Stream("", Encoding.ASCII.GetBytes(content.ToString())).ToString());
        page.Values["Contents"] = Raw.From($"[{string.Join(' ', parts)}]");

        string Name(string kind, Reference resource)
        {
            if (!names.TryGetValue(kind, out var entries)) names[kind] = entries = Entries(resources.TryGetValue(kind, out var listed) ? listed : null);
            var name = entries.FirstOrDefault(e => PdfObjects.AsReference(e.Value) == resource).Key;
            if (name is null)
            {
                for (var i = 1; entries.ContainsKey(name = "Paperwright" + i); i++) { }
                entries[name] = Raw.From(resource.ToString());
            }
            return PdfObjects.EncodeName(name);
        }
    }

    /// <summary>The PDF instructions that draw something.</summary>
    /// <param name="name">Gives the name for a resource of some kind, such as an image.</param>
    private string Draw(Drawing item, Func<string, Reference, string> name)
    {
        if (item.Content is StampImage image) return $"q {Matrix(item)} cm {name("XObject", Image(image))} Do Q\n";

        var outlined = (Outlined)item.Content;
        var colour = $"{Components(outlined.Colour)} rg";
        if (outlined is StampMark mark)
        {
            var path = mark.Corners.Select((c, i) => $"{Point(item, c.X, c.Y)} {(i == 0 ? "m" : "l")}");
            return $"q {colour} {string.Join(' ', path)} h f Q\n";
        }

        var text = (StampText)outlined;
        var height = Math.Sqrt(item.C * item.C + item.D * item.D);
        var size = text.SizeAt(height);
        double upX = item.C / height, upY = item.D / height;
        var width = Math.Sqrt(item.A * item.A + item.B * item.B);
        double acrossX = item.A / width, acrossY = item.B / width;
        var lines = new StringBuilder($"q {colour} BT {name("Font", Font())} {Number(size)} Tf\n");
        for (var i = 0; i < text.Lines.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(text.Lines[i])) continue;
            var up = height - (i * TextFont.LineHeight + TextFont.Baseline) * size;
            lines.Append($"{Number(acrossX)} {Number(acrossY)} {Number(upX)} {Number(upY)} {Number(item.E + upX * up)} {Number(item.F + upY * up)} Tm {Letters(text.Lines[i])} Tj\n");
        }
        return lines.Append("ET Q\n").ToString();
    }

    private Dictionary<string, Raw> Entries(Raw? dictionary) =>
        dictionary is { } value && _objects.Resolve(value) is not null ? _objects.Dictionary(value) : [];

    /// <summary>
    /// Puts images above everything on the page. Some readers, such as Chrome, draw form fields after all else, so in a form
    /// the image becomes the last field: a locked button that shows a picture. Elsewhere it is an ordinary stamp.
    /// </summary>
    private void AddStamps(PdfObjects.Page page, List<Drawing> items)
    {
        var annotations = Annotations(page);
        // Some forms ask readers to redraw every field, and not all of them keep the picture then.
        var inForm = Form() is { } form && !(form.TryGetValue("NeedAppearances", out var redraw) && _objects.Resolve(redraw) is { } answer && answer.Span.SequenceEqual("true"u8));
        foreach (var item in items)
        {
            var box = $"[{Number(item.Bounds.Left)} {Number(item.Bounds.Bottom)} {Number(item.Bounds.Right)} {Number(item.Bounds.Top)}]";
            var resources = "";
            var drawing = Draw(item, (kind, resource) => { resources = $"/{kind}<</Paperwright1 {resource}>>"; return "/Paperwright1"; });
            var look = Stream($"/Type/XObject/Subtype/Form/BBox{box}/Resources<<{resources}>>", Encoding.ASCII.GetBytes(drawing));
            var flags = Pdfium.AnnotationPrint | Pdfium.AnnotationReadOnly | Pdfium.AnnotationLocked;
            var name = $"(Paperwright-{Guid.NewGuid():N})";
            const int readOnlyPushButton = 1 | 1 << 16;
            // The icon in MK is for readers that make their own pictures of the fields.
            var kind = inForm
                ? $"/Subtype/Widget/FT/Btn/Ff {readOnlyPushButton}/T{name}/H/N/MK<</TP 1/I {look}/IF<</SW/A/S/P/FB true>>>>"
                : $"/Subtype/Stamp/NM{name}";
            var stamp = Create();
            Object(stamp, $"<</Type/Annot{kind}/Rect{box}/F {flags}/P {page.Id}/AP<</N {look}>>>>");
            annotations.Add(stamp.ToString());
            if (inForm) _newFields.Add(stamp.ToString());
        }
        page.Values["Annots"] = Raw.From($"[{string.Join(' ', annotations)}]");
    }

    /// <summary>The document's form, as it was or as it has been changed. Null when there is none.</summary>
    private Dictionary<string, Raw>? Form()
    {
        if (_form is not null) return _form;
        var root = _objects.Dictionary(_objects.Trailer["Root"]);
        var form = Entries(root.TryGetValue("AcroForm", out var value) ? value : null);
        return form.TryGetValue("Fields", out var fields) && _objects.Resolve(fields) is not null && _objects.Array(fields).Count > 0 ? form : null;
    }

    /// <summary>The document's form, to be changed.</summary>
    private Dictionary<string, Raw> EditForm()
    {
        if (_form is not null) return _form;
        var rootId = PdfObjects.AsReference(_objects.Trailer["Root"]) ?? throw new FormatException("Unusual root.");
        var place = _objects.Dictionary(_objects.Trailer["Root"])["AcroForm"];
        if (PdfObjects.AsReference(place) is { } formId) return _form = Edit(formId);
        _form = _objects.Dictionary(place);
        _finish += () => Edit(rootId)["AcroForm"] = Raw.From(Dictionary(_form));
        return _form;
    }

    private void AddFields()
    {
        var form = EditForm();
        form["Fields"] = Raw.From($"[{string.Join(' ', _objects.Array(form["Fields"]).Select(Source).Concat(_newFields))}]");
    }

    private Reference Image(StampImage image)
    {
        if (_images.TryGetValue(image.Id, out var found)) return found;
        var (pixels, width, height) = image.DecodeBgra();
        var colour = new byte[width * height * 3];
        var alpha = new byte[width * height];
        for (var i = 0; i < alpha.Length; i++)
        {
            alpha[i] = pixels[i * 4 + 3];
            if (alpha[i] == 0) continue; // Its colour cannot be seen, and plain zeros take no room.
            colour[i * 3] = pixels[i * 4 + 2];
            colour[i * 3 + 1] = pixels[i * 4 + 1];
            colour[i * 3 + 2] = pixels[i * 4];
        }
        var common = $"/Type/XObject/Subtype/Image/Width {width}/Height {height}/BitsPerComponent 8";
        var mask = alpha.All(a => a == 255) ? "" : $"/SMask {Stream(common + "/ColorSpace/DeviceGray", alpha)}";
        return _images[image.Id] = Stream(common + "/ColorSpace/DeviceRGB" + mask, colour);
    }

    // ---- Text

    private Reference Font() => _font ??= Create();

    /// <summary>A line of text as numbers of letters in the font.</summary>
    private string Letters(string line)
    {
        var result = new StringBuilder("<");
        foreach (var rune in line.EnumerateRunes())
        {
            var glyph = TextFont.Glyph(rune.Value);
            _glyphs.TryAdd(glyph, rune.Value);
            result.Append(glyph.ToString("X4"));
        }
        return result.Append('>').ToString();
    }

    /// <summary>Stores the letters that were used, and which characters they are, so that readers can search and copy the text.</summary>
    private void WriteFont(Reference font)
    {
        // The name starts with six letters that differ between selections of the same font.
        var hash = _glyphs.Keys.Aggregate(17u, (sum, glyph) => unchecked(sum * 31 + glyph));
        var name = string.Concat(Enumerable.Range(0, 6).Select(i => (char)('A' + (hash >> (i * 5)) % 26))) + "+LiberationSans";
        static int Thousandths(double ems) => (int)Math.Round(ems * 1000);

        var data = TextFont.Subset(_glyphs.Keys);
        var file = Stream($"/Length1 {data.Length}", data);
        var (left, bottom, right, top) = TextFont.Box;
        var descriptor = Create();
        Object(descriptor, $"<</Type/FontDescriptor/FontName/{name}/Flags 32/FontBBox[{left} {bottom} {right} {top}]/ItalicAngle 0/Ascent {Thousandths(TextFont.Ascent)}/Descent {-Thousandths(TextFont.Descent)}/CapHeight 688/StemV 80/FontFile2 {file}>>");
        var widths = string.Concat(_glyphs.Keys.Select(g => $"{g}[{Thousandths(TextFont.Width(g))}]"));
        var letters = Create();
        Object(letters, $"<</Type/Font/Subtype/CIDFontType2/BaseFont/{name}/CIDSystemInfo<</Registry(Adobe)/Ordering(Identity)/Supplement 0>>/FontDescriptor {descriptor}/CIDToGIDMap/Identity/DW 556/W[{widths}]>>");

        var map = new StringBuilder("/CIDInit /ProcSet findresource begin\n12 dict begin\nbegincmap\n/CIDSystemInfo <</Registry (Adobe) /Ordering (UCS) /Supplement 0>> def\n"
            + "/CMapName /Adobe-Identity-UCS def\n/CMapType 2 def\n1 begincodespacerange\n<0000> <FFFF>\nendcodespacerange\n");
        foreach (var part in _glyphs.Chunk(100)) // The format allows no more in one go.
        {
            map.Append($"{part.Length} beginbfchar\n");
            foreach (var (glyph, character) in part) map.Append($"<{glyph:X4}> <{Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(char.ConvertFromUtf32(character)))}>\n");
            map.Append("endbfchar\n");
        }
        map.Append("endcmap\nCMapName currentdict /CMap defineresource pop\nend\nend\n");
        var characters = Stream("", Encoding.ASCII.GetBytes(map.ToString()));
        Object(font, $"<</Type/Font/Subtype/Type0/BaseFont/{name}/Encoding/Identity-H/DescendantFonts[{letters}]/ToUnicode {characters}>>");
    }

    // ---- Writing

    private Reference Create() => new(_next++, 0);

    private void Object(Reference id, string value)
    {
        Begin(id);
        Text(value);
        Text("\nendobj\n");
    }

    private void Begin(Reference id)
    {
        _index[id.Number] = (_original.Length + _added.Length, id.Generation);
        Text($"{id.Number} {id.Generation} obj\n");
    }

    private Reference Stream(string header, byte[] data)
    {
        using var packed = new MemoryStream();
        using (var deflate = new ZLibStream(packed, CompressionLevel.Optimal, true)) deflate.Write(data);
        var id = Create();
        Begin(id);
        Text($"<<{header}/Filter/FlateDecode/Length {packed.Length}>>\nstream\n");
        packed.WriteTo(_added);
        Text("\nendstream\nendobj\n");
        return id;
    }

    /// <summary>The new index is of the same kind as the original's, because older readers expect that.</summary>
    private void WriteIndex()
    {
        var trailer = _objects.Trailer.Where(e => e.Key is "Root" or "Info" or "ID").ToDictionary();
        trailer["Prev"] = Raw.From(_objects.IndexStart.ToString(CultureInfo.InvariantCulture));
        if (!trailer.ContainsKey("Root")) throw new FormatException("No root.");
        long start;
        if (_objects.IndexIsStream)
        {
            var id = Create();
            Begin(id);
            start = _index[id.Number].Offset;
            var entries = new byte[_index.Count * 7];
            var at = 0;
            foreach (var (offset, generation) in _index.Values)
            {
                entries[at] = 1;
                BinaryPrimitives.WriteUInt32BigEndian(entries.AsSpan(at + 1), checked((uint)offset));
                BinaryPrimitives.WriteUInt16BigEndian(entries.AsSpan(at + 5), checked((ushort)generation));
                at += 7;
            }
            trailer["Type"] = Raw.From("/XRef");
            trailer["W"] = Raw.From("[1 4 2]");
            trailer["Index"] = Raw.From($"[{string.Join(' ', Runs().Select(r => $"{r[0]} {r.Count}"))}]");
            trailer["Size"] = Raw.From(_next.ToString(CultureInfo.InvariantCulture));
            trailer["Length"] = Raw.From(entries.Length.ToString(CultureInfo.InvariantCulture));
            Text(Dictionary(trailer) + "\nstream\n");
            _added.Write(entries);
            Text("\nendstream\nendobj\n");
        }
        else
        {
            start = _original.Length + _added.Length;
            trailer["Size"] = Raw.From(_next.ToString(CultureInfo.InvariantCulture));
            Text("xref\n");
            foreach (var run in Runs())
            {
                Text($"{run[0]} {run.Count}\n");
                foreach (var number in run) Text($"{_index[number].Offset:D10} {_index[number].Generation:D5} n \n"); // Exactly 20 bytes each.
            }
            Text($"trailer\n{Dictionary(trailer)}\n");
        }
        Text($"startxref\n{start}\n%%EOF\n");
    }

    /// <summary>The changed object numbers, grouped into runs without gaps.</summary>
    private List<List<int>> Runs()
    {
        var runs = new List<List<int>>();
        foreach (var number in _index.Keys)
            if (runs.Count > 0 && runs[^1][^1] == number - 1) runs[^1].Add(number);
            else runs.Add([number]);
        return runs;
    }

    private void Text(string text) => _added.Write(Encoding.Latin1.GetBytes(text));

    private static string Source(Raw value) => Encoding.Latin1.GetString(value.Span);

    private static string Dictionary(Dictionary<string, Raw> values) =>
        $"<<{string.Concat(values.Select(v => $"{PdfObjects.EncodeName(v.Key)} {Source(v.Value)}"))}>>";

    private static string Matrix(Drawing d) =>
        $"{Number(d.A)} {Number(d.B)} {Number(d.C)} {Number(d.D)} {Number(d.E)} {Number(d.F)}";

    private static string Number(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);
}