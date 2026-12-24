using System.Globalization;
using System.Text;

namespace Paperwright.Core;

/// <summary>What to write into a PDF for a certificate signature.</summary>
/// <param name="Field">The name of an empty signature field to use, or null for a new one.</param>
/// <param name="Look">What to show on the page, or null for nothing.</param>
/// <param name="Room">How many bytes to keep free for the signature itself.</param>
internal sealed record SignatureRequest(string Name, string Reason, DateTimeOffset Time, string? Field, int Page, Drawing? Look, int Room);

/// <summary>A PDF that is complete but for the signature itself, which goes between two places in it.</summary>
/// <param name="Gap">The place of the bracket before the signature.</param>
/// <param name="After">The place after the bracket that ends it.</param>
internal sealed record PreparedSignature(byte[] File, int Gap, int After)
{
    /// <summary>Everything but the gap. This is what the signature is about.</summary>
    public byte[] Signed => [.. File.AsSpan(0, Gap), .. File.AsSpan(After)];

    public void Insert(byte[] signature)
    {
        if (signature.Length * 2 > After - Gap - 2) throw new PdfException("The signature is larger than expected, so nothing was saved.");
        Encoding.ASCII.GetBytes(Convert.ToHexString(signature)).CopyTo(File, Gap + 1);
    }
}

/// <summary>Adding a certificate signature. Its value covers all other bytes of the file, so it is worked out at the very end.</summary>
internal sealed partial class PdfAppender
{
    /// <returns>Null if the original is built in a way this code does not handle.</returns>
    public static PreparedSignature? PrepareSignature(byte[] original, int pageCount, SignatureRequest request)
    {
        try { return new PdfAppender(original, pageCount).Prepare(request); }
        catch (Exception e) when (e is FormatException or OverflowException or IndexOutOfRangeException or ArgumentException
            or KeyNotFoundException or InvalidOperationException or InvalidDataException) { return null; }
    }

    private PreparedSignature Prepare(SignatureRequest request)
    {
        Text("\n");
        var value = Create();
        Begin(value);
        var reason = request.Reason.Length > 0 ? $"/Reason{EncodeString(request.Reason)}" : "";
        Text($"<</Type/Sig/Filter/Adobe.PPKLite/SubFilter/ETSI.CAdES.detached/M({Date(request.Time)})/Name{EncodeString(request.Name)}{reason}/ByteRange");
        const int rangeLength = 48;
        var rangeAt = _original.Length + (int)_added.Length;
        Text(new string(' ', rangeLength) + "/Contents");
        var gap = _original.Length + (int)_added.Length;
        Text($"<{new string('0', request.Room * 2)}>");
        var after = _original.Length + (int)_added.Length;
        Text(">>\nendobj\n");

        var look = request.Look is { } drawing ? SignatureLook(drawing) : (Reference?)null;
        if (request.Field is { } name) UseField(name, value, look);
        else AddField(request, value, look);

        var file = Finish();
        var range = $"[0 {gap} {after} {file.Length - after}]";
        Encoding.ASCII.GetBytes(range).CopyTo(file, rangeAt);
        return new PreparedSignature(file, gap, after);
    }

    private Reference SignatureLook(Drawing item)
    {
        var resources = "";
        var drawing = Draw(item, (kind, resource) => { resources = $"/{kind}<</Paperwright1 {resource}>>"; return "/Paperwright1"; });
        return Stream($"/Type/XObject/Subtype/Form/BBox{BoxOf(item)}/Resources<<{resources}>>", Encoding.ASCII.GetBytes(drawing));
    }

    private static string BoxOf(Drawing item) => $"[{Number(item.Bounds.Left)} {Number(item.Bounds.Bottom)} {Number(item.Bounds.Right)} {Number(item.Bounds.Top)}]";

    private void UseField(string name, Reference value, Reference? look)
    {
        var field = SignatureFields.Read(_objects, _pages).Single(f => f.Name == name && f.Value is null);
        Edit(field.Id)["V"] = Raw.From(value.ToString());
        if (look is not null && field.Widget is { } widget) Edit(widget)["AP"] = Raw.From($"<</N {look}>>");
        EditOrCreateForm()["SigFlags"] = Raw.From("3");
    }

    private void AddField(SignatureRequest request, Reference value, Reference? look)
    {
        var form = EditOrCreateForm();
        var fields = form.TryGetValue("Fields", out var listed) && _objects.Resolve(listed) is not null ? _objects.Array(listed) : [];
        var names = fields.Select(f => Entries(f)).Where(f => f.ContainsKey("T")).Select(f => _objects.Resolve(f["T"]) is { } title ? PdfObjects.DecodeString(title) : "").ToHashSet();
        var number = 1;
        while (names.Contains("Signature" + number)) number++;

        var page = _pages[request.Page];
        var field = Create();
        const int flags = Pdfium.AnnotationPrint | Pdfium.AnnotationLocked;
        var place = look is null ? "/Rect[0 0 0 0]" : $"/Rect{BoxOf(request.Look!.Value)}/AP<</N {look}>>";
        Object(field, $"<</Type/Annot/Subtype/Widget/FT/Sig/T(Signature{number})/V {value}/F {flags}/P {page.Id}{place}>>");
        _edited[page.Id.Number] = (page.Id, page.Values);
        page.Values["Annots"] = Raw.From($"[{string.Join(' ', [.. Annotations(page), field.ToString()])}]");
        form["Fields"] = Raw.From($"[{string.Join(' ', [.. fields.Select(Source), field.ToString()])}]");
        // There are signatures, and changes may only be added at the end.
        form["SigFlags"] = Raw.From("3");
    }

    private Dictionary<string, Raw> EditOrCreateForm()
    {
        if (_form is not null) return _form;
        var root = _objects.Dictionary(_objects.Trailer["Root"]);
        if (root.TryGetValue("AcroForm", out var form) && _objects.Resolve(form) is not null) return EditForm();
        var rootId = PdfObjects.AsReference(_objects.Trailer["Root"]) ?? throw new FormatException("Unusual root.");
        _form = [];
        _finish += () => Edit(rootId)["AcroForm"] = Raw.From(Dictionary(_form));
        return _form;
    }
}
