using Dexicon.Core.Catalog;
using Dexicon.Core.Configuration;
using Dexicon.Core.Indexing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Dexicon.Api;

/// <summary>
/// Says which files a source would index, before it is added or changed. It checks the request as an add does,
/// walks the folder with the same walk as an indexing run, and saves nothing.
/// </summary>
public sealed class SourcePreviewer(
    CatalogDbContext db, CorpusConfiguration config, IOptions<DexiconOptions> opts)
{
    /// <summary>The most paths a reply lists. The counts are of every file.</summary>
    internal const int MaxFiles = 200;

    /// <summary>The most skipped files, and the most added or removed paths, a reply lists.</summary>
    internal const int MaxListed = 100;

    /// <summary>The most file types or folders a reply counts separately.</summary>
    internal const int MaxGroups = 12;

    /// <summary>How long a folder may take to read before the preview gives up.</summary>
    internal static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(30);

    public async Task<ConfigOutcome<SourcePreview>> PreviewAsync(
        Corpus corpus, PreviewSourceRequest request, CancellationToken ct, TimeSpan? timeLimit = null)
    {
        if (request.Source is not { } body)
            return Refuse("Source is required", "Send source, with the same fields as adding a source.");

        if (body.GitHistory)
            return Refuse("Not a file source", "A preview lists files. A commit history source has none to list.");

        var checkedOnly = await config.AddSourceAsync(corpus, body, ct, checkOnly: true);
        if (checkedOnly.Refusal is { } refused) return refused;

        var root = opts.Value.Indexing.WorkspaceRoot;
        if (WorkspaceDiscovery.ResolveExisting(root, body.WorkspacePath) is not { } folder)
            return Refuse("Folder not found",
                "There is no readable folder at that path under the workspace. Check that it is mounted.");

        var sources = await db.Sources.Where(s => s.CorpusId == corpus.Id).ToListAsync(ct);
        Source? replaced = null;
        if (request.ReplacesSourceId is { } id)
        {
            replaced = sources.FirstOrDefault(s => s.Id == id && s.Kind == SourceKind.Workspace);
            if (replaced is null)
                return new ConfigRefusal("No such source", "This corpus has no file source with that id.", 404);
        }

        // An edit keeps the source's id, which decides between two sources on one folder.
        var proposed = config.NewSource(corpus, body, replaced?.Id ?? Ulid.NewUlid().ToString());

        WorkspaceDiscovery.Result walk;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            limit.CancelAfter(timeLimit ?? TimeLimit);
            try
            {
                var siblings = sources.Where(s => s.Id != replaced?.Id).ToList();
                walk = await Task.Run(
                    () => WorkspaceDiscovery.Walk(corpus, proposed, siblings, folder, opts.Value.Indexing, limit.Token),
                    limit.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new ConfigRefusal("Preview did not finish",
                    $"Reading the folder took more than {(timeLimit ?? TimeLimit).TotalSeconds:0} seconds. "
                    + "Choose a folder further down, or add the source and follow the job.", 422);
            }
            catch (IgnorePatternException ex)
            {
                return Refuse("Ignore file cannot be used", ex.Message);
            }
        }

        var changes = replaced is null ? null : await ChangesAsync(replaced.Id, walk, ct);
        return new ConfigOutcome<SourcePreview>(Summarise(walk, changes), null);
    }

    private static ConfigRefusal Refuse(string title, string detail) => new(title, detail, 400);

    /// <summary>
    /// Compared with the catalogue, not with a second walk: the question is what saving would do to what can be
    /// searched now.
    /// </summary>
    private async Task<PreviewChanges> ChangesAsync(string sourceId, WorkspaceDiscovery.Result walk, CancellationToken ct)
    {
        // A file the walk or a pass skipped has a row too, and is not in the index.
        var indexed = await db.Files
            .Where(f => f.SourceId == sourceId
                        && db.FileChunkStates.Any(s => s.FileId == f.Id && s.Status != FileStatus.Skipped))
            .Select(f => f.RelativePath)
            .ToListAsync(ct);

        var before = indexed.ToHashSet(StringComparer.Ordinal);
        var after = walk.Owned.Select(f => f.RelativePath).ToHashSet(StringComparer.Ordinal);
        var added = after.Where(p => !before.Contains(p)).Order(StringComparer.Ordinal).ToList();
        var removed = before.Where(p => !after.Contains(p)).Order(StringComparer.Ordinal).ToList();

        return new PreviewChanges(added.Count, added.Take(MaxListed).ToList(),
            removed.Count, removed.Take(MaxListed).ToList());
    }

    internal static SourcePreview Summarise(WorkspaceDiscovery.Result walk, PreviewChanges? changes = null) => new(
        walk.Owned.Count,
        walk.Owned.Sum(f => f.SizeBytes),
        Groups(walk.Owned.Select(f => Path.GetExtension(f.RelativePath).ToLowerInvariant())),
        Groups(walk.Owned.Select(f => FirstFolder(f.RelativePath))),
        walk.Owned.Select(f => f.RelativePath).Order(StringComparer.Ordinal).Take(MaxFiles).ToList(),
        walk.Skipped.Count,
        walk.Skipped.OrderBy(s => s.RelativePath, StringComparer.Ordinal).Take(MaxListed)
            .Select(s => new PreviewSkipped(s.RelativePath, s.Reason)).ToList(),
        walk.ShadowedCount,
        walk.Warnings,
        changes);

    private static string FirstFolder(string path) =>
        path.IndexOf('/') is var slash and > 0 ? path[..slash] : string.Empty;

    private static List<PreviewGroup> Groups(IEnumerable<string> names) =>
        names.GroupBy(n => n, StringComparer.Ordinal)
            .Select(g => new PreviewGroup(g.Key, g.Count()))
            .OrderByDescending(g => g.Files).ThenBy(g => g.Name, StringComparer.Ordinal)
            .Take(MaxGroups)
            .ToList();
}
