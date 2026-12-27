using Dexicon.Core.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Dexicon.Core.Selection;

/// <summary>One document a selection can choose.</summary>
/// <param name="Path">The path in the workspace, with forward slashes.</param>
/// <param name="Inputs">Ids of the input corpora that hold it, in order.</param>
/// <param name="Sha256">Of the bytes the inputs read most recently, or null when none has read them.</param>
/// <param name="ReadBy">The input that read it most recently, and the path the document has there.</param>
public sealed record InputDocument(
    string Path, IReadOnlyList<string> Inputs, string? Sha256, long SizeBytes, InputFile ReadBy);

public sealed record InputFile(string CorpusId, string RelativePath);

/// <summary>
/// The documents of a selection's inputs, from their catalogue. Walks nothing, so a document is one that an input's own
/// filters let in, and does not judge whether it belongs.
/// </summary>
public sealed class SelectionInventory(CatalogDbContext db)
{
    /// <summary>
    /// In path order, each document once however many inputs hold it. A file is listed in any state but skipped: an
    /// input being rebuilt has files that are pending or failed, and leaving those out would drop them from the curated
    /// corpus until the rebuild ends.
    /// </summary>
    public async Task<IReadOnlyList<InputDocument>> ListAsync(string sourceId, CancellationToken ct) =>
        await ListAsync(await db.SelectionInputs.Where(i => i.SourceId == sourceId).Select(i => i.CorpusId).ToListAsync(ct), ct);

    /// <inheritdoc cref="ListAsync(string, CancellationToken)"/>
    /// <param name="inputs">Ids of corpora, for inputs that are not saved.</param>
    public async Task<IReadOnlyList<InputDocument>> ListAsync(IReadOnlyCollection<string> inputs, CancellationToken ct)
    {
        var rows = await db.Files.AsNoTracking()
            .Where(f => inputs.Contains(f.Source!.CorpusId)
                        && (f.Source.Kind == SourceKind.Workspace || f.Source.Kind == SourceKind.Selection))
            .Select(f => new
            {
                f.RelativePath,
                f.SizeBytes,
                f.Source!.CorpusId,
                f.Source.RootPath,
                // The set that serves search is the one whose reading of the file is current.
                State = f.ChunkStates.OrderByDescending(s => s.ChunkSet!.IsDefault).ThenBy(s => s.ChunkSetId)
                    .Select(s => new { s.Status, s.SourceSha256, s.IndexedUtc }).FirstOrDefault(),
            })
            .ToListAsync(ct);

        return [.. rows
            .Where(r => r.State?.Status != FileStatus.Skipped)
            .GroupBy(r => Join(r.RootPath, r.RelativePath), StringComparer.Ordinal)
            .Select(g =>
            {
                var latest = g.OrderByDescending(r => r.State?.IndexedUtc).ThenBy(r => r.CorpusId, StringComparer.Ordinal).ToList();
                return new InputDocument(
                    g.Key,
                    [.. g.Select(r => r.CorpusId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
                    latest.Select(r => r.State?.SourceSha256).FirstOrDefault(s => s is not null),
                    g.Max(r => r.SizeBytes),
                    new InputFile(latest[0].CorpusId, latest[0].RelativePath));
            })
            .OrderBy(d => d.Path, StringComparer.Ordinal)];
    }

    /// <summary>A file's path in the workspace, which is the same whichever source reaches it.</summary>
    public static string Join(string? root, string relativePath) =>
        string.IsNullOrEmpty(root) ? relativePath : $"{root}/{relativePath}";
}
