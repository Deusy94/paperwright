using System.Globalization;
using System.Text;

namespace Paperwright.Core;

/// <summary>Filling in form fields: the value, and the picture of it that readers show.</summary>
internal sealed partial class PdfAppender
{
    private const int MultilineFlag = 1 << 12, RadioFlag = 1 << 15, UnisonFlag = 1 << 25, CombFlag = 1 << 24, ComboFlag = 1 << 17;

    /// <summary>A field and the places that show it.</summary>
    /// <param name="Settings">Its own values together with those it inherits.</param>
    private sealed record FormField(Reference Id, Dictionary<string, Raw> Settings, List<Reference> Places)
    {
        public int Flags => Settings.TryGetValue("Ff", out var flags) ? PdfObjects.ToInt(flags) : 0;
    }

    private void Fill(IReadOnlyDictionary<string, FieldValue> values)
    {
        var form = Form() ?? throw new FormatException("No form.");
        var fields = FindFields(form);
        foreach (var (name, value) in values)
            foreach (var field in fields[name].ToList()) Fill(field, value);
        // The same form in another format, which some readers would show instead.
        if (form.ContainsKey("XFA")) EditForm().Remove("XFA");
    }

    private Dictionary<string, List<FormField>> FindFields(Dictionary<string, Raw> form)
    {
        var found = new Dictionary<string, List<FormField>>();
        var visited = new HashSet<int>();
        var defaults = form.Where(e => e.Key is "DA" or "Q").ToDictionary();
        var pending = new Stack<(Raw Node, string Name, Dictionary<string, Raw> Inherited)>(_objects.Array(form["Fields"]).Select(f => (f, "", defaults)));
        while (pending.TryPop(out var next))
        {
            if (PdfObjects.AsReference(next.Node) is not { } id) throw new FormatException("Unusual field.");
            if (_objects.Resolve(next.Node) is null) continue;
            if (!visited.Add(id.Number)) throw new FormatException("A field is there twice.");
            var own = _objects.Dictionary(next.Node);
            var settings = new Dictionary<string, Raw>(next.Inherited);
            foreach (var (key, value) in own)
                if (key is "FT" or "Ff" or "DA" or "Q" or "MaxLen" or "Opt" && _objects.Resolve(value) is { } resolved) settings[key] = resolved;
            var name = next.Name;
            if (own.TryGetValue("T", out var part) && _objects.Resolve(part) is { } title && PdfObjects.DecodeString(title) is { Length: > 0 } text)
                name = name.Length == 0 ? text : name + "." + text;

            var kids = own.TryGetValue("Kids", out var listed) && _objects.Resolve(listed) is not null ? _objects.Array(listed) : [];
            var fields = kids.Where(k => _objects.Resolve(k) is not null && _objects.Dictionary(k).ContainsKey("T")).ToList();
            foreach (var field in fields) pending.Push((field, name, settings));
            if (fields.Count > 0) continue;
            var places = kids.Where(k => _objects.Resolve(k) is not null)
                .Select(k => PdfObjects.AsReference(k) ?? throw new FormatException("Unusual field.")).ToList();
            if (!found.TryGetValue(name, out var same)) found[name] = same = [];
            same.Add(new FormField(id, settings, places.Count > 0 ? places : [id]));
        }
        return found;
    }

    private void Fill(FormField field, FieldValue value)
    {
        var values = Edit(field.Id);
        var kind = Encoding.ASCII.GetString(field.Settings["FT"].Span);
        if (kind == "/Btn")
        {
            Tick(field, value);
            return;
        }
        if (kind == "/Tx") values["V"] = Raw.From(EncodeString(value.Text));
        else if (kind == "/Ch") Choose(field, value.Text, values);
        else throw new FormatException("Unusual field.");
        values.Remove("RV"); // The same text with formatting.
        foreach (var id in field.Places)
        {
            var place = Edit(id);
            var look = kind == "/Ch" && (field.Flags & ComboFlag) == 0 ? ListLook(field, place, value.Text) : TextLook(field, place, value.Text);
            place["AP"] = Raw.From($"<</N {look}>>");
            place.Remove("AS");
        }
    }

    // ---- Boxes and buttons to tick

    private void Tick(FormField field, FieldValue value)
    {
        var chosen = PdfObjects.AsReference(_objects.Array(_pages[value.Page].Values["Annots"])[value.Index]) ?? throw new FormatException("Unusual field.");
        var on = OnState(chosen);
        var together = (field.Flags & RadioFlag) == 0 || (field.Flags & UnisonFlag) != 0;
        foreach (var id in field.Places)
        {
            var state = OnState(id);
            var isOn = value.IsOn && state == on && (together || id.Number == chosen.Number);
            Edit(id)["AS"] = Raw.From(isOn ? PdfObjects.EncodeName(state) : "/Off");
        }
        Edit(field.Id)["V"] = Raw.From(value.IsOn ? PdfObjects.EncodeName(on) : "/Off");
    }

    /// <summary>The name of the picture for "ticked".</summary>
    private string OnState(Reference id)
    {
        var look = _objects.Dictionary(_objects.Dictionary(Raw.From(id.ToString()))["AP"]);
        return _objects.Dictionary(look["N"]).Keys.Single(k => k != "Off"); // Throws if there is none, and PDFium then draws one.
    }

    // ---- Choices

    private List<(Raw Value, string Label)> Options(FormField field) =>
        !field.Settings.TryGetValue("Opt", out var options) ? [] : [.. _objects.Array(options).Select(o =>
        {
            var option = _objects.Resolve(o) ?? throw new FormatException("Unusual choice.");
            if (!option.IsArray) return (option, PdfObjects.DecodeString(option));
            var pair = _objects.Array(option).Select(p => _objects.Resolve(p) ?? throw new FormatException("Unusual choice.")).ToList();
            return (pair[0], PdfObjects.DecodeString(pair[1]));
        })];

    private void Choose(FormField field, string text, Dictionary<string, Raw> values)
    {
        var options = Options(field);
        var chosen = (field.Flags & ComboFlag) != 0 ? [text] : text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var numbers = chosen.Select(c => options.FindIndex(o => o.Label == c)).Order().ToList();
        values["V"] = Raw.From(chosen.Length == 1
            ? numbers[0] >= 0 ? Source(options[numbers[0]].Value) : EncodeString(text)
            : $"[{string.Join(' ', numbers.Select(n => Source(options[n].Value)))}]");
        if (numbers.Count > 0 && numbers[0] >= 0) values["I"] = Raw.From($"[{string.Join(' ', numbers)}]");
        else values.Remove("I");
    }

    // ---- Pictures of fields

    /// <param name="Lines">The colour of its border, if it has one.</param>
    private sealed record Frame(double Width, double Height, double Border, string Drawing, string Header, string? Lines);

    private Reference TextLook(FormField field, Dictionary<string, Raw> place, string text)
    {
        var frame = DrawFrame(place);
        var (size, colour) = DefaultLook(field, place);
        var multiline = (field.Flags & MultilineFlag) != 0;
        var align = Setting(field, "Q");
        var limit = Setting(field, "MaxLen");
        double padding = Math.Max(2, 2 * frame.Border), room = Math.Max(1, frame.Width - 2 * padding), tall = Math.Max(1, frame.Height - 2 * frame.Border);
        var content = new StringBuilder();
        if (multiline)
        {
            if (size == 0)
                for (size = 12; size > 4 && TextFont.Wrap(text, room / size).Count * TextFont.LineHeight * size > tall - padding; size -= 0.5) { }
            var y = frame.Height - padding;
            foreach (var line in TextFont.Wrap(text, room / size))
            {
                Line(line, Start(line), y - TextFont.Baseline * size);
                y -= TextFont.LineHeight * size;
            }
        }
        else
        {
            text = text.Replace('\n', ' ');
            var comb = (field.Flags & CombFlag) != 0 && limit > 0;
            if (size == 0) size = Math.Max(4, Math.Min(tall / TextFont.LineHeight, comb ? 1000 : room / Math.Max(0.01, TextFont.Measure(text))));
            var y = (frame.Height - (TextFont.Ascent + TextFont.Descent) * size) / 2 + TextFont.Descent * size;
            if (comb)
            {
                var cell = frame.Width / limit;
                if (frame.Lines is { } colourOfLines)
                {
                    var lines = Enumerable.Range(1, limit - 1).Select(i => $"{Number(i * cell)} 0 m {Number(i * cell)} {Number(frame.Height)} l");
                    frame = frame with { Drawing = $"{frame.Drawing}q {colourOfLines} {Number(Math.Min(1, frame.Border))} w {string.Join(' ', lines)} S Q\n" };
                }
                var letters = text.EnumerateRunes().Select(r => r.ToString()).ToList();
                var first = align == 2 ? limit - letters.Count : align == 1 ? (limit - letters.Count) / 2 : 0;
                for (var i = 0; i < letters.Count; i++) Line(letters[i], (first + i + 0.5) * cell - TextFont.Measure(letters[i]) * size / 2, y);
            }
            else Line(text, Start(text), y);
        }
        return Look(frame, colour, size, content.ToString());

        double Start(string line) => align == 0 ? padding : (frame.Width - TextFont.Measure(line) * size - 2 * padding) * (align == 1 ? 0.5 : 1) + padding;
        void Line(string line, double x, double y)
        {
            if (line.Length > 0) content.Append($"1 0 0 1 {Number(x)} {Number(y)} Tm {Letters(line)} Tj\n");
        }
    }

    private Reference ListLook(FormField field, Dictionary<string, Raw> place, string text)
    {
        var frame = DrawFrame(place);
        var (size, colour) = DefaultLook(field, place);
        if (size == 0) size = 12;
        var options = Options(field);
        var chosen = text.Split('\n').ToHashSet();
        var first = Math.Max(0, options.FindIndex(o => chosen.Contains(o.Label)));
        var fitting = Math.Max(1, (int)((frame.Height - 2 * frame.Border) / (size * TextFont.LineHeight)));
        // Starts at the top when what was chosen is visible from there.
        first = first < fitting ? 0 : Math.Max(0, Math.Min(first, options.Count - fitting));
        Edit(field.Id)["TI"] = Raw.From(first.ToString(CultureInfo.InvariantCulture));
        StringBuilder marked = new(), content = new();
        var y = frame.Height - frame.Border;
        foreach (var (_, label) in options.Skip(first).Take(fitting + 1))
        {
            if (chosen.Contains(label)) marked.Append($"0.6 0.75 0.85 rg {Number(frame.Border)} {Number(y - size * TextFont.LineHeight)} {Number(frame.Width - 2 * frame.Border)} {Number(size * TextFont.LineHeight)} re f\n");
            if (label.Length > 0) content.Append($"1 0 0 1 {Number(2 * frame.Border + 1)} {Number(y - TextFont.Baseline * size)} Tm {Letters(label)} Tj\n");
            y -= size * TextFont.LineHeight;
        }
        return Look(frame, colour, size, content.ToString(), marked.ToString());
    }

    private Reference Look(Frame frame, string colour, double size, string text, string below = "")
    {
        var inside = $"{Number(frame.Border)} {Number(frame.Border)} {Number(Math.Max(0, frame.Width - 2 * frame.Border))} {Number(Math.Max(0, frame.Height - 2 * frame.Border))} re W n";
        // BMC and EMC mark the text, so that other programs can replace it when the value changes again.
        var content = $"{frame.Drawing}/Tx BMC\nq {inside}\n{below}BT {colour} /Paperwright1 {Number(size)} Tf\n{text}ET Q\nEMC\n";
        return Stream($"{frame.Header}/Resources<</Font<</Paperwright1 {Font()}>>>>", Encoding.ASCII.GetBytes(content));
    }

    private int Setting(FormField field, string name) => field.Settings.TryGetValue(name, out var value) ? PdfObjects.ToInt(value) : 0;

    /// <summary>The size and colour the form asks for.</summary>
    private (double Size, string Colour) DefaultLook(FormField field, Dictionary<string, Raw> place)
    {
        var source = place.TryGetValue("DA", out var own) ? _objects.Resolve(own) : field.Settings.TryGetValue("DA", out var inherited) ? _objects.Resolve(inherited) : null;
        if (source is not { } found) return (0, "0 g");
        var words = PdfObjects.DecodeString(found).Split((char[])[' ', '\n', '\r', '\t', '\0', '\f'], StringSplitOptions.RemoveEmptyEntries);
        double size = 0;
        var colour = "0 g";
        for (var i = 0; i < words.Length; i++)
        {
            if (words[i] == "Tf" && i > 0) size = Math.Abs(ToDouble(words[i - 1]));
            var count = words[i] switch { "g" => 1, "rg" => 3, "k" => 4, _ => 0 };
            if (count > 0 && i >= count) colour = string.Join(' ', words[(i - count)..i].Select(w => Number(ToDouble(w)))) + " " + words[i];
        }
        return (size, colour);
    }

    private static double ToDouble(string text) => double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);

    private double[] Numbers(Raw array) => [.. _objects.Array(array).Select(n => ToDouble(Encoding.ASCII.GetString((_objects.Resolve(n) ?? throw new FormatException("Not a number.")).Span)))];

    /// <summary>The background and border of a field, which the picture has to include.</summary>
    private Frame DrawFrame(Dictionary<string, Raw> place)
    {
        var rect = Numbers(place["Rect"]);
        double width = Math.Abs(rect[2] - rect[0]), height = Math.Abs(rect[3] - rect[1]);
        var look = Entries(place.TryGetValue("MK", out var settings) ? settings : null);
        var turn = look.TryGetValue("R", out var turned) ? (PdfObjects.ToInt(turned) % 360 + 360) % 360 : 0;
        var matrix = turn switch
        {
            90 => $"/Matrix[0 1 -1 0 {Number(width)} 0]",
            180 => $"/Matrix[-1 0 0 -1 {Number(width)} {Number(height)}]",
            270 => $"/Matrix[0 -1 1 0 0 {Number(height)}]",
            _ => "",
        };
        if (turn is 90 or 270) (width, height) = (height, width);

        var style = Entries(place.TryGetValue("BS", out var styled) ? styled : null);
        double border = 1;
        if (style.TryGetValue("W", out var thick)) border = ToDouble(Encoding.ASCII.GetString(thick.Span));
        else if (place.TryGetValue("Border", out var old) && _objects.Resolve(old) is not null && _objects.Array(old) is { Count: >= 3 } parts)
            border = ToDouble(Encoding.ASCII.GetString(parts[2].Span));
        var kind = style.TryGetValue("S", out var letter) ? (char)letter.Span[^1] : 'S';

        var drawing = new StringBuilder();
        if (Colour("BG", true) is { } background) drawing.Append($"q {background} 0 0 {Number(width)} {Number(height)} re f Q\n");
        var edge = Colour("BC", false);
        if (border > 0 && kind is 'B' or 'I' && edge is not null)
        {
            // A raised or sunken edge: light on two sides and dark on the other two.
            double a = border, b = 2 * border, right = width - border, top = height - border;
            var (upper, lower) = kind == 'B' ? ("1 g", "0.5 g") : ("0.5 g", "0.75 g");
            drawing.Append($"q {upper} {Number(a)} {Number(a)} m {Number(a)} {Number(top)} l {Number(right)} {Number(top)} l {Number(width - b)} {Number(height - b)} l {Number(b)} {Number(height - b)} l {Number(b)} {Number(b)} l f\n");
            drawing.Append($"{lower} {Number(right)} {Number(top)} m {Number(right)} {Number(a)} l {Number(a)} {Number(a)} l {Number(b)} {Number(b)} l {Number(width - b)} {Number(b)} l {Number(width - b)} {Number(height - b)} l f Q\n");
        }
        if (border > 0 && edge is not null)
        {
            var dash = kind == 'D' ? $"[{(style.TryGetValue("D", out var dashes) ? string.Join(' ', Numbers(dashes).Select(Number)) : "3")}] 0 d " : "";
            drawing.Append(kind == 'U'
                ? $"q {edge} {Number(border)} w 0 {Number(border / 2)} m {Number(width)} {Number(border / 2)} l S Q\n"
                : $"q {edge} {dash}{Number(border)} w {Number(border / 2)} {Number(border / 2)} {Number(width - border)} {Number(height - border)} re S Q\n");
        }
        if (edge is null) border = Math.Min(border, 1);
        if (kind is 'B' or 'I') border *= 2;
        return new Frame(width, height, border, drawing.ToString(), $"/Type/XObject/Subtype/Form/BBox[0 0 {Number(width)} {Number(height)}]{matrix}", edge);

        string? Colour(string name, bool fill)
        {
            if (!look.TryGetValue(name, out var colour) || _objects.Resolve(colour) is null) return null;
            var amounts = Numbers(colour);
            var operation = amounts.Length switch { 1 => "g", 3 => "rg", 4 => "k", _ => null };
            return operation is null ? null : string.Join(' ', amounts.Select(Number)) + " " + (fill ? operation : operation.ToUpperInvariant());
        }

    }

    private static string EncodeString(string text)
    {
        text = text.Replace('\n', '\r');
        if (text.Any(c => c > 126 || c < ' ' && c != '\r')) return $"<FEFF{Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(text))}>";
        return $"({text.Replace(@"\", @"\\").Replace("(", @"\(").Replace(")", @"\)").Replace("\r", @"\r")})";
    }
}
