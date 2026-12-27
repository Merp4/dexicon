using Dexicon.Api;
using Dexicon.Core.Catalog;
using Dexicon.Core.Embedding;
using Dexicon.Core.Extraction;
using Dexicon.Core.Selection;
using Microsoft.EntityFrameworkCore;

namespace Dexicon.Tests;

/// <summary>
/// What a reviewer of a curated corpus is shown after a refresh: the order by closeness to the topic, the
/// suggestions, which rule matched, and part of each document. The model is a stand-in that counts a word.
/// </summary>
public sealed class CuratedCorpusReviewTests : IAsyncDisposable
{
    private IndexingHarness _harness = null!;
    private readonly WordCountingEmbedder _embedder = new();

    public ValueTask DisposeAsync() => _harness?.DisposeAsync() ?? default;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A vector that points further along the first axis the more often a text says "database".</summary>
    private sealed class WordCountingEmbedder : IEmbeddingService
    {
        private readonly IndexingHarness.FixedEmbedder _rest = new();

        public List<string> Documents { get; } = [];
        public List<string> Topics { get; } = [];
        public List<string> Models { get; } = [];
        public bool Down { get; set; }
        public bool ProviderRemoved { get; set; }
        public bool Hangs { get; set; }
        public int? LongestInput { get; set; }

        /// <summary>How many more batches of documents are answered before the model goes away, or null for all.</summary>
        public int? BatchesLeft { get; set; }

        public Task<IReadOnlyList<float[]>> EmbedAsync(EmbeddingTarget target, EmbedPurpose purpose,
            IReadOnlyList<string> inputs, string? source = null, string? title = null, CancellationToken ct = default)
        {
            if (source is not ("selection documents" or "selection topic"))
                return _rest.EmbedAsync(target, purpose, inputs, source, title, ct);

            if (Hangs) return NeverAsync(ct);
            if (Down) throw new EmbeddingUnavailableException("The model is away.");
            if (ProviderRemoved) throw new UnknownEmbeddingProviderException("gone", []);
            Models.Add(target.Model);
            if (inputs.Any(i => i.Length > LongestInput)) throw new EmbeddingInputTooLongException("Too long.");
            if (purpose != EmbedPurpose.Query && BatchesLeft-- == 0) throw new EmbeddingUnavailableException("The model is away.");
            (purpose == EmbedPurpose.Query ? Topics : Documents).AddRange(inputs);
            return Task.FromResult<IReadOnlyList<float[]>>(
                [.. inputs.Select(i => new[] { WordList.Of(["database"]).Find(i).Count(), 1f })]);
        }

        private static async Task<IReadOnlyList<float[]>> NeverAsync(CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return [];
        }

        public Task<int?> CountTokensAsync(EmbeddingTarget target, string text, CancellationToken ct = default) => _rest.CountTokensAsync(target, text, ct);
        public Task<int> ProbeDimensionsAsync(EmbeddingTarget target, CancellationToken ct = default) => _rest.ProbeDimensionsAsync(target, ct);
        public int KnownDimensions(EmbeddingTarget target) => _rest.KnownDimensions(target);
    }

    /// <summary>A curated corpus "Databases" over a folder with these files, refreshed once.</summary>
    private async Task StartAsync(string criteria, SelectionRule[] rules, params (string Name, string Text)[] files)
    {
        _harness = await IndexingHarness.StartAsync("shelf");
        _harness.Embedder = _embedder;
        await _harness.SeedCorpusAsync(SourceKind.Selection, sets: 2);

        await using (var db = _harness.NewContext())
        {
            // A set that search does not use, which the documents are not compared for.
            await db.ChunkSets.Where(s => !s.IsDefault).ExecuteUpdateAsync(u => u.SetProperty(s => s.EmbeddingModel, "other-model"), Ct);
            db.Corpora.Add(new Corpus
            {
                Id = "one-id",
                Name = "one",
                CreatedUtc = DateTime.UtcNow,
                Sources = [new Source { Id = "files", CorpusId = "one-id", RootPath = "shelf", CreatedUtc = DateTime.UtcNow }],
            });
            db.Selections.Add(new SelectionSettings
            {
                SourceId = IndexingHarness.SourceId,
                Criteria = criteria,
                Rules = SelectionRules.Store(rules),
                Inputs = [new SelectionInput { SourceId = IndexingHarness.SourceId, CorpusId = "one-id" }],
            });
            foreach (var (name, text) in files) await AddAsync(db, name, text);
            await db.SaveChangesAsync(Ct);
        }

        await RefreshAsync();
    }

    private Task<IndexJob> RefreshAsync() => _harness.RunIndexAsync();

    private async Task AddAsync(CatalogDbContext db, string name, string text)
    {
        await File.WriteAllTextAsync(Path.Combine(_harness.SourceDirectories[0], name), text, Ct);
        db.Files.Add(new IndexedFile { Id = name, SourceId = "files", RelativePath = name, SizeBytes = text.Length });
    }

    private async Task<T> AskAsync<T>(Func<SelectionReview, Corpus, Task<ConfigOutcome<T>>> ask)
    {
        await using var db = _harness.NewContext();
        var picks = await db.Corpora.SingleAsync(c => c.Id == IndexingHarness.CorpusId, Ct);
        var answer = await ask(_harness.NewReview(db), picks);
        Assert.Null(answer.Refusal);
        return answer.Value!;
    }

    private async Task<string[]> ListAsync(SelectionFilter? filter = null, SelectionOrder order = SelectionOrder.Closest) =>
        [.. (await AskAsync((review, picks) => review.ListAsync(picks, filter ?? new(), order, 0, 50, Ct))).Documents.Select(d => d.Path["shelf/".Length..])];

    private Task<SelectionView> ViewAsync() => AskAsync((review, picks) => review.ViewAsync(picks, Ct));

    private async Task SetTopicAsync(string criteria)
    {
        await using var db = _harness.NewContext();
        await db.Selections.ExecuteUpdateAsync(u => u.SetProperty(s => s.Criteria, criteria)
            .SetProperty(s => s.CriteriaVersion, s => s.CriteriaVersion + 1), Ct);
    }

    private static readonly (string, string)[] Shelf =
        [("a.txt", "Gardens"), ("b.txt", "A database"), ("c.txt", "A database of databases")];

    [Fact]
    public async Task DocumentsAreListedByHowCloseTheyAreToTheTopic()
    {
        await StartAsync("Database database database", [new(Verdict.Review)], Shelf);

        Assert.Equal(["c.txt", "b.txt", "a.txt"], await ListAsync());
        Assert.Equal(["a.txt", "b.txt", "c.txt"], await ListAsync(order: SelectionOrder.Furthest));
        Assert.Equal(["a.txt", "b.txt", "c.txt"], await ListAsync(order: SelectionOrder.Path));
        Assert.True((await ViewAsync()).Compared);
    }

    [Fact]
    public async Task WithoutATopicNothingIsComparedAndTheListIsInPathOrder()
    {
        await StartAsync("", [new(Verdict.Review)], Shelf);

        // The documents are embedded, so that a topic can be tried before it is saved, and have no order until one is.
        Assert.Equal((3, 0), (_embedder.Documents.Count, _embedder.Topics.Count));
        Assert.Equal(["a.txt", "b.txt", "c.txt"], await ListAsync());
        Assert.False((await ViewAsync()).Compared);
    }

    [Fact]
    public async Task ARefreshEmbedsOnlyWhatChanged()
    {
        await StartAsync("Database", [new(Verdict.Review)], Shelf);
        Assert.Equal((3, 1), (_embedder.Documents.Count, _embedder.Topics.Count));
        Assert.All(_embedder.Models, m => Assert.Equal(IndexingHarness.Model, m));

        await RefreshAsync();
        Assert.Equal((3, 1), (_embedder.Documents.Count, _embedder.Topics.Count));

        await SetTopicAsync("Gardens");
        await RefreshAsync();
        Assert.Equal((3, 2), (_embedder.Documents.Count, _embedder.Topics.Count));
        Assert.Equal(["a.txt", "b.txt", "c.txt"], await ListAsync());

        await using (var db = _harness.NewContext())
        {
            await db.Files.Where(f => f.Id == "b.txt").ExecuteDeleteAsync(Ct);
            await AddAsync(db, "d.txt", "A shed");
            await db.SaveChangesAsync(Ct);
        }

        await RefreshAsync();
        Assert.Equal(4, _embedder.Documents.Count);
        await using var after = _harness.NewContext();
        Assert.Equal(["shelf/a.txt", "shelf/c.txt", "shelf/d.txt"],
            await after.SelectionCloseness.Select(c => c.Path).OrderBy(p => p).ToArrayAsync(Ct));
    }

    [Fact]
    public async Task ADocumentIsEmbeddedAgainWhenItsContentOrTheTemplateChanges()
    {
        await StartAsync("Database", [new(Verdict.Review)], Shelf);
        await using (var db = _harness.NewContext())
        {
            db.ChunkSets.Add(new ChunkSet
            {
                Id = "one-set",
                CorpusId = "one-id",
                Name = "default",
                EmbeddingModel = IndexingHarness.Model,
                EmbeddingDimensions = 768,
                CollectionName = "other",
                ChunkSize = 256,
                BoundaryMode = "blank-line",
                IsDefault = true,
                CreatedUtc = DateTime.UtcNow,
            });
            db.FileChunkStates.Add(new FileChunkState
            {
                FileId = "a.txt",
                ChunkSetId = "one-set",
                Status = FileStatus.Indexed,
                IndexedUtc = DateTime.UtcNow,
                SourceSha256 = "new",
            });
            await db.SaveChangesAsync(Ct);
        }

        await RefreshAsync();
        Assert.Equal(["shelf/a.txt\nGardens"], _embedder.Documents[3..]);

        _harness.Profiles.Templates = ModelTemplates.Raw with { Document = "text: {text}" };
        await RefreshAsync();
        Assert.Equal(7, _embedder.Documents.Count);
        Assert.All(_embedder.Documents[4..], d => Assert.StartsWith("text: ", d));

        // A score of the earlier template cannot be compared with the others, so one that cannot be read has none.
        File.Delete(Path.Combine(_harness.SourceDirectories[0], "c.txt"));
        _harness.Profiles.Templates = ModelTemplates.Raw;
        await SetTopicAsync("Gardens");
        await RefreshAsync();
        await using var after = _harness.NewContext();
        Assert.Equal(["shelf/a.txt", "shelf/b.txt"], await after.SelectionCloseness.Select(c => c.Path).OrderBy(p => p).ToArrayAsync(Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScoresOfAnEarlierTemplateAreNotListedWithNewOnesWhenTheModelGoesAway(bool newTopic)
    {
        await StartAsync("Database", [new(Verdict.Review)], [.. Enumerable.Range(0, 70).Select(i => ($"{i:00}.txt", "A database"))]);
        Assert.Equal(70, await CountAsync());

        _harness.Profiles.Templates = ModelTemplates.Raw with { Document = "text: {text}" };
        if (newTopic) await SetTopicAsync("Databases");
        _embedder.BatchesLeft = 1;
        await RefreshAsync();
        Assert.Equal(64, await CountAsync());

        _embedder.BatchesLeft = null;
        await RefreshAsync();
        Assert.Equal(70, await CountAsync());

        async Task<int> CountAsync()
        {
            await using var db = _harness.NewContext();
            var settings = await db.Selections.AsNoTracking().SingleAsync(Ct);
            return (await _harness.NewCloseness(db).ReadAsync(settings, Ct)).Count;
        }
    }

    [Fact]
    public async Task ADecisionThatCouldNotBeSavedIsNotSavedAgainWithTheNextChange()
    {
        await StartAsync("", [new(Verdict.Review)], Shelf);
        await using var db = _harness.NewContext();

        await Assert.ThrowsAsync<DbUpdateException>(() => new SelectionRecord(db).AppendAsync([new SelectionDecision
        {
            SourceId = "no-such-source", Path = "shelf/a.txt", Verdict = Verdict.Include,
            Method = DecisionMethods.Person, DecidedUtc = DateTime.UtcNow,
        }], Ct));

        (await db.Corpora.SingleAsync(c => c.Id == "one-id", Ct)).Description = "Changed";
        Assert.Equal(1, await db.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task DocumentsThatWereNotComparedAreLastInEitherOrder()
    {
        await StartAsync("Database", [new(Verdict.Review)], [.. Shelf[1..]]);
        await using (var db = _harness.NewContext())
        {
            await AddAsync(db, "a.txt", "A database");
            await db.SaveChangesAsync(Ct);
        }

        _embedder.Down = true;
        await RefreshAsync();
        Assert.True((await ViewAsync()).Compared);
        Assert.Equal("a.txt", (await ListAsync())[^1]);
        Assert.Equal("a.txt", (await ListAsync(order: SelectionOrder.Furthest))[^1]);
    }

    [Fact]
    public async Task AClearedTopicLeavesNoOrder()
    {
        await StartAsync("Database", [new(Verdict.Review)], Shelf);
        await using (var db = _harness.NewContext())
            await db.Selections.ExecuteUpdateAsync(u => u.SetProperty(s => s.Criteria, string.Empty), Ct);

        Assert.False((await ViewAsync()).Compared);
        Assert.Equal(["a.txt", "b.txt", "c.txt"], await ListAsync());
    }

    [Theory]
    [InlineData(10, 5)]
    [InlineData(400, 20)]
    [InlineData(401, 21)]
    [InlineData(2398, 100)]
    public void OneInTwentyIsLookedAtForSuggestions(int documents, int expected) =>
        Assert.Equal(expected, SelectionReview.ClosestLookedAt(documents));

    [Theory]
    [InlineData(0)]
    [InlineData(51)]
    public async Task ExcerptsAreForOneToFiftyDocuments(int paths)
    {
        await StartAsync("", [new(Verdict.Review)], Shelf);
        await using var db = _harness.NewContext();
        var picks = await db.Corpora.SingleAsync(c => c.Id == IndexingHarness.CorpusId, Ct);

        var answer = await _harness.NewReview(db).ExcerptsAsync(picks, new([.. Enumerable.Range(0, paths).Select(i => $"{i}.txt")]), Ct);
        Assert.Equal(400, answer.Refusal!.Status);
    }

    [Fact]
    public async Task APreviewListsTheFirstHundred()
    {
        await StartAsync("", [new(Verdict.Review)], [.. Enumerable.Range(0, 101).Select(i => ($"{i:000}.txt", "Gardens"))]);
        await using var db = _harness.NewContext();
        var picks = await db.Corpora.SingleAsync(c => c.Id == IndexingHarness.CorpusId, Ct);

        var none = (await _harness.NewPreviewer(db).PreviewAsync(picks, new(["one"], null, []), Ct)).Value!.NoRule;
        Assert.Equal((101, 100, "shelf/099.txt"), (none.Count, none.Documents.Count, none.Documents[^1].Path));
    }

    [Fact]
    public async Task AProviderThatWasRemovedLeavesTheRefreshSucceeded()
    {
        _embedder.ProviderRemoved = true;
        await StartAsync("Database", [new(Verdict.Review)], Shelf);

        await using var db = _harness.NewContext();
        Assert.Equal(JobState.Succeeded, (await db.Jobs.SingleAsync(Ct)).State);
    }

    [Fact]
    public async Task AModelThatIsAwayLeavesTheRefreshSucceededAndIsAskedAgain()
    {
        _embedder.Down = true;
        await StartAsync("Database", [new(Verdict.Review)], Shelf);
        await using (var db = _harness.NewContext())
            Assert.Equal(JobState.Succeeded, (await db.Jobs.OrderByDescending(j => j.QueuedUtc).FirstAsync(Ct)).State);
        Assert.False((await ViewAsync()).Compared);

        _embedder.Down = false;
        await RefreshAsync();
        Assert.True((await ViewAsync()).Compared);
    }

    /// <summary>A document that cannot be read now is compared when it can be, and not by its title alone until it changes.</summary>
    [Fact]
    public async Task ADocumentThatCannotBeReadIsComparedByALaterRefresh()
    {
        await StartAsync("", [new(Verdict.Review)], Shelf);
        var file = Path.Combine(_harness.SourceDirectories[0], "c.txt");
        File.Move(file, file + "-away");
        // A new template has every document embedded again, which the missing one cannot be.
        _harness.Profiles.Templates = ModelTemplates.Raw with { Document = "text: {text}" };
        await SetTopicAsync("Database");
        await RefreshAsync();
        Assert.Equal(5, _embedder.Documents.Count);
        Assert.DoesNotContain("c.txt", (await ListAsync()).Take(2));
        Assert.Equal("c.txt", (await ListAsync())[^1]);

        File.Move(file + "-away", file);
        await RefreshAsync();
        Assert.Equal("text: shelf/c.txt\nA database of databases", _embedder.Documents[5]);
    }

    [Fact]
    public async Task ANewTopicHasNoOrderUntilDocumentsAreComparedWithIt()
    {
        await StartAsync("Database", [new(Verdict.Review)], Shelf);
        await SetTopicAsync("Gardens");

        var view = await ViewAsync();
        Assert.Equal((false, 0), (view.Compared, view.Suggested));
        Assert.Equal(["a.txt", "b.txt", "c.txt"], await ListAsync());

        await RefreshAsync();
        Assert.True((await ViewAsync()).Compared);
    }

    [Fact]
    public async Task ATextTheModelRefusesAsTooLongIsShortened()
    {
        _embedder.LongestInput = 60;
        await StartAsync("Database" + new string(' ', 200) + "x", [new(Verdict.Review)], ("a.txt", new string('x', 200)), ("b.txt", "A database"));

        Assert.Equal(["b.txt", "a.txt"], await ListAsync());
        Assert.Equal(2, _embedder.Documents.Count);
        Assert.Contains(_embedder.Documents, d => d.EndsWith("xxxxx", StringComparison.Ordinal));
        Assert.InRange(Assert.Single(_embedder.Topics).Length, 1, 60);
        Assert.All(_embedder.Documents, d => Assert.InRange(d.Length, 1, 60));
    }

    /// <summary>However small the corpus's chunks are: their size is in tokens and has no bearing on this.</summary>
    [Fact]
    public async Task TheFirst1800CharactersAreCompared()
    {
        await StartAsync("Database", [new(Verdict.Review)], ("long.txt", new string('x', 1799) + "yz"));

        await using var db = _harness.NewContext();
        Assert.InRange((await db.ChunkSets.SingleAsync(s => s.IsDefault, Ct)).ChunkSize, 1, 1000);
        Assert.Equal("shelf/long.txt\n" + new string('x', 1799) + "y", Assert.Single(_embedder.Documents));
    }

    /// <summary>A model with a place for a title gets it there, and another gets it as the first line of the text.</summary>
    [Theory]
    [InlineData("title: {title} | text: {text}", "title: shelf/b.txt | text: A database")]
    [InlineData("passage: {text}", "passage: shelf/b.txt\nA database")]
    public async Task ADocumentIsComparedWithItsTitle(string template, string expected)
    {
        await StartAsync("", [new(Verdict.Review)], Shelf);
        _harness.Profiles.Templates = new(template, "{text}", TemplateOrigin.BuiltIn);
        await SetTopicAsync("Database");
        await RefreshAsync();

        Assert.Contains(expected, _embedder.Documents);
    }

    [Fact]
    public async Task SuggestionsAreCloseDocumentsThatNoRuleAndNoPersonDecided()
    {
        await StartAsync("Database database",
            [new(Verdict.Exclude, TitleContains: ["old"]), new(Verdict.Include, TitleContains: ["b.txt"])],
            [.. Shelf, ("old.txt", "Database database"), .. Enumerable.Range(0, 6).Select(i => ($"z{i}.txt", "Gardens"))]);

        // The five closest are looked at: c, old and b, and two of the rest.
        var suggested = await ListAsync(new(Suggested: true));
        Assert.Equal("c.txt", suggested[0]);
        Assert.Equal(3, suggested.Length);
        Assert.DoesNotContain("old.txt", suggested);
        Assert.DoesNotContain("b.txt", suggested);
        Assert.Equal(3, (await ViewAsync()).Suggested);

        await using (var db = _harness.NewContext())
            await new SelectionRecord(db).AppendAsync([new SelectionDecision
            {
                SourceId = IndexingHarness.SourceId, Path = "shelf/c.txt", Verdict = Verdict.Exclude,
                Method = DecisionMethods.Person, DecidedUtc = DateTime.UtcNow,
            }], Ct);
        Assert.DoesNotContain("c.txt", await ListAsync(new(Suggested: true)));
    }

    [Fact]
    public async Task TheListIsNarrowedToWhatARuleMatchesUntilTheRulesChange()
    {
        await StartAsync("", [new(Verdict.Include, TextContains: ["database"]), new(Verdict.Review, TitleContains: ["zzz"])], Shelf);

        var view = await ViewAsync();
        Assert.Equal((2, 0, 1), (view.ByRule[0], view.ByRule[1], view.NoRule));
        Assert.Equal(["b.txt", "c.txt"], await ListAsync(new(Rule: "1")));
        Assert.Equal(["a.txt"], await ListAsync(new(Rule: "none")));
        await using var db = _harness.NewContext();
        var picks = await db.Corpora.SingleAsync(c => c.Id == IndexingHarness.CorpusId, Ct);
        Assert.Equal(400, (await _harness.NewReview(db).ListAsync(picks, new(Rule: "first"), SelectionOrder.Path, 0, 50, Ct)).Refusal!.Status);
        Assert.Equal([1], (await AskAsync((review, c) => review.HistoryAsync(c, "shelf/b.txt", Ct))).Select(h => h.Rule));

        // Until a refresh runs the new rules, the numbers belong to the old ones.
        await db.Selections.ExecuteUpdateAsync(u => u.SetProperty(s => s.RulesVersion, s => s.RulesVersion + 1), Ct);
        Assert.Empty(await ListAsync(new(Rule: "1")));
        Assert.Empty(await ListAsync(new(Rule: "none")));
        Assert.All((await AskAsync((review, c) => review.ListAsync(c, new(), SelectionOrder.Path, 0, 50, Ct))).Documents,
            d => Assert.Equal((null, false), (d.Rule, d.MatchesNoRule)));
        Assert.Equal(400, (await _harness.NewReview(db).ListAsync(picks, new(), (SelectionOrder)99, 0, 50, Ct)).Refusal!.Status);
    }

    [Fact]
    public async Task AnExcerptIsAroundTheWordsOfTheRules()
    {
        await StartAsync("", [new(Verdict.Include, TextContains: ["database"])], [.. Shelf, ("gone.txt", "A database")]);
        File.Delete(Path.Combine(_harness.SourceDirectories[0], "gone.txt"));

        var excerpts = (await AskAsync((review, picks) => review.ExcerptsAsync(
            picks, new(["shelf/a.txt", "shelf/c.txt", "shelf/gone.txt", "elsewhere.txt"]), Ct))).ToDictionary(e => e.Path, e => e.Excerpt);

        Assert.Equal(["shelf/a.txt", "shelf/c.txt", "shelf/gone.txt"], excerpts.Keys.Order());
        Assert.Equal(("Gardens", true), (excerpts["shelf/a.txt"]!.Text, excerpts["shelf/a.txt"]!.FromStart));
        Assert.Equal(new ExcerptWord("database", 2), Assert.Single(excerpts["shelf/c.txt"]!.Words));
        Assert.Null(excerpts["shelf/gone.txt"]);
    }

    [Fact]
    public async Task APreviewReadsTheTextAndListsTheClosestDocumentsFirst()
    {
        await StartAsync("Database database", [new(Verdict.Review)], Shelf);

        await using var db = _harness.NewContext();
        var picks = await db.Corpora.SingleAsync(c => c.Id == IndexingHarness.CorpusId, Ct);
        var preview = (await _harness.NewPreviewer(db).PreviewAsync(
            picks, new(["one"], null, [new(Verdict.Include, TextContains: ["database"])]), Ct)).Value!;

        Assert.Equal((3, 0), (preview.Documents, preview.Unread));
        Assert.Equal(["shelf/c.txt", "shelf/b.txt"], preview.Rules[0].Documents.Select(d => d.Path));
        Assert.Equal((1, "shelf/a.txt"), (preview.NoRule.Count, Assert.Single(preview.NoRule.Documents).Path));
    }

    [Fact]
    public async Task APreviewShowsWhatAnUnsavedTopicWouldPutFirstAndSuggest()
    {
        await StartAsync("", [new(Verdict.Review)],
            [.. Shelf, ("old.txt", "Database database database"), .. Enumerable.Range(0, 6).Select(i => ($"z{i}.txt", "Gardens"))]);
        await using (var db = _harness.NewContext())
            await new SelectionRecord(db).AppendAsync([new SelectionDecision
            {
                SourceId = IndexingHarness.SourceId, Path = "shelf/b.txt", Verdict = Verdict.Exclude,
                Method = DecisionMethods.Person, DecidedUtc = DateTime.UtcNow,
            }], Ct);

        var topic = (await PreviewAsync(new(["one"], "Database database", [new(Verdict.Include, TitleContains: ["old"])]))).Topic!;

        Assert.Equal((true, 0), (topic.Available, topic.NotCompared));
        Assert.Equal(
            [("shelf/c.txt", null, null, true), ("shelf/old.txt", 1, null, false), ("shelf/b.txt", null, Verdict.Exclude, false)],
            topic.Closest.Take(3).Select(m => (m.Path, m.Rule, m.PersonVerdict, m.Suggested)));
        // Ten documents, so the five closest are looked at: old matches a rule, and a person decided on b.
        Assert.Equal(3, topic.Suggested.Count);
        Assert.Equal("shelf/c.txt", topic.Suggested.Documents[0].Path);

        // Nothing was saved, so there is still no order.
        Assert.False((await ViewAsync()).Compared);
    }

    [Fact]
    public async Task APreviewSaysWhatItCouldNotCompare()
    {
        await StartAsync("", [new(Verdict.Review)], Shelf);
        await using (var db = _harness.NewContext())
        {
            await AddAsync(db, "d.txt", "A database");
            await db.SaveChangesAsync(Ct);
        }

        var request = new SelectionRequest(["one"], "Database", null);
        var topic = (await PreviewAsync(request)).Topic!;
        Assert.Equal((true, 1), (topic.Available, topic.NotCompared));
        Assert.DoesNotContain("shelf/d.txt", topic.Closest.Select(m => m.Path));

        _embedder.Down = true;
        var down = await PreviewAsync(request);
        Assert.False(down.Topic!.Available);
        Assert.Empty(down.Topic.Closest);
        Assert.Equal(3, down.Documents - 1);

        Assert.Null((await PreviewAsync(new(["one"], "", null))).Topic);
    }

    [Fact]
    public async Task APreviewStillCountsTheRulesWhenTheModelIsTooSlow()
    {
        await StartAsync("", [new(Verdict.Review)], Shelf);
        _embedder.Hangs = true;
        _harness.PreviewWait = TimeSpan.FromMilliseconds(50);

        var preview = await PreviewAsync(new(["one"], "Database", [new(Verdict.Review)]));

        Assert.False(preview.Topic!.Available);
        Assert.Equal(3, preview.Rules[0].Count);
    }

    private async Task<SelectionPreview> PreviewAsync(SelectionRequest request)
    {
        await using var db = _harness.NewContext();
        var picks = await db.Corpora.SingleAsync(c => c.Id == IndexingHarness.CorpusId, Ct);
        var answer = await _harness.NewPreviewer(db).PreviewAsync(picks, request, Ct);
        Assert.Null(answer.Refusal);
        return answer.Value!;
    }

    /// <summary>A PDF's text is the stored one of the bytes its input read, and the file is not opened for it.</summary>
    [Fact]
    public async Task ExtractedTextComesFromTheCatalogue()
    {
        await StartAsync("", [new(Verdict.Review)], ("a.pdf", "not a PDF"));
        await using var db = _harness.NewContext();
        db.FileTexts.Add(new FileText { Sha256 = "abc", Extractor = "PdfTextExtractor", Text = "A stored database", ExtractedChars = 17, ExtractorVersion = ExtractorVersions.Current, ExtractedUtc = DateTime.UtcNow });
        await db.SaveChangesAsync(Ct);
        InputDocument document = new("shelf/a.pdf", ["one-id"], "abc", 9, new InputFile("one-id", "a.pdf"));

        var whole = await _harness.NewTexts(db).ReadAsync([document], null, Ct).ToListAsync(Ct);
        var start = await _harness.NewTexts(db).ReadAsync([document], 8, Ct).ToListAsync(Ct);
        var other = await _harness.NewTexts(db).ReadAsync([document with { Sha256 = "def" }], null, Ct).ToListAsync(Ct);

        Assert.Equal("A stored database", Assert.Single(whole).Text);
        Assert.Equal("A stored", Assert.Single(start).Text);
        Assert.Empty(other);
    }

    /// <summary>The cache extracts such a file again, so its stored text is not judged.</summary>
    [Theory]
    [InlineData(17, -1)]
    [InlineData(900, 0)]
    public async Task StoredTextThatIsDamagedOrFromAnOlderExtractorIsNotUsed(int written, int version)
    {
        await StartAsync("", [new(Verdict.Review)], ("a.html", "A new database"));
        await using var db = _harness.NewContext();
        var file = new InputFile("one-id", "a.html");
        db.FileTexts.Add(new FileText
        {
            Sha256 = "abc",
            Extractor = ExtractorRegistry.NamesFor("a.html").Single(),
            Text = "A stored database",
            ExtractedChars = written,
            ExtractorVersion = ExtractorVersions.Current + version,
            ExtractedUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(Ct);

        InputDocument document = new("shelf/a.html", ["one-id"], "abc", 9, file);
        foreach (int? length in new int?[] { null, 100 })
            Assert.Contains("A new database", Assert.Single(await _harness.NewTexts(db).ReadAsync([document], length, Ct).ToListAsync(Ct)).Text);
    }
}
