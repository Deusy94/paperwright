using System.Globalization;

namespace Paperwright.Core;

/// <summary>A form field for a certificate signature.</summary>
/// <param name="Value">The signature, or null when it is empty.</param>
/// <param name="Widget">What shows it on a page, if anything does.</param>
/// <param name="Page">The page it is on, or -1.</param>
/// <param name="HasRules">Whether it says how it has to be signed.</param>
internal sealed record SignatureField(string Name, Reference Id, Raw? Value, Reference? Widget, int Page, bool HasRules);

/// <summary>A signature as it is stored in a PDF, not checked yet.</summary>
/// <param name="Range">Which parts of the file it is about: pairs of a start and a length.</param>
/// <param name="Permission">What the signer allows to change later: 1 is nothing, 2 filling in and signing, 3 comments too. 0 when nothing is said.</param>
/// <param name="FillsGap">Whether the part that is left out is exactly the signature itself.</param>
internal sealed record StoredSignature(string Kind, byte[] Contents, int[] Range, bool FillsGap, string Reason, DateTimeOffset? Time, int Permission, int Page);

internal static class SignatureFields
{
    public static List<SignatureField> Read(PdfObjects objects, List<PdfObjects.Page> pages)
    {
        var root = objects.Dictionary(objects.Trailer["Root"]);
        var found = new List<SignatureField>();
        if (!root.TryGetValue("AcroForm", out var form) || objects.Resolve(form) is null) return found;
        if (!objects.Dictionary(form).TryGetValue("Fields", out var fields) || objects.Resolve(fields) is null) return found;

        var visited = new HashSet<int>();
        var pending = new Stack<(Raw Node, string Name, bool IsSignature)>(objects.Array(fields).Select(f => (f, "", false)).Reverse());
        Dictionary<int, int>? places = null;
        while (pending.TryPop(out var next))
        {
            if (PdfObjects.AsReference(next.Node) is not { } id || !visited.Add(id.Number) || objects.Resolve(next.Node) is not { IsDictionary: true }) continue;
            var values = objects.Dictionary(next.Node);
            var isSignature = values.TryGetValue("FT", out var type) ? objects.Resolve(type) is { } kind && kind.Span.SequenceEqual("/Sig"u8) : next.IsSignature;
            var name = next.Name;
            if (values.TryGetValue("T", out var part) && objects.Resolve(part) is { } title) name = name.Length == 0 ? PdfObjects.DecodeString(title) : name + "." + PdfObjects.DecodeString(title);
            var kids = values.TryGetValue("Kids", out var listed) && objects.Resolve(listed) is not null ? objects.Array(listed) : [];
            var isWidget = kids.Count == 0;
            if (!isWidget && !(isSignature && kids.All(k => objects.Resolve(k) is not null && !objects.Dictionary(k).ContainsKey("T"))))
            {
                foreach (var kid in Enumerable.Reverse(kids)) pending.Push((kid, name, isSignature));
                continue;
            }
            if (!isSignature) continue;
            var widget = isWidget ? id : PdfObjects.AsReference(kids[0]);
            places ??= Places(objects, pages);
            found.Add(new SignatureField(name, id, values.TryGetValue("V", out var value) ? objects.Resolve(value) : null, widget,
                widget is { } shown && places.TryGetValue(shown.Number, out var page) ? page : -1, values.ContainsKey("Lock") || values.ContainsKey("SV")));
        }
        return found;
    }

    /// <summary>On which page each annotation is.</summary>
    private static Dictionary<int, int> Places(PdfObjects objects, List<PdfObjects.Page> pages)
    {
        var places = new Dictionary<int, int>();
        for (var i = 0; i < pages.Count; i++)
            if (pages[i].Values.TryGetValue("Annots", out var list) && objects.Resolve(list) is not null)
                foreach (var item in objects.Array(list))
                    if (PdfObjects.AsReference(item) is { } id) places.TryAdd(id.Number, i);
        return places;
    }

    public static StoredSignature? ReadValue(PdfObjects objects, byte[] file, SignatureField field)
    {
        if (field.Value is not { IsDictionary: true } value) return null;
        var values = objects.Dictionary(value);
        if (!values.TryGetValue("Contents", out var contents) || objects.Resolve(contents) is not { } stored) return null;
        int[] range = values.TryGetValue("ByteRange", out var parts) ? [.. objects.Array(parts).Select(PdfObjects.ToInt)] : [];
        var fills = range.Length == 4 && ReferenceEquals(stored.Source, file) && stored.Start == range[1] && stored.End == range[2];
        return new StoredSignature(Name("SubFilter"), PdfObjects.DecodeBytes(stored), range, fills, String("Reason"), ReadTime(String("M")), Permission(), field.Page);

        string Name(string key) => values.TryGetValue(key, out var name) && objects.Resolve(name) is { } known ? PdfObjects.DecodeName(known) : "";
        string String(string key) => values.TryGetValue(key, out var text) && objects.Resolve(text) is { } known ? PdfObjects.DecodeString(known) : "";
        int Permission()
        {
            if (!values.TryGetValue("Reference", out var references) || objects.Resolve(references) is null) return 0;
            foreach (var reference in objects.Array(references).Select(objects.Dictionary))
            {
                if (!reference.TryGetValue("TransformMethod", out var method) || objects.Resolve(method) is not { } known || !known.Span.SequenceEqual("/DocMDP"u8)) continue;
                return reference.TryGetValue("TransformParams", out var settings) && objects.Resolve(settings) is not null
                    && objects.Dictionary(settings).TryGetValue("P", out var allowed) && objects.Resolve(allowed) is { } number ? PdfObjects.ToInt(number) : 2;
            }
            return 0;
        }
    }

    /// <summary>Reads a time such as D:20261224105512+01'00'.</summary>
    public static DateTimeOffset? ReadTime(string text)
    {
        if (text.StartsWith("D:", StringComparison.Ordinal)) text = text[2..];
        var digits = new string([.. text.TakeWhile(char.IsAsciiDigit)]);
        if (digits.Length < 4) return null;
        const string rest = "00000101000000";
        if (digits.Length < rest.Length) digits += rest[digits.Length..];
        if (!DateTime.TryParseExact(digits[..14], "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) return null;
        var zone = text[new string([.. text.TakeWhile(char.IsAsciiDigit)]).Length..];
        var offset = TimeSpan.Zero;
        if (zone is ['+' or '-', ..])
        {
            var numbers = string.Concat(zone.Where(char.IsAsciiDigit)).PadRight(4, '0');
            offset = new TimeSpan(int.Parse(numbers[..2]), int.Parse(numbers[2..4]), 0) * (zone[0] == '-' ? -1 : 1);
        }
        try { return new DateTimeOffset(time, offset); }
        catch (ArgumentException) { return null; }
    }
}
