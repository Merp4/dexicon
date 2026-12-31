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
