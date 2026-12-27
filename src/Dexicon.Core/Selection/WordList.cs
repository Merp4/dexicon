using System.Buffers;
using System.Globalization;

namespace Dexicon.Core.Selection;

/// <summary>Where one entry of a <see cref="WordList"/> was found in a text.</summary>
/// <param name="Entry">The entry as it was written.</param>
public readonly record struct Mention(int Start, int Length, string Entry);

/// <summary>
/// Words and phrases to find in a text as whole words, ignoring case. An entry also finds its plural in "s" or "es",
/// and one that ends in <c>*</c> finds every ending. A space in a phrase matches any white space, because a phrase in
/// a PDF is often split over two lines.
///
/// A new capital letter starts a word, so "sql" is found in "MySQLNotes" and "PostgreSQL". It is not found in "nosqlite".
/// </summary>
public sealed class WordList
{
    private readonly Entry[] _entries;
    private readonly SearchValues<string> _starts;

    /// <param name="Tokens">The entry split at its spaces, without the asterisk.</param>
    private sealed record Entry(string Written, string[] Tokens, bool AnyEnding);

    private WordList(Entry[] entries)
    {
        // Longest first, so "sql server" is what is found where both it and "sql" are listed.
        _entries = [.. entries.OrderByDescending(e => e.Written.Length)];
        _starts = SearchValues.Create([.. _entries.Select(e => e.Tokens[0]).Distinct(StringComparer.OrdinalIgnoreCase)],
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether an entry has something to find: "*" alone does not.</summary>
    public static bool IsUsable(string entry) => TokensOf(entry, out _).Length > 0;

    /// <param name="entries">At least one, each of them usable.</param>
    public static WordList Of(IEnumerable<string> entries) =>
        new([.. entries.Select(e => new Entry(e, TokensOf(e, out var anyEnding), anyEnding))]);

    public bool IsIn(string text) => Find(text).Any();

    /// <summary>Every place an entry is found, in order. Two entries found at one place are one mention.</summary>
    public IEnumerable<Mention> Find(string text)
    {
        var at = 0;
        while (at < text.Length)
        {
            var next = text.AsSpan(at).IndexOfAny(_starts);
            if (next < 0) yield break;

            at += next;
            if (MatchAt(text, at) is { } mention)
            {
                yield return mention;
                at += mention.Length;
            }
            else at++;
        }
    }

    private static string[] TokensOf(string entry, out bool anyEnding)
    {
        var trimmed = entry.Trim();
        anyEnding = trimmed.EndsWith('*');
        return (anyEnding ? trimmed[..^1] : trimmed).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    }

    private Mention? MatchAt(string text, int start)
    {
        if (!StartsWord(text, start)) return null;

        foreach (var entry in _entries)
            if (EndOf(entry, text, start) is { } end)
                return new Mention(start, end - start, entry.Written);

        return null;
    }

    private static int? EndOf(Entry entry, string text, int start)
    {
        var at = start;
        for (var i = 0; i < entry.Tokens.Length; i++)
        {
            if (i > 0)
            {
                var gap = at;
                while (at < text.Length && char.IsWhiteSpace(text[at])) at++;
                if (at == gap) return null;
            }

            var token = entry.Tokens[i];
            if (!text.AsSpan(at).StartsWith(token, StringComparison.OrdinalIgnoreCase)) return null;
            at += token.Length;
        }

        if (entry.AnyEnding)
        {
            while (!StartsWord(text, at)) at++;
            return at;
        }

        if (StartsWord(text, at)) return at;

        foreach (var plural in Plurals)
            if (text.AsSpan(at).StartsWith(plural, StringComparison.OrdinalIgnoreCase) && StartsWord(text, at + plural.Length))
                return at + plural.Length;

        return null;
    }

    private static readonly string[] Plurals = ["s", "es"];

    /// <summary>Whether the characters either side of a position are in different words. True at the ends of the text.</summary>
    private static bool StartsWord(string text, int at)
    {
        if (at <= 0 || at >= text.Length) return true;

        var (before, after) = (text[at - 1], text[at]);
        if (!IsWordCharacter(before) || !IsWordCharacter(after)) return true;

        // Thai, Chinese, Japanese and others are written without spaces, so there is no edge to look for.
        if (IsWrittenWithoutSpaces(before) || IsWrittenWithoutSpaces(after)) return true;

        return char.IsUpper(after)
               && (char.IsLower(before) || (char.IsUpper(before) && at + 1 < text.Length && char.IsLower(text[at + 1])));
    }

    // A combining accent or vowel sign belongs to the letter before it.
    private static bool IsWordCharacter(char c) =>
        char.IsLetterOrDigit(c) || char.GetUnicodeCategory(c)
            is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    private static bool IsWrittenWithoutSpaces(char c) =>
        c is >= '\u0E00' and <= '\u0EFF'      // Thai and Lao
            or >= '\u1000' and <= '\u109F'    // Burmese
            or >= '\u1780' and <= '\u17FF'    // Khmer
            or >= '\u3040' and <= '\u30FF'    // Japanese kana
            or >= '\u3400' and <= '\u9FFF'    // Chinese characters
            or >= '\uAC00' and <= '\uD7AF';   // Korean, whose endings join the word
}
