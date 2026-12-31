using System.Text;
using System.Text.RegularExpressions;
using Dexicon.Core.Extraction;

namespace Dexicon.Core.Search;

/// <summary>
/// What a result costs the agent reading it, and whether the same title fills the page.
///
/// Measured over eight questions against a 95-book library, five results each: a search
/// returned a mean of 40,797 characters, about 10,200 tokens. The chunk is the unit that
/// was embedded, and at 2,065 tokens it is the right size for retrieval and far too large
/// to hand back whole. An agent with a 200k window could afford twenty searches.
///
/// Two separate problems, and measurement said which is which:
///
///   truncating each hit to 1,500 chars   40,797 -> 7,500 chars   18% of the cost
///   dropping repeated text                40,797 -> 40,716       99.8%
///   one hit per book                      40,797 -> 38,629       95%
///
/// So length is the cost and duplication is not: dropping a duplicate only promotes
/// another chunk of the same size. Duplication is still worth fixing, because a library
/// holding each title as PDF and EPUB spent 2 of every 5 slots on a book it had already
/// returned, but it is a quality fix and is counted as one.
/// </summary>
public static class SearchPresentation
{
    /// <summary>
    /// A preview centred on what matched, rather than the head of the chunk.
    ///
    /// Head truncation was the obvious implementation and it loses the answer. Measured on
    /// the same corpus, with a 1,500-character window: for 12% of hits the FIRST matching
    /// term already sat past it, so the preview would have carried none of what the query
    /// matched, and only 25% of hits had all their matching terms inside it. Matches sit at
    /// 0.10 of the chunk at the median and 0.56 at the 90th percentile.
    ///
    /// Cut on line boundaries, because a chunk of prose cut mid-sentence reads as damage,
    /// and an elision is marked so a reader can tell a window from a whole chunk.
    /// </summary>
    /// <param name="text">The chunk as it was indexed.</param>
    /// <param name="query">The query, used only to find where to centre.</param>
    /// <param name="maxChars">The budget. Non-positive returns the text unchanged.</param>
    /// <param name="phrase">
    /// A phrase the chunk was kept for containing. When it is found, the window is centred on
    /// its first occurrence rather than on the densest run of query terms, which can be
    /// elsewhere in the chunk and would leave the reason the hit was returned out of it.
    /// </param>
    public static string Window(string text, string query, int maxChars, SearchPhrase? phrase = null)
    {
        if (maxChars <= 0 || string.IsNullOrEmpty(text) || text.Length <= maxChars) return text;

        var lines = text.Split('\n');

        // Where each line starts, so a character offset can be mapped back to a line.
        var starts = new int[lines.Length];
        for (int i = 1, at = 0; i < lines.Length; i++)
        {
            at += lines[i - 1].Length + 1;
            starts[i] = at;
        }

        int centre;
        int line;
        var lastLine = -1;
        if (phrase is not null && phrase.TryFind(text, out var phraseAt, out var phraseLength))
        {
            // The occurrence can wrap across lines, so every line it touches is kept.
            centre = phraseAt + phraseLength / 2;
            line = LineAt(starts, phraseAt);
            lastLine = LineAt(starts, phraseAt + phraseLength - 1);
        }
        else
        {
            centre = BestOffset(text, query);
            line = LineAt(starts, centre);
        }

        // Grow outwards from the line the match is on, taking whichever neighbour is
        // cheaper, so the window keeps the match roughly central without spending its
        // whole budget on one very long line.
        var lo = line;
        var hi = Math.Max(line, lastLine);
        var used = 0;
        for (var i = lo; i <= hi; i++) used += lines[i].Length + 1;

        while (used < maxChars)
        {
            var canUp = lo > 0;
            var canDown = hi < lines.Length - 1;
            if (!canUp && !canDown) break;

            var upCost = canUp ? lines[lo - 1].Length + 1 : int.MaxValue;
            var downCost = canDown ? lines[hi + 1].Length + 1 : int.MaxValue;
            var takeUp = upCost <= downCost;
            var cost = takeUp ? upCost : downCost;

            if (used + cost > maxChars) break;
            used += cost;
            if (takeUp) lo--; else hi++;
        }

        var sb = new StringBuilder();
        if (lo > 0) sb.Append("…\n");
        for (var i = lo; i <= hi; i++)
        {
            sb.Append(lines[i]);
            if (i < hi) sb.Append('\n');
        }
        if (hi < lines.Length - 1) sb.Append("\n…");

        var window = sb.ToString();

        // One line longer than the whole budget is the case the loop above cannot serve.
        // Cut it, rather than return a "preview" that costs more than the chunk did.
        return window.Length <= maxChars + 4 ? window : HardCut(text, centre, maxChars);
    }

    /// <summary>
    /// Where in the text to centre. The densest run of query terms, so a passage using
    /// several of them beats an early incidental mention of one; the start of the text when
    /// nothing matches, which is the semantic-only case where there is no term to find.
    /// </summary>
    private static int BestOffset(string text, string query)
    {
        var terms = Terms(query);
        if (terms.Count == 0) return 0;

        var hits = new List<int>();
        foreach (var t in terms)
        {
            var at = 0;
            while ((at = text.IndexOf(t, at, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                hits.Add(at);
                at += t.Length;
                if (hits.Count > 512) break;   // a common word in a long chunk
            }
        }

        if (hits.Count == 0) return 0;
        hits.Sort();

        // The window that contains the most matches, over a span the size of a preview.
        const int span = 1500;
        int best = hits[0], bestCount = 0, j = 0;
        for (var i = 0; i < hits.Count; i++)
        {
            while (j < hits.Count && hits[j] - hits[i] <= span) j++;
            if (j - i > bestCount)
            {
                bestCount = j - i;
                best = (hits[i] + hits[j - 1]) / 2;
            }
        }

        return best;
    }

    private static readonly HashSet<string> Stop = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "a", "an", "and", "or", "of", "to", "in", "is", "are", "you", "your", "it",
        "for", "on", "with", "when", "how", "what", "do", "does", "should", "not", "that",
        "this", "be", "by", "as", "at", "from", "can", "has", "have", "its", "into", "if",
        "than", "then", "there", "they", "we", "will", "would", "about", "between", "use",
    };

    private static List<string> Terms(string query) =>
        Regex.Matches(query, @"\w+")
            .Select(m => m.Value)
            .Where(w => w.Length > 3 && !Stop.Contains(w))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static int LineAt(int[] starts, int offset)
    {
        var lo = 0;
        var hi = starts.Length - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (starts[mid] <= offset) lo = mid; else hi = mid - 1;
        }
        return lo;
    }

    /// <summary>A chunk with no usable line breaks near the match: cut on characters.</summary>
    private static string HardCut(string text, int centre, int maxChars)
    {
        var start = Math.Clamp(centre - maxChars / 2, 0, Math.Max(0, text.Length - maxChars));
        var slice = text.Substring(start, Math.Min(maxChars, text.Length - start));

        return (start > 0 ? "…" : string.Empty) + slice
            + (start + slice.Length < text.Length ? "…" : string.Empty);
    }

    /// <summary>
    /// One hit per title, keeping the best-scoring, and one hit per identical text.
    ///
    /// A library holding each book as PDF and EPUB returns the same title twice, and a
    /// measured 3.0 distinct books per 5 results. The two copies are not redundant on disk
    /// (they are how the two extractors get compared), but returning both to one question
    /// spends a slot on a book the reader already has.
    ///
    /// A file copied into other folders has a different title in each, so copies are matched by their text instead. A
    /// hit whose text is the text of a kept hit is listed on that hit in <see cref="SearchHit.SameTextAt"/>. A copy's
    /// other passages are dropped too: a hit is dropped, without being listed, when a kept title has its text among its
    /// candidates and the hit's own title has the text that kept title is shown with. Both conditions are about the same
    /// kept title. Otherwise a file would lose its best passage because one kept file has it somewhere unshown and
    /// another is shown with a licence header it shares. In both cases the dropped hit's title stays open, so a file
    /// that shares one passage can still be returned for another.
    ///
    /// Hits are assumed already ordered by score, so the first of a title is its best.
    /// </summary>
    public static IReadOnlyList<SearchHit> DistinctByTitle(IEnumerable<SearchHit> hits, int limit)
    {
        var ranked = hits.ToList();

        // Every passage of each title, and not only the ones ranked so far: copies of one file can score the same, so
        // a copy's second passage can be ranked ahead of the original's.
        var passages = ranked.ToLookup(TitleKey, TextKey, StringComparer.OrdinalIgnoreCase);

        var titles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var shown = new Dictionary<string, SearchHit>(StringComparer.Ordinal);
        // For each passage of a kept title, the texts those titles are shown with.
        var held = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var copies = new Dictionary<SearchHit, List<(string Title, TextLocation Place)>>(ReferenceEqualityComparer.Instance);
        var kept = new List<SearchHit>();

        foreach (var hit in ranked)
        {
            var title = TitleKey(hit);
            if (titles.Contains(title)) continue;

            var text = TextKey(hit);
            if (shown.TryGetValue(text, out var original))
            {
                if (!copies.TryGetValue(original, out var places)) copies[original] = places = [];
                if (!places.Any(c => string.Equals(c.Title, title, StringComparison.OrdinalIgnoreCase)))
                {
                    places.Add((title, new TextLocation(
                        hit.CorpusId, hit.CorpusName, hit.SourceId, hit.SourceRoot, hit.FilePath, hit.Location,
                        hit.StartLine, hit.EndLine)));
                }
                continue;
            }

            // Past the limit the walk goes on, to finish listing the copies of the hits that are kept.
            if (kept.Count >= limit || (held.TryGetValue(text, out var holders) && holders.Any(passages[title].Contains))) continue;

            titles.Add(title);
            kept.Add(hit);
            shown[text] = hit;
            foreach (var passage in passages[title].Distinct(StringComparer.Ordinal))
            {
                if (!held.TryGetValue(passage, out var of)) held[passage] = of = [];
                of.Add(text);
            }
        }

        foreach (var hit in kept)
        {
            // A file that was later returned for a passage of its own is left in the list: it does hold this text.
            hit.SameTextAt = copies.TryGetValue(hit, out var places) ? [.. places.Select(c => c.Place)] : null;
        }

        return kept;
    }

    /// <summary>The text two hits are compared by. Line endings are ignored, so a CRLF copy of an LF file is a copy.</summary>
    internal static string TextKey(SearchHit hit) => hit.Content.ReplaceLineEndings("\n");

    /// <summary>
    /// What makes two hits the same document. The source root is part of it: a file path is
    /// relative to its source, so two sources holding "Installation Guide.pdf" are two
    /// different books, and collapsing them would hide one behind the other.
    ///
    /// The extension is dropped only for a format that <see cref="ExtractorRegistry"/> extracts by
    /// extension (PDF, DOCX, PPTX, EPUB, HTML, notebook), so one title held in two of those formats is one
    /// document. Any other file keeps its extension: <c>run.ps1</c> and <c>run.sh</c>, or
    /// <c>Button.tsx</c> and <c>Button.css</c>, are two documents. In one instance's catalogue of
    /// 36,254 indexed files on 2026-12-24, 137 groups of files shared a source, folder and stem: 99
    /// held no extracted document format (<c>.c</c> and <c>.h</c> in 33 of them) and are now separate
    /// results, 38 held only document formats and still collapse, and none mixed the two.
    /// </summary>
    internal static string TitleKey(SearchHit hit)
    {
        var name = hit.FilePath.Replace('\\', '/');
        var slash = name.LastIndexOf('/');
        var dir = slash < 0 ? string.Empty : name[..(slash + 1)];
        var file = slash < 0 ? name : name[(slash + 1)..];

        var dot = file.LastIndexOf('.');
        if (dot > 0 && ExtractorRegistry.For(file) is not null) file = file[..dot];

        if (hit.SourceRoot is not { } root) return $"{hit.SourceId}\0{dir}{file}";

        // The path from the workspace root, so that one file indexed through two overlapping sources has one key.
        var folder = root.Replace('\\', '/').Trim('/');
        return folder.Length == 0 ? $"{dir}{file}" : $"{folder}/{dir}{file}";
    }
}
