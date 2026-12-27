using Dexicon.Core.Catalog;
using Dexicon.Core.Indexing;
using Dexicon.Core.Selection;
using Microsoft.EntityFrameworkCore;

namespace Dexicon.Api;

/// <summary>
/// Shows what some inputs and rules would decide, and what a topic would put first and suggest, before they are saved.
/// Saves nothing.
/// </summary>
public sealed class SelectionPreviewer(
    CatalogDbContext db, SelectionRequestReader requests, SelectionInventory inventory, SelectionTexts texts,
    SelectionCloseness closeness, SelectionRecord record)
{
    /// <summary>How many documents of each rule are listed. The count beside them is of all of them.</summary>
    public const int MaxListed = 100;

    public async Task<ConfigOutcome<SelectionPreview>> PreviewAsync(Corpus corpus, SelectionRequest body, CancellationToken ct)
    {
        var read = await requests.ReadAsync(corpus, body, ct);
        if (read.Refusal is { } refused) return refused;
        var (inputs, rules, topic) = read.Value!;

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

        var ruleOf = decided.ToDictionary(d => d.Document.Path, d => d.Rule, StringComparer.Ordinal);
        var saved = await db.Selections.AsNoTracking().FirstOrDefaultAsync(s => s.Source!.CorpusId == corpus.Id, ct);
        var set = await db.ChunkSets.AsNoTracking().FirstOrDefaultAsync(s => s.CorpusId == corpus.Id && s.IsDefault, ct);
        topic ??= saved?.Criteria;

        IReadOnlyDictionary<string, double>? scores = null;
        SelectionTopicPreview? tried = null;
        if (saved is not null && set is not null && !string.IsNullOrEmpty(topic))
        {
            scores = await closeness.TryAsync(saved.SourceId, set, documents, topic, ct);
            tried = scores is null
                ? new SelectionTopicPreview(Available: false, 0, [], new SelectionPreviewGroup(0, []))
                : await TopicAsync(saved.SourceId, scores);
        }

        var byRule = decided.ToLookup(d => d.Rule, d => d.Document.Path);
        return new SelectionPreview(
            documents.Count, [.. rules.Select((_, i) => Group(byRule[i]))], Group(byRule[null]), unread, tried);

        SelectionPreviewGroup Group(IEnumerable<string> paths)
        {
            var all = paths.OrderByDescending(p => scores?.GetValueOrDefault(p, double.MinValue) ?? 0)
                .ThenBy(p => p, StringComparer.Ordinal).ToList();
            return new SelectionPreviewGroup(all.Count,
                [.. all.Take(MaxListed).Select(p => new SelectionPreviewDocument(p, DocumentTitle.For(p)))]);
        }

        async Task<SelectionTopicPreview> TopicAsync(string sourceId, IReadOnlyDictionary<string, double> close)
        {
            var people = (await record.ReadAsync(sourceId, ct))
                .Where(d => d.Value.Standing is { Method: not DecisionMethods.Rule })
                .ToDictionary(d => d.Key, d => d.Value.Standing!.Verdict, StringComparer.Ordinal);
            var suggested = SelectionReview.Close(close)
                .Where(p => ruleOf.TryGetValue(p, out var rule) && rule is null && !people.ContainsKey(p))
                .ToHashSet(StringComparer.Ordinal);

            return new SelectionTopicPreview(
                Available: true,
                documents.Count - close.Count,
                [.. SelectionReview.InOrder(close).Where(ruleOf.ContainsKey).Take(MaxListed).Select(p => new SelectionTopicMatch(
                    p, DocumentTitle.For(p), ruleOf[p] + 1,
                    people.TryGetValue(p, out var verdict) ? verdict : null, suggested.Contains(p)))],
                Group(suggested));
        }
    }
}
