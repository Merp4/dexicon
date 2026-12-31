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
    private const int MaxUnreadNamed = 5;

    /// <summary>The most file types, and the most folders, a reply lists. The rest are left out.</summary>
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

        if (await config.UnusableSourceAsync(body, ct) is { } refused) return refused;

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
        if (replaced is not null)
        {
            // The stored spelling is canonicalised for the comparison: an older version stored a path as it was
            // sent. Saving keeps that spelling, and an indexing run scopes the source by it, so the preview does too.
            if (proposed.RootPath != WorkspaceDiscovery.Canonical(root, replaced.RootPath ?? string.Empty))
                return Refuse("Not this source's folder", "A source's folder cannot be changed. Send the folder it has.");
            proposed.RootPath = replaced.RootPath;
        }

        // The walk reads a folder it cannot list as an empty one, which would preview as "no files".
        if (!CanList(folder))
            return Refuse("Folder could not be read",
                "The server could not list this folder. Check its permissions and that it is still mounted.");

        WorkspaceDiscovery.Result walk;
        using (var timeout = new CancellationTokenSource(timeLimit ?? TimeLimit))
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token))
        {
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
                    + "You can save without a preview, and check the file list when the job finishes.", 422);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The exception names a path on the server, so its message is not passed on.
                return new ConfigRefusal("Folder could not be read",
                    "A file or folder changed, or could not be read, while the preview ran. Try again.", 422);
            }
            catch (IgnorePatternException ex)
            {
                return Refuse("Ignore file cannot be used", ex.Message);
            }
        }

        var changes = await ChangesAsync(sources, replaced, proposed, walk, ct);
        return new ConfigOutcome<SourcePreview>(Summarise(walk, changes), null);
    }

    private static ConfigRefusal Refuse(string title, string detail) => new(title, detail, 400);

    private static bool CanList(string folder)
    {
        try
        {
            using var entries = Directory.EnumerateFileSystemEntries(folder).GetEnumerator();
            entries.MoveNext();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// What indexing these settings would add to and remove from the files indexed now, read from the catalogue. The
    /// files compared are those of the source being edited, and those a source higher up has under this folder, which
    /// it hands to this one.
    /// </summary>
    private async Task<PreviewChanges> ChangesAsync(
        List<Source> sources, Source? replaced, Source proposed, WorkspaceDiscovery.Result walk, CancellationToken ct)
    {
        var searchable = new HashSet<string>(StringComparer.Ordinal);
        // Searchable, or read and found to hold no text: indexing again would not add it.
        var known = new HashSet<string>(StringComparer.Ordinal);

        foreach (var source in sources.Where(s => s.Kind == SourceKind.Workspace))
        {
            // Empty for the edited source itself. For another, the part of its folder this source takes over.
            IReadOnlyList<string> taken = source.Id == replaced?.Id
                ? [string.Empty]
                : SourceScope.ShadowedPrefixes([source, proposed], source);
            if (taken.Count == 0) continue;

            var rows = await db.Files
                .Where(f => f.SourceId == source.Id)
                .Select(f => new
                {
                    f.RelativePath,
                    Searchable = db.FileChunkStates.Any(s => s.FileId == f.Id && s.ChunkCount > 0),
                    // A failed or skipped file is read again, so it is not counted here.
                    Read = db.FileChunkStates.Any(s => s.FileId == f.Id
                        && (s.Status == FileStatus.Indexed || s.Status == FileStatus.Empty)),
                })
                .ToListAsync(ct);

            var skip = taken[0].Length == 0 ? 0 : taken[0].Length + 1;
            foreach (var row in rows.Where(r => SourceScope.IsShadowed(r.RelativePath, taken)))
            {
                var path = row.RelativePath[skip..];
                // Indexing keeps the edited source's files in a folder it cannot read. A file taken from another
                // source is different: that source gives it up whether or not this one can read it.
                if (source.Id == replaced?.Id && walk.WasNotRead(path)) continue;
                if (row.Searchable) searchable.Add(path);
                if (row.Searchable || row.Read) known.Add(path);
            }
        }

        var after = walk.Owned.Select(f => f.RelativePath).ToHashSet(StringComparer.Ordinal);
        var added = after.Where(p => !known.Contains(p)).Order(StringComparer.Ordinal).ToList();
        var removed = searchable.Where(p => !after.Contains(p)).Order(StringComparer.Ordinal).ToList();

        return new PreviewChanges(added.Count, added.Take(MaxListed).ToList(),
            removed.Count, removed.Take(MaxListed).ToList());
    }

    internal static SourcePreview Summarise(WorkspaceDiscovery.Result walk, PreviewChanges changes) => new(
        walk.Owned.Count,
        walk.Owned.Sum(f => f.SizeBytes),
        Groups(walk.Owned.Select(f => Path.GetExtension(f.RelativePath).ToLowerInvariant())),
        Groups(walk.Owned.Select(f => FirstFolder(f.RelativePath))),
        walk.Owned.Select(f => f.RelativePath).Order(StringComparer.Ordinal).Take(MaxFiles).ToList(),
        walk.Skipped.Count,
        walk.Skipped.OrderBy(s => s.RelativePath, StringComparer.Ordinal).Take(MaxListed)
            .Select(s => new PreviewSkipped(s.RelativePath, s.Reason)).ToList(),
        walk.ShadowedCount,
        Warnings(walk),
        changes);

    private static List<string> Warnings(WorkspaceDiscovery.Result walk)
    {
        var warnings = walk.Warnings.ToList();
        if (walk.WarningsOmitted > 0)
            warnings.Add(walk.WarningsOmitted == 1
                ? "1 more warning is not listed."
                : $"{walk.WarningsOmitted:N0} more warnings are not listed.");

        // A folder that has gone needs no warning: indexing reports nothing for it either, and keeps its files for
        // that pass.
        var unread = walk.UnreadFolderNames();
        if (unread.Count == 0) return warnings;

        var named = string.Join(", ", unread.Take(MaxUnreadNamed));
        if (unread.Count > MaxUnreadNamed) named += $" and {unread.Count - MaxUnreadNamed:N0} more";
        warnings.Add($"Could not read {named}. Files there are not listed. Check the server's permission to read them.");
        return warnings;
    }

    private static string FirstFolder(string path) =>
        path.IndexOf('/') is var slash and > 0 ? path[..slash] : string.Empty;

    private static List<PreviewGroup> Groups(IEnumerable<string> names) =>
        names.GroupBy(n => n, StringComparer.Ordinal)
            .Select(g => new PreviewGroup(g.Key, g.Count()))
            .OrderByDescending(g => g.Files).ThenBy(g => g.Name, StringComparer.Ordinal)
            .Take(MaxGroups)
            .ToList();
}
