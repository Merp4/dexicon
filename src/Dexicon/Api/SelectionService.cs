using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Core.Documents;
using Dexicon.Core.Indexing;
using Dexicon.Core.Selection;
using Microsoft.EntityFrameworkCore;

namespace Dexicon.Api;

/// <summary>
/// Sets up a curated corpus and records what people decide about its documents. The choosing is in
/// <c>Dexicon.Core.Selection</c>, and what a reviewer is shown is in <see cref="SelectionReview"/>.
/// </summary>
public sealed class SelectionService(
    CatalogDbContext db, SelectionRequestReader requests, SelectionInventory inventory, SelectionRecord record,
    SelectionReview review, IndexJobQueue queue)
{
    public const int MaxCriteriaLength = 2000;
    public const int MaxReasonLength = 300;
    public const int MaxPathsPerDecision = 1000;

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

                var read = await requests.ReadAsync(corpus, body, ct);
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
                // A new description is compared with the documents by the refresh.
                queueRefresh = decidesDifferently || describesDifferently;
            }
            finally
            {
                CorpusConfiguration.Naming.Release();
            }
        }

        // Not cancellable: the change is saved, the job is what applies it, and the answer says that it was saved.
        if (queueRefresh) await queue.EnqueueAsync(corpus.Id, JobKind.Refresh, ct: CancellationToken.None);
        return await review.ViewAsync(corpus, CancellationToken.None);
    }

    /// <summary>
    /// Records a verdict given by <paramref name="actor"/>, the administrator or an admin key, on some documents. The
    /// index follows at the next refresh.
    /// </summary>
    public async Task<ConfigOutcome<SelectionView>> DecideAsync(
        Corpus corpus, SelectionDecisionRequest body, Principal actor, CancellationToken ct)
    {
        if (await db.Selections.AsNoTracking().FirstOrDefaultAsync(s => s.Source!.CorpusId == corpus.Id, ct) is not { } settings)
            return SelectionReview.NotCurated(corpus);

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

        return await review.ViewAsync(corpus, CancellationToken.None);
    }
}
