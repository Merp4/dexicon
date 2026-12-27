using System.Runtime.CompilerServices;
using Dexicon.Core.Catalog;
using Dexicon.Core.Extraction;
using Dexicon.Core.Indexing;
using Microsoft.EntityFrameworkCore;

namespace Dexicon.Core.Selection;

/// <param name="Sha256">Of the file the text is from, which can have changed since the input read it.</param>
/// <param name="Text">Empty for a document with no text in it, such as a scanned PDF.</param>
public readonly record struct DocumentText(InputDocument Document, string Sha256, string Text);

/// <summary>
/// The text of a selection's documents as their inputs last read it. Text extracted from a PDF or another document
/// format comes from the catalogue, so a whole library can be read in seconds. Plain text is read from its file.
/// </summary>
public sealed class SelectionTexts(CatalogDbContext db, SelectionFiles files, WorkspaceFileReader reader)
{
    /// <summary>How many texts are read from the catalogue at once. One book's text can be several million characters.</summary>
    private const int BatchSize = 32;

    /// <summary>
    /// The documents that could be read, in no particular order. One whose text is not in the catalogue is read from its
    /// file, and left out when that is gone or cannot be read.
    /// </summary>
    /// <param name="length">Returns no more than this many characters of the start of each. Null for the whole text.</param>
    public async IAsyncEnumerable<DocumentText> ReadAsync(
        IReadOnlyCollection<InputDocument> documents, int? length, [EnumeratorCancellation] CancellationToken ct)
    {
        var extracted = documents.Where(d => ExtractorRegistry.NamesFor(d.Path).Count > 0).ToList();
        var onDisk = documents.Except(extracted).ToList();

        foreach (var batch in extracted.Chunk(BatchSize))
        {
            var hashes = batch.Select(d => d.Sha256).OfType<string>().Distinct().ToList();
            var rows = db.FileTexts.AsNoTracking().Where(t => hashes.Contains(t.Sha256));
            var texts = (length is { } start
                    ? await rows.Select(t => new { t.Sha256, t.Extractor, Text = t.Text.Substring(0, start) }).ToListAsync(ct)
                    : await rows.Select(t => new { t.Sha256, t.Extractor, t.Text }).ToListAsync(ct))
                .ToLookup(t => t.Sha256, StringComparer.Ordinal);

            foreach (var document in batch)
            {
                var names = ExtractorRegistry.NamesFor(document.Path);
                if (document.Sha256 is { } hash && texts[hash].FirstOrDefault(t => names.Contains(t.Extractor)) is { } found)
                    yield return new DocumentText(document, hash, found.Text);
                else
                    // Such as a .jsonl file that an extractor looked into and did not take, which is plain text.
                    onDisk.Add(document);
            }
        }

        var byPath = onDisk.ToDictionary(d => d.Path, StringComparer.Ordinal);
        await foreach (var read in reader.ReadAsync(files.For(onDisk).Files, ct))
            if (read.Read is { } plain)
                yield return new DocumentText(byPath[read.Candidate.RelativePath], plain.Sha256,
                    length is { } limit && plain.Text.Text.Length > limit ? plain.Text.Text[..limit] : plain.Text.Text);
    }
}
