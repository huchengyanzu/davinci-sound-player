using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace DavinciMusic;

public sealed class PinyinSearch
{
    private static readonly Lazy<FrozenDictionary<int, string[]>> Readings = new(LoadReadings);
    private readonly string[][] _syllables;

    public PinyinSearch(string title)
    {
        _syllables = title.EnumerateRunes()
            .Where(rune => !Rune.IsWhiteSpace(rune) && !Rune.IsPunctuation(rune))
            .Select(rune => Readings.Value.TryGetValue(rune.Value, out var choices) ? choices : new[] { rune.ToString().ToLowerInvariant() })
            .ToArray();
    }

    public bool Matches(string query)
    {
        var normalized = query.ToLowerInvariant().Normalize(NormalizationForm.FormD).Replace("u\u0308", "v");
        var letters = new string(normalized.Where(c => !char.IsWhiteSpace(c) && c != '\'' && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray());
        if (letters.Length == 0 || letters.Any(c => !char.IsAsciiLetterOrDigit(c))) return false;
        var fallback = new int[letters.Length];
        for (var i = 1; i < letters.Length; i++)
        {
            var prefix = fallback[i - 1];
            while (prefix > 0 && letters[i] != letters[prefix]) prefix = fallback[prefix - 1];
            if (letters[i] == letters[prefix]) prefix++;
            fallback[i] = prefix;
        }
        return Contains(letters, fallback, false) || Contains(letters, fallback, true);
    }

    private bool Contains(string query, int[] fallback, bool initials)
    {
        // Track matched prefixes instead of expanding every combination of polyphonic characters.
        var states = new HashSet<int> { 0 };
        foreach (var choices in _syllables)
        {
            var next = new HashSet<int>();
            foreach (var state in states)
                foreach (var choice in choices)
                {
                    var matched = state;
                    for (var i = 0; i < (initials ? 1 : choice.Length); i++)
                    {
                        var letter = choice[i];
                        while (matched > 0 && letter != query[matched]) matched = fallback[matched - 1];
                        if (letter == query[matched]) matched++;
                        if (matched == query.Length) return true;
                    }
                    next.Add(matched);
                }
            states = next;
        }
        return false;
    }

    private static FrozenDictionary<int, string[]> LoadReadings()
    {
        using var stream = typeof(PinyinSearch).Assembly.GetManifestResourceStream("Search.Pinyin")
            ?? throw new InvalidDataException("缺少内置拼音字表。");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var result = new Dictionary<int, string[]>();
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var fields = line.Split('\t');
            result.Add(int.Parse(fields[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture), fields[1].Split(','));
        }
        return result.ToFrozenDictionary();
    }
}
