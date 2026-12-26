using Dexicon.Api;
using Dexicon.Core.Catalog;
using Dexicon.Core.Indexing;
using Dexicon.Core.Search;
using Dexicon.Core.Vectors;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Dexicon.Tests;

/// <summary>
/// The <c>language</c> argument of a search, and the list of languages that the search form offers for it.
/// </summary>
public sealed class SearchLanguagesTests
{
    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData(" , ")]
    public void ABlankArgumentNamesNoLanguage(string? value) => SearchLanguages.Parse(value).ShouldBeEmpty();

    [Fact]
    public void SeveralAreSeparatedByCommasAndSpelledAsTheIndexSpellsThem() =>
        SearchLanguages.Parse(" CSharp, typescript,csharp ,").ShouldBe(["csharp", "typescript"]);

    [Theory]
    [InlineData("C#")]
    [InlineData("csharp,klingon")]
    public void AnUnknownNameIsRefusedWithTheNamesAndIsNotRepeated(string value)
    {
        var message = Should.Throw<UnknownLanguageException>(() => SearchLanguages.Parse(value)).Message;

        message.ShouldContain("csharp, css");
        message.ShouldContain("typescript");
        message.ShouldNotContain("C#");
        message.ShouldNotContain("klingon");
    }

    [Theory]
    [InlineData("a.cs")]
    [InlineData("Dockerfile")]
    [InlineData(".editorconfig")]
    [InlineData("book.pdf")]
    public void EveryDetectedLanguageCanBeAskedFor(string path) =>
        SearchLanguages.Parse(LanguageMap.Detect(path)).ShouldHaveSingleItem();

    [Fact]
    public void TheStoreIsAskedForAnyOfTheLanguages()
    {
        var filter = QdrantVectorStore.BuildFilter(Query(["csharp", "typescript"]));

        filter.Must.Single(c => c.Field?.Key == "language").Field.Match.Keywords.Strings.ShouldBe(["csharp", "typescript"]);
    }

    [Fact]
    public void ASearchWithoutALanguageHasNoLanguageCondition() =>
        QdrantVectorStore.BuildFilter(Query([])).Must.ShouldNotContain(c => c.Field != null && c.Field.Key == "language");

    private static SearchQuery Query(IReadOnlyList<string> languages) => new()
    {
        Text = "tokens",
        CorpusIds = ["c"],
        ChunkSetIds = ["s"],
        CollectionName = "x",
        Languages = languages,
    };

    [Fact]
    public async Task TheListCountsTheFilesOfTheCorporaAskedAboutMostCommonFirst()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db = new CatalogDbContext(new DbContextOptionsBuilder<CatalogDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        foreach (var id in new[] { "a", "b" })
        {
            db.Corpora.Add(new Corpus { Id = id, Name = $"corpus-{id}", CreatedUtc = DateTime.UtcNow });
            db.Sources.Add(new Source { Id = $"s-{id}", CorpusId = id, Kind = SourceKind.Workspace, RootPath = id, CreatedUtc = DateTime.UtcNow });
        }

        void File(string corpus, string path, string? language) =>
            db.Files.Add(new IndexedFile { Id = Guid.NewGuid().ToString("n"), SourceId = $"s-{corpus}", RelativePath = path, Language = language });

        File("a", "1.md", "markdown");
        File("a", "1.cs", "csharp");
        File("a", "2.cs", "csharp");
        File("a", "1.css", "css");
        File("a", "skipped.bin", null);
        File("b", "1.py", "python");
        await db.SaveChangesAsync(ct);

        (await SystemEndpoints.CountLanguagesAsync(db, ["a"], ct)).ShouldBe(
            [new LanguageFiles("csharp", 2), new LanguageFiles("css", 1), new LanguageFiles("markdown", 1)]);
        (await SystemEndpoints.CountLanguagesAsync(db, ["b"], ct)).ShouldBe([new LanguageFiles("python", 1)]);
    }
}
