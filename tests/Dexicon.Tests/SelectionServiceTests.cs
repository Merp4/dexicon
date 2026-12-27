using Dexicon.Api;
using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Core.Documents;
using Dexicon.Core.Indexing;
using Dexicon.Core.Selection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dexicon.Tests;

/// <summary>Setting up a curated corpus and deciding on its documents, as the API does it.</summary>
[Collection(nameof(AttachmentLockCollection))]
public sealed class SelectionServiceTests : IAsyncDisposable
{
    private IndexingHarness _harness = null!;

    private static readonly Principal Admin = new("key-1", "reviewer", new HashSet<string> { Scopes.Admin });

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _harness.DisposeAsync();

    /// <summary>Empty corpora "picks" and "more", and "one" and "two" with a file each.</summary>
    private async Task<(CatalogDbContext Db, SelectionService Service)> StartAsync()
    {
        _harness = await IndexingHarness.StartAsync();
        var db = _harness.NewContext();
        foreach (var id in new[] { "picks", "more" })
            db.Corpora.Add(new Corpus { Id = $"id-{id}", Name = id, CreatedUtc = DateTime.UtcNow });
        foreach (var id in new[] { "one", "two" })
            db.Corpora.Add(new Corpus
            {
                Id = $"id-{id}",
                Name = id,
                CreatedUtc = DateTime.UtcNow,
                Sources =
                [
                    new Source
                    {
                        Id = $"files-{id}", CorpusId = $"id-{id}", RootPath = id, CreatedUtc = DateTime.UtcNow,
                        Files = [new IndexedFile { Id = $"file-{id}", SourceId = $"files-{id}", RelativePath = "book.pdf", SizeBytes = 5 }],
                    },
                ],
            });
        await db.SaveChangesAsync();

        var queue = new IndexJobQueue(db, new WorkScheduler(_harness.Settings), NullLogger<IndexJobQueue>.Instance);
        return (db, _harness.NewSelectionService(db, queue));
    }

    private static Task<Corpus> CorpusAsync(CatalogDbContext db, string name) =>
        db.Corpora.SingleAsync(c => c.Name == name, Ct);

    private static readonly SelectionRule[] OnlyOne = [new(Verdict.Include, Inputs: ["one"])];

    [Fact]
    public async Task SavingMakesAnEmptyCorpusACuratedOneAndQueuesARefresh()
    {
        var (db, service) = await StartAsync();
        await using var _ = db;

        var saved = await service.SaveAsync(await CorpusAsync(db, "picks"), new(["one", "two"], " Databases ", OnlyOne), Ct);

        Assert.Null(saved.Refusal);
        Assert.Equal(["one", "two"], saved.Value!.Inputs);
        Assert.Equal("Databases", saved.Value.Criteria);
        Assert.Equal(["one"], Assert.Single(saved.Value.Rules).Inputs!);
        Assert.Equal(2, saved.Value.Counts.Undecided);
        Assert.Equal(1, await db.Jobs.CountAsync(j => j.CorpusId == "id-picks", Ct));
        Assert.Equal(SourceKind.Selection, (await db.Sources.SingleAsync(s => s.CorpusId == "id-picks", Ct)).Kind);
    }

    [Fact]
    public async Task OnlyAChangeToTheRulesOrInputsRunsThemAgain()
    {
        var (db, service) = await StartAsync();
        await using var _ = db;
        var picks = await CorpusAsync(db, "picks");
        await service.SaveAsync(picks, new(["one", "two"], "Databases", OnlyOne), Ct);
        var before = await db.Selections.AsNoTracking().SingleAsync(Ct);
        await db.Jobs.ExecuteDeleteAsync(Ct);

        await service.SaveAsync(picks, new(["two", "one"], "Databases", OnlyOne), Ct);
        var same = await db.Selections.AsNoTracking().SingleAsync(Ct);
        Assert.Empty(await db.Jobs.AsNoTracking().ToListAsync(Ct));

        // The refresh compares the documents with the new description.
        await service.SaveAsync(picks, new(["one", "two"], "Storage engines", OnlyOne), Ct);
        Assert.Single(await db.Jobs.AsNoTracking().ToListAsync(Ct));
        var reworded = await db.Selections.AsNoTracking().SingleAsync(Ct);
        await service.SaveAsync(picks, new(["one"], "Storage engines", OnlyOne), Ct);
        var narrowed = await db.Selections.AsNoTracking().Include(s => s.Inputs).SingleAsync(Ct);

        Assert.Equal((before.RulesVersion, before.CriteriaVersion), (same.RulesVersion, same.CriteriaVersion));
        Assert.Equal((before.RulesVersion, before.CriteriaVersion + 1), (reworded.RulesVersion, reworded.CriteriaVersion));
        Assert.Equal(before.RulesVersion + 1, narrowed.RulesVersion);
        Assert.Equal("id-one", Assert.Single(narrowed.Inputs).CorpusId);
    }

    [Fact]
    public async Task CorporaThatWouldReadEachOtherAreRefused()
    {
        var (db, service) = await StartAsync();
        await using var _ = db;
        var (picks, more) = (await CorpusAsync(db, "picks"), await CorpusAsync(db, "more"));

        Assert.Equal(409, (await service.SaveAsync(picks, new(["picks"]), Ct)).Refusal!.Status);

        Assert.Null((await service.SaveAsync(picks, new(["one"]), Ct)).Refusal);
        Assert.Null((await service.SaveAsync(more, new(["picks"]), Ct)).Refusal);
        Assert.Equal(409, (await service.SaveAsync(picks, new(["one", "more"]), Ct)).Refusal!.Status);
    }

    [Fact]
    public async Task ACorpusOrInputRemovedWhileTheRequestWaitsIsRefused()
    {
        var (db, service) = await StartAsync();
        await using var _ = db;
        var (picks, more) = (await CorpusAsync(db, "picks"), await CorpusAsync(db, "more"));

        await CorpusConfiguration.Naming.WaitAsync(Ct);
        Task<ConfigOutcome<SelectionView>> gone;
        try
        {
            gone = service.SaveAsync(picks, new(["one"]), Ct);
            await using var other = _harness.NewContext();
            await other.Corpora.Where(c => c.Id == "id-picks" || c.Id == "id-two").ExecuteDeleteAsync(Ct);
        }
        finally
        {
            CorpusConfiguration.Naming.Release();
        }

        Assert.Equal(404, (await gone).Refusal!.Status);
        Assert.Equal(404, (await service.SaveAsync(more, new(["two"]), Ct)).Refusal!.Status);
    }

    [Fact]
    public async Task ACorpusThatGainsAnUploadWhileTheRequestWaitsIsRefused()
    {
        var (db, service) = await StartAsync();
        await using var _ = db;
        var picks = await CorpusAsync(db, "picks");

        Task<ConfigOutcome<SelectionView>> saving;
        using (await DocumentService.HoldAttachmentsAsync(Ct))
        {
            saving = service.SaveAsync(picks, new(["one"]), Ct);
            await using var other = _harness.NewContext();
            other.Sources.Add(new Source { Id = "upload", CorpusId = picks.Id, Kind = SourceKind.Upload, CreatedUtc = DateTime.UtcNow });
            await other.SaveChangesAsync(Ct);
        }

        Assert.Equal(409, (await saving).Refusal!.Status);
        Assert.Equal(1, await db.Sources.CountAsync(s => s.CorpusId == picks.Id, Ct));
    }

    [Fact]
    public async Task SpaceAroundAnEntryIsNotPartOfIt()
    {
        var (db, service) = await StartAsync();
        await using var _ = db;

        var saved = await service.SaveAsync(await CorpusAsync(db, "picks"),
            new(["one"], null, [new(Verdict.Include, Paths: [" *.pdf"], TitleContains: ["sql "], TextContains: [" join "])]), Ct);

        var rule = Assert.Single(saved.Value!.Rules);
        Assert.Equal(["*.pdf", "sql", "join"], [.. rule.Paths!, .. rule.TitleContains!, .. rule.TextContains!]);
    }

    [Fact]
    public async Task RulesAndDescriptionLeftOutStayAsTheyAre()
    {
        var (db, service) = await StartAsync();
        await using var _ = db;
        var picks = await CorpusAsync(db, "picks");
        await service.SaveAsync(picks, new(["one"], "Databases", OnlyOne), Ct);

        var inputs = (await service.SaveAsync(picks, new(["one", "two"]), Ct)).Value!;
        Assert.Equal("Databases", inputs.Criteria);
        Assert.Single(inputs.Rules);

        var cleared = (await service.SaveAsync(picks, new(["one", "two"], "", []), Ct)).Value!;
        Assert.Equal("", cleared.Criteria);
        Assert.Empty(cleared.Rules);
    }

    [Fact]
    public async Task ACorpusWithItsOwnFoldersIsRefused()
    {
        var (db, service) = await StartAsync();
        await using var _ = db;

        var refused = await service.SaveAsync(await CorpusAsync(db, "one"), new(["two"]), Ct);

        Assert.Equal(409, refused.Refusal!.Status);
        Assert.False(await db.Selections.AnyAsync(Ct));
    }

    [Fact]
    public async Task ARequestThatCannotBeUsedChangesNothing()
    {
        var (db, service) = await StartAsync();
        await using var _ = db;
        var picks = await CorpusAsync(db, "picks");

        Assert.Equal(400, (await service.SaveAsync(picks, new(null), Ct)).Refusal!.Status);
        Assert.Equal(404, (await service.SaveAsync(picks, new(["absent"]), Ct)).Refusal!.Status);
        Assert.Equal(400, (await service.SaveAsync(picks, new([null!]), Ct)).Refusal!.Status);
        Assert.Equal(400, (await service.SaveAsync(picks, new(["one"], null, [null!]), Ct)).Refusal!.Status);
        Assert.Equal(400, (await service.SaveAsync(picks, new(["one"], null, [new(Verdict.Include, Inputs: [null!])]), Ct)).Refusal!.Status);
        Assert.Equal(400, (await service.SaveAsync(picks, new(["two"], null, OnlyOne), Ct)).Refusal!.Status);
        Assert.Equal(400, (await service.SaveAsync(picks, new(["one"], null, [new(Verdict.Include, TextPattern: "(")]), Ct)).Refusal!.Status);
        Assert.Equal(400, (await service.SaveAsync(picks, new(["one"], new string('x', 2001)), Ct)).Refusal!.Status);
        Assert.False(await db.Sources.AnyAsync(s => s.CorpusId == "id-picks", Ct));
    }

    [Fact]
    public async Task APersonsVerdictIsRecordedAndCanBeWithdrawn()
    {
        var (db, service) = await StartAsync();
        await using var _ = db;
        var picks = await CorpusAsync(db, "picks");
        await service.SaveAsync(picks, new(["one", "two"]), Ct);

        var decided = await service.DecideAsync(picks, new(["one/book.pdf"], Verdict.Include, Reason: " Covers it "), Admin, Ct);
        Assert.Equal((1, 1), (decided.Value!.Counts.Include, decided.Value.ToAdd));

        var listed = await _harness.NewReview(db).ListAsync(picks, new(Verdict: "include"), SelectionOrder.Closest, 0, 50, Ct);
        var document = Assert.Single(listed.Value!.Documents);
        Assert.Equal(("one/book.pdf", "book", "person", "reviewer", "Covers it"),
            (document.Path, document.Title, document.Method, document.ActorName, document.Reason));

        var withdrawn = await service.DecideAsync(picks, new(["one/book.pdf"], Withdraw: true), Admin, Ct);
        Assert.Equal((0, 2), (withdrawn.Value!.Counts.Include, withdrawn.Value.Counts.Undecided));

        var history = (await _harness.NewReview(db).HistoryAsync(picks, "one/book.pdf", Ct)).Value!;
        Assert.Equal([null, Verdict.Include], history.Select(h => h.Verdict));
    }

    [Fact]
    public async Task ADecisionThatCannotBeUsedSavesNothing()
    {
        var (db, service) = await StartAsync();
        await using var _ = db;
        var picks = await CorpusAsync(db, "picks");
        await service.SaveAsync(picks, new(["one"]), Ct);

        Assert.Equal(400, (await service.DecideAsync(picks, new(["one/book.pdf"]), Admin, Ct)).Refusal!.Status);
        Assert.Equal(400, (await service.DecideAsync(picks, new(["one/book.pdf"], Verdict.Include, Withdraw: true), Admin, Ct)).Refusal!.Status);
        Assert.Equal(400, (await service.DecideAsync(picks, new([], Verdict.Include), Admin, Ct)).Refusal!.Status);
        Assert.Equal(400, (await service.DecideAsync(picks, new([null!], Verdict.Include), Admin, Ct)).Refusal!.Status);
        Assert.Equal(404, (await service.DecideAsync(picks, new(["one/book.pdf", "two/book.pdf"], Verdict.Include), Admin, Ct)).Refusal!.Status);
        Assert.Equal(404, (await service.DecideAsync(await CorpusAsync(db, "one"), new(["one/book.pdf"], Verdict.Include), Admin, Ct)).Refusal!.Status);
        Assert.False(await db.SelectionDecisions.AnyAsync(Ct));
    }

    [Fact]
    public async Task AFileThatChangedSinceAPersonDecidedIsMarked()
    {
        var (db, service) = await StartAsync();
        await using var _ = db;
        var picks = await CorpusAsync(db, "picks");
        db.ChunkSets.Add(new ChunkSet
        {
            Id = "set",
            CorpusId = "id-one",
            Name = "default",
            EmbeddingModel = "m",
            EmbeddingDimensions = 1,
            CollectionName = "c",
            BoundaryMode = "blank-line",
            IsDefault = true,
            CreatedUtc = DateTime.UtcNow,
        });
        var state = new FileChunkState { FileId = "file-one", ChunkSetId = "set", SourceSha256 = "before", Status = FileStatus.Indexed };
        db.FileChunkStates.Add(state);
        await db.SaveChangesAsync(Ct);
        await service.SaveAsync(picks, new(["one"]), Ct);
        await service.DecideAsync(picks, new(["one/book.pdf"], Verdict.Include), Admin, Ct);
        Assert.Equal(0, (await _harness.NewReview(db).ViewAsync(picks, Ct)).Value!.Changed);

        state.SourceSha256 = "after";
        await db.SaveChangesAsync(Ct);

        Assert.Equal(1, (await _harness.NewReview(db).ViewAsync(picks, Ct)).Value!.Changed);
        Assert.Equal(1, (await _harness.NewReview(db).ListAsync(picks, new(Changed: true), SelectionOrder.Closest, 0, 50, Ct)).Value!.Total);

        // Left to a rule, the document is not marked: the next refresh judges the new content by itself.
        await service.DecideAsync(picks, new(["one/book.pdf"], Withdraw: true), Admin, Ct);
        var settings = await db.Selections.AsNoTracking().SingleAsync(Ct);
        await new SelectionRecord(db).AppendAsync(
        [
            new SelectionDecision
            {
                SourceId = settings.SourceId, Path = "one/book.pdf", Sha256 = "before", Verdict = Verdict.Include,
                Method = DecisionMethods.Rule, DecidedUtc = DateTime.UtcNow,
            },
        ], Ct);
        Assert.Equal((1, 0), ((await _harness.NewReview(db).ViewAsync(picks, Ct)).Value!.Counts.Include, (await _harness.NewReview(db).ViewAsync(picks, Ct)).Value!.Changed));
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData(FileStatus.Pending, 1)]
    [InlineData(FileStatus.Indexed, 0)]
    [InlineData(FileStatus.Empty, 0)]
    [InlineData(FileStatus.Failed, 0)]
    public async Task OnlyADocumentNoRefreshHasReachedIsWaitingToBeAdded(FileStatus? status, int toAdd)
    {
        var (db, service) = await StartAsync();
        await using var _ = db;
        var picks = await CorpusAsync(db, "picks");
        await service.SaveAsync(picks, new(["one"]), Ct);
        await service.DecideAsync(picks, new(["one/book.pdf"], Verdict.Include), Admin, Ct);
        if (status is { } reached)
        {
            db.ChunkSets.Add(new ChunkSet
            {
                Id = "picked",
                CorpusId = "id-picks",
                Name = "default",
                EmbeddingModel = "m",
                EmbeddingDimensions = 1,
                CollectionName = "c",
                BoundaryMode = "blank-line",
                IsDefault = true,
                CreatedUtc = DateTime.UtcNow,
            });
            var source = await db.Sources.SingleAsync(s => s.CorpusId == "id-picks", Ct);
            db.Files.Add(new IndexedFile { Id = "copy", SourceId = source.Id, RelativePath = "one/book.pdf", SizeBytes = 5 });
            db.FileChunkStates.Add(new FileChunkState { FileId = "copy", ChunkSetId = "picked", Status = reached });
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(toAdd, (await _harness.NewReview(db).ViewAsync(picks, Ct)).Value!.ToAdd);
        Assert.Equal(status, Assert.Single((await _harness.NewReview(db).ListAsync(picks, new(), SelectionOrder.Closest, 0, 50, Ct)).Value!.Documents).IndexStatus);
    }

    [Fact]
    public async Task APreviewCountsWhatEachRuleDecidesAndSavesNothing()
    {
        var (db, service) = await StartAsync();
        await using var _ = db;
        var picks = await CorpusAsync(db, "picks");

        var preview = await _harness.NewPreviewer(db).PreviewAsync(picks, new(["one", "two"], null, OnlyOne), Ct);
        var needsText = await _harness.NewPreviewer(db).PreviewAsync(picks, new(["one", "two"], null, [new(Verdict.Include, TextContains: ["x"])]), Ct);

        Assert.Equal((2, 1, 1, 0), (preview.Value!.Documents, Assert.Single(preview.Value.Rules).Count, preview.Value.NoRule.Count, preview.Value.Unread));
        Assert.Equal(new SelectionPreviewDocument("one/book.pdf", "book"), Assert.Single(preview.Value.Rules[0].Documents));
        Assert.Equal("two/book.pdf", Assert.Single(preview.Value.NoRule.Documents).Path);
        // Neither file is on disk.
        Assert.Equal((2, 0), (needsText.Value!.Unread, needsText.Value.NoRule.Count));
        Assert.False(await db.Selections.AnyAsync(Ct));
    }

    [Fact]
    public async Task TheListIsNarrowedAndPaged()
    {
        var (db, service) = await StartAsync();
        await using var _ = db;
        var picks = await CorpusAsync(db, "picks");
        await service.SaveAsync(picks, new(["one", "two"]), Ct);

        var second = (await _harness.NewReview(db).ListAsync(picks, new(), SelectionOrder.Closest, 1, 1, Ct)).Value!;
        Assert.Equal((2, "two/book.pdf"), (second.Total, Assert.Single(second.Documents).Path));
        Assert.Equal(1, (await _harness.NewReview(db).ListAsync(picks, new(Input: "ONE"), SelectionOrder.Closest, 0, 50, Ct)).Value!.Total);
        Assert.Equal(1, (await _harness.NewReview(db).ListAsync(picks, new(Text: "TWO/"), SelectionOrder.Closest, 0, 50, Ct)).Value!.Total);
        Assert.Equal(2, (await _harness.NewReview(db).ListAsync(picks, new(Verdict: "undecided"), SelectionOrder.Closest, 0, 50, Ct)).Value!.Total);
        Assert.Equal(400, (await _harness.NewReview(db).ListAsync(picks, new(Verdict: "1"), SelectionOrder.Closest, 0, 50, Ct)).Refusal!.Status);

        await service.DecideAsync(picks, new(["one/book.pdf"], Verdict.Exclude), Admin, Ct);
        await service.DecideAsync(picks, new(["two/book.pdf"], Verdict.Review), Admin, Ct);
        var ordered = (await _harness.NewReview(db).ListAsync(picks, new(), SelectionOrder.Closest, 0, 50, Ct)).Value!.Documents;
        Assert.Equal(["two/book.pdf", "one/book.pdf"], ordered.Select(d => d.Path));
    }
}
