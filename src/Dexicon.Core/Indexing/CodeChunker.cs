using System.Text;
using System.Text.RegularExpressions;
using Dexicon.Core.Extraction;

namespace Dexicon.Core.Indexing;

public sealed record TextChunk
{
    /// <summary>The verbatim text, exactly as it appears in the file.</summary>
    public required string Content { get; init; }

    /// <summary>
    /// What gets EMBEDDED, which is not always what gets stored. With heading context
    /// enabled a chunk is embedded with its heading trail prepended, so its vector knows
    /// which section it came from, while <see cref="Content"/> stays verbatim.
    ///
    /// Keeping them apart matters: Content is what search returns, what get_context
    /// stitches, and what a resource read reconstructs a file from. Prepending to it
    /// would put invented lines into a file that reconstructs byte-identically today.
    /// </summary>
    public string EmbedText { get; init; } = string.Empty;

    public int StartLine { get; init; }
    public int EndLine { get; init; }

    /// <summary>
    /// For a document whose extraction named sections, such as a git-history commit, the name of the section
    /// that holds the chunk; no chunk straddles two. Otherwise, for Markdown, the innermost heading in effect at
    /// <see cref="StartLine"/>: null above the first heading, and a chunk that opens with overlap carried from
    /// the section before it takes that section's heading. Null for other formats, whose section is the
    /// page, slide or chapter label that the indexer looks up for the same line.
    /// </summary>
    public string? Section { get; init; }
    public IReadOnlyList<string> Symbols { get; init; } = [];
    public int Index { get; init; }
}

/// <summary>
/// How one chunk set cuts text. Grouped into a record rather than passed positionally, because the set of knobs grows and a call site reading
/// <c>(256, 32, "blank-line", null, false, true, true)</c> tells a reader nothing.
/// </summary>
public sealed record ChunkOptions
{
    public int ChunkSizeTokens { get; init; } = 256;

    /// <summary>
    /// Characters per token for the model this text will be embedded with, measured by
    /// the probe. Defaults to <see cref="CodeChunker.CharsPerToken"/>, which is what an
    /// unmeasured model gets and what every caller got before the ratio was measured.
    ///
    /// The conversion has to use the model's own number. On embeddinggemma the measured
    /// ratio is 3.8 and the constant is 4, so a 2,065-token budget asked for 8,260
    /// characters where the model reads 2,174 tokens of them against a 2,048-token
    /// context: the chunker was over by 5% before any text was looked at.
    /// </summary>
    public double CharsPerToken { get; init; } = CodeChunker.CharsPerToken;
    public int OverlapTokens { get; init; } = 32;
    public string BoundaryMode { get; init; } = "language-aware";
    public string? CustomBoundaryPattern { get; init; }

    /// <summary>Prefer the document's own units (page, chapter, slide) as split points.</summary>
    public bool UnitAware { get; init; }

    /// <summary>Cut at a sentence rather than a word when splitting an over-long line.</summary>
    public bool SentenceAware { get; init; }

    /// <summary>Embed each chunk with its heading trail prepended.</summary>
    public bool HeadingContext { get; init; }
}

/// <summary>
/// Line-accumulating chunker. Splits a line only when it is longer than the whole budget
/// (every piece keeps that line's number), so every chunk carries an exact
/// <c>start_line</c>/<c>end_line</c> and a result is directly openable in an editor.
///
/// With <c>language-aware</c> the accumulator fills to the budget and then backs up to
/// the last member boundary in the buffer (see <c>ChunkLines</c>), so a chunk holds whole
/// members where they fit and a method stays with its signature.
/// </summary>
public static class CodeChunker
{
    /// <summary>
    /// Four characters per token. Approximate on purpose: exact tokenization means
    /// shipping and versioning a tokenizer per embedding model, and chunk size is a
    /// target rather than a contract. See docs/04-ingestion.md.
    /// </summary>
    public const int CharsPerToken = 4;

    /// <summary>
    /// The share of a model's context a chunk is allowed to aim at. The rest is margin.
    ///
    /// Everything upstream of this is an estimate: the characters-per-token ratio is
    /// measured on samples, and a chunk denser than its sample overflows. Aiming at the
    /// whole context leaves that error nowhere to go, so it lands as truncation. Sizing a
    /// corpus at exactly its model's 2,048 tokens still truncated about 1.5% of chunks,
    /// with the dense files doing it even at the reduced budgets their own density earned.
    ///
    /// 0.9 rather than a guess: on a 96-book library a chunk size of 1,870 tokens retrieved
    /// indistinguishably from 2,065, so the top of the flat region is about 91% of this
    /// model's context and the margin is free. Two thirds was the previous answer and is
    /// not free: 1,365 tokens retrieved measurably worse.
    /// </summary>
    public const double ContextShare = 0.9;

    /// <summary>
    /// The most tokens a chunk should aim at, given what the model will read. At least one,
    /// so a model reporting a tiny context cannot produce a budget of zero.
    /// </summary>
    public static int UsableContext(int contextTokens) =>
        Math.Max(1, (int)(contextTokens * ContextShare));

    /// <summary>The smallest chunk size, in tokens, that a chunk set accepts.</summary>
    public const int MinChunkTokens = 64;

    /// <summary>
    /// The largest chunk size, in tokens, that a chunk set accepts. A model with a longer context is
    /// recommended this much, because anything over it is refused when the set is made.
    /// </summary>
    public const int MaxChunkTokens = 8192;

    /// <summary>
    /// A recommended chunk size held to the range a chunk set accepts: never over <see cref="MaxChunkTokens"/>
    /// and never under <see cref="MinChunkTokens"/>, so a model with a very small context is not recommended
    /// a size the set would refuse.
    /// </summary>
    public static int WithinChunkRange(int tokens) => Math.Clamp(tokens, MinChunkTokens, MaxChunkTokens);

    /// <summary>
    /// Bumped whenever chunking OUTPUT changes for the same input and settings. Part of
    /// the chunking fingerprint, so a corpus re-chunks itself after an algorithm change.
    ///
    /// Without it, the fingerprint says "same bytes, same settings, nothing to do" and a
    /// corpus keeps chunks from a chunker that no longer exists, indefinitely, because an
    /// incremental refresh exists to skip unchanged files. The same reasoning
    /// as the extractor version, applied one stage later in the pipeline.
    ///
    /// 2: size decides WHEN to split and a boundary decides WHERE (chunk size used to be
    ///    dead configuration); a line longer than the whole budget is now split.
    /// 3: the meaning-preserving strategies: heading context, unit-aware boundaries,
    ///    sentence-aware splitting. Only the sets that enable one are affected, but the
    ///    fingerprint cannot tell "off" from "on but implemented differently", and a set
    ///    built against the first cut of these would otherwise keep those chunks forever.
    /// 4: a boundary is only used as a split point when it leaves a chunk worth having.
    ///    Text with a boundary early and then a long stretch without one produced chunks
    ///    a few hundred characters long, one line apart, by the thousand.
    /// 5: the token-to-character conversion uses the model's measured ratio rather than
    ///    a flat 4, and a chunk size above the model's context is clamped to it, so a
    ///    chunk is no longer larger than the model that has to read it.
    /// 6: the ratio is measured per file as well as per model, so a file denser than the
    ///    model's average is chunked to its own density instead of overflowing.
    /// 7: a chunk aims at 90% of the model's context rather than all of it, so an error in
    ///    the ratio has somewhere to go other than the model's truncation.
    /// 8: per-file density measurement is gone, so a file is cut to the set's ratio and
    ///    the model's refusal corrects it. Nothing else records that: the per-file ratio
    ///    narrowed the cut but was computed after the fingerprint and never entered it,
    ///    so without this bump every file measured denser than its model's average, which
    ///    was most of them, would keep chunks no code path can produce any more. Heading
    ///    context also reaches a stored vector for the first time, which moves the
    ///    vectors of any set that enables it.
    /// </summary>
    public const int Version = 8;

    /// <summary>
    /// Bumped when the chunks of Markdown files change and the chunks of every other format
    /// do not. It enters the fingerprint of a Markdown file only (see <see cref="VersionFor"/>),
    /// so the bump re-chunks and re-embeds Markdown files and leaves the rest of every corpus
    /// alone. A change to any other format, or to all of them, bumps <see cref="Version"/>.
    ///
    /// 1: <see cref="TextChunk.Section"/> is the heading in effect at the chunk's first line,
    ///    where it had been the heading the scan had reached by the time the chunk was emitted.
    ///    Boundaries and vectors do not move, so the stored chunks differ only in that payload
    ///    field. The vector store has no payload-only update, so the file is embedded again.
    ///    See D-44 in docs/decisions.md for what that costs against a bump of <see cref="Version"/>.
    /// </summary>
    public const int MarkdownVersion = 1;

    /// <summary>
    /// Bumped when the indexed text of notebooks changes. It enters the fingerprint of an <c>.ipynb</c>
    /// file only, so a notebook an earlier release indexed as raw JSON is read again at the next refresh.
    /// </summary>
    public const int NotebookVersion = 1;

    /// <summary>
    /// The chunker version a file is chunked under, as it enters the chunking fingerprint:
    /// <see cref="Version"/> alone for most files, and <see cref="Version"/> with
    /// <see cref="MarkdownVersion"/> for Markdown. A file that is not Markdown keeps the
    /// string it had before <see cref="MarkdownVersion"/> existed, so its fingerprint did not
    /// change and it is not chunked again.
    /// </summary>
    public static string VersionFor(string relativePath) =>
        IsMarkdown(LanguageMap.Detect(relativePath)) ? $"{Version}.md{MarkdownVersion}"
        : relativePath.EndsWith(".ipynb", StringComparison.OrdinalIgnoreCase) ? $"{Version}.nb{NotebookVersion}"
        : $"{Version}";

    private static bool IsMarkdown(string language) => string.Equals(language, "markdown", StringComparison.Ordinal);

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(500);

    /// <summary>Convenience overload for the common case and for tests.</summary>
    public static IReadOnlyList<TextChunk> Chunk(
        string relativePath,
        string content,
        int chunkSizeTokens = 256,
        int overlapTokens = 32,
        string boundaryMode = "language-aware",
        string? customBoundaryPattern = null) =>
        Chunk(relativePath, content, new ChunkOptions
        {
            ChunkSizeTokens = chunkSizeTokens,
            OverlapTokens = overlapTokens,
            BoundaryMode = boundaryMode,
            CustomBoundaryPattern = customBoundaryPattern,
        });

    /// <param name="extracted">
    /// The extraction result, when there is one. Only used for <see cref="ChunkOptions.UnitAware"/>:
    /// its unit offsets become split points, so a chunk does not straddle two chapters.
    /// </param>
    public static IReadOnlyList<TextChunk> Chunk(
        string relativePath,
        string content,
        ChunkOptions options,
        ExtractedText? extracted = null)
    {
        if (string.IsNullOrWhiteSpace(content)) return [];
        if (options.OverlapTokens >= options.ChunkSizeTokens)
            throw new ArgumentException(
                $"overlap ({options.OverlapTokens}) must be smaller than chunk size ({options.ChunkSizeTokens}).");

        var language = LanguageMap.Detect(relativePath);
        var lines = SplitLines(content);
        var maxChars = (int)(options.ChunkSizeTokens * options.CharsPerToken);
        var overlapChars = (int)(options.OverlapTokens * options.CharsPerToken);

        var boundaries = ResolveBoundaries(
            options.BoundaryMode, language, options.CustomBoundaryPattern, lines).ToHashSet();

        // A document's own units are the strongest boundary it has, and they are the one
        // kind that FORCES a split rather than merely offering a place for one.
        //
        // Everywhere else the chunker's rule is "size decides when, a boundary decides
        // where", which is right for prose and unsuitable here: a chapter shorter than the
        // budget would simply be swallowed into the next one, and asking for chapter-
        // aligned chunks would produce chunks spanning three chapters. A chunk that
        // straddles two chapters is the thing this setting exists to prevent.
        //
        // The cost is honest and is the caller's choice: a document of very short pages
        // yields short chunks, because that is what page-aligned chunking means.
        var unitBoundaries = options.UnitAware && extracted is { Units.Count: > 0 }
            ? UnitBoundaryLines(extracted, content).ToHashSet()
            : [];

        // A named section also forces a split, and unlike a unit it does not depend on the set's settings:
        // a chunk that held the message and the diff of a commit could not be searched as either. Each
        // section starts a chunk and no overlap is carried across it, as for a unit, and its name is the
        // section of the chunks in it.
        var sections = extracted?.Sections is { Count: > 0 } named
            ? LabelLines(named, content, lines.Length, unitBoundaries)
            : null;

        foreach (var line in unitBoundaries) boundaries.Add(line);

        var symbolPattern = LanguageMap.SymbolPattern(language);

        // Resolved per LINE, up front, and read at the line a chunk STARTS on, for the
        // section label as well as the trail. Reading a running cursor at the moment a
        // chunk was emitted looked equivalent and was not: the accumulator fills PAST a
        // boundary before backing up to it, so the cursor is always ahead of the chunk
        // being flushed, and the overlap rewind moves the next chunk's start back without
        // winding back the heading the scan had reached. A chunk from the "Point payload" section came out labelled
        // with a heading from further down the file, which is worse than no label, because
        // retrieval then places it under a section it is not in. docs/04-ingestion.md has
        // the measurement.
        var headings = IsMarkdown(language) ? ResolveHeadings(lines, options.HeadingContext) : null;

        var chunks = new List<TextChunk>();
        var index = 0;

        foreach (var c in ChunkLines(lines, boundaries, unitBoundaries, maxChars, overlapChars, symbolPattern,
                     options, headings, sections))
            chunks.Add(c with { Index = index++ });

        return chunks;
    }

    /// <summary>
    /// The heading in effect at each line of a Markdown file, resolved in one pass.
    /// </summary>
    /// <param name="withTrails">
    /// Also build the heading path at each line, such as "Data model &gt; Point payload". A deeper
    /// heading replaces its peers and discards everything below it, so a stale h3 cannot
    /// trail along underneath the next h2. Skipped when heading context is off, because it
    /// allocates a string per line.
    /// </param>
    /// <returns>
    /// <c>Headings</c> is the innermost heading at each line, null above the first. <c>Trails</c>
    /// is the whole path, or null when <paramref name="withTrails"/> is false.
    /// </returns>
    private static LineHeadings ResolveHeadings(string[] lines, bool withTrails)
    {
        var headings = new string?[lines.Length];
        var trails = withTrails ? new string?[lines.Length] : null;
        var stack = new string?[7];
        string? current = null;
        var inFence = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];

            if (IsFenceDelimiter(line)) inFence = !inFence;
            else if (!inFence && TryReadHeading(line, out var heading, out var level))
            {
                stack[level] = heading;
                for (var deeper = level + 1; deeper < stack.Length; deeper++) stack[deeper] = null;
                current = heading;
            }

            headings[i] = current;

            if (trails is null) continue;
            var parts = stack.Where(h => !string.IsNullOrEmpty(h)).ToList();
            trails[i] = parts.Count == 0 ? null : string.Join(" > ", parts);
        }

        return new LineHeadings(headings, trails);
    }

    /// <summary>The heading and heading path in effect at each line, as <see cref="ResolveHeadings"/> resolved them.</summary>
    private sealed record LineHeadings(string?[] Headings, string?[]? Trails)
    {
        public string? HeadingAt(int line) => line >= 0 && line < Headings.Length ? Headings[line] : null;

        public string? TrailAt(int line) => Trails is not null && line >= 0 && line < Trails.Length ? Trails[line] : null;
    }

    /// <summary>
    /// The name of the section each line is in, or null above the first section, and the line each
    /// section starts at added to <paramref name="starts"/>.
    ///
    /// Offsets are characters of the text as extracted, and lines are as <see cref="SplitLines"/> breaks
    /// them: a line feed, a carriage return and line feed as one break, and a lone carriage return. Counting
    /// line feeds alone would put a section one line early for every lone carriage return before it. A
    /// section whose offset is inside a line starts at that line, and one past the end of the text is left out.
    /// </summary>
    private static string?[] LabelLines(
        IReadOnlyList<ExtractedSection> sections, string content, int lineCount, HashSet<int> starts)
    {
        var labels = new string?[lineCount];
        var ordered = sections.Where(s => s.StartOffset >= 0 && s.StartOffset < content.Length)
                              .OrderBy(s => s.StartOffset).ToList();
        var next = 0;
        var line = 0;
        var current = (string?)null;

        for (var i = 0; i < content.Length && line < lineCount; i++)
        {
            while (next < ordered.Count && ordered[next].StartOffset == i)
            {
                current = ordered[next++].Name;
                starts.Add(line);
            }

            labels[line] = current;

            // A break ends the line. A carriage return before a line feed is half of the break the line
            // feed completes.
            if (content[i] == '\n' || (content[i] == '\r' && (i + 1 >= content.Length || content[i + 1] != '\n')))
                line++;
        }

        return labels;
    }

    /// <summary>
    /// The 0-based line index at which each extraction unit starts. Units carry character
    /// offsets; the chunker works in lines, so they are converted once here rather than
    /// per chunk.
    /// </summary>
    private static IEnumerable<int> UnitBoundaryLines(ExtractedText extracted, string content)
    {
        var offsets = extracted.Units
            .Select(u => u.StartOffset)
            .Where(o => o > 0 && o <= content.Length)
            .OrderBy(o => o)
            .ToList();

        if (offsets.Count == 0) yield break;

        var line = 0;
        var next = 0;

        for (var i = 0; i < content.Length && next < offsets.Count; i++)
        {
            while (next < offsets.Count && offsets[next] == i)
            {
                yield return line;
                next++;
            }
            if (content[i] == '\n') line++;
        }
    }

    /// <summary>
    /// Size decides WHEN to split; a boundary decides WHERE.
    ///
    /// This used to split at every boundary, which made <c>chunkSize</c> dead
    /// configuration in every mode but <c>none</c>: blank-line mode on prose produced
    /// one chunk per paragraph, measured at a 252-character mean against a 3072
    /// character budget, and two corpora configured 768 and 256 produced byte-identical
    /// output. Chunks that small retrieve badly: there is not enough context in a
    /// paragraph to embed usefully.
    ///
    /// Now the accumulator fills to the budget and then backs up to the most recent
    /// boundary inside the buffer, so a chunk holds as many whole members or paragraphs
    /// as fit and still never ends mid-thought. Falls back to splitting at the current
    /// line when the buffer contains no boundary at all.
    /// </summary>
    /// <param name="headings">The heading and heading trail at each line, or null for a file that is not Markdown.</param>
    /// <param name="sections">The name of the section each line is in, or null when the extraction named none.</param>
    private static IEnumerable<TextChunk> ChunkLines(string[] lines, HashSet<int> boundaries,
        HashSet<int> unitBoundaries, int maxChars, int overlapChars, string? symbolPattern,
        ChunkOptions options, LineHeadings? headings, string?[]? sections)
    {
        var start = 0;
        var chars = 0;
        var lastBoundary = -1;

        // How much text had accumulated when lastBoundary was seen. Tracked rather than
        // recomputed so the check below stays O(1) per line.
        var charsAtBoundary = 0;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];

            if (boundaries.Contains(i) && i > start)
            {
                lastBoundary = i;
                charsAtBoundary = chars;
            }

            // A unit boundary ends the current chunk regardless of how little is in it.
            if (unitBoundaries.Contains(i) && i > start && chars > 0)
            {
                yield return Build(Join(lines, start, i), start, i - 1, symbolPattern, headings, sections);

                // No overlap across a unit: carrying the tail of chapter 3 into chapter 4
                // is exactly the straddling this is meant to stop.
                start = i;
                lastBoundary = -1;
                charsAtBoundary = 0;
                chars = 0;
            }

            var lineChars = line.Length + 1;

            // A single line that alone exceeds the budget. This used to be emitted whole,
            // on the reasoning that a minified file is unwieldy but not invisible. That
            // was wrong, because the embedding model truncates at its context limit
            // without reporting it. An EPUB whose extractor emitted one line per chapter produced 18
            // chunks averaging 32,000 characters: the book reported itself as indexed
            // while roughly 95% of it existed nowhere in the index.
            //
            // So the line is split. Every piece keeps this line's number, since they are
            // all on it, and a search hit still opens at the right place.
            if (chars == 0 && lineChars > maxChars)
            {
                foreach (var piece in SplitOversizeLine(line, maxChars, overlapChars, options.SentenceAware))
                    yield return Build(piece, i, i, symbolPattern, headings, sections);

                start = i + 1;
                lastBoundary = -1;
                continue;
            }

            if (chars > 0 && chars + lineChars > maxChars)
            {
                // Back up to the boundary only if it leaves a chunk worth having.
                //
                // "Size decides when, a boundary decides where" assumes a boundary is near
                // the fill point. When the last one is far behind (a blank line early,
                // then a long listing with none) backing up to it emits a fraction of a
                // chunk, and then the overlap rewind cannot go past previousStart + 1, so
                // the next chunk begins one line later and produces almost the same tiny
                // chunk again. A 458,000-character book of prose interleaved with code
                // came out as 1,051 chunks averaging 388 characters, each a one-line shift
                // of the last, where 70 chunks of ~8,000 were the intent: fifteen times
                // the vectors, the embedding cost and the storage, and a result set full
                // of near-duplicate fragments too small to carry their own context.
                //
                // The threshold is the OVERLAP, not a fraction of the budget, because the
                // overlap is what causes the stall: a chunk must be at least twice it, so
                // that after rewinding the start still advances by at least the overlap.
                //
                // Tying it to the overlap rather than to the budget also keeps deliberate
                // boundaries working. A custom pattern or a markdown heading is a request
                // to split at that point, and a set with no overlap has no stall to
                // prevent: the rule then rejects only a zero-length chunk, as intended.
                var minimumChunk = Math.Max(overlapChars * 2, 1);
                var boundaryIsWorthIt = lastBoundary > start && charsAtBoundary >= minimumChunk;
                var splitAt = boundaryIsWorthIt ? lastBoundary : i;

                yield return Build(Join(lines, start, splitAt), start, splitAt - 1, symbolPattern, headings, sections);

                // Overlap is carried by rewinding the start, not by copying text, so
                // line numbers stay exact.
                start = RewindForOverlap(lines, splitAt, start, overlapChars);
                lastBoundary = -1;
                charsAtBoundary = 0;
                chars = 0;
                i = start - 1;      // re-accumulate from the new start
                continue;
            }

            chars += lineChars;
        }

        if (start < lines.Length)
        {
            var tail = Join(lines, start, lines.Length);
            if (tail.Trim().Length > 0)
                yield return Build(tail, start, lines.Length - 1, symbolPattern, headings, sections);
        }
    }

    /// <summary>
    /// Cuts one over-long line into budget-sized pieces, preferring a word boundary near
    /// the end of each. The only case where the chunker splits within a line; it exists
    /// so that "indexed" cannot mean "the first 8,000 characters were indexed".
    /// </summary>
    private static IEnumerable<string> SplitOversizeLine(
        string line, int maxChars, int overlapChars, bool sentenceAware = false)
    {
        // How far back a cut may reach. A word gap is never far away, so an eighth of the
        // budget is plenty; a sentence end can be a whole sentence away, and with the same
        // narrow window sentence-awareness never fired: every piece still ended
        // mid-sentence, leaving a setting that costs something and does nothing.
        var maxBackup = Math.Max(1, maxChars / 8);
        var sentenceBackup = Math.Max(1, maxChars / 2);
        var pos = 0;

        while (pos < line.Length)
        {
            var end = Math.Min(pos + maxChars, line.Length);

            if (end < line.Length)
            {
                // A sentence end is a better place to cut than a word gap, because half a
                // sentence embeds as something its author never wrote. Falls back to a
                // word boundary when there is no sentence end within reach, which is the
                // usual case for code and for a single very long paragraph.
                var cut = sentenceAware ? LastSentenceEnd(line, pos, end, sentenceBackup) : -1;
                if (cut < 0) cut = line.LastIndexOf(' ', end - 1, Math.Min(end - pos, maxBackup));
                if (cut > pos) end = cut + 1;
            }

            var piece = line[pos..end].Trim();
            if (piece.Length > 0) yield return piece;

            if (end >= line.Length) yield break;

            // Overlap, as between chunks, but never at the cost of progress.
            var next = end - overlapChars;
            pos = next > pos ? next : end;
        }
    }

    /// <summary>
    /// The last sentence terminator within <paramref name="maxBackup"/> characters of
    /// <paramref name="end"/>, or -1. A terminator counts only when followed by a space,
    /// which keeps "e.g." and "3.14" from being read as the end of a thought.
    /// </summary>
    private static int LastSentenceEnd(string line, int pos, int end, int maxBackup)
    {
        var floor = Math.Max(pos, end - maxBackup);

        for (var i = end - 1; i > floor; i--)
        {
            if (line[i] is not ('.' or '!' or '?')) continue;
            if (i + 1 < line.Length && line[i + 1] != ' ') continue;
            return i + 1;   // keep the terminator with the sentence it ends
        }

        return -1;
    }

    private static string Join(string[] lines, int from, int toExclusive) =>
        string.Join('\n', lines[from..toExclusive]);

    /// <summary>Move the next chunk's start back far enough to spend the overlap budget.</summary>
    private static int RewindForOverlap(string[] lines, int splitAt, int previousStart, int overlapChars)
    {
        if (overlapChars <= 0) return splitAt;

        var taken = 0;
        var first = splitAt;
        while (first > previousStart + 1 && taken + lines[first - 1].Length + 1 <= overlapChars)
        {
            first--;
            taken += lines[first].Length + 1;
        }

        // Never rewind to where we started, or the loop makes no progress.
        return Math.Max(first, previousStart + 1);
    }

    /// <summary>
    /// A fenced block opener or closer: ``` or ~~~, optionally indented up to three
    /// spaces, optionally followed by an info string.
    /// </summary>
    internal static bool IsFenceDelimiter(string line)
    {
        var span = line.AsSpan();
        var indent = 0;
        while (indent < span.Length && span[indent] == ' ' && indent < 4) indent++;
        span = span[indent..];
        return span.StartsWith("```", StringComparison.Ordinal) || span.StartsWith("~~~", StringComparison.Ordinal);
    }

    /// <summary>
    /// An ATX heading: one to six '#' at the start of the line (up to three spaces of
    /// indent), then whitespace, then text.
    ///
    /// The naive version of this, "starts with # and contains '# '", fired on YAML
    /// comments inside fenced code blocks and labelled a docs chunk with
    /// "spends its first minutes in embedding backoff" as its section. A section that
    /// is confidently wrong is worse than no section, because a reader trusts it.
    /// </summary>
    internal static bool TryReadHeading(string line, out string heading) =>
        TryReadHeading(line, out heading, out _);

    internal static bool TryReadHeading(string line, out string heading, out int level)
    {
        heading = string.Empty;
        level = 0;
        var span = line.AsSpan();

        var indent = 0;
        while (indent < span.Length && span[indent] == ' ') indent++;
        if (indent > 3) return false;
        span = span[indent..];

        var hashes = 0;
        while (hashes < span.Length && span[hashes] == '#') hashes++;
        if (hashes is 0 or > 6) return false;
        if (hashes >= span.Length || !char.IsWhiteSpace(span[hashes])) return false;

        var text = span[hashes..].Trim().TrimEnd('#').Trim();
        if (text.IsEmpty) return false;

        heading = text.ToString();
        level = hashes;
        return true;
    }

    // startLine is 0-based, and the section and the heading trail are those in effect on it.
    private static TextChunk Build(string content, int startLine, int endLine, string? symbolPattern,
        LineHeadings? headings, string?[]? sections)
    {
        var headingTrail = headings?.TrailAt(startLine);
        var named = sections is not null && startLine >= 0 && startLine < sections.Length ? sections[startLine] : null;

        return new()
        {
            Content = content,
            // The trail goes into the EMBEDDED text only. Content stays verbatim, so a
            // file still reconstructs byte-identically from its chunks.
            EmbedText = headingTrail is { Length: > 0 } ? $"{headingTrail}\n\n{content}" : content,
            StartLine = startLine + 1,   // 1-based: what an editor shows
            EndLine = endLine + 1,
            Section = named ?? headings?.HeadingAt(startLine),
            Symbols = ExtractSymbols(content, symbolPattern),
        };
    }

    internal static IReadOnlyList<string> ExtractSymbols(string content, string? pattern)
    {
        if (pattern is null) return [];
        try
        {
            var found = new List<string>();
            foreach (Match m in Regex.Matches(content, pattern, RegexOptions.Multiline, RegexTimeout))
            {
                for (var g = 1; g < m.Groups.Count; g++)
                {
                    var v = m.Groups[g].Value;
                    if (!string.IsNullOrEmpty(v) && !found.Contains(v, StringComparer.Ordinal)) found.Add(v);
                }
                if (found.Count >= 32) break;   // a chunk declaring 32 things has told us enough
            }
            return found;
        }
        catch (RegexMatchTimeoutException)
        {
            // Symbols are a nicety. A pathological file loses them; it does not lose indexing.
            return [];
        }
    }

    /// <summary>Line indices at which a new segment begins.</summary>
    private static List<int> ResolveBoundaries(string mode, string language, string? custom, string[] lines)
    {
        var pattern = mode switch
        {
            "none" => null,
            "blank-line" => @"^\s*$",
            "language-aware" => LanguageMap.BoundaryPattern(language),
            "custom" => custom ?? throw new ArgumentException("boundaryMode 'custom' requires a pattern."),
            _ => throw new ArgumentException($"Unknown boundary mode '{mode}'. Expected none|blank-line|language-aware|custom."),
        };

        var result = new List<int>();
        if (pattern is null) return result;

        Regex regex;
        try
        {
            regex = new Regex(pattern, RegexOptions.Multiline, RegexTimeout);
        }
        catch (ArgumentException ex)
        {
            // No silent fallback: an operator's bad regex must fail loudly, not quietly
            // produce differently-shaped chunks they never asked for.
            throw new ArgumentException($"Invalid boundary regex '{pattern}': {ex.Message}", ex);
        }

        for (var i = 1; i < lines.Length; i++)
        {
            try
            {
                if (regex.IsMatch(lines[i])) result.Add(i);
            }
            catch (RegexMatchTimeoutException ex)
            {
                throw new ArgumentException(
                    $"Boundary regex timed out after {RegexTimeout.TotalMilliseconds}ms on line {i + 1}.", ex);
            }
        }

        return result;
    }

    private static string[] SplitLines(string content) =>
        content.Replace("\r\n", "\n", StringComparison.Ordinal)
               .Replace('\r', '\n')
               .Split('\n');
}
