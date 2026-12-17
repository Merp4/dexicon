using System.Text;
using Dexicon.Api;
using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Dexicon.Tests;

/// <summary>
/// Removals an agent asks for and a person decides.
///
/// What is judged here is the service: what a request is checked against and told, that a decision
/// and the removal it names are one save, and that two decisions cannot both stand. The removals
/// themselves are CorpusConfiguration's and are tested there; these show that approving reaches them.
/// </summary>
public sealed class ProposalTests : IAsyncLifetime
{
    private IndexingHarness _harness = null!;

    public async ValueTask InitializeAsync()
    {
        _harness = await IndexingHarness.StartAsync("notes", "docs");
        // Two sets, so a removal that reached only the default one would be seen.
        await _harness.SeedCorpusAsync(SourceKind.Workspace, sets: 2);

        // The seeded key carries the name its principal does, as a real key's does: a proposal stores the
        // key's name as it is when the proposal is filed.
        await using var db = _harness.NewContext();
        await db.Tokens.Where(t => t.Id == "k1").ExecuteUpdateAsync(s => s.SetProperty(t => t.Name, "research-agent"));
    }

    public async ValueTask DisposeAsync() => await _harness.DisposeAsync();

    private static Principal Key(string id = "k1", string name = "research-agent") =>
        new(id, name, new HashSet<string>(StringComparer.Ordinal) { Scopes.Search, Scopes.Propose });

    private static Task<Corpus> CorpusAsync(CatalogDbContext db) =>
        db.Corpora.SingleAsync(c => c.Id == IndexingHarness.CorpusId);

    private async Task<ConfigOutcome<ProposalAsked>> TryAskAsync(
        CatalogDbContext db, ProposalKind kind, string? target, string? reason = "no longer needed", Principal? by = null) =>
        await _harness.NewProposals(db).ProposeAsync(by ?? Key(), await CorpusAsync(db), kind, target, reason, default);

    private async Task<Proposal> AskAsync(
        CatalogDbContext db, ProposalKind kind, string? target, string? reason = "no longer needed", Principal? by = null)
    {
        var asked = await TryAskAsync(db, kind, target, reason, by);
        asked.Refusal.ShouldBeNull();
        return asked.Value!.Proposal;
    }

    /// <summary>Long enough to fall into several chunks, where <see cref="IndexingHarness.Prose"/> is one.</summary>
    private static string Long(string word) => string.Join("\n\n", Enumerable.Range(1, 200)
        .Select(i => $"Paragraph {i} about {word}: " + string.Join(' ', Enumerable.Repeat("lorem ipsum dolor sit amet", 12))));

    /// <summary>One file in each source, indexed into both sets.</summary>
    private async Task IndexAsync()
    {
        await _harness.WriteFileAsync("a.md", IndexingHarness.Prose("alpha"), source: 0);
        await _harness.WriteFileAsync("b.md", IndexingHarness.Prose("beta"), source: 1);
        await _harness.RunIndexAsync(JobKind.Full);
    }

    private async Task<Proposal> StoredAsync(string id)
    {
        await using var fresh = _harness.NewContext();
        return await fresh.Proposals.AsNoTracking().SingleAsync(p => p.Id == id);
    }

    // ---- asking -------------------------------------------------------------------------------

    [Fact]
    public async Task AKeyAsksForASourceByItsFolderAndTheRequestIsRecordedById()
    {
        await using var db = _harness.NewContext();

        var asked = await TryAskAsync(db, ProposalKind.Source, "notes", "added by mistake");

        asked.Refusal.ShouldBeNull();
        asked.Value!.AlreadyPending.ShouldBeFalse();
        var stored = await StoredAsync(asked.Value.Proposal.Id);
        stored.TargetId.ShouldBe(IndexingHarness.SourceIdFor(0));
        stored.TargetLabel.ShouldBe("files:notes");
        (stored.Status, stored.Kind, stored.Reason).ShouldBe((ProposalStatus.Pending, ProposalKind.Source, "added by mistake"));
        (stored.TokenId, stored.TokenName, stored.CorpusId, stored.CorpusName)
            .ShouldBe(("k1", "research-agent", IndexingHarness.CorpusId, "notes"));
        stored.DecidedUtc.ShouldBeNull();
        (await db.Sources.CountAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBe(2, "asking removes nothing");
    }

    [Theory]
    [InlineData("files:docs", "source-2")]
    [InlineData("./docs/", "source-2")]
    [InlineData("x/../docs", "source-2")]
    [InlineData("source-2", "source-2")]
    public async Task ASourceIsFoundByPrefixByIdOrByAPathThatCollapsesToItsFolder(string asked, string expected)
    {
        await using var db = _harness.NewContext();

        var proposal = await AskAsync(db, ProposalKind.Source, asked);

        proposal.TargetId.ShouldBe(expected);
        proposal.TargetLabel.ShouldBe("files:docs");
    }

    [Fact]
    public async Task TwoSourcesOnOneFolderMustBeToldApart()
    {
        await using var db = _harness.NewContext();
        db.Sources.Add(new Source
        {
            Id = "source-h",
            CorpusId = IndexingHarness.CorpusId,
            Kind = SourceKind.GitHistory,
            RootPath = "notes",
            CreatedUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var ambiguous = await TryAskAsync(db, ProposalKind.Source, "notes");
        var refusal = ambiguous.Refusal.ShouldNotBeNull();
        refusal.Status.ShouldBe(409);
        refusal.Detail.ShouldContain("files:notes");
        refusal.Detail.ShouldContain("history:notes");

        (await AskAsync(db, ProposalKind.Source, "history:notes")).TargetId.ShouldBe("source-h");
        (await AskAsync(db, ProposalKind.Source, "files:notes")).TargetId.ShouldBe("source-1");
    }

    [Fact]
    public async Task ASourceThatIsNotThereIsNamedBackWithTheOnesThatAre()
    {
        await using var db = _harness.NewContext();

        var refused = await TryAskAsync(db, ProposalKind.Source, "papers");

        var refusal = refused.Refusal.ShouldNotBeNull();
        refusal.Status.ShouldBe(404);
        refusal.Detail.ShouldContain("'papers'");
        refusal.Detail.ShouldContain("files:docs, files:notes");
        (await db.Proposals.AnyAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBeFalse("a refusal records nothing");
    }

    [Fact]
    public async Task AChunkSetIsAskedForByNameIgnoringCaseOrById()
    {
        await using var db = _harness.NewContext();

        (await AskAsync(db, ProposalKind.ChunkSet, "ALT-1")).TargetId.ShouldBe("set-2");

        await using var other = _harness.NewContext();
        // The same set again, by id, is the one already waiting.
        var again = await TryAskAsync(other, ProposalKind.ChunkSet, "set-2");
        again.Value!.AlreadyPending.ShouldBeTrue();
    }

    [Fact]
    public async Task TheDefaultSetAndAnUnknownOneAreRefusedWhenAsked()
    {
        await using var db = _harness.NewContext();

        var isDefault = (await TryAskAsync(db, ProposalKind.ChunkSet, "default")).Refusal.ShouldNotBeNull();
        isDefault.Status.ShouldBe(409);
        isDefault.Title.ShouldContain("default chunk set");

        var unknown = (await TryAskAsync(db, ProposalKind.ChunkSet, "set-9")).Refusal.ShouldNotBeNull();
        unknown.Status.ShouldBe(404);
        unknown.Detail.ShouldContain("alt-1, default");
        (await db.Proposals.AnyAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBeFalse();
    }

    [Fact]
    public async Task TheOnlyChunkSetIsRefusedAndTheCorpusIsNamedAsTheWayOut()
    {
        await using var single = await IndexingHarness.StartAsync("notes");
        await single.SeedCorpusAsync(SourceKind.Workspace, sets: 1);
        await using var db = single.NewContext();

        var refused = await single.NewProposals(db).ProposeAsync(Key(), await CorpusAsync(db), ProposalKind.ChunkSet, "default", "unused", TestContext.Current.CancellationToken);

        var refusal = refused.Refusal.ShouldNotBeNull();
        refusal.Status.ShouldBe(409);
        refusal.Detail.ShouldContain("removing the corpus");
    }

    [Fact]
    public async Task ACorpusIsAskedForWithoutATargetAndAWrongOneIsRefused()
    {
        await using var db = _harness.NewContext();

        var wrong = (await TryAskAsync(db, ProposalKind.Corpus, "papers")).Refusal.ShouldNotBeNull();
        wrong.Status.ShouldBe(400);
        wrong.Detail.ShouldContain("leave target out");

        var proposal = await AskAsync(db, ProposalKind.Corpus, null);
        proposal.TargetId.ShouldBe(IndexingHarness.CorpusId);
        proposal.TargetLabel.ShouldBe("notes");

        // The name is accepted too, ignoring case, for an agent that fills the field in anyway.
        (await TryAskAsync(db, ProposalKind.Corpus, "NOTES")).Value!.AlreadyPending.ShouldBeTrue();
    }

    private static async Task AddRootSourceAsync(CatalogDbContext db)
    {
        db.Sources.Add(new Source
        {
            Id = "source-root",
            CorpusId = IndexingHarness.CorpusId,
            Kind = SourceKind.Workspace,
            RootPath = "",
            CreatedUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData(ProposalKind.Source, null)]
    [InlineData(ProposalKind.Source, "   ")]
    [InlineData(ProposalKind.ChunkSet, null)]
    [InlineData(ProposalKind.Document, "")]
    public async Task ATargetLeftOutIsRefusedForEveryKindExceptACorpus(ProposalKind kind, string? target)
    {
        // A blank folder is the workspace root, which this corpus has a source on.
        await using var db = _harness.NewContext();
        await AddRootSourceAsync(db);

        var refused = (await TryAskAsync(db, kind, target)).Refusal.ShouldNotBeNull();

        refused.Status.ShouldBe(400);
        refused.Detail.ShouldContain("Only a corpus leaves it out");
        (await db.Proposals.AnyAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBeFalse("nothing is recorded for a request that names nothing");
    }

    [Fact]
    public async Task TheWorkspaceRootIsAskedForByNamingItAsFiles()
    {
        await using var db = _harness.NewContext();
        await AddRootSourceAsync(db);

        var proposal = await AskAsync(db, ProposalKind.Source, "files:");

        proposal.TargetId.ShouldBe("source-root");
    }

    [Fact]
    public async Task ALongSourceFolderIsKeptWholeInTheRecordOfTheRequest()
    {
        // A folder is modelled up to 1,000 characters and its label has files: in front.
        var folder = string.Join('/', Enumerable.Repeat("segment", 120));
        var label = "files:" + folder;
        label.Length.ShouldBeGreaterThan(500, "the premise: longer than the column used to allow");
        await using var db = _harness.NewContext();
        db.Sources.Add(new Source
        {
            Id = "source-long",
            CorpusId = IndexingHarness.CorpusId,
            Kind = SourceKind.Workspace,
            RootPath = folder,
            CreatedUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var proposal = await AskAsync(db, ProposalKind.Source, label);

        proposal.TargetId.ShouldBe("source-long");
        (await StoredAsync(proposal.Id)).TargetLabel.ShouldBe(label);
        (await _harness.NewProposals(db).ListAsync(decided: false, 50, TestContext.Current.CancellationToken)).Single().Target.ShouldBe(label);
    }

    [Fact]
    public async Task AReasonIsRequiredShortAndOneLine()
    {
        await using var db = _harness.NewContext();

        (await TryAskAsync(db, ProposalKind.Source, "docs", reason: null)).Refusal.ShouldNotBeNull().Status.ShouldBe(400);
        (await TryAskAsync(db, ProposalKind.Source, "docs", reason: "  \n ")).Refusal.ShouldNotBeNull().Status.ShouldBe(400);
        (await TryAskAsync(db, ProposalKind.Source, "docs", reason: new string('x', 301))).Refusal
            .ShouldNotBeNull().Detail.ShouldContain("301");
        (await db.Proposals.AnyAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBeFalse();

        var kept = await AskAsync(db, ProposalKind.Source, "docs", reason: "  superseded\nby the new export  ");
        kept.Reason.ShouldBe("superseded by the new export", "a line break could begin a line that reads as another entry");
    }

    [Fact]
    public async Task AskingTwiceReturnsTheOneWaitingAndRecordsNothingNew()
    {
        await using var db = _harness.NewContext();
        var first = await TryAskAsync(db, ProposalKind.Source, "docs", "first reason");

        // Another key asking for the same thing is told it is already waiting; it is not recorded twice.
        var second = await TryAskAsync(db, ProposalKind.Source, "docs", "second reason", by: Key("k2", "other-agent"));

        second.Refusal.ShouldBeNull();
        second.Value!.AlreadyPending.ShouldBeTrue();
        second.Value.Proposal.Id.ShouldBe(first.Value!.Proposal.Id);
        (await db.Proposals.CountAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBe(1);
    }

    [Fact]
    public async Task AKeyMayHaveTenWaitingAndAnotherKeyIsNotHeldToItsCount()
    {
        await using var db = _harness.NewContext();
        for (var i = 0; i < 11; i++)
            db.Sources.Add(new Source
            {
                Id = $"x{i}",
                CorpusId = IndexingHarness.CorpusId,
                Kind = SourceKind.Workspace,
                RootPath = $"extra/{i}",
                CreatedUtc = DateTime.UtcNow,
            });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        for (var i = 0; i < ProposalService.MaxPendingPerKey; i++)
            await AskAsync(db, ProposalKind.Source, $"x{i}");

        var over = (await TryAskAsync(db, ProposalKind.Source, "x10")).Refusal.ShouldNotBeNull();
        over.Status.ShouldBe(429);
        over.Detail.ShouldContain("10");

        // Asking again for one already waiting is not another, so it is not turned away.
        (await TryAskAsync(db, ProposalKind.Source, "x0")).Value!.AlreadyPending.ShouldBeTrue();

        (await TryAskAsync(db, ProposalKind.Source, "x10", by: Key("k2", "other-agent"))).Refusal.ShouldBeNull();
    }

    // ---- deciding -----------------------------------------------------------------------------

    [Fact]
    public async Task ApprovingASourceRemovesItFromEverySetAndRecordsTheApproval()
    {
        await IndexAsync();
        _harness.Vectors.CountFor("a.md", "set-1").ShouldBeGreaterThan(0, "the premise");
        _harness.Vectors.CountFor("a.md", "set-2").ShouldBeGreaterThan(0, "the premise");
        await using var db = _harness.NewContext();
        var proposal = await AskAsync(db, ProposalKind.Source, "notes");

        var approved = await _harness.NewProposals(db).ApproveAsync(proposal.Id, TestContext.Current.CancellationToken);

        approved.Refusal.ShouldBeNull();
        approved.Value!.Status.ShouldBe("approved");
        foreach (var set in new[] { "set-1", "set-2" })
        {
            _harness.Vectors.CountFor("a.md", set).ShouldBe(0, $"gone from {set}");
            _harness.Vectors.CountFor("b.md", set).ShouldBeGreaterThan(0, $"the other source stays in {set}");
        }
        var stored = await StoredAsync(proposal.Id);
        stored.Status.ShouldBe(ProposalStatus.Approved);
        stored.DecidedUtc.ShouldNotBeNull();
        await using var fresh = _harness.NewContext();
        (await fresh.Sources.AnyAsync(s => s.Id == "source-1", cancellationToken: TestContext.Current.CancellationToken)).ShouldBeFalse();
    }

    [Fact]
    public async Task ApprovingAChunkSetRemovesItsVectorsAndItsRowAndLeavesTheDefault()
    {
        await IndexAsync();
        await using var db = _harness.NewContext();
        var proposal = await AskAsync(db, ProposalKind.ChunkSet, "alt-1");

        var approved = await _harness.NewProposals(db).ApproveAsync(proposal.Id, TestContext.Current.CancellationToken);

        approved.Refusal.ShouldBeNull();
        _harness.Vectors.CountFor("a.md", "set-2").ShouldBe(0);
        _harness.Vectors.CountFor("a.md", "set-1").ShouldBeGreaterThan(0);
        await using var fresh = _harness.NewContext();
        (await fresh.ChunkSets.Select(s => s.Id).ToListAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBe(["set-1"]);
        (await StoredAsync(proposal.Id)).Status.ShouldBe(ProposalStatus.Approved);
    }

    [Fact]
    public async Task ApprovingACorpusRemovesEverythingUnderItAndTheRecordOfItStays()
    {
        await IndexAsync();
        await using var db = _harness.NewContext();
        var proposal = await AskAsync(db, ProposalKind.Corpus, null);

        var approved = await _harness.NewProposals(db).ApproveAsync(proposal.Id, TestContext.Current.CancellationToken);

        approved.Refusal.ShouldBeNull();
        foreach (var set in new[] { "set-1", "set-2" })
            _harness.Vectors.CountFor("a.md", set).ShouldBe(0);
        await using var fresh = _harness.NewContext();
        (await fresh.Corpora.CountAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBe(0);
        (await fresh.Sources.CountAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBe(0);
        var kept = await fresh.Proposals.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        (kept.Status, kept.CorpusName).ShouldBe((ProposalStatus.Approved, "notes"));
    }

    [Fact]
    public async Task ARemovalThatFailsLeavesTheProposalWaitingAndTheTargetInPlace()
    {
        await IndexAsync();
        await using var db = _harness.NewContext();
        var proposal = await AskAsync(db, ProposalKind.Source, "notes");

        // The decision and the removal are one save, and the removal starts with the vectors. A store
        // that cannot be reached must not leave a source described as removed that is still there.
        _harness.Vectors.DeletesThrow = true;
        await Should.ThrowAsync<InvalidOperationException>(() => _harness.NewProposals(db).ApproveAsync(proposal.Id, default));
        _harness.Vectors.DeletesThrow = false;

        (await StoredAsync(proposal.Id)).Status.ShouldBe(ProposalStatus.Pending);
        await using var fresh = _harness.NewContext();
        (await fresh.Sources.AnyAsync(s => s.Id == "source-1", cancellationToken: TestContext.Current.CancellationToken)).ShouldBeTrue();

        // And it can be approved once the store is back.
        await using var retry = _harness.NewContext();
        (await _harness.NewProposals(retry).ApproveAsync(proposal.Id, TestContext.Current.CancellationToken)).Refusal.ShouldBeNull();
        (await StoredAsync(proposal.Id)).Status.ShouldBe(ProposalStatus.Approved);
    }

    [Fact]
    public async Task AChunkSetAJobIsWorkingOnStaysWaitingUntilTheJobHasFinished()
    {
        await using var db = _harness.NewContext();
        var proposal = await AskAsync(db, ProposalKind.ChunkSet, "alt-1");
        db.Jobs.Add(new IndexJob
        {
            Id = "job-1",
            CorpusId = IndexingHarness.CorpusId,
            ChunkSetId = "set-2",
            Kind = JobKind.Refresh,
            State = JobState.Queued,
            QueuedUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var refused = await _harness.NewProposals(db).ApproveAsync(proposal.Id, TestContext.Current.CancellationToken);

        refused.Refusal.ShouldNotBeNull().Status.ShouldBe(409);
        (await StoredAsync(proposal.Id)).Status.ShouldBe(ProposalStatus.Pending);

        // Marked decided on the tracked row before the removal ran, and put back when it was refused.
        // Any later save on the same context must not write the approval that did not happen.
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        (await StoredAsync(proposal.Id)).Status.ShouldBe(ProposalStatus.Pending, "a refused approval is not left on the row");

        await db.Jobs.ExecuteUpdateAsync(u => u.SetProperty(j => j.State, JobState.Succeeded), cancellationToken: TestContext.Current.CancellationToken);
        await using var later = _harness.NewContext();
        (await _harness.NewProposals(later).ApproveAsync(proposal.Id, TestContext.Current.CancellationToken)).Refusal.ShouldBeNull();
        (await StoredAsync(proposal.Id)).Status.ShouldBe(ProposalStatus.Approved);
    }

    [Fact]
    public async Task ATargetThatIsAlreadyGoneFailsTheProposalWithTheReason()
    {
        await using var db = _harness.NewContext();
        var proposal = await AskAsync(db, ProposalKind.Source, "docs");

        // Removed in the UI between the ask and the decision.
        await using (var admin = _harness.NewContext())
            (await _harness.NewConfiguration(admin).RemoveSourceAsync(await CorpusAsync(admin), "source-2", TestContext.Current.CancellationToken)).Refusal.ShouldBeNull();

        var decided = await _harness.NewProposals(db).ApproveAsync(proposal.Id, TestContext.Current.CancellationToken);

        decided.Refusal.ShouldBeNull("it is recorded, not refused");
        decided.Value!.Status.ShouldBe("failed");
        decided.Value.Error.ShouldNotBeNull().ShouldContain("source-2");
        var stored = await StoredAsync(proposal.Id);
        (stored.Status, stored.DecidedUtc is not null).ShouldBe((ProposalStatus.Failed, true));
    }

    [Fact]
    public async Task ACorpusThatIsGoneFailsTheProposalForWhatWasInIt()
    {
        await using var db = _harness.NewContext();
        var proposal = await AskAsync(db, ProposalKind.Source, "docs");
        await using (var admin = _harness.NewContext())
            await _harness.NewConfiguration(admin).RemoveCorpusAsync(await CorpusAsync(admin), TestContext.Current.CancellationToken);

        var decided = await _harness.NewProposals(db).ApproveAsync(proposal.Id, TestContext.Current.CancellationToken);

        decided.Value!.Status.ShouldBe("failed");
        decided.Value.Error.ShouldNotBeNull().ShouldContain("corpus");
    }

    [Fact]
    public async Task RejectingLeavesTheTargetAndADecisionCannotBeMadeTwice()
    {
        await IndexAsync();
        await using var db = _harness.NewContext();
        var proposal = await AskAsync(db, ProposalKind.Source, "notes");
        var svc = _harness.NewProposals(db);

        var rejected = await svc.RejectAsync(proposal.Id, TestContext.Current.CancellationToken);

        rejected.Value!.Status.ShouldBe("rejected");
        _harness.Vectors.CountFor("a.md", "set-1").ShouldBeGreaterThan(0, "rejecting removes nothing");
        (await svc.ApproveAsync(proposal.Id, TestContext.Current.CancellationToken)).Refusal.ShouldNotBeNull().Status.ShouldBe(409);
        (await svc.RejectAsync(proposal.Id, TestContext.Current.CancellationToken)).Refusal.ShouldNotBeNull().Status.ShouldBe(409);
        (await svc.ApproveAsync("no-such", TestContext.Current.CancellationToken)).Refusal.ShouldNotBeNull().Status.ShouldBe(404);
        (await StoredAsync(proposal.Id)).Status.ShouldBe(ProposalStatus.Rejected);
    }

    [Fact]
    public async Task TwoDecisionsMadeFromTheSameReadCannotBothStand()
    {
        await using var a = _harness.NewContext();
        await using var b = _harness.NewContext();
        var proposal = await AskAsync(a, ProposalKind.Source, "docs");
        _ = await b.Proposals.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);    // read while it was waiting, as a second click's request would

        (await _harness.NewProposals(a).ApproveAsync(proposal.Id, TestContext.Current.CancellationToken)).Refusal.ShouldBeNull();
        var late = await _harness.NewProposals(b).RejectAsync(proposal.Id, TestContext.Current.CancellationToken);

        var refusal = late.Refusal.ShouldNotBeNull();
        refusal.Status.ShouldBe(409);
        refusal.Detail.ShouldContain("someone else");
        (await StoredAsync(proposal.Id)).Status.ShouldBe(ProposalStatus.Approved, "the first decision stands");
    }

    [Fact]
    public async Task ARejectionMadeWhileAnApprovalIsDeletingVectorsWaitsForItAndFindsItDecided()
    {
        await IndexAsync();
        await using var db = _harness.NewContext();
        var proposal = await AskAsync(db, ProposalKind.ChunkSet, "alt-1");
        _harness.Vectors.CountFor("a.md", chunkSetId: "set-2").ShouldBeGreaterThan(0, "the premise");

        // The approval is held where the vectors are being deleted, which cannot be put back.
        var deleting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _harness.Vectors.OnDeleteAsync = async () => { deleting.TrySetResult(); await release.Task; };
        await using var approver = _harness.NewContext();
        var approval = _harness.NewProposals(approver).ApproveAsync(proposal.Id, TestContext.Current.CancellationToken);
        await deleting.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        await using var rejector = _harness.NewContext();
        var rejection = _harness.NewProposals(rejector).RejectAsync(proposal.Id, TestContext.Current.CancellationToken);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        rejection.IsCompleted.ShouldBeFalse("a rejection saved now would leave vectors gone for a proposal that reads rejected");

        release.SetResult();
        (await approval).Refusal.ShouldBeNull();
        (await rejection).Refusal.ShouldNotBeNull().Status.ShouldBe(409);
        (await StoredAsync(proposal.Id)).Status.ShouldBe(ProposalStatus.Approved);
        _harness.Vectors.CountFor("a.md", chunkSetId: "set-2").ShouldBe(0);
        await using var fresh = _harness.NewContext();
        (await fresh.ChunkSets.AnyAsync(s => s.Id == "set-2", cancellationToken: TestContext.Current.CancellationToken)).ShouldBeFalse();
    }

    [Fact]
    public async Task ARejectedProposalWhoseApprovalFailedPartWayThroughItsDeletesLeavesATargetThePassRepairs()
    {
        await IndexAsync();
        await using var db = _harness.NewContext();
        var proposal = await AskAsync(db, ProposalKind.Source, "notes");
        _harness.Vectors.CountFor("a.md", "set-1").ShouldBeGreaterThan(0, "the premise");
        _harness.Vectors.CountFor("a.md", "set-2").ShouldBeGreaterThan(0, "the premise");

        // The source's vectors go one set at a time. The store fails on the second, after the first
        // is gone, which cannot be put back.
        var calls = 0;
        _harness.Vectors.OnDeleteAsync = () => Interlocked.Increment(ref calls) == 2
            ? throw new InvalidOperationException("the vector store went away")
            : Task.CompletedTask;
        await using var approver = _harness.NewContext();
        await Should.ThrowAsync<InvalidOperationException>(
            () => _harness.NewProposals(approver).ApproveAsync(proposal.Id, default));
        (await StoredAsync(proposal.Id)).Status.ShouldBe(ProposalStatus.Pending, "the approval did not save");
        var lostSets = new[] { "set-1", "set-2" }.Where(s => _harness.Vectors.CountFor("a.md", s) == 0).ToList();
        lostSets.Count.ShouldBe(1, "one set's vectors went before the store failed, and the other's did not");

        // Rejected now, with the source still listed and one of its sets short of vectors.
        await using var rejector = _harness.NewContext();
        (await _harness.NewProposals(rejector).RejectAsync(proposal.Id, TestContext.Current.CancellationToken)).Refusal.ShouldBeNull();
        await using (var check = _harness.NewContext())
            (await check.Sources.AnyAsync(s => s.Id == "source-1", cancellationToken: TestContext.Current.CancellationToken)).ShouldBeTrue();

        // The next pass compares each file's recorded chunk count with the store's and indexes it again.
        _harness.Vectors.OnDeleteAsync = null;
        await _harness.RunIndexAsync(JobKind.Refresh, cancel: TestContext.Current.CancellationToken);

        _harness.Vectors.CountFor("a.md", lostSets[0]).ShouldBeGreaterThan(0, "the pass found the deficit and indexed the file again");
    }

    [Fact]
    public async Task ATargetRemovedDirectlyWhileItsApprovalIsDeletingVectorsFailsTheProposalAsGone()
    {
        await IndexAsync();
        await using var db = _harness.NewContext();
        var proposal = await AskAsync(db, ProposalKind.Source, "docs");

        // The approval is held at its first vector delete. The administrator's own delete of the same
        // source takes no decision lock and runs to the end meanwhile, so the approval's save finds the
        // source already gone. The proposal is unchanged and must not be reported as decided by someone.
        var calls = 0;
        var deleting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _harness.Vectors.OnDeleteAsync = async () =>
        {
            if (Interlocked.Increment(ref calls) != 1) return;
            deleting.TrySetResult();
            await release.Task;
        };
        await using var approver = _harness.NewContext();
        var approval = _harness.NewProposals(approver).ApproveAsync(proposal.Id, TestContext.Current.CancellationToken);
        await deleting.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await using (var admin = _harness.NewContext())
            (await _harness.NewConfiguration(admin).RemoveSourceAsync(await CorpusAsync(admin), "source-2", TestContext.Current.CancellationToken)).Refusal.ShouldBeNull();

        release.SetResult();
        var decided = await approval;

        decided.Refusal.ShouldBeNull("it is recorded, not refused");
        decided.Value!.Status.ShouldBe("failed");
        decided.Value.Error.ShouldNotBeNull().ShouldContain("removed");
        var stored = await StoredAsync(proposal.Id);
        (stored.Status, stored.DecidedUtc is not null).ShouldBe((ProposalStatus.Failed, true));
    }

    [Fact]
    public async Task AChunkSetKeptByAnApprovalIsRefusedAndTheProposalStaysWaiting()
    {
        // The set becomes the default while its vectors are being deleted, so the removal is refused after
        // the vectors are gone. The refresh it asks for is queued on the context the approval shares, and
        // that must not save the proposal as approved.
        await using var db = _harness.NewContext();
        var proposal = await AskAsync(db, ProposalKind.ChunkSet, "alt-1");
        _harness.Vectors.OnDeleteAsync = async () =>
        {
            await using var other = _harness.NewContext();
            await other.ChunkSets.Where(s => s.Id == "set-2").ExecuteUpdateAsync(u => u.SetProperty(s => s.IsDefault, true));
            await other.ChunkSets.Where(s => s.Id == "set-1").ExecuteUpdateAsync(u => u.SetProperty(s => s.IsDefault, false));
        };
        await using var approver = _harness.NewContext();

        var decided = await _harness.NewProposals(approver).ApproveAsync(proposal.Id, TestContext.Current.CancellationToken);

        decided.Refusal.ShouldNotBeNull().Status.ShouldBe(409);
        var stored = await StoredAsync(proposal.Id);
        (stored.Status, stored.DecidedUtc).ShouldBe((ProposalStatus.Pending, null));
        await using var check = _harness.NewContext();
        (await check.ChunkSets.CountAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBe(2);
        var queued = await check.Jobs.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        (queued.Kind, queued.ChunkSetId).ShouldBe((JobKind.Refresh, "set-2"));
    }

    [Fact]
    public async Task ADocumentIsDetachedOnApprovalAndDeletedWithItsLastAttachment()
    {
        await using var uploads = await IndexingHarness.StartAsync();
        await uploads.SeedCorpusAsync(SourceKind.Upload);
        await using var db = uploads.NewContext();
        var documents = uploads.NewDocumentService(db);
        var corpus = await db.Corpora.Include(c => c.Sources).Include(c => c.ChunkSets)
            .FirstAsync(c => c.Id == IndexingHarness.CorpusId, cancellationToken: TestContext.Current.CancellationToken);
        using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(IndexingHarness.Prose("uploads")));
        var stored = await documents.StoreAsync(bytes, "paper.md", TestContext.Current.CancellationToken);
        var file = await documents.AttachAsync(corpus, stored.Sha256, "paper.md", TestContext.Current.CancellationToken);
        await uploads.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        uploads.Vectors.CountFor("paper.md").ShouldBeGreaterThan(0, "the premise");

        var svc = uploads.NewProposals(db);
        var asked = await svc.ProposeAsync(Key(), corpus, ProposalKind.Document, "paper.md", "obsolete", TestContext.Current.CancellationToken);
        asked.Refusal.ShouldBeNull();
        asked.Value!.Proposal.TargetId.ShouldBe(file.Id);

        var approved = await svc.ApproveAsync(asked.Value.Proposal.Id, TestContext.Current.CancellationToken);

        approved.Refusal.ShouldBeNull();
        uploads.Vectors.CountFor("paper.md").ShouldBe(0);
        await using var fresh = uploads.NewContext();
        (await fresh.Files.AnyAsync(f => f.Id == file.Id, cancellationToken: TestContext.Current.CancellationToken)).ShouldBeFalse("detached from the corpus");
        (await fresh.Blobs.AnyAsync(b => b.Sha256 == stored.Sha256, cancellationToken: TestContext.Current.CancellationToken)).ShouldBeFalse("no other corpus holds the document");
        File.Exists(documents.PathFor(stored.Sha256)).ShouldBeFalse("its bytes go with it");
        (await fresh.Proposals.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Status.ShouldBe(ProposalStatus.Approved);
    }

    [Fact]
    public async Task ADocumentThatIsNotAttachedIsNamedBackWithTheOnesThatAre()
    {
        await using var uploads = await IndexingHarness.StartAsync();
        await uploads.SeedCorpusAsync(SourceKind.Upload);
        await using var db = uploads.NewContext();
        var corpus = await db.Corpora.Include(c => c.Sources).Include(c => c.ChunkSets)
            .FirstAsync(c => c.Id == IndexingHarness.CorpusId, cancellationToken: TestContext.Current.CancellationToken);
        using var bytes = new MemoryStream(Encoding.UTF8.GetBytes("text"));
        var stored = await uploads.NewDocumentService(db).StoreAsync(bytes, "kept.md", TestContext.Current.CancellationToken);
        await uploads.NewDocumentService(db).AttachAsync(corpus, stored.Sha256, "kept.md", TestContext.Current.CancellationToken);

        var refused = await uploads.NewProposals(db).ProposeAsync(Key(), corpus, ProposalKind.Document, "other.md", "x", TestContext.Current.CancellationToken);

        var refusal = refused.Refusal.ShouldNotBeNull();
        refusal.Status.ShouldBe(404);
        refusal.Detail.ShouldContain("kept.md");
    }

    [Fact]
    public async Task ADocumentIsFoundByPathOrIdAndANotFoundAnswerNamesTheFirstTwentyAndCountsTheRest()
    {
        await using var uploads = await IndexingHarness.StartAsync();
        await uploads.SeedCorpusAsync(SourceKind.Upload);
        await using var db = uploads.NewContext();
        db.Files.AddRange(Enumerable.Range(1, 23).Select(i => new IndexedFile
        {
            Id = $"file-{i:00}",
            SourceId = IndexingHarness.SourceId,
            RelativePath = $"doc-{i:00}.md",
        }));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var corpus = await db.Corpora.Include(c => c.Sources).Include(c => c.ChunkSets)
            .FirstAsync(c => c.Id == IndexingHarness.CorpusId, cancellationToken: TestContext.Current.CancellationToken);
        var svc = uploads.NewProposals(db);

        var byPath = await svc.ProposeAsync(Key(), corpus, ProposalKind.Document, "doc-07.md", "x", TestContext.Current.CancellationToken);
        var byId = await svc.ProposeAsync(Key("k2"), corpus, ProposalKind.Document, "file-12", "x", TestContext.Current.CancellationToken);
        var missing = await svc.ProposeAsync(Key(), corpus, ProposalKind.Document, "missing.md", "x", TestContext.Current.CancellationToken);

        byPath.Value!.Proposal.TargetId.ShouldBe("file-07");
        byId.Value!.Proposal.TargetLabel.ShouldBe("doc-12.md");
        var refusal = missing.Refusal.ShouldNotBeNull();
        refusal.Status.ShouldBe(404);
        refusal.Detail.ShouldContain("doc-01.md, doc-02.md");
        refusal.Detail.ShouldContain("doc-20.md and 3 more.");
        refusal.Detail.ShouldNotContain("doc-21.md");
    }

    // ---- reading ------------------------------------------------------------------------------

    [Fact]
    public async Task WaitingProposalsAreListedOldestFirstWithWhatEachWouldTake()
    {
        await IndexAsync();
        await using var db = _harness.NewContext();
        var first = await AskAsync(db, ProposalKind.Source, "notes");
        await Task.Delay(5, TestContext.Current.CancellationToken);
        var second = await AskAsync(db, ProposalKind.ChunkSet, "alt-1");

        var waiting = await _harness.NewProposals(db).ListAsync(decided: false, 50, TestContext.Current.CancellationToken);

        waiting.Select(w => w.Id).ShouldBe([first.Id, second.Id]);
        var source = waiting[0];
        source.Kind.ShouldBe("source");
        source.KeyName.ShouldBe("research-agent");
        source.Gone.ShouldBeFalse();
        var facts = source.Facts.ShouldNotBeNull();
        facts.Files.ShouldBe(1);
        facts.ChunkSets.ShouldBe(2);
        facts.Chunks.ShouldBe(await db.FileChunkStates.Where(s => s.File!.SourceId == "source-1").SumAsync(s => s.ChunkCount, cancellationToken: TestContext.Current.CancellationToken));
        facts.Chunks.ShouldBeGreaterThan(0);
        waiting[1].Facts.ShouldNotBeNull().Chunks.ShouldBe(
            await db.FileChunkStates.Where(s => s.ChunkSetId == "set-2").SumAsync(s => s.ChunkCount, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AProposalWhoseTargetHasGoneIsListedAsGoneAndABlockedOneSaysWhy()
    {
        await using var db = _harness.NewContext();
        var gone = await AskAsync(db, ProposalKind.Source, "docs");
        var set = await AskAsync(db, ProposalKind.ChunkSet, "alt-1");

        // The source goes in the UI, and the set becomes the default.
        await using (var admin = _harness.NewContext())
            await _harness.NewConfiguration(admin).RemoveSourceAsync(await CorpusAsync(admin), "source-2", TestContext.Current.CancellationToken);
        await db.ChunkSets.Where(s => s.Id == "set-1").ExecuteUpdateAsync(u => u.SetProperty(s => s.IsDefault, false), cancellationToken: TestContext.Current.CancellationToken);
        await db.ChunkSets.Where(s => s.Id == "set-2").ExecuteUpdateAsync(u => u.SetProperty(s => s.IsDefault, true), cancellationToken: TestContext.Current.CancellationToken);

        var listed = (await _harness.NewProposals(db).ListAsync(decided: false, 50, TestContext.Current.CancellationToken)).ToDictionary(v => v.Id);

        listed[gone.Id].Gone.ShouldBeTrue();
        listed[gone.Id].Facts.ShouldBeNull();
        listed[set.Id].Facts.ShouldNotBeNull().Blocker.ShouldBe("it is the default chunk set");
    }

    [Fact]
    public async Task APageOfRequestsGetsTheFiguresForEachRequest()
    {
        // The first source holds more than the second, so figures read for the wrong one would differ.
        await _harness.WriteFileAsync("a.md", Long("alpha"), source: 0);
        await _harness.WriteFileAsync("b.md", IndexingHarness.Prose("beta"), source: 1);
        await _harness.RunIndexAsync(JobKind.Full, cancel: TestContext.Current.CancellationToken);
        await using var db = _harness.NewContext();
        var notes = await AskAsync(db, ProposalKind.Source, "notes");
        var docs = await AskAsync(db, ProposalKind.Source, "docs");
        var set = await AskAsync(db, ProposalKind.ChunkSet, "alt-1");
        var corpus = await AskAsync(db, ProposalKind.Corpus, null);

        var notesChunks = await db.FileChunkStates.Where(s => s.File!.SourceId == "source-1").SumAsync(s => s.ChunkCount, cancellationToken: TestContext.Current.CancellationToken);
        var docsChunks = await db.FileChunkStates.Where(s => s.File!.SourceId == "source-2").SumAsync(s => s.ChunkCount, cancellationToken: TestContext.Current.CancellationToken);
        var setChunks = await db.FileChunkStates.Where(s => s.ChunkSetId == "set-2").SumAsync(s => s.ChunkCount, cancellationToken: TestContext.Current.CancellationToken);
        var setFiles = await db.FileChunkStates.CountAsync(s => s.ChunkSetId == "set-2" && s.ChunkCount > 0, cancellationToken: TestContext.Current.CancellationToken);
        notesChunks.ShouldBeGreaterThan(docsChunks, "the premise: the two are told apart by their size");

        var listed = (await _harness.NewProposals(db).ListAsync(decided: false, 50, TestContext.Current.CancellationToken)).ToDictionary(v => v.Id);

        listed[notes.Id].Facts.ShouldBe(new ProposalFacts(1, 1, notesChunks, 2, null));
        listed[docs.Id].Facts.ShouldBe(new ProposalFacts(1, 1, docsChunks, 2, null));
        listed[set.Id].Facts.ShouldBe(new ProposalFacts(0, setFiles, setChunks, 1, null));
        listed[corpus.Id].Facts.ShouldBe(new ProposalFacts(2, 2, notesChunks + docsChunks, 2, null));
        listed.Values.ShouldAllBe(v => !v.Gone);
    }

    [Fact]
    public async Task ADocumentRequestIsListedWithTheChunksOfThatDocument()
    {
        await using var uploads = await IndexingHarness.StartAsync();
        await uploads.SeedCorpusAsync(SourceKind.Upload);
        await using var db = uploads.NewContext();
        var documents = uploads.NewDocumentService(db);
        var corpus = await db.Corpora.Include(c => c.Sources).Include(c => c.ChunkSets)
            .FirstAsync(c => c.Id == IndexingHarness.CorpusId, cancellationToken: TestContext.Current.CancellationToken);

        async Task<string> AttachAsync(string name, string text)
        {
            using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(text));
            var stored = await documents.StoreAsync(bytes, name);
            return (await documents.AttachAsync(corpus, stored.Sha256, name)).Id;
        }

        var bigId = await AttachAsync("big.md", Long("one"));
        var smallId = await AttachAsync("small.md", IndexingHarness.Prose("three"));
        await uploads.RunIndexAsync(cancel: TestContext.Current.CancellationToken);
        var bigChunks = await db.FileChunkStates.Where(s => s.FileId == bigId).SumAsync(s => s.ChunkCount, cancellationToken: TestContext.Current.CancellationToken);
        var smallChunks = await db.FileChunkStates.Where(s => s.FileId == smallId).SumAsync(s => s.ChunkCount, cancellationToken: TestContext.Current.CancellationToken);
        bigChunks.ShouldBeGreaterThan(smallChunks, "the premise: the two are told apart by their size");

        var svc = uploads.NewProposals(db);
        var askedBig = (await svc.ProposeAsync(Key(), corpus, ProposalKind.Document, "big.md", "obsolete", TestContext.Current.CancellationToken)).Value!.Proposal;
        var askedSmall = (await svc.ProposeAsync(Key(), corpus, ProposalKind.Document, "small.md", "obsolete", TestContext.Current.CancellationToken)).Value!.Proposal;

        var listed = (await svc.ListAsync(decided: false, 50, TestContext.Current.CancellationToken)).ToDictionary(v => v.Id);

        var sets = corpus.ChunkSets.Count;
        listed[askedBig.Id].Facts.ShouldBe(new ProposalFacts(0, 1, bigChunks, sets, null));
        listed[askedSmall.Id].Facts.ShouldBe(new ProposalFacts(0, 1, smallChunks, sets, null));
    }

    [Fact]
    public async Task ASecondCorpusIsCountedByItselfAndATargetInAnotherCorpusIsGone()
    {
        await IndexAsync();
        await using var db = _harness.NewContext();
        db.Corpora.Add(new Corpus { Id = "corpus-2", Name = "papers", State = CorpusState.Ready, CreatedUtc = DateTime.UtcNow });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var mine = await AskAsync(db, ProposalKind.Corpus, null);

        // Written by hand: the service never records a target outside the corpus it was asked about.
        Proposal Raw(string id, ProposalKind kind, string targetId) => new()
        {
            Id = id,
            CreatedUtc = DateTime.UtcNow,
            TokenId = "k1",
            TokenName = "research-agent",
            CorpusId = "corpus-2",
            CorpusName = "papers",
            Kind = kind,
            TargetId = targetId,
            TargetLabel = targetId,
            Reason = "x",
            Status = ProposalStatus.Pending,
        };
        db.Proposals.AddRange(
            Raw("p-empty", ProposalKind.Corpus, "corpus-2"),
            Raw("p-source", ProposalKind.Source, "source-1"),
            Raw("p-set", ProposalKind.ChunkSet, "set-2"));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var listed = (await _harness.NewProposals(db).ListAsync(decided: false, 50, TestContext.Current.CancellationToken)).ToDictionary(v => v.Id);

        listed[mine.Id].Facts.ShouldNotBeNull().Sources.ShouldBe(2);
        listed["p-empty"].Facts.ShouldBe(new ProposalFacts(0, 0, 0, 0, null), "nothing of the other corpus's is counted");
        foreach (var strayed in new[] { "p-source", "p-set" })
            (listed[strayed].Gone, listed[strayed].Facts).ShouldBe((true, null), $"{strayed} names a target in a different corpus");
    }

    [Fact]
    public async Task AChunkSetThatHasBecomeTheOnlyOneOrHasAJobOnItSaysSoInTheListing()
    {
        await using var db = _harness.NewContext();
        var set = await AskAsync(db, ProposalKind.ChunkSet, "alt-1");
        var svc = _harness.NewProposals(db);

        db.Jobs.Add(new IndexJob
        {
            Id = "job-1",
            CorpusId = IndexingHarness.CorpusId,
            ChunkSetId = "set-2",
            Kind = JobKind.Refresh,
            State = JobState.Queued,
            QueuedUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        (await svc.ListAsync(decided: false, 50, TestContext.Current.CancellationToken)).Single().Facts.ShouldNotBeNull().Blocker.ShouldBe("a job is working on it");

        await db.Jobs.ExecuteUpdateAsync(u => u.SetProperty(j => j.State, JobState.Succeeded), cancellationToken: TestContext.Current.CancellationToken);
        (await svc.ListAsync(decided: false, 50, TestContext.Current.CancellationToken)).Single().Facts.ShouldNotBeNull().Blocker.ShouldBeNull();

        // The other set goes, after the default has moved off it, and this one is all that is left.
        await db.ChunkSets.Where(s => s.Id == "set-1").ExecuteUpdateAsync(u => u.SetProperty(s => s.IsDefault, false), cancellationToken: TestContext.Current.CancellationToken);
        await db.ChunkSets.Where(s => s.Id == "set-2").ExecuteUpdateAsync(u => u.SetProperty(s => s.IsDefault, true), cancellationToken: TestContext.Current.CancellationToken);
        await using (var admin = _harness.NewContext())
            (await _harness.NewConfiguration(admin).RemoveChunkSetAsync(await CorpusAsync(admin), "default", TestContext.Current.CancellationToken)).Refusal.ShouldBeNull();
        (await svc.ListAsync(decided: false, 50, TestContext.Current.CancellationToken)).Single(v => v.Id == set.Id)
            .Facts.ShouldNotBeNull().Blocker.ShouldBe("it is the only chunk set");
    }

    [Fact]
    public async Task DecidedProposalsAreListedNewestFirstWithoutFactsAndTheCountIsWhatIsWaiting()
    {
        await using var db = _harness.NewContext();
        var a = await AskAsync(db, ProposalKind.Source, "docs");
        var b = await AskAsync(db, ProposalKind.ChunkSet, "alt-1");
        var c = await AskAsync(db, ProposalKind.Source, "notes");
        var svc = _harness.NewProposals(db);
        (await svc.PendingCountAsync(TestContext.Current.CancellationToken)).ShouldBe(3);

        await svc.RejectAsync(a.Id, TestContext.Current.CancellationToken);
        await Task.Delay(5, TestContext.Current.CancellationToken);
        await svc.RejectAsync(b.Id, TestContext.Current.CancellationToken);

        (await svc.PendingCountAsync(TestContext.Current.CancellationToken)).ShouldBe(1);
        var decided = await svc.ListAsync(decided: true, 50, TestContext.Current.CancellationToken);
        decided.Select(d => d.Id).ShouldBe([b.Id, a.Id]);
        decided.ShouldAllBe(d => d.Facts == null && d.DecidedUtc != null);
        (await svc.ListAsync(decided: false, 50, TestContext.Current.CancellationToken)).Select(w => w.Id).ShouldBe([c.Id]);
    }
}
