using Dexicon.Core.Catalog;
using Dexicon.Core.Embedding;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Dexicon.Tests;

/// <summary>
/// A probe taken from the Embedding models screen, read back by the indexer.
///
/// The screen probes <c>embeddinggemma:latest</c>; a chunk set records <c>embeddinggemma</c>. The
/// measurement was stored under the name it was requested with and the indexer looked it up by the
/// set's name, so a set never got the context limit its model had been measured to have.
/// </summary>
public sealed class MeasuredModelsTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private CatalogDbContext _db = null!;

    public async ValueTask InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        _db = new CatalogDbContext(new DbContextOptionsBuilder<CatalogDbContext>()
            .UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private async Task StoreAsync(string model, int contextTokens, string provider = "ollama")
    {
        var row = await MeasuredModels.RowForAsync(_db, new EmbeddingTarget(provider, model));
        row.Dimensions = 768;
        row.ContextTokens = contextTokens;
        row.MeasuredUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync();
    }

    [Fact]
    public async Task AMeasurementTakenUnderTheTaggedNameIsFoundForASetRecordedWithoutIt()
    {
        await StoreAsync("embeddinggemma:latest", 2048);

        var found = await MeasuredModels.ForAsync(_db, new EmbeddingTarget("ollama", "embeddinggemma"), TestContext.Current.CancellationToken);

        found.ShouldNotBeNull().ContextTokens.ShouldBe(2048);
    }

    [Fact]
    public async Task AMeasurementTakenUnderTheBareNameIsFoundForASetRecordedWithTheTag()
    {
        await StoreAsync("embeddinggemma", 2048);

        var found = await MeasuredModels.ForAsync(_db, new EmbeddingTarget("ollama", "embeddinggemma:latest"), TestContext.Current.CancellationToken);

        found.ShouldNotBeNull().ContextTokens.ShouldBe(2048);
    }

    [Fact]
    public async Task ProbingBothSpellingsWritesOneRowAndTheLaterProbeWins()
    {
        await StoreAsync("embeddinggemma", 2048);
        await StoreAsync("embeddinggemma:latest", 1024);

        (await _db.ModelMeasurements.Select(m => m.Model).ToListAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBe(["embeddinggemma"]);
        (await MeasuredModels.ForAsync(_db, new EmbeddingTarget("ollama", "embeddinggemma"), TestContext.Current.CancellationToken))
            .ShouldNotBeNull().ContextTokens.ShouldBe(1024);
    }

    [Fact]
    public async Task AMeasurementIsFoundUnderAnyLetterCaseOfTheName()
    {
        await StoreAsync("EmbeddingGemma:LATEST", 2048);

        (await _db.ModelMeasurements.Select(m => m.Model).ToListAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBe(["embeddinggemma"]);
        foreach (var name in new[] { "embeddinggemma", "EmbeddingGemma", "EMBEDDINGGEMMA:latest" })
            (await MeasuredModels.ForAsync(_db, new EmbeddingTarget("ollama", name), TestContext.Current.CancellationToken))
                .ShouldNotBeNull(name).ContextTokens.ShouldBe(2048);
    }

    [Fact]
    public async Task ProbingTwoLetterCasesWritesOneRow()
    {
        await StoreAsync("embeddinggemma", 2048);
        await StoreAsync("EmbeddingGemma", 1024);

        (await _db.ModelMeasurements.Select(m => m.Model).ToListAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBe(["embeddinggemma"]);
        (await MeasuredModels.ForAsync(_db, new EmbeddingTarget("ollama", "embeddinggemma"), TestContext.Current.CancellationToken))
            .ShouldNotBeNull().ContextTokens.ShouldBe(1024);
    }

    [Fact]
    public async Task AnotherTagOrAnotherProviderIsNotTheSameMeasurement()
    {
        // Controls: the lookup must not widen into "any row that starts with the name".
        await StoreAsync("embeddinggemma:latest", 2048);

        (await MeasuredModels.ForAsync(_db, new EmbeddingTarget("ollama", "embeddinggemma:v2"), TestContext.Current.CancellationToken)).ShouldBeNull();
        (await MeasuredModels.ForAsync(_db, new EmbeddingTarget("openai", "embeddinggemma"), TestContext.Current.CancellationToken)).ShouldBeNull();
        (await MeasuredModels.ForAsync(_db, new EmbeddingTarget("ollama", "nomic-embed-text"), TestContext.Current.CancellationToken)).ShouldBeNull();
    }
}
