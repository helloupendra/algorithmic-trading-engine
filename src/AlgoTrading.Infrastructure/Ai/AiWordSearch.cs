using System.Text.RegularExpressions;

namespace AlgoTrading.Infrastructure.Ai;

/// <summary>
/// A search by words over a set of texts (BM25): rare words count more than common ones, and a short text that holds
/// a word counts more than a long one.
/// </summary>
/// <remarks>
/// It stands in for the search by meaning while no embedding model answers (<see cref="AiEmbedder"/>). It needs no
/// model and no network, so it cannot go down; but it finds a text only when it shares words with the question. Plural
/// and verb endings are taken off both sides ("stops", "stopped" and "stop" are one word), and a name written in one
/// piece is also found by its parts ("TrendRider" by "trend rider").
/// </remarks>
public sealed partial class AiWordSearch
{
    // The usual BM25 constants: how fast a repeated word stops counting, and how much a text's length matters.
    private const double K1 = 1.2;
    private const double B = 0.75;

    private static readonly HashSet<string> StopWords =
    [
        "a", "an", "and", "are", "as", "at", "be", "but", "by", "can", "did", "do", "does", "for", "from", "had", "has", "have", "how", "i",
        "if", "in", "into", "is", "it", "its", "me", "my", "no", "not", "of", "on", "or", "our", "so", "than", "that", "the", "their", "them",
        "then", "there", "these", "they", "this", "to", "was", "we", "were", "what", "when", "where", "which", "who", "why", "will", "with",
        "you", "your",
    ];

    private readonly Dictionary<string, List<(int Text, int Times)>> _postings = new(StringComparer.Ordinal);
    private readonly int[] _lengths;
    private readonly double _averageLength;

    public AiWordSearch(IReadOnlyList<string> texts)
    {
        _lengths = new int[texts.Count];
        for (int i = 0; i < texts.Count; i++)
        {
            var words = Words(texts[i]).ToList();
            _lengths[i] = words.Count;
            foreach (var word in words.GroupBy(w => w, StringComparer.Ordinal))
            {
                if (!_postings.TryGetValue(word.Key, out var list)) _postings[word.Key] = list = [];
                list.Add((i, word.Count()));
            }
        }

        _averageLength = texts.Count == 0 ? 0 : Math.Max(1.0, _lengths.Average());
    }

    /// <summary>
    /// The texts that share a word with <paramref name="query"/>, best first, by their place in the list. The score
    /// runs from 0 to 1, where 1 would be every word of the question, over and over.
    /// </summary>
    public IReadOnlyList<(int Index, double Score)> Search(string query)
    {
        var asked = Words(query).Distinct(StringComparer.Ordinal).ToList();
        if (asked.Count == 0 || _lengths.Length == 0) return [];

        var scores = new Dictionary<int, double>();
        double best = 0;
        foreach (string word in asked)
        {
            var found = _postings.GetValueOrDefault(word);
            int holding = found?.Count ?? 0;
            double weight = Math.Log(1 + (_lengths.Length - holding + 0.5) / (holding + 0.5));
            best += weight * (K1 + 1);
            foreach (var (text, times) in found ?? [])
            {
                double part = weight * times * (K1 + 1) / (times + K1 * (1 - B + B * _lengths[text] / _averageLength));
                scores[text] = scores.GetValueOrDefault(text) + part;
            }
        }

        return scores.Select(s => (Index: s.Key, Score: s.Value / best))
            .OrderByDescending(s => s.Score).ThenBy(s => s.Index)
            .ToList();
    }

    /// <summary>The words a text is searched by: lower case, without the commonest ones and without their endings.</summary>
    public static IEnumerable<string> Words(string text)
    {
        foreach (Match match in WordPattern().Matches(text))
        {
            string word = match.Value;
            if (Kept(word) is { } whole) yield return whole;
            var parts = PartPattern().Matches(word);
            if (parts.Count < 2) continue;
            foreach (Match part in parts)
            {
                if (part.Length > 1 && Kept(part.Value) is { } piece) yield return piece;
            }
        }
    }

    private static string? Kept(string word)
    {
        string lower = word.ToLowerInvariant();
        return StopWords.Contains(lower) ? null : Stem(lower);
    }

    /// <summary>Takes a plural or a verb's ending off, when a word is left: "charges" and "charged" become "charg", "stopped" becomes "stop".</summary>
    private static string Stem(string word)
    {
        if (word.Length <= 3 || !char.IsAsciiLetter(word[^1])) return word;
        string stem = word;
        if (stem.EndsWith("ies", StringComparison.Ordinal) && stem.Length > 4) stem = stem[..^3] + "y";
        else if (stem.EndsWith('s') && !stem.EndsWith("ss", StringComparison.Ordinal) && !stem.EndsWith("us", StringComparison.Ordinal) && !stem.EndsWith("is", StringComparison.Ordinal)) stem = stem[..^1];

        foreach (string ending in (string[])["ing", "ed"])
        {
            if (!stem.EndsWith(ending, StringComparison.Ordinal) || stem.Length - ending.Length < 3) continue;
            stem = stem[..^ending.Length];
            // "stopped" → "stopp" → "stop"; "selling" keeps "sell", as "sell" itself is written so.
            if (stem.Length > 3 && stem[^1] == stem[^2] && stem[^1] is not ('l' or 's' or 'z')) stem = stem[..^1];
            break;
        }

        return stem.Length > 3 && stem[^1] == 'e' ? stem[..^1] : stem;
    }

    [GeneratedRegex(@"[\p{L}\p{M}\p{N}]+")]
    private static partial Regex WordPattern();

    /// <summary>The parts of a name written in one piece: "TrendRiderV2BE" is Trend, Rider, V, 2, BE.</summary>
    [GeneratedRegex(@"\p{Lu}+(?!\p{Ll})|\p{Lu}?\p{Ll}+|\p{N}+")]
    private static partial Regex PartPattern();
}
