using System.Text;

namespace Paperwright.Core;

/// <summary>What happened to a PDF after it was signed.</summary>
public enum LaterChange
{
    /// <summary>Nothing: the signature is about the whole file.</summary>
    None,
    /// <summary>Only other signatures were added, and what belongs to them.</summary>
    Signatures,
    /// <summary>Something else was added or changed, or it could not be made sure that nothing was.</summary>
    Other,
}

/// <summary>
/// Compares a PDF with the earlier version that was signed, which is the start of the same file. It looks for changes that a
/// signature needs, and counts everything it does not know as another change.
/// </summary>
internal sealed class LaterChanges
{
    private readonly PdfObjects _old, _new;
    private readonly HashSet<int> _changed = [], _allowed = [];
    private readonly HashSet<int> _widgets = [];
    private Dictionary<int, int>? _uses;

    private LaterChanges(PdfObjects old, PdfObjects now) => (_old, _new) = (old, now);

    /// <param name="end">Where the signed version ends.</param>
    public static LaterChange Find(byte[] file, int end)
    {
        if (file.AsSpan(end).IndexOfAnyExcept(" \r\n\t\0"u8) < 0) return LaterChange.None;
        try { return new LaterChanges(new PdfObjects(file[..end]), new PdfObjects(file)).OnlySignatures() ? LaterChange.Signatures : LaterChange.Other; }
        catch (Exception e) when (e is FormatException or OverflowException or IndexOutOfRangeException or ArgumentException
            or KeyNotFoundException or InvalidOperationException or InvalidDataException) { return LaterChange.Other; }
    }

    private bool OnlySignatures()
    {
        if (PdfObjects.AsReference(_old.Trailer["Root"]) is not { } root || PdfObjects.AsReference(_new.Trailer["Root"]) != root) return false;
        var old = _old.Numbers.ToHashSet();
        foreach (var number in old)
        {
            if (!_new.Exists(number)) return false;
            if (!_new.HasSamePlace(_old, number) && !IsSame(number)) _changed.Add(number);
        }
        if (_changed.Count == 0) return !HasLooseEnds(old);

        Dictionary<string, Raw> before = _old.Dictionary(_old.Trailer["Root"]), after = _new.Dictionary(_new.Trailer["Root"]);
        if (!SameBut(before, after, "AcroForm", "DSS", "Extensions", "Metadata")) return false;
        _allowed.Add(root.Number);
        // Neither is shown on a page. Only the same object as before counts, as another one could be anything.
        AllowSame(_old.Trailer, _new.Trailer, "Info", 0);
        AllowSame(before, after, "Metadata");
        AllowSame(before, after, "DSS");
        if (!CompareForm(before, after) || !ComparePages()) return false;
        return _changed.IsSubsetOf(_allowed) && !HasLooseEnds(old);
    }

    private bool IsSame(int number)
    {
        var (before, dataBefore) = _old.LoadWithData(number);
        var (after, dataAfter) = _new.LoadWithData(number);
        return dataBefore.HasValue == dataAfter.HasValue && (dataBefore is not { } a || a.Span.SequenceEqual(dataAfter!.Value.Span)) && Plain(before) == Plain(after);
    }

    /// <summary>Allows an object to change when it is only used in this one place.</summary>
    private void AllowSame(Dictionary<string, Raw> before, Dictionary<string, Raw> after, string key, int uses = 1)
    {
        if (before.TryGetValue(key, out var a) && after.TryGetValue(key, out var b) && PdfObjects.AsReference(a) is { } id && PdfObjects.AsReference(b) == id
            && Uses(id.Number) <= uses) _allowed.Add(id.Number);
    }

    /// <summary>How often objects of the signed version refer to this one. A signed file could use it for something else too.</summary>
    private int Uses(int number)
    {
        _uses ??= _old.Numbers.SelectMany(n => References(_old.LoadWithData(n).Value)).CountBy(n => n).ToDictionary();
        return _uses.GetValueOrDefault(number);
    }

    private bool CompareForm(Dictionary<string, Raw> rootBefore, Dictionary<string, Raw> rootAfter)
    {
        var before = Form(_old, rootBefore);
        if (!rootAfter.ContainsKey("AcroForm")) return before.Count == 0;
        var after = Form(_new, rootAfter);
        // Resources for the text in fields may be new, but not different.
        if (!SameBut(before, after, ["Fields", "SigFlags", .. ((string[])["DR", "DA"]).Where(k => !before.ContainsKey(k))])) return false;
        AllowSame(rootBefore, rootAfter, "AcroForm");
        AllowSame(before, after, "Fields");

        List<Raw> fieldsBefore = List(_old, before, "Fields"), fieldsAfter = List(_new, after, "Fields");
        if (Added(fieldsBefore, fieldsAfter) is not { } added) return false;
        foreach (var field in added)
        {
            if (PdfObjects.AsReference(field) is not { } id || _old.Exists(id.Number)) return false;
            var values = _new.Dictionary(field);
            if (!IsSignature(_new, values) || !values.TryGetValue("V", out var value) || PdfObjects.AsReference(value) is not { } signature || _old.Exists(signature.Number)) return false;
            _widgets.Add(id.Number);
            foreach (var kid in List(_new, values, "Kids"))
                if (PdfObjects.AsReference(kid) is { } widget && !_old.Exists(widget.Number)) _widgets.Add(widget.Number);
                else return false;
        }

        // Fields that were empty and are signed now.
        foreach (var field in SignatureFields.Read(_old, []).Where(f => f.Value is null && _changed.Contains(f.Id.Number)))
        {
            var id = Raw.From(field.Id.ToString());
            Dictionary<string, Raw> empty = _old.Dictionary(id), signed = _new.Dictionary(id);
            if (!SameBut(empty, signed, "V", "AP", "F", "M", "MK", "DA", "DR") || !signed.TryGetValue("V", out var value)
                || PdfObjects.AsReference(value) is not { } signature || _old.Exists(signature.Number)) return false;
            _allowed.Add(field.Id.Number);
        }
        return true;
    }

    private bool ComparePages()
    {
        List<PdfObjects.Page> before = _old.ReadPages(), after = _new.ReadPages();
        if (!before.Select(p => p.Id.Number).SequenceEqual(after.Select(p => p.Id.Number))) return false;
        for (var i = 0; i < before.Count; i++)
        {
            Dictionary<string, Raw> old = before[i].Values, now = after[i].Values;
            var list = old.TryGetValue("Annots", out var annotations) ? PdfObjects.AsReference(annotations) : null;
            if (!_changed.Contains(before[i].Id.Number) && !(list is { } id && _changed.Contains(id.Number))) continue;
            if (!SameBut(old, now, "Annots") || Added(List(_old, old, "Annots"), List(_new, now, "Annots")) is not { } added) return false;
            if (added.Any(a => PdfObjects.AsReference(a) is not { } widget || !_widgets.Contains(widget.Number))) return false;
            _allowed.Add(before[i].Id.Number);
            AllowSame(old, now, "Annots");
        }
        return true;
    }

    /// <summary>Whether something that was missing in the signed version is there now. That would show up without a visible change.</summary>
    private bool HasLooseEnds(HashSet<int> old) => old.Any(number =>
        !_changed.Contains(number) && References(_old.LoadWithData(number).Value).Any(r => !old.Contains(r) && _new.Exists(r)));

    // ---- Comparing

    private static Dictionary<string, Raw> Form(PdfObjects objects, Dictionary<string, Raw> root) =>
        root.TryGetValue("AcroForm", out var form) && objects.Resolve(form) is not null ? objects.Dictionary(form) : [];

    private static List<Raw> List(PdfObjects objects, Dictionary<string, Raw> values, string key) =>
        values.TryGetValue(key, out var list) && objects.Resolve(list) is not null ? objects.Array(list) : [];

    private static bool IsSignature(PdfObjects objects, Dictionary<string, Raw> field) =>
        field.TryGetValue("FT", out var type) && objects.Resolve(type) is { } kind && kind.Span.SequenceEqual("/Sig"u8);

    /// <summary>What comes after the old items, or null when those are not all there in the same order.</summary>
    private static List<Raw>? Added(List<Raw> before, List<Raw> after) =>
        after.Count >= before.Count && before.Select(Plain).SequenceEqual(after.Take(before.Count).Select(Plain)) ? after[before.Count..] : null;

    private static bool SameBut(Dictionary<string, Raw> before, Dictionary<string, Raw> after, params string[] ignored)
    {
        var keys = before.Keys.Union(after.Keys).Except(ignored);
        return keys.All(k => before.TryGetValue(k, out var a) && after.TryGetValue(k, out var b) && Plain(a) == Plain(b));
    }

    /// <summary>One way to write a value, whatever the spaces and the order of its keys.</summary>
    private static string Plain(Raw value)
    {
        var result = new StringBuilder();
        Write(value);
        return result.ToString();

        void Write(Raw item)
        {
            if (item.IsDictionary)
            {
                result.Append("<<");
                foreach (var (key, inner) in PdfObjects.Entries(item).OrderBy(e => e.Key, StringComparer.Ordinal))
                {
                    result.Append(PdfObjects.EncodeName(key)).Append(' ');
                    Write(inner);
                }
                result.Append(">>");
            }
            else if (item.IsArray)
            {
                result.Append('[');
                foreach (var inner in PdfObjects.Items(item)) Write(inner);
                result.Append(']');
            }
            else if (item.Span[0] is (byte)'(' or (byte)'<') result.Append('<').Append(Convert.ToHexString(PdfObjects.DecodeBytes(item))).Append('>');
            else if (item.Span[0] == '/') result.Append(PdfObjects.EncodeName(PdfObjects.DecodeName(item)));
            else if (PdfObjects.AsReference(item) is { } id) result.Append(id.Number).Append(" R");
            else result.Append(Encoding.Latin1.GetString(item.Span));
            result.Append(' ');
        }
    }

    private static IEnumerable<int> References(Raw value)
    {
        if (value.IsDictionary) return PdfObjects.Entries(value).Values.SelectMany(v => References(v));
        if (value.IsArray) return PdfObjects.Items(value).SelectMany(v => References(v));
        return PdfObjects.AsReference(value) is { } id ? [id.Number] : [];
    }
}
