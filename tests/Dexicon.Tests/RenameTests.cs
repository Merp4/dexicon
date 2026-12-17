using Dexicon.Api;
using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Dexicon.Tests;

/// <summary>Another name for a corpus or a key, and what follows the name.</summary>
public sealed class RenameTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RequestContext Admin() => new()
    {
        Principal = new Principal("k", "admin", new HashSet<string>(StringComparer.Ordinal) { Scopes.Admin }),
    };

    private static async Task<IndexingHarness> StartAsync()
    {
        var harness = await IndexingHarness.StartAsync("notes");
        await harness.SeedCorpusAsync(SourceKind.Workspace);
        await using var db = harness.NewContext();
        db.Corpora.Add(new Corpus { Id = "corpus-2", Name = "papers", CreatedUtc = DateTime.UtcNow });
        await db.SaveChangesAsync(Ct);
        return harness;
    }

    private static async Task<IResult> RenameAsync(IndexingHarness harness, string from, string to)
    {
        await using var db = harness.NewContext();
        return await CorpusEndpoints.RenameAsync(from, new RenameCorpusRequest(to), Admin(),
            new ScopeResolver(db), db, harness.NewConfiguration(db), harness.Settings, Ct);
    }

    private static async Task<string> NameAsync(IndexingHarness harness)
    {
        await using var db = harness.NewContext();
        return (await db.Corpora.SingleAsync(c => c.Id == IndexingHarness.CorpusId, Ct)).Name;
    }

    private static Proposal Waiting(string id, ProposalKind kind, string label, ProposalStatus status = ProposalStatus.Pending) => new()
    {
        Id = id,
        CreatedUtc = DateTime.UtcNow,
        TokenId = "key-1",
        TokenName = "agent",
        CorpusId = IndexingHarness.CorpusId,
        CorpusName = "notes",
        Kind = kind,
        TargetId = kind == ProposalKind.Corpus ? IndexingHarness.CorpusId : "target",
        TargetLabel = label,
        Reason = "no longer needed",
        Status = status,
    };

    [Theory]
    [InlineData("handbook")]
    [InlineData("  handbook ")]
    [InlineData("Notes")]
    public async Task ACorpusTakesTheNewNameTrimmed(string to)
    {
        await using var harness = await StartAsync();

        var result = await RenameAsync(harness, "notes", to);

        result.ShouldBeOfType<Ok<CorpusUpdated>>().Value.ShouldNotBeNull().Corpus.Name.ShouldBe(to.Trim());
        (await NameAsync(harness)).ShouldBe(to.Trim());
    }

    [Theory]
    [InlineData("papers", 409)]
    [InlineData("PAPERS", 409)]
    [InlineData("corpus-2", 409)]
    [InlineData(" ", 400)]
    [InlineData("notes:fine", 400)]
    [InlineData("two\nlines", 400)]
    public async Task ARefusedNameLeavesTheCorpusAsItWas(string to, int status)
    {
        await using var harness = await StartAsync();

        var result = await RenameAsync(harness, "notes", to);

        result.ShouldBeOfType<ProblemHttpResult>().StatusCode.ShouldBe(status);
        (await NameAsync(harness)).ShouldBe("notes");
    }

    [Fact]
    public async Task ARemovalWaitingForADecisionIsRenamedWithItsCorpus()
    {
        await using var harness = await StartAsync();
        await using (var db = harness.NewContext())
        {
            db.Proposals.AddRange(
                Waiting("p1", ProposalKind.Corpus, "notes"),
                Waiting("p2", ProposalKind.ChunkSet, "fine"),
                Waiting("p3", ProposalKind.Corpus, "notes", ProposalStatus.Rejected));
            await db.SaveChangesAsync(Ct);
        }

        await RenameAsync(harness, "notes", "handbook");

        await using var check = harness.NewContext();
        var rows = await check.Proposals.OrderBy(p => p.Id).Select(p => new { p.CorpusName, p.TargetLabel }).ToListAsync(Ct);
        rows[0].ShouldBe(new { CorpusName = "handbook", TargetLabel = "handbook" });
        rows[1].ShouldBe(new { CorpusName = "handbook", TargetLabel = "fine" });
        rows[2].ShouldBe(new { CorpusName = "notes", TargetLabel = "notes" }, "a decided one is the record of what was asked");
    }

    [Fact]
    public async Task AKeyTakesTheNewNameOnItsNextRequestAndSoDoesItsWaitingRemoval()
    {
        await using var harness = await StartAsync();
        await using var db = harness.NewContext();
        var tokens = new TokenService(db, TimeProvider.System);
        var (row, issued) = await tokens.CreateAsync("agent", [Scopes.Search], null, ct: Ct);
        var proposal = Waiting("p1", ProposalKind.Corpus, "notes");
        proposal.TokenId = row.Id;
        db.Proposals.Add(proposal);
        await db.SaveChangesAsync(Ct);

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var evictor = new MemoryCacheEvictor(cache);
        cache.Set("a cached principal", "agent");

        await using var renaming = harness.NewContext();
        var result = await SystemEndpoints.RenameTokenAsync(row.Id, new RenameTokenRequest(" laptop agent "), Admin(),
            renaming, evictor, NullLogger.Instance, Ct);

        result.ShouldBeOfType<Ok<TokenSummary>>().Value.ShouldNotBeNull().Name.ShouldBe("laptop agent");
        cache.Count.ShouldBe(0, "the name travels on the cached principal");
        await using var check = harness.NewContext();
        (await new TokenService(check, TimeProvider.System).VerifyAsync(issued.Presented, Ct))
            .ShouldNotBeNull().Name.ShouldBe("laptop agent");
        (await check.Proposals.SingleAsync(Ct)).TokenName.ShouldBe("laptop agent");
    }

    [Theory]
    [InlineData(" ", false, 400)]
    [InlineData("two\nlines", false, 400)]
    [InlineData("two\u2028lines", false, 400)]
    [InlineData("other", true, 404)]
    public async Task ARefusedKeyRenameLeavesTheNameAsItWas(string to, bool revoked, int status)
    {
        await using var harness = await StartAsync();
        await using var db = harness.NewContext();
        var tokens = new TokenService(db, TimeProvider.System);
        var (row, _) = await tokens.CreateAsync("agent", [Scopes.Search], null, ct: Ct);
        if (revoked) await tokens.RevokeAsync(row.Id, Ct);

        using var cache = new MemoryCache(new MemoryCacheOptions());
        await using var renaming = harness.NewContext();
        var result = await SystemEndpoints.RenameTokenAsync(row.Id, new RenameTokenRequest(to), Admin(),
            renaming, new MemoryCacheEvictor(cache), NullLogger.Instance, Ct);

        ((IStatusCodeHttpResult)result).StatusCode.ShouldBe(status);
        await using var check = harness.NewContext();
        (await check.Tokens.SingleAsync(t => t.Id == row.Id, Ct)).Name.ShouldBe("agent");
    }

    [Fact]
    public void AKeyNameOverTheLimitIsRefused()
    {
        SystemEndpoints.KeyNameProblem(new string('k', SystemEndpoints.KeyNameMax)).ShouldBeNull();

        SystemEndpoints.KeyNameProblem(new string('k', SystemEndpoints.KeyNameMax + 1))
            .ShouldBeOfType<ProblemHttpResult>().ProblemDetails.Title.ShouldBe("A key name is too long");
    }

    [Theory]
    [InlineData("")]
    [InlineData("tab\there")]
    public async Task ANewKeyIsHeldToTheSameNameRules(string name)
    {
        await using var harness = await StartAsync();
        await using var db = harness.NewContext();
        var keys = await db.Tokens.CountAsync(Ct);

        var result = await SystemEndpoints.CreateTokenAsync(new CreateTokenRequest(name, null, null, null),
            Admin(), new TokenService(db, TimeProvider.System), db, Ct);

        ((IStatusCodeHttpResult)result).StatusCode.ShouldBe(400);
        (await db.Tokens.CountAsync(Ct)).ShouldBe(keys);
    }

    [Fact]
    public async Task AKeyRevokedWhileTheRenameWaitsKeepsItsName()
    {
        await using var harness = await StartAsync();
        await using var db = harness.NewContext();
        var tokens = new TokenService(db, TimeProvider.System);
        var (row, _) = await tokens.CreateAsync("agent", [Scopes.Search], null, ct: Ct);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        await using var renaming = harness.NewContext();

        Task<IResult> rename;
        await ProposalService.Proposing.WaitAsync(Ct);
        try
        {
            rename = SystemEndpoints.RenameTokenAsync(row.Id, new RenameTokenRequest("laptop agent"), Admin(),
                renaming, new MemoryCacheEvictor(cache), NullLogger.Instance, Ct);
            await tokens.RevokeAsync(row.Id, Ct);
        }
        finally
        {
            ProposalService.Proposing.Release();
        }

        ((IStatusCodeHttpResult)await rename).StatusCode.ShouldBe(404);
        await using var check = harness.NewContext();
        (await check.Tokens.SingleAsync(t => t.Id == row.Id, Ct)).Name.ShouldBe("agent");
    }

    [Fact]
    public async Task ARemovalFiledWithTheNamesFromBeforeARenameIsStoredWithTheNewOnes()
    {
        await using var harness = await StartAsync();
        await using var before = harness.NewContext();
        var tokens = new TokenService(before, TimeProvider.System);
        var (row, _) = await tokens.CreateAsync("agent", [Scopes.Search, Scopes.Propose], null, ct: Ct);

        // What a request in flight holds: the corpus and the principal as it read them.
        var corpus = await before.Corpora.AsNoTracking().SingleAsync(c => c.Id == IndexingHarness.CorpusId, Ct);
        var principal = new Principal(row.Id, "agent", new HashSet<string>(StringComparer.Ordinal) { Scopes.Propose });

        await RenameAsync(harness, "notes", "handbook");
        using var cache = new MemoryCache(new MemoryCacheOptions());
        await using var renaming = harness.NewContext();
        await SystemEndpoints.RenameTokenAsync(row.Id, new RenameTokenRequest("laptop agent"), Admin(),
            renaming, new MemoryCacheEvictor(cache), NullLogger.Instance, Ct);

        await using var db = harness.NewContext();
        var filed = await harness.NewProposals(db)
            .ProposeAsync(principal, corpus, ProposalKind.Corpus, null, "no longer needed", Ct);

        filed.Refusal.ShouldBeNull();
        await using var check = harness.NewContext();
        var stored = await check.Proposals.SingleAsync(Ct);
        (stored.CorpusName, stored.TargetLabel, stored.TokenName).ShouldBe(("handbook", "handbook", "laptop agent"));
    }
}
