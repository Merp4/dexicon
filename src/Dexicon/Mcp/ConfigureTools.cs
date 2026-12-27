using System.ComponentModel;
using System.Globalization;
using System.Text;
using Dexicon.Api;
using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Core.Configuration;
using Dexicon.Core.Indexing;
using Dexicon.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Dexicon.Mcp;

/// <summary>
/// Setting up what is indexed, for a key holding <c>configure</c> or <c>configure-with-approval</c>: the
/// mounted folders, a new corpus, and a corpus's sources and filters. Every change is judged by
/// <see cref="CorpusConfiguration"/>, as the UI's are, and logged with the key that made it. With the
/// second scope a change is filed for the administrator (<see cref="ConfigRequestService"/>), and approving
/// it runs <see cref="CorpusChangeAsync"/> or <see cref="SourceChangeAsync"/>, the path a direct change takes.
///
/// Nothing here removes a corpus or a source, so one added by mistake stays until someone removes it in
/// the UI. A narrower filter, limit or history setting does drop what it leaves out from the index when the
/// refresh runs (<see cref="Narrowing"/>). That is why creating is asked for with <c>create</c> rather than inferred from a name that
/// matched nothing, and why a folder has to exist before it can be added. A key with neither
/// scope is not shown these tools (Program.cs), and each checks the scopes itself as well.
/// See docs/decisions.md D-36 and D-56.
/// </summary>
[McpServerToolType]
public sealed class ConfigureTools
{
    /// <summary>
    /// Why an agent cannot turn <c>.gitignore</c> off. It is what keeps a file such as Dexicon's own
    /// <c>.env</c> out of the index when the workspace root is the checkout that holds it: with it
    /// off, the admin password and the bootstrap token would be one search away from a key that
    /// holds <c>configure</c>. Turning it off is the UI's, where the password is already held.
    /// </summary>
    private const string GitignoreStaysOn =
        "gitignore cannot be turned off over MCP: .gitignore is what keeps files such as Dexicon's own .env "
        + "out of the index. Pass true, or ask whoever runs Dexicon to change it in the UI.";

    /// <summary>What a description may be: it is shown to every agent that lists corpora.</summary>
    private const int DescriptionMax = 500;

    /// <summary>The tools a key with neither configure scope is not shown.</summary>
    internal static readonly string[] Names = ["list_folders", "configure_corpus", "configure_source"];

    /// <summary>Shown to a key whose changes wait for approval, which has something to ask about.</summary>
    internal static readonly string[] ApprovalNames = ["configure_status"];

    /// <summary>What <c>reset</c> takes for a filter, and the name the API clears it by.</summary>
    private static readonly Dictionary<string, string> FilterNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["include"] = "includeGlobs",
        ["exclude"] = "excludeGlobs",
        ["gitignore"] = "useGitignore",
        ["maxFileKb"] = "maxFileBytes",
    };

    /// <summary>
    /// Held from the duplicate check to the insert when a source is added, so two calls adding
    /// the same folder at once cannot both find it free and leave a duplicate that nothing
    /// here can remove. Dexicon is one process owning its catalogue (D-01). It does not cover
    /// the UI, which adds a second source on a folder after warning, since two history sources
    /// following different branches of one repository are a real case.
    /// </summary>
    private static readonly SemaphoreSlim Adding = new(1, 1);

    /// <summary>What <c>reset</c> takes for a history setting, each returning to its default.</summary>
    private static readonly string[] HistoryNames =
        ["follow", "message", "stat", "diff", "maxDiffKb", "merges", "maxCommits", "keepIndexed", "since", "stashes"];

    [McpServerTool(Name = "list_folders")]
    [Description("List the folders that can be indexed. The list shows which are git repositories and which your corpora already index. Use these paths as the folder argument of configure_source.")]
    public static async Task<string> ListFoldersAsync(
        RequestContext rc,
        ScopeResolver scopes,
        CatalogDbContext db,
        IOptions<DexiconOptions> opts,
        [Description("Folder to list, relative to the workspace root, e.g. repos. Leave this out for the top level.")] string? path = null,
        CancellationToken ct = default)
    {
        NeedsApproval(rc);
        var root = opts.Value.Indexing.WorkspaceRoot;
        var full = ExistingFolder(root, path);

        var indexed = await IndexedFoldersAsync(scopes, db, rc.RequirePrincipal(), root, ct);
        var here = Folder(Path.GetRelativePath(Path.GetFullPath(root), full));

        var sb = new StringBuilder($"Folders in {(here.Length == 0 ? "the workspace root" : DexiconTools.OneLine(here))}");
        var hereNotes = new List<string>();
        if (IsRepository(full)) hereNotes.Add("git repository");
        if (indexed.TryGetValue(here, out var hereBy)) hereNotes.Add($"indexed by {hereBy}");
        if (hereNotes.Count > 0) sb.Append($" ({string.Join("; ", hereNotes)})");
        sb.Append(":\n");

        var folders = SystemEndpoints.FoldersIn(root, full);
        if (folders.Count == 0) sb.Append("  none\n");

        foreach (var f in folders)
        {
            var notes = new List<string>();
            if (f.ChildCount is { } n) notes.Add(n >= 500 ? "500+ entries" : $"{n:N0} {(n == 1 ? "entry" : "entries")}");
            if (IsRepository(Path.Combine(full, f.Name))) notes.Add("git repository");
            if (indexed.TryGetValue(Folder(f.RelativePath), out var by)) notes.Add($"indexed by {by}");
            sb.Append($"  {DexiconTools.OneLine(Folder(f.RelativePath))}/  {string.Join("; ", notes)}\n");
        }

        return sb.ToString();
    }

    [McpServerTool(Name = "configure_corpus")]
    [Description("Create a corpus, or change the description or default filters of an existing one. A new corpus is empty until you add a folder, either with the folder argument or with configure_source. If you make a filter or limit narrower, the files it excludes are removed from the index. This tool cannot remove a corpus; that is done in the Dexicon UI. If changes from your key need approval, give a reason. Nothing changes until the person who runs Dexicon approves the request. Check configure_status for the decision.")]
    public static async Task<string> ConfigureCorpusAsync(
        RequestContext rc,
        ScopeResolver scopes,
        CatalogDbContext db,
        CorpusConfiguration config,
        ILoggerFactory logs,
        [Description("Corpus name. Agents pass this name to search_index, so choose a short one for a new corpus. It cannot contain a colon.")] string corpus,
        [Description("Set this to true to create the corpus. Otherwise the corpus must already exist.")] bool create = false,
        [Description("What is in the corpus. list_corpora shows this to agents, and they use it to decide which corpus to search.")] string? description = null,
        [Description("Only index files that match these glob patterns, e.g. **/*.md, in every source that has no list of its own. A history source passes them to git as pathspecs, which match differently (see configure_source). This replaces the current list.")] IReadOnlyList<string>? include = null,
        [Description("Do not index files that match these glob patterns, e.g. **/generated/**, in any source that has no list of its own. For a history source, this filters the untracked files in stashes, but not commits or diffs. This replaces the current list.")] IReadOnlyList<string>? exclude = null,
        [Description("Set this to true to leave out files that .gitignore excludes. It can be turned off only in the Dexicon UI.")] bool? gitignore = null,
        [Description("The largest code or text file to index, in KB. PDFs and other documents have a separate limit.")] int? maxFileKb = null,
        [Description("Filters to set back to the server's default: include, exclude, gitignore, maxFileKb.")] IReadOnlyList<string>? reset = null,
        [Description("The first folder to index in a new corpus, relative to the workspace root, as list_folders shows it. Use this only with create.")] string? folder = null,
        [Description("Why you want this change, in one line of at most 300 characters. The person who approves the change reads it. Required if changes from your key need approval; otherwise leave it out.")] string? reason = null,
        ConfigRequestService? requests = null,
        CancellationToken ct = default)
    {
        var needsApproval = NeedsApproval(rc);
        var principal = rc.RequirePrincipal();
        var args = new ConfigArguments(description, include, exclude, gitignore, maxFileKb, reset, folder);

        if (needsApproval)
            return await FileAsync(requests!, logs, principal, create ? ConfigRequestKind.CreateCorpus : ConfigRequestKind.ChangeCorpus,
                corpus, args, reason, ct);

        NoReason(reason);
        var run = new ConfigRun(principal, scopes, db, config, logs, CheckOnly: false, r => Refused(r, logs, principal));
        return await CorpusChangeAsync(run, corpus, create, args, ct);
    }

    /// <summary>
    /// A corpus created or changed for an agent, or, with <see cref="ConfigRun.CheckOnly"/>, judged and left
    /// alone. Every rule an agent's change is held to is here or in <see cref="CorpusConfiguration"/>, so that
    /// a change approved later is judged by what is true then.
    /// </summary>
    internal static async Task<string> CorpusChangeAsync(
        ConfigRun run, string corpus, bool create, ConfigArguments args, CancellationToken ct)
    {
        var (principal, scopes, db, config, logs, checkOnly, refuse) = run;
        var (description, include, exclude, gitignore, maxFileKb, reset, folder, _, _) = args;

        if (gitignore == false) throw new McpException(GitignoreStaysOn);
        if (description is not null) CheckDescription(description);
        if (folder is not null && !create)
            throw new McpException("folder is taken when a corpus is created. To add one to a corpus that exists, use configure_source with create: true.");

        // Names through the log barrier: a key's name and a corpus's are typed text and can
        // hold a line break or a terminal escape (DexiconAuthMiddleware.OneLine).
        void Audit(string action, Corpus c, string set) =>
            logs.CreateLogger("Dexicon.Configure").LogInformation(
                "Key {Key} {Action} corpus {Corpus}; set: {Changed}",
                DexiconAuthMiddleware.OneLine(principal.Name), action, DexiconAuthMiddleware.OneLine(c.Name), set);
        var resets = Resets(reset, FilterNames.Keys);
        Clashes(resets, ("include", include), ("exclude", exclude), ("gitignore", gitignore), ("maxFileKb", maxFileKb));
        var maxBytes = Kilobytes("maxFileKb", maxFileKb);
        var filtersGiven = include is not null || exclude is not null || gitignore is not null || maxFileKb is not null
                           || resets.Count > 0;

        Corpus target;
        if (create)
        {
            if (resets.Count > 0) throw new McpException("reset applies to a corpus that exists. Leave it out when creating one.");

            // A restricted key, including one restricted to nothing, reaches only its corpora, so
            // the corpus it makes joins its mapping in the same save as the corpus: otherwise a
            // failure between the two leaves one it cannot reach, and cannot create again, since
            // the name is taken.
            //
            // Recorded the moment the corpus is saved, by the service's callback, and not after it
            // returns: the collection setup that follows can fail or be cancelled with the corpus
            // already there, and a creation with no entry under a key's name is the gap an audit
            // log exists to close.
            //
            // The filters are part of the creation, saved with the corpus. Applied by a second call
            // they had a window of their own: a failure there reported a generic error with the
            // corpus already saved, and a retry of create was refused as taken.
            var setAtCreation = new List<string>();
            if (description is not null) setAtCreation.Add("description");
            if (filtersGiven) setAtCreation.Add("the filters its sources inherit");

            // The first folder, held to what configure_source holds one to.
            string? first = null;
            if (folder is not null)
            {
                if (folder.Contains('\0')) throw new McpException("folder holds a null character, which no folder name does. list_folders shows what is mounted.");
                first = WorkspaceDiscovery.Canonical(config.Indexing.WorkspaceRoot, folder);
                if (first == ".." || first.StartsWith("../", StringComparison.Ordinal))
                    throw new McpException($"'{DexiconTools.Echo(folder)}' is outside the workspace. list_folders shows what is mounted.");
                ExistingFolder(config.Indexing.WorkspaceRoot, first);
                setAtCreation.Add("a folder");
            }

            Corpus? saved = null;
            try
            {
                var created = await config.CreateCorpusAsync(
                    // "." for the root: an empty path reads as no folder at all.
                    new CreateCorpusRequest(corpus, description, WorkspacePath: first is { Length: 0 } ? "." : first), ct,
                    grantToKeyId: principal.TokenId,
                    committed: c =>
                    {
                        saved = c;
                        run.Target = new ConfigTarget(c.Id, c.Name, null, first);
                        Audit("created", c, setAtCreation.Count == 0 ? "none" : string.Join(", ", setAtCreation));
                    },
                    defaults: filtersGiven ? new CorpusDefaults(gitignore, maxBytes, include, exclude) : null,
                    checkOnly: checkOnly);
                if (created.Refusal is { } refused) throw refuse(refused);
                if (checkOnly)
                {
                    run.Target = new ConfigTarget(null, corpus.Trim(), null, first);
                    return "";
                }
                target = created.Value!;
            }
            catch (Exception ex) when (saved is not null && ex is not McpException)
            {
                // The corpus and the key's access to it are saved; what failed is preparing its
                // index, which indexing does again. Said as that, because the generic error an
                // agent would otherwise get reads as "nothing happened", and a retry of create
                // is then refused as taken.
                //
                // The cause is logged and not repeated to the agent. It can be any exception from the
                // vector store or the catalogue, such as the Qdrant client's RpcException, whose message
                // carries the gRPC status and the socket error text. docs/10-security-secrets.md says a
                // message an agent reads is one written here.
                logs.CreateLogger("Dexicon.Configure").Log(
                    ex is OperationCanceledException ? LogLevel.Warning : LogLevel.Error, ex,
                    "Key {Key} created corpus {Corpus}, but preparing its index failed",
                    DexiconAuthMiddleware.OneLine(principal.Name), DexiconAuthMiddleware.OneLine(saved.Name));
                throw new McpException(
                    $"Corpus '{DexiconTools.Echo(saved.Name)}' was created, but preparing its index failed. "
                    + "Dexicon's log has the cause. "
                    + (first is null
                        ? "Add a folder to it with configure_source: indexing prepares the index again."
                        : "Its folder is recorded, so do not add it again: the next refresh prepares the index."));
            }

            return $"Created corpus '{DexiconTools.Echo(target.Name)}'{(filtersGiven ? ", with the filters given" : "")}. " +
                   (first is null
                       ? $"It holds nothing yet: add a folder with configure_source(corpus: {DexiconTools.Quoted(target.Name)}, " +
                         "folder: ..., create: true). list_folders shows what is mounted."
                       : $"Its folder is queued for indexing.{StatusHint(principal, target.Name)}");
        }

        target = await WritableAsync(scopes, principal, corpus, "Pass create: true to create it.", ct);
        run.Target = new ConfigTarget(target.Id, target.Name, null, null);
        if (description is null && !filtersGiven)
            return $"Nothing to change in corpus '{DexiconTools.Echo(target.Name)}': pass a description, a filter, or reset.";

        var changed = new List<string>();
        if (description is not null && description != target.Description) changed.Add("description");

        var queued = false;
        if (filtersGiven || changed.Count > 0)
        {
            var defaults = filtersGiven ? Merged(target.DefaultsOf(), args, resets) : null;

            // Recorded when the change is saved, by the service's callback: the refresh is queued
            // after the save and can still fail, and a change with no entry under the key's name
            // is the gap the audit line exists to close.
            var update = await config.UpdateCorpusAsync(target, new UpdateCorpusRequest(description, defaults), ct,
                committed: c => Audit("changed", target, string.Join(", ", new[]
                {
                    c.Description ? "description" : null,
                    c.Filters ? "the filters its sources inherit" : null,
                }.OfType<string>())), checkOnly: checkOnly);
            if (update.Refusal is { } refused) throw refuse(refused);
            if (checkOnly) return "";

            // The service queues a refresh for moved filters only when there are sources to read.
            if (update.Value)
            {
                changed.Add("the filters its sources inherit");

                // Not the caller's token: the change is saved and its refresh queued whatever the
                // caller does, and a cancel here would throw before the audit line below.
                queued = await db.Sources.AnyAsync(s => s.CorpusId == target.Id, CancellationToken.None);
            }
        }

        // A change was recorded when it was saved. What no callback reports is a request that changed
        // nothing.
        if (changed.Count == 0)
        {
            if (!checkOnly) Audit("left unchanged", target, "none");
            return $"Nothing changed in corpus '{DexiconTools.Echo(target.Name)}': the values sent are the ones it has.";
        }

        return $"Changed {string.Join(" and ", changed)} of corpus '{DexiconTools.Echo(target.Name)}'." +
               (queued
                   ? $" A refresh is queued.{StatusHint(principal, target.Name)} {Narrowing}"
                   : "");
    }

    [McpServerTool(Name = "configure_source")]
    [Description("Add a folder to a corpus, or change how one of its folders is indexed. A files source reads the files under the folder; a history source reads a git repository's commits. If a change affects what is indexed, a refresh starts, and files or commits that the new settings exclude are removed from the index. This tool cannot remove a source; that is done in the Dexicon UI. If changes from your key need approval, give a reason. Nothing changes until the person who runs Dexicon approves the request. Check configure_status for the decision.")]
    public static async Task<string> ConfigureSourceAsync(
        RequestContext rc,
        ScopeResolver scopes,
        CatalogDbContext db,
        CorpusConfiguration config,
        IOptions<DexiconOptions> opts,
        ILoggerFactory logs,
        [Description("Corpus name, as given by list_corpora.")] string corpus,
        [Description("Folder relative to the workspace root, as list_folders and index_status show it.")] string folder,
        [Description("files indexes the files in the folder. history indexes its git commits. To index both for one repository, add it twice, once as each kind.")] string kind = "files",
        [Description("Set this to true to add the folder as a new source. Otherwise the source must already exist.")] bool create = false,
        [Description("Only index files that match these glob patterns, e.g. **/*.cs. For a history source, only index commits that changed these paths. Git reads them as pathspecs: a plain name such as docs starts at the repository root, * also matches /, and **/*.md needs :(glob) in front of it to match a file at the root. This replaces the current list.")] IReadOnlyList<string>? include = null,
        [Description("Do not index files that match these glob patterns. Only for a files source.")] IReadOnlyList<string>? exclude = null,
        [Description("Set this to true to leave out files that .gitignore excludes. It can be turned off only in the Dexicon UI. Only for a files source.")] bool? gitignore = null,
        [Description("The largest code or text file to index, in KB. Only for a files source.")] int? maxFileKb = null,
        [Description("Which commits to index, what to include from each one, and whether to index stashes. Settings that you leave out do not change. Only for a history source.")] HistorySettings? history = null,
        [Description("Settings to set back to their default, by the names used here: include, exclude, gitignore, maxFileKb, or a history setting such as since or maxCommits.")] IReadOnlyList<string>? reset = null,
        [Description("Why you want this change, in one line of at most 300 characters. The person who approves the change reads it. Required if changes from your key need approval; otherwise leave it out.")] string? reason = null,
        ConfigRequestService? requests = null,
        CancellationToken ct = default)
    {
        var needsApproval = NeedsApproval(rc);
        var principal = rc.RequirePrincipal();
        var args = new ConfigArguments(
            Include: include, Exclude: exclude, Gitignore: gitignore, MaxFileKb: maxFileKb, Reset: reset,
            Folder: folder, SourceKind: kind, History: history);

        if (needsApproval)
            return await FileAsync(requests!, logs, principal, create ? ConfigRequestKind.AddSource : ConfigRequestKind.ChangeSource,
                corpus, args, reason, ct);

        NoReason(reason);
        var run = new ConfigRun(principal, scopes, db, config, logs, CheckOnly: false, r => Refused(r, logs, principal));
        return await SourceChangeAsync(run, corpus, create, args, ct);
    }

    /// <summary>A source added or changed for an agent, or judged and left alone, as <see cref="CorpusChangeAsync"/>.</summary>
    internal static async Task<string> SourceChangeAsync(
        ConfigRun run, string corpus, bool create, ConfigArguments args, CancellationToken ct)
    {
        var (principal, scopes, db, config, logs, checkOnly, refuse) = run;
        var (_, include, exclude, gitignore, maxFileKb, reset, folder, kind, history) = args;

        // Checked before anything else reads them. JSON can send null for either whatever the
        // signature says, and a null folder canonicalises to the workspace root: a source over
        // everything mounted, which nothing here can remove.
        if (folder is null) throw new McpException("folder is required: a folder relative to the workspace root, or \"\" for the root itself.");
        // Path.GetFullPath throws an ArgumentException on it, and the SDK shows an agent only "An error occurred".
        if (folder.Contains('\0')) throw new McpException("folder holds a null character, which no folder name does. list_folders shows what is mounted.");
        if (gitignore == false) throw new McpException(GitignoreStaysOn);

        var isHistory = kind?.Trim().ToLowerInvariant() switch
        {
            "files" => false,
            "history" => true,
            _ => throw new McpException($"kind is files or history, not '{DexiconTools.Echo(kind)}'."),
        };

        var fileOnly = new[] { exclude is null ? null : "exclude", gitignore is null ? null : "gitignore", maxFileKb is null ? null : "maxFileKb" }
            .OfType<string>().ToList();
        if (isHistory && fileOnly.Count > 0)
            throw new McpException(
                $"A history source does not take {string.Join(", ", fileOnly)}. "
                + "Use include to choose commits by the paths they changed, and the history settings.");
        if (!isHistory && history is not null)
            throw new McpException("history settings apply to a history source. Pass kind: \"history\" for one.");

        IEnumerable<string> resettable = isHistory ? HistoryNames.Prepend("include") : FilterNames.Keys;
        var resets = Resets(reset, resettable);
        Clashes(resets, ("include", include), ("exclude", exclude), ("gitignore", gitignore), ("maxFileKb", maxFileKb));
        if (history is not null)
            Clashes(resets, ("follow", history.Follow), ("message", history.Message), ("stat", history.Stat),
                ("diff", history.Diff), ("maxDiffKb", history.MaxDiffKb), ("merges", history.Merges),
                ("maxCommits", history.MaxCommits), ("keepIndexed", history.KeepIndexed), ("since", history.Since),
                ("stashes", history.Stashes));
        var maxBytes = Kilobytes("maxFileKb", maxFileKb);

        var target = await WritableAsync(scopes, principal, corpus, "", ct);

        // Said here, because a change to a folder would otherwise be answered with "no such source".
        if (await db.IsCuratedAsync(target.Id, ct))
            throw new McpException(CuratedCorpus.SourceRefusal(DexiconTools.OneLine(target.Name)));

        // A source that follows the corpus follows its .gitignore setting, which the UI can have
        // turned off. Turning it off is refused above, and inheriting it off is the same thing
        // by another route: the new source would index what .gitignore keeps out. Pinning it on
        // for this one source is allowed.
        if (!isHistory && (target.DefaultUseGitignore ?? SourceFilters.ConfiguredUseGitignore) == false
            && ((create && gitignore is null) || resets.Contains("gitignore")))
            throw new McpException(
                "This corpus's default turns .gitignore off, so a source that follows it would index what "
                + ".gitignore keeps out, such as Dexicon's own .env. Pass gitignore: true to keep it on for this "
                + "source, or ask whoever runs Dexicon to change the corpus default in the UI.");
        var workspace = config.Indexing.WorkspaceRoot;
        var root = WorkspaceDiscovery.Canonical(workspace, folder);
        // A segment of "..", not any name starting with two dots: "..data" is a folder.
        if (root == ".." || root.StartsWith("../", StringComparison.Ordinal))
            throw new McpException($"'{DexiconTools.Echo(folder)}' is outside the workspace. list_folders shows what is mounted.");
        var wanted = isHistory ? SourceKind.GitHistory : SourceKind.Workspace;
        var what = $"{(isHistory ? "commit history of" : "files under")} {(root.Length == 0 ? "the workspace root" : DexiconTools.Echo(root))}";

        // Recorded when the change is saved, by the service's callback, and not after it returns:
        // queuing the refresh can still fail with the source in place, and a creation with no entry
        // under a key's name is the gap an audit log exists to close. The job is logged separately.
        void AuditSource(string what1) =>
            logs.CreateLogger("Dexicon.Configure").LogInformation(
                "Key {Key} {Action} the source for the {Source} in corpus {Corpus}",
                DexiconAuthMiddleware.OneLine(principal.Name), what1, DexiconAuthMiddleware.OneLine(what),
                DexiconAuthMiddleware.OneLine(target.Name));

        // Both sides canonical, so docs/. and x/../docs find the source on docs, and compared
        // as the filesystem compares them, so Docs does too where case is not significant.
        bool Same(Source s) => s.Kind == wanted
            && WorkspaceDiscovery.PathComparer.Equals(WorkspaceDiscovery.Canonical(workspace, s.RootPath), root);

        string action;
        string? jobId;
        string sourceId;
        if (create)
        {
            if (resets.Count > 0)
                throw new McpException("reset applies to a source that exists. Leave it out when adding one.");

            // A source added by mistake cannot be removed from here, so a typed path has to
            // name a folder that is there. The API allows an absent one, for a mount that is away.
            ExistingFolder(workspace, root);

            await Adding.WaitAsync(ct);
            try
            {
                if ((await db.Sources.AsNoTracking().Where(s => s.CorpusId == target.Id).ToListAsync(ct)).Exists(Same))
                    throw new McpException($"Corpus '{DexiconTools.Echo(target.Name)}' already has a source for the {what}. Leave out create to change it.");

                var added = await config.AddSourceAsync(target, new AddSourceRequest(
                    root, gitignore, maxBytes, include, exclude,
                    GitHistory: isHistory,
                    Git: isHistory && history is not null ? Merge(new GitHistoryOptions(), history, []) : null), ct,
                    committed: _ => AuditSource("added"), checkOnly: checkOnly);
                if (added.Refusal is { } refused) throw refuse(refused);
                if (checkOnly)
                {
                    run.Target = new ConfigTarget(target.Id, target.Name, null, root);
                    return "";
                }

                action = "added";
                jobId = added.Value!.IndexJob.Id;
                sourceId = added.Value.Source.Id;
            }
            finally
            {
                Adding.Release();
            }
        }
        else
        {
            var sources = await db.Sources.AsNoTracking().Where(s => s.CorpusId == target.Id).ToListAsync(ct);
            var matches = sources.FindAll(Same);
            if (matches.Count == 0)
                throw DexiconTools.Refusal(
                    $"Corpus '{DexiconTools.Echo(target.Name)}' has no source for the {what}. Its sources: "
                    + (sources.Count == 0 ? "none" : ScopeResolver.Listed([.. sources.Select(Describe)]))
                    + ". Pass create: true to add it.");

            // The UI allows more than one, such as two history sources following different
            // branches, and a folder and kind cannot say which is meant. Changing either one
            // would be a guess, so the change is left to the UI, which shows them apart.
            if (matches.Count > 1)
                throw new McpException(
                    $"Corpus '{DexiconTools.Echo(target.Name)}' has {matches.Count} sources for the {what}, and a folder "
                    + "cannot say which to change. Change them in the Dexicon UI, which lists each one.");
            var existing = matches[0];

            var historyResets = resets.Where(r => HistoryNames.Contains(r, StringComparer.OrdinalIgnoreCase)).ToList();
            var git = isHistory && (history is not null || historyResets.Count > 0)
                ? Merge(GitHistoryOptions.FromJson(existing.GitOptions), history, historyResets)
                : null;

            var updated = await config.UpdateSourceAsync(target, existing.Id, new UpdateSourceRequest(
                gitignore, maxBytes, include, exclude,
                Clear: resets.Where(FilterNames.ContainsKey).Select(r => FilterNames[r]).ToList(),
                Git: git), ct, committed: _ => AuditSource("changed"), checkOnly: checkOnly);
            if (updated.Refusal is { } refused) throw refuse(refused);
            if (checkOnly)
            {
                run.Target = new ConfigTarget(target.Id, target.Name, existing.Id, root);
                return "";
            }

            action = updated.Value!.IndexJob is null ? "left unchanged" : "changed";
            jobId = updated.Value.IndexJob?.Id;
            sourceId = existing.Id;
        }

        // The change itself was recorded when it was saved. What is left is the job, or that
        // nothing was saved, which no callback reports.
        if (jobId is null)
            AuditSource("left unchanged");
        else
            logs.CreateLogger("Dexicon.Configure").LogInformation(
                "Key {Key} queued job {Job} for the source for the {Source} in corpus {Corpus}",
                DexiconAuthMiddleware.OneLine(principal.Name), jobId, DexiconAuthMiddleware.OneLine(what),
                DexiconAuthMiddleware.OneLine(target.Name));

        // As index_status shows it, so the effective values, and which come from the corpus,
        // are confirmed in the words the agent will read them in later.
        //
        // Not the caller's token: the source is saved and its job queued by now, and a cancel here
        // would report an irreversible add as failed and refuse its retry as a duplicate.
        var summary = await CorpusEndpoints.Summarise(db, target, config.Indexing, CancellationToken.None);
        var shown = summary.Sources.Where(s => s.Id == sourceId).ToList();
        var line = shown.Count == 0 ? "" : DexiconTools.RenderSources(shown, summary.Defaults).Split('\n')[1].Trim();

        return action switch
        {
            "left unchanged" => $"Nothing changed: the source for the {what} in '{DexiconTools.Echo(target.Name)}' already has those settings, "
                                + $"so no refresh was queued.\n  {line}\n",
            _ => $"{(action == "added" ? $"Added a source for the {what} to" : $"Changed the source for the {what} in")} corpus '{DexiconTools.Echo(target.Name)}', "
                 + $"and queued a refresh as job {jobId}. As of now:\n  {line}\n"
                 + (StatusHint(principal, target.Name) is { Length: > 0 } hint ? hint.TrimStart() + "\n" : "")
                 + (action == "added" ? "" : Narrowing + "\n"),
        };
    }

    [McpServerTool(Name = "configure_status")]
    [Description("List the changes you have requested with configure_corpus and configure_source, and the decision on each: waiting, approved (the change was made), rejected, or could not be done. Requests that are still waiting come first.")]
    public static async Task<string> ConfigureStatusAsync(RequestContext rc, CatalogDbContext db, CancellationToken ct = default)
    {
        DexiconTools.Require(rc, Scopes.ConfigureWithApproval);
        var own = await ConfigRequestService.RenderOwnAsync(db, rc.RequirePrincipal(), corpus: null, ct);
        return own.Length > 0 ? own : "This key has asked for no configuration changes.\n";
    }

    /// <summary>
    /// Whether this key's changes wait for approval. <c>configure</c> applies them at once and wins where a
    /// principal holds both, as the administrator's does. Neither scope is refused.
    /// </summary>
    private static bool NeedsApproval(RequestContext rc)
    {
        if (rc.Principal?.Has(Scopes.Configure) == true) return false;
        if (rc.Principal?.Has(Scopes.ConfigureWithApproval) == true) return true;
        DexiconTools.Require(rc, Scopes.Configure);
        return false;
    }

    /// <summary>A reason sent with a change that is applied at once would be read by no one.</summary>
    private static void NoReason(string? reason)
    {
        if (reason is not null)
            throw new McpException("reason is read by the person approving a change, and this key's changes apply at once. Leave it out.");
    }

    private static async Task<string> FileAsync(
        ConfigRequestService requests, ILoggerFactory logs, Principal principal, ConfigRequestKind kind, string corpus,
        ConfigArguments args, string? reason, CancellationToken ct)
    {
        var filed = await requests.FileAsync(principal, kind, corpus, args, reason, r => Refused(r, logs, principal), ct);
        if (filed.Refusal is { } refused) throw Refused(refused, logs, principal);

        var asked = filed.Value!;
        if (asked.Request is not { } request)
            return $"Nothing to change in corpus '{DexiconTools.Echo(corpus)}': the values sent are the ones it has, so nothing was filed.";

        return asked.AlreadyPending
            ? $"Already waiting: request {request.Id}, the same change. Nothing new was recorded. configure_status shows how it is decided."
            : $"Recorded request {request.Id}. Nothing has been changed: it is waiting for whoever runs Dexicon to approve it. "
              + "configure_status shows how it is decided.";
    }

    /// <summary>The corpus defaults with what was sent applied over them, and what was reset returned to the server's.</summary>
    internal static CorpusDefaults Merged(CorpusDefaults current, ConfigArguments sent, IReadOnlyCollection<string> resets)
    {
        bool R(string name) => resets.Contains(name, StringComparer.OrdinalIgnoreCase);
        return new CorpusDefaults(
            R("gitignore") ? null : sent.Gitignore ?? current.UseGitignore,
            R("maxFileKb") ? null : sent.MaxFileKb * 1024 ?? current.MaxFileBytes,
            R("include") ? null : sent.Include ?? current.IncludeGlobs,
            R("exclude") ? null : sent.Exclude ?? current.ExcludeGlobs);
    }

    /// <summary>
    /// A refusal from <see cref="CorpusConfiguration"/> as an error for the agent. Where the refusal carries
    /// text the repository did not write (a provider's message, a path the resolver names) the agent is given
    /// its <see cref="ConfigRefusal.AgentDetail"/>, and the full detail goes to the log under the key's name.
    /// </summary>
    private static McpException Refused(ConfigRefusal refused, ILoggerFactory logs, Principal principal)
    {
        if (refused.AgentDetail is null) return DexiconTools.Refusal(refused.Detail);

        logs.CreateLogger("Dexicon.Configure").LogWarning(
            "Key {Key} was refused: {Title}: {Detail}",
            DexiconAuthMiddleware.OneLine(principal.Name), DexiconAuthMiddleware.OneLine(refused.Title),
            DexiconAuthMiddleware.OneLine(refused.Detail));
        return DexiconTools.Refusal(refused.AgentDetail);
    }

    /// <summary>
    /// The resolved folder, which must exist. Outside the workspace, or reached through a
    /// link, is refused by the resolver with its own reason.
    /// </summary>
    private static string ExistingFolder(string workspaceRoot, string? path)
    {
        // The resolver's own message names where a link leads, which is host text: an absolute
        // path on the machine, or a container path outside the workspace. Not for an agent.
        string full;
        try { full = WorkspaceDiscovery.Resolve(workspaceRoot, path); }
        catch (UnauthorizedAccessException)
        {
            throw new McpException(
                $"'{DexiconTools.Echo(path)}' is outside the workspace, or passes through a link, and links are not followed. "
                + "list_folders shows what is mounted.");
        }

        return Directory.Exists(full)
            ? full
            : throw new McpException($"There is no folder '{DexiconTools.Echo(path)}' under the workspace. list_folders shows what is mounted.");
    }

    internal static async Task<Corpus> WritableAsync(
        ScopeResolver scopes, Principal principal, string corpus, string hint, CancellationToken ct)
    {
        try { return await scopes.ResolveWritableAsync(principal, corpus, ct); }
        catch (ScopeResolutionException ex)
        {
            // The message names the key and every corpus it reaches, typed text that an older
            // catalogue's can hold a line break in.
            throw DexiconTools.Refusal($"{ex.Message} {hint}".TrimEnd());
        }
    }

    /// <summary>
    /// Every folder a corpus this key can reach reads from, with who reads it. Corpora the
    /// key cannot reach are left out, so their names are not disclosed.
    /// </summary>
    private static async Task<Dictionary<string, string>> IndexedFoldersAsync(
        ScopeResolver scopes, CatalogDbContext db, Principal principal, string workspaceRoot, CancellationToken ct)
    {
        var names = (await scopes.VisibleAsync(principal, ct)).ToDictionary(c => c.Id, c => c.Name, StringComparer.Ordinal);
        var ids = names.Keys.ToList();

        var sources = await db.Sources.AsNoTracking()
            .Where(s => ids.Contains(s.CorpusId) && s.Kind != SourceKind.Upload && s.Kind != SourceKind.Selection)
            .Select(s => new { s.CorpusId, s.RootPath, s.Kind })
            .ToListAsync(ct);

        return sources
            .GroupBy(s => WorkspaceDiscovery.Canonical(workspaceRoot, s.RootPath), WorkspaceDiscovery.PathComparer)
            .ToDictionary(
                g => g.Key,
                g => string.Join(", ", g
                    .Select(s => $"{DexiconTools.OneLine(names[s.CorpusId])} ({(s.Kind == SourceKind.GitHistory ? "history" : "files")})")
                    .Order(StringComparer.Ordinal)),
                WorkspaceDiscovery.PathComparer);
    }

    /// <summary>What a narrower filter or limit does, said where one has just been changed.</summary>
    private const string Narrowing =
        "The refresh removes indexed files or commits that the new settings exclude. "
        + "If you widen the settings again, they are indexed again.";

    /// <summary>
    /// Where to see a refresh, for a key that can: index_status needs search, and a key holding
    /// configure alone is not shown it, so sending it there would be a dead end.
    /// </summary>
    private static string StatusHint(Principal principal, string corpus) =>
        principal.Has(Scopes.Search)
            ? $" index_status(corpus: {DexiconTools.Quoted(corpus)}) reports it, and what it read once it has run."
            : "";

    /// <summary>
    /// A description is listed to every agent that asks which corpus to search, so one agent
    /// writes what another reads. One line of a few hundred characters keeps it a description
    /// and not a block of instructions or a forged listing.
    /// </summary>
    private static void CheckDescription(string description)
    {
        if (description.Length > DescriptionMax)
            throw new McpException($"description is at most {DescriptionMax} characters; this one is {description.Length}.");
        if (description.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
            throw new McpException("description is one line: it has a line break or another control character.");
    }

    /// <summary>A path as the catalogue and the listing both compare it: forward slashes, no outer ones.</summary>
    private static string Folder(string? path)
    {
        var p = WorkspaceDiscovery.Forward(path ?? "").Trim('/');
        return p == "." ? "" : p;
    }

    /// <summary>
    /// A repository's root, which holds <c>.git</c>: a directory, or a file in a linked
    /// worktree. One stat of the entry and not a listing of the folder, which costs its
    /// entries on Unix, for each of up to hundreds of folders. A <c>.git</c> that is a link
    /// does not count: <c>LinkTarget</c> reads the entry itself and follows nothing.
    /// </summary>
    private static bool IsRepository(string folder)
    {
        try
        {
            var git = Path.Combine(folder, ".git");
            FileSystemInfo entry = Directory.Exists(git) ? new DirectoryInfo(git) : new FileInfo(git);
            return entry.Exists && entry.LinkTarget is null;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>A source in the words the tools' replies use for it, the root named as such.</summary>
    private static string Describe(Source s)
    {
        var where = Folder(s.RootPath) is { Length: > 0 } f ? DexiconTools.Echo(f) : "the workspace root";
        return s.Kind switch
        {
            SourceKind.GitHistory => $"commit history of {where}",
            SourceKind.Upload => "uploaded documents",
            _ => $"files under {where}",
        };
    }

    /// <summary>The names in <paramref name="reset"/>, each one checked against what it may name.</summary>
    private static HashSet<string> Resets(IReadOnlyList<string>? reset, IEnumerable<string> allowed)
    {
        var valid = allowed.ToList();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // JSON can send null for an entry whatever the signature says.
        foreach (var name in reset ?? [])
        {
            var known = name is null
                ? throw new McpException($"reset takes {string.Join(", ", valid)}; a null entry is not one of them.")
                : valid.Find(v => string.Equals(v, name.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? throw new McpException($"reset takes {string.Join(", ", valid)}; '{DexiconTools.Echo(name)}' is not one of them here.");
            names.Add(known);
        }
        return names;
    }

    /// <summary>A setting both given a value and named in reset is a contradiction, refused rather than resolved.</summary>
    private static void Clashes(HashSet<string> resets, params (string Name, object? Value)[] given)
    {
        var both = given.Where(g => g.Value is not null && resets.Contains(g.Name)).Select(g => g.Name).ToList();
        if (both.Count > 0)
            throw new McpException($"{string.Join(", ", both)} is both set and reset. Send one or the other.");
    }

    /// <summary>A size in KB as the bytes the API stores, refused when it is not positive or does not fit.</summary>
    private static int? Kilobytes(string name, int? kb) => kb switch
    {
        null => null,
        <= 0 => throw new McpException($"{name} must be greater than zero. To follow the default instead, reset it."),
        > int.MaxValue / 1024 => throw new McpException($"{name} can be at most {int.MaxValue / 1024:N0}."),
        _ => kb * 1024,
    };

    /// <summary>
    /// A history source's settings with those sent applied over <paramref name="current"/>,
    /// and those reset returned to their defaults. The API replaces the settings whole, so
    /// the merge is made here.
    /// </summary>
    internal static GitHistoryOptions Merge(GitHistoryOptions current, HistorySettings? sent, IReadOnlyCollection<string> resets)
    {
        var d = new GitHistoryOptions();
        bool R(string name) => resets.Contains(name, StringComparer.OrdinalIgnoreCase);

        DateOnly? since = current.Since;
        if (sent?.Since is { } text)
        {
            since = DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                ? parsed
                : throw new McpException($"since is a date written yyyy-MM-dd, not '{DexiconTools.Echo(text)}'.");
        }

        return current with
        {
            Ref = R("follow") ? d.Ref : sent?.Follow?.Trim() ?? current.Ref,
            IncludeMessage = R("message") ? d.IncludeMessage : sent?.Message ?? current.IncludeMessage,
            IncludeStat = R("stat") ? d.IncludeStat : sent?.Stat ?? current.IncludeStat,
            IncludeDiff = R("diff") ? d.IncludeDiff : sent?.Diff ?? current.IncludeDiff,
            MaxDiffBytes = R("maxDiffKb") ? d.MaxDiffBytes : Kilobytes("maxDiffKb", sent?.MaxDiffKb) ?? current.MaxDiffBytes,
            IncludeMerges = R("merges") ? d.IncludeMerges : sent?.Merges ?? current.IncludeMerges,
            MaxCommits = R("maxCommits") ? d.MaxCommits : sent?.MaxCommits ?? current.MaxCommits,
            KeepIndexed = R("keepIndexed") ? d.KeepIndexed : sent?.KeepIndexed ?? current.KeepIndexed,
            Since = R("since") ? d.Since : since,
            IncludeStashes = R("stashes") ? d.IncludeStashes : sent?.Stashes ?? current.IncludeStashes,
        };
    }
}

/// <summary>
/// What configure_corpus or configure_source was called with, apart from the corpus and whether it is to be
/// created. Stored with a request that waits for approval, as <see cref="ConfigRequestService"/> narrows it.
/// </summary>
public sealed record ConfigArguments(
    string? Description = null, IReadOnlyList<string>? Include = null, IReadOnlyList<string>? Exclude = null,
    bool? Gitignore = null, int? MaxFileKb = null, IReadOnlyList<string>? Reset = null, string? Folder = null,
    string? SourceKind = null, HistorySettings? History = null);

/// <summary>Who a change is for and what it runs against.</summary>
/// <param name="CheckOnly">Judge it and stop before anything changes.</param>
/// <param name="Refuse">The exception for a refusal from <see cref="CorpusConfiguration"/>, which the caller words.</param>
internal sealed record ConfigRun(
    Principal Principal, ScopeResolver Scopes, CatalogDbContext Db, CorpusConfiguration Config,
    ILoggerFactory Logs, bool CheckOnly, Func<ConfigRefusal, Exception> Refuse)
{
    /// <summary>
    /// What the run resolved the request to. Filing reads it after a check that passes, and approval reads the id
    /// of a corpus the change created.
    /// </summary>
    public ConfigTarget? Target { get; set; }
}

/// <summary>The corpus and source a change is for, and the folder in its canonical spelling.</summary>
internal sealed record ConfigTarget(string? CorpusId, string CorpusName, string? SourceId, string? Folder);

/// <summary>A history source's settings as configure_source takes them. One left out keeps its value.</summary>
public sealed record HistorySettings(
    [property: Description("The branch, tag or other git ref to index. Use HEAD for the branch that is checked out, or origin/main for the remote branch as of the last git fetch on the host.")]
    string? Follow = null,
    [property: Description("Index each commit's message.")]
    bool? Message = null,
    [property: Description("Index the list of files that each commit changed, with line counts.")]
    bool? Stat = null,
    [property: Description("Index the changed lines of each commit. In one repository, this was about 13 times the size of the message and stat.")]
    bool? Diff = null,
    [property: Description("The largest diff to index for one commit, in KB. If a diff is larger, it is left out and the document of the commit says so.")]
    int? MaxDiffKb = null,
    [property: Description("Index merge commits.")]
    bool? Merges = null,
    [property: Description("Only index this many of the newest commits.")]
    int? MaxCommits = null,
    [property: Description("Use with maxCommits. If true, commits that are already indexed stay in the index when newer ones arrive. If false, only the newest maxCommits stay.")]
    bool? KeepIndexed = null,
    [property: Description("Only index commits and stashes from this date or later, written yyyy-MM-dd.")]
    string? Since = null,
    [property: Description("Also index the stashes of the repository, under stashes/. Each stash becomes one document. Untracked files in a stash (git stash -u) are indexed too, once for each different version. Untracked files are left out if git ignores them now, if the exclude list or the built-in exclusions match them, or if they are empty, binary or too large. The folder must be the root of the repository.")]
    bool? Stashes = null);
