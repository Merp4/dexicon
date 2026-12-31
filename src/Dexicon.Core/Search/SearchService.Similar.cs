using System.Diagnostics;
using Dexicon.Core.Auth;
using Dexicon.Core.Indexing;

namespace Dexicon.Core.Search;

/// <summary>A passage to compare with, by the file it is in and its chunk or one of its lines.</summary>
public sealed record SimilarRequest
{
    /// <summary>The corpus the passage is in, `corpus` or `corpus:set`.</summary>
    public required string Corpus { get; init; }

    public required string FilePath { get; init; }

    /// <summary>The source that holds the file, when two sources of the corpus hold the path.</summary>
    public string? SourceId { get; init; }

    /// <summary>The source folder that holds the file, as <see cref="SearchRequest.Source"/> names one.</summary>
    public string? Source { get; init; }

    /// <summary>The chunk of the file that is the passage. <see cref="Line"/> is used when this is null.</summary>
    public int? ChunkIndex { get; init; }

    /// <summary>A line of the passage: the chunk that starts there, or the first that contains it.</summary>
    public int? Line { get; init; }

    /// <summary>The corpora to look in. Null or empty looks in every corpus the caller can read.</summary>
    public IReadOnlyList<string>? SearchCorpora { get; init; }

    public int Limit { get; init; } = DefaultLimit;

    public const int DefaultLimit = 5;
    public const int MaxLimit = 20;

    /// <summary>Characters of each result to return, from the start of its text. Zero returns whole chunks.</summary>
    public int MaxCharsPerHit { get; init; } = SearchRequest.DefaultMaxCharsPerHit;
}

public sealed record SimilarResult
{
    /// <summary>The passage that was compared with. Its <see cref="SearchHit.SameTextAt"/> lists its copies.</summary>
    public required SearchHit Passage { get; init; }

    /// <summary>
    /// The closest passages of other files, the closest first, at most one per file. <see cref="SearchHit.Score"/> is
    /// the cosine similarity to <see cref="Passage"/>.
    /// </summary>
    public required IReadOnlyList<SearchHit> Hits { get; init; }

    public required IReadOnlyList<SearchResult.ScopeEntry> Scope { get; init; }
    public long TookMs { get; init; }
    public string? Note { get; init; }
}

/// <summary>There is no passage at the file, chunk or line a <see cref="SimilarRequest"/> named.</summary>
public sealed class PassageNotFoundException(string message) : Exception(message);

public sealed partial class SearchService
{
    /// <summary>
    /// The passages closest to one that is already indexed, compared by its stored vector, so nothing is embedded.
    /// Vectors of two embedding models cannot be compared, so only corpora in the passage's vector collection are
    /// searched. It is not recorded in the search log, which holds queries.
    /// </summary>
    public async Task<SimilarResult> SimilarAsync(
        Principal principal, SimilarRequest request, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();

        var home = (await scopes.ResolveReadableAsync(principal, [request.Corpus], ct)).Targets[0];
        var chunks = await vectors.GetFileChunksAsync(home.Set.CollectionName, home.Set.Id, request.FilePath, ct);

        var sourceId = request.SourceId;
        if (sourceId is null && !string.IsNullOrWhiteSpace(request.Source))
        {
            // The source rooted at that folder, or else those under it.
            var named = await scopes.SourceIdsAsync([home.Id], request.Source, ct);
            var roots = await scopes.SourceRootsAsync([home.Id], ct);
            var folder = request.Source.Trim('/', '\\').Replace('\\', '/');
            var under = chunks.Where(c => c.SourceId is not null && named.Contains(c.SourceId)).ToList();
            var rooted = under.Where(c => roots.TryGetValue(c.SourceId!, out var root)
                                          && string.Equals(root, folder, StringComparison.OrdinalIgnoreCase)).ToList();
            chunks = rooted.Count > 0 ? rooted : under;
        }
        else if (sourceId is not null)
        {
            chunks = [.. chunks.Where(c => c.SourceId == sourceId)];
        }

        var file = FileSources.Choose(chunks);
        var passage = request.ChunkIndex is { } index
            ? file.Chunks.FirstOrDefault(c => c.ChunkIndex == index)
            : file.Chunks.FirstOrDefault(c => c.StartLine == request.Line)
              ?? file.Chunks.FirstOrDefault(c => c.StartLine <= request.Line && request.Line <= c.EndLine);
        if (passage is null)
            throw new PassageNotFoundException(
                $"No indexed passage at that place in that file of corpus '{home.QualifiedName}'. "
                + "Give a file path and a line from a search result, and search again if the file has changed.");

        // The passage's own corpus is searched in the set the passage came from, so that it is compared within one set.
        var requested = await scopes.ResolveReadableAsync(principal, request.SearchCorpora, ct);
        var targets = requested.Targets.Select(t => t.Id == home.Id ? home : t).DistinctBy(t => t.Set.Id).ToList();
        var searched = targets.Where(t => t.Set.CollectionName == home.Set.CollectionName).ToList();

        var activity = await scopes.IndexingAsync([.. targets.Select(t => t.Id)], ct);
        var unfinished = await scopes.UnfinishedAsync([.. targets.Select(t => t.Set)], activity, ct);
        var corpusIds = searched.Select(t => t.Id).Append(home.Id).Distinct(StringComparer.Ordinal).ToList();
        var sourceRoots = await scopes.SourceRootsAsync(corpusIds, ct);
        var names = searched.Append(home).DistinctBy(t => t.Set.Id)
            .ToDictionary(t => t.Set.Id, t => t.QualifiedName, StringComparer.Ordinal);

        void Label(SearchHit hit)
        {
            hit.CorpusName = names.TryGetValue(hit.ChunkSetId, out var name) ? name : hit.CorpusId;
            if (hit.SourceId is { } sid && sourceRoots.TryGetValue(sid, out var root)) hit.SourceRoot = root;
        }

        var limit = Math.Clamp(request.Limit, 1, SimilarRequest.MaxLimit);
        // Far more than the limit, because one other file can hold many of the closest chunks.
        var asked = Math.Min(limit * 40, 400);
        var candidates = searched.Count == 0 ? [] : await vectors.SimilarAsync(new SearchQuery
        {
            Text = string.Empty,
            CorpusIds = [.. searched.Select(t => t.Id).Distinct(StringComparer.Ordinal)],
            ChunkSetIds = [.. searched.Select(t => t.Set.Id)],
            CollectionName = home.Set.CollectionName,
            Mode = SearchMode.Semantic,
            Limit = asked,
        }, passage, ct);

        // Text the passage's own file has is not news, so a chunk of a copy of that file is left out. The passage's own
        // text is kept here, to be listed as a copy below.
        var own = file.Chunks.Select(SearchPresentation.TextKey).ToHashSet(StringComparer.Ordinal);
        own.Remove(SearchPresentation.TextKey(passage));

        Label(passage);
        foreach (var hit in candidates) Label(hit);

        // The passage goes first, so that its copies are listed on it and its file is not returned as a result.
        var distinct = SearchPresentation.DistinctByTitle(
            candidates.Where(h => !own.Contains(SearchPresentation.TextKey(h)))
                .OrderByDescending(h => h.Score)
                .ThenBy(h => h.FilePath.Length)
                .ThenBy(h => h.FilePath, StringComparer.Ordinal)
                .ThenBy(h => h.SourceRoot, StringComparer.Ordinal)
                .ThenBy(h => h.CorpusName, StringComparer.Ordinal)
                .ThenBy(h => h.StartLine)
                .Prepend(passage),
            limit + 1).ToList();
        var hits = distinct.Skip(1).ToList();

        if (request.MaxCharsPerHit > 0)
            foreach (var hit in distinct)
                hit.Content = SearchPresentation.Window(hit.Content, string.Empty, request.MaxCharsPerHit, null);

        var notes = IndexNotes(searched, unfinished);
        if (hits.Count < limit && candidates.Count >= asked)
            notes.Add($"{hits.Count} of {limit} asked for: the other closest passages repeated text of this passage's file or "
                      + "of a listed result, or came from the same few files.");
        if (request.ChunkIndex is null && file.Chunks.Count(c => c.StartLine == request.Line) > 1)
            notes.Add($"Several passages start on line {request.Line}; the first of them was compared.");
        var others = targets.Where(t => !searched.Contains(t)).ToList();
        if (others.Count > 0)
            notes.Add($"Not searched, because they use another embedding model: "
                      + ScopeResolver.Listed([.. others.Select(t => t.QualifiedName)]) + ".");
        if (file.SourceCount > 1) notes.Add(FileSources.WarningFor(file.SourceCount));

        return new SimilarResult
        {
            Passage = passage,
            Hits = hits,
            Scope = searched.Select(t => new SearchResult.ScopeEntry(t.Corpus.Id, t.QualifiedName, activity.Of(t.Set))).ToList(),
            TookMs = sw.ElapsedMilliseconds,
            Note = notes.Count > 0 ? string.Join(" ", notes) : null,
        };
    }
}
