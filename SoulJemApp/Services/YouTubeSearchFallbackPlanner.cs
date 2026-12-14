using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using SoulJem.Ytdlp.Contracts;

namespace SoulJemApp.Services;

public static class YouTubeSearchFallbackPlanner
{
    private static readonly HashSet<string> Modifiers = new(StringComparer.OrdinalIgnoreCase)
    {
        "karaoke", "base", "strumentale", "instrumental", "testo", "lyrics", "cori", "playback", "hq", "hd"
    };

    public static string? BuildBroadenedQuery(string originalQuery)
    {
        if (string.IsNullOrWhiteSpace(originalQuery)) return null;
        var tokens = Tokenize(originalQuery);
        if (tokens.Count < 3) return null;

        string? mod = tokens.LastOrDefault(t => Modifiers.Contains(t));
        var core = tokens.Where(t => !Modifiers.Contains(t)).ToList();
        if (core.Count < 2) return null;

        string candidate = mod is not null ? $"{core[0]} {mod}" : $"{core[0]} {core[1]}";
        return string.Equals(candidate, string.Join(' ', tokens), StringComparison.OrdinalIgnoreCase)
            ? null
            : candidate;
    }

    public static IReadOnlyList<YtdlpSearchResult> RankAndDeduplicate(
        IReadOnlyList<YtdlpSearchResult> candidates,
        string originalQuery,
        int maxResults)
    {
        if (candidates.Count == 0 || maxResults <= 0)
            return Array.Empty<YtdlpSearchResult>();

        var tokens = Tokenize(originalQuery);
        var coreTokens = tokens.Where(t => !Modifiers.Contains(t) && t.Length >= 2)
                               .Select(NormalizeText)
                               .Distinct(StringComparer.Ordinal)
                               .ToList();
        var modTokens = tokens.Where(t => Modifiers.Contains(t))
                              .Select(NormalizeText)
                              .Distinct(StringComparer.Ordinal)
                              .ToList();

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scored = new List<(YtdlpSearchResult Item, int Score, int Index)>(candidates.Count);

        for (int i = 0; i < candidates.Count; i++)
        {
            var item = candidates[i];
            if (string.IsNullOrWhiteSpace(item.Url) || !seen.Add(item.Url.Trim()))
                continue;

            string normTitle = NormalizeText(item.Title);
            int coreHits = coreTokens.Count(t => normTitle.Contains(t, StringComparison.Ordinal));

            // Filtro stretto: scarta brani che non contengono tutte le parole chiave del brano cercato
            if (coreTokens.Count >= 2 && coreHits < coreTokens.Count)
                continue;
            if (coreTokens.Count == 1 && coreHits == 0)
                continue;

            int score = coreHits * 100 + modTokens.Count(m => normTitle.Contains(m, StringComparison.Ordinal)) * 15;
            scored.Add((item, score, i));
        }

        return scored
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Index)
            .Take(maxResults)
            .Select(x => x.Item)
            .ToArray();
    }

    private static string NormalizeText(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        string decomposed = input.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (char c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }
        return sb.ToString();
    }

    private static List<string> Tokenize(string text)
        => text.Split(new[] { ' ', '\t', '\r', '\n', '-', '_', '/', '|', '(', ')', '[', ']' },
                      StringSplitOptions.RemoveEmptyEntries)
               .ToList();
}
