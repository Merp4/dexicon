using System.Text.Json;
using System.Text.RegularExpressions;
using Dexicon.Core.Catalog;
using Dexicon.Core.Indexing;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace Dexicon.Tests;

/// <summary>
/// What an index pass does when a folder cannot be read, or a file cannot be opened. The walk did not see what is
/// there, so the pass keeps what was indexed from it, and the job reads degraded with the folder named.
/// </summary>
public sealed class UnreadableFolderIndexingTests : IDisposable
{
    private readonly List<string> _denied = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [UnprivilegedLinuxFact]
    public async Task WhatWasIndexedUnderAnUnreadableFolderIsKeptAndTheJobSaysSo()
    {
        await using var harness = await IndexedAsync();
        var top = harness.Vectors.CountFor("top.md");
        var one = harness.Vectors.CountFor("locked/one.md");
        var two = harness.Vectors.CountFor("locked/deeper/two.md");
        File.Delete(Path.Combine(harness.SourceDirectories[0], "gone.md"));
        Deny(harness, "locked");

        var job = await harness.RunIndexAsync(cancel: Ct);

        job.State.ShouldBe(JobState.Degraded);
        job.Error.ShouldNotBeNull();
        job.Error.ShouldContain("Source 'notes' could not read 'locked' (permission denied)");
        job.Error.ShouldContain("with a pattern such as '/locked/'");
        job.Error.ShouldNotContain(harness.SourceDirectories[0]);
        harness.Vectors.CountFor("locked/one.md").ShouldBe(one);
        harness.Vectors.CountFor("locked/deeper/two.md").ShouldBe(two);
        harness.Vectors.CountFor("top.md").ShouldBe(top);
        harness.Vectors.CountFor("gone.md").ShouldBe(0, "a file deleted from a folder that was listed is still removed");
        (await harness.StateOfAsync("locked/one.md")).Status.ShouldBe(FileStatus.Indexed);
        (await StateOfCorpusAsync(harness)).ShouldBe(CorpusState.Unavailable);

        Restore();
        var after = await harness.RunIndexAsync(cancel: Ct);

        after.State.ShouldBe(JobState.Succeeded);
        harness.Vectors.CountFor("locked/one.md").ShouldBe(one);
        (await StateOfCorpusAsync(harness)).ShouldBe(CorpusState.Ready);
    }

    [UnprivilegedLinuxFact]
    public async Task AnUnlistableSourceFolderRemovesNothing()
    {
        await using var harness = await IndexedAsync();
        var held = harness.Vectors.CountFor("top.md") + harness.Vectors.CountFor("locked/one.md");
        Deny(harness, "");

        var job = await harness.RunIndexAsync(JobKind.Full, cancel: Ct);

        job.State.ShouldBe(JobState.Degraded);
        job.Error.ShouldNotBeNull();
        job.Error.ShouldContain("Source 'notes' could not read its folder (permission denied)");
        (harness.Vectors.CountFor("top.md") + harness.Vectors.CountFor("locked/one.md")).ShouldBe(held);
        await using var db = harness.NewContext();
        (await db.Files.CountAsync(Ct)).ShouldBe(4);
    }

    [UnprivilegedLinuxFact]
    public async Task AnUnlistableFolderThatTheRulesExcludeIsNotReported()
    {
        await using var harness = await IndexedAsync();
        await harness.WriteFileAsync(".gitignore", "locked/\n");
        Deny(harness, "locked");

        var job = await harness.RunIndexAsync(cancel: Ct);

        job.State.ShouldBe(JobState.Succeeded);
        harness.Vectors.CountFor("locked/one.md").ShouldBe(0, "an excluded folder leaves the index, readable or not");
    }

    [UnprivilegedLinuxFact]
    public async Task AFileThatCannotBeOpenedKeepsWhatWasIndexedFromIt()
    {
        await using var harness = await IndexedAsync();
        var held = harness.Vectors.CountFor("top.md");
        Deny(harness, "top.md");

        await harness.RunIndexAsync(cancel: Ct);

        harness.Vectors.CountFor("top.md").ShouldBe(held);
        var state = await harness.StateOfAsync("top.md");
        state.StatusDetail?.ShouldNotContain("binary content");
    }

    [UnprivilegedLinuxFact]
    public async Task AFolderThatCanBeListedButNotEnteredKeepsWhatWasIndexed()
    {
        await using var harness = await IndexedAsync();
        var one = harness.Vectors.CountFor("locked/one.md");
        Deny(harness, "locked", UnixFileMode.UserRead);

        var job = await harness.RunIndexAsync(cancel: Ct);

        job.State.ShouldBe(JobState.Degraded, job.Error);
        harness.Vectors.CountFor("locked/one.md").ShouldBe(one);
        harness.Vectors.CountFor("locked/deeper/two.md").ShouldBeGreaterThan(0);
    }

    /// <summary>A transcript is told from other .jsonl files by its first bytes, and only a transcript is read over the size cap.</summary>
    [UnprivilegedLinuxFact]
    public async Task ATranscriptThatCannotBeOpenedKeepsWhatWasIndexedFromIt()
    {
        var record = JsonSerializer.Serialize(new
        {
            type = "user",
            sessionId = "s-1",
            timestamp = "2026-11-12T14:03:00Z",
            message = new { role = "user", content = "Hello." },
        });
        await using var harness = await IndexingHarness.StartAsync("notes");
        await harness.WriteFileAsync("session.jsonl", string.Concat(Enumerable.Repeat(record + "\n", 3000)));
        await harness.SeedCorpusAsync(SourceKind.Workspace);
        await harness.RunIndexAsync(cancel: Ct);
        new FileInfo(Path.Combine(harness.SourceDirectories[0], "session.jsonl")).Length.ShouldBeGreaterThan(262_144);
        var held = harness.Vectors.CountFor("session.jsonl");
        held.ShouldBeGreaterThan(0);
        Deny(harness, "session.jsonl");

        await harness.RunIndexAsync(cancel: Ct);

        harness.Vectors.CountFor("session.jsonl").ShouldBe(held);
    }

    [UnprivilegedLinuxFact]
    public async Task TheSuggestedPatternExcludesThatFolderAndNoOtherOfTheSameName()
    {
        await using var harness = await IndexedAsync();
        Directory.CreateDirectory(Path.Combine(harness.SourceDirectories[0], "other", "locked"));
        await harness.WriteFileAsync("other/locked/three.md", IndexingHarness.Prose("three"));
        await harness.RunIndexAsync(cancel: Ct);
        var three = harness.Vectors.CountFor("other/locked/three.md");
        three.ShouldBeGreaterThan(0);
        Deny(harness, "locked");
        var pattern = Regex.Match((await harness.RunIndexAsync(cancel: Ct)).Error!, "such as '([^']+)'").Groups[1].Value;
        await using (var db = harness.NewContext())
        {
            (await db.Sources.SingleAsync(Ct)).ExcludeGlobs = SourceFilters.Store([pattern]);
            await db.SaveChangesAsync(Ct);
        }

        var job = await harness.RunIndexAsync(cancel: Ct);

        job.State.ShouldBe(JobState.Succeeded, job.Error);
        harness.Vectors.CountFor("locked/one.md").ShouldBe(0);
        harness.Vectors.CountFor("other/locked/three.md").ShouldBe(three);
    }

    [UnprivilegedLinuxFact]
    public async Task AnUnopenableGitignoreKeepsWhatItsFolderHeld()
    {
        await using var harness = await IndexedWithRulesAsync(".gitignore", "*.log\n", "sub/.gitignore", "!keep.log\nsecret.md\n");
        var kept = harness.Vectors.CountFor("sub/keep.log");
        kept.ShouldBeGreaterThan(0);
        Deny(harness, "sub/.gitignore");

        var job = await harness.RunIndexAsync(cancel: Ct);

        job.State.ShouldBe(JobState.Degraded);
        job.Error.ShouldNotBeNull();
        job.Error.ShouldContain("Source 'notes' could not read 'sub/.gitignore' (permission denied), so what was indexed from its folder is kept.");
        job.Error.ShouldContain("with a pattern such as '/sub/'");
        job.Error.ShouldNotContain(harness.SourceDirectories[0]);
        harness.Vectors.CountFor("sub/keep.log").ShouldBe(kept);
        harness.Vectors.CountFor("sub/secret.md").ShouldBe(0, "what the file excluded is not indexed while it cannot be read");
        (await StateOfCorpusAsync(harness)).ShouldBe(CorpusState.Unavailable);

        Restore();
        var after = await harness.RunIndexAsync(cancel: Ct);

        after.State.ShouldBe(JobState.Succeeded, after.Error);
        harness.Vectors.CountFor("sub/keep.log").ShouldBe(kept);
        harness.Vectors.CountFor("sub/secret.md").ShouldBe(0);
    }

    /// <summary>The pattern the job's error offers stops the walk reading the file.</summary>
    [UnprivilegedLinuxFact]
    public async Task ExcludingTheFolderOfAnUnopenableGitignoreClearsIt()
    {
        await using var harness = await IndexedWithRulesAsync(".gitignore", "*.log\n", "sub/.gitignore", "!keep.log\n");
        Deny(harness, "sub/.gitignore");
        await using (var db = harness.NewContext())
        {
            (await db.Sources.SingleAsync(Ct)).ExcludeGlobs = SourceFilters.Store(["/sub/"]);
            await db.SaveChangesAsync(Ct);
        }

        var job = await harness.RunIndexAsync(cancel: Ct);

        job.State.ShouldBe(JobState.Succeeded, job.Error);
        harness.Vectors.CountFor("sub/keep.log").ShouldBe(0);
    }

    [UnprivilegedLinuxFact]
    public Task AnUnopenableRootGitignoreKeepsWhatTheSourceHeld() => AnUnopenableRootRuleFileKeepsEverythingAsync(".gitignore");

    [UnprivilegedLinuxFact]
    public Task AnUnopenableLocalGitExcludeKeepsWhatTheSourceHeld() => AnUnopenableRootRuleFileKeepsEverythingAsync(".git/info/exclude");

    private async Task AnUnopenableRootRuleFileKeepsEverythingAsync(string ruleFile)
    {
        await using var harness = await IndexedWithRulesAsync(ruleFile, "*.log\n!keep.log\nsecret.md\n");
        var kept = harness.Vectors.CountFor("keep.log");
        kept.ShouldBeGreaterThan(0);
        Deny(harness, ruleFile);

        var job = await harness.RunIndexAsync(JobKind.Full, cancel: Ct);

        job.State.ShouldBe(JobState.Degraded);
        job.Error.ShouldNotBeNull();
        job.Error.ShouldContain($"Source 'notes' could not read '{ruleFile}' (permission denied), so what was indexed before is kept.");
        job.Error.ShouldContain("or turn off use_gitignore for the source");
        harness.Vectors.CountFor("keep.log").ShouldBe(kept);
        harness.Vectors.CountFor("secret.md").ShouldBe(0);

        // The other remedy the error offers.
        await using (var db = harness.NewContext())
        {
            (await db.Sources.SingleAsync(Ct)).UseGitignore = false;
            await db.SaveChangesAsync(Ct);
        }

        var after = await harness.RunIndexAsync(cancel: Ct);

        after.State.ShouldBe(JobState.Succeeded, after.Error);
    }

    [UnprivilegedLinuxFact]
    public async Task SeveralUnopenableRuleFilesAreNamedApartFromUnreadableFolders()
    {
        await using var harness = await IndexedAsync();
        await harness.WriteFileAsync("locked/.gitignore", "*.tmp\n");
        await harness.WriteFileAsync("locked/deeper/.gitignore", "*.tmp\n");
        Directory.CreateDirectory(Path.Combine(harness.SourceDirectories[0], "other"));
        await harness.WriteFileAsync("other/.gitignore", "*.tmp\n");
        Directory.CreateDirectory(Path.Combine(harness.SourceDirectories[0], "shut"));
        Deny(harness, "locked/deeper/.gitignore");
        Deny(harness, "other/.gitignore");
        Deny(harness, "shut");

        var job = await harness.RunIndexAsync(cancel: Ct);

        job.Error.ShouldNotBeNull();
        job.Error.ShouldContain("Source 'notes' could not read 'shut' (permission denied), so what was indexed from there is kept.");
        job.Error.ShouldContain(
            "Source 'notes' could not read 'locked/deeper/.gitignore' (permission denied), 'other/.gitignore' (permission denied), " +
            "so what was indexed from their folders is kept. Check that the server can open the files, or exclude their folders");
    }

    [UnprivilegedLinuxFact]
    public async Task ASourceOverAnUnreadableFolderTakesNothingFromTheSourceAbove()
    {
        await using var harness = await IndexedAsync();
        var one = harness.Vectors.CountFor("locked/one.md");
        await AddSourceAsync(harness, "notes/locked");
        Deny(harness, "locked");

        var job = await harness.RunIndexAsync(cancel: Ct);

        job.State.ShouldBe(JobState.Degraded);
        job.Error.ShouldNotBeNull();
        job.Error.ShouldContain("Source 'notes/locked' could not read its folder (permission denied)");
        harness.Vectors.CountFor("locked/one.md", sourceId: Outer).ShouldBe(one);
        harness.Vectors.CountFor("locked/deeper/two.md", sourceId: Outer).ShouldBeGreaterThan(0);

        Restore();
        await ShouldHaveMovedToTheDeeperSourceAsync(harness, one);
    }

    [UnprivilegedLinuxFact]
    public async Task ASourceUnderAnUnreadableFolderTakesNothingFromTheSourceAbove()
    {
        await using var harness = await IndexedAsync();
        var two = harness.Vectors.CountFor("locked/deeper/two.md");
        await AddSourceAsync(harness, "notes/locked/deeper");
        Deny(harness, "locked");

        await harness.RunIndexAsync(cancel: Ct);

        harness.Vectors.CountFor("locked/deeper/two.md", sourceId: Outer).ShouldBe(two);
    }

    [UnprivilegedLinuxFact]
    public async Task AFileTheDeeperSourceCannotOpenStaysWithTheSourceAbove()
    {
        await using var harness = await IndexedAsync();
        var one = harness.Vectors.CountFor("locked/one.md");
        await AddSourceAsync(harness, "notes/locked");
        Deny(harness, "locked/one.md");

        await harness.RunIndexAsync(cancel: Ct);

        harness.Vectors.CountFor("locked/one.md", sourceId: Outer).ShouldBe(one);
        harness.Vectors.CountFor("locked/deeper/two.md", sourceId: Outer).ShouldBe(0, "a file the deeper source read moves");

        Restore();
        await ShouldHaveMovedToTheDeeperSourceAsync(harness, one);
    }

    /// <summary>The folder between can be passed through and not listed, so the deeper source reads and the one above does not.</summary>
    [UnprivilegedLinuxFact]
    public async Task ASourceThatCanReadItsFolderTakesItFromOneThatCannotListTheWayThere()
    {
        await using var harness = await IndexedAsync();
        var one = harness.Vectors.CountFor("locked/one.md");
        var two = harness.Vectors.CountFor("locked/deeper/two.md");
        await AddSourceAsync(harness, "notes/locked/deeper");
        Deny(harness, "locked", UnixFileMode.UserExecute);

        await harness.RunIndexAsync(cancel: Ct);

        harness.Vectors.CountFor("locked/deeper/two.md", sourceId: Outer).ShouldBe(0, "one copy of the file, not two");
        harness.Vectors.CountFor("two.md", sourceId: IndexingHarness.SourceIdFor(1)).ShouldBe(two);
        harness.Vectors.CountFor("locked/one.md", sourceId: Outer).ShouldBe(one);
    }

    [UnprivilegedLinuxFact]
    public async Task ASourceAboveKeepsOnlyThePartADeeperSourceCouldNotRead()
    {
        await using var harness = await IndexedAsync();
        var two = harness.Vectors.CountFor("locked/deeper/two.md");
        await harness.WriteFileAsync("locked/deeper/.gitignore", "*.tmp\n");
        await AddSourceAsync(harness, "notes/locked");
        Deny(harness, "locked/deeper/.gitignore");

        await harness.RunIndexAsync(cancel: Ct);

        harness.Vectors.CountFor("locked/deeper/two.md", sourceId: Outer).ShouldBe(two);
        harness.Vectors.CountFor("locked/one.md", sourceId: Outer).ShouldBe(0, "a file the deeper source read moves");
        harness.Vectors.CountFor("one.md", sourceId: IndexingHarness.SourceIdFor(1)).ShouldBeGreaterThan(0);
    }

    [UnprivilegedLinuxFact]
    public async Task TheDeepestOfThreeSourcesDecidesWhetherAFileMoves()
    {
        await using var harness = await IndexedAsync();
        var two = harness.Vectors.CountFor("locked/deeper/two.md");
        await AddSourceAsync(harness, "notes/locked");
        await AddSourceAsync(harness, "notes/locked/deeper", index: 2);
        Deny(harness, "locked/deeper/two.md");

        await harness.RunIndexAsync(cancel: Ct);

        harness.Vectors.CountFor("locked/deeper/two.md", sourceId: Outer).ShouldBe(two);
        harness.Vectors.CountFor("locked/one.md", sourceId: Outer).ShouldBe(0);
    }

    /// <summary>The deeper source reads nothing above its own root, so a rule file there does not stop it.</summary>
    [UnprivilegedLinuxFact]
    public async Task AnUnopenableRuleFileAboveADeeperSourceLeavesOneCopy()
    {
        await using var harness = await IndexedAsync();
        var one = harness.Vectors.CountFor("locked/one.md");
        await harness.WriteFileAsync(".gitignore", "*.tmp\n");
        await AddSourceAsync(harness, "notes/locked");
        Deny(harness, ".gitignore");

        await harness.RunIndexAsync(cancel: Ct);

        harness.Vectors.CountFor("locked/one.md", sourceId: Outer).ShouldBe(0, "one copy of the file, not two");
        harness.Vectors.CountFor("one.md", sourceId: IndexingHarness.SourceIdFor(1)).ShouldBe(one);
        harness.Vectors.CountFor("top.md", sourceId: Outer).ShouldBeGreaterThan(0);
    }

    /// <summary>The folder between can be listed and not entered, so neither source can read what is under it.</summary>
    [UnprivilegedLinuxFact]
    public async Task ASourceThatCannotBeReachedTakesNothingFromOneThatCanOnlyListTheWayThere()
    {
        await using var harness = await IndexedAsync();
        var two = harness.Vectors.CountFor("locked/deeper/two.md");
        await AddSourceAsync(harness, "notes/locked/deeper");
        // A file directly in the folder would have the whole folder reported, which covers what is under it.
        File.Delete(Path.Combine(harness.SourceDirectories[0], "locked", "one.md"));
        Deny(harness, "locked", UnixFileMode.UserRead);

        await harness.RunIndexAsync(cancel: Ct);

        harness.Vectors.CountFor("locked/deeper/two.md", sourceId: Outer).ShouldBe(two);
    }

    [Fact]
    public async Task AFolderDeletedFromUnderADeeperSourceIsStillRemoved()
    {
        await using var harness = await IndexedAsync();
        await AddSourceAsync(harness, "notes/locked");
        Directory.Delete(Path.Combine(harness.SourceDirectories[0], "locked"), recursive: true);

        await harness.RunIndexAsync(cancel: Ct);

        harness.Vectors.CountFor("locked/one.md").ShouldBe(0);
        harness.Vectors.CountFor("locked/deeper/two.md").ShouldBe(0);
    }

    [UnprivilegedLinuxFact]
    public async Task ASourceWithAnUnopenableGitignoreTakesNothingFromTheSourceAbove()
    {
        await using var harness = await IndexedAsync();
        var one = harness.Vectors.CountFor("locked/one.md");
        await harness.WriteFileAsync("locked/.gitignore", "*.tmp\n");
        await AddSourceAsync(harness, "notes/locked");
        Deny(harness, "locked/.gitignore");

        var job = await harness.RunIndexAsync(cancel: Ct);

        job.State.ShouldBe(JobState.Degraded);
        harness.Vectors.CountFor("locked/one.md", sourceId: Outer).ShouldBe(one);

        Restore();
        await ShouldHaveMovedToTheDeeperSourceAsync(harness, one);
    }

    [Fact]
    public async Task ASourceThatCannotBeIndexedTakesNothingFromTheSourceAbove()
    {
        await using var harness = await IndexedAsync();
        var one = harness.Vectors.CountFor("locked/one.md");
        await harness.WriteFileAsync("locked/.dexiconignore", "[z-a]\n");
        await AddSourceAsync(harness, "notes/locked");

        var job = await harness.RunIndexAsync(cancel: Ct);

        job.State.ShouldBe(JobState.Degraded);
        harness.Vectors.CountFor("locked/one.md", sourceId: Outer).ShouldBe(one);
        harness.Vectors.CountFor("top.md").ShouldBeGreaterThan(0);

        File.Delete(Path.Combine(harness.SourceDirectories[0], "locked", ".dexiconignore"));
        await ShouldHaveMovedToTheDeeperSourceAsync(harness, one);
    }

    private static string Outer => IndexingHarness.SourceIdFor(0);

    /// <summary>Once the deeper source can be read it holds the folder's files and the source above holds none.</summary>
    private static async Task ShouldHaveMovedToTheDeeperSourceAsync(IndexingHarness harness, int one)
    {
        var job = await harness.RunIndexAsync(cancel: Ct);

        job.State.ShouldBe(JobState.Succeeded, job.Error);
        harness.Vectors.CountFor("locked/one.md", sourceId: Outer).ShouldBe(0);
        harness.Vectors.CountFor("one.md", sourceId: IndexingHarness.SourceIdFor(1)).ShouldBe(one);
    }

    private static async Task AddSourceAsync(IndexingHarness harness, string root, int index = 1)
    {
        await using var db = harness.NewContext();
        db.Sources.Add(new Source
        {
            Id = IndexingHarness.SourceIdFor(index),
            CorpusId = IndexingHarness.CorpusId,
            Kind = SourceKind.Workspace,
            RootPath = root,
            CreatedUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>An indexed source holding rule files, given as path and content pairs, and the files they decide on.</summary>
    private static async Task<IndexingHarness> IndexedWithRulesAsync(params string[] rules)
    {
        var harness = await IndexingHarness.StartAsync("notes");
        var root = harness.SourceDirectories[0];
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        Directory.CreateDirectory(Path.Combine(root, ".git", "info"));
        for (var i = 0; i < rules.Length; i += 2) await harness.WriteFileAsync(rules[i], rules[i + 1]);

        var folder = rules.Length > 2 ? "sub/" : "";
        await harness.WriteFileAsync($"{folder}keep.log", IndexingHarness.Prose("keep"));
        await harness.WriteFileAsync($"{folder}secret.md", IndexingHarness.Prose("secret"));
        await harness.SeedCorpusAsync(SourceKind.Workspace);
        (await harness.RunIndexAsync(cancel: Ct)).State.ShouldBe(JobState.Succeeded);
        return harness;
    }

    public void Dispose() => Restore();

    private static async Task<IndexingHarness> IndexedAsync()
    {
        var harness = await IndexingHarness.StartAsync("notes");
        Directory.CreateDirectory(Path.Combine(harness.SourceDirectories[0], "locked", "deeper"));
        await harness.WriteFileAsync("top.md", IndexingHarness.Prose("top"));
        await harness.WriteFileAsync("gone.md", IndexingHarness.Prose("gone"));
        await harness.WriteFileAsync("locked/one.md", IndexingHarness.Prose("one"));
        await harness.WriteFileAsync("locked/deeper/two.md", IndexingHarness.Prose("two"));
        await harness.SeedCorpusAsync(SourceKind.Workspace);
        (await harness.RunIndexAsync(cancel: Ct)).State.ShouldBe(JobState.Succeeded);
        harness.Vectors.CountFor("locked/one.md").ShouldBeGreaterThan(0);
        return harness;
    }

    private static async Task<CorpusState> StateOfCorpusAsync(IndexingHarness harness)
    {
        await using var db = harness.NewContext();
        return (await db.Corpora.FirstAsync(Ct)).State;
    }

    private void Deny(IndexingHarness harness, string relative, UnixFileMode mode = UnixFileMode.None)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("permission bits refuse a read on Linux only");

        var path = Path.Combine(harness.SourceDirectories[0], relative);
        _denied.Add(path);
        File.SetUnixFileMode(path, mode);
    }

    /// <summary>Gives the permissions back, so that the harness can delete its folder.</summary>
    private void Restore()
    {
        if (OperatingSystem.IsWindows()) return;

        foreach (var path in _denied.Where(p => File.Exists(p) || Directory.Exists(p)))
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _denied.Clear();
    }
}
