using Dexicon.Core.Catalog;
using Dexicon.Core.Selection;
using Microsoft.EntityFrameworkCore;

namespace Dexicon.Api;

/// <summary>The inputs and rules of a request that can be used, with corpora as ids.</summary>
public sealed record ParsedSelection(IReadOnlySet<string> Inputs, IReadOnlyList<SelectionRule> Rules);

/// <summary>Checks the inputs and rules of a request to save or preview a selection. Saves nothing.</summary>
public sealed class SelectionRequestReader(CatalogDbContext db)
{
    /// <summary>
    /// A space around an entry would be matched without being seen. A rule that needs one is a pattern, as \bAI\b.
    /// </summary>
    private static List<string>? Trimmed(IReadOnlyList<string>? entries) => entries?.Select(e => e?.Trim()!).ToList();

    /// <summary>The inputs and rules of a request with corpora as ids, or why they cannot be used.</summary>
    public async Task<ConfigOutcome<ParsedSelection>> ReadAsync(Corpus corpus, SelectionRequest body, CancellationToken ct)
    {
        // A JSON array can hold nulls whatever its declared type says.
        if (body.Inputs is not { Count: > 0 } || body.Inputs.Any(string.IsNullOrWhiteSpace))
            return new ConfigRefusal("Choose at least one corpus", "Send the corpora to choose documents from in inputs.", 400);

        var corpora = await db.Corpora.AsNoTracking().Select(c => new { c.Id, c.Name }).ToListAsync(ct);
        string? IdOf(string named) => corpora.FirstOrDefault(c =>
            c.Id == named || c.Name.Equals(named, StringComparison.OrdinalIgnoreCase))?.Id;

        // Saved rules hold ids.
        string NameOf(string named) => corpora.FirstOrDefault(c => c.Id == named)?.Name ?? named;

        var inputs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var named in body.Inputs)
        {
            if (IdOf(named) is not { } id)
                return new ConfigRefusal("No such corpus", $"There is no corpus called '{named}'.", 404);
            inputs.Add(id);
        }

        if (await ReadsAsync(inputs, corpus.Id, ct))
            return new ConfigRefusal("Corpora would read each other",
                $"One of these corpora is '{corpus.Name}' or takes its documents from it, directly or through another curated corpus.", 409);

        var rules = new List<SelectionRule>();
        foreach (var rule in body.Rules ?? await SavedRulesAsync(corpus, ct))
        {
            if (rule is null)
                return new ConfigRefusal("Rule cannot be used", $"Rule {rules.Count + 1} is empty.", 400);

            var ids = rule.Inputs?.Select(n => (Name: n, Id: IdOf(n))).ToList();
            if (ids?.FirstOrDefault(i => i.Id is null || !inputs.Contains(i.Id)) is { Name: { } stranger })
                return new ConfigRefusal("Rule names another corpus",
                    $"Rule {rules.Count + 1} names '{NameOf(stranger)}', which is not one of the corpora in inputs.", 400);
            rules.Add(rule with
            {
                Inputs = ids?.Select(i => i.Id!).ToList(),
                Paths = Trimmed(rule.Paths),
                TitleContains = Trimmed(rule.TitleContains),
                TitleDoesNotContain = Trimmed(rule.TitleDoesNotContain),
                TextContains = Trimmed(rule.TextContains),
                TextDoesNotContain = Trimmed(rule.TextDoesNotContain),
            });
        }

        return SelectionRules.TryCompile(rules, out _, out var problem)
            ? new ParsedSelection(inputs, rules)
            : new ConfigRefusal("Rule cannot be used", problem!, 400);
    }

    /// <summary>Whether any of some corpora is, or reads from, <paramref name="corpusId"/>.</summary>
    private async Task<bool> ReadsAsync(IEnumerable<string> from, string corpusId, CancellationToken ct)
    {
        var reads = (await db.SelectionInputs.AsNoTracking()
                .Select(i => new { Reader = i.Settings!.Source!.CorpusId, i.CorpusId }).ToListAsync(ct))
            .ToLookup(i => i.Reader, i => i.CorpusId, StringComparer.Ordinal);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var next = new Stack<string>(from);
        while (next.TryPop(out var id))
        {
            if (id == corpusId) return true;
            if (!seen.Add(id)) continue;
            foreach (var input in reads[id]) next.Push(input);
        }

        return false;
    }

    private async Task<IReadOnlyList<SelectionRule>> SavedRulesAsync(Corpus corpus, CancellationToken ct) =>
        await db.Selections.AsNoTracking().FirstOrDefaultAsync(s => s.Source!.CorpusId == corpus.Id, ct) is { } settings
            ? SelectionRules.Read(settings.Rules)
            : [];
}
