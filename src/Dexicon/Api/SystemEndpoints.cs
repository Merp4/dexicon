using System.Globalization;
using System.Text.Json;
using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Core.Configuration;
using Dexicon.Core.Embedding;
using Dexicon.Core.Indexing;
using Dexicon.Core.Search;
using Dexicon.Core.Vectors;
using Dexicon.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Dexicon.Api;

public static class SystemEndpoints
{
    /// <summary>
    /// How long a model probe may run before it is given up on.
    ///
    /// Long enough for two dozen embeds against an idle CPU backend, short enough that a
    /// busy one is reported rather than waited out. The probe has no partial answer, so a
    /// longer deadline buys nothing but a later failure.
    /// </summary>
    internal static readonly TimeSpan ProbeDeadline = TimeSpan.FromSeconds(90);

    public static void MapSearchEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/search", async (SearchApiRequest body, RequestContext rc, SearchService search,
            CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Search) is { } denied) return denied;
            if (string.IsNullOrWhiteSpace(body.Query) && string.IsNullOrWhiteSpace(body.Phrase))
                return Results.Problem(title: "Query or phrase is required", statusCode: 400);

            var result = await search.SearchAsync(rc.RequirePrincipal(), new SearchRequest
            {
                Query = body.Query,
                Corpus = body.Corpus,
                Mode = Mapping.ParseMode(body.Mode),
                Limit = Math.Clamp(body.Limit ?? 10, 1, 50),
                PathPrefix = body.PathPrefix,
                Source = body.Source,
                Language = body.Language,
                Symbol = body.Symbol,
                Section = body.Section,
                MaxCharsPerHit = body.MaxCharsPerHit is { } n
                    ? Math.Clamp(n, 0, 100_000)
                    : SearchRequest.DefaultMaxCharsPerHit,
                DistinctTitles = body.DistinctTitles ?? true,
                Phrase = body.Phrase,
                Surface = SearchSurface.Api,
            }, ct);

            return Results.Ok(result);
        }).Produces<Dexicon.Core.Search.SearchResult>().WithTags("Search")
          .WithGroupName(OpenApiDocuments.Integration);

        app.MapPost("/api/similar", async (SimilarApiRequest body, RequestContext rc, SearchService search,
            CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Search) is { } denied) return denied;
            if (string.IsNullOrWhiteSpace(body.Corpus) || string.IsNullOrWhiteSpace(body.FilePath))
                return Results.Problem(title: "Corpus and file path are required", statusCode: 400);
            if (body.ChunkIndex is null && body.Line is null)
                return Results.Problem(title: "Chunk index or line is required", statusCode: 400);

            var result = await search.SimilarAsync(rc.RequirePrincipal(), new SimilarRequest
            {
                Corpus = body.Corpus,
                FilePath = body.FilePath,
                SourceId = body.SourceId,
                ChunkIndex = body.ChunkIndex,
                Line = body.Line,
                SearchCorpora = body.SearchCorpora,
                Limit = Math.Clamp(body.Limit ?? SimilarRequest.DefaultLimit, 1, SimilarRequest.MaxLimit),
                MaxCharsPerHit = body.MaxCharsPerHit is { } n
                    ? Math.Clamp(n, 0, 100_000)
                    : SearchRequest.DefaultMaxCharsPerHit,
            }, ct);

            return Results.Ok(result);
        }).Produces<SimilarResult>().WithTags("Search");

        app.MapGet("/api/languages", LanguagesAsync).Produces<IReadOnlyList<LanguageFiles>>().WithTags("Search");
    }

    /// <summary>
    /// The languages of the files in the corpora named by <c>corpus</c> (repeated for several, every corpus the caller
    /// reaches when left out), the ones with the most files first. These are names that the <c>language</c>
    /// filter takes. A file counts whether or not it has been indexed in a particular chunk set.
    /// </summary>
    internal static async Task<IResult> LanguagesAsync(
        string[]? corpus, RequestContext rc, ScopeResolver scopes, CatalogDbContext db, CancellationToken ct)
    {
        if (rc.RequireScope(Scopes.Search) is { } denied) return denied;

        var scope = await scopes.ResolveReadableAsync(rc.RequirePrincipal(), corpus is { Length: > 0 } ? corpus : null, ct);
        return Results.Ok(await CountLanguagesAsync(db, scope.Corpora.Select(c => c.Id).Distinct().ToList(), ct));
    }

    internal static async Task<IReadOnlyList<LanguageFiles>> CountLanguagesAsync(
        CatalogDbContext db, IReadOnlyList<string> corpusIds, CancellationToken ct)
    {
        var counted = await db.Files.AsNoTracking()
            .Join(db.Sources.Where(s => corpusIds.Contains(s.CorpusId)), f => f.SourceId, s => s.Id, (f, _) => f.Language)
            .Where(language => language != null)
            .GroupBy(language => language!)
            .Select(g => new { Language = g.Key, Files = g.Count() })
            .ToListAsync(ct);

        return counted
            .OrderByDescending(c => c.Files).ThenBy(c => c.Language, StringComparer.Ordinal)
            .Select(c => new LanguageFiles(c.Language, c.Files)).ToList();
    }

    /// <summary>
    /// One assembled passage for a query, rather than a page of hits to fetch separately.
    ///
    /// The MCP surface deliberately does not have this: an agent already has search_index
    /// and get_context, and a sixth tool definition is context every agent pays for on
    /// every turn. What has no agent loop is a hook, a CI step or a shell script, and for
    /// those the two-call shape is a round trip per hit. See docs/decisions.md D-29.
    /// </summary>
    public static void MapContextEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/context", async (ContextApiRequest body, RequestContext rc, ContextService context,
            CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Search) is { } denied) return denied;
            if (string.IsNullOrWhiteSpace(body.Query) && string.IsNullOrWhiteSpace(body.Phrase))
                return Results.Problem(title: "Query or phrase is required", statusCode: 400);

            var result = await context.BuildAsync(rc.RequirePrincipal(), new ContextRequest
            {
                Query = body.Query,
                Corpus = body.Corpus,
                Mode = Mapping.ParseMode(body.Mode),
                Limit = Math.Clamp(body.Limit ?? 10, 1, 50),
                PathPrefix = body.PathPrefix,
                Source = body.Source,
                Language = body.Language,
                Symbol = body.Symbol,
                Section = body.Section,

                // No lower bound worth enforcing: a budget too small for one chunk returns
                // an empty passage and a note saying what the smallest one costs, which is
                // more use than a number the caller did not choose.
                MaxChars = Math.Clamp(body.MaxChars ?? ContextRequest.DefaultMaxChars, 1, 200_000),

                // Each neighbour is a whole chunk, and every one of them competes with a
                // further hit for the same budget. Five either side of ten hits is already
                // a hundred chunks asking to fit.
                Neighbours = Math.Clamp(body.Neighbours ?? 0, 0, 5),
                LineNumbers = body.LineNumbers ?? false,
                DistinctTitles = body.DistinctTitles ?? true,
                Phrase = body.Phrase,
            }, ct);

            return Results.Ok(result);
        }).Produces<ContextResult>().WithTags("Search")
          .WithGroupName(OpenApiDocuments.Integration);
    }

    public static void MapJobEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/jobs").WithTags("Jobs");

        g.MapGet("/", async (string? corpusId, int? limit, bool? activity, RequestContext rc,
            ScopeResolver scopes, CatalogDbContext db, CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Search) is { } denied) return denied;
            var visible = await scopes.VisibleAsync(rc.RequirePrincipal(), ct);
            var ids = visible.Select(c => c.Id).ToList();

            var q = db.Jobs.Where(j => ids.Contains(j.CorpusId));
            if (!string.IsNullOrWhiteSpace(corpusId)) q = q.Where(j => j.CorpusId == corpusId);

            // `activity=true` drops the runs that found nothing to do, IN THE QUERY.
            //
            // A scheduled refresh enqueues one job per corpus per interval, and on an
            // unchanged tree every one of them indexes nothing. The list used to collapse
            // them in the client, which can only collapse what it fetched: at five
            // corpora every ten minutes, a page of thirty jobs is an hour, and the
            // reindex somebody actually ran scrolls off the end of the window before it
            // scrolls off the screen. Measured on this instance: 200 jobs spanned 449
            // minutes, 48 of them did real work, and none of those 48 were in the most
            // recent thirty.
            //
            // Quiet means succeeded, nothing indexed and nothing written. A corpus's newest job is
            // listed even so when it has files it could not index.
            if (activity == true) q = await JobHistory.ListedAsync(q, db, ct);

            // Newest first, by when it was QUEUED. Ordering on StartedUtc floated every
            // never-started job to the top, so two long-dead failures sat above the job
            // that was running -- and anything reading jobs[0] to find "the current job"
            // got a stale answer.
            var jobs = await q.OrderByDescending(j => j.QueuedUtc).ThenByDescending(j => j.Id)
                .Take(Math.Clamp(limit ?? 50, 1, 200)).ToListAsync(ct);

            return Results.Ok(jobs.Select(j => j.ToSummary()));
        }).Produces<IReadOnlyList<JobSummary>>().WithGroupName(OpenApiDocuments.Integration);

        g.MapGet("/{id}", async (string id, RequestContext rc, ScopeResolver scopes, CatalogDbContext db,
            CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Search) is { } denied) return denied;
            var job = await VisibleJobAsync(id, rc, scopes, db, ct);
            return job is null ? Results.NotFound() : Results.Ok(job.ToSummary());
        }).Produces<JobSummary>().WithGroupName(OpenApiDocuments.Integration);

        g.MapGet("/{id}/failures", JobFailuresAsync).Produces<IReadOnlyList<JobFailureSummary>>();
    }

    internal static async Task<IResult> JobFailuresAsync(
        string id, RequestContext rc, ScopeResolver scopes, CatalogDbContext db, CancellationToken ct)
    {
        if (rc.RequireScope(Scopes.Search) is { } denied) return denied;
        if (await VisibleJobAsync(id, rc, scopes, db, ct) is null) return Results.NotFound();

        // Two sources can each have a file at the same path, so equal rows are two files.
        return Results.Ok(await db.JobFailures.Where(f => f.JobId == id).OrderBy(f => f.Id)
            .Select(f => new JobFailureSummary(f.Path, f.ChunkSet, f.Reason))
            .Take(JobFailure.MaxPerJob).ToListAsync(ct));
    }

    /// <summary>The job, when the caller can see its corpus.</summary>
    private static async Task<IndexJob?> VisibleJobAsync(
        string id, RequestContext rc, ScopeResolver scopes, CatalogDbContext db, CancellationToken ct)
    {
        var job = await db.Jobs.FirstOrDefaultAsync(j => j.Id == id, ct);
        if (job is null) return null;

        var visible = await scopes.VisibleAsync(rc.RequirePrincipal(), ct);
        return visible.Exists(c => c.Id == job.CorpusId) ? job : null;
    }

    /// <summary>
    /// Server-sent events for live indexing progress. Chosen over SignalR because a
    /// one-way stream of small JSON objects does not need a negotiation handshake, a
    /// client library, or a fallback transport.
    /// </summary>
    public static void MapEventEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/events", async (HttpContext ctx, RequestContext rc, ScopeResolver scopes,
            AdminSessions sessions, IndexProgressBroadcaster broadcaster, CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Search) is not null)
            {
                ctx.Response.StatusCode = 403;
                return;
            }

            var principal = rc.RequirePrincipal();
            var visible = StreamVisibility(scopes, sessions, principal, DexiconAuthMiddleware.BearerOf(ctx.Request));

            ctx.Response.Headers.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers.Append("X-Accel-Buffering", "no");

            using var _ = broadcaster.Subscribe(out var reader);
            await ctx.Response.WriteAsync(": connected\n\n", ct);
            await ctx.Response.Body.FlushAsync(ct);

            try
            {
                await StreamProgressAsync(ctx.Response, reader, visible,
                    TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(2), ct);
            }
            catch (OperationCanceledException) { /* client went away — normal */ }
        }).WithTags("Events");
    }

    /// <summary>
    /// What an open progress stream may show: the corpora its principal reaches, read again on every
    /// heartbeat, and nothing once the credential it was opened with is no longer valid. A key's
    /// revocation and expiry are read by the resolver. An administrator's session lives in memory and
    /// is checked here, so a stream left open by a session that has signed out stops showing reports.
    /// </summary>
    internal static Func<CancellationToken, Task<HashSet<string>>> StreamVisibility(
        ScopeResolver scopes, AdminSessions sessions, Principal principal, string? presented) =>
        async ct => principal.Has(Scopes.Admin) && sessions.Verify(presented) is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : await scopes.VisibleIdsAsync(principal, ct);

    /// <summary>
    /// Writes every report the caller can see, and a ping whenever <paramref name="interval"/>
    /// passes without one.
    ///
    /// One read stays pending across pings. Each ping used to start a fresh read while the
    /// previous one was still waiting, and a channel gives an item to the oldest waiting
    /// read, so every ping before a report cost one report: a page left open for twenty
    /// minutes had about sixty abandoned reads ahead of the live one, and the next sixty
    /// reports went to reads nothing awaited. The connection stayed open and kept pinging,
    /// so the client never had a reason to reconnect, and live progress on that page stopped.
    ///
    /// What the caller can see is read again while the stream is open. It was read once, when
    /// the page connected, so a corpus created after that sent the page nothing: its first
    /// index showed no progress, and its page never re-read the counts when the run ended.
    /// A narrowed key mapping, likewise, kept reaching the page until it reconnected. So:
    /// <list type="bullet">
    /// <item>The set is re-read on every heartbeat.</item>
    /// <item>The first report for a corpus outside it is looked up at once, and further reports
    /// for it at most once per <paramref name="recheck"/>, because a corpus the caller cannot
    /// see reports as often as one they can.</item>
    /// <item>The newest report of each such corpus is kept, and written when a later read finds
    /// it visible. A run can end inside the recheck window, and its last report is the one the
    /// page acts on.</item>
    /// </list>
    /// </summary>
    internal static async Task StreamProgressAsync(
        HttpResponse response, System.Threading.Channels.ChannelReader<IndexProgress> reader,
        Func<CancellationToken, Task<HashSet<string>>> visible, TimeSpan interval, TimeSpan recheck,
        CancellationToken ct)
    {
        var visibleIds = await visible(ct);

        // Per corpus outside the set: when a read last found it there, and its newest report
        // since. One entry per corpus that has reported, so bounded by the catalogue.
        var lookedUp = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        var held = new Dictionary<string, IndexProgress>(StringComparer.Ordinal);

        async Task ReadVisibleAsync()
        {
            visibleIds = await visible(ct);
            var now = DateTime.UtcNow;
            foreach (var (corpusId, report) in held.ToList())
            {
                if (!visibleIds.Contains(corpusId))
                {
                    lookedUp[corpusId] = now;
                    continue;
                }

                held.Remove(corpusId);
                lookedUp.Remove(corpusId);
                await WriteProgressAsync(response, report, ct);
            }
        }

        var heartbeat = Task.Delay(interval, ct);
        Task<IndexProgress>? next = null;

        while (!ct.IsCancellationRequested)
        {
            next ??= reader.ReadAsync(ct).AsTask();

            // A due heartbeat before the next report. With a backlog the read is always
            // complete, and WhenAny returns the first completed task in its list, so the
            // heartbeat, and the re-read that stops a revoked corpus, could wait out the
            // whole backlog.
            if (!heartbeat.IsCompleted) await Task.WhenAny(next, heartbeat);

            if (heartbeat.IsCompleted)
            {
                // Throws when it was the disconnect that ended the delay, rather than
                // writing a ping and querying the catalogue for a caller who has gone.
                await heartbeat;
                await response.WriteAsync(": ping\n\n", ct);
                await response.Body.FlushAsync(ct);
                await ReadVisibleAsync();
                heartbeat = Task.Delay(interval, ct);
                continue;
            }

            var progress = await next;
            next = null;

            // Scoped to what this caller can reach: a corpus their key is not
            // mapped to is not their business, and its id is not either.
            if (!visibleIds.Contains(progress.CorpusId))
            {
                held[progress.CorpusId] = progress;
                if (lookedUp.TryGetValue(progress.CorpusId, out var at) && DateTime.UtcNow - at < recheck) continue;

                // Writes the report just held if the corpus is visible now.
                await ReadVisibleAsync();
                continue;
            }

            await WriteProgressAsync(response, progress, ct);
        }
    }

    private static async Task WriteProgressAsync(HttpResponse response, IndexProgress progress, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(progress, JsonOptions.Web);
        await response.WriteAsync($"event: progress\ndata: {json}\n\n", ct);
        await response.Body.FlushAsync(ct);
    }

    public static void MapWorkspaceEndpoints(this IEndpointRouteBuilder app)
    {
        // Browsing the mounted tree, so the UI can offer a picker rather than a text box
        // the user can type a non-existent path into.
        app.MapGet("/api/workspaces", (string? path, RequestContext rc, CorpusIndexer indexer,
            IOptions<DexiconOptions> opts) =>
        {
            if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;

            string full;
            try { full = indexer.ResolveWorkspacePath(path); }
            catch (UnauthorizedAccessException ex)
            { return Results.Problem(title: "Path refused", detail: ex.Message, statusCode: 400); }

            if (!Directory.Exists(full))
                return Results.Problem(
                    title: "Not mounted",
                    detail: $"'{path}' does not exist under {opts.Value.Indexing.WorkspaceRoot}. " +
                            "Dexicon can only index paths bind-mounted into the container. See WORKSPACE_ROOT.",
                    statusCode: 404);

            var root = Path.GetFullPath(opts.Value.Indexing.WorkspaceRoot);
            return Results.Ok(new WorkspaceListing(
                opts.Value.Indexing.WorkspaceRoot,
                WorkspaceDiscovery.Forward(Path.GetRelativePath(root, full)),
                FoldersIn(opts.Value.Indexing.WorkspaceRoot, full)));
        }).Produces<WorkspaceListing>().WithTags("Workspaces");

        // What a folder's repository could be followed at, so a history source is pointed
        // at a branch picked from the repository rather than at a name typed from memory.
        app.MapGet("/api/workspaces/git", async (string? path, string? @ref, RequestContext rc,
            IOptions<DexiconOptions> opts, CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;
            return await RepositoryRefsAsync(opts.Value.Indexing.WorkspaceRoot, path, ct, @ref);
        }).Produces<GitRefsResponse>().WithTags("Workspaces");
    }

    /// <summary>
    /// A stored measurement as the models list shows it, with the recommended chunk size held to the range a
    /// chunk set accepts (<see cref="CodeChunker.WithinChunkRange"/>). A row measured before that clamp
    /// existed can hold more than 8192 tokens. The stored value is not rewritten, and this mapping clamps it
    /// each time the list is read.
    /// </summary>
    internal static ModelMeasurement? MeasurementOf(EmbeddingModelMeasurement? facts) =>
        facts is null
            ? null
            : new ModelMeasurement(
                facts.MaxInputChars, facts.TruncatesSilently, CodeChunker.WithinChunkRange(facts.RecommendedChunkTokens),
                facts.CharsPerToken, facts.MeasuredUtc);

    /// <summary>
    /// The folders directly in <paramref name="full"/>, an already-resolved directory under
    /// the workspace, as the folder picker and <c>list_folders</c> both show them. Hidden
    /// folders are left out except <c>.github</c>. A child count stops at 500, so a folder
    /// showing 500 holds at least that many.
    ///
    /// A link is left out and not looked inside. It can lead out of the workspace, so
    /// counting its entries, or a caller probing it for <c>.git</c>, reads wherever it
    /// points; and it cannot be added as a source, since links are not followed (D-35).
    /// </summary>
    internal static List<WorkspaceEntry> FoldersIn(string workspaceRoot, string full)
    {
        var root = Path.GetFullPath(workspaceRoot);
        var entries = new List<WorkspaceEntry>();

        foreach (var dir in Directory.EnumerateDirectories(full).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(dir);
            if (name.StartsWith('.') && name is not ".github") continue;
            if (new DirectoryInfo(dir).LinkTarget is not null) continue;
            int? children = null;
            try { children = Directory.EnumerateFileSystemEntries(dir).Take(500).Count(); } catch { /* unreadable */ }
            entries.Add(new WorkspaceEntry(name, WorkspaceDiscovery.Forward(Path.GetRelativePath(root, dir)), true, children));
        }

        return entries;
    }

    /// <summary>
    /// The command the Access dialog hands over with a new key. User scope, because Claude
    /// Code keys its project and local scopes by the literal working-directory string, so a
    /// server added from one shell can be missing from a session started in another.
    /// </summary>
    /// <param name="address">The address the caller used (<see cref="RequestContext.Address"/>).</param>
    internal static string McpAddCommand(string key, string? address = null)
    {
        var url = $"{address ?? "http://localhost:8477"}/mcp";

        // An IPv6 address has square brackets, which a shell reads as a pattern in an unquoted word.
        if (url.Contains('[', StringComparison.Ordinal)) url = $"\"{url}\"";

        // One line: PowerShell does not continue a line at a backslash.
        return $"claude mcp add --transport http dexicon {url} --header \"Authorization: Bearer {key}\" --scope user";
    }

    /// <summary>
    /// The refs of the repository at <paramref name="path"/>, or that there is none.
    ///
    /// The path is resolved the way a history source's is, so the picker lists exactly
    /// what a source added there would walk: 400 outside the workspace or through a link,
    /// 404 when nothing is mounted there. A folder that is not a repository's root is an
    /// answer, not an error, since the picker offers the folder anyway. git failing to
    /// answer is 503 with its reason, and the picker falls back to a typed ref.
    ///
    /// <paramref name="ref"/>, the ref a source follows, is resolved in the listing. A ref
    /// the ref rule refuses resolves to nothing rather than failing the listing, so a branch
    /// can still be picked in its place.
    /// </summary>
    internal static async Task<IResult> RepositoryRefsAsync(
        string workspaceRoot, string? path, CancellationToken ct, string? @ref = null)
    {
        GitRepository? repo;
        try { repo = GitHistory.RepositoryIn(workspaceRoot, path); }
        catch (UnauthorizedAccessException ex)
        { return Results.Problem(title: "Path refused", detail: ex.Message, statusCode: 400); }

        if (repo is null)
            return Results.Problem(
                title: "Not mounted",
                detail: $"'{path}' does not exist under {workspaceRoot}. " +
                        "Dexicon can only index paths bind-mounted into the container. See WORKSPACE_ROOT.",
                statusCode: 404);

        var relative = WorkspaceDiscovery.Forward(Path.GetRelativePath(Path.GetFullPath(workspaceRoot), repo.FullPath));
        if (relative == ".") relative = string.Empty;

        try
        {
            return await GitHistory.IsRepositoryAsync(repo, ct)
                ? Results.Ok(new GitRefsResponse(relative, true, await GitHistory.RefsAsync(repo, ct, @ref)))
                : Results.Ok(new GitRefsResponse(relative, false, null));
        }
        catch (GitHistoryException ex)
        {
            return Results.Problem(title: "Could not run git", detail: ex.Message, statusCode: 503);
        }
    }

    public static void MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/session").WithTags("Session");

        // Anonymous by necessity: signing in cannot require being signed in. The throttle
        // below is what stands between this and a guessing loop, together with the 600k
        // PBKDF2 iterations each attempt costs. See docs/decisions.md D-28.
        g.MapPost("/", async (SignInRequest body, TokenService tokens, AdminSessions sessions,
            LoginThrottle throttle, ILoggerFactory logs, HttpContext ctx, CancellationToken ct) =>
        {
            var log = logs.CreateLogger("Dexicon.SignIn");

            // Waited before the attempt is judged, so a correct password presented in the
            // middle of an attack waits too. Charging only failures would let an attacker
            // probe at full speed by never being right.
            // The turn is held until the outcome is recorded, so attempts sent together cannot all
            // pass on the same delay. A refused attempt is not judged and does not count as a failure.
            using var turn = await throttle.EnterAsync(ct);
            if (turn is null)
            {
                var seconds = Math.Max(1, (int)Math.Ceiling(throttle.Delay().TotalSeconds));
                ctx.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
                log.LogDebug("Sign-in refused while another attempt was being checked");
                return Results.Problem(
                    title: "Another sign-in is being checked",
                    detail: $"Sign-in attempts are checked one at a time. Try again in {seconds} s.",
                    statusCode: StatusCodes.Status429TooManyRequests);
            }

            if (!await tokens.VerifyPasswordAsync(body.Password, ct))
            {
                throttle.RecordFailure();
                log.LogWarning("Failed admin sign-in. {Failures} consecutive, next attempt delayed {Delay}",
                    throttle.Failures, throttle.Delay());
                return Results.Problem(
                    title: "Incorrect password", statusCode: StatusCodes.Status401Unauthorized);
            }

            throttle.Reset();
            var session = sessions.Issue();
            log.LogInformation("Admin signed in; session expires {ExpiresUtc:O}", session.ExpiresUtc);
            return Results.Ok(new SignInResponse(session.Presented, session.ExpiresUtc));
        }).Produces<SignInResponse>();

        // Revokes only a session whose value the caller already holds, so it needs no
        // scope of its own.
        g.MapDelete("/", (HttpContext ctx, AdminSessions sessions) =>
        {
            var header = ctx.Request.Headers.Authorization.FirstOrDefault();
            if (header is not null && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                sessions.Revoke(header["Bearer ".Length..].Trim());
            return Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);

        var t = app.MapGroup("/api/tokens").WithTags("Tokens");

        t.MapGet("/", async (RequestContext rc, CatalogDbContext db, CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;
            var rows = await db.Tokens.Include(x => x.Corpora)
                .OrderByDescending(x => x.CreatedUtc).ToListAsync(ct);
            return Results.Ok(rows.Select(x => x.ToSummary()));
        }).Produces<IReadOnlyList<TokenSummary>>();

        t.MapPost("/", CreateTokenAsync).Produces<CreatedTokenResponse>();

        t.MapDelete("/{id}", async (string id, RequestContext rc, TokenService tokens, IPrincipalEvictor evictor,
            CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;
            var revoked = await tokens.RevokeAsync(id, ct);
            if (!revoked) return Results.NotFound();

            // Revocation must be effective immediately, not after the principal cache TTL.
            evictor.EvictPrincipals();
            return Results.NoContent();
        }).Produces(StatusCodes.Status204NoContent);

        // Replaces the mapping outright rather than patching it, because the UI edits the
        // whole set of ticks at once and a partial update would need a way to say "leave
        // that one alone" that is indistinguishable from "untick it".
        //
        // No cache to evict: the mapping is read per request, never cached on the
        // principal, so the agent's next call already sees this.
        t.MapPut("/{id}/corpora", ReplaceCorporaAsync).Produces<TokenSummary>();

        // Replaced outright, as the mapping is, so that granting configure to an agent that
        // already works does not mean issuing a key and editing its configuration.
        t.MapPut("/{id}/scopes", async (string id, UpdateTokenScopesRequest body, RequestContext rc,
            TokenService tokens, CatalogDbContext db, IPrincipalEvictor evictor, ILoggerFactory logs,
            CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;
            return await SetScopesAsync(id, body, tokens, db, evictor, logs.CreateLogger("Dexicon.Keys"), ct);
        }).Produces<TokenSummary>();

        t.MapPut("/{id}/name", async (string id, RenameTokenRequest body, RequestContext rc,
            CatalogDbContext db, IPrincipalEvictor evictor, ILoggerFactory logs, CancellationToken ct) =>
            await RenameTokenAsync(id, body, rc, db, evictor, logs.CreateLogger("Dexicon.Keys"), ct))
            .Produces<TokenSummary>();
    }

    /// <summary>The longest name a key can be given.</summary>
    internal const int KeyNameMax = 200;

    /// <summary>
    /// What a key's name must be, for a new key and a renamed one, judged trimmed as it is stored; or null. A
    /// name is shown in the key list, the approval screen, the search log and log lines.
    /// </summary>
    internal static IResult? KeyNameProblem(string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested))
            return Results.Problem(title: "Name is required", statusCode: 400);

        var name = requested.Trim();
        if (name.Length > KeyNameMax)
            return Results.Problem(
                title: "A key name is too long",
                detail: $"A key name is at most {KeyNameMax} characters; this one is {name.Length}.",
                statusCode: 400);

        return name.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029')
            ? Results.Problem(
                title: "A key name cannot contain a control character",
                detail: "A line break, tab or other control character in a name breaks every listing that shows it.",
                statusCode: 400)
            : null;
    }

    /// <summary>
    /// The handler of <c>PUT /api/tokens/{id}/name</c>, a method so a test can put the principal cache on
    /// either side of it. A revoked key keeps its name, as it keeps its scopes. A request the key is waiting on,
    /// a removal or a configuration change, is renamed with it, so the approval screen names the key that asked.
    /// </summary>
    internal static async Task<IResult> RenameTokenAsync(string id, RenameTokenRequest body, RequestContext rc,
        CatalogDbContext db, IPrincipalEvictor evictor, ILogger log, CancellationToken ct)
    {
        if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;
        if (KeyNameProblem(body.Name) is { } bad) return bad;
        var name = body.Name.Trim();

        ApiToken? row;
        string previous;

        // As a corpus rename does: no removal filed between the two writes, and the waiting ones changed by
        // filter, so one decided meanwhile is left out rather than failing the save. The key is read under the
        // lock, so a rename that waited here sees the name the one ahead of it wrote.
        await ProposalService.Proposing.WaitAsync(ct);
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            row = await db.Tokens.AsNoTracking().Include(x => x.Corpora)
                .FirstOrDefaultAsync(x => x.Id == id && x.RevokedUtc == null, ct);
            if (row is null) return Results.NotFound();
            previous = row.Name;

            // By filter on the revocation too: revoking takes no lock, and a revoked key keeps its name.
            var renamed = await db.Tokens.Where(t => t.Id == id && t.RevokedUtc == null)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.Name, name), ct);
            if (renamed == 0) return Results.NotFound();

            // Not the caller's token from here, as in a corpus rename.
            await db.Proposals.Where(p => p.TokenId == id && p.Status == ProposalStatus.Pending)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.TokenName, name), CancellationToken.None);
            await db.ConfigRequests.Where(r => r.TokenId == id && r.Status == ProposalStatus.Pending)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.TokenName, name), CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
            row.Name = name;
        }
        finally
        {
            ProposalService.Proposing.Release();
        }

        // The name travels on the cached principal, as the scopes do.
        evictor.EvictPrincipals();
        log.LogInformation("Key {Previous} renamed to {Name}",
            DexiconAuthMiddleware.OneLine(previous), DexiconAuthMiddleware.OneLine(name));
        return Results.Ok(row.ToSummary());
    }

    /// <summary>The longest expiry <c>POST /api/tokens</c> accepts, about 100 years.</summary>
    internal const int MaxExpiryDays = 36_500;

    /// <summary>The handler of <c>POST /api/tokens</c>, a method so a test can call it without a server.</summary>
    internal static async Task<IResult> CreateTokenAsync(CreateTokenRequest body, RequestContext rc, TokenService tokens,
        CatalogDbContext db, CancellationToken ct)
    {
        if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;

        if (KeyNameProblem(body.Name) is { } badName) return badName;

        if (body.ExpiresInDays is < 0 or > MaxExpiryDays)
            return Results.Problem(
                title: "Invalid expiry",
                detail: $"expiresInDays is from 0 to {MaxExpiryDays:N0}, about 100 years, and 0 or leaving it out means "
                        + "the key does not expire. The key was not created.",
                statusCode: 400);

        var requested = body.Scopes is { Count: > 0 } ? body.Scopes : [Scopes.Search];
        if (UnissuableScopes(requested) is { } unissuable) return unissuable;

        // Checked before the key exists and saved with it. Mapped by a second save, the key was saved
        // first, so a refusal here, or a cancel between the two saves, left a key reaching every corpus
        // that was meant to reach some.
        if (ReadReach(body.AllCorpora, body.CorpusIds, omittedIsEvery: true, "The key was not created.", out var corpusIds)
            is { } unclear) return unclear;

        // The secret is hashed first: the lock below is held against every corpus creation, removal and
        // upload that waits behind a removal, and the hash takes a few hundred milliseconds.
        var expires = body.ExpiresInDays is { } d and > 0 ? DateTime.UtcNow.AddDays(d) : (DateTime?)null;
        var (row, issued) = tokens.Build(body.Name.Trim(), requested, expires, corpusIds);

        // Under the naming lock for a key restricted to corpora, from the check that they exist to the save
        // of its rows: a corpus removed between the two was a foreign key failure and a 500.
        var restricted = corpusIds is not null;
        if (restricted) await CorpusConfiguration.Naming.WaitAsync(ct);
        try
        {
            if (corpusIds is not null
                && await UnknownCorporaAsync(db, corpusIds, "The key was not created.", ct) is { } unknown) return unknown;

            await tokens.SaveAsync(row, ct);
        }
        finally
        {
            if (restricted) CorpusConfiguration.Naming.Release();
        }

        // The highest-value thing on the page: the step between installed and working.
        return Results.Ok(new CreatedTokenResponse(row.ToSummary(), issued.Presented, McpAddCommand(issued.Presented, rc.Address)));
    }

    /// <summary>The handler of <c>PUT /api/tokens/{id}/corpora</c>, a method so a test can call it without a server.</summary>
    internal static async Task<IResult> ReplaceCorporaAsync(string id, UpdateTokenCorporaRequest body, RequestContext rc,
        CatalogDbContext db, CancellationToken ct)
    {
        if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;

        // A request that does not say whether the key reaches every corpus or only some is refused and
        // changes nothing, rather than read as either.
        if (ReadReach(body.AllCorpora, body.CorpusIds, omittedIsEvery: false, "The mapping was not changed.", out var wanted)
            is { } unclear) return unclear;

        var (refused, token) = await MapCorporaAsync(db, id, wanted, ct);
        if (refused is not null) return refused;

        // The key was read under the lock and the save fixed up its collection, so the reply needs no
        // read after the save.
        return Results.Ok(token!.ToSummary());
    }

    /// <summary>
    /// Replace a key's scopes, once the caller is known to be the admin. A method of its own
    /// so a test can put the principal cache on either side of it, since the eviction is what
    /// makes a removed scope stop working on the agent's next call.
    /// </summary>
    internal static async Task<IResult> SetScopesAsync(string id, UpdateTokenScopesRequest body,
        TokenService tokens, CatalogDbContext db, IPrincipalEvictor evictor, ILogger log, CancellationToken ct)
    {
        if (body.Scopes is not { Count: > 0 })
            return Results.Problem(
                title: "No scope",
                detail: "A key needs at least one scope. To stop a key working, revoke it.",
                statusCode: 400);
        if (UnissuableScopes(body.Scopes) is { } unissuable) return unissuable;

        if (!await tokens.SetScopesAsync(id, body.Scopes, ct)) return Results.NotFound();

        // Scopes travel on the cached principal, unlike the mapping, so without this the
        // agent keeps its old ones until the cache entry expires.
        evictor.EvictPrincipals();

        // What was stored, and not the request as well: every requested scope was checked
        // above to be issuable, so the two differ only in spelling and repetition, and the
        // request's own text could carry a line break into the log (" search\n" passes the
        // check once trimmed).
        // Not the caller's token: the scopes are saved and the cache evicted, and a cancel here
        // would skip the line below for a change that has happened.
        var token = await db.Tokens.AsNoTracking().Include(x => x.Corpora).FirstAsync(x => x.Id == id, CancellationToken.None);
        log.LogInformation("Key {Key} scopes set to {Scopes}", DexiconAuthMiddleware.OneLine(token.Name), token.Scopes);
        return Results.Ok(token.ToSummary());
    }

    /// <summary>
    /// A problem result naming each requested scope a key may not hold, or null when all
    /// of them may be. Administration is absent from <see cref="Scopes.Issuable"/>, so a
    /// request for it is refused here with the reason. A null element binds from JSON like
    /// any other and is not a scope, so it is refused too rather than dereferenced.
    /// </summary>
    internal static IResult? UnissuableScopes(IReadOnlyList<string?> requested)
    {
        var unknown = requested
            .Where(s => s is null || !Scopes.Issuable.Contains(s.Trim(), StringComparer.OrdinalIgnoreCase))
            .Select(s => s ?? "null")
            .ToList();
        bool Asks(string scope) => requested.Any(s => string.Equals(s?.Trim(), scope, StringComparison.OrdinalIgnoreCase));
        if (unknown.Count == 0 && Asks(Scopes.Configure) && Asks(Scopes.ConfigureWithApproval))
            return Results.Problem(
                title: "Conflicting scopes",
                detail: $"A key holds {Scopes.Configure} or {Scopes.ConfigureWithApproval}, not both: with "
                        + $"{Scopes.Configure} its changes are applied without being asked for.",
                statusCode: 400);

        return unknown.Count == 0
            ? null
            : Results.Problem(
                title: "Unknown scope",
                detail: $"{string.Join(", ", unknown)}. A key may hold " +
                        $"{string.Join(" or ", Scopes.Issuable)}. A key cannot have the admin scope, " +
                        "so that no credential in an agent's configuration can delete a corpus.",
                statusCode: 400);
    }

    /// <summary>The most corpora one request can name. The ids reach a query as parameters, which SQLite limits.</summary>
    internal const int MaxReachIds = 1_000;

    /// <summary>
    /// The reach a request asks for: null for every corpus, otherwise the corpora named, which may
    /// be none. Returns a problem result when the request does not say which it means, and null
    /// when <paramref name="wanted"/> holds the answer.
    ///
    /// <paramref name="allCorpora"/> decides when it is sent: true takes no ids, and false needs the
    /// list, an empty one meaning none. Without it, ids restrict the key to them, and an empty list is
    /// refused because it does not say whether it means none or every corpus. A request that sends
    /// neither field is every corpus when <paramref name="omittedIsEvery"/> is set, which is a new key's
    /// documented default, and is refused otherwise: on a key that exists it would lift a restriction
    /// by omission.
    /// </summary>
    internal static IResult? ReadReach(
        bool? allCorpora, IReadOnlyList<string>? corpusIds, bool omittedIsEvery, string outcome, out List<string>? wanted)
    {
        wanted = null;
        if (allCorpora == true)
        {
            if (corpusIds is { Count: > 0 })
                return Results.Problem(
                    title: "Conflicting corpus reach",
                    detail: "allCorpora: true lets the key reach every corpus, so corpusIds must be empty or left out. "
                            + outcome,
                    statusCode: 400);
            return null;
        }

        if (allCorpora == false && corpusIds is null)
            return Results.Problem(
                title: "Corpus ids are required",
                detail: "allCorpora: false restricts the key to corpusIds, so send them: an empty list reaches no corpus. "
                        + outcome,
                statusCode: 400);

        if (corpusIds is { Count: > 0 } || allCorpora == false)
        {
            var distinct = corpusIds!.Distinct(StringComparer.Ordinal).ToList();
            if (distinct.Count > MaxReachIds)
                return Results.Problem(
                    title: "Too many corpus ids",
                    detail: $"A request names at most {MaxReachIds:N0} corpora. " + outcome,
                    statusCode: 400);

            wanted = distinct;
            return null;
        }

        if (omittedIsEvery && corpusIds is null) return null;

        return Results.Problem(
            title: "Say which corpora",
            detail: "An empty or missing corpusIds does not say whether the key reaches every corpus or none. "
                    + "Send allCorpora: true for every corpus, or allCorpora: false with corpusIds for those only; "
                    + "an empty list then reaches none. " + outcome,
            statusCode: 400);
    }

    /// <summary>
    /// Replace which corpora a key reaches: <paramref name="corpusIds"/> null for every corpus,
    /// otherwise exactly those, and none for an empty list. Returns a problem result when an id does
    /// not exist and a 404 when the key does not, and otherwise the key as saved.
    ///
    /// An unknown id is refused rather than dropped. Silently ignoring one would leave the
    /// key mapped to fewer corpora than the operator ticked, and dropping the last one would
    /// leave it reaching nothing.
    ///
    /// The setting and the rows are saved together. Under the lock a corpus's creation takes, so
    /// that a key creating a corpus and the admin replacing its reach cannot interleave: the
    /// creation reads whether the key reaches every corpus and adds the new one to its mapping if
    /// not, and a replacement between the two left a key that reaches every corpus holding a row.
    ///
    /// The key is read under the lock, by a context that has not read it before. A key read before
    /// the wait holds the values of before it: a change made meanwhile by the request that held the
    /// lock is not seen, the setting assigned here equals the stale one, no update is sent, and the
    /// rows are replaced beside a setting that no longer matches them. The setting is also marked
    /// modified, so that it is written whatever the context believed it was.
    /// </summary>
    internal static async Task<(IResult? Refusal, ApiToken? Key)> MapCorporaAsync(
        CatalogDbContext db, string tokenId, IReadOnlyList<string>? corpusIds, CancellationToken ct)
    {
        await CorpusConfiguration.Naming.WaitAsync(ct);
        try
        {
            var token = await db.Tokens.Include(t => t.Corpora).FirstOrDefaultAsync(t => t.Id == tokenId, ct);
            if (token is null) return (Results.NotFound(), null);

            var wanted = corpusIds?.Distinct(StringComparer.Ordinal).ToList();
            if (wanted is not null
                && await UnknownCorporaAsync(db, wanted, "The mapping was not changed.", ct) is { } unknown) return (unknown, null);

            var existing = await db.TokenCorpora.Where(tc => tc.TokenId == tokenId).ToListAsync(ct);
            db.TokenCorpora.RemoveRange(existing);
            foreach (var corpusId in wanted ?? [])
                db.TokenCorpora.Add(new TokenCorpus { TokenId = tokenId, CorpusId = corpusId });
            token.AllCorpora = wanted is null;
            db.Entry(token).Property(t => t.AllCorpora).IsModified = true;

            await db.SaveChangesAsync(ct);
            return (null, token);
        }
        finally
        {
            CorpusConfiguration.Naming.Release();
        }
    }

    /// <summary>A problem result naming each id that is not a corpus, or null when every one is.</summary>
    private static async Task<IResult?> UnknownCorporaAsync(
        CatalogDbContext db, List<string> wanted, string outcome, CancellationToken ct)
    {
        if (wanted.Count == 0) return null;

        var known = await db.Corpora.Where(c => wanted.Contains(c.Id)).Select(c => c.Id).ToListAsync(ct);
        var unknown = wanted.Except(known, StringComparer.Ordinal).ToList();
        return unknown.Count == 0
            ? null
            : Results.Problem(
                title: "Unknown corpus",
                detail: $"No corpus with id {string.Join(", ", unknown)}. {outcome}",
                statusCode: 400);
    }

    public static void MapHealthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/healthz/live", () => Results.Ok(new { status = "ok" })).WithTags("Health");

        app.MapGet("/healthz/ready", async (IVectorStore vectors, CatalogDbContext db, CancellationToken ct) =>
        {
            // Ollama being down does NOT make the service unready: keyword search still
            // works, and taking the whole service down because embeddings are cold is a
            // worse outage than the one being reported.
            var qdrant = await vectors.PingAsync(ct);
            var catalogue = await db.Database.CanConnectAsync(ct);
            var ready = qdrant && catalogue;

            return ready
                ? Results.Ok(new { status = "ready", qdrant, catalogue })
                : Results.Json(new { status = "not-ready", qdrant, catalogue }, statusCode: 503);
        }).WithTags("Health");

        app.MapGet("/api/embedding-providers", (RequestContext rc, IEmbeddingGeneratorFactory factory,
            IModelCatalog catalog, IOptions<DexiconOptions> opts) =>
        {
            if (rc.RequireScope(Scopes.Search) is { } denied) return denied;

            var providers = factory.ProviderNames.Select(name =>
            {
                var options = factory.Options(name);
                var managed = catalog.IsManaged(name);

                // "Configured" means usable, not merely present. A provider whose API key
                // is missing looks identical in a list until someone picks it and the
                // failure surfaces at index time, an hour later and three steps away.
                var needsKey = options.Kind is EmbeddingProviderKind.OpenAI or EmbeddingProviderKind.AzureOpenAI;
                var hasKey = !needsKey
                             || !string.IsNullOrWhiteSpace(options.ApiKey)
                             || (options.ApiKeyEnvVar is { Length: > 0 } v
                                 && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(v)));

                var detail = hasKey
                    ? null
                    : $"No API key. Set {options.ApiKeyEnvVar ?? "an API key"} in the environment.";

                return new EmbeddingProviderInfo(
                    name, options.Kind.ToString().ToLowerInvariant(), managed, hasKey, detail);
            }).ToList();

            return Results.Ok(new EmbeddingProviderList(opts.Value.Embedding.Provider, providers));
        }).Produces<EmbeddingProviderList>().WithTags("System");

        app.MapGet("/api/embedding-models", async (string? provider, RequestContext rc,
            IModelCatalog catalog, IEmbeddingGeneratorFactory factory, CatalogDbContext db,
            IModelProfiles profiles, IOptions<DexiconOptions> opts, CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Search) is { } denied) return denied;

            var name = string.IsNullOrWhiteSpace(provider) ? opts.Value.Embedding.Provider : provider;

            IReadOnlyList<AvailableModel> models;
            try
            {
                models = await catalog.ListAsync(name, ct);
            }
            catch (UnknownEmbeddingProviderException ex)
            {
                return Results.Problem(title: "Unknown embedding provider", detail: ex.Message, statusCode: 400);
            }
            catch (EmbeddingUnavailableException ex)
            {
                return Results.Problem(title: "Provider unavailable", detail: ex.Message, statusCode: 503);
            }

            // Which are in use, so the UI can warn before someone removes one that four
            // corpora depend on. Matched on provider AND model: the same model name under
            // two providers is two different vector spaces.
            var inUse = (await db.ChunkSets
                    .Select(s => new { s.EmbeddingProvider, s.EmbeddingModel })
                    .Distinct().ToListAsync(ct))
                .Where(s => string.Equals(s.EmbeddingProvider, name, StringComparison.OrdinalIgnoreCase))
                .Select(s => ModelNames.Listed(s.EmbeddingModel))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var managed = catalog.IsManaged(name);

            // Ollama serves chat models from the same endpoint and they cannot embed, so
            // offering them would turn a bad pick into a 503 at index time. A hosted
            // provider's list is curated already, so nothing to filter.
            var candidates = models
                .Where(m => !managed || ModelNames.LooksLikeAnEmbeddingModel(m.Name, m.Family))
                .ToList();

            // The framing travels with the model, because "embedded raw" is the one state
            // nobody would think to ask about and the one that silently costs recall.
            // Grouped, not keyed directly. A measurement is stored under the model name it
            // was requested with, and `embeddinggemma` and `embeddinggemma:latest` are the
            // same model under two names: both are legal rows, since the table's key is
            // (provider, model), and both normalise to one key here. Keying threw
            // ArgumentException and took the whole models list to a 500 — a listing that
            // cannot survive its own stored data.
            //
            // The most recent wins, because a re-probe is a correction.
            var measured = (await db.ModelMeasurements
                    .Where(x => x.Provider == name)
                    .ToListAsync(ct))
                .GroupBy(x => ModelNames.Normalise(x.Model), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => g.OrderByDescending(x => x.MeasuredUtc).First(),
                    StringComparer.OrdinalIgnoreCase);

            var listed = new List<EmbeddingModelInfo>(candidates.Count);
            foreach (var m in candidates)
            {
                var templates = await profiles.ForAsync(new EmbeddingTarget(name, m.Name), ct);
                measured.TryGetValue(ModelNames.Normalise(m.Name), out var facts);

                listed.Add(new EmbeddingModelInfo(
                    m.Name, m.SizeBytes,
                    // A measured dimensionality beats "unknown until first use".
                    m.Dimensions ?? facts?.Dimensions,
                    inUse.Contains(ModelNames.Listed(m.Name)),
                    templates.Document, templates.Query, templates.Origin.ToString().ToLowerInvariant(),
                    MeasurementOf(facts)));
            }

            return Results.Ok(new EmbeddingModelList(
                name, managed, opts.Value.Embedding.Model, listed,
                // Said plainly: an empty list otherwise reads as "the provider is broken".
                listed.Count == 0
                    ? managed
                        ? $"No embedding models are pulled. Pull one, or run: docker compose exec dexicon-ollama ollama pull {opts.Value.Embedding.Model}"
                        : $"Provider '{name}' has no models configured. Add them under Dexicon:Embedding:Providers:{name}:Models."
                    : null));
        }).Produces<EmbeddingModelList>().WithTags("System");

        app.MapPut("/api/embedding-models/profile", async (SaveModelProfileRequest body, RequestContext rc,
            CatalogDbContext db, IMemoryCache cache, IndexJobQueue queue,
            IOptions<DexiconOptions> opts, CancellationToken ct) =>
            await SaveModelProfileAsync(body, rc, db, cache, queue, opts, ct))
            .Produces<ModelProfileSaved>().WithTags("System");

        app.MapPost("/api/embedding-models/probe", ProbeModelAsync)
            .Produces<Dexicon.Core.Embedding.ModelCapabilities>().WithTags("System");

        app.MapPost("/api/embedding-models/pull", async (PullModelRequest body, HttpContext http,
            RequestContext rc, IModelCatalog catalog, IOptions<DexiconOptions> opts,
            ILoggerFactory logs, CancellationToken ct) =>
        {
            // Admin, not ingest: this downloads gigabytes onto a shared volume.
            if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;

            if (string.IsNullOrWhiteSpace(body.Model))
                return Results.Problem(title: "A model name is required", statusCode: 400);

            var model = body.Model.Trim();
            var provider = string.IsNullOrWhiteSpace(body.Provider) ? opts.Value.Embedding.Provider : body.Provider.Trim();
            var log = logs.CreateLogger("Dexicon.ModelPull");

            // Server-sent events, because a pull takes minutes and a progress bar that
            // only moves when it finishes is not a progress bar. Same transport the
            // indexing UI already uses, so the client needs nothing new.
            http.Response.Headers.ContentType = "text/event-stream";
            http.Response.Headers.CacheControl = "no-cache";

            try
            {
                await foreach (var progress in catalog.PullAsync(provider, model, ct))
                {
                    var json = JsonSerializer.Serialize(new
                    {
                        model,
                        provider,
                        progress.Status,
                        progress.Completed,
                        progress.Total,
                        progress.Percent,
                        progress.Done,
                    }, JsonOptions.Web);

                    await http.Response.WriteAsync($"data: {json}\n\n", ct);
                    await http.Response.Body.FlushAsync(ct);
                }

                log.LogInformation("Pulled {Model} into provider {Provider}",
                    DexiconAuthMiddleware.OneLine(model), DexiconAuthMiddleware.OneLine(provider));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The client navigated away. Ollama keeps the partial download and
                // resumes next time, so there is nothing to clean up.
                log.LogInformation("Pull of {Model} was cancelled by the client", DexiconAuthMiddleware.OneLine(model));
            }
            catch (Exception ex) when (ex is EmbeddingUnavailableException
                                          or UnknownEmbeddingProviderException
                                          or InvalidOperationException)
            {
                log.LogWarning(ex, "Pull of {Model} failed", DexiconAuthMiddleware.OneLine(model));
                var json = JsonSerializer.Serialize(new { model, provider, error = ex.Message }, JsonOptions.Web);
                await http.Response.WriteAsync($"data: {json}\n\n", CancellationToken.None);
            }

            return Results.Empty;
        }).WithTags("System");

        app.MapDelete("/api/embedding-models/{model}", async (string model, string? provider, RequestContext rc,
            IModelCatalog catalog, CatalogDbContext db, IOptions<DexiconOptions> opts, CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;

            var name = string.IsNullOrWhiteSpace(provider) ? opts.Value.Embedding.Provider : provider;

            // Refuse while anything depends on it. Deleting a model out from under a chunk
            // set does not fail immediately: the set keeps its vectors and its collection, and
            // breaks only at the next index or the next semantic query, by which point the
            // cause is several steps away.
            var usedBy = (await db.ChunkSets
                    .Select(s => new { s.Name, Corpus = s.Corpus!.Name, s.EmbeddingProvider, s.EmbeddingModel })
                    .ToListAsync(ct))
                .Where(s => string.Equals(s.EmbeddingProvider, name, StringComparison.OrdinalIgnoreCase)
                            && ModelNames.SameListedModel(s.EmbeddingModel, model))
                .ToList();

            if (usedBy.Count > 0)
                return Results.Problem(
                    title: "Model is in use",
                    detail: $"'{model}' is the embedding model for " +
                            string.Join(", ", usedBy.Select(u => $"{u.Corpus}:{u.Name}")) +
                            ". A chunk set cannot change its model, so delete these sets first. To delete a default set, first add a set with another model and promote it.",
                    statusCode: 409);

            if (ModelNames.SameListedModel(model, opts.Value.Embedding.Model)
                && string.Equals(name, opts.Value.Embedding.Provider, StringComparison.OrdinalIgnoreCase))
                return Results.Problem(
                    title: "Model is the configured default",
                    detail: $"'{model}' is DEXICON__EMBEDDING__MODEL, so new corpora would be created " +
                            "against a model that is no longer available. Change the configuration first.",
                    statusCode: 409);

            try
            {
                await catalog.DeleteAsync(name, model, ct);
                return Results.NoContent();
            }
            catch (UnknownEmbeddingProviderException ex)
            {
                return Results.Problem(title: "Unknown embedding provider", detail: ex.Message, statusCode: 400);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(title: "Provider does not manage models", detail: ex.Message, statusCode: 400);
            }
            catch (EmbeddingUnavailableException ex)
            {
                return Results.Problem(title: "Could not delete model", detail: ex.Message, statusCode: 503);
            }
        }).Produces(StatusCodes.Status204NoContent).WithTags("System");

        app.MapGet("/healthz", async (RequestContext rc, IVectorStore vectors, IEmbeddingService embedder,
            IModelCatalog catalog, IEmbeddingGeneratorFactory factory, CatalogDbContext db,
            IModelProfiles profiles, ScopeResolver scopes, IMemoryCache cache, IOptions<DexiconOptions> opts,
            CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Search) is { } denied) return denied;
            var visible = await scopes.VisibleAsync(rc.RequirePrincipal(), ct);

            var qdrant = await vectors.PingAsync(ct);
            var target = new EmbeddingTarget(opts.Value.Embedding.Provider, opts.Value.Embedding.Model);

            var embeddingError = await EmbeddingErrorAsync(target, embedder, catalog, cache, ct);

            // KnownDimensions never calls out, and is empty once the probe's entry expires. The chunk sets
            // record the same figure.
            var dims = embedder.KnownDimensions(target);
            if (dims == 0) dims = await RecordedDimensionsAsync(db, target, ct);

            var visibleIds = visible.Select(c => c.Id).ToList();
            var (corpora, activeJob) = await ReachableActivityAsync(db, visibleIds, ct);

            return Results.Ok(new HealthResponse(
                qdrant ? "ok" : "degraded",
                ThisAssembly.Version,
                new HealthDependency(qdrant, opts.Value.Qdrant.Endpoint),
                new EmbeddingHealth(
                    embeddingError is null, EndpointOf(factory, opts.Value, target.Provider),
                    target.Provider, target.Model, dims, embeddingError),
                corpora,
                activeJob?.ToSummary(),
                await MissingModelsAsync(db, catalog, cache, visibleIds,
                    rc.RequirePrincipal().TokenId, ct),
                await ChangedModelsAsync(db, visibleIds, ct),
                await ChangedFramingsAsync(db, profiles, visibleIds, ct),
                // The UI polls this, and what it shows beside the Approvals link is the count.
                rc.RequirePrincipal().Scopes.Contains(Scopes.Admin)
                    ? await db.Proposals.CountAsync(p => p.Status == ProposalStatus.Pending, ct)
                      + await db.ConfigRequests.CountAsync(r => r.Status == ProposalStatus.Pending, ct)
                    : null));
        }).Produces<HealthResponse>().WithTags("Health");
    }

    /// <summary>
    /// The number of corpora a caller reaches and the newest running job in one of them, which is what
    /// <c>/healthz</c> reports of the catalogue. A count of every corpus and a job in any of them are what
    /// a key would otherwise learn about the ones it does not reach. A Running row whose lease has lapsed
    /// is a job that stopped without saying so, and is not active.
    /// </summary>
    internal static async Task<(int Corpora, IndexJob? ActiveJob)> ReachableActivityAsync(
        CatalogDbContext db, IReadOnlyCollection<string> visibleIds, CancellationToken ct)
    {
        var activeJob = await IndexingActivity.LiveJobs(db, DateTime.UtcNow)
            .Where(j => j.State == JobState.Running && visibleIds.Contains(j.CorpusId))
            .OrderByDescending(j => j.StartedUtc).FirstOrDefaultAsync(ct);

        return (visibleIds.Count, activeJob);
    }

    /// <summary>
    /// The handler of <c>POST /api/embedding-models/probe</c>, a method so a test can call it without a server.
    /// It needs <c>admin</c>: it makes two dozen calls to the provider, which for a hosted one are the
    /// server's own credentials and quota, and it saves what it measures as the model's measurement, which
    /// sets the chunk budget of every chunk set on that model.
    /// </summary>
    internal static async Task<IResult> ProbeModelAsync(ProbeModelRequest body, RequestContext rc,
        ModelProbe probe, CatalogDbContext db, IOptions<DexiconOptions> opts, CancellationToken ct)
    {
        if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;

        if (string.IsNullOrWhiteSpace(body.Model))
            return Results.Problem(title: "A model name is required", statusCode: 400);

        var target = new EmbeddingTarget(
            string.IsNullOrWhiteSpace(body.Provider) ? opts.Value.Embedding.Provider : body.Provider.Trim(),
            body.Model.Trim());

        // The probe is two dozen sequential embed calls, each with the embedding
        // client's own 120 s timeout, so on a backend that is busy indexing it can run
        // for the better part of an hour. It has no partial answer to give, so grinding
        // is only a slower way to fail: bounded here, where the reason is known, rather
        // than left to whatever the caller does about a request that never returns.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ProbeDeadline);

        try
        {
            var caps = await probe.RunAsync(target, deadline.Token);

            // Remembered, because a measurement that has to be taken again is a
            // measurement nobody takes. Two dozen embed calls to learn a number that
            // then vanished on reload is why the chunk size field could never say what
            // the chosen model accepts.
            var row = await MeasuredModels.RowForAsync(db, target, ct);

            row.Dimensions = caps.Dimensions;
            row.MaxInputChars = caps.MaxInputChars;
            row.TruncatesSilently = caps.TruncatesSilently;
            row.RecommendedChunkChars = caps.RecommendedChunkChars;
            row.RecommendedChunkTokens = caps.RecommendedChunkTokens;
            row.CharsPerToken = caps.CharsPerToken;
            row.ContextTokens = caps.ContextTokens;
            row.MeasuredUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);

            return Results.Ok(caps);
        }
        catch (UnknownEmbeddingProviderException ex)
        {
            return Results.Problem(title: "Unknown embedding provider", detail: ex.Message, statusCode: 400);
        }
        catch (EmbeddingUnavailableException ex)
        {
            return Results.Problem(title: "Provider unavailable", detail: ex.Message, statusCode: 503);
        }
        // Ours, not the caller's: a client that went away is not a timeout, and
        // reporting it as one would put an error on a screen nobody is looking at.
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return Results.Problem(
                title: "The model probe timed out",
                detail: $"No answer within {ProbeDeadline.TotalSeconds:F0}s. The probe embeds two dozen inputs, "
                      + "and the embedding service answers indexing first, so this usually means an index job is "
                      + "running. Check index_status or the Jobs view, and probe again when it has finished.",
                statusCode: 504);
        }
    }

    /// <summary>
    /// <c>PUT /api/embedding-models/profile</c>: saves the task framing for one model. When the row is
    /// new or either template differs from the stored row, it also queues a rebuild of every chunk set on
    /// the model. A save of the same templates, with or without new notes, queues nothing. A method of its
    /// own so a test calls the handler that is mapped.
    /// </summary>
    internal static async Task<IResult> SaveModelProfileAsync(
        SaveModelProfileRequest body, RequestContext rc, CatalogDbContext db, IMemoryCache cache,
        IndexJobQueue queue, IOptions<DexiconOptions> opts, CancellationToken ct)
    {
        if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;

        if (string.IsNullOrWhiteSpace(body.Model))
            return Results.Problem(title: "A model name is required", statusCode: 400);

        // A template without the placeholder would silently drop every input and embed
        // a constant string, which returns the same vector for everything.
        foreach (var (label, template) in new[]
                 { ("documentTemplate", body.DocumentTemplate), ("queryTemplate", body.QueryTemplate) })
        {
            if (string.IsNullOrEmpty(template) || !template.Contains("{text}", StringComparison.Ordinal))
                return Results.Problem(
                    title: $"{label} must contain {{text}}",
                    detail: "That is where the text being embedded goes. Use exactly \"{text}\" to embed it unchanged.",
                    statusCode: 400);
        }

        if (body.QueryTemplate.Contains("{title}", StringComparison.Ordinal))
            return Results.Problem(
                title: "queryTemplate cannot contain {title}",
                detail: "A query has no title. {title} is for documentTemplate, where it becomes the file's title.",
                statusCode: 400);

        var provider = string.IsNullOrWhiteSpace(body.Provider) ? opts.Value.Embedding.Provider : body.Provider;

        // Stored under the lower-case name without `:latest`. The Embedding models screen sends the name
        // Ollama lists (`embeddinggemma:latest`) and a chunk set records `embeddinggemma` or
        // whatever was typed; one model, so one row, and the one the indexer finds.
        var target = new EmbeddingTarget(provider, body.Model.Trim());
        var model = target.CanonicalModel;

        var existing = await db.ModelProfiles.FirstOrDefaultAsync(
            p => p.Provider == provider && p.Model == model, ct);

        // A rebuild re-embeds every file of every set on the model. A file's fingerprint covers both
        // templates (ModelTemplates.Fingerprint), so a change to either one makes every file stale for
        // the next refresh. That includes a query-only change, which leaves the vectors as they were:
        // the work is queued here, and listed in the answer, instead of running at the next refresh.
        // Notes are in neither the vectors nor the fingerprint. A new row queues whatever it holds, so
        // that saving a built-in entry as a row rebuilds sets that were embedded before the entry existed.
        // Putting {title} where "none" stood changes nothing in a set without titles, which is rebuilt all the same.
        var templatesChanged = existing is null
            || !string.Equals(existing.DocumentTemplate, body.DocumentTemplate, StringComparison.Ordinal)
            || !string.Equals(existing.QueryTemplate, body.QueryTemplate, StringComparison.Ordinal);

        if (existing is null)
        {
            db.ModelProfiles.Add(new EmbeddingModelProfile
            {
                Provider = provider,
                Model = model,
                DocumentTemplate = body.DocumentTemplate,
                QueryTemplate = body.QueryTemplate,
                Notes = body.Notes,
                CreatedUtc = DateTime.UtcNow,
                UpdatedUtc = DateTime.UtcNow,
            });
        }
        else
        {
            existing.DocumentTemplate = body.DocumentTemplate;
            existing.QueryTemplate = body.QueryTemplate;
            existing.Notes = body.Notes;

            // UpdatedUtc is when a template last changed. ModelFraming.UnchangedSinceAsync compares it with
            // the start of an index pass and, if it is later, the pass does not record its framing. A save
            // of the same templates queues no rebuild to correct that, so it leaves the time alone.
            if (templatesChanged) existing.UpdatedUtc = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
        cache.Remove(ModelProfiles.CacheKey(target));

        if (!templatesChanged)
            return Results.Ok(new ModelProfileSaved(
                provider, model, [], "The templates are unchanged: no chunk set was re-indexed."));

        // Not cancellable from here. The framing is committed and the rebuilds apply it. A cancel
        // between the two leaves queries framed one way against stored document vectors framed
        // another, and saving the same values again queues nothing. CorpusConfiguration.UpdateSourceAsync
        // also queues only when something changed, and is not cancellable after its save for the same reason.
        //
        // Every set on this model is now stale: its documents were embedded with the old
        // template and its queries arrive framed with the new one. A set records the name it
        // was created with, so `embeddinggemma` and `embeddinggemma:latest` are both this
        // model; the tag is compared in memory, where the rule lives.
        var affected = (await db.ChunkSets
                .Where(s => s.EmbeddingProvider == provider)
                .Select(s => new { s.Id, s.CorpusId, s.Name, s.EmbeddingModel, Corpus = s.Corpus!.Name })
                .ToListAsync(CancellationToken.None))
            .Where(s => ModelNames.SameModel(s.EmbeddingModel, model))
            .ToList();

        var queued = new List<string>();
        foreach (var set in affected)
        {
            await queue.EnqueueAsync(set.CorpusId, JobKind.Rebuild, set.Id, CancellationToken.None);
            queued.Add($"{set.Corpus}:{set.Name}");
        }

        return Results.Ok(new ModelProfileSaved(
            provider, model, queued,
            queued.Count == 0
                ? null
                : queued.Count == 1
                    ? "1 chunk set is re-indexing, because a change of framing changes its vectors."
                    : $"{queued.Count} chunk sets are re-indexing, because a change of framing changes their vectors."));
    }

    /// <summary>
    /// Where the provider actually in use answers, not where Ollama does.
    ///
    /// This reported <c>Ollama.Endpoint</c> unconditionally, so a deployment whose default
    /// is OpenAI showed the address of a container it never talks to, beside a reachability
    /// badge for a backend on the other side of the internet. Azure has its own endpoint
    /// and OpenAI has exactly one, which is why the last arm is a constant rather than a
    /// setting nobody can change.
    /// </summary>
    internal static string EndpointOf(IEmbeddingGeneratorFactory factory, DexiconOptions opts, string provider)
    {
        EmbeddingProviderOptions configured;
        try { configured = factory.Options(provider); }
        // A default naming a provider that is not configured is a misconfiguration the
        // reachability probe already reports. Do not also invent an address for it.
        catch (UnknownEmbeddingProviderException) { return "(no such provider)"; }

        return configured.Kind switch
        {
            EmbeddingProviderKind.Ollama => configured.Endpoint ?? opts.Ollama.Endpoint,
            EmbeddingProviderKind.AzureOpenAI => configured.Endpoint ?? "(no endpoint configured)",
            _ => configured.Endpoint ?? "https://api.openai.com/v1",
        };
    }

    /// <summary>
    /// Why the default embedding model cannot be used, or null. <c>/healthz</c> is polled while the web UI is
    /// open, so a provider whose models Dexicon manages (Ollama) is asked for its list: an embed would load the model,
    /// and hold its memory for the keep-alive. The list does not show that a listed model loads. A hosted
    /// provider's list is the configured one and says nothing about the provider, so it is asked for the
    /// dimensionality, which embeds once per cache entry.
    ///
    /// The answer is cached for one poll interval and shared by every caller, so this check makes no call within
    /// that interval of an answer, including an answer that the provider did not respond.
    /// </summary>
    internal static async Task<string?> EmbeddingErrorAsync(
        EmbeddingTarget target, IEmbeddingService embedder, IModelCatalog catalog, IMemoryCache cache,
        CancellationToken ct)
    {
        var key = $"health-embedding::{target.Provider}::{target.Model}";
        if (cache.TryGetValue(key, out string? cached)) return cached;

        string? error = null;
        try
        {
            if (!catalog.IsManaged(target.Provider))
                await embedder.ProbeDimensionsAsync(target, ct);
            else if (!(await catalog.ListAsync(target.Provider, ct)).Any(m => ModelNames.SameListedModel(m.Name, target.Model)))
                error = $"Provider '{target.Provider}' does not list the model '{target.Model}'. Pull it to " +
                        "restore semantic search and indexing for the chunk sets that use it.";
        }
        catch (Exception ex) when (ex is EmbeddingUnavailableException or UnknownEmbeddingProviderException)
        {
            ct.ThrowIfCancellationRequested();
            error = ex.Message;
        }

        cache.Set(key, error, TimeSpan.FromSeconds(15));
        return error;
    }

    /// <summary>
    /// The dimensionality the newest chunk set on this model records, or 0. Read across every corpus: it is a
    /// property of the model the report already names.
    /// </summary>
    internal static async Task<int> RecordedDimensionsAsync(
        CatalogDbContext db, EmbeddingTarget target, CancellationToken ct)
    {
        var sets = await db.ChunkSets.AsNoTracking()
            .Where(s => s.EmbeddingDimensions > 0)
            .OrderByDescending(s => s.CreatedUtc)
            .Select(s => new { s.EmbeddingProvider, s.EmbeddingModel, s.EmbeddingDimensions })
            .ToListAsync(ct);

        return sets.FirstOrDefault(s =>
            string.Equals(s.EmbeddingProvider, target.Provider, StringComparison.OrdinalIgnoreCase)
            && ModelNames.SameListedModel(s.EmbeddingModel, target.Model))?.EmbeddingDimensions ?? 0;
    }

    /// <summary>
    /// Chunk sets whose model the provider no longer has.
    ///
    /// Scoped to what the caller can reach, as the count of corpora and the running job are: a set
    /// names its corpus, and a corpus a key is not mapped to is not that key's to see.
    ///
    /// Cached, because <c>/healthz</c> is polled every fifteen seconds per open tab and
    /// this costs a listing per provider. A minute is short enough that pulling a model
    /// back clears the warning while you are still looking at the screen. While a listing
    /// fails, each request asks again, and waits out the listing timeout if the provider
    /// does not answer.
    /// </summary>
    internal static async Task<IReadOnlyList<MissingModel>> MissingModelsAsync(
        CatalogDbContext db, IModelCatalog catalog, IMemoryCache cache,
        IReadOnlyList<string> corpusIds, string cacheScope, CancellationToken ct)
    {
        var key = $"health-missing-models::{cacheScope}";
        if (cache.TryGetValue(key, out IReadOnlyList<MissingModel>? cached) && cached is not null) return cached;

        var sets = await db.ChunkSets
            .Where(s => corpusIds.Contains(s.CorpusId))
            .Select(s => new { s.EmbeddingProvider, s.EmbeddingModel, Corpus = s.Corpus!.Name, s.Name })
            .ToListAsync(ct);

        var missing = new List<MissingModel>();
        var complete = true;

        foreach (var group in sets.GroupBy(s => s.EmbeddingProvider, StringComparer.OrdinalIgnoreCase))
        {
            // Only a provider that can be listed can be checked. A hosted catalogue is the
            // configured list rather than what the backend holds, so a model absent from it
            // may be perfectly valid — and a warning that fires on a working deployment
            // costs more than the one it catches.
            IReadOnlyList<AvailableModel> available;
            try
            {
                if (!catalog.IsManaged(group.Key)) continue;
                available = await catalog.ListAsync(group.Key, ct);
            }
            // A set can name a provider that is no longer configured. There is nothing to list, and the answer
            // holds until a restart, so it does not stop the result being cached.
            catch (UnknownEmbeddingProviderException) { continue; }
            // Unreachable is not missing. The embedding health above already says the
            // backend is down; claiming its models are gone as well is a second alarm for
            // one fault, and a wrong one.
            catch (EmbeddingUnavailableException)
            {
                complete = false;
                continue;
            }

            var have = available.Select(m => ModelNames.Listed(m.Name))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            missing.AddRange(group
                .GroupBy(s => ModelNames.Listed(s.EmbeddingModel), StringComparer.OrdinalIgnoreCase)
                .Where(m => !have.Contains(m.Key))
                .Select(m => new MissingModel(
                    group.Key, m.First().EmbeddingModel,
                    [.. m.Select(s => $"{s.Corpus}:{s.Name}").Order(StringComparer.Ordinal)])));
        }

        IReadOnlyList<MissingModel> result = missing;
        // Not cached after a failed listing: "nothing missing" would then be reported for a minute on no evidence.
        if (complete) cache.Set(key, result, TimeSpan.FromMinutes(1));
        return result;
    }

    /// <summary>
    /// Chunk sets whose model answers differently from when the set was recorded
    /// (<see cref="ModelCanary"/>), scoped to what the caller can reach as
    /// <see cref="MissingModelsAsync"/> is.
    ///
    /// A catalogue read of columns the canary check writes, so it makes no embedding call and is not
    /// cached: <c>/healthz</c> is polled every fifteen seconds per open tab and this is one query.
    /// </summary>
    internal static async Task<IReadOnlyList<ChangedModel>> ChangedModelsAsync(
        CatalogDbContext db, IReadOnlyList<string> corpusIds, CancellationToken ct)
    {
        var rows = await db.ChunkSets
            .Where(s => corpusIds.Contains(s.CorpusId) && s.CanarySimilarity < ModelCanary.SameModel)
            .Select(s => new
            {
                Corpus = s.Corpus!.Name,
                s.Name,
                s.EmbeddingProvider,
                s.EmbeddingModel,
                s.CanarySimilarity,
                s.CanaryCheckedUtc,
            })
            .ToListAsync(ct);

        return [.. rows
            .OrderBy(r => r.Corpus, StringComparer.Ordinal).ThenBy(r => r.Name, StringComparer.Ordinal)
            .Select(r => new ChangedModel(
                $"{r.Corpus}:{r.Name}", r.EmbeddingProvider, r.EmbeddingModel,
                r.CanarySimilarity!.Value, r.CanaryCheckedUtc ?? default))];
    }

    /// <summary>
    /// Chunk sets whose vectors were embedded with another document template than the model's profile gives now
    /// (<see cref="ModelFraming"/>), scoped as <see cref="ChangedModelsAsync"/> is.
    ///
    /// One catalogue read and one profile lookup per model, which <see cref="IModelProfiles"/> caches for thirty
    /// seconds and a profile save evicts, so it is cheap for a poll every fifteen seconds per open tab and a
    /// saved profile shows at once.
    /// </summary>
    internal static async Task<IReadOnlyList<ChangedFraming>> ChangedFramingsAsync(
        CatalogDbContext db, IModelProfiles profiles, IReadOnlyList<string> corpusIds, CancellationToken ct)
    {
        var rows = await db.ChunkSets.AsNoTracking()
            .Where(s => corpusIds.Contains(s.CorpusId) && s.FramingRecorded != null)
            .Select(s => new
            {
                Corpus = s.Corpus!.Name,
                s.Name,
                s.EmbeddingProvider,
                s.EmbeddingModel,
                s.FramingRecorded,
            })
            .ToListAsync(ct);

        var changed = new List<ChangedFraming>();
        var current = new Dictionary<(string Provider, string Model), ModelTemplates>();

        foreach (var r in rows
            .OrderBy(r => r.Corpus, StringComparer.Ordinal).ThenBy(r => r.Name, StringComparer.Ordinal))
        {
            var target = new EmbeddingTarget(r.EmbeddingProvider, r.EmbeddingModel);
            var key = (target.Provider, target.CanonicalModel);
            if (!current.TryGetValue(key, out var templates))
                current[key] = templates = await profiles.ForAsync(target, ct);

            if (ModelFraming.Differs(r.FramingRecorded, templates))
                changed.Add(new ChangedFraming(
                    $"{r.Corpus}:{r.Name}", r.EmbeddingProvider, r.EmbeddingModel,
                    r.FramingRecorded!, ModelFraming.Of(templates)));
        }

        return changed;
    }
}

/// <summary>Lets token revocation punch through the principal cache immediately.</summary>
public interface IPrincipalEvictor
{
    void EvictPrincipals();

    /// <summary>
    /// Moves on every <see cref="EvictPrincipals"/>, and is part of each principal's cache key.
    /// A verification that began before an eviction may have read the key's row before the
    /// change that caused it; filed under the generation it began in, what it caches is never
    /// read by a request that begins after.
    /// </summary>
    long Generation { get; }
}

public static class ModelNames
{
    /// <summary>
    /// Whether a pulled model can embed.
    ///
    /// A heuristic, and labelled as one: Ollama's /api/tags does not say what a model is
    /// FOR, and asking every model to embed a probe string would mean loading each one
    /// into memory in turn just to render a dropdown.
    ///
    /// The name check alone is NOT enough, and it is worth being exact about why. Of the
    /// thirteen embedding models in Ollama's embedding category, four carry no "embed" in their name:
    /// bge-m3, bge-large, all-minilm and paraphrase-multilingual. All four are BERT
    /// derivatives, so the family check is what admits them and is load-bearing rather
    /// than a redundant extra check. (`all-minilm` reports family `bert`;
    /// `nomic-embed-text` reports `nomic-bert`.)
    ///
    /// The family check also admits something that is not an embedder: the category lists
    /// `laya`, a decision model, and its family `modern-bert` contains "bert" (D-45).
    ///
    /// The cost of being wrong is usually a model missing from a list, not a broken index,
    /// because the real check still runs when one is chosen. That check is a dimension probe, so
    /// a model that answers `/api/embed` with vectors that cannot rank text would pass it.
    /// </summary>
    internal static bool LooksLikeAnEmbeddingModel(string name, string? family) =>
        name.Contains("embed", StringComparison.OrdinalIgnoreCase)
        || (family?.Contains("bert", StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>
    /// Ollama reports a tagged name such as "nomic-embed-text:latest", while a chunk set
    /// stores whatever was typed, usually "nomic-embed-text". They refer to the same
    /// model, and comparing them raw made a model in active use look unused: the listing
    /// said so, and the delete guard would have let it be removed out from under four
    /// corpora. Only ":latest" is stripped, and the letters are lower-cased; ":v1.5" is a
    /// genuinely different model.
    /// </summary>
    internal static string Normalise(string model) => EmbeddingTarget.Canonical(model);

    internal static bool SameModel(string a, string b) =>
        string.Equals(Normalise(a), Normalise(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The name Ollama lists a model under. It reads <c>registry.ollama.ai/library/x</c> and <c>library/x</c> as
    /// <c>x</c> and lists the short form, so a name from configuration or a chunk set is shortened the same way
    /// before it is compared with the list. Profiles and measurements stay keyed on <see cref="Normalise"/>.
    /// </summary>
    internal static string Listed(string model)
    {
        var name = Normalise(model);
        foreach (var prefix in (string[])["registry.ollama.ai/", "library/"])
            if (name.StartsWith(prefix, StringComparison.Ordinal)) name = name[prefix.Length..];
        return name;
    }

    internal static bool SameListedModel(string a, string b) =>
        string.Equals(Listed(a), Listed(b), StringComparison.Ordinal);
}

public static class JsonOptions
{
    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
}
