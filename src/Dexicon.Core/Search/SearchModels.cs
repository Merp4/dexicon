using System.Text.Json.Serialization;

namespace Dexicon.Core.Search;

public enum SearchMode { Hybrid = 0, Semantic = 1, Keyword = 2 }

/// <summary>One embedded span of a file: the unit stored in Qdrant and returned by search.</summary>
public sealed record Chunk
{
    public required string CorpusId { get; init; }

    /// <summary>Which chunk set produced this. The corpus stays the tenant key.</summary>
    public required string ChunkSetId { get; init; }

    public required string SourceId { get; init; }
    public required string FilePath { get; init; }
    public required string FileHash { get; init; }
    public string? MediaType { get; init; }
    public string? Language { get; init; }
    public int StartLine { get; init; }
    public int EndLine { get; init; }
    public int? Page { get; init; }
    public string? Section { get; init; }
    public IReadOnlyList<string> Symbols { get; init; } = [];
    public int ChunkIndex { get; init; }

    /// <summary>The verbatim text. This is what is stored and returned.</summary>
    public required string Content { get; init; }

    /// <summary>
    /// What to embed, when it differs from <see cref="Content"/>. A chunk set with
    /// heading context embeds the chunk under its heading trail. Empty means "embed the
    /// content", which is the ordinary case.
    /// </summary>
    public string EmbedText { get; init; } = string.Empty;

    /// <summary>The text that actually goes to the embedding model.</summary>
    public string TextToEmbed => EmbedText.Length > 0 ? EmbedText : Content;
}

public sealed record SearchHit
{
    public required string CorpusId { get; init; }

    /// <summary>
    /// The set the chunk is in. One search can take two sets of a corpus (<c>books</c> and <c>books:fine</c>), so
    /// the corpus does not identify it. Not in the API response: <see cref="CorpusName"/> names the set.
    /// </summary>
    [JsonIgnore]
    public string ChunkSetId { get; init; } = "";

    public string? CorpusName { get; set; }

    /// <summary>
    /// Which source this chunk came from. A file_path is relative to its source root, so
    /// within a corpus it is NOT unique: two sources holding "Installation Guide.pdf" are
    /// two different books sharing one path. Null only for points written before this was
    /// read back, which are indistinguishable anyway.
    /// </summary>
    public string? SourceId { get; init; }

    /// <summary>
    /// The root path of the source this came from, e.g. `manuals/AI`. Filled in after the
    /// vector query, because the payload stores the id and a person needs the folder.
    /// </summary>
    public string? SourceRoot { get; set; }

    /// <summary>
    /// A source root as text that the `source` filter takes. A source at the workspace root has an empty path, shown as
    /// "/". Null for an upload, which has no folder.
    /// </summary>
    public static string? SourceLabel(string? root) => root is { Length: 0 } ? "/" : root;

    /// <summary>Whether the hits come from more than one source folder, so that each has to name its own.</summary>
    public static bool SpanSources(IEnumerable<SearchHit> hits) =>
        hits.Select(h => h.SourceRoot).Where(r => r is not null).Distinct(StringComparer.Ordinal).Count() > 1;

    public required string FilePath { get; init; }
    public string? Language { get; init; }
    public int StartLine { get; init; }
    public int EndLine { get; init; }

    /// <summary>
    /// This chunk's position in its file. The only way to order chunks that share a line
    /// number, which happens when the chunker splits a line longer than the whole budget.
    /// It was written to the Qdrant payload from the start and never read back.
    /// </summary>
    public int ChunkIndex { get; init; }

    public int? Page { get; init; }
    public string? Section { get; init; }
    public IReadOnlyList<string> Symbols { get; init; } = [];

    /// <summary>
    /// The chunk's text, replaced after ranking by a window centred on what matched. The
    /// whole chunk is what was embedded and what scored; what comes back is what is worth
    /// an agent's context, and those are not the same size.
    /// </summary>
    public required string Content { get; set; }

    public float Score { get; init; }

    /// <summary>
    /// Other files whose matching text is identical to this hit's, when one result per file is asked for
    /// (<see cref="SearchPresentation.DistinctByTitle"/>). Found among the candidates of this search, so it is not every
    /// copy in the index. Null when there are none.
    /// </summary>
    public IReadOnlyList<TextLocation>? SameTextAt { get; set; }

    /// <summary>
    /// `file:line`, or `file#unit=n` for a document. Clickable in every editor, and what
    /// an agent pastes back into a conversation.
    /// </summary>
    public string Location => Page is { } p
        ? $"{FilePath}#{UnitAnchor(FilePath)}={p}"
        : StartLine == EndLine ? $"{FilePath}:{StartLine}" : $"{FilePath}:{StartLine}-{EndLine}";

    /// <summary>
    /// The provenance unit's NAME, by format. <see cref="Page"/> holds a unit number
    /// whatever the unit is, and rendering every one of them as "page" put "#page=14" on a
    /// chapter of an EPUB and on slide 14 of a deck. A citation is the part of a search
    /// result a person or a model repeats verbatim, so a confidently wrong one propagates.
    ///
    /// Derived from the extension rather than stored: the information is already here, and
    /// a payload field that can drift out of step with the file it describes is worse than
    /// none. <c>#page=</c> for PDFs is an established convention that viewers honour.
    /// </summary>
    private static string UnitAnchor(string filePath) =>
        Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".epub" => "chapter",
            ".pptx" or ".ppt" => "slide",
            ".ipynb" => "cell",
            _ => "page",
        };
}

/// <summary>Where else the text of a <see cref="SearchHit"/> is: the fields that name a place, without the text.</summary>
/// <param name="CorpusId">The corpus of the file.</param>
/// <param name="CorpusName">The corpus, with its set when that is not the default.</param>
/// <param name="SourceId">The source of the file. Uploads have this and no folder.</param>
/// <param name="SourceRoot">The folder of the source, as <see cref="SearchHit.SourceRoot"/>.</param>
/// <param name="FilePath">Relative to the source's root.</param>
/// <param name="Location">As <see cref="SearchHit.Location"/>.</param>
/// <param name="StartLine">The first line of the matching text in this file.</param>
/// <param name="EndLine">The last line of it.</param>
public sealed record TextLocation(
    string CorpusId, string? CorpusName, string? SourceId, string? SourceRoot, string FilePath, string Location,
    int StartLine, int EndLine);

public sealed record SearchQuery
{
    public required string Text { get; init; }

    /// <summary>
    /// The resolved, authorised corpus ids. Never empty: an empty scope is an error
    /// raised well before this point, not a search over everything.
    /// </summary>
    public required IReadOnlyList<string> CorpusIds { get; init; }

    /// <summary>
    /// The chunk sets to search, one per corpus in scope. A corpus mid-migration holds two
    /// sets in two collections; without this filter a query would see both and return the
    /// same passage twice, scored in two different vector spaces.
    /// </summary>
    public required IReadOnlyList<string> ChunkSetIds { get; init; }

    public required string CollectionName { get; init; }
    public SearchMode Mode { get; init; } = SearchMode.Hybrid;
    public int Limit { get; init; } = 10;
    /// <summary>
    /// Resolved source ids to restrict to, or null for every source in scope.
    ///
    /// The only way to narrow a multi-source corpus by WHERE content came from. PathPrefix
    /// cannot do it: file_path is relative to a source root, so a corpus with a source at
    /// `manuals/Architecture` stores its books as bare filenames and no prefix matches the
    /// folder they live in.
    /// </summary>
    public IReadOnlyList<string>? SourceIds { get; init; }

    /// <summary>
    /// Files under this path: a folder or a file, at whole path segments, ignoring case, relative to the source's
    /// root. The store matches it against <c>path_prefixes</c>, the folders above each chunk's file and the file
    /// (see <see cref="Vectors.QdrantVectorStore"/>), and a chunk that has none yet is matched by the words of the
    /// value on <c>file_path</c>. <c>src/Auth</c> matches <c>src/Auth/a.cs</c> and not <c>lib/src/Auth/b.cs</c>.
    /// </summary>
    public string? PathPrefix { get; init; }

    /// <summary>A chunk in any of these languages, as <see cref="SearchLanguages.Parse"/> spells them. Empty is any language.</summary>
    public IReadOnlyList<string> Languages { get; init; } = [];
    public string? Symbol { get; init; }

    /// <summary>
    /// Restrict to chunks whose section is exactly this, or null for any. A git-history chunk is wholly one
    /// of <c>message</c>, <c>stat</c> and <c>diff</c>; a Markdown chunk's section is its heading.
    /// </summary>
    public string? Section { get; init; }

    /// <summary>
    /// Words the chunk's text must contain in this order, already validated and with its
    /// whitespace collapsed (<see cref="SearchPhrase.Text"/>). <c>QdrantVectorStore.BuildFilter</c>
    /// adds it to the filter that every prefetch and the final query use, so it narrows the
    /// candidates before ranking rather than the hits after it.
    /// </summary>
    public string? Phrase { get; init; }
}

public sealed record SearchResponse
{
    public required IReadOnlyList<SearchHit> Hits { get; init; }
    public SearchMode Mode { get; init; }
    public bool Degraded { get; init; }
    public string? DegradedReason { get; init; }
    public long TookMs { get; init; }
}

/// <summary>
/// Raised when a search reaches the vector store without a corpus scope. This is the
/// repository-level half of the three-layer guard in docs/07-auth.md: the
/// application resolves scope and throws on empty, this refuses to issue the query at
/// all, and the storage layout (hnsw m=0) makes an unfiltered query useless anyway.
/// </summary>
public sealed class UnscopedQueryException(string caller)
    : InvalidOperationException(
        $"{caller} attempted a vector query with no corpus_id filter. There is no code path " +
        "that searches every corpus; resolve an authorised scope first. See docs/07-auth.md.");

/// <summary>
/// Raised when the embedding model's dimensionality does not match what the collection
/// was built with. Refused rather than degraded, because plausible results from a
/// mismatched vector space are worse than none.
/// </summary>
public sealed class EmbeddingDimensionMismatchException(string collection, int expected, int actual)
    : InvalidOperationException(
        $"Collection '{collection}' was indexed with {expected}-dimension vectors but the configured " +
        $"model produces {actual}. A chunk set keeps the vector size that it was created with. Restore the original model, or add a chunk set that uses the current model and promote it. Keyword search still works.");
