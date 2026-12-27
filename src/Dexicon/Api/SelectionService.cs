using System.Text.Json.Serialization;
using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Core.Documents;
using Dexicon.Core.Indexing;
using Dexicon.Core.Selection;
using Microsoft.EntityFrameworkCore;

namespace Dexicon.Api;

/// <param name="Inputs">Names or ids of the corpora to choose documents from.</param>
/// <param name="Criteria">What belongs in the corpus, in words, for whoever reviews its documents. Left out, the saved text stays.</param>
/// <param name="Rules">
/// In order: the first that matches a document decides. An input is named as in <paramref name="Inputs"/>. Left out, the
/// saved rules stay. An empty list removes them.
/// </param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SelectionRequest(
    IReadOnlyList<string>? Inputs, string? Criteria = null, IReadOnlyList<SelectionRule>? Rules = null);

/// <summary>How many documents stand at each verdict. <c>Undecided</c> ones have no verdict: no refresh has reached them, or their text could not be read.</summary>
public sealed record SelectionCounts(int Include, int Exclude, int Review, int NeedsPerson, int Undecided);

/// <param name="Changed">Documents whose file is different from the one a person decided on.</param>
/// <param name="ToAdd">Included documents that no refresh has reached yet. One with no text, or that failed, is not counted.</param>
/// <param name="ToRemove">Documents still in the index that are no longer included. The next refresh removes them.</param>
public sealed record SelectionView(
    IReadOnlyList<string> Inputs, string Criteria, IReadOnlyList<SelectionRule> Rules,
    SelectionCounts Counts, int Changed, int ToAdd, int ToRemove);

/// <param name="Verdict">Null when nothing has been decided yet.</param>
/// <param name="Method">Who or what gave the verdict: "rule" or "person".</param>
/// <param name="Changed">The file is different from the one this verdict was given for.</param>
/// <param name="IndexStatus">What the last refresh made of the file. Null when it has not been indexed.</param>
public sealed record SelectionDocument(
    string Path, string Title, IReadOnlyList<string> Inputs, long SizeBytes,
    Verdict? Verdict, string? Method, string? ActorName, string? Reason, DateTime? DecidedUtc,
    bool Changed, FileStatus? IndexStatus);

public sealed record SelectionDocumentPage(int Total, IReadOnlyList<SelectionDocument> Documents);

/// <param name="Verdict">Null when the entry withdrew an earlier verdict.</param>
public sealed record SelectionHistoryEntry(
    Verdict? Verdict, string Method, string? ActorName, string? Reason, DateTime DecidedUtc);

/// <param name="Paths">Documents by workspace path, as the document list returns them.</param>
/// <param name="Withdraw">Takes back the verdict given before, so the rules decide again. Sent in place of a verdict.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SelectionDecisionRequest(
    IReadOnlyList<string>? Paths, Verdict? Verdict = null, bool Withdraw = false, string? Reason = null);

/// <param name="ByRule">How many documents each rule decides, in the order of the rules.</param>
/// <param name="NoRule">How many match no rule and are left out.</param>
/// <param name="NeedText">How many can only be decided by reading them, which a refresh does and a preview does not.</param>
public sealed record SelectionPreview(int Documents, IReadOnlyList<int> ByRule, int NoRule, int NeedText);

/// <summary>What the document list is narrowed to. Everything set has to match.</summary>
public sealed record SelectionFilter(
    string? Verdict = null, string? Method = null, string? Input = null, string? Text = null, bool Changed = false);

/// <summary>
/// Sets up a curated corpus and records what people decide about its documents. The choosing is in
/// <c>Dexicon.Core.Selection</c>; this checks requests, joins the parts for display, and queues the refresh.
/// </summary>
public sealed class SelectionService(
    CatalogDbContext db, SelectionInventory inventory, SelectionRecord record, IndexJobQueue queue)
{
    public const int MaxCriteriaLength = 2000;
    public const int MaxReasonLength = 300;
    public const int MaxPathsPerDecision = 1000;
    public const int MaxPage = 200;

    /// <summary>
    /// Sets the inputs, criteria and rules of a corpus, making it a curated one when it has no sources, and queues a
    /// refresh when something changed.
    /// </summary>
    public async Task<ConfigOutcome<SelectionView>> SaveAsync(Corpus corpus, SelectionRequest body, CancellationToken ct)
    {
        var criteria = body.Criteria?.Trim();
        if (criteria?.Length > MaxCriteriaLength)
            return new ConfigRefusal("Description too long",
                $"The description of what belongs can be at most {MaxCriteriaLength:N0} characters. This one has {criteria.Length:N0}.", 400);

        bool queueRefresh;

        // Both held from the checks to the save, in the order a corpus's removal takes them. Attachments, because an upload
        // to an empty corpus creates its source. Naming, because two edits at once could each pass the loop check and make
        // a loop together, a folder could be added to the corpus, and a corpus being removed could be chosen as an input.
        using (await DocumentService.HoldAttachmentsAsync(ct))
        {
            await CorpusConfiguration.Naming.WaitAsync(ct);
            try
            {
                if (!await db.Corpora.AsNoTracking().AnyAsync(c => c.Id == corpus.Id, ct))
                    return new ConfigRefusal("No such corpus", $"Corpus '{corpus.Name}' was removed while this request waited.", 404);

                var sources = await db.Sources.Where(s => s.CorpusId == corpus.Id).ToListAsync(ct);
                if (sources.Any(s => s.Kind != SourceKind.Selection))
                    return new ConfigRefusal("Not a curated corpus",
                        $"Corpus '{corpus.Name}' already has its own folders or documents. Create a new corpus to choose documents from others.", 409);

                var read = await ReadRequestAsync(corpus, body, ct);
                if (read.Refusal is { } refused) return refused;
                var (inputs, rules) = read.Value!;

                SelectionSettings settings;
                if (sources.FirstOrDefault() is { } existing)
                {
                    settings = await db.Selections.Include(s => s.Inputs).SingleAsync(s => s.SourceId == existing.Id, ct);
                }
                else
                {
                    var source = new Source
                    {
                        Id = Ulid.NewUlid().ToString(),
                        CorpusId = corpus.Id,
                        Kind = SourceKind.Selection,
                        RootPath = string.Empty,
                        CreatedUtc = DateTime.UtcNow,
                    };
                    settings = new SelectionSettings { SourceId = source.Id };
                    db.Sources.Add(source);
                    db.Selections.Add(settings);
                }

                var stored = SelectionRules.Store(rules);

                var decidesDifferently = settings.Rules != stored
                    || !settings.Inputs.Select(i => i.CorpusId).ToHashSet(StringComparer.Ordinal).SetEquals(inputs);
                var describesDifferently = criteria is not null && settings.Criteria != criteria;

                if (decidesDifferently)
                {
                    settings.Rules = stored;
                    settings.RulesVersion++;
                    settings.Inputs.RemoveAll(i => !inputs.Contains(i.CorpusId));
                    settings.Inputs.AddRange(inputs.Except(settings.Inputs.Select(i => i.CorpusId))
                        .Select(id => new SelectionInput { SourceId = settings.SourceId, CorpusId = id }));
                }

                if (describesDifferently)
                {
                    settings.Criteria = criteria!;
                    settings.CriteriaVersion++;
                }

                await db.SaveChangesAsync(ct);
                queueRefresh = decidesDifferently;
            }
            finally
            {
                CorpusConfiguration.Naming.Release();
            }
        }

        // Not cancellable: the change is saved, the job is what applies it, and the answer says that it was saved.
        if (queueRefresh) await queue.EnqueueAsync(corpus.Id, JobKind.Refresh, ct: CancellationToken.None);
        return await ViewAsync(corpus, CancellationToken.None);
    }

    public async Task<ConfigOutcome<SelectionView>> ViewAsync(Corpus corpus, CancellationToken ct)
    {
        if (await SettingsAsync(corpus, ct) is not { } settings) return NotCurated(corpus);

        var names = await InputNamesAsync(settings, ct);
        var documents = await DocumentsAsync(settings, names, ct);
        var included = documents.Where(d => d.Verdict == Verdict.Include).ToDictionary(d => d.Path, StringComparer.Ordinal);
        var statuses = await StatusesAsync(settings.SourceId, ct);

        int Count(Verdict? verdict) => documents.Count(d => d.Verdict == verdict);

        return new SelectionView(
            [.. names.Values.Order(StringComparer.OrdinalIgnoreCase)],
            settings.Criteria,
            [.. SelectionRules.Read(settings.Rules).Select(r => r with { Inputs = r.Inputs?.Select(id => names.GetValueOrDefault(id, id)).ToList() })],
            new SelectionCounts(Count(Verdict.Include), Count(Verdict.Exclude), Count(Verdict.Review),
                Count(Verdict.NeedsPerson), Count(null)),
            documents.Count(d => d.Changed),
            included.Values.Count(d => d.IndexStatus is null or FileStatus.Pending),
            statuses.Count(s => s.Value == FileStatus.Indexed && !included.ContainsKey(s.Key)));
    }

    public async Task<ConfigOutcome<SelectionDocumentPage>> ListAsync(
        Corpus corpus, SelectionFilter filter, int offset, int limit, CancellationToken ct)
    {
        if (await SettingsAsync(corpus, ct) is not { } settings) return NotCurated(corpus);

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

        var matching = (await DocumentsAsync(settings, await InputNamesAsync(settings, ct), ct))
            .Where(d => (!undecided || d.Verdict is null)
                        && (verdict is null || d.Verdict == verdict)
                        && (string.IsNullOrEmpty(filter.Method) || string.Equals(d.Method, filter.Method, StringComparison.OrdinalIgnoreCase))
                        && (string.IsNullOrEmpty(filter.Input) || d.Inputs.Contains(filter.Input, StringComparer.OrdinalIgnoreCase))
                        && (string.IsNullOrWhiteSpace(filter.Text) || d.Path.Contains(filter.Text.Trim(), StringComparison.OrdinalIgnoreCase)
                            || d.Title.Contains(filter.Text.Trim(), StringComparison.OrdinalIgnoreCase))
                        && (!filter.Changed || d.Changed))
            .OrderBy(d => d.Verdict switch
            {
                // What waits for someone first, then what is in, then what is out, which is usually most of the list.
                Verdict.NeedsPerson or Verdict.Review => 0,
                null => 1,
                Verdict.Include => 2,
                _ => 3,
            })
            .ThenBy(d => d.Path, StringComparer.Ordinal)
            .ToList();

        return new SelectionDocumentPage(matching.Count,
            [.. matching.Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, MaxPage))]);
    }

    public async Task<ConfigOutcome<IReadOnlyList<SelectionHistoryEntry>>> HistoryAsync(
        Corpus corpus, string path, CancellationToken ct)
    {
        if (await SettingsAsync(corpus, ct) is not { } settings) return NotCurated(corpus);

        return new ConfigOutcome<IReadOnlyList<SelectionHistoryEntry>>(
            [.. (await record.HistoryAsync(settings.SourceId, path, ct))
                .Select(d => new SelectionHistoryEntry(d.Verdict, d.Method, d.ActorName, d.Reason, d.DecidedUtc))], null);
    }

    /// <summary>
    /// Records a verdict given by <paramref name="actor"/>, the administrator or an admin key, on some documents. The
    /// index follows at the next refresh.
    /// </summary>
    public async Task<ConfigOutcome<SelectionView>> DecideAsync(
        Corpus corpus, SelectionDecisionRequest body, Principal actor, CancellationToken ct)
    {
        if (await SettingsAsync(corpus, ct) is not { } settings) return NotCurated(corpus);

        var paths = body.Paths?.Distinct(StringComparer.Ordinal).ToList() ?? [];
        if (paths.Count is 0 or > MaxPathsPerDecision || paths.Any(string.IsNullOrWhiteSpace))
            return new ConfigRefusal("Choose some documents",
                $"Send the paths of 1 to {MaxPathsPerDecision:N0} documents.", 400);

        // Withdrawing has its own field, so a request that leaves out or misspells the verdict does not undo one.
        if (body.Verdict is null != body.Withdraw || body.Verdict is { } given && !Enum.IsDefined(given))
            return new ConfigRefusal("Choose a verdict",
                "Send verdict as include, exclude, review or needsPerson, or send withdraw as true to take back the one given before.", 400);

        var reason = string.IsNullOrWhiteSpace(body.Reason) ? null : body.Reason.Trim();
        if (reason?.Length > MaxReasonLength)
            return new ConfigRefusal("Reason too long", $"A reason can be at most {MaxReasonLength} characters.", 400);

        var documents = (await inventory.ListAsync(settings.SourceId, ct)).ToDictionary(d => d.Path, StringComparer.Ordinal);
        if (paths.FirstOrDefault(p => !documents.ContainsKey(p)) is { } missing)
            return new ConfigRefusal("No such document",
                $"None of the corpora that '{corpus.Name}' takes documents from has one at '{missing}'. Nothing was saved.", 404);

        var now = DateTime.UtcNow;
        await record.AppendAsync(
            [.. paths.Select(p => new SelectionDecision
            {
                SourceId = settings.SourceId,
                Path = p,
                Sha256 = documents[p].Sha256,
                Verdict = body.Verdict,
                Method = DecisionMethods.Person,
                ActorId = actor.TokenId,
                ActorName = actor.Name,
                RulesVersion = settings.RulesVersion,
                CriteriaVersion = settings.CriteriaVersion,
                Reason = reason,
                DecidedUtc = now,
            })], ct);

        return await ViewAsync(corpus, CancellationToken.None);
    }

    /// <summary>What some inputs and rules would decide, from paths and titles alone. Saves nothing.</summary>
    public async Task<ConfigOutcome<SelectionPreview>> PreviewAsync(Corpus corpus, SelectionRequest body, CancellationToken ct)
    {
        var read = await ReadRequestAsync(corpus, body, ct);
        if (read.Refusal is { } refused) return refused;
        var (inputs, rules) = read.Value!;

        SelectionRules.TryCompile(rules, out var compiled, out _);

        var byRule = new int[rules.Count];
        var (total, noRule, needText) = (0, 0, 0);
        foreach (var document in await inventory.ListAsync(inputs, ct))
        {
            total++;
            switch (compiled!.Evaluate(new SelectableDocument(document.Path, document.Inputs, Text: null)))
            {
                case null: needText++; break;
                case { Rule: { } rule }: byRule[rule]++; break;
                default: noRule++; break;
            }
        }

        return new SelectionPreview(total, byRule, noRule, needText);
    }

    /// <summary>
    /// A space around an entry would be matched without being seen. A rule that needs one is a pattern, as \bAI\b.
    /// </summary>
    private static List<string>? Trimmed(IReadOnlyList<string>? entries) => entries?.Select(e => e?.Trim()!).ToList();

    private sealed record Parsed(IReadOnlySet<string> Inputs, IReadOnlyList<SelectionRule> Rules);

    /// <summary>The inputs and rules of a request with corpora as ids, or why they cannot be used.</summary>
    private async Task<ConfigOutcome<Parsed>> ReadRequestAsync(Corpus corpus, SelectionRequest body, CancellationToken ct)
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
                TextContains = Trimmed(rule.TextContains),
            });
        }

        return SelectionRules.TryCompile(rules, out _, out var problem)
            ? new Parsed(inputs, rules)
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

    private Task<SelectionSettings?> SettingsAsync(Corpus corpus, CancellationToken ct) =>
        db.Selections.AsNoTracking().Include(s => s.Inputs).FirstOrDefaultAsync(s => s.Source!.CorpusId == corpus.Id, ct);

    private async Task<IReadOnlyList<SelectionRule>> SavedRulesAsync(Corpus corpus, CancellationToken ct) =>
        await SettingsAsync(corpus, ct) is { } settings ? SelectionRules.Read(settings.Rules) : [];

    private static ConfigRefusal NotCurated(Corpus corpus) =>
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

    private async Task<List<SelectionDocument>> DocumentsAsync(
        SelectionSettings settings, Dictionary<string, string> names, CancellationToken ct)
    {
        var documents = await inventory.ListAsync(settings.SourceId, ct);
        var decisions = await record.ReadAsync(settings.SourceId, ct);
        var statuses = await StatusesAsync(settings.SourceId, ct);

        return [.. documents.Select(d =>
        {
            var standing = decisions.GetValueOrDefault(d.Path)?.Standing;
            return new SelectionDocument(
                d.Path, DocumentTitle.For(d.Path), [.. d.Inputs.Select(id => names.GetValueOrDefault(id, id))], d.SizeBytes,
                standing?.Verdict, standing?.Method, standing?.ActorName, standing?.Reason, standing?.DecidedUtc,
                // A rule's verdict is worked out again when the file changes, so only a reviewer's can be out of date.
                standing is { Method: not DecisionMethods.Rule, Sha256: { } decided } && d.Sha256 is { } now && decided != now,
                statuses.TryGetValue(d.Path, out var status) ? status : null);
        })];
    }
}
