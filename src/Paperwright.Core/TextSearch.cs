using System.Collections.Concurrent;

namespace Paperwright.Core;

/// <summary>One place where the text was found.</summary>
/// <param name="Number">Which one it is on its page, from 0.</param>
public readonly record struct TextMatch(int Page, int Number);

/// <summary>Finds text in all pages. It keeps their text, so a second search is quick.</summary>
public sealed class TextSearch(SigningSession session)
{
    private readonly ConcurrentDictionary<(PdfFile File, int Number), string> _texts = [];

    public SigningSession Session => session;

    /// <summary>Whether the last search saw any text at all. A scan has none.</summary>
    public bool HasText { get; private set; }

    /// <summary>Searches the pages in order. Call it from a background thread.</summary>
    /// <param name="found">Gets the matches so far, a few times during a long search.</param>
    public IReadOnlyList<TextMatch> Find(IReadOnlyList<PageSource> pages, string text, Action<IReadOnlyList<TextMatch>> found, CancellationToken stop)
    {
        var folded = PageText.Fold(text).Trim();
        var matches = new List<TextMatch>();
        HasText = false;
        var reported = Environment.TickCount64;
        for (var page = 0; page < pages.Count; page++)
        {
            stop.ThrowIfCancellationRequested();
            var source = pages[page];
            if (!_texts.TryGetValue((source.File, source.Number), out var there))
                _texts[(source.File, source.Number)] = there = source.File.TextOn(source.Number).Fold();
            if (!string.IsNullOrWhiteSpace(there)) HasText = true;
            var number = 0;
            foreach (var _ in PageText.Occurrences(there, folded)) matches.Add(new TextMatch(page, number++));
            const int interval = 200;
            if (Environment.TickCount64 - reported < interval) continue;
            reported = Environment.TickCount64;
            found([.. matches]);
        }
        return matches;
    }
}
