using Dexicon.Api;
using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Core.Indexing;
using Dexicon.Infrastructure;
using Dexicon.Mcp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using Shouldly;

namespace Dexicon.Tests;

/// <summary>Configuration changes that wait for the administrator (docs/decisions.md D-56).</summary>
public sealed class ConfigRequestTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IndexingHarness _harness = null!;
    private readonly List<string> _folders = [];

    private async Task<IndexingHarness> StartAsync()
    {
        _harness = await IndexingHarness.StartAsync("notes", "docs");
        await _harness.SeedCorpusAsync(SourceKind.Workspace);
        Folder("extra");
        await using var db = _harness.NewContext();
        // The stored key holds what the principal asking with it holds: approval reads it.
        foreach (var key in await db.Tokens.ToListAsync(Ct)) key.Scopes = Scopes.ConfigureWithApproval;
        await db.SaveChangesAsync(Ct);
        return _harness;
    }

    public async ValueTask DisposeAsync()
    {
        if (_harness is not null) await _harness.DisposeAsync();
    }

    private void Folder(string relative) =>
        Directory.CreateDirectory(Path.Combine(_harness.Settings.Value.Indexing.WorkspaceRoot, relative));

    private static RequestContext Asking(string key = "k1") => new()
    {
        Principal = new Principal(key, key, new HashSet<string>(StringComparer.Ordinal) { Scopes.ConfigureWithApproval }),
    };

    private ConfigRequestService Requests(CatalogDbContext db) =>
        new(db, _harness.NewConfiguration(db), new ScopeResolver(db), NullLoggerFactory.Instance, TimeProvider.System);

    private async Task<string> CorpusAsync(
        string corpus, bool create = false, string? description = null, IReadOnlyList<string>? exclude = null,
        bool? gitignore = null, string? folder = null, string? reason = "wanted for the work", RequestContext? rc = null)
    {
        await using var db = _harness.NewContext();
        return await ConfigureTools.ConfigureCorpusAsync(rc ?? Asking(), new ScopeResolver(db), db,
            _harness.NewConfiguration(db), NullLoggerFactory.Instance, corpus, create, description, exclude: exclude,
            gitignore: gitignore, folder: folder, reason: reason, requests: Requests(db), ct: Ct);
    }

    private async Task<string> SourceAsync(
        string corpus, string folder, bool create = false, IReadOnlyList<string>? exclude = null,
        string? reason = "wanted for the work", RequestContext? rc = null)
    {
        await using var db = _harness.NewContext();
        return await ConfigureTools.ConfigureSourceAsync(rc ?? Asking(), new ScopeResolver(db), db,
            _harness.NewConfiguration(db), _harness.Settings, NullLoggerFactory.Instance, corpus, folder, create: create,
            exclude: exclude, reason: reason, requests: Requests(db), ct: Ct);
    }

    private async Task<ConfigRequest> OnlyRequestAsync()
    {
        await using var db = _harness.NewContext();
        return await db.ConfigRequests.AsNoTracking().SingleAsync(Ct);
    }

    private async Task<ConfigOutcome<ConfigRequestView>> ApproveAsync(string? id = null)
    {
        id ??= (await OnlyRequestAsync()).Id;
        await using var db = _harness.NewContext();
        return await Requests(db).ApproveAsync(id, Ct);
    }

    private async Task<ConfigRequestView> OnlyViewAsync(bool decided = false)
    {
        await using var db = _harness.NewContext();
        return (await Requests(db).ListAsync(decided, 10, Ct)).Single();
    }

    private async Task<(int Corpora, int Sources, int Jobs)> CountsAsync()
    {
        await using var db = _harness.NewContext();
        return (await db.Corpora.CountAsync(Ct), await db.Sources.CountAsync(Ct), await db.Jobs.CountAsync(Ct));
    }

    [Fact]
    public async Task AChangeIsRecordedAndNothingElseIsWritten()
    {
        await StartAsync();
        var before = await CountsAsync();

        var reply = await SourceAsync("notes", "extra", create: true);
        await CorpusAsync("papers", create: true);
        await CorpusAsync("notes", description: "Working notes");

        reply.ShouldContain("Nothing has been changed");
        (await CountsAsync()).ShouldBe(before);
        await using var db = _harness.NewContext();
        (await db.Corpora.SingleAsync(c => c.Id == IndexingHarness.CorpusId, Ct)).Description.ShouldBeNull();
        (await db.ConfigRequests.CountAsync(r => r.Status == ProposalStatus.Pending, Ct)).ShouldBe(3);
    }

    [Fact]
    public async Task ApprovingAnAddedFolderAddsItAndQueuesItsRefresh()
    {
        await StartAsync();
        await SourceAsync("notes", "extra", create: true);

        var approved = await ApproveAsync();

        approved.Refusal.ShouldBeNull();
        approved.Value!.Status.ShouldBe("approved");
        await using var db = _harness.NewContext();
        (await db.Sources.CountAsync(s => s.RootPath == "extra", Ct)).ShouldBe(1);
        (await db.Jobs.CountAsync(j => j.Kind == JobKind.Refresh, Ct)).ShouldBe(1);
        (await db.ConfigRequests.SingleAsync(Ct)).Status.ShouldBe(ProposalStatus.Approved);
    }

    [Fact]
    public async Task ApprovingANewCorpusCreatesItWithItsFolderAndGrantsItToTheKey()
    {
        await StartAsync();
        await using (var db = _harness.NewContext())
        {
            // A restricted key, so that the grant has something to show.
            (await db.Tokens.SingleAsync(t => t.Id == "k1", Ct)).AllCorpora = false;
            await db.SaveChangesAsync(Ct);
        }

        await CorpusAsync("papers", create: true, description: "Conference papers", folder: "extra");
        var approved = await ApproveAsync();

        approved.Refusal.ShouldBeNull();
        await using var check = _harness.NewContext();
        var papers = await check.Corpora.SingleAsync(c => c.Name == "papers", Ct);
        papers.Description.ShouldBe("Conference papers");
        (await check.Sources.SingleAsync(s => s.CorpusId == papers.Id, Ct)).RootPath.ShouldBe("extra");
        (await check.TokenCorpora.AnyAsync(t => t.TokenId == "k1" && t.CorpusId == papers.Id, Ct)).ShouldBeTrue();
    }

    [Fact]
    public async Task ASettingTheRequestDidNotNameKeepsWhatItHasWhenItIsApproved()
    {
        await StartAsync();
        await CorpusAsync("notes", description: "Working notes");

        // The administrator changes the filters while the request waits.
        await using (var db = _harness.NewContext())
        {
            var corpus = await db.Corpora.SingleAsync(c => c.Id == IndexingHarness.CorpusId, Ct);
            await _harness.NewConfiguration(db).UpdateCorpusAsync(
                corpus, new UpdateCorpusRequest(Defaults: new CorpusDefaults(null, null, null, ["**/draft/**"])), Ct);
        }

        (await ApproveAsync()).Refusal.ShouldBeNull();

        await using var check = _harness.NewContext();
        var after = await check.Corpora.SingleAsync(c => c.Id == IndexingHarness.CorpusId, Ct);
        (after.Description, after.DefaultExcludeGlobs).ShouldBe(("Working notes", """["**/draft/**"]"""));
    }

    [Fact]
    public async Task ThePreviewKeyChangesWithTheCorpusFiltersAndSources()
    {
        await StartAsync();
        await SourceAsync("notes", "extra", create: true);
        var first = (await OnlyViewAsync()).PreviewKey.ShouldNotBeNull();
        (await OnlyViewAsync()).PreviewKey.ShouldBe(first);

        await using (var db = _harness.NewContext())
        {
            (await db.Corpora.SingleAsync(c => c.Id == IndexingHarness.CorpusId, Ct))
                .DefaultExcludeGlobs = """["*.log"]""";
            await db.SaveChangesAsync(Ct);
        }

        var filtered = (await OnlyViewAsync()).PreviewKey.ShouldNotBeNull();
        filtered.ShouldNotBe(first);

        await using (var db = _harness.NewContext())
        {
            (await db.Sources.FirstAsync(s => s.CorpusId == IndexingHarness.CorpusId, Ct)).MaxFileBytes = 1024;
            await db.SaveChangesAsync(Ct);
        }

        (await OnlyViewAsync()).PreviewKey.ShouldNotBe(filtered);
    }

    [Fact]
    public async Task ARuleThatHasStoppedHoldingByApprovalRefusesIt()
    {
        await StartAsync();
        await SourceAsync("notes", "extra", create: true);

        // With the default off, a new source that follows it would index what .gitignore keeps out.
        await using (var db = _harness.NewContext())
        {
            (await db.Corpora.SingleAsync(c => c.Id == IndexingHarness.CorpusId, Ct)).DefaultUseGitignore = false;
            await db.SaveChangesAsync(Ct);
        }

        (await OnlyViewAsync()).Blocker.ShouldNotBeNull().ShouldContain(".gitignore");
        var approved = await ApproveAsync();

        approved.Refusal.ShouldNotBeNull().Status.ShouldBe(409);
        (await OnlyRequestAsync()).Status.ShouldBe(ProposalStatus.Pending);
        await using var check = _harness.NewContext();
        (await check.Sources.AnyAsync(s => s.RootPath == "extra", Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task WhatWouldBeRefusedIsRefusedWhenItIsAsked()
    {
        await StartAsync();

        (await Should.ThrowAsync<McpException>(() => CorpusAsync("notes", create: true))).Message.ShouldContain("already exists");
        (await Should.ThrowAsync<McpException>(() => SourceAsync("notes", "nowhere", create: true))).Message.ShouldContain("no folder");
        (await Should.ThrowAsync<McpException>(() => CorpusAsync("notes", gitignore: false))).Message.ShouldContain("cannot be turned off");
        (await Should.ThrowAsync<McpException>(() => CorpusAsync("notes", description: "x", reason: null))).Message.ShouldContain("reason");

        await using var db = _harness.NewContext();
        (await db.ConfigRequests.AnyAsync(Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task AKeyWhoseChangesApplyAtOnceSendsNoReason()
    {
        await StartAsync();
        var direct = new RequestContext
        {
            Principal = new Principal("k1", "k1", new HashSet<string>(StringComparer.Ordinal) { Scopes.Configure }),
        };

        (await Should.ThrowAsync<McpException>(() => CorpusAsync("notes", description: "x", rc: direct)))
            .Message.ShouldContain("apply at once");

        await CorpusAsync("notes", description: "Working notes", reason: null, rc: direct);
        await using var db = _harness.NewContext();
        (await db.Corpora.SingleAsync(c => c.Id == IndexingHarness.CorpusId, Ct)).Description.ShouldBe("Working notes");
        (await db.ConfigRequests.AnyAsync(Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task TheSameChangeAskedTwiceWaitsOnce()
    {
        await StartAsync();
        await SourceAsync("notes", "extra", create: true);

        (await SourceAsync("notes", "extra", create: true)).ShouldContain("Already waiting");

        await OnlyRequestAsync();
    }

    [Fact]
    public async Task AChangeThatWouldMoveNothingIsNotFiled()
    {
        await StartAsync();
        await using (var db = _harness.NewContext())
        {
            (await db.Corpora.SingleAsync(c => c.Id == IndexingHarness.CorpusId, Ct)).Description = "Working notes";
            await db.SaveChangesAsync(Ct);
        }

        (await CorpusAsync("notes", description: "Working notes")).ShouldContain("nothing was filed");
        (await CorpusAsync("notes", reason: null)).ShouldContain("nothing was filed", Case.Sensitive,
            "the skill's way of checking a corpus without writing sends no reason");

        await using var check = _harness.NewContext();
        (await check.ConfigRequests.AnyAsync(Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task TheViewSaysWhatIsThereAndWhatWouldBeThere()
    {
        await StartAsync();
        await SourceAsync("notes", "notes", exclude: ["**/bin/**"]);

        var view = await OnlyViewAsync();

        (view.Kind, view.CorpusName, view.Folder, view.Blocker).ShouldBe(("change_source", "notes", "notes", null));
        view.Changes.ShouldBe([new ConfigChangeLine("exclude", "\"**/bin/**\"", "follows the corpus")]);
    }

    [Fact]
    public async Task ASettingSentAtTheValueItHasIsNotAppliedLater()
    {
        await StartAsync();
        await SetCorpusExcludeAsync("**/draft/**");
        await CorpusAsync("notes", description: "Working notes", exclude: ["**/draft/**"]);

        await SetCorpusExcludeAsync("**/private/**");

        (await OnlyViewAsync()).Changes.Select(l => l.Setting).ShouldBe(["description"]);
        (await ApproveAsync()).Refusal.ShouldBeNull();
        await using var db = _harness.NewContext();
        (await db.Corpora.SingleAsync(c => c.Id == IndexingHarness.CorpusId, Ct))
            .DefaultExcludeGlobs.ShouldBe("""["**/private/**"]""");
    }

    private async Task SetCorpusExcludeAsync(params string[] globs)
    {
        await using var db = _harness.NewContext();
        var corpus = await db.Corpora.SingleAsync(c => c.Id == IndexingHarness.CorpusId, Ct);
        await _harness.NewConfiguration(db).UpdateCorpusAsync(
            corpus, new UpdateCorpusRequest(Defaults: new CorpusDefaults(null, null, null, globs)), Ct);
    }

    [Fact]
    public async Task APatternHoldingACommaDoesNotReadAsTheTwoItReplaces()
    {
        await StartAsync();
        await SetCorpusExcludeAsync("**/a/**", "**/b/**");

        await CorpusAsync("notes", exclude: ["**/a/**, **/b/**"]);

        var line = (await OnlyViewAsync()).Changes.Single();
        line.From.ShouldBe("\"**/a/**\", \"**/b/**\"");
        line.To.ShouldBe("\"**/a/**, **/b/**\"");
    }

    [Fact]
    public async Task ALimitThatIsNotAWholeNumberOfKilobytesIsShownAsItIs()
    {
        await StartAsync();
        await using (var db = _harness.NewContext())
        {
            // 0.1 MB, as the UI's size field stores it.
            (await db.Corpora.SingleAsync(c => c.Id == IndexingHarness.CorpusId, Ct)).DefaultMaxFileBytes = 104_858;
            await db.SaveChangesAsync(Ct);
        }

        await using (var db = _harness.NewContext())
            await ConfigureTools.ConfigureCorpusAsync(Asking(), new ScopeResolver(db), db, _harness.NewConfiguration(db),
                NullLoggerFactory.Instance, "notes", maxFileKb: 102, reason: "smaller", requests: Requests(db), ct: Ct);

        (await OnlyViewAsync()).Changes.ShouldBe([new ConfigChangeLine("maxFileKb", "102", "102.4004")]);
    }

    [Fact]
    public async Task TheKindIsRecordedAsItWillBeApplied()
    {
        await StartAsync();
        Folder("app");
        var app = Path.Combine(_harness.Settings.Value.Indexing.WorkspaceRoot, "app");
        using (var init = System.Diagnostics.Process.Start("git", ["init", "--quiet", app]))
            await init.WaitForExitAsync(Ct);

        await using (var db = _harness.NewContext())
            await ConfigureTools.ConfigureSourceAsync(Asking(), new ScopeResolver(db), db, _harness.NewConfiguration(db),
                _harness.Settings, NullLoggerFactory.Instance, "notes", "app", kind: " History ", create: true,
                reason: "the history is needed", requests: Requests(db), ct: Ct);

        (await OnlyViewAsync()).SourceKind.ShouldBe("history");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARequestFromAKeyThatCanNoLongerActIsNotApplied(bool revoked)
    {
        await StartAsync();
        await CorpusAsync("papers", create: true);
        await using (var db = _harness.NewContext())
        {
            var key = await db.Tokens.SingleAsync(t => t.Id == "k1", Ct);
            if (revoked) key.RevokedUtc = DateTime.UtcNow;
            else key.ExpiresUtc = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync(Ct);
        }

        var why = revoked ? "revoked" : "expired";
        (await OnlyViewAsync()).Blocker.ShouldNotBeNull().ShouldContain(why);
        (await ApproveAsync()).Refusal.ShouldNotBeNull().Detail.ShouldContain(why);

        await using var check = _harness.NewContext();
        (await check.Corpora.AnyAsync(c => c.Name == "papers", Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task ARequestFromAKeyThatHasSinceLostItsConfigureScopeIsNotApplied()
    {
        await StartAsync();
        await CorpusAsync("papers", create: true);
        await using (var db = _harness.NewContext())
        {
            (await db.Tokens.SingleAsync(t => t.Id == "k1", Ct)).Scopes = Scopes.Search;
            await db.SaveChangesAsync(Ct);
        }

        (await OnlyViewAsync()).Blocker.ShouldNotBeNull().ShouldContain("may no longer configure");
        (await ApproveAsync()).Refusal.ShouldNotBeNull().Status.ShouldBe(409);

        await using var check = _harness.NewContext();
        (await check.Corpora.AnyAsync(c => c.Name == "papers", Ct)).ShouldBeFalse();
        (await check.ConfigRequests.SingleAsync(Ct)).Status.ShouldBe(ProposalStatus.Pending);
    }

    [Theory]
    [InlineData("**/secr\u200Bets/**", "**/secr⟨U+200B⟩ets/**")]
    [InlineData("a\u202Eb", "a⟨U+202E⟩b")]
    [InlineData("my\u00A0notes", "my⟨U+00A0⟩notes")]
    [InlineData("tab\there", "tab⟨U+0009⟩here")]
    [InlineData("hidden\uFE0F", "hidden⟨U+FE0F⟩")]
    [InlineData("tagged\U000E0041", "tagged⟨U+E0041⟩")]
    [InlineData("filler\u3164", "filler⟨U+3164⟩")]
    [InlineData("⟨U+200B⟩", "⟨U+27E8⟩U+200B⟨U+27E9⟩")]
    [InlineData("plain name, with spaces é 資", "plain name, with spaces é 資")]
    public void ACharacterThatDoesNotShowIsWrittenAsItsCodePoint(string value, string shown) =>
        ConfigRequestService.Visible(value).ShouldBe(shown);

    [Fact]
    public void ADescriptionKeepsItsLineBreaksAndAPatternNamesLetterOutsideAscii()
    {
        ConfigRequestService.Visible("one\r\ntwo\tthree", prose: true).ShouldBe("one\r\ntwo\tthree");
        // A Cyrillic letter that looks like a Latin one.
        ConfigRequestService.Identifier("**/s\u0435crets/**").ShouldBe("**/s\u0435crets/** [non-ASCII: U+0435]");
        ConfigRequestService.Identifier("**/secrets/**").ShouldBe("**/secrets/**");
        // A division slash is not a path separator, so this pattern excludes less than it reads as excluding.
        ConfigRequestService.Identifier("**\u2215*.env").ShouldBe("**\u2215*.env [non-ASCII: U+2215]");
        ConfigRequestService.Identifier("абвгдежзий").ShouldEndWith("U+0437 and 2 more]");
    }

    [Fact]
    public async Task TheViewShowsWhatAPatternHoldsAndThatAnEmptyIncludeListLetsEveryFileIn()
    {
        await StartAsync();
        await using (var db = _harness.NewContext())
        {
            (await db.Corpora.SingleAsync(c => c.Id == IndexingHarness.CorpusId, Ct)).DefaultIncludeGlobs = """["docs/**"]""";
            await db.SaveChangesAsync(Ct);
        }

        await using (var db = _harness.NewContext())
            await ConfigureTools.ConfigureCorpusAsync(Asking(), new ScopeResolver(db), db, _harness.NewConfiguration(db),
                NullLoggerFactory.Instance, "notes", include: [], exclude: ["**/secr\u200Bets/**"],
                reason: "tidy\u202E", requests: Requests(db), ct: Ct);

        var view = await OnlyViewAsync();
        view.Changes.Single(l => l.Setting == "include").To.ShouldBe("none, so every file is included");
        view.Changes.Single(l => l.Setting == "exclude").To.ShouldBe("\"**/secr⟨U+200B⟩ets/**\"");
        view.Reason.ShouldBe("tidy⟨U+202E⟩");
    }

    [Fact]
    public async Task TheSizeLimitCountsWhatWasSent()
    {
        await StartAsync();
        // About 5,000 characters, which the default JSON encoder writes as about 25,000.
        var patterns = Enumerable.Range(0, 180).Select(i => $"**/{new string('資', 20)}{i}/**").ToList();

        await CorpusAsync("notes", exclude: patterns);

        (await OnlyViewAsync()).Changes.Single().Setting.ShouldBe("exclude");
    }

    [Fact]
    public async Task AKeyMovedToTheUnapprovedScopeCanStillHaveItsRequestApproved()
    {
        await StartAsync();
        await CorpusAsync("papers", create: true);
        await using (var db = _harness.NewContext())
        {
            (await db.Tokens.SingleAsync(t => t.Id == "k1", Ct)).Scopes = Scopes.Configure;
            await db.SaveChangesAsync(Ct);
        }

        (await OnlyViewAsync()).Blocker.ShouldBeNull();
        (await ApproveAsync()).Refusal.ShouldBeNull();
    }

    [Fact]
    public async Task ARefusalAtApprovalSaysItIsWordedForTheAgent()
    {
        await StartAsync();
        Folder("leaving");
        await SourceAsync("notes", "leaving", create: true);
        Directory.Delete(Path.Combine(_harness.Settings.Value.Indexing.WorkspaceRoot, "leaving"));

        (await ApproveAsync()).Refusal.ShouldNotBeNull().Detail.ShouldStartWith("The agent's call would be told: ");
    }

    [Fact]
    public async Task ANameTakenSinceTheRequestIsRefusedAsWhatTheAgentWouldBeTold()
    {
        await StartAsync();
        await CorpusAsync("papers", create: true);
        await using (var db = _harness.NewContext())
            (await _harness.NewConfiguration(db).CreateCorpusAsync(new CreateCorpusRequest("papers"), Ct)).Refusal.ShouldBeNull();

        var refused = (await ApproveAsync()).Refusal.ShouldNotBeNull();
        refused.Status.ShouldBe(409);
        refused.Detail.ShouldStartWith("The agent's call would be told: ");
    }

    [Fact]
    public void ARefusalWordedForTheAdministratorIsShownToThemUnlabelled()
    {
        ConfigRequestService.ForApprover(new ConfigRefusal("t", "full detail", 503, AgentDetail: "short"))
            .ShouldBe("full detail");
        ConfigRequestService.ForApprover(new ConfigRefusal("t", "full detail", 409))
            .ShouldBe("The agent's call would be told: full detail");
    }

    [Fact]
    public async Task ACorpusCreatedBeforeALaterStepFailedIsStillRecordedOnItsRequest()
    {
        await StartAsync();
        await CorpusAsync("papers", create: true);
        _harness.Vectors.OnEnsureCollection = () => throw new InvalidOperationException("the vector store is away");

        (await ApproveAsync()).Value.ShouldNotBeNull().Error.ShouldNotBeNull().ShouldContain("a step after it failed");

        await using var db = _harness.NewContext();
        var made = await db.Corpora.SingleAsync(c => c.Name == "papers", Ct);
        (await db.ConfigRequests.SingleAsync(Ct)).CorpusId.ShouldBe(made.Id);
    }

    [Fact]
    public async Task AnApprovedCreationIsListedWithItsCorpus()
    {
        await StartAsync();
        await CorpusAsync("papers", create: true);
        (await ApproveAsync()).Refusal.ShouldBeNull();

        await using var db = _harness.NewContext();
        var corpus = await db.Corpora.SingleAsync(c => c.Name == "papers", Ct);
        (await ConfigRequestService.RenderOwnAsync(db, Asking().Principal!, corpus, Ct)).ShouldContain("create corpus papers");

        // By id, so a rename does not drop it.
        corpus.Name = "handbook";
        await db.SaveChangesAsync(Ct);
        (await ConfigRequestService.RenderOwnAsync(db, Asking().Principal!, corpus, Ct)).ShouldContain("create corpus papers");
    }

    [Fact]
    public async Task WhatIsDecidedIsListedApartFromWhatIsWaiting()
    {
        await StartAsync();
        await SourceAsync("notes", "extra", create: true);
        var id = (await OnlyRequestAsync()).Id;
        await CorpusAsync("papers", create: true);
        await using (var db = _harness.NewContext())
            await Requests(db).RejectAsync(id, Ct);

        (await OnlyViewAsync()).CorpusName.ShouldBe("papers");
        var decided = await OnlyViewAsync(decided: true);
        (decided.Id, decided.Status).ShouldBe((id, "rejected"));
        await using var check = _harness.NewContext();
        (await Requests(check).PendingCountAsync(Ct)).ShouldBe(1);
        var own = await ConfigureTools.ConfigureStatusAsync(Asking(), check, Ct);
        own.ShouldContain("waiting since");
        own.ShouldContain("rejected");
    }

    [Fact]
    public async Task AHistorySettingSentWithKeepIndexedKeepsMaxCommitsBesideIt()
    {
        await StartAsync();
        Folder("app");
        var app = Path.Combine(_harness.Settings.Value.Indexing.WorkspaceRoot, "app");
        using (var init = System.Diagnostics.Process.Start("git", ["init", "--quiet", app]))
            await init.WaitForExitAsync(Ct);
        await using (var db = _harness.NewContext())
        {
            var corpus = await db.Corpora.SingleAsync(c => c.Id == IndexingHarness.CorpusId, Ct);
            var added = await _harness.NewConfiguration(db).AddSourceAsync(corpus,
                new AddSourceRequest("app", GitHistory: true, Git: new GitHistoryOptions { MaxCommits = 500 }), Ct);
            added.Refusal.ShouldBeNull();
        }

        await using (var db = _harness.NewContext())
            await ConfigureTools.ConfigureSourceAsync(Asking(), new ScopeResolver(db), db, _harness.NewConfiguration(db),
                _harness.Settings, NullLoggerFactory.Instance, "notes", "app", kind: "history",
                history: new HistorySettings(MaxCommits: 500, KeepIndexed: true), reason: "keep them",
                requests: Requests(db), ct: Ct);

        (await OnlyViewAsync()).Changes.Select(l => (l.Setting, l.From, l.To))
            .ShouldBe([("maxCommits", "500", "500"), ("keepIndexed", "off", "on")]);
        (await ApproveAsync()).Refusal.ShouldBeNull();
        await using var check = _harness.NewContext();
        var source = await check.Sources.SingleAsync(s => s.RootPath == "app", Ct);
        GitHistoryOptions.FromJson(source.GitOptions).KeepIndexed.ShouldBeTrue();
    }

    [Fact]
    public async Task AHistorySettingSentWithMaxCommitsKeepsKeepIndexedBesideIt()
    {
        await StartAsync();
        Folder("app");
        var app = Path.Combine(_harness.Settings.Value.Indexing.WorkspaceRoot, "app");
        using (var init = System.Diagnostics.Process.Start("git", ["init", "--quiet", app]))
            await init.WaitForExitAsync(Ct);
        await using (var db = _harness.NewContext())
        {
            var corpus = await db.Corpora.SingleAsync(c => c.Id == IndexingHarness.CorpusId, Ct);
            var added = await _harness.NewConfiguration(db).AddSourceAsync(corpus, new AddSourceRequest(
                "app", GitHistory: true, Git: new GitHistoryOptions { MaxCommits = 500, KeepIndexed = true }), Ct);
            added.Refusal.ShouldBeNull();
        }

        await using (var db = _harness.NewContext())
            await ConfigureTools.ConfigureSourceAsync(Asking(), new ScopeResolver(db), db, _harness.NewConfiguration(db),
                _harness.Settings, NullLoggerFactory.Instance, "notes", "app", kind: "history",
                history: new HistorySettings(MaxCommits: 200, KeepIndexed: true), reason: "fewer, and keep them",
                requests: Requests(db), ct: Ct);

        // Stored although it moves nothing now: without it, a later change to it would let the lower cap remove.
        (await OnlyViewAsync()).Changes.Select(l => (l.Setting, l.From, l.To))
            .ShouldBe([("maxCommits", "500", "200"), ("keepIndexed", "on", "on")]);
    }

    [Fact]
    public async Task AFailureAfterTheChangeIsSavedLeavesNoJobThatNothingWillRun()
    {
        await StartAsync();
        await SourceAsync("notes", "extra", create: true);
        await using (var db = _harness.NewContext())
        {
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER refuse_jobs BEFORE INSERT ON jobs BEGIN SELECT RAISE(ABORT, 'disk full'); END", Ct);
        }

        var approved = await ApproveAsync();

        approved.Value.ShouldNotBeNull().Status.ShouldBe("approved");
        approved.Value.Error.ShouldNotBeNull().ShouldContain("a step after it failed");
        await using var check = _harness.NewContext();
        (await check.Sources.CountAsync(s => s.RootPath == "extra", Ct)).ShouldBe(1);
        (await check.Jobs.AnyAsync(Ct)).ShouldBeFalse();
        (await check.ConfigRequests.SingleAsync(Ct)).Error.ShouldNotBeNull();
    }

    [Fact]
    public async Task ApprovingAChangeToARemovedSourceFailsTheRequest()
    {
        await StartAsync();
        await SourceAsync("notes", "notes", exclude: ["**/bin/**"]);
        await using (var db = _harness.NewContext())
        {
            var corpus = await db.Corpora.SingleAsync(c => c.Id == IndexingHarness.CorpusId, Ct);
            await _harness.NewConfiguration(db).RemoveSourceAsync(corpus, IndexingHarness.SourceId, Ct);
        }

        (await OnlyViewAsync()).Gone.ShouldBeTrue();
        var approved = await ApproveAsync();

        approved.Value!.Status.ShouldBe("failed");
    }

    [Fact]
    public async Task ARejectedChangeIsNotAppliedAndCannotBeApprovedAfterwards()
    {
        await StartAsync();
        await SourceAsync("notes", "extra", create: true);
        var id = (await OnlyRequestAsync()).Id;

        await using (var db = _harness.NewContext())
            (await Requests(db).RejectAsync(id, Ct)).Refusal.ShouldBeNull();

        (await ApproveAsync(id)).Refusal.ShouldNotBeNull().Status.ShouldBe(409);
        await using var check = _harness.NewContext();
        (await check.Sources.AnyAsync(s => s.RootPath == "extra", Ct)).ShouldBeFalse();
        (await ConfigureTools.ConfigureStatusAsync(Asking(), check, Ct)).ShouldContain("nothing changed");
    }

    [Fact]
    public async Task AKeyHasAtMostTenChangesWaiting()
    {
        await StartAsync();
        for (var i = 0; i < ConfigRequestService.MaxPendingPerKey; i++)
            await CorpusAsync($"new-{i}", create: true);

        (await Should.ThrowAsync<McpException>(() => CorpusAsync("one-more", create: true))).Message.ShouldContain("10 changes waiting");
    }

    [Fact]
    public async Task RenamingACorpusAndAKeyRenamesWhatIsWaiting()
    {
        await StartAsync();
        await SourceAsync("notes", "extra", create: true);
        await using (var db = _harness.NewContext())
        {
            var corpus = await db.Corpora.SingleAsync(c => c.Id == IndexingHarness.CorpusId, Ct);
            await _harness.NewConfiguration(db).RenameCorpusAsync(corpus, "handbook", Ct);
        }

        var admin = new RequestContext
        {
            Principal = new Principal("admin", "admin", new HashSet<string>(StringComparer.Ordinal) { Scopes.Admin }),
        };
        await using (var db = _harness.NewContext())
            await SystemEndpoints.RenameTokenAsync("k1", new RenameTokenRequest("laptop agent"), admin, db,
                new PrincipalEvictor(), NullLogger.Instance, Ct);

        var view = await OnlyViewAsync();
        (view.CorpusName, view.KeyName).ShouldBe(("handbook", "laptop agent"));
        (await ApproveAsync()).Refusal.ShouldBeNull();
    }

    [Fact]
    public void AKeyIsRefusedBothConfigureScopes()
    {
        SystemEndpoints.UnissuableScopes([Scopes.Configure, Scopes.ConfigureWithApproval]).ShouldNotBeNull();
        SystemEndpoints.UnissuableScopes([Scopes.ConfigureWithApproval, Scopes.Search]).ShouldBeNull();
        Scopes.Bootstrap.ShouldNotContain(Scopes.ConfigureWithApproval, "a value sitting in .env must not carry a grant");
    }

    [Fact]
    public void TheToolsAKeyIsShownFollowItsConfigureScope()
    {
        static IReadOnlySet<string> Hidden(string scope) => ToolVisibility.HiddenFrom(
            new Principal("k", "k", new HashSet<string>(StringComparer.Ordinal) { scope }));

        Hidden(Scopes.ConfigureWithApproval).ShouldNotContain("configure_source");
        Hidden(Scopes.ConfigureWithApproval).ShouldNotContain("configure_status");
        Hidden(Scopes.Configure).ShouldNotContain("configure_source");
        Hidden(Scopes.Configure).ShouldContain("configure_status");
        Hidden(Scopes.Search).ShouldContain("configure_source");
    }
}
