using Dexicon.Core.Configuration;
using Dexicon.Core.Indexing;
using Microsoft.Extensions.Options;

namespace Dexicon.Core.Selection;

/// <summary>Finds the files of a selection's documents in the workspace.</summary>
public sealed class SelectionFiles(IOptions<DexiconOptions> options)
{
    private readonly string _workspaceRoot = options.Value.Indexing.WorkspaceRoot;

    /// <summary>
    /// The files behind some documents. The path is checked against the workspace boundary again here, because a
    /// folder can have been replaced by a link since the input walked it.
    /// </summary>
    /// <returns><c>Unavailable</c> names a folder that is not there, or is null. Its documents are not in <c>Files</c>.</returns>
    public (List<WorkspaceWalker.Candidate> Files, string? Unavailable) For(IEnumerable<InputDocument> documents)
    {
        var files = new List<WorkspaceWalker.Candidate>();
        var folders = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? unavailable = null;

        // Null for a folder that is missing or that the boundary refuses.
        string? Folder(string relative)
        {
            if (folders.TryGetValue(relative, out var known)) return known;

            string? full;
            try
            {
                full = WorkspaceDiscovery.Resolve(_workspaceRoot, relative);
                if (!Directory.Exists(full)) full = null;
            }
            catch (UnauthorizedAccessException) { full = null; }

            return folders[relative] = full;
        }

        foreach (var document in documents)
        {
            // Its own folder, and not the root of the source that holds it: that root can be there while the folder is
            // away, as the workspace root is for a document that comes through another curated corpus. A folder that was
            // deleted looks the same until the input's next refresh drops its files, so nothing is removed before then.
            var slash = document.Path.LastIndexOf('/');
            var parent = slash < 0 ? string.Empty : document.Path[..slash];
            if (Folder(parent) is not { } folder)
            {
                unavailable ??= parent;
                continue;
            }

            var info = new FileInfo(Path.Combine(folder, document.Path[(slash + 1)..]));
            if (!info.Exists || info.LinkTarget is not null) continue;

            files.Add(new WorkspaceWalker.Candidate(info.FullName, document.Path, info.Length, info.LastWriteTimeUtc.Ticks,
                Extraction.ExtractorRegistry.For(document.Path, info.FullName) is Extraction.IContentGatedExtractor gated
                    ? gated.GetType().Name
                    : null));
        }

        return (files, unavailable);
    }
}
