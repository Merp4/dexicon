using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Core.Documents;
using Dexicon.Infrastructure;
using Dexicon.Mcp;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using Shouldly;

namespace Dexicon.Tests;

/// <summary><c>list_files</c> as an agent calls it: what a corpus holds, a page at a time.</summary>
public sealed class ListFilesToolTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private CatalogDbContext _db = null!;

    public async ValueTask InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        _db = new CatalogDbContext(new DbContextOptionsBuilder<CatalogDbContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();

        _db.Corpora.Add(new Corpus { Id = "c", Name = "books", CreatedUtc = DateTime.UtcNow });
        _db.ChunkSets.Add(Set("set1", "default", isDefault: true));
        _db.Tokens.Add(new ApiToken
        {
            Id = "k",
            Name = "agent",
            TokenHash = [1],
            TokenSalt = [1],
            Scopes = Scopes.Search,
            AllCorpora = true,
            CreatedUtc = DateTime.UtcNow,
        });
        await _db.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private static ChunkSet Set(string id, string name, bool isDefault) => new()
    {
        Id = id,
        CorpusId = "c",
        Name = name,
        IsDefault = isDefault,
        EmbeddingModel = "m",
        EmbeddingDimensions = 8,
        CollectionName = "col",
        BoundaryMode = "blank-line",
        CreatedUtc = DateTime.UtcNow,
    };

    private async Task Source(string id, string? root, SourceKind kind = SourceKind.Workspace)
    {
        _db.Sources.Add(new Source { Id = id, CorpusId = "c", Kind = kind, RootPath = root });
        await _db.SaveChangesAsync();
    }

    private async Task File(string source, string path, FileStatus? status = FileStatus.Indexed, string set = "set1")
    {
        var id = Guid.NewGuid().ToString("n");
        _db.Files.Add(new IndexedFile { Id = id, SourceId = source, RelativePath = path });
        if (status is { } s) _db.FileChunkStates.Add(new FileChunkState { FileId = id, ChunkSetId = set, Status = s });
        await _db.SaveChangesAsync();
    }

    private Task<string> List(string corpus = "books", string? pathContains = null, int limit = 100, int offset = 0,
        params string[] scopes)
    {
        var granted = scopes.Length == 0 ? [Scopes.Search] : scopes;
        var rc = new RequestContext { Principal = new Principal("k", "agent", granted.ToHashSet(StringComparer.Ordinal)) };
        return DexiconTools.ListFilesAsync(rc, new ScopeResolver(_db), _db, corpus, pathContains, limit, offset,
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ACorpusOfOneSourceIsListedByPathAlone()
    {
        await Source("s1", "library");
        await File("s1", "b.pdf");
        await File("s1", "a.pdf");

        (await List()).ShouldBe("'books': files 1-2 of 2.\na.pdf\nb.pdf\n");
    }

    [Fact]
    public async Task SeveralSourcesEachNameTheirFolderOnce()
    {
        await Source("s1", "library");
        await Source("s2", "");
        await Source("s3", null, SourceKind.Upload);
        await Source("s4", "repos/app", SourceKind.GitHistory);
        await File("s1", "a.pdf");
        await File("s1", "b.pdf");
        await File("s2", "notes.md");
        await File("s3", "scan.pdf");
        await File("s4", "commits/2026-01-01-abc");

        var listed = await List();

        listed.ShouldContain("Uploaded files:\n  scan.pdf\n");
        listed.ShouldContain("Source folder /:\n  notes.md\n");
        listed.ShouldContain("Source folder library:\n  a.pdf\n  b.pdf\n");
        listed.ShouldContain("Source folder repos/app (git history):\n  commits/2026-01-01-abc\n");
    }

    [Theory]
    [InlineData(null, "  (not indexed yet)")]
    [InlineData(FileStatus.Pending, "  (not indexed yet)")]
    [InlineData(FileStatus.Empty, "  (no text, not searchable)")]
    [InlineData(FileStatus.Failed, "  (failed to index)")]
    [InlineData(FileStatus.Skipped, "  (skipped)")]
    public async Task AFileThatCannotBeSearchedSaysWhy(FileStatus? status, string mark)
    {
        await Source("s1", "library");
        await File("s1", "a.pdf", status);

        (await List()).ShouldContain($"a.pdf{mark}\n");
    }

    [Fact]
    public async Task ANamedChunkSetMarksFilesAsThatSetHoldsThem()
    {
        _db.ChunkSets.Add(Set("set2", "fine", isDefault: false));
        await Source("s1", "library");
        await File("s1", "a.pdf", FileStatus.Failed, "set2");

        var listed = await List("books:fine");

        listed.ShouldStartWith("'books:fine': ");
        listed.ShouldContain("a.pdf  (failed to index)");
        (await List()).ShouldContain("a.pdf  (not indexed yet)");
    }

    [Fact]
    public async Task PagesNameTheNextOffsetAndCoverEveryFileOnce()
    {
        // Two sources, so that a page boundary falls inside one and the next page repeats its heading.
        await Source("s1", "one");
        await Source("s2", "two");
        foreach (var source in new[] { "s1", "s2" })
            foreach (var path in new[] { "a.md", "b.md", "c.md" })
                await File(source, $"{source}-{path}");

        var first = await List(limit: 4);
        var second = await List(limit: 4, offset: 4);

        first.ShouldContain("files 1-4 of 6.");
        first.ShouldContain("call again with offset: 4.");
        second.ShouldContain("files 5-6 of 6.");
        second.ShouldNotContain("call again");
        second.ShouldContain("Source folder two:\n  s2-b.md\n  s2-c.md\n");
    }

    [Theory]
    [InlineData(0, "files 1-1 of 501.")]
    [InlineData(100_000, "files 1-500 of 501.")]
    public async Task TheLimitIsKeptBetweenOneAndTheMaximum(int limit, string header)
    {
        await Source("s1", "library");
        for (var i = 0; i <= DexiconTools.MaxListedFiles; i++)
            _db.Files.Add(new IndexedFile { Id = $"f{i:d4}", SourceId = "s1", RelativePath = $"{i:d4}.md" });
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        (await List(limit: limit)).ShouldContain(header);
    }

    [Theory]
    [InlineData("papers/")]
    [InlineData("PAPERS\\")]
    public async Task PathContainsKeepsTheFilesWithThatTextInTheirPath(string contains)
    {
        await Source("s1", "library");
        await File("s1", "papers/a.pdf");
        await File("s1", "manuals/b.pdf");

        (await List(pathContains: contains)).ShouldBe($"'books': files 1-1 of 1 with '{contains.Replace('\\', '/')}' in the path.\npapers/a.pdf\n");
    }

    [Fact]
    public async Task NothingToShowIsSaidInOneLine()
    {
        await Source("s1", "library");

        (await List()).ShouldStartWith("No files in 'books'. If a source was just added, index_status(");
        (await List(pathContains: "zzz")).ShouldStartWith("No files in 'books'. If a source was just added, index_status(");

        await File("s1", "a.pdf");

        (await List(pathContains: "zzz")).ShouldBe("No files with 'zzz' in the path in 'books'.");
        (await List(offset: 5)).ShouldBe("No files at offset 5: 'books' has 1.");
    }

    [Theory]
    [InlineData(FileStatus.Empty, "scanned", "has no text: scanned.")]
    [InlineData(FileStatus.Failed, "timed out", "failed to index: timed out.")]
    [InlineData(FileStatus.Skipped, null, "was skipped: no reason was recorded.")]
    [InlineData(FileStatus.Pending, null, "is not indexed yet.")]
    public void AListedFileWithNoTextSaysWhy(FileStatus status, string? detail, string ending) =>
        DexiconTools.Unreadable("a.pdf", "books", (status, detail))!.ShouldEndWith(ending);

    [Fact]
    public void AnUnknownPathHasNoSuchReason()
    {
        DexiconTools.Unreadable("a.pdf", "books", null).ShouldBeNull();
        DexiconTools.Unreadable("a.pdf", "books", (FileStatus.Indexed, null)).ShouldBeNull();
    }

    [Fact]
    public async Task APathWithNoRecordInTheSetIsPendingAndOneInTwoSourcesStillHasAStatus()
    {
        await Source("s1", "one");
        await Source("s2", "two");
        await File("s1", "new.md", status: null);
        await File("s2", "both.pdf", FileStatus.Failed);
        await File("s1", "both.pdf", FileStatus.Empty);
        var reader = new DocumentReader(_db);
        var ct = TestContext.Current.CancellationToken;

        (await reader.StatusAtAsync("c", "set1", "new.md", ct))!.Value.Status.ShouldBe(FileStatus.Pending);
        (await reader.StatusAtAsync("c", "set1", "both.pdf", ct))!.Value.Status.ShouldBe(FileStatus.Empty);
        (await reader.StatusAtAsync("c", "set1", "nosuch.md", ct)).ShouldBeNull();
    }

    [Fact]
    public async Task AKeyWithoutSearchIsRefused() =>
        (await Should.ThrowAsync<McpException>(() => List(scopes: Scopes.Ingest))).Message.ShouldContain("'search'");

    [Fact]
    public async Task AnUnknownCorpusIsRefusedWithTheNamesThatExist() =>
        (await Should.ThrowAsync<McpException>(() => List("nosuch"))).Message.ShouldContain("books");
}
