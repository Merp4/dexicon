using System.Text;

namespace Dexicon.Core.Selection;

/// <summary>Part of a document to judge it by.</summary>
/// <param name="Text">On one line. Empty when the document has no text.</param>
/// <param name="Marks">Where <paramref name="Text"/> has the words the rules look for.</param>
/// <param name="FromStart">It is the start of the document, because the document has none of those words.</param>
/// <param name="Words">How often the whole document has the five it has most often, that one first.</param>
/// <param name="WordCount">About how many words the whole document has.</param>
public sealed record Excerpt(
    string Text, IReadOnlyList<ExcerptMark> Marks, bool FromStart, IReadOnlyList<ExcerptWord> Words, int WordCount)
{
    public const int Length = 320;

    /// <summary>Mentions after this many are not counted, so a pattern that matches everywhere cannot fill memory.</summary>
    public const int MaxMentions = 20_000;

    private const int LeadIn = 60;
    private const int MaxWords = 5;

    /// <summary>The part of a text with the most different words in it and then the most mentions, or its start when it has none.</summary>
    /// <param name="mentions">In the order they stand in the text.</param>
    public static Excerpt Of(string text, IEnumerable<Mention> mentions)
    {
        var found = mentions.Take(MaxMentions).ToList();
        var words = found.GroupBy(m => m.Entry, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ExcerptWord(g.Key, g.Count()))
            .OrderByDescending(w => w.Count).ThenBy(w => w.Word, StringComparer.OrdinalIgnoreCase)
            .Take(MaxWords).ToList();

        var start = found.Count == 0 ? 0 : StartOfWord(text, Math.Max(0, Densest(found) - LeadIn));
        var (line, marks) = OneLine(text, start, found);
        return new Excerpt(line, marks, found.Count == 0, words,
            (int)Math.Round(text.Length / SelectionRules.CharactersPerWord));
    }

    private static int Densest(List<Mention> found)
    {
        var (best, bestScore) = (found[0].Start, (Different: 0, Mentions: 0));
        var inside = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var end = 0;

        for (var i = 0; i < found.Count; i++)
        {
            for (; end < found.Count && found[end].Start < found[i].Start + Length - LeadIn; end++)
                inside[found[end].Entry] = inside.GetValueOrDefault(found[end].Entry) + 1;

            var score = (inside.Count, end - i);
            if (score.CompareTo(bestScore) > 0) (best, bestScore) = (found[i].Start, score);

            if (--inside[found[i].Entry] == 0) inside.Remove(found[i].Entry);
        }

        return best;
    }

    private static int StartOfWord(string text, int at)
    {
        if (at == 0) return 0;
        for (var i = at; i < at + LeadIn / 2 && i < text.Length; i++)
            if (char.IsWhiteSpace(text[i])) return i + 1;
        // Not between the two halves of a surrogate pair.
        return char.IsLowSurrogate(text[at]) ? at + 1 : at;
    }

    /// <summary>Copies from a position with each run of white space and control characters as one space.</summary>
    private static (string Text, List<ExcerptMark> Marks) OneLine(string text, int start, List<Mention> found)
    {
        var line = new StringBuilder(Length);
        var marks = new List<ExcerptMark>();
        var next = found.FindIndex(m => m.Start >= start);
        var (from, until) = (-1, -1);

        for (var i = start; i < text.Length && line.Length < Length; i++)
        {
            if (i == until) Close();
            if (next >= 0 && next < found.Count && found[next].Start == i)
            {
                Close();
                (from, until) = (line.Length, i + found[next].Length);
                next = Following(next, i);
            }

            if (!char.IsWhiteSpace(text[i]) && !char.IsControl(text[i])) line.Append(text[i]);
            else if (line.Length > 0 && line[^1] != ' ') line.Append(' ');
        }

        // The end can also fall between the two halves of a pair. Cut before the last mark is closed, which measures the line.
        if (line.Length > 0 && char.IsHighSurrogate(line[^1])) line.Length--;
        Close();
        return (line.ToString(), marks);

        void Close()
        {
            if (from >= 0 && line.Length > from) marks.Add(new ExcerptMark(from, line.Length - from));
            from = -1;
        }

        // A pattern's match can overlap a word's.
        int Following(int current, int at)
        {
            while (++current < found.Count && found[current].Start <= at) { }
            return current;
        }
    }
}

public sealed record ExcerptMark(int Start, int Length);

public sealed record ExcerptWord(string Word, int Count);
