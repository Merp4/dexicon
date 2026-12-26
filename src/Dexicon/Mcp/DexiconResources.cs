using System.Text;
using System.Text.Json;
using Dexicon.Api;
using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Core.Configuration;
using Dexicon.Core.Documents;
using Dexicon.Core.Search;
using Dexicon.Core.Vectors;
using Dexicon.Infrastructure;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Dexicon.Mcp;

/// <summary>
/// The MCP resource surface, as specified in docs/06-mcp-surface.md.
///
/// Resources are for BROWSING; tools are for asking questions. A client with a resource
/// picker can let someone attach "this corpus" or "that file" to a conversation without
/// the model having to guess a search query first. Everything here is read-only.
///
/// Scope resolution is the same as search's, deliberately: a corpus a key cannot search
/// must not become readable merely because it was reached by URI instead. What a key can
/// reach is the whole of the model, and a second way in is a second way to get it wrong.
/// </summary>
[McpServerResourceType]
public sealed class DexiconResources
{
    [McpServerResource(
        UriTemplate = "dexicon://corpus/{name}",
        Name = "corpus",
        Title = "Corpus summary",
        MimeType = "application/json")]
    [System.ComponentModel.Description(
        "A corpus's configuration and current state as JSON: sources, file and chunk counts, embedding model, chunking settings.")]
    public static async Task<string> CorpusAsync(
        RequestContext rc,
        ScopeResolver scopes,
        CatalogDbContext db,
        IOptions<DexiconOptions> opts,
        string name,
        CancellationToken ct = default)
    {
        var target = await ResolveAsync(rc, scopes, name, ct);
        var summary = await CorpusEndpoints.Summarise(db, target.Corpus, opts.Value.Indexing, ct);
        return JsonSerializer.Serialize(summary, JsonOptions.Web);
    }

    [McpServerResource(
        UriTemplate = "dexicon://corpus/{name}/file/{+path}",
        Name = "corpus-file",
        Title = "Indexed file text",
        MimeType = "text/plain")]
    [System.ComponentModel.Description(
        "The full extracted text of one indexed file. Use the file path from search_index, without the line range or anchor after it.")]
    public static async Task<string> FileAsync(
        RequestContext rc,
        ScopeResolver scopes,
        IVectorStore vectors,
        DocumentReader documents,
        string name,
        string path,
        CancellationToken ct = default)
    {
        var target = await ResolveAsync(rc, scopes, name, ct);
        var corpus = target.Corpus;

        // Read from what was EXTRACTED, not from disk: an uploaded PDF has no file to
        // read, and the original would in any case differ from what was indexed.
        //
        // A FILTER, not a search. Reconstructing a file is a lookup, and an early version
        // of this used keyword search, which let relevance decide which parts of the file
        // came back. A reader asking for a file got a plausible-looking one with holes in
        // it, disclosed only by the gap markers.
        var chunks = await vectors.GetFileChunksAsync(
            target.Set.CollectionName, target.Set.Id, path, ct);

        if (chunks.Count == 0)
        {
            // Indexed and empty is not the same as absent, and a scanned PDF is the
            // first. Saying the path is wrong sends the reader to check a right one.
            var state = await documents.StatusAtAsync(corpus.Id, target.Set.Id, path, ct);

            throw new McpException(state is { Status: FileStatus.Empty } empty
                ? $"'{DexiconTools.Echo(path)}' is indexed in corpus '{DexiconTools.Echo(corpus.Name)}' and has no text: " +
                  $"{DexiconTools.Echo(empty.Detail ?? "no extractable text content", DexiconTools.MessageMax)}."
                : $"No indexed file '{DexiconTools.Echo(path)}' in corpus '{DexiconTools.Echo(corpus.Name)}'. " +
                  "Use the path from search_index, without the line range or anchor after it; browse dexicon://corpus/" +
                  $"{DexiconTools.Echo(corpus.Name)} for what the corpus contains.");
        }

        // A path two sources of the corpus hold is two files. The one with the most chunks
        // is read, and the header says there is another.
        var file = await FileSources.ResolveAsync(chunks, documents, corpus.Id, path, ct);

        // The stored document where there is one. Stitching the chunks back together is
        // the fallback, and it is a reconstruction: it can only return the lines the
        // index happens to hold, and marks the ones it cannot account for.
        var document = await documents.ForAsync(corpus.Id, target.Set.Id, path, file.SourceId, ct);

        var sb = new StringBuilder();
        sb.Append(DexiconTools.OneLine(path)).Append(" (corpus: ").Append(DexiconTools.OneLine(corpus.Name)).Append(")\n")
          .Append(DexiconTools.WarningLine(file)).Append('\n');
        sb.Append(document?.Text
            ?? Passage.Stitch(file.Chunks.Select(h => (h.StartLine, h.EndLine, h.Content))));
        return sb.ToString();
    }

    /// <summary>
    /// Authenticate, authorise, and resolve the corpus, in that order and once, so
    /// there is a single place where a resource read can be allowed.
    /// </summary>
    private static async Task<ScopedCorpus> ResolveAsync(
        RequestContext rc, ScopeResolver scopes, string name, CancellationToken ct)
    {
        var principal = rc.Principal
            ?? throw new McpException(
                "Not authenticated. Add an Authorization: Bearer dex_… header to the MCP server configuration.");

        if (!principal.Has(Scopes.Search))
            throw new McpException(
                $"This key has scopes [{string.Join(", ", principal.Scopes)}] and needs '{Scopes.Search}'.");

        try
        {
            // `name` may be `corpus` or `corpus:set`: the same addressing search uses.
            var scope = await scopes.ResolveReadableAsync(principal, [name], ct);
            return scope.Targets[0];
        }
        catch (ScopeResolutionException ex)
        {
            // Carries the list of visible corpora, which is what makes it recoverable.
            throw DexiconTools.Refusal(ex.Message);
        }
    }
}
