using Microsoft.EntityFrameworkCore;

namespace Dexicon.Core.Catalog;

/// <summary>A curated corpus is one with a selection source: its documents are chosen from other corpora.</summary>
public static class CuratedCorpus
{
    /// <summary>Whether the corpus is curated. Asked of the catalogue, so the corpus need not have its sources loaded.</summary>
    public static Task<bool> IsCuratedAsync(this CatalogDbContext db, string corpusId, CancellationToken ct = default) =>
        db.Sources.AnyAsync(s => s.CorpusId == corpusId && s.Kind == SourceKind.Selection, ct);

    /// <summary>Why a request to add, change or remove a source of a curated corpus is refused.</summary>
    public static string SourceRefusal(string corpusName) =>
        $"Corpus '{corpusName}' is curated, so it has no folders to add, change or remove. Add the folder to a corpus that it takes documents from, or delete the curated corpus.";
}
