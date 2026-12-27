using Dexicon.Core.Catalog;
using Dexicon.Core.Indexing;
using Dexicon.Core.Selection;
using Microsoft.EntityFrameworkCore;

namespace Dexicon.Api;

/// <summary>Shows what some inputs and rules would decide, before they are saved. Saves nothing.</summary>
public sealed class SelectionPreviewer(
    CatalogDbContext db, SelectionRequestReader requests, SelectionInventory inventory, SelectionTexts texts,
    SelectionCloseness closeness)
{
    /// <summary>How many documents of each rule are listed. The count beside them is of all of them.</summary>
    public const int MaxListed = 100;

    public async Task<ConfigOutcome<SelectionPreview>> PreviewAsync(Corpus corpus, SelectionRequest body, CancellationToken ct)
    {
        var read = await requests.ReadAsync(corpus, body, ct);
        if (read.Refusal is { } refused) return refused;
        var (inputs, rules) = read.Value!;

        SelectionRules.TryCompile(rules, out var compiled, out _);
        var documents = await inventory.ListAsync(inputs, ct);

        var decided = new List<(InputDocument Document, int? Rule)>();
        var needText = new List<InputDocument>();
        foreach (var document in documents)
        {
            if (compiled!.Evaluate(new SelectableDocument(document.Path, document.Inputs, Text: null)) is { } verdict)
                decided.Add((document, verdict.Rule));
            else
                needText.Add(document);
        }

        var unread = needText.Count;
        await foreach (var (document, _, text) in texts.ReadAsync(needText, length: null, ct))
        {
            decided.Add((document, compiled!.Evaluate(new SelectableDocument(document.Path, document.Inputs, text))!.Rule));
            unread--;
        }

        var saved = await db.Selections.AsNoTracking().FirstOrDefaultAsync(s => s.Source!.CorpusId == corpus.Id, ct);
        var scores = saved is null ? new Dictionary<string, double>() : await closeness.ReadAsync(saved, ct);
        var byRule = decided.ToLookup(d => d.Rule, d => d.Document.Path);

        return new SelectionPreview(documents.Count, [.. rules.Select((_, i) => Group(byRule[i]))], Group(byRule[null]), unread);

        SelectionPreviewGroup Group(IEnumerable<string> paths)
        {
            var all = paths.OrderByDescending(p => scores.GetValueOrDefault(p, double.MinValue))
                .ThenBy(p => p, StringComparer.Ordinal).ToList();
            return new SelectionPreviewGroup(all.Count,
                [.. all.Take(MaxListed).Select(p => new SelectionPreviewDocument(p, DocumentTitle.For(p)))]);
        }
    }
}
