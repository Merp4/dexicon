using Dexicon.Core.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Dexicon.Core.Selection;

/// <summary>How a decision was reached, as it is stored. A new way of deciding adds a name here.</summary>
public static class DecisionMethods
{
    public const string Rule = "rule";
    public const string Person = "person";
}

/// <summary>The decisions held about one document.</summary>
/// <param name="Rule">The rules' latest verdict, or null before they have run on it.</param>
/// <param name="Reviewer">The latest entry from anyone else, which can be a withdrawal, or null when there is none.</param>
public sealed record DocumentDecisions(SelectionDecision? Rule, SelectionDecision? Reviewer)
{
    public static readonly DocumentDecisions None = new(null, null);

    /// <summary>
    /// The entry that counts: a reviewer's latest verdict, or the rules' when no reviewer has given one or the last was
    /// withdrawn. Null when nothing has been decided.
    /// </summary>
    public SelectionDecision? Standing => Reviewer?.Verdict is null ? Rule : Reviewer;
}

/// <summary>
/// The append-only record of what a selection decided. Says which entry counts for a document, and does not read
/// documents or work out verdicts.
/// </summary>
public sealed class SelectionRecord(CatalogDbContext db)
{
    /// <summary>Every document with an entry, by path.</summary>
    public async Task<IReadOnlyDictionary<string, DocumentDecisions>> ReadAsync(string sourceId, CancellationToken ct)
    {
        var entries = db.SelectionDecisions.AsNoTracking().Where(d => d.SourceId == sourceId);

        var latest = await entries
            .Where(d => entries
                .Where(o => o.Path == d.Path && (o.Method == DecisionMethods.Rule) == (d.Method == DecisionMethods.Rule))
                .Max(o => o.Sequence) == d.Sequence)
            .ToListAsync(ct);

        return latest.GroupBy(d => d.Path, StringComparer.Ordinal).ToDictionary(
            g => g.Key,
            g => new DocumentDecisions(
                g.FirstOrDefault(d => d.Method == DecisionMethods.Rule),
                g.FirstOrDefault(d => d.Method != DecisionMethods.Rule)),
            StringComparer.Ordinal);
    }

    /// <summary>Every entry about one document, newest first.</summary>
    public async Task<IReadOnlyList<SelectionDecision>> HistoryAsync(string sourceId, string path, CancellationToken ct) =>
        await db.SelectionDecisions.AsNoTracking()
            .Where(d => d.SourceId == sourceId && d.Path == path)
            .OrderByDescending(d => d.Sequence)
            .ToListAsync(ct);

    public async Task AppendAsync(IReadOnlyCollection<SelectionDecision> decisions, CancellationToken ct)
    {
        if (decisions.Count == 0) return;

        db.SelectionDecisions.AddRange(decisions);
        // A pass over a large library adds thousands, and nothing changes one once it is written. Detached after a failed
        // save too, which the caller would otherwise repeat with its next one.
        try { await db.SaveChangesAsync(ct); }
        finally { foreach (var decision in decisions) db.Entry(decision).State = EntityState.Detached; }
    }
}
