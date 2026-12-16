namespace Tonewise.SyncHost.Workbench;

public sealed record CommandPaletteEntry(
    string Id,
    string Category,
    string Title,
    string Subtitle,
    string ShortcutHint,
    string IconGlyph,
    string SearchKeywords,
    string Kind = "command",
    string? Payload = null
);

public static class CommandPaletteMatcher
{
    public static IReadOnlyList<CommandPaletteEntry> FilterAndRank(
        IEnumerable<CommandPaletteEntry> entries,
        string? query,
        int maxResults = 16)
    {
        ArgumentNullException.ThrowIfNull(entries);
        int limit = Math.Clamp(maxResults, 1, 64);

        if (string.IsNullOrWhiteSpace(query))
        {
            return entries.Take(limit).ToList();
        }

        string[] tokens = query.Trim().Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
        {
            return entries.Take(limit).ToList();
        }

        var scored = new List<(CommandPaletteEntry Entry, int Score, int Order)>();
        int idx = 0;
        foreach (var entry in entries)
        {
            int entryScore = ScoreEntry(entry, tokens);
            if (entryScore > 0)
            {
                scored.Add((entry, entryScore, idx));
            }
            idx++;
        }

        scored.Sort(static (a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        });

        var result = new List<CommandPaletteEntry>(Math.Min(limit, scored.Count));
        for (int i = 0; i < scored.Count && i < limit; i++)
        {
            result.Add(scored[i].Entry);
        }
        return result;
    }

    private static int ScoreEntry(CommandPaletteEntry entry, string[] tokens)
    {
        string title = entry.Title ?? "";
        string subtitle = entry.Subtitle ?? "";
        string category = entry.Category ?? "";
        string keywords = entry.SearchKeywords ?? "";
        string shortcut = entry.ShortcutHint ?? "";

        int total = 0;
        foreach (string token in tokens)
        {
            int tokenBest = 0;

            if (title.StartsWith(token, StringComparison.OrdinalIgnoreCase))
            {
                tokenBest = Math.Max(tokenBest, 120);
            }
            else if (ContainsWordBoundary(title, token))
            {
                tokenBest = Math.Max(tokenBest, 96);
            }
            else if (title.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                tokenBest = Math.Max(tokenBest, 80);
            }

            if (keywords.Contains(token, StringComparison.OrdinalIgnoreCase)
                || category.Contains(token, StringComparison.OrdinalIgnoreCase)
                || subtitle.Contains(token, StringComparison.OrdinalIgnoreCase)
                || shortcut.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                tokenBest = Math.Max(tokenBest, 45);
            }

            if (tokenBest == 0 && IsSubsequenceMatch(title, token))
            {
                tokenBest = 20;
            }

            if (tokenBest == 0)
            {
                return 0;
            }
            total += tokenBest;
        }

        if (string.Equals(entry.Kind, "command", StringComparison.Ordinal))
        {
            total += 4;
        }
        return total;
    }

    private static bool ContainsWordBoundary(string text, string token)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(token)) return false;
        int startIndex = 0;
        while (startIndex < text.Length)
        {
            int hit = text.IndexOf(token, startIndex, StringComparison.OrdinalIgnoreCase);
            if (hit < 0) return false;
            if (hit == 0) return true;
            char prev = text[hit - 1];
            if (!char.IsLetterOrDigit(prev)) return true;
            startIndex = hit + 1;
        }
        return false;
    }

    private static bool IsSubsequenceMatch(string text, string pattern)
    {
        if (string.IsNullOrEmpty(pattern)) return true;
        if (string.IsNullOrEmpty(text) || pattern.Length > text.Length) return false;

        int p = 0;
        for (int i = 0; i < text.Length && p < pattern.Length; i++)
        {
            if (char.ToUpperInvariant(text[i]) == char.ToUpperInvariant(pattern[p]))
            {
                p++;
            }
        }
        return p == pattern.Length;
    }
}
