using System.Globalization;
using System.Text;

namespace GridGate.Launcher.Core.Search;

/// <summary>Folding and ranking of search text: case and accents never matter, and words are whole words.</summary>
public static class SearchText
{
    /// <summary>Lower case, accents removed (Unicode FormD, non-spacing marks dropped), runs of white space made one space, trimmed.</summary>
    public static string Fold(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var d = s.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        var space = false;
        foreach (var c in d)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsWhiteSpace(c))
            {
                space = sb.Length > 0;
                continue;
            }
            if (space) sb.Append(' ');
            space = false;
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>The words of folded text: runs of letters and digits.</summary>
    public static string[] Words(string folded)
    {
        var words = new List<string>();
        var start = -1;
        for (var i = 0; i <= folded.Length; i++)
        {
            var inWord = i < folded.Length && char.IsLetterOrDigit(folded[i]);
            if (inWord && start < 0) start = i;
            else if (!inWord && start >= 0)
            {
                var w = folded[start..i];
                if (!words.Contains(w)) words.Add(w);
                start = -1;
            }
        }
        return words.ToArray();
    }

    /// <summary>
    /// 0 the name is the query, 1 the name starts with it, 2 every query word is found and one of them is a word of the
    /// name, 3 every query word is a word of the name or the description; <c>null</c> for no match. A query with no
    /// words matches everything at 3.
    /// </summary>
    public static int? Rank(string query, string name, string description)
    {
        var q = Fold(query);
        var n = Fold(name);
        return Rank(q, Words(q), n, Words(n), Words(Fold(description)));
    }

    /// <summary><see cref="Rank(string, string, string)"/> on text already folded and split, so the index never folds at query time.</summary>
    internal static int? Rank(string query, string[] queryWords, string name, string[] nameWords, string[] descriptionWords)
    {
        if (queryWords.Length == 0) return 3;
        if (name == query) return 0;
        if (name.StartsWith(query, StringComparison.Ordinal)) return 1;
        var inName = false;
        foreach (var w in queryWords)
        {
            if (Array.IndexOf(nameWords, w) >= 0) inName = true;
            else if (Array.IndexOf(descriptionWords, w) < 0) return null;
        }
        return inName ? 2 : 3;
    }
}
