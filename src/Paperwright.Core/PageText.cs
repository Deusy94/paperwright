using System.Globalization;
using System.Text;

namespace Paperwright.Core;

/// <summary>One letter, or half of a rare one that takes two characters.</summary>
/// <param name="Direction">Which way the line runs: 0 to the right, 1 down, 2 to the left, 3 up.</param>
/// <param name="IsDrawn">False for the spaces and line ends that follow only from where the letters are.</param>
public readonly record struct Letter(char Character, Box Box, int Direction, bool IsDrawn);

/// <summary>The text of a page in reading order, with the place of each letter.</summary>
public sealed class PageText(IReadOnlyList<Letter> letters)
{
    /// <summary>What PDFium gives for a hyphen that splits a word over two lines.</summary>
    public const char SplitHyphen = '\x02';

    public IReadOnlyList<Letter> Letters => letters;

    public PageText Turned(int turns, PageSize page) => turns % 4 == 0 ? this
        : new PageText([.. letters.Select(l => l with { Box = l.Box.Turned(turns, page), Direction = (l.Direction + turns) % 4 })]);

    /// <summary>The text between two places, as it goes to the clipboard.</summary>
    public string Between(int start, int end)
    {
        var text = new StringBuilder();
        for (var i = start; i < end; i++)
            if (letters[i].Character is var c && (c is '\n' or '\t' || !char.IsControl(c))) text.Append(c);
            else if (c == SplitHyphen) text.Append('-');
        return text.ToString().ReplaceLineEndings();
    }

    /// <summary>The text in an area, on one line.</summary>
    public string Within(Box area)
    {
        var inside = new StringBuilder();
        foreach (var letter in letters)
            if (!letter.IsDrawn || char.IsControl(letter.Character)) inside.Append(' ');
            else if (area.Contains(letter.Box.CentreX, letter.Box.CentreY)) inside.Append(letter.Character);
        return string.Join(' ', inside.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>One box for each line, or part of a line, between two places.</summary>
    public List<Box> Lines(int start, int end)
    {
        var lines = new List<Box>();
        var direction = -1;
        for (var i = start; i < end; i++)
        {
            var letter = letters[i];
            if (!letter.IsDrawn || letter.Box is { Width: <= 0 } or { Height: <= 0 }) continue;
            if (lines.Count > 0 && direction == letter.Direction && IsNext(lines[^1], letter.Box, direction % 2 == 1)) lines[^1] = lines[^1].Union(letter.Box);
            else lines.Add(letter.Box);
            direction = letter.Direction;
        }
        return lines;

        static bool IsNext(Box line, Box letter, bool upright)
        {
            var (from, to, low, high) = upright ? (line.X, line.Right, letter.X, letter.Right) : (line.Y, line.Bottom, letter.Y, letter.Bottom);
            var (start, end, left, right) = upright ? (line.Y, line.Bottom, letter.Y, letter.Bottom) : (line.X, line.Right, letter.X, letter.Right);
            double size = Math.Min(to - from, high - low), gap = Math.Max(left - end, start - right);
            return Math.Min(to, high) - Math.Max(from, low) > size / 2 && gap < 3 * Math.Max(to - from, high - low);
        }
    }

    /// <summary>Whether there is a letter at a point.</summary>
    public bool IsAt(double x, double y)
    {
        const double reach = 1.5;
        foreach (var letter in letters)
            if (letter.IsDrawn && letter.Box is var b && x >= b.X - reach && x <= b.Right + reach && y >= b.Y - reach && y <= b.Bottom + reach) return true;
        return false;
    }

    /// <summary>The place between two letters that is nearest to a point.</summary>
    public int PlaceAt(double x, double y)
    {
        var (best, place) = (double.PositiveInfinity, 0);
        for (var i = 0; i < letters.Count; i++)
        {
            var letter = letters[i];
            if (!letter.IsDrawn) continue;
            var box = letter.Box;
            double across = Math.Max(0, Math.Max(box.X - x, x - box.Right)), down = Math.Max(0, Math.Max(box.Y - y, y - box.Bottom));
            // Staying on the line counts for more than being near.
            var distance = letter.Direction % 2 == 0 ? across + down * 8 : across * 8 + down;
            if (distance >= best) continue;
            best = distance;
            var after = letter.Direction switch { 0 => x > box.CentreX, 1 => y > box.CentreY, 2 => x < box.CentreX, _ => y < box.CentreY };
            place = after ? i + 1 : i;
        }
        return place;
    }

    public (int Start, int End) WordAt(int place) => Around(place, i => char.IsLetterOrDigit(letters[i].Character) || letters[i].Character is '\'' or '’' or '_'
        || char.IsSurrogate(letters[i].Character) || CharUnicodeInfo.GetUnicodeCategory(letters[i].Character) == UnicodeCategory.NonSpacingMark);
    public (int Start, int End) LineAt(int place) => Around(place, i => letters[i].Character is not ('\r' or '\n' or SplitHyphen));

    private (int Start, int End) Around(int place, Func<int, bool> belongs)
    {
        if (letters.Count == 0) return (0, 0);
        var at = Math.Min(place, letters.Count - 1);
        if (!belongs(at) && at > 0 && belongs(at - 1)) at--;
        if (!belongs(at)) return (at, at + 1);
        int start = at, end = at + 1;
        while (start > 0 && belongs(start - 1)) start--;
        while (end < letters.Count && belongs(end)) end++;
        return (start, end);
    }

    // ---- Searching

    /// <summary>The text without what a search should not care about: capitals, accents, line ends and hyphens at them.</summary>
    /// <param name="places">Gets, for each character of the result, the letter it comes from.</param>
    public string Fold(List<int>? places = null)
    {
        var result = new StringBuilder(letters.Count);
        for (var i = 0; i < letters.Count; i++)
        {
            var c = letters[i].Character;
            if (c == SplitHyphen)
            {
                // The word goes on after the line end.
                while (i + 1 < letters.Count && letters[i + 1].Character is '\r' or '\n' or ' ') i++;
                continue;
            }
            Fold(c, i, result, places);
        }
        return result.ToString();
    }

    public static string Fold(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var c in text) Fold(c, 0, result, null);
        return result.ToString();
    }

    private static void Fold(char c, int place, StringBuilder result, List<int>? places)
    {
        if (char.IsWhiteSpace(c) || c == '\0')
        {
            if (result.Length > 0 && result[^1] == ' ') return;
            Add(' ');
            return;
        }
        if (c < 128)
        {
            if (!char.IsControl(c)) Add(char.ToLowerInvariant(c));
            return;
        }
        if (c is '‘' or '’') Add('\'');
        else if (c is '“' or '”') Add('"');
        else if (c is '–' or '—' or '‑' or '‐' or '−') Add('-');
        else if (char.IsSurrogate(c)) Add(c);
        else if (c is not ('\u00AD' or '\uFFFE' or '\uFFFF'))
            foreach (var part in c.ToString().Normalize(NormalizationForm.FormKD))
                if (CharUnicodeInfo.GetUnicodeCategory(part) is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.Format)) Add(char.ToLowerInvariant(part));

        void Add(char value)
        {
            result.Append(value);
            places?.Add(place);
        }
    }

    /// <summary>Where a folded text is, as places between letters.</summary>
    public List<(int Start, int End)> Find(string folded)
    {
        var places = new List<int>();
        var text = Fold(places);
        var found = new List<(int, int)>();
        foreach (var at in Occurrences(text, folded)) found.Add((places[at], places[at + folded.Length - 1] + 1));
        return found;
    }

    public static IEnumerable<int> Occurrences(string text, string folded)
    {
        if (folded.Length == 0) yield break;
        for (var at = text.IndexOf(folded, StringComparison.Ordinal); at >= 0; at = text.IndexOf(folded, at + folded.Length, StringComparison.Ordinal)) yield return at;
    }
}
