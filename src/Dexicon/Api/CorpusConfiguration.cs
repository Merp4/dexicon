using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Core.Configuration;
using Dexicon.Core.Documents;
using Dexicon.Core.Embedding;
using Dexicon.Core.Indexing;
using Dexicon.Core.Vectors;
using Dexicon.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Dexicon.Api;

/// <summary>A change to a corpus or a source, refused, in the words every caller is shown.</summary>
/// <param name="Status">The HTTP status the API answers with.</param>
/// <param name="AgentDetail">
/// What an MCP tool says instead of <paramref name="Detail"/>, when <paramref name="Detail"/> carries text the
/// repository did not write, such as a provider's error. Null where <paramref name="Detail"/> is safe to show.
/// </param>
/// <param name="KeptSetId">
/// A chunk set a removal refused to delete after its vectors were deleted. The caller queues a refresh of it
/// (<see cref="CorpusConfiguration.FollowUpAsync"/>) once the refusal is decided, and not before: queuing saves
/// the context, which a proposal being approved shares with the removal.
/// </param>
public sealed record ConfigRefusal(string Title, string Detail, int Status, string? AgentDetail = null, string? KeptSetId = null)
{
    /// <summary>
    /// The problem response. A detail that only repeats the title is left out, because the UI joins the two
    /// as "title: detail".
    /// </summary>
    public IResult ToResult() => Results.Problem(
        title: Title, detail: string.Equals(Detail, Title, StringComparison.Ordinal) ? null : Detail, statusCode: Status);
}

/// <summary>What a saved corpus change altered, passed to the caller's callback.</summary>
public readonly record struct CorpusChange(bool Description, bool Filters);

/// <summary>
/// What a change produced, or why it was refused. Exactly one is set, except from a call made with
/// <c>checkOnly</c>, where neither is set when the change would be accepted.
/// </summary>
public sealed record ConfigOutcome<T>(T? Value, ConfigRefusal? Refusal)
{
    public static implicit operator ConfigOutcome<T>(T value) => new(value, null);
    public static implicit operator ConfigOutcome<T>(ConfigRefusal refusal) => new(default, refusal);
}

/// <summary>
/// Creating and changing corpora and sources, for every caller allowed to.
///
/// The rules a change is judged by lived in the API's handlers, where the UI was their only
/// caller. Agents are about to make the same changes over MCP, and two copies of the rules
/// would drift until one door accepted what the other refused. So they live here, and each
/// caller decides only whether its principal may ask and which corpus it means.
/// </summary>
public sealed class CorpusConfiguration(
    CatalogDbContext db,
    IVectorStore vectors,
    IEmbeddingService embedder,
    IOptions<DexiconOptions> opts,
    IndexJobQueue queue,
    SweepQueue sweeps,
    ILogger<CorpusConfiguration> log)
{
    /// <summary>Where the workspace is and what a source follows by default.</summary>
    internal IndexingOptions Indexing => opts.Value.Indexing;

    /// <summary>
    /// A workspace path in the spelling a source's root is stored and compared in (<see cref="WorkspaceDiscovery.Canonical"/>
    /// against this instance's workspace root), so a caller can tell whether two spellings name one folder.
    /// </summary>
    public string CanonicalRoot(string? path) => WorkspaceDiscovery.Canonical(Indexing.WorkspaceRoot, path);

    /// <summary>
    /// What an MCP tool says for a path the workspace resolver refused. The resolver's message names where a
    /// link leads, which is the host's own path.
    /// </summary>
    private const string WorkspacePathAgentDetail =
        "The path is outside the workspace, or passes through a link, and links are not followed. "
        + "list_folders shows what is mounted.";

    /// <summary>
    /// The length the model declares for a corpus name. It is <see cref="ScopeResolver.ShownMax"/>, the most that an
    /// error repeats of a name, so a name that exists is never cut in an error.
    /// </summary>
    internal const int NameMax = ScopeResolver.ShownMax;

    /// <summary>
    /// Held from the last name check to the insert, which makes the two one step. The unique
    /// index compares names exactly, so "Notes" and "notes" created at the same moment would
    /// both pass it. Dexicon is one process owning its catalogue (D-01), and this is blind to
    /// a second process writing the same file.
    ///
    /// Also held while a key's reach is replaced. A creation reads whether its key reaches every
    /// corpus and adds the new corpus to its mapping if not, and the admin could set the key to
    /// every corpus between the two: the key would be left with a mapping to the corpus it just
    /// made, which an unrestricted key does not keep.
    ///
    /// Held too while a key is created for chosen corpora, from the check that they exist to the save
    /// of its rows, and while a corpus is removed, so that the two cannot interleave. The same for a selection, from the
    /// checks on the corpora it reads to the save.
    /// </summary>
    internal static readonly SemaphoreSlim Naming = new(1, 1);

    /// <summary>
    /// A conflict when a corpus already holds this name, compared as
    /// <see cref="Dexicon.Core.Auth.ScopeResolver"/> resolves one: ordinal, ignoring case. The column
    /// has no collation, so its unique index compares exactly, and SQLite's NOCASE folds
    /// ASCII only. Neither refuses "å" beside "Å", and one name would then resolve to either
    /// corpus. The comparison is therefore made here, over the names read whole, since there
    /// are tens of them.
    ///
    /// An id is an address too: the resolver matches a name or an id, the id exactly, so a
    /// corpus named with another's id would resolve to either of the two.
    /// </summary>
    private async Task<ConfigRefusal?> TakenAsync(string name, CancellationToken ct, string? renaming = null)
    {
        // The corpus being renamed is not in its own way: a change of case alone is a rename.
        var corpora = await db.Corpora.Where(c => c.Id != renaming).Select(c => new { c.Id, c.Name }).ToListAsync(ct);

        // The refusals do not repeat the other corpus's stored name. The caller may be a key that does not
        // reach that corpus, and names are global, so that the name is taken is all it is told.
        if (corpora.Exists(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
            return new ConfigRefusal(
                "Corpus already exists",
                "A corpus with that name already exists. Names are unique, ignoring case, " +
                "because the name is what an agent passes to search_index.",
                409);

        if (corpora.Exists(c => string.Equals(c.Id, name, StringComparison.Ordinal)))
            return new ConfigRefusal(
                "Name is another corpus's id",
                $"'{name}' is the id of a corpus, and a corpus is addressed by its " +
                "name or its id, so the name would reach either of them.",
                409);

        return null;
    }

    /// <param name="grantToKeyId">
    /// A key that is to reach the corpus it is creating. When the key is restricted to a
    /// mapping, the new corpus joins that mapping in the same save as the corpus, so a failure
    /// between the two cannot leave a corpus its creator cannot reach, and one it cannot create
    /// again by name. A key that reaches every corpus already reaches the new one.
    /// </param>
    /// <param name="committed">
    /// Called once the corpus is saved and before the work that can still fail after it, so a
    /// caller can record the creation where it became true. Without it a failure in the
    /// collection setup below is an exception with the corpus already there and nothing said.
    /// </param>
    /// <param name="defaults">
    /// The filters its sources are to inherit, saved with the corpus. A second call after
    /// creation had a window of its own, in which the corpus existed without them and a retry
    /// of the creation was refused as taken.
    /// </param>
    /// <param name="checkOnly">
    /// Judge the request and stop before anything is changed or the model is probed. A configuration request is
    /// judged by this when it is filed and when it is shown (D-56), so there is one copy of the rules.
    /// </param>
    public async Task<ConfigOutcome<Corpus>> CreateCorpusAsync(
        CreateCorpusRequest body, CancellationToken ct, string? grantToKeyId = null, Action<Corpus>? committed = null,
        CorpusDefaults? defaults = null, bool checkOnly = false)
    {
        // Judged before anything is built, as UpdateCorpusAsync judges its own.
        if (defaults is { MaxFileBytes: <= 0 })
            return new ConfigRefusal("Invalid size cap",
                "maxFileBytes must be greater than zero, or null to follow the server's setting.", 400);

        // A default is inherited by file sources and history sources alike.
        if (defaults is not null
            && CorpusEndpoints.UnusableGlobs(defaults.IncludeGlobs, defaults.ExcludeGlobs, SourceFilters.GlobReader.WalkAndGit)
                is { } badGlob)
            return badGlob;

        if (NameProblem(body.Name) is { } badName) return badName;

        // Compared as it will be stored, trimmed. Compared as sent, " notes " passed the check
        // and failed the unique index, which is a 500 where a 409 was promised. Checked here
        // so that a taken name does not wait on the model probe, and again at the insert.
        var name = body.Name.Trim();

        // The settings the default set is stored with, request first and configuration after, judged by the
        // rules a chunk set added later is. After the four checks on the name above, which need no query, and
        // before the taken-name query and the model probe, which cost a query and a call to the embedding
        // service for a request that is refused anyway. A refusal says whether a setting came from the
        // request or from the server's configuration.
        if (ChunkSettingRules.CheckNewCorpus(body.ChunkSize, body.ChunkOverlap, body.BoundaryMode, Indexing, out var chunking)
            is { } badChunking)
            return badChunking;

        if (await TakenAsync(name, ct) is { } early) return early;
        if (checkOnly) return new ConfigOutcome<Corpus>(null, null);

        var model = string.IsNullOrWhiteSpace(body.EmbeddingModel)
            ? opts.Value.Embedding.Model
            : body.EmbeddingModel.Trim();

        var provider = string.IsNullOrWhiteSpace(body.EmbeddingProvider)
            ? opts.Value.Embedding.Provider
            : body.EmbeddingProvider.Trim();

        var target = new EmbeddingTarget(provider, model);

        int dims;
        try
        {
            dims = await embedder.ProbeDimensionsAsync(target, ct);
        }
        catch (UnknownEmbeddingProviderException ex)
        {
            return new ConfigRefusal("Unknown embedding provider", ex.Message, 400);
        }
        catch (EmbeddingUnavailableException ex)
        {
            // Refuse rather than guess. A corpus created with the wrong dimension
            // count is unusable and the failure surfaces much later, as bad results.
            //
            // The provider's message can name its address, so a caller that is not the admin is given
            // AgentDetail, and the tool that shows it logs the message.
            return new ConfigRefusal(
                "Embedding model unavailable",
                $"Could not probe '{target}': {ex.Message}. The corpus was not created.",
                503,
                AgentDetail: $"The embedding service did not answer a probe of '{DexiconAuthMiddleware.OneLine(target.ToString())}'. "
                             + "The corpus was not created. Whoever runs Dexicon can see why in its log.");
        }

        var corpus = new Corpus
        {
            Id = Ulid.NewUlid().ToString(),
            Name = name,
            Description = body.Description,
            State = CorpusState.Ready,
            CreatedUtc = DateTime.UtcNow,
        };

        if (defaults is { } inherited)
        {
            corpus.DefaultUseGitignore = inherited.UseGitignore;
            corpus.DefaultMaxFileBytes = inherited.MaxFileBytes;
            corpus.DefaultIncludeGlobs = SourceFilters.Store(inherited.IncludeGlobs);
            corpus.DefaultExcludeGlobs = SourceFilters.Store(inherited.ExcludeGlobs);
        }

        // Every corpus is born with one set. Nothing else has to special-case the
        // "no sets yet" state, and the settings a caller passed at creation have a
        // home that is honest about what they configure.
        corpus.ChunkSets.Add(new ChunkSet
        {
            Id = Ulid.NewUlid().ToString(),
            CorpusId = corpus.Id,
            Name = "default",
            EmbeddingProvider = provider,
            EmbeddingModel = model,
            EmbeddingDimensions = dims,
            CollectionName = vectors.CollectionNameFor(target, dims),
            ChunkSize = chunking.Size,
            ChunkOverlap = chunking.Overlap,
            BoundaryMode = chunking.Mode,
            TitleContext = body.TitleContext ?? true,
            IsDefault = true,
            State = CorpusState.Ready,
            CreatedUtc = DateTime.UtcNow,
        });

        if (!string.IsNullOrWhiteSpace(body.WorkspacePath))
        {
            try { WorkspaceDiscovery.Resolve(Indexing.WorkspaceRoot, body.WorkspacePath); }
            catch (UnauthorizedAccessException ex)
            { return new ConfigRefusal("Invalid workspace path", ex.Message, 400, AgentDetail: WorkspacePathAgentDetail); }

            corpus.Sources.Add(CorpusEndpoints.FirstSource(corpus.Id,
                WorkspaceDiscovery.Canonical(Indexing.WorkspaceRoot, body.WorkspacePath)));
        }

        await Naming.WaitAsync(ct);
        try
        {
            if (await TakenAsync(name, ct) is { } taken) return taken;
            db.Corpora.Add(corpus);
            if (grantToKeyId is not null && await db.Tokens.AnyAsync(t => t.Id == grantToKeyId && !t.AllCorpora, ct))
                db.TokenCorpora.Add(new TokenCorpus { TokenId = grantToKeyId, CorpusId = corpus.Id });
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            Naming.Release();
        }

        committed?.Invoke(corpus);

        // Not cancellable either: the corpus is saved, and a cancel in this call threw before the
        // job below was queued.
        await vectors.EnsureCollectionAsync(corpus.ChunkSets[0].CollectionName, dims, CancellationToken.None);

        // Naming a folder is asking for it to be indexed. Without this the corpus is
        // created EMPTY and reports itself ready, and the only sign is a file count of
        // zero that reads like "this folder had nothing in it": the first thing a new
        // user does appears to do nothing until someone thinks to press Refresh.
        if (corpus.Sources.Count > 0)
        {
            // Not cancellable: the corpus and its source are saved, and a cancel before the job
            // left a corpus nothing reads until the next scheduled refresh.
            await queue.EnqueueAsync(corpus.Id, JobKind.Full, ct: CancellationToken.None);

            // And a sweep, which is the case D-32 was written for: a corpus created
            // while another is indexing would otherwise report nothing at all until
            // the job above reached the front of the queue.
            sweeps.Enqueue(corpus.Id);
        }

        return corpus;
    }

    /// <summary>
    /// What a corpus name must be, for a new corpus and a renamed one, and what a new chunk set's name must be,
    /// with <paramref name="what"/> as the words for it in the message. It is judged trimmed, which is how it is
    /// stored.
    /// </summary>
    internal static ConfigRefusal? NameProblem(string? requested, string what = "corpus")
    {
        if (string.IsNullOrWhiteSpace(requested))
            return new ConfigRefusal("Name is required", $"A {what} needs a name.", 400);

        var name = requested.Trim();

        // The model declares 200 and SQLite stores the column as unbounded TEXT, so nothing else
        // enforces it. A name is repeated in every listing and log line, and a description,
        // which an agent can also set, is capped at 500 for the same reason.
        if (name.Length > NameMax)
            return new ConfigRefusal(
                $"A {what} name is too long",
                $"A {what} name is at most {NameMax} characters; this one is {name.Length}.",
                400);

        // Shown on a line of its own in every listing, logged, and typed as an argument, so
        // a line break or an escape sequence in it breaks all three. U+2028 and U+2029 break
        // a line too, and char.IsControl does not count them.
        if (name.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
            return new ConfigRefusal(
                $"A {what} name cannot contain a control character",
                "A line break, tab or other control character in a name breaks every listing and log line "
                + "that shows it.",
                400);

        // ScopeResolver.Split reads everything after the first colon as a chunk set, so a
        // corpus named with one could be listed and never searched by its name.
        if (name.Contains(':'))
            return new ConfigRefusal(
                $"A {what} name cannot contain ':'",
                $"Colon separates corpus from chunk set in `corpus:set`, so a {what} named with one "
                + "could not be addressed by its name.",
                400);

        // Clients remove `.` and `..` from a path before they send it, percent-encoded or not. A DELETE for the
        // chunk set `..` arrives as a DELETE for its corpus.
        if (name is "." or "..")
            return new ConfigRefusal(
                $"A {what} cannot be named '{name}'",
                "In a URL, `.` and `..` mean this folder and the one above, so a request for that name would "
                + "reach something else.",
                400);

        // EncodedSlashInNames reads it as a slash in a URL.
        if (name.Contains("%2F", StringComparison.OrdinalIgnoreCase))
            return new ConfigRefusal(
                $"A {what} name cannot contain '%2F'",
                "In a URL it stands for a slash, so a request for that name would look for another one. "
                + "A name can contain '/' itself.",
                400);

        return null;
    }

    /// <summary>
    /// Gives a corpus another name. Its content, key mappings and vectors are held by id and do not move; a
    /// reference by the old name, such as an agent's instructions or a hook's setting, stops finding it. A
    /// request waiting for a decision, a removal or a configuration change, is renamed with it, so the approval
    /// screen names the corpus it would act on. The value says whether the name moved.
    /// </summary>
    public async Task<ConfigOutcome<bool>> RenameCorpusAsync(Corpus corpus, string? requested, CancellationToken ct)
    {
        if (NameProblem(requested) is { } bad) return bad;
        var name = requested!.Trim();
        string previous;

        await Naming.WaitAsync(ct);
        try
        {
            // Read again under the lock: the caller read the corpus before it, and another rename or a
            // removal can have run since.
            await db.Entry(corpus).ReloadAsync(ct);
            if (db.Entry(corpus).State == EntityState.Detached)
                return new ConfigRefusal("No such corpus", "The corpus was removed while this request waited.", 404);

            previous = corpus.Name;
            if (string.Equals(previous, name, StringComparison.Ordinal)) return false;
            if (await TakenAsync(name, ct, corpus.Id) is { } taken) return taken;

            // So that no removal is filed between the two writes with the old name.
            await ProposalService.Proposing.WaitAsync(ct);
            try
            {
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                corpus.Name = name;
                await db.SaveChangesAsync(ct);

                // Not the caller's token from here: a cancel would roll back a rename that is all but saved.

                // By filter and not on loaded rows: a decision made meanwhile takes its row out of the update,
                // where saving a loaded row would fail on its status.
                await db.Proposals.Where(p => p.CorpusId == corpus.Id && p.Status == ProposalStatus.Pending)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(p => p.CorpusName, name)
                        .SetProperty(p => p.TargetLabel, p => p.Kind == ProposalKind.Corpus ? name : p.TargetLabel),
                        CancellationToken.None);
                await db.ConfigRequests.Where(r => r.CorpusId == corpus.Id && r.Status == ProposalStatus.Pending)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.CorpusName, name), CancellationToken.None);
                await transaction.CommitAsync(CancellationToken.None);
            }
            finally
            {
                ProposalService.Proposing.Release();
            }
        }
        finally
        {
            Naming.Release();
        }

        log.LogInformation("Corpus {Previous} renamed to {Name}",
            DexiconAuthMiddleware.OneLine(previous), DexiconAuthMiddleware.OneLine(name));
        return true;
    }

    /// <summary>Changes a corpus's description and default filters. The value says whether the filters moved.</summary>
    /// <param name="committed">
    /// Called after a change is saved and before its refresh is queued, with what it altered, and
    /// not for a request that altered nothing. The refresh is queued after the save, so a failure
    /// there leaves the change in place, and a caller recording changes needs to know at the save.
    /// </param>
    public async Task<ConfigOutcome<bool>> UpdateCorpusAsync(
        Corpus corpus, UpdateCorpusRequest body, CancellationToken ct, Action<CorpusChange>? committed = null,
        bool checkOnly = false)
    {
        // Judged before anything is assigned: the corpus is tracked, so a field set ahead
        // of a refusal would be saved by the next change made through the same context.
        if (body.Defaults is { MaxFileBytes: <= 0 })
            return new ConfigRefusal("Invalid size cap",
                "maxFileBytes must be greater than zero, or null to follow the server's setting.", 400);

        if (body.Defaults is { } sent
            && CorpusEndpoints.UnusableGlobs(sent.IncludeGlobs, sent.ExcludeGlobs, SourceFilters.GlobReader.WalkAndGit)
                is { } badGlob)
            return badGlob;

        // Only a change is refused, so that a client sending the filters back as they are can still set a description.
        if (body.Defaults is { } asked && ChangesFilters(corpus, asked) && await db.IsCuratedAsync(corpus.Id, ct))
            return Curated(
                $"Corpus '{corpus.Name}' is curated: its documents are chosen in its selection, " +
                "so it has no default file filters to change.");

        if (checkOnly) return new ConfigOutcome<bool>(false, null);

        // Chunk settings are NOT here any more. They belong to a chunk set, because a
        // corpus can carry several and "the corpus's chunk size" stopped meaning
        // anything the moment that became true. See /api/corpora/{id}/chunk-sets.
        var descriptionChanged = body.Description is not null && body.Description != corpus.Description;
        if (body.Description is not null) corpus.Description = body.Description;

        // Changing what sources inherit changes which files are in the index, so it
        // queues a refresh the way adding a source does. Narrowing a glob removes the
        // files it now excludes through the walk's own reconcile: they are simply not
        // seen, which is the path a deleted file already takes.
        var filtersChanged = false;
        if (body.Defaults is { } d)
        {
            filtersChanged = ChangesFilters(corpus, d);

            corpus.DefaultUseGitignore = d.UseGitignore;
            corpus.DefaultMaxFileBytes = d.MaxFileBytes;
            corpus.DefaultIncludeGlobs = SourceFilters.Store(d.IncludeGlobs);
            corpus.DefaultExcludeGlobs = SourceFilters.Store(d.ExcludeGlobs);
        }

        await db.SaveChangesAsync(ct);
        if (descriptionChanged || filtersChanged) committed?.Invoke(new CorpusChange(descriptionChanged, filtersChanged));

        // Not for a corpus with no sources, which has nothing to re-read: defaults set just
        // after creation, before a folder is added, would otherwise leave an empty job.
        //
        // Not cancellable: the change is committed, and the job is what makes it take effect.
        // A cancel between the two left filters changed with no refresh, and sending the same
        // values again reads as no change, so nothing queued one.
        if (filtersChanged && await db.Sources.AnyAsync(s => s.CorpusId == corpus.Id, CancellationToken.None))
            await queue.EnqueueAsync(corpus.Id, JobKind.Refresh, ct: CancellationToken.None);

        return filtersChanged;
    }

    /// <param name="committed">
    /// Called once the source is saved and before its refresh is queued, so a caller can record
    /// the change where it became true. A failure queuing the job leaves the source in place.
    /// </param>
    public async Task<ConfigOutcome<SourceAdded>> AddSourceAsync(
        Corpus corpus, AddSourceRequest body, CancellationToken ct, Action<Source>? committed = null,
        bool checkOnly = false)
    {
        if (await db.IsCuratedAsync(corpus.Id, ct)) return Curated(CuratedCorpus.SourceRefusal(corpus.Name));

        // A path left out is refused, not read as the root: the root is the empty string, and a
        // request that misspells the field would index everything mounted.
        if (body.WorkspacePath is null)
            return new ConfigRefusal(
                "Workspace path is required",
                "Send workspacePath, relative to the workspace root. An empty string is the root itself.",
                400);

        // The shape of the request first, because judging it costs nothing and the
        // check below it starts a git process. A request carrying both a bad path
        // and a setting that cannot apply was answered with the path, so the caller
        // fixed that, resent, and only then learnt about the setting.
        if (body.Git is not null && !body.GitHistory)
            return new ConfigRefusal(
                "Not a git-history source",
                "History settings were sent for a source that indexes files. Set "
                + "gitHistory: true to index the repository's commits, or leave them out.",
                400);

        if (CorpusEndpoints.FileOnlySettingsFor(
                body.GitHistory ? SourceKind.GitHistory : SourceKind.Workspace,
                body.UseGitignore, body.MaxFileBytes, body.ExcludeGlobs) is { } unusable)
            return new ConfigRefusal(
                "Not a file source",
                $"{unusable} apply only to a source that indexes files. A commit history source can use "
                + "include patterns, which git reads as pathspecs.",
                400);

        if (body.MaxFileBytes is <= 0)
            return new ConfigRefusal("Invalid size cap",
                "maxFileBytes must be greater than zero, or omitted to follow the corpus.", 400);

        if (CorpusEndpoints.UnusableGlobs(body.IncludeGlobs, body.ExcludeGlobs, body.GitHistory ? SourceFilters.GlobReader.Git : SourceFilters.GlobReader.Walk)
            is { } badGlob)
            return badGlob;

        if (body.GitHistory && CorpusEndpoints.UnusableHistorySettings(body.Git) is { } refused) return refused;

        // The boundary, for every kind of source. Existence is deliberately not
        // required here: a workspace source may be added while its mount is away,
        // and a pass reports that as unavailable rather than losing the source.
        //
        // A history source is the exception, refused at the door rather than
        // recorded and discovered on the first pass. A source that can never produce
        // anything is worse than a 400: it sits in the list looking configured, and
        // the reason only ever appears in a job.
        //
        // Both inside the one catch, because both resolve the same path by the same
        // rule and either can refuse it — RepositoryIn walks the real directories
        // and so also refuses a link that leaves the root, which the string check
        // cannot see.
        try
        {
            var root = Indexing.WorkspaceRoot;
            WorkspaceDiscovery.Resolve(root, body.WorkspacePath);

            if (body.GitHistory
                && await CorpusEndpoints.NotAHistoryRootAsync(root, body.WorkspacePath, GitHistory.IsRepositoryAsync, ct)
                    is { } notARepository)
                return notARepository;
        }
        catch (UnauthorizedAccessException ex)
        {
            return new ConfigRefusal("Invalid workspace path", ex.Message, 400, AgentDetail: WorkspacePathAgentDetail);
        }

        if (checkOnly) return new ConfigOutcome<SourceAdded>(null, null);

        var source = new Source
        {
            Id = Ulid.NewUlid().ToString(),
            CorpusId = corpus.Id,
            Kind = body.GitHistory ? SourceKind.GitHistory : SourceKind.Workspace,
            GitOptions = body.GitHistory ? (body.Git ?? new GitHistoryOptions()).ToJson() : null,
            // Resolved above, so the canonical spelling is inside the workspace.
            RootPath = WorkspaceDiscovery.Canonical(Indexing.WorkspaceRoot, body.WorkspacePath),
            // Null, not a default. An omitted field means this source has no opinion
            // and follows the corpus, which is the point of the corpus having one.
            UseGitignore = body.UseGitignore,
            MaxFileBytes = body.MaxFileBytes,
            IncludeGlobs = SourceFilters.Store(body.IncludeGlobs),
            ExcludeGlobs = SourceFilters.Store(body.ExcludeGlobs),
            CreatedUtc = DateTime.UtcNow,
        };

        // The first check again, under the lock a selection is saved under: the corpus can have become a curated one since,
        // and a folder beside a selection would be indexed without being chosen.
        await Naming.WaitAsync(ct);
        try
        {
            if (await db.IsCuratedAsync(corpus.Id, ct)) return Curated(CuratedCorpus.SourceRefusal(corpus.Name));

            db.Sources.Add(source);
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            Naming.Release();
        }

        committed?.Invoke(source);

        // Same reason as creation: adding a folder is asking for it to be read. A
        // Refresh rather than a Full, because the corpus's other sources are already
        // indexed and re-embedding them costs real money on a hosted provider.
        //
        // Not cancellable, as in UpdateCorpusAsync: the source is saved, and a cancel before
        // the job leaves a source nothing reads until the next scheduled refresh.
        var job = await queue.EnqueueAsync(corpus.Id, JobKind.Refresh, ct: CancellationToken.None);

        // And a sweep, on its own lane. The job above answers "what is in this folder"
        // as well, but only once it reaches the front of a queue that may be hours
        // deep; the sweep answers it in seconds. Adding a folder and being told the
        // corpus holds nothing is the case D-32 exists for.
        sweeps.Enqueue(corpus.Id);

        return new SourceAdded(source.ToSummary(corpus, Indexing), job.ToSummary());
    }

    /// <param name="committed">Called after a change is saved and before its refresh is queued, as for AddSourceAsync.</param>
    public async Task<ConfigOutcome<SourceUpdated>> UpdateSourceAsync(
        Corpus corpus, string sourceId, UpdateSourceRequest body, CancellationToken ct, Action<Source>? committed = null,
        bool checkOnly = false)
    {
        var source = await db.Sources.FirstOrDefaultAsync(s => s.Id == sourceId && s.CorpusId == corpus.Id, ct);

        if (source is null)
            return new ConfigRefusal("No such source", $"Corpus '{corpus.Name}' has no source '{sourceId}'.", 404);

        if (source.Kind == SourceKind.Selection) return Curated(CuratedCorpus.SourceRefusal(corpus.Name));

        if (source.Kind == SourceKind.Upload)
            return new ConfigRefusal("Not a walked source",
                "Uploaded documents have no filters. Filters apply only to a folder source.", 400);

        if (body.Git is not null && source.Kind != SourceKind.GitHistory)
            return new ConfigRefusal(
                "Not a git-history source",
                $"Source '{sourceId}' indexes files, not commits, so it has no history "
                + "settings. Add a second source over the same folder with gitHistory: true.",
                400);

        if (body.MaxFileBytes is { } m && m <= 0)
            return new ConfigRefusal("Invalid size cap",
                "maxFileBytes must be greater than zero. Name it in `clear` to inherit the corpus default.", 400);

        if (CorpusEndpoints.UnknownClearName(body.Clear) is { } unknown) return unknown;

        if (CorpusEndpoints.FileOnlySettingsFor(source.Kind, body.UseGitignore, body.MaxFileBytes, body.ExcludeGlobs)
            is { } inapplicable)
            return new ConfigRefusal(
                "Not a file source",
                $"Source '{sourceId}' indexes commits, and {inapplicable} apply only to a source that indexes "
                + "files. A commit history source can use include patterns, which git reads as pathspecs.",
                400);

        // A list the request clears is not stored, so it is not judged.
        bool Cleared(string field) => body.Clear?.Contains(field, StringComparer.OrdinalIgnoreCase) == true;
        if (CorpusEndpoints.UnusableGlobs(
                Cleared("includeGlobs") ? null : body.IncludeGlobs, Cleared("excludeGlobs") ? null : body.ExcludeGlobs,
                source.Kind == SourceKind.GitHistory ? SourceFilters.GlobReader.Git : SourceFilters.GlobReader.Walk) is { } badGlob)
            return badGlob;

        if (CorpusEndpoints.UnusableHistorySettings(body.Git) is { } refused) return refused;

        if (checkOnly) return new ConfigOutcome<SourceUpdated>(null, null);

        var changed = CorpusEndpoints.ApplyFilters(source, body);

        if (body.Git is { } git && CorpusEndpoints.ApplyHistorySettings(source, git)) changed = true;

        await db.SaveChangesAsync(ct);
        if (changed) committed?.Invoke(source);

        // Only when something moved. A form submitted unchanged should not re-walk a
        // library, and a refresh on every save is how that happens.
        // Not cancellable: the change is saved, and the job is what applies it.
        var job = changed ? await queue.EnqueueAsync(corpus.Id, JobKind.Refresh, ct: CancellationToken.None) : null;

        return new SourceUpdated(source.ToSummary(corpus, Indexing), job?.ToSummary());
    }

    /// <summary>
    /// Removes a source and everything it indexed, in every chunk set. The folder on disk is
    /// untouched; Dexicon only ever reads it.
    /// </summary>
    public async Task<ConfigOutcome<bool>> RemoveSourceAsync(Corpus corpus, string sourceId, CancellationToken ct)
    {
        var source = await db.Sources.FirstOrDefaultAsync(s => s.Id == sourceId && s.CorpusId == corpus.Id, ct);

        if (source is null)
            return new ConfigRefusal("No such source", $"Corpus '{corpus.Name}' has no source '{sourceId}'.", 404);

        if (source.Kind == SourceKind.Selection) return Curated(CuratedCorpus.SourceRefusal(corpus.Name));

        var paths = await db.Files.Where(f => f.SourceId == source.Id)
            .Select(f => f.RelativePath).ToListAsync(ct);

        // Vectors first, for the same reason RemoveAttachmentAsync does it: if the
        // catalogue row went first and this threw, the corpus would keep returning
        // hits for files it no longer lists.
        //
        // Once per set, because a removed folder has to leave every chunking of the
        // corpus rather than only the default, and scoped to this source, because a file_path is
        // relative to a source root and another source may hold the same name.
        var sets = await db.ChunkSets.Where(s => s.CorpusId == corpus.Id).ToListAsync(ct);
        foreach (var set in sets)
            foreach (var path in paths)
                await vectors.DeleteFileChunksAsync(set.CollectionName, set.Id, source.Id, path, ct);

        // The file rows and their per-set chunk states go with it: both cascade from
        // Source, so removing it is the whole of the catalogue side.
        //
        // Under the attachment lock, for the delete only: an attachment that has found this source adds a
        // file that names it, and the delete would remove the row that file is saved against. A file
        // attached after the paths above were read goes with the source, and points a running pass wrote
        // for it in that time stay in the vector store.
        using (await DocumentService.HoldAttachmentsAsync(ct))
        {
            // Read again under the lock: a request that removed this source first has deleted the row the
            // entity above was loaded from, and the delete here would find nothing to delete.
            if (!await db.Sources.AsNoTracking().AnyAsync(s => s.Id == source.Id, ct))
                return new ConfigRefusal("No such source",
                    $"Corpus '{corpus.Name}' has no source '{sourceId}': it was removed while this request waited.", 404);

            // The documents it holds, which go with it when no other corpus holds them. Read here, so that a
            // file attached while the request waited is included.
            var documents = await db.Files.Where(f => f.SourceId == source.Id && f.BlobSha256 != null)
                .Select(f => f.BlobSha256!).Distinct().ToListAsync(ct);

            db.Sources.Remove(source);
            await db.SaveChangesAsync(ct);

            // Still under the lock: an attachment queued behind this removal reads its blob under the lock, so
            // it finds the document held or gone, and does not insert a file row for a blob deleted after it
            // read it.
            await DocumentService.ReleaseAsync(db, opts.Value.Storage.BlobRoot, documents, log);
        }

        return true;
    }

    /// <summary>
    /// Removes a chunk set and its vectors. Refused where it would leave the corpus unable to
    /// answer: the only set, the default set, or a set a job is working on.
    /// </summary>
    public async Task<ConfigOutcome<bool>> RemoveChunkSetAsync(Corpus corpus, string setName, CancellationToken ct)
    {
        await db.Entry(corpus).Collection(c => c.ChunkSets).LoadAsync(ct);
        var set = corpus.ChunkSets.FirstOrDefault(s =>
            string.Equals(s.Name, setName, StringComparison.OrdinalIgnoreCase) || s.Id == setName);

        if (set is null)
            return new ConfigRefusal("Unknown chunk set",
                $"Corpus '{corpus.Name}' has no chunk set named '{setName}'.", 404);

        if (SetRemovalRefusal(corpus, set, corpus.ChunkSets.Count, set.IsDefault) is { } refusal) return refusal;

        // A job that names this set, or names none, is working on it. Deleting the row under
        // a job scoped to it nulls the job's ChunkSetId, which reads as every set of the
        // corpus: it would run against, and report as indexing, sets it was never asked for.
        var activity = await IndexingActivity.ReadAsync(db, [corpus.Id], ct);
        if (activity.Of(set) == CorpusState.Indexing)
            return new ConfigRefusal("Cannot delete a chunk set while it is being indexed",
                $"A job is working on '{set.Name}'. Delete it once the job has finished.", 409);

        // Vectors first: if the row went first and this threw, the collection would
        // keep points that nothing in the catalogue can name or clean up.
        await vectors.DeleteChunkSetAsync(set.CollectionName, set.Id, ct);

        // Under the attachment lock for the delete only: an attachment that has loaded the corpus's sets
        // saves a chunk state for each, and the delete would remove the row one of them is saved against.
        using (await DocumentService.HoldAttachmentsAsync(ct))
        {
            // Read again under the lock. Another request can have removed this set, or promoted it to the
            // default, or removed the other sets, while the vectors were being deleted. A job that started
            // meanwhile is not read again: its outcome is recorded whatever happens to the rows it holds.
            var now = await db.ChunkSets.AsNoTracking().Where(s => s.CorpusId == corpus.Id)
                .Select(s => new { s.Id, s.IsDefault }).ToListAsync(ct);
            var current = now.Find(s => s.Id == set.Id);

            if (current is null)
                return new ConfigRefusal("Unknown chunk set",
                    $"Corpus '{corpus.Name}' has no chunk set '{set.Name}': it was removed while this request waited.", 404);

            // The set stays and its vectors are gone. A refresh of the set indexes it again, which the caller
            // queues once it has decided the refusal.
            if (SetRemovalRefusal(corpus, set, now.Count, current.IsDefault) is { } changed)
            {
                // No pass covers it any more, so search says it is incomplete and it cannot be promoted until one does.
                await db.ChunkSets.Where(s => s.Id == set.Id).ExecuteUpdateAsync(u => u
                    .SetProperty(s => s.SourcesCoveredUtc, (DateTime?)null)
                    .SetProperty(s => s.LastIndexedUtc, (DateTime?)null), ct);
                return changed with { KeptSetId = set.Id };
            }

            db.ChunkSets.Remove(set);
            await db.SaveChangesAsync(ct);
        }

        return true;
    }

    /// <summary>
    /// What a caller does after it has decided a refusal: queues the refresh of a set that was kept without its
    /// vectors. Not part of the removal, because queuing saves the context the removal ran on.
    /// </summary>
    public async Task FollowUpAsync(Corpus corpus, ConfigRefusal refusal)
    {
        if (refusal.KeptSetId is { } setId)
            await queue.EnqueueAsync(corpus.Id, JobKind.Refresh, setId, CancellationToken.None);
    }

    /// <summary>The refusal for removing the only set or the default set, or null when the set may go.</summary>
    private static ConfigRefusal? SetRemovalRefusal(Corpus corpus, ChunkSet set, int setCount, bool isDefault)
    {
        // A corpus with no sets is a corpus nothing can search. Refuse rather than
        // leave it in a state whose only exit is creating a set by hand.
        if (setCount == 1)
            return new ConfigRefusal("Cannot delete the only chunk set",
                $"'{set.Name}' is the only chunk set of '{corpus.Name}'. Delete the corpus instead, " +
                "or add another set and promote it first.", 409);

        if (isDefault)
            return new ConfigRefusal("Cannot delete the default chunk set",
                "Search uses this set. Promote another set first.", 409);

        return null;
    }

    /// <summary>
    /// Removes a corpus: its vectors in every collection it has sets in, then its rows, which
    /// take its sources, files, chunk states and jobs with them.
    /// </summary>
    public async Task<ConfigOutcome<bool>> RemoveCorpusAsync(Corpus corpus, CancellationToken ct)
    {
        // Before the vectors go: the catalogue will not delete a corpus that a selection takes documents from.
        if (await UsedByAsync(corpus, ct) is { } used) return used;

        // Per collection, because a corpus mid-migration has sets in two of them and
        // a single delete would leave one half behind with nothing left to name it.
        var collections = await db.ChunkSets.Where(s => s.CorpusId == corpus.Id)
            .Select(s => s.CollectionName).Distinct().ToListAsync(ct);

        foreach (var collection in collections)
            await vectors.DeleteCorpusAsync(collection, corpus.Id, ct);

        // Under the attachment lock for the delete and the release of its documents, as RemoveSourceAsync does.
        using (await DocumentService.HoldAttachmentsAsync(ct))
        {
            // And under the naming lock, which a key's creation for chosen corpora and a replacement of its
            // reach hold from the check that the corpora exist to the save of their rows. A removal between
            // the two left a row for a corpus that was gone, a foreign key failure and a 500.
            await Naming.WaitAsync(ct);
            try
            {
                if (!await db.Corpora.AsNoTracking().AnyAsync(c => c.Id == corpus.Id, ct))
                    return new ConfigRefusal("No such corpus", $"Corpus '{corpus.Name}' was removed while this request waited.", 404);

                // A selection can have taken this corpus as an input since the first check, and by now its
                // vectors are gone, so a full job is queued to put them back.
                if (await UsedByAsync(corpus, ct) is { } taken)
                {
                    await queue.EnqueueAsync(corpus.Id, JobKind.Full, ct: CancellationToken.None);
                    return taken with { Detail = taken.Detail + " A full reindex was queued to restore its indexed content." };
                }

                // The documents it holds, which go with it when no other corpus holds them. Read here, so that a
                // file attached while the request waited is included.
                var documents = await db.Files.Where(f => f.Source!.CorpusId == corpus.Id && f.BlobSha256 != null)
                    .Select(f => f.BlobSha256!).Distinct().ToListAsync(ct);

                db.Corpora.Remove(corpus);
                await db.SaveChangesAsync(ct);

                // Under the attachment lock, for the reason given in RemoveSourceAsync.
                await DocumentService.ReleaseAsync(db, opts.Value.Storage.BlobRoot, documents, log);
            }
            finally
            {
                Naming.Release();
            }
        }

        return true;
    }

    private static ConfigRefusal Curated(string detail) => new("Curated corpus", detail, 409);

    private static bool ChangesFilters(Corpus corpus, CorpusDefaults d) =>
        corpus.DefaultUseGitignore != d.UseGitignore ||
        corpus.DefaultMaxFileBytes != d.MaxFileBytes ||
        corpus.DefaultIncludeGlobs != SourceFilters.Store(d.IncludeGlobs) ||
        corpus.DefaultExcludeGlobs != SourceFilters.Store(d.ExcludeGlobs);

    /// <summary>The refusal to remove a corpus that another corpus's selection takes documents from, or null.</summary>
    private async Task<ConfigRefusal?> UsedByAsync(Corpus corpus, CancellationToken ct)
    {
        var names = await (
            from input in db.SelectionInputs
            join source in db.Sources on input.SourceId equals source.Id
            join curated in db.Corpora on source.CorpusId equals curated.Id
            where input.CorpusId == corpus.Id && curated.Id != corpus.Id
            orderby curated.Name
            select curated.Name).ToListAsync(ct);

        if (names.Count == 0) return null;

        var list = string.Join(", ", names.Select(n => $"'{n}'"));
        return new ConfigRefusal("Corpus is in use",
            $"Curated {(names.Count == 1 ? "corpus" : "corpora")} {list} {(names.Count == 1 ? "takes" : "take")} documents " +
            $"from corpus '{corpus.Name}'. Remove it from each selection, or delete the curated " +
            $"{(names.Count == 1 ? "corpus" : "corpora")}, then try again.", 409);
    }
}
