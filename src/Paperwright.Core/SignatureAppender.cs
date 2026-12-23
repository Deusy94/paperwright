using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Paperwright.Core;

/// <summary>An image to draw on a page, in PDF space. The matrix maps the unit square to where the image goes.</summary>
internal readonly record struct Drawing(StampImage Image, double A, double B, double C, double D, double E, double F, Pdfium.Rect Bounds);

/// <summary>Adds images to a PDF by writing only what is new after the original bytes. Each image is stored once, however often it is used.</summary>
internal static class SignatureAppender
{
    /// <param name="pageCount">How many pages PDFium sees, as a check that both read the file the same way.</param>
    /// <param name="drawings">What to add, by page.</param>
    /// <param name="asStamps">Pages where the images become locked stamps, which lie above form fields, instead of page content.</param>
    /// <returns>The new file, or null if the original is built in a way this code does not handle.</returns>
    public static byte[]? Append(byte[] original, int pageCount, IReadOnlyDictionary<int, List<Drawing>> drawings, IReadOnlySet<int> asStamps)
    {
        try
        {
            var objects = new PdfObjects(original);
            var pages = objects.ReadPages();
            return pages.Count == pageCount ? new Writer(original, objects).Write(pages, drawings, asStamps) : null;
        }
        catch (Exception e) when (e is FormatException or OverflowException or IndexOutOfRangeException or ArgumentException
            or KeyNotFoundException or InvalidOperationException or InvalidDataException) { return null; }
    }

    private sealed class Writer(byte[] original, PdfObjects objects)
    {
        private readonly MemoryStream _added = new();
        private readonly SortedDictionary<int, (long Offset, int Generation)> _index = [];
        private readonly Dictionary<string, Reference> _images = [];
        private readonly List<string> _newFields = [];
        private int _next = objects.NextNumber;

        public byte[] Write(List<PdfObjects.Page> pages, IReadOnlyDictionary<int, List<Drawing>> drawings, IReadOnlySet<int> asStamps)
        {
            Text("\n");
            Reference? save = null;
            foreach (var (number, items) in drawings.OrderBy(d => d.Key))
            {
                var page = pages[number];
                var values = page.Values;
                if (asStamps.Contains(number)) AddStamps(page, items);
                else
                {
                    save ??= Stream("", "q\n"u8.ToArray());
                    AddToContent(page, items, save.Value);
                }
                Object(page.Id, Dictionary(values));
            }
            if (_newFields.Count > 0) AddFields();
            WriteIndex();
            var result = new byte[checked(original.Length + (int)_added.Length)];
            original.CopyTo(result, 0);
            _added.GetBuffer().AsSpan(0, (int)_added.Length).CopyTo(result.AsSpan(original.Length));
            return result;
        }

        private void AddToContent(PdfObjects.Page page, List<Drawing> items, Reference save)
        {
            // The page's resources may be shared with other pages, so this page gets its own list, with everything it had.
            var resources = Entries(page.Values.TryGetValue("Resources", out var own) ? own : page.InheritedResources);
            var pictures = Entries(resources.TryGetValue("XObject", out var listed) ? listed : null);

            var content = new StringBuilder("\nQ\n"); // Undo whatever the page left switched on.
            foreach (var item in items)
            {
                var image = Image(item.Image);
                var name = pictures.FirstOrDefault(p => PdfObjects.AsReference(p.Value) == image).Key;
                if (name is null)
                {
                    for (var i = 1; pictures.ContainsKey(name = "Signature" + i); i++) { }
                    pictures[name] = Raw.From(image.ToString());
                }
                content.Append($"q {Matrix(item)} cm {PdfObjects.EncodeName(name)} Do Q\n");
            }
            resources["XObject"] = Raw.From(Dictionary(pictures));
            page.Values["Resources"] = Raw.From(Dictionary(resources));

            var parts = new List<string> { save.ToString() };
            if (page.Values.TryGetValue("Contents", out var contents) && objects.Resolve(contents) is { } resolved)
            {
                if (resolved.IsArray) parts.AddRange(objects.Array(resolved).Select(Source));
                else parts.Add(Source(contents));
            }
            parts.Add(Stream("", Encoding.ASCII.GetBytes(content.ToString())).ToString());
            page.Values["Contents"] = Raw.From($"[{string.Join(' ', parts)}]");
        }

        private Dictionary<string, Raw> Entries(Raw? dictionary) =>
            dictionary is { } value && objects.Resolve(value) is not null ? objects.Dictionary(value) : [];

        /// <summary>
        /// Puts images above everything on the page. Some readers, such as Chrome, draw form fields after all else, so in a form
        /// the image becomes the last field: a locked button that shows a picture. Elsewhere it is an ordinary stamp.
        /// </summary>
        private void AddStamps(PdfObjects.Page page, List<Drawing> items)
        {
            var annotations = page.Values.TryGetValue("Annots", out var existing) && objects.Resolve(existing) is not null
                ? objects.Array(existing).Select(Source).ToList() : [];
            // Some forms ask readers to redraw every field, and not all of them keep the picture then.
            var inForm = Form() is { } form && !(form.TryGetValue("NeedAppearances", out var redraw) && objects.Resolve(redraw) is { } answer && answer.Span.SequenceEqual("true"u8));
            foreach (var item in items)
            {
                var box = $"[{Number(item.Bounds.Left)} {Number(item.Bounds.Bottom)} {Number(item.Bounds.Right)} {Number(item.Bounds.Top)}]";
                var look = Stream($"/Type/XObject/Subtype/Form/BBox{box}/Resources<</XObject<</Signature1 {Image(item.Image)}>>>>",
                    Encoding.ASCII.GetBytes($"q {Matrix(item)} cm /Signature1 Do Q\n"));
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

        private Dictionary<string, Raw>? Form()
        {
            var root = objects.Dictionary(objects.Trailer["Root"]);
            var form = Entries(root.TryGetValue("AcroForm", out var value) ? value : null);
            return form.TryGetValue("Fields", out var fields) && objects.Resolve(fields) is not null && objects.Array(fields).Count > 0 ? form : null;
        }

        private void AddFields()
        {
            var rootId = PdfObjects.AsReference(objects.Trailer["Root"]) ?? throw new FormatException("Unusual root.");
            var root = objects.Dictionary(objects.Trailer["Root"]);
            var form = Form()!;
            form["Fields"] = Raw.From($"[{string.Join(' ', objects.Array(form["Fields"]).Select(Source).Concat(_newFields))}]");
            if (PdfObjects.AsReference(root["AcroForm"]) is { } formId) Object(formId, Dictionary(form));
            else
            {
                root["AcroForm"] = Raw.From(Dictionary(form));
                Object(rootId, Dictionary(root));
            }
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
            _index[id.Number] = (original.Length + _added.Length, id.Generation);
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
            var trailer = objects.Trailer.Where(e => e.Key is "Root" or "Info" or "ID").ToDictionary();
            trailer["Prev"] = Raw.From(objects.IndexStart.ToString(CultureInfo.InvariantCulture));
            if (!trailer.ContainsKey("Root")) throw new FormatException("No root.");
            long start;
            if (objects.IndexIsStream)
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
                start = original.Length + _added.Length;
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
}
