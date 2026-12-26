using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Dexicon.Tests;

/// <summary>
/// Narrowing a search to one source.
///
/// A corpus over a shelf of books has one source per topic folder, and until now there was
/// no way to say "only the AI ones". `pathPrefix` cannot do it: file_path is relative to a
/// SOURCE root, so a source at `manuals/AI` stores its books as bare filenames and no prefix
/// matches the folder they came from. The information was in the index the whole time,
/// source_id is written to every point and indexed as a keyword, and unreachable.
/// </summary>
public sealed class SourceScopedSearchTests : IDisposable
{
    private readonly CatalogDbContext _db;
    private readonly ScopeResolver _scopes;

    public SourceScopedSearchTests()
    {
        var options = new DbContextOptionsBuilder<CatalogDbContext>()
            .UseSqlite($"Data Source=file:{Guid.NewGuid():N}?mode=memory&cache=shared")
            .Options;
        _db = new CatalogDbContext(options);
        _db.Database.OpenConnection();
        _db.Database.EnsureCreated();

        // Sources have a foreign key to their corpus, and a corpus to its tenant.
        _db.Corpora.AddRange(
            new Corpus { Id = "books", Name = "books", CreatedUtc = DateTime.UtcNow },
            new Corpus { Id = "code", Name = "code", CreatedUtc = DateTime.UtcNow });
        _db.SaveChanges();

        _db.Sources.AddRange(
            Source("src-ai", "books", "books/manuals/AI"),
            Source("src-phil", "books", "books/manuals/Philosophy"),
            Source("src-arch", "books", "books/manuals/Architecture"),
            Source("src-other", "code", "src"),
            // An upload source has no root path at all.
            new Source { Id = "src-upload", CorpusId = "books", Kind = SourceKind.Upload, RootPath = null, CreatedUtc = DateTime.UtcNow });
        _db.SaveChanges();

        _scopes = new ScopeResolver(_db);
    }

    private static Source Source(string id, string corpusId, string root) => new()
    {
        Id = id,
        CorpusId = corpusId,
        Kind = SourceKind.Workspace,
        RootPath = root,
        CreatedUtc = DateTime.UtcNow,
    };

    [Fact]
    public async Task OneFolderResolvesToOneSource()
    {
        var ids = await _scopes.SourceIdsAsync(["books"], "books/manuals/AI", TestContext.Current.CancellationToken);

        ids.ShouldBe(["src-ai"]);
    }

    [Fact]
    public async Task AParentFolderResolvesToEverythingBeneathIt()
    {
        // `manuals` should mean the whole shelf, not nothing. Without this a caller has to
        // know every topic folder to search more than one.
        var ids = await _scopes.SourceIdsAsync(["books"], "books/manuals", TestContext.Current.CancellationToken);

        ids.ShouldBe(["src-ai", "src-phil", "src-arch"], ignoreOrder: true);
    }

    [Fact]
    public async Task APrefixThatIsNotAFolderBoundaryDoesNotMatch()
    {
        // "books/manuals/A" must not drag in "books/manuals/AI" and "books/manuals/Architecture" by
        // string prefix. Folder boundaries, not characters.
        await Should.ThrowAsync<ScopeResolutionException>(
            () => _scopes.SourceIdsAsync(["books"], "books/manuals/A"));
    }

    [Fact]
    public async Task LeadingAndTrailingSlashesAreForgiven()
    {
        // list_corpora prints the stored form; a person types whatever looks like a path.
        (await _scopes.SourceIdsAsync(["books"], "/books/manuals/AI/", TestContext.Current.CancellationToken)).ShouldBe(["src-ai"]);
        (await _scopes.SourceIdsAsync(["books"], "books\\manuals\\AI", TestContext.Current.CancellationToken)).ShouldBe(["src-ai"]);
    }

    [Fact]
    public async Task ItCanOnlyNarrowAScopeNeverWidenOne()
    {
        // The security property. Corpus ids come from resolution that already authorised
        // them, so naming another corpus's source must not reach it.
        await Should.ThrowAsync<ScopeResolutionException>(
            () => _scopes.SourceIdsAsync(["books"], "src"));
    }

    [Fact]
    public async Task AnUnknownFolderSaysWhatThereIs()
    {
        // A silent empty result set is indistinguishable from "nothing matched your query".
        //
        // This asserted only that the message repeated the bad path, which is what the name
        // already promised it did not stop at. The roots were in VisibleNames and in no
        // message, so a caller who guessed wrong could only guess again: found by using the
        // MCP surface and guessing wrong.
        var error = await Should.ThrowAsync<ScopeResolutionException>(
            () => _scopes.SourceIdsAsync(["books"], "books/manuals/Rust"));

        error.Message.ShouldContain("books/manuals/Rust");

        // Every root, in the message itself: that is what a caller who guessed wrong reads.
        foreach (var root in new[] { "books/manuals/AI", "books/manuals/Philosophy", "books/manuals/Architecture" })
            error.Message.ShouldContain(root);

        error.VisibleNames.ShouldBe(["books/manuals/AI", "books/manuals/Architecture", "books/manuals/Philosophy"]);
    }

    [Fact]
    public async Task ACorpusOfUploadsAloneSaysSoRatherThanListingNothing()
    {
        // "Sources: ." would read as a formatting bug. An upload has no path, so there is
        // genuinely nothing to suggest, and saying that is the useful answer.
        _db.Sources.RemoveRange(_db.Sources.Where(x => x.CorpusId == "books" && x.RootPath != null));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var error = await Should.ThrowAsync<ScopeResolutionException>(
            () => _scopes.SourceIdsAsync(["books"], "books/manuals/AI"));

        error.Message.ShouldContain("only uploaded documents");
        error.VisibleNames.ShouldBeEmpty();
    }

    [Fact]
    public async Task ASourceAtTheWorkspaceRootIsListedAsASlashThatSelectsIt()
    {
        _db.Sources.Add(Source("src-root", "code", ""));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var error = await Should.ThrowAsync<ScopeResolutionException>(
            () => _scopes.SourceIdsAsync(["code"], "nowhere", TestContext.Current.CancellationToken));

        error.Message.ShouldContain("Sources: /, src.");
        (await _scopes.SourceIdsAsync(["code"], "/", TestContext.Current.CancellationToken)).ShouldBe(["src-root"]);
    }

    [Fact]
    public async Task AnUploadSourceNeverMatchesAFolder()
    {
        // It has no root path. Matching it against one would be matching against null.
        var ids = await _scopes.SourceIdsAsync(["books"], "books/manuals", TestContext.Current.CancellationToken);

        ids.ShouldNotContain("src-upload");
    }

    public void Dispose() => _db.Dispose();
}
