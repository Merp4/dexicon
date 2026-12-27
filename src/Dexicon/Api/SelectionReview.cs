using System.Globalization;
using Dexicon.Core.Catalog;
using Dexicon.Core.Indexing;
using Dexicon.Core.Selection;
using Microsoft.EntityFrameworkCore;

namespace Dexicon.Api;

/// <summary>
/// What a person reviewing a curated corpus sees: its settings and counts, its documents with what was decided about
/// each, and enough of a document to judge it. Changes nothing.
/// </summary>
public sealed class SelectionReview(
    CatalogDbContext db, SelectionInventory inventory, SelectionRecord record, SelectionCloseness closeness,
    SelectionTexts texts)
{
    public const int MaxPage = 200;
    public const int MaxExcerpts = 50;

    /// <summary>
    /// How many of the closest documents are looked at for suggestions: one in twenty, from 5 to 100. For one topic in a
    /// library of 2,398 books and papers, judged by their titles, 90 of the closest 100 belonged to it and 117 of the
    /// closest 200.
    /// </summary>
    internal static int ClosestLookedAt(int documents) => Math.Clamp((int)Math.Ceiling(documents / 20.0), 5, 100);

    /// <summary>The documents that are close enough to be suggested when no rule matches and no person decided.</summary>
    internal static HashSet<string> Close(IReadOnlyDictionary<string, double> scores) =>
        InOrder(scores).Take(ClosestLookedAt(scores.Count)).ToHashSet(StringComparer.Ordinal);

    internal static IEnumerable<string> InOrder(IReadOnlyDictionary<string, double> scores) =>
        scores.OrderByDescending(s => s.Value).ThenBy(s => s.Key, StringComparer.Ordinal).Select(s => s.Key);

    public async Task<ConfigOutcome<SelectionView>> ViewAsync(Corpus corpus, CancellationToken ct)
    {
        if (await SettingsAsync(corpus, ct) is not { } settings) return NotCurated(corpus);

        var names = await InputNamesAsync(settings, ct);
        var rows = await RowsAsync(settings, names, ct);
        var included = rows.Where(r => r.Document.Verdict == Verdict.Include)
            .ToDictionary(r => r.Document.Path, r => r.Document, StringComparer.Ordinal);
        var statuses = await StatusesAsync(settings.SourceId, ct);
        var rules = SelectionRules.Read(settings.Rules);

        int Count(Verdict? verdict) => rows.Count(r => r.Document.Verdict == verdict);

        return new SelectionView(
            [.. names.Values.Order(StringComparer.OrdinalIgnoreCase)],
            settings.Criteria,
            [.. rules.Select(r => r with { Inputs = r.Inputs?.Select(id => names.GetValueOrDefault(id, id)).ToList() })],
            new SelectionCounts(Count(Verdict.Include), Count(Verdict.Exclude), Count(Verdict.Review),
                Count(Verdict.NeedsPerson), Count(null)),
            rows.Count(r => r.Document.Changed),
            included.Values.Count(d => d.IndexStatus is null or FileStatus.Pending),
            statuses.Count(s => s.Value == FileStatus.Indexed && !included.ContainsKey(s.Key)),
            [.. rules.Select((_, i) => rows.Count(r => r.Document.Rule == i + 1))],
            rows.Count(r => r.Document.MatchesNoRule),
            rows.Count(r => r.Suggested),
            rows.Any(r => r.Closeness is not null));
    }

    public async Task<ConfigOutcome<SelectionDocumentPage>> ListAsync(
        Corpus corpus, SelectionFilter filter, SelectionOrder order, int offset, int limit, CancellationToken ct)
    {
        if (await SettingsAsync(corpus, ct) is not { } settings) return NotCurated(corpus);

        // Binding takes any number for an enum.
        if (!Enum.IsDefined(order))
            return new ConfigRefusal("Unknown order", "order can be closest, furthest or path.", 400);

        Verdict? verdict = null;
        var undecided = string.Equals(filter.Verdict, "undecided", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(filter.Verdict) && !undecided)
        {
            // By name only: Enum.TryParse also takes a number, which the message below does not offer.
            if (Enum.GetNames<Verdict>().FirstOrDefault(n => n.Equals(filter.Verdict, StringComparison.OrdinalIgnoreCase)) is not { } name)
                return new ConfigRefusal("Unknown verdict",
                    "verdict can be include, exclude, review, needsPerson or undecided.", 400);
            verdict = Enum.Parse<Verdict>(name);
        }

        int? rule = null;
        var noRule = string.Equals(filter.Rule, "none", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(filter.Rule) && !noRule)
        {
            if (!int.TryParse(filter.Rule, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                return new ConfigRefusal("Unknown rule",
                    "rule can be the number of a rule, counted from 1, or none for the documents that match no rule.", 400);
            rule = number;
        }

        var matching = (await RowsAsync(settings, await InputNamesAsync(settings, ct), ct))
            .Where(r => (!filter.Suggested || r.Suggested)
                        && (!noRule || r.Document.MatchesNoRule)
                        && (rule is null || r.Document.Rule == rule)
                        && IsWanted(r.Document))
            .OrderBy(r => r.Document.Verdict switch
            {
                // What waits for someone first, then what is in, then what is out, which is usually most of the list.
                Verdict.NeedsPerson or Verdict.Review => 0,
                null => 1,
                Verdict.Include => 2,
                _ => 3,
            })
            .ThenBy(r => (order, r.Closeness) switch
            {
                (SelectionOrder.Path, _) => 0,
                (_, null) => 2,
                (SelectionOrder.Furthest, { } score) => score,
                (_, { } score) => -score,
            })
            .ThenBy(r => r.Document.Path, StringComparer.Ordinal)
            .ToList();

        return new SelectionDocumentPage(matching.Count,
            [.. matching.Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, MaxPage)).Select(r => r.Document)]);

        bool IsWanted(SelectionDocument d) =>
            (!undecided || d.Verdict is null)
            && (verdict is null || d.Verdict == verdict)
            && (string.IsNullOrEmpty(filter.Method) || string.Equals(d.Method, filter.Method, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrEmpty(filter.Input) || d.Inputs.Contains(filter.Input, StringComparer.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(filter.Text) || d.Path.Contains(filter.Text.Trim(), StringComparison.OrdinalIgnoreCase)
                || d.Title.Contains(filter.Text.Trim(), StringComparison.OrdinalIgnoreCase))
            && (!filter.Changed || d.Changed);
    }

    public async Task<ConfigOutcome<IReadOnlyList<SelectionHistoryEntry>>> HistoryAsync(
        Corpus corpus, string path, CancellationToken ct)
    {
        if (await SettingsAsync(corpus, ct) is not { } settings) return NotCurated(corpus);

        return new ConfigOutcome<IReadOnlyList<SelectionHistoryEntry>>(
            [.. (await record.HistoryAsync(settings.SourceId, path, ct))
                .Select(d => new SelectionHistoryEntry(d.Verdict, d.Method, d.Rule, d.ActorName, d.Reason, d.DecidedUtc))], null);
    }

    /// <summary>
    /// Part of each document, around the words the saved rules look for. A path that is not a document of the inputs is
    /// left out of the answer.
    /// </summary>
    public async Task<ConfigOutcome<IReadOnlyList<SelectionExcerpt>>> ExcerptsAsync(
        Corpus corpus, SelectionExcerptRequest body, CancellationToken ct)
    {
        if (await SettingsAsync(corpus, ct) is not { } settings) return NotCurated(corpus);

        var paths = body.Paths?.OfType<string>().ToHashSet(StringComparer.Ordinal) ?? [];
        if (paths.Count is 0 or > MaxExcerpts)
            return new ConfigRefusal("Choose some documents", $"Send the paths of 1 to {MaxExcerpts} documents.", 400);

        SelectionRules.TryCompile(SelectionRules.Read(settings.Rules), out var rules, out _);
        var documents = (await inventory.ListAsync(settings.SourceId, ct)).Where(d => paths.Contains(d.Path)).ToList();

        var excerpts = new Dictionary<string, Excerpt>(StringComparer.Ordinal);
        await foreach (var (document, _, text) in texts.ReadAsync(documents, length: null, ct))
            excerpts[document.Path] = Excerpt.Of(text, rules?.FindMentions(text, Excerpt.MaxMentions, ct) ?? []);

        return new ConfigOutcome<IReadOnlyList<SelectionExcerpt>>(
            [.. documents.Select(d => new SelectionExcerpt(d.Path, excerpts.GetValueOrDefault(d.Path)))], null);
    }

    /// <param name="Closeness">To the topic, higher for closer. Null when it was not compared.</param>
    private sealed record Row(SelectionDocument Document, double? Closeness)
    {
        public bool Suggested { get; init; }
    }

    private async Task<List<Row>> RowsAsync(SelectionSettings settings, Dictionary<string, string> names, CancellationToken ct)
    {
        var documents = await inventory.ListAsync(settings.SourceId, ct);
        var decisions = await record.ReadAsync(settings.SourceId, ct);
        var statuses = await StatusesAsync(settings.SourceId, ct);
        var scores = await closeness.ReadAsync(settings, ct);
        var close = Close(scores);

        return [.. documents.Select(d =>
        {
            var held = decisions.GetValueOrDefault(d.Path);
            var standing = held?.Standing;
            // Rules are numbered by their position, so an earlier version's number names another rule now.
            var judged = held?.Rule is { } r && r.RulesVersion == settings.RulesVersion ? r : null;
            var noRule = judged is { Rule: null };

            return new Row(new SelectionDocument(
                d.Path, DocumentTitle.For(d.Path), [.. d.Inputs.Select(NameOf)], d.SizeBytes,
                standing?.Verdict, standing?.Method, standing?.ActorName, standing?.Reason, standing?.DecidedUtc,
                judged?.Rule, noRule,
                // A rule's verdict is worked out again when the file changes, so only a reviewer's can be out of date.
                standing is { Method: not DecisionMethods.Rule, Sha256: { } decided } && d.Sha256 is { } now && decided != now,
                statuses.TryGetValue(d.Path, out var status) ? status : null,
                new SelectionReadFrom(NameOf(d.ReadBy.CorpusId), d.ReadBy.RelativePath)),
                scores.TryGetValue(d.Path, out var score) ? score : null)
            {
                Suggested = noRule && standing == judged && close.Contains(d.Path),
            };
        })];

        string NameOf(string id) => names.GetValueOrDefault(id, id);
    }

    private Task<SelectionSettings?> SettingsAsync(Corpus corpus, CancellationToken ct) =>
        db.Selections.AsNoTracking().Include(s => s.Inputs).FirstOrDefaultAsync(s => s.Source!.CorpusId == corpus.Id, ct);

    internal static ConfigRefusal NotCurated(Corpus corpus) =>
        new("Not a curated corpus", $"Corpus '{corpus.Name}' does not choose its documents from other corpora.", 404);

    private async Task<Dictionary<string, string>> InputNamesAsync(SelectionSettings settings, CancellationToken ct)
    {
        var ids = settings.Inputs.Select(i => i.CorpusId).ToList();
        return await db.Corpora.AsNoTracking().Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Name, ct);
    }

    /// <summary>What the chunk set that search uses holds, by path.</summary>
    private Task<Dictionary<string, FileStatus>> StatusesAsync(string sourceId, CancellationToken ct) =>
        db.FileChunkStates.AsNoTracking()
            .Where(s => s.File!.SourceId == sourceId && s.ChunkSet!.IsDefault)
            .Select(s => new { s.File!.RelativePath, s.Status })
            .ToDictionaryAsync(s => s.RelativePath, s => s.Status, StringComparer.Ordinal, ct);
}
