using System.ComponentModel;
using System.Text;
using Dexicon.Api;
using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Core.Configuration;
using Dexicon.Core.Documents;
using Dexicon.Core.Indexing;
using Dexicon.Core.Search;
using Dexicon.Core.Vectors;
using Dexicon.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Dexicon.Mcp;

/// <summary>
/// The read and refresh tools: search_index, find_similar, list_corpora, list_files, get_context,
/// index_refresh and index_status. The configure and propose tools are in ConfigureTools and ProposeTools, and
/// ToolVisibility lists a key only the tools its scopes allow. The surface is kept small
/// because every tool definition is context the agent pays for on every turn, and a large
/// surface measurably degrades smaller models. See docs/06-mcp-surface.md.
///
/// Errors are written for a model to act on. "Unknown corpus 'api'. Corpora this key can
/// reach: api-repo, rfc-library." is actionable; a stack trace is not.
/// </summary>
[McpServerToolType]
public sealed class DexiconTools
{
    [McpServerTool(Name = "search_index")]
    [Description("Semantic and keyword search over indexed code and documents. Returns matching chunks with file paths and line numbers.")]
    public static async Task<string> SearchIndexAsync(
        RequestContext rc,
        SearchService search,
        [Description("A question in natural language, or a code fragment. Always send this argument. To search by phrase alone, send an empty string.")] string query,
        [Description("Corpus names to search. To search a chunk set other than the default, use corpus:set. If there are several corpora, choose the one or two whose list_corpora descriptions fit the question, because unrelated results from the others can push the answer down the list. Leave this out to search every corpus you can access.")] string[]? corpus = null,
        [Description("How to search. hybrid uses both the meaning and the words of the query. semantic uses only the meaning. keyword uses only the words, and also works when embeddings are unavailable.")] string mode = "hybrid",
        [Description("Maximum results, 1-50.")] int limit = 10,
        [Description("Only search this folder or file. Give the path relative to the root of its source, with full folder names. Case is ignored. `src/Auth` finds `src/Auth/a.cs`, but not `src/Authorization/c.cs` or `lib/src/Auth/b.cs`. If the folder is itself the root of a source, use `source` instead.")] string? pathPrefix = null,
        [Description("Only search files from this source folder, e.g. books/manuals/Architecture. To search several sources at once, give the folder that contains them, e.g. books/manuals. Search results name the source folder when they come from several sources, and index_status lists the sources of a corpus. If no source matches, the error lists the available ones.")] string? source = null,
        [Description("Only search files of this type, e.g. csharp or markdown. Separate several with commas, e.g. csharp,typescript. If a name is unknown, the error lists the valid names.")] string? language = null,
        [Description("Only search code that declares a class, function or other symbol with this name, e.g. TokenService. Case matters.")] string? symbol = null,
        [Description("Only search the section with exactly this name. In git history, the sections of a commit are message (its sha, author, date and message), stat (the files it changed) and diff (the changed lines, if the source indexes them). Use message to find out why something changed, and diff to find a code fragment. In a Markdown file, the section is the heading, e.g. Installation.")] string? section = null,
        [Description("Only return results that contain these words next to each other, in this order. Case and punctuation are ignored: \"chunk set id\" finds chunk_set_id, but \"refresh\" does not find RefreshAsync. In hybrid and semantic mode every matching chunk is considered: if you set distinctTitles to false and get fewer results than limit, there are no others. This can be slow on a large corpus, so name the corpus. Keyword mode is faster, but only considers chunks that share a word with the query. To search for the phrase alone, send query as an empty string.")] string? phrase = null,
        [Description("How many characters of each result to return, centred on the matching passage. If you need more text around a result, raise this or use get_context. 0 returns whole chunks, which can be about 8,000 characters each for books. To list where something is found without reading it, use 1, which keeps the path and line numbers of each result and almost none of its text.")]
        int maxCharsPerHit = SearchRequest.DefaultMaxCharsPerHit,
        [Description("One hit per title: return one result per file. The same document in two formats in one folder, e.g. a book as PDF and EPUB, counts as one file. Files with exactly the same text as a result are listed on it instead of returned separately. Set this to false to allow repeats, up to limit.")]
        bool distinctTitles = true,
        CancellationToken ct = default)
    {
        Require(rc, Scopes.Search);

        SearchResult result;
        try
        {
            result = await search.SearchAsync(rc.RequirePrincipal(), new SearchRequest
            {
                Query = query,
                Corpus = corpus,
                Mode = Mapping.ParseMode(mode),
                Limit = Math.Clamp(limit, 1, 50),
                PathPrefix = pathPrefix,
                Source = source,
                Language = language,
                Symbol = symbol,
                Section = section,
                MaxCharsPerHit = Math.Clamp(maxCharsPerHit, 0, 100_000),
                DistinctTitles = distinctTitles,
                Phrase = phrase,
                Surface = SearchSurface.Mcp,
            }, ct);
        }
        catch (ScopeResolutionException ex)
        {
            throw Refusal(ex.Message);
        }
        catch (UnknownSearchModeException ex)
        {
            throw new McpException(ex.Message);
        }
        catch (UnknownLanguageException ex)
        {
            throw new McpException(ex.Message);
        }
        catch (InvalidSearchPhraseException ex)
        {
            throw new McpException(ex.Message);
        }
        catch (EmbeddingDimensionMismatchException ex)
        {
            throw new McpException(ex.Message);
        }

        return Render(result);
    }

    /// <summary>
    /// Formatted for a model to read, not for a machine to parse. Most clients show
    /// this text verbatim, so it leads with what matters: where the match is.
    ///
    /// Internal rather than private: this is the agent-facing surface of the whole product,
    /// and it can be checked without standing up an MCP server.
    /// </summary>
    internal static string Render(SearchResult result)
    {
        var sb = new StringBuilder();
        var scope = OneLine(string.Join(", ", result.Scope.Select(s => s.Name)));

        // The query is the caller's own text, repeated on the line a reader takes to be the result's.
        var query = Echo(result.Query);
        sb.Append(result.Hits.Count switch
        {
            0 => "No results",
            1 => "1 result",
            var n => $"{n} results",
        });

        // A search for the phrase alone has the phrase as its query, so it is said once.
        sb.Append(result.Phrase switch
        {
            null => $" for \"{query}\"",
            var p when string.Equals(p, result.Query, StringComparison.Ordinal) => $" containing \"{Echo(p)}\"",
            var p => $" for \"{query}\" containing \"{Echo(p)}\"",
        });
        sb.Append($" ({result.Mode.ToString().ToLowerInvariant()}, corpus: {scope})\n");

        if (result.Degraded)
            sb.Append($"\n! DEGRADED: {Echo(result.DegradedReason, MessageMax)}\n");
        if (result.Note is not null)
            sb.Append($"\n! {Echo(result.Note, MessageMax)}\n");

        if (result.Hits.Count == 0)
        {
            // The phrase is matched word by word, which is not how a caller used to substring search expects.
            // Not after a fall back to keyword mode: that search could not have found the phrase, so a rule
            // about how it must appear would read as saying the phrase is absent.
            var phraseRule = result.Phrase is null || result.Degraded
                ? string.Empty
                : " The phrase has to appear word for word and in order. Case and punctuation do not matter, but spelling and word boundaries do: \"refresh\" does not match RefreshAsync.";
            sb.Append($"\nNothing matched.{phraseRule} If this is unexpected, check index_status: the corpus may still be indexing, or the content may not be indexed at all.\n");
            return sb.ToString();
        }

        // Only when it disambiguates. A corpus with one source would add the same folder
        // name to every line for nothing; a corpus with ten needs it, because two of its
        // books share a filename and the results are otherwise identical down to the path.
        // The folders of the copies count: a hit and its copies can be the only results, one in each of two sources.
        var spansSources = SearchHit.SpanSources(result.Hits)
            || result.Hits.Any(h => h.SameTextAt?.Any(c => !string.Equals(c.SourceRoot, h.SourceRoot, StringComparison.Ordinal)) == true);

        var i = 1;
        foreach (var hit in result.Hits)
            AppendHit(sb, i++, hit, spansSources, result.Scope.Count > 1);

        return sb.ToString();
    }

    /// <summary>One numbered result: where it is, where else its text is, and the text.</summary>
    private static void AppendHit(StringBuilder sb, int number, SearchHit hit, bool spansSources, bool severalCorpora,
        double? similarity = null)
    {
        sb.Append($"\n{number}. {OneLine(hit.Location)}");
        if (spansSources && SearchHit.SourceLabel(hit.SourceRoot) is { } root)
            sb.Append($"  · in {OneLine(root)}");

        // A hit in a PDF or an EPUB is cited by its unit, as `book.epub#chapter=7`,
        // which is right for a citation and unusable as an argument to get_context,
        // whose handle is a line. Without this an agent could find a passage in a
        // book and then have nothing to pass in order to read on from it.
        if (hit.Page is not null) sb.Append($"  · lines {hit.StartLine}-{hit.EndLine}");

        if (hit.Section is { Length: > 0 }) sb.Append($"  · {OneLine(hit.Section)}");
        if (severalCorpora) sb.Append($"  [{Echo(hit.CorpusName)}]");
        if (similarity is { } score) sb.Append($"  · similarity {score:0.00}");
        sb.Append('\n');

        if (hit.SameTextAt is { Count: > 0 } copies)
            sb.Append(SameText(hit, copies, severalCorpora));

        foreach (var line in hit.Content.Split('\n'))
            sb.Append("   ").Append(line).Append('\n');
    }

    [McpServerTool(Name = "find_similar")]
    [Description("Return the passages of other files that are closest in meaning to a passage you already have, with a similarity score for each. Use this after search_index when a result is near what you need, to look for another explanation or another implementation of the same thing.")]
    public static async Task<string> FindSimilarAsync(
        RequestContext rc,
        SearchService search,
        [Description("The corpus of the passage, as search_index names it.")] string corpus,
        [Description("The file path of the passage, without the line range or the #page=, #chapter= or #slide= anchor after it.")] string filePath,
        [Description("A line of the passage, e.g. the first line number search_index gave.")] int line,
        [Description("Maximum passages, 1-20.")] int limit = SimilarRequest.DefaultLimit,
        [Description("The source folder of the file, when the search result named one.")] string? source = null,
        [Description("Corpus names to look in. Leave this out to look in every corpus you can access.")] string[]? searchCorpora = null,
        CancellationToken ct = default)
    {
        Require(rc, Scopes.Search);

        SimilarResult result;
        try
        {
            result = await search.SimilarAsync(rc.RequirePrincipal(), new SimilarRequest
            {
                Corpus = corpus,
                FilePath = filePath,
                Line = line,
                Source = source,
                SearchCorpora = searchCorpora,
                Limit = limit,
            }, ct);
        }
        catch (ScopeResolutionException ex)
        {
            throw Refusal(ex.Message);
        }
        catch (PassageNotFoundException ex)
        {
            throw new McpException(ex.Message);
        }

        return Render(result);
    }

    internal static string Render(SimilarResult result)
    {
        var sb = new StringBuilder();
        var passage = result.Passage;
        // The passage's corpus need not be among those searched, and a result from another one must say so.
        var severalCorpora = result.Scope.Count > 1
            || result.Hits.Any(h => !string.Equals(h.CorpusName, passage.CorpusName, StringComparison.Ordinal))
            || passage.SameTextAt?.Any(c => !string.Equals(c.CorpusName, passage.CorpusName, StringComparison.Ordinal)) == true;
        var all = result.Hits.Prepend(passage).ToList();
        var spansSources = SearchHit.SpanSources(all)
            || all.Any(h => h.SameTextAt?.Any(c => !string.Equals(c.SourceRoot, h.SourceRoot, StringComparison.Ordinal)) == true);

        sb.Append(result.Hits.Count switch
        {
            0 => "No passages",
            1 => "1 passage",
            var n => $"{n} passages",
        });
        sb.Append($" of other files similar to {OneLine(passage.Location)} (corpus: {Echo(passage.CorpusName)})\n");
        if (passage.SameTextAt is { Count: > 0 } copies)
            sb.Append(SameText(passage, copies, severalCorpora));
        if (result.Note is not null)
            sb.Append($"\n! {Echo(result.Note, MessageMax)}\n");

        var i = 1;
        foreach (var hit in result.Hits)
            AppendHit(sb, i++, hit, spansSources, severalCorpora, hit.Score);

        return sb.ToString();
    }

    /// <summary>How many places of <see cref="SearchHit.SameTextAt"/> a result names before it counts the rest.</summary>
    private const int CopiesNamed = 5;

    private static string SameText(SearchHit hit, IReadOnlyList<TextLocation> copies, bool severalCorpora)
    {
        var places = copies.Take(CopiesNamed).Select(c => Place(c, hit, severalCorpora));
        var more = copies.Count > CopiesNamed ? $", and {copies.Count - CopiesNamed} more" : string.Empty;
        return $"   Same text also in: {string.Join(", ", places)}{more}\n";
    }

    /// <summary>One copy's location, with its source folder and corpus where they differ from the hit's.</summary>
    private static string Place(TextLocation copy, SearchHit hit, bool severalCorpora)
    {
        var folder = !string.Equals(copy.SourceRoot, hit.SourceRoot, StringComparison.Ordinal) && SearchHit.SourceLabel(copy.SourceRoot) is { } root
            ? $" (in {OneLine(root)})"
            : string.Empty;
        var corpus = severalCorpora && !string.Equals(copy.CorpusName, hit.CorpusName, StringComparison.Ordinal)
            ? $" [{Echo(copy.CorpusName)}]"
            : string.Empty;
        return $"{OneLine(copy.Location)}{folder}{corpus}";
    }

    [McpServerTool(Name = "list_corpora")]
    [Description("List the corpora you can search, with a description of each and whether it has indexed content. Call this first if you do not know which corpus to search. Use the names it returns as the corpus argument of search_index.")]
    public static async Task<string> ListCorporaAsync(
        RequestContext rc,
        ScopeResolver scopes,
        CatalogDbContext db,
        IOptions<DexiconOptions> opts,
        CancellationToken ct = default)
    {
        Require(rc, Scopes.Search);
        var principal = rc.RequirePrincipal();
        var visible = await scopes.VisibleAsync(principal, ct);

        if (visible.Count == 0)
            return $"Key '{OneLine(principal.Name)}' can reach no corpora. Create one in the Dexicon UI, " +
                   "or map this key to one under Access.";

        var sb = new StringBuilder(
            $"{visible.Count} {(visible.Count == 1 ? "corpus" : "corpora")} " +
            $"reachable by '{OneLine(principal.Name)}':\n");
        foreach (var c in visible)
            sb.Append(RenderCorpus(await CorpusEndpoints.Summarise(db, c, opts.Value.Indexing, ct)));
        return sb.ToString();
    }

    /// <summary>
    /// A string as the literal an agent would type: quotes and backslashes escaped, and
    /// nothing else. The default encoder writes a quote as a six-character Unicode escape,
    /// which is valid JSON and not what anyone copies.
    /// </summary>
    private static readonly System.Text.Json.JsonSerializerOptions Literal = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// One corpus, as an agent reads it.
    ///
    /// Ordering is the whole of this method. An agent calls list_corpora to answer one
    /// question, "which of these should I search?", and the only line that answers it is
    /// the description a human wrote. That used to come last, under the state, the file
    /// counts, the chunk sets, the embedding dimensions and the overlap: five lines of
    /// operational detail an agent cannot act on, ahead of the one line it needs. Now the
    /// description leads and the machinery follows.
    ///
    /// Internal and pure for the same reason as <see cref="Render"/>: this is the
    /// agent-facing surface of the product and it should be checkable without standing up
    /// an MCP server.
    /// </summary>
    internal static string RenderCorpus(CorpusSummary s)
    {
        var sb = new StringBuilder();
        sb.Append($"\n- {OneLine(s.Name)}\n");

        // What it is, before what it is made of.
        sb.Append(s.Description is { Length: > 0 }
            ? $"    {Echo(s.Description, MessageMax)}\n"
            : "    (no description: state what the corpus holds so an agent can choose between corpora)\n");

        // An empty corpus is a legal value for search_index that cannot answer anything.
        // Listed identically to a full one, it reads as a reasonable place to look, and the
        // agent spends a call discovering otherwise.
        if (s.ChunkCount == 0)
        {
            sb.Append(s.State.Equals("indexing", StringComparison.OrdinalIgnoreCase)
                ? "    NOT SEARCHABLE YET: indexing has not written any chunks. Try index_status.\n"
                : "    NOT SEARCHABLE: no indexed content. Nothing here will ever match.\n");
        }

        sb.Append($"    state: {s.State}, {s.FileCount:N0} {UnitFor(s.Sources, s.FileCount)}, {s.ChunkCount:N0} chunks");

        // Every set is addressable as `corpus:set`, so an agent that is only told the
        // corpus name cannot reach the others. Named here, with the default marked.
        foreach (var set in s.ChunkSets)
        {
            sb.Append($"\n    {(set.IsDefault ? "*" : " ")} {OneLine(s.Name)}:{OneLine(set.Name)}");
            sb.Append($" — {OneLine(set.EmbeddingModel)} ({set.EmbeddingDimensions}d), ");
            sb.Append($"{set.ChunkSize} tokens/{set.ChunkOverlap} overlap, {set.ChunkCount:N0} chunks");
            if (set.State != "ready") sb.Append($" [{set.State}]");
        }
        if (s.ChunkSets.Count > 1)
            sb.Append("\n    (* is the default; name another with corpus:set)");

        if (s.LastIndexedUtc is { } indexed) sb.Append($"\n    last indexed: {indexed:u}");
        if (s.FailedCount > 0)
            // The name as a JSON string, so the call can be copied as it stands whatever the
            // name holds: only a blank one is refused, and a quote in it broke the call.
            sb.Append($"\n    {s.FailedCount:N0} {UnitFor(s.Sources, s.FailedCount)} failed; " +
                      $"index_status({Quoted(s.Name)}) lists them with the reason");
        sb.Append('\n');
        return sb.ToString();
    }

    /// <summary>The most files one <c>list_files</c> call returns.</summary>
    internal const int MaxListedFiles = 500;

    [McpServerTool(Name = "list_files")]
    [Description("List the files in a corpus with their paths. Use this to see what a corpus holds, or to find a path for get_context.")]
    public static async Task<string> ListFilesAsync(
        RequestContext rc,
        ScopeResolver scopes,
        CatalogDbContext db,
        [Description("Corpus name, as given by list_corpora, or corpus:set.")] string corpus,
        [Description("Only list files whose path contains this text. The path is relative to the file's source folder. Case is ignored for A to Z.")] string? pathContains = null,
        [Description("Maximum files to return, 1-500.")] int limit = 100,
        [Description("How many files to skip, to read the next page.")] int offset = 0,
        CancellationToken ct = default)
    {
        Require(rc, Scopes.Search);

        ScopedCorpus target;
        try
        {
            var scope = await scopes.ResolveReadableAsync(rc.RequirePrincipal(), [corpus], ct);
            target = scope.Targets[0];
        }
        catch (ScopeResolutionException ex) { throw Refusal(ex.Message); }

        var sources = await db.Sources.Where(s => s.CorpusId == target.Corpus.Id).ToDictionaryAsync(s => s.Id, ct);
        var contains = pathContains?.Trim().Replace('\\', '/');
        var files = CorpusEndpoints.FilesOf(db, [.. sources.Keys], target.Set.Id, status: null, contains);
        var total = await files.CountAsync(ct);
        var skip = Math.Max(0, offset);

        // By folder, then source, then path, so that each source's files stay together. A source holds a path
        // once, so the order is the same for every page.
        var rows = await files
            .OrderBy(x => x.File.Source!.RootPath).ThenBy(x => x.File.SourceId)
            .ThenBy(x => x.File.RelativePath)
            .Skip(skip).Take(Math.Clamp(limit, 1, MaxListedFiles))
            .Select(x => new ListedFile(x.File.SourceId, x.File.RelativePath, x.State == null ? null : x.State.Status))
            .ToListAsync(ct);

        // A filter that matches nothing in a corpus with nothing catalogued is answered as an empty corpus, which
        // says where to look while the sources are still being read.
        if (total == 0 && !await db.Files.AnyAsync(f => f.Source!.CorpusId == target.Corpus.Id, ct)) contains = null;

        return RenderFiles(OneLine(target.QualifiedName), sources.Values.ToList(), rows, total, skip, contains);
    }

    /// <summary>One file of a page of <c>list_files</c>. A null status is a file the chunk set has not reached.</summary>
    internal sealed record ListedFile(string SourceId, string Path, FileStatus? Status);

    /// <summary>
    /// A page of a corpus's files as an agent reads it: each path as <c>get_context</c> takes it, under its source
    /// folder where the corpus has more than one, and marked where the file is not fully indexed.
    /// </summary>
    internal static string RenderFiles(
        string corpus, IReadOnlyList<Source> sources, IReadOnlyList<ListedFile> rows, int total, int offset, string? contains)
    {
        var matching = string.IsNullOrEmpty(contains) ? string.Empty : $" with '{Echo(contains)}' in the path";

        if (total == 0)
            return contains is { Length: > 0 }
                ? $"No files{matching} in '{OneLine(corpus)}'."
                : $"No files in '{OneLine(corpus)}'. If a source was just added, index_status({Quoted(corpus)}) " +
                  "shows whether it is still being read.";
        if (rows.Count == 0)
            return $"No files at offset {offset:N0}: '{OneLine(corpus)}' has {total:N0}{matching}.";

        var last = offset + rows.Count;
        var sb = new StringBuilder($"'{OneLine(corpus)}': files {offset + 1:N0}-{last:N0} of {total:N0}{matching}.\n");
        var byId = sources.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var several = sources.Count > 1;
        string? shown = null;

        foreach (var row in rows)
        {
            if (several && !string.Equals(row.SourceId, shown, StringComparison.Ordinal))
            {
                sb.Append('\n').Append(SourceHeading(byId[row.SourceId])).Append('\n');
                shown = row.SourceId;
            }

            if (several) sb.Append("  ");
            sb.Append(OneLine(row.Path)).Append(row.Status switch
            {
                FileStatus.Indexed => string.Empty,
                FileStatus.Empty => "  (no text, not searchable)",
                FileStatus.Failed => "  (failed to index)",
                FileStatus.Skipped => "  (skipped)",
                _ => "  (not indexed yet)",
            }).Append('\n');
        }

        if (last < total) sb.Append($"\nFor the next files, call again with offset: {last}.\n");
        return sb.ToString();
    }

    /// <summary>
    /// Why a file the catalogue holds has no text to read, or null where there is nothing to add to "no such
    /// file". For <c>get_context</c> and the file resource, after they have found no chunks.
    /// </summary>
    internal static string? Unreadable(string path, string corpus, (FileStatus Status, string? Detail)? state)
    {
        if (state is not { } file) return null;

        var named = $"'{Echo(path)}' is in corpus '{Echo(corpus)}'";
        var detail = Echo(file.Detail ?? "no reason was recorded", MessageMax);

        return file.Status switch
        {
            FileStatus.Empty => $"'{Echo(path)}' is indexed in corpus '{Echo(corpus)}' and has no text: " +
                                $"{Echo(file.Detail ?? "no extractable text content", MessageMax)}.",
            FileStatus.Failed => $"{named} but failed to index: {detail}.",
            FileStatus.Skipped => $"{named} but was skipped: {detail}.",
            FileStatus.Pending => $"{named} but is not indexed yet.",
            _ => null,
        };
    }

    private static string SourceHeading(Source source)
    {
        if (SearchHit.SourceLabel(source.RootPath) is not { } label) return "Uploaded files:";

        var history = source.Kind == SourceKind.GitHistory ? " (git history)" : string.Empty;
        return $"Source folder {OneLine(label)}{history}:";
    }

    [McpServerTool(Name = "get_context")]
    [Description("Return the indexed lines around a line of a file. Use this after search_index when you need more text around a result. To read past the end of a result, give a line further down the file.")]
    public static async Task<string> GetContextAsync(
        RequestContext rc,
        ScopeResolver scopes,
        IVectorStore vectors,
        DocumentReader documents,
        [Description("Corpus name, as given by list_corpora.")] string corpus,
        [Description("File path from search_index or list_files, without the line range or the #page=, #chapter= or #slide= anchor after it.")] string filePath,
        [Description("The line to read around, e.g. a line number that search_index gave for the result.")] int aroundLine,
        [Description("How many lines to return before that line.")] int before = 30,
        [Description("How many lines to return after that line.")] int after = 30,
        [Description("Put the line number in front of each line, so that you can cite or edit the right line. On by default.")]
        bool lineNumbers = true,
        CancellationToken ct = default)
    {
        Require(rc, Scopes.Search);

        ScopedCorpus target;
        try
        {
            var scope = await scopes.ResolveReadableAsync(rc.RequirePrincipal(), [corpus], ct);
            target = scope.Targets[0];
        }
        catch (ScopeResolutionException ex) { throw Refusal(ex.Message); }

        // Read from the index rather than from disk, so this works for uploads, which have
        // no file to read, and by filter rather than by search.
        //
        // This used to run a keyword search for the path and keep the top 50 hits, which
        // let relevance decide which of a file's chunks came back. Asking for the lines
        // around line 2,625 of a book returned nothing at all, because the chunks holding
        // those lines did not rank for their own filename. Fetching a known span is a
        // lookup; ranking has no business in it.
        var chunks = await vectors.GetFileChunksAsync(
            target.Set.CollectionName, target.Set.Id, filePath, ct);

        // A file_path is relative to its source root, so within a corpus it is not unique.
        // Two sources that both hold "Installation Guide.pdf" return the chunks of both
        // here, and stitching them interleaves two different books into one passage with
        // line numbers on it. FileSources picks the one with the most chunks, and the
        // header says that it did.
        var file = await FileSources.ResolveAsync(chunks, documents, target.Corpus.Id, filePath, ct);
        chunks = file.Chunks;

        var lo = Math.Max(1, aroundLine - before);
        var hi = aroundLine + after;

        // Out of the document where there is one, so the window is the caller's range and
        // not the span of whatever chunks happen to cover it, and so it cannot have a hole
        // in it. The document is the chosen source's: the read is by source id, so a path
        // two sources hold resolves to the file whose chunks are being shown.
        if (chunks.Count > 0)
        {
            var document = await documents.ForAsync(
                target.Corpus.Id, target.Set.Id, filePath, file.SourceId, ct);

            if (document is not null)
            {
                var (text, gotLo, gotHi) = Passage.Window(document.Text, lo, hi);

                if (gotHi < gotLo)
                    throw new McpException(
                        $"'{Echo(filePath)}' in corpus '{Echo(corpus)}' has no line {aroundLine}; "
                        + $"it runs to line {document.Text.AsSpan().Count('\n') + 1}.");

                return $"{OneLine(filePath)}:{gotLo}-{gotHi} (corpus: {OneLine(corpus)})\n{WarningLine(file)}\n"
                     + Passage.Stitch([(gotLo, gotHi, text)], lineNumbers);
            }
        }

        var pieces = chunks
            .Where(h => h.EndLine >= lo && h.StartLine <= hi)
            .ToList();

        // list_files shows files that have nothing to read, so their paths are not reported as unknown.
        if (chunks.Count == 0
            && Unreadable(filePath, corpus, await documents.StatusAtAsync(target.Corpus.Id, target.Set.Id, filePath, ct))
                is { } unreadable)
            throw new McpException(unreadable);

        if (pieces.Count == 0)
            throw new McpException(chunks.Count == 0
                ? $"No indexed file '{Echo(filePath)}' in corpus '{Echo(corpus)}'. " +
                  "Check that the path is one that search_index or list_files returned, without the line range or anchor after it."
                : $"'{Echo(filePath)}' is indexed in corpus '{Echo(corpus)}' but has no content around line " +
                  $"{aroundLine}; it spans lines {chunks.Min(c => c.StartLine)}-{chunks.Max(c => c.EndLine)}.");

        // The window, not the span of the chunks overlapping it. `before` and `after` are
        // documented as lines, and a caller budgeting context should get what it asked
        // for: one line either side used to return a whole chunk, forty lines in docs/.
        var shownLo = Math.Max(lo, pieces[0].StartLine);
        var shownHi = Math.Min(hi, pieces[^1].EndLine);

        var header = $"{OneLine(filePath)}:{shownLo}-{shownHi} (corpus: {OneLine(corpus)})\n{WarningLine(file)}";
        return header + "\n" +
               Passage.Stitch(pieces.Select(p => (p.StartLine, p.EndLine, p.Content)), lineNumbers, (lo, hi));
    }

    /// <summary>
    /// The line that tells a reader a path is held by several sources of the corpus, with its
    /// newline, or nothing when it is held by one. Shared by every text read of a file by
    /// path: <c>get_context</c> and the file resource.
    /// </summary>
    internal static string WarningLine(FileSource file) =>
        file.Warning is { } warning ? $"! {Echo(warning, MessageMax)}\n" : string.Empty;

    [McpServerTool(Name = "index_refresh")]
    [Description("Start indexing the changed files of a corpus. The call returns at once and indexing runs in the background. Use this when files have changed and search still returns the old text.")]
    public static async Task<string> IndexRefreshAsync(
        RequestContext rc,
        ScopeResolver scopes,
        IndexJobQueue queue,
        [Description("Corpus name, as given by list_corpora.")] string corpus,
        [Description("Index every file again, including unchanged ones. This is slow, so use it only if you think the index of the corpus is damaged.")] bool full = false,
        CancellationToken ct = default)
    {
        Require(rc, Scopes.Ingest);

        Corpus target;
        try { target = await scopes.ResolveWritableAsync(rc.RequirePrincipal(), corpus, ct); }
        catch (ScopeResolutionException ex) { throw Refusal(ex.Message); }

        var job = await queue.EnqueueAsync(target.Id, full ? JobKind.Full : JobKind.Refresh, ct: ct);

        // Never blocks: indexing a large repository outlasts any sensible tool timeout.
        return $"Queued {(full ? "full" : "incremental")} reindex of '{OneLine(target.Name)}' as job {job.Id} " +
               $"(state: {job.State.ToString().ToLowerInvariant()}). Poll index_status for progress.";
    }

    [McpServerTool(Name = "index_status")]
    [Description("Show whether a corpus is ready or still being indexed, how many files it has, and its last error. Use this to find out why a search returned nothing.")]
    public static async Task<string> IndexStatusAsync(
        RequestContext rc,
        ScopeResolver scopes,
        CatalogDbContext db,
        IOptions<DexiconOptions> opts,
        [Description("Corpus name. Leave this out for every corpus you can access. Name one to see its sources, and the files that were skipped or failed.")] string? corpus = null,
        CancellationToken ct = default)
    {
        Require(rc, Scopes.Search);
        var principal = rc.RequirePrincipal();

        List<Corpus> targets;
        if (string.IsNullOrWhiteSpace(corpus))
        {
            targets = await scopes.VisibleAsync(principal, ct);
        }
        else
        {
            try { targets = (await scopes.ResolveReadableAsync(principal, [corpus], ct)).Corpora.ToList(); }
            catch (ScopeResolutionException ex) { throw Refusal(ex.Message); }
        }

        if (targets.Count == 0) return $"Key '{OneLine(principal.Name)}' can reach no corpora.";

        var sb = new StringBuilder();
        foreach (var c in targets)
        {
            var summary = await CorpusEndpoints.Summarise(db, c, opts.Value.Indexing, ct);
            // By QueuedUtc, not StartedUtc: a job that has been QUEUED but not yet started
            // is the latest news about this corpus, and ordering on StartedUtc reported
            // the previous job instead -- so index_status said "succeeded" to an agent
            // whose reindex was still sitting in the queue.
            var job = await db.Jobs.Where(j => j.CorpusId == c.Id)
                .OrderByDescending(j => j.QueuedUtc).ThenByDescending(j => j.Id)
                .FirstOrDefaultAsync(ct);

            sb.Append($"{OneLine(c.Name)}: {summary.State}\n");
            sb.Append($"  {summary.FileCount:N0} {UnitFor(summary.Sources, summary.FileCount)} indexed, {summary.ChunkCount:N0} chunks");
            if (summary.SkippedCount > 0) sb.Append($", {summary.SkippedCount:N0} skipped");
            if (summary.FailedCount > 0) sb.Append($", {summary.FailedCount:N0} failed");
            sb.Append('\n');
            foreach (var set in summary.ChunkSets)
            {
                sb.Append($"  {(set.IsDefault ? "*" : " ")} {OneLine(set.Name)}: {set.State}, ");
                sb.Append($"{OneLine(set.EmbeddingModel)} ({set.EmbeddingDimensions}d), {set.ChunkCount:N0} chunks");
                if (set.PendingCount > 0) sb.Append($", {set.PendingCount:N0} pending");
                if (set.FailedCount > 0) sb.Append($", {set.FailedCount:N0} failed");
                sb.Append('\n');
            }
            sb.Append($"  last indexed: {(c.LastIndexedUtc is { } t ? $"{t:u}" : "never")}\n");

            if (job is not null)
            {
                sb.Append($"  latest job {job.Id}: {job.State.ToString().ToLowerInvariant()}");
                if (job.Phase is { Length: > 0 }) sb.Append($" ({Echo(job.Phase)})");
                if (job.State == JobState.Running && job.FilesTotal > 0)
                {
                    var processed = job.FilesDone + job.FilesSkipped + job.FilesFailed;
                    // No percentage while a source is being listed: its files are not in the total yet.
                    sb.Append(job.Phase == "discover"
                        ? $" — {processed:N0} {UnitFor(summary.Sources, processed)} done, more being listed"
                        : $" — {100.0 * processed / job.FilesTotal:F0}% ({processed:N0}"
                            + $" / {job.FilesTotal:N0} {UnitFor(summary.Sources, job.FilesTotal)})");
                }
                sb.Append('\n');
                if (job.Error is { Length: > 0 }) sb.Append($"  error: {Echo(job.Error, MessageMax)}\n");
            }

            // Workspace sources only, as the HTTP report does. A git-history source has a
            // root and reads none of the files under it, so counting it would make a
            // repository look covered and hide the gap that says to add a file source.
            var leftOut = new List<SourceCoverage.LeftOut>();
            sb.Append(RenderCoverage(SourceCoverage.Find(
                opts.Value.Indexing.WorkspaceRoot,
                summary.Sources
                    .Where(s => string.Equals(s.Kind, nameof(SourceKind.Workspace),
                                StringComparison.OrdinalIgnoreCase))
                    .Select(s => new SourceCoverage.SourceRoot(s.RootPath, s.MaxFileBytes)),
                opts.Value.Indexing.DocumentMaxBytes, leftOut: leftOut, ct: ct)));
            sb.Append(RenderCoverageNotChecked(leftOut));

            // The detail for one corpus asked about by name: what each source reads, and
            // which files it left out and why. It stopped at counts, so "why is this file
            // not found" ended at "see the UI". Not for the unnamed listing, where it would
            // be every source and file of every corpus in one tool result.
            if (targets.Count == 1 && !string.IsNullOrWhiteSpace(corpus))
            {
                sb.Append(RenderSources(summary.Sources, summary.Defaults));
                sb.Append(RenderProblemFiles(await ProblemFilesAsync(db, summary, ct)));

                // What this key has asked to have removed and how it was decided, for a key that
                // can ask. Its own only: another key's requests are not its to read.
                if (principal.Has(Scopes.Propose))
                    sb.Append(await ProposeTools.RenderOwnAsync(db, principal, c.Id, ct));
                if (principal.Has(Scopes.ConfigureWithApproval))
                    sb.Append(await ConfigRequestService.RenderOwnAsync(db, principal, c, ct));
            }

            sb.Append('\n');
        }

        if (string.IsNullOrWhiteSpace(corpus))
            sb.Append("Name a corpus for its sources and filters, and the files it skipped, failed or found empty with the reason for each.\n");

        return sb.ToString();
    }

    /// <summary>
    /// What each source reads and how it is filtered, so an agent can say why a file is or
    /// is not in the index, and whether a filter belongs to the source or the corpus.
    /// </summary>
    internal static string RenderSources(IReadOnlyList<SourceSummary> sources, CorpusDefaults? defaults)
    {
        if (sources.Count == 0) return "  sources: none\n";

        var sb = new StringBuilder("  sources:\n");
        foreach (var s in sources)
        {
            var where = s.RootPath switch { null => "", "" => "the workspace root", var p => OneLine(p) };

            if (string.Equals(s.Kind, "githistory", StringComparison.OrdinalIgnoreCase))
            {
                var git = s.Git ?? new GitHistoryOptions();
                // Stashes and the untracked files they held are documents of the source too, and not commits.
                var unit = git.IncludeStashes ? "document" : "commit";
                sb.Append($"    commit history of {where}: {s.FileCount:N0} {(s.FileCount == 1 ? unit : unit + "s")}, follows {OneLine(git.Ref)}");
                if (s.Tracking is { } tracking && Distance(tracking) is { } distance)
                    sb.Append($" ({distance})");
                var holds = new[] { git.IncludeMessage ? "message" : null, git.IncludeStat ? "stat" : null, git.IncludeDiff ? "diff" : null }
                    .Where(p => p is not null).ToList();
                sb.Append($"; holds {(holds.Count == 0 ? "sha, author and date only" : string.Join(", ", holds))}");
                if (git.IncludeMerges) sb.Append("; merges included");
                if (git.IncludeStashes) sb.Append("; stashes included");
                if (git.MaxCommits is { } max) sb.Append($"; newest {max:N0}{(git.KeepIndexed ? ", kept once indexed" : "")}");
                if (git.Since is { } since) sb.Append($"; since {since:yyyy-MM-dd}");
                if (s.IncludeGlobs.Count > 0)
                {
                    sb.Append($"; only paths {Globs(s.IncludeGlobs)}");
                    // The paths are the include globs, which a history source can take from
                    // the corpus like a file source does.
                    if (defaults?.IncludeGlobs is not null && s.OwnIncludeGlobs is null) sb.Append(" (from the corpus defaults)");
                }
                if (s.NewestCommit is { } newest) sb.Append($"; newest {newest.Sha[..7]}, {newest.AuthoredUtc:yyyy-MM-dd}");
                sb.Append('\n');
                continue;
            }

            if (string.Equals(s.Kind, "upload", StringComparison.OrdinalIgnoreCase))
            {
                sb.Append($"    uploaded documents: {s.FileCount:N0}, attached in the UI\n");
                continue;
            }

            // "found", not "indexed": the source counts every file it holds a row for, failed
            // and empty ones included, where the corpus line above counts only the indexed.
            sb.Append($"    files under {where}: {s.FileCount:N0} {(s.FileCount == 1 ? "file" : "files")} found; ");
            sb.Append($".gitignore {(s.UseGitignore ? "respected" : "ignored")}");

            // Always, whatever the .gitignore setting. A file an ignore file or a filter
            // excludes is dropped in the walk without a row, so it never appears among the
            // problem files below, and this line is the only sign that one may have.
            sb.Append("; .dexiconignore respected");
            sb.Append($"; code and text up to {Bytes(s.MaxFileBytes)}");
            if (s.IncludeGlobs.Count > 0) sb.Append($"; only {Globs(s.IncludeGlobs)}");
            if (s.ExcludeGlobs.Count > 0) sb.Append($"; not {Globs(s.ExcludeGlobs)}");

            // Which of those the corpus sets rather than the source, so a change is made in
            // the place that owns the value. A glob list is named only when it is shown: a
            // corpus that sets an empty one has nothing on the line to attribute.
            var fromCorpus = new[]
            {
                defaults?.UseGitignore is not null && s.OwnUseGitignore is null ? ".gitignore" : null,
                defaults?.MaxFileBytes is not null && s.OwnMaxFileBytes is null ? "size" : null,
                defaults?.IncludeGlobs is { Count: > 0 } && s.OwnIncludeGlobs is null ? "only" : null,
                defaults?.ExcludeGlobs is { Count: > 0 } && s.OwnExcludeGlobs is null ? "not" : null,
            }.Where(f => f is not null).ToList();
            if (fromCorpus.Count > 0) sb.Append($" (from the corpus defaults: {string.Join(", ", fromCorpus)})");
            sb.Append('\n');
        }

        return sb.ToString();
    }

    /// <summary>
    /// How far the followed branch was from its upstream at the last pass, or null where
    /// nothing was observed. Up to date is said, so it reads differently from no tracking at
    /// all, and the fetch is dated only when its time is known.
    /// </summary>
    internal static string? Distance(GitTracking tracking)
    {
        if (tracking.Upstream is not { } up) return null;

        // A ref name can hold U+0085 or U+202A, which git accepts.
        var upstream = OneLine(up.ShortName);
        string where;
        if (up.Gone) where = $"its upstream {upstream} is gone";
        else if (up.Behind is null && up.Ahead is null) return null;
        else where = (up.Behind ?? 0, up.Ahead ?? 0) switch
        {
            (0, 0) => $"up to date with {upstream}",
            (var behind, 0) => $"{behind} behind {upstream}",
            (0, var ahead) => $"{ahead} ahead of {upstream}",
            var (behind, ahead) => $"{behind} behind and {ahead} ahead of {upstream}",
        };

        return tracking.LastFetchUtc is { } fetched
            ? $"{where} as of the fetch at {fetched:yyyy-MM-dd HH:mm} UTC"
            : where;
    }

    /// <summary>Files of one status in the default chunk set: how many, and the first few by path with their reason.</summary>
    internal sealed record ProblemFiles(string Status, int Total, IReadOnlyList<(string Path, string? Reason)> Sample);

    private const int ProblemSample = 10;

    private static async Task<IReadOnlyList<ProblemFiles>> ProblemFilesAsync(
        CatalogDbContext db, CorpusSummary summary, CancellationToken ct)
    {
        var set = summary.ChunkSets.FirstOrDefault(s => s.IsDefault);
        if (set is null) return [];

        var sourceIds = summary.Sources.Select(s => s.Id).ToList();
        var roots = summary.Sources.ToDictionary(s => s.Id, s => s.RootPath);
        var groups = new List<ProblemFiles>();

        foreach (var status in new[] { FileStatus.Failed, FileStatus.Skipped, FileStatus.Empty })
        {
            var q = CorpusEndpoints.FilesOf(db, sourceIds, set.Id, status.ToString(), null);
            var total = await q.CountAsync(ct);
            if (total == 0) continue;

            var rows = await q.OrderBy(x => x.File.RelativePath).ThenBy(x => x.File.Id).Take(ProblemSample)
                .Select(x => new { x.File.SourceId, x.File.RelativePath, x.State!.StatusDetail })
                .ToListAsync(ct);

            // A path is relative to its source, and a corpus with several sources can hold the
            // same one twice, so each is shown under its source's root.
            groups.Add(new ProblemFiles(status.ToString().ToLowerInvariant(), total,
                rows.Select(r => (
                    roots.GetValueOrDefault(r.SourceId) is { Length: > 0 } root ? $"{root}/{r.RelativePath}" : r.RelativePath,
                    r.StatusDetail)).ToList()));
        }

        return groups;
    }

    internal static string RenderProblemFiles(IReadOnlyList<ProblemFiles> groups)
    {
        var sb = new StringBuilder();
        foreach (var g in groups)
        {
            sb.Append($"  {g.Status}: {g.Total:N0}\n");
            foreach (var (path, reason) in g.Sample)
            {
                sb.Append($"    {OneLine(path)}");
                if (reason is { Length: > 0 })
                {
                    // One line each: a reason is often an exception message, and a stack of
                    // them would push the rest of the report out of the result.
                    var line = OneLine(reason).Trim();
                    sb.Append($" — {(line.Length > 160 ? line[..157] + "..." : line)}");
                }
                sb.Append('\n');
            }
            if (g.Total > g.Sample.Count) sb.Append($"    ... and {g.Total - g.Sample.Count:N0} more\n");
        }
        return sb.ToString();
    }

    private static string Bytes(long b) => b switch
    {
        >= 1L << 30 => $"{b / (double)(1L << 30):0.#} GB",
        >= 1L << 20 => $"{b / (double)(1L << 20):0.#} MB",
        >= 1L << 10 => $"{b / (double)(1L << 10):0.#} KB",
        _ => $"{b} bytes",
    };

    /// <summary>A path as one line, as <see cref="LogText.OneLine"/> holds it.</summary>
    internal static string OneLine(string path) => LogText.OneLine(path);

    /// <summary>
    /// The most characters of a caller's value that an error repeats: the length a corpus name may have
    /// (<see cref="CorpusConfiguration.NameMax"/>, which is <see cref="ScopeResolver.ShownMax"/>), so a
    /// name that exists is never cut.
    /// </summary>
    internal const int EchoMax = ScopeResolver.ShownMax;

    /// <summary>
    /// The most characters of a whole error, which is written here but can hold a caller's value (the
    /// resolver's messages quote the corpus name as sent).
    /// </summary>
    internal const int MessageMax = 4_000;

    /// <summary>
    /// A caller's value as an error repeats it, as <see cref="LogText.Echo"/> holds it. The SDK returns the
    /// message of an <see cref="McpException"/> to the caller and a log can carry it, so a line break in the
    /// value could begin a line that reads as another entry.
    /// </summary>
    internal static string Echo(string? value, int max = EchoMax) => LogText.Echo(value, max);

    /// <summary>
    /// A refusal whose message was composed elsewhere: by <see cref="ScopeResolver"/> (read and write scope),
    /// by <see cref="CorpusConfiguration"/> and by <see cref="Dexicon.Api.ProposalService"/> (their refusals), or
    /// by a tool from one of those and a hint. Each can quote what the caller sent, so the message is held to one
    /// line and to <see cref="MessageMax"/>.
    /// </summary>
    internal static McpException Refusal(string message) => new(Echo(message, MessageMax));

    /// <summary>
    /// A name as a JSON string, for a call an agent will be told to make: <c>"a\"b"</c> and not
    /// <c>"a"b"</c>. A name may hold a quote or a backslash, and an older catalogue's may hold a
    /// line break, which goes through <see cref="OneLine"/> first.
    /// </summary>
    internal static string Quoted(string value) =>
        System.Text.Json.JsonSerializer.Serialize(OneLine(value), Literal);

    private static string Globs(IReadOnlyList<string> globs) => string.Join(", ", globs.Select(OneLine));

    /// <summary>
    /// What a corpus's count is counting.
    ///
    /// A git-history source's units are commits, so a corpus made only of them saying
    /// "201 files indexed" contradicts the source summary the same agent can read. A
    /// corpus holding both kinds is counting two different things at once and neither
    /// word is true of the total, so it says "documents", which is true of either.
    /// </summary>
    internal static string UnitFor(IReadOnlyList<SourceSummary> sources, int n)
    {
        var history = nameof(SourceKind.GitHistory);
        var kinds = sources.Select(s => s.Kind).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var one = !kinds.Contains(history, StringComparer.OrdinalIgnoreCase) ? "file"
            : kinds.Count == 1 ? "commit"
            : "document";

        return n == 1 ? one : one + "s";
    }

    /// <summary>
    /// Files no source covers. Not skipped, not failed, not counted: absent, and absence
    /// has no row in any of the figures above it. An agent that searches for one of these
    /// gets other documents back, which is indistinguishable from a ranking result, so the
    /// wording has to say what to do about it.
    ///
    /// Capped at five files per directory. The whole list belongs in the UI; what an agent
    /// needs here is to know the corpus has a hole and roughly where.
    /// </summary>
    internal static string RenderCoverage(IReadOnlyList<SourceCoverage.Gap> gaps)
    {
        if (gaps.Count == 0) return string.Empty;

        var sb = new StringBuilder();
        foreach (var gap in gaps)
        {
            var where = gap.DirectoryRelativePath.Length == 0
                ? "the workspace root"
                : OneLine(gap.DirectoryRelativePath);

            var one = gap.Files.Count == 1;
            sb.Append($"  NOT INDEXED: {gap.Files.Count:N0} {(one ? "file" : "files")} in {where} {(one ? "is" : "are")} ");
            sb.Append($"in no source, although its subfolders are. Search cannot return {(one ? "it" : "them")}.\n");

            foreach (var file in gap.Files.Take(5))
                sb.Append($"    {OneLine(file)}\n");
            if (gap.Files.Count > 5)
                sb.Append($"    ... and {gap.Files.Count - 5:N0} more\n");

            sb.Append($"  Add a source on {where}, or move {(one ? "the file" : "the files")} into one of its subfolders.\n");
        }

        return sb.ToString();
    }

    /// <summary>
    /// The directories the coverage check could not look at because an ignore file in them is unusable. Without this the
    /// advisory above reads as "nothing uncovered" for a directory it never read. At most five are named; the reason
    /// is text from the tree and is held to one line.
    /// </summary>
    internal static string RenderCoverageNotChecked(IReadOnlyList<SourceCoverage.LeftOut> leftOut)
    {
        if (leftOut.Count == 0) return string.Empty;

        var sb = new StringBuilder();
        foreach (var item in leftOut.Take(5))
        {
            var where = item.DirectoryRelativePath.Length == 0
                ? "the workspace root"
                : OneLine(item.DirectoryRelativePath);

            sb.Append($"  COVERAGE NOT CHECKED: {where}, because {Echo(item.Reason, MessageMax)}. ");
            sb.Append("Files there that no source covers are not listed.\n");
        }

        if (leftOut.Count > 5)
            sb.Append($"  ... and {leftOut.Count - 5:N0} more directories not checked\n");

        return sb.ToString();
    }

    internal static void Require(RequestContext rc, string scope)
    {
        var principal = rc.Principal
            ?? throw new McpException("Not authenticated. Add an Authorization: Bearer dex_… header to the MCP server configuration.");

        if (!principal.Has(scope))
            throw new McpException(
                $"This key has scopes [{string.Join(", ", principal.Scopes)}] and needs '{scope}'. " +
                "Whoever runs Dexicon can grant it on the Access page.");
    }
}
