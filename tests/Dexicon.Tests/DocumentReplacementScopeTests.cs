using Dexicon.Api;
using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Core.Indexing;
using Dexicon.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dexicon.Tests;

/// <summary>
/// Sending different content under a document's name takes that document out of the corpus, so both routes
/// that can do it, upload and attach, need the <c>destroy</c> scope as a detach does. See D-40.
/// </summary>
public sealed class DocumentReplacementScopeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RequestContext As(params string[] scopes) => new()
    {
        Principal = new Principal("k", "agent", scopes.ToHashSet(StringComparer.Ordinal)),
    };

    private static RequestContext Ingester() => As(Scopes.Search, Scopes.Ingest);

    private static RequestContext Destroyer() => As(Scopes.Search, Scopes.Ingest, Scopes.Destroy);

    private static async Task<IndexingHarness> StartAsync()
    {
        var harness = await IndexingHarness.StartAsync("notes");
        await harness.SeedCorpusAsync(SourceKind.Upload);
        return harness;
    }

    private static async Task<IResult> UploadAsync(
        IndexingHarness harness, RequestContext rc, params (string Name, string Text)[] files)
    {
        await using var db = harness.NewContext();
        var body = new MultipartFormDataContent("boundary");
        foreach (var (name, text) in files)
            body.Add(new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(text)), "files", name);

        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.ContentType = body.Headers.ContentType!.ToString();
        http.Request.Body = await body.ReadAsStreamAsync(Ct);

        return await DocumentEndpoints.UploadAsync(
            "notes", http.Request, rc, new ScopeResolver(db), harness.NewDocumentService(db),
            new IndexJobQueue(db, new WorkScheduler(harness.Settings), NullLogger<IndexJobQueue>.Instance),
            harness.Settings, Ct);
    }

    /// <summary>The content hash each document name holds.</summary>
    private static async Task<Dictionary<string, string>> HeldAsync(IndexingHarness harness)
    {
        await using var db = harness.NewContext();
        return await db.Files.ToDictionaryAsync(f => f.RelativePath, f => f.BlobSha256!, Ct);
    }

    private static async Task<int> BlobCountAsync(IndexingHarness harness)
    {
        await using var db = harness.NewContext();
        return await db.Blobs.CountAsync(Ct);
    }

    [Fact]
    public async Task AnIngestKeysReplacementByUploadIsListedAsFailedAndTheDocumentStays()
    {
        await using var harness = await StartAsync();
        await UploadAsync(harness, Ingester(), ("a.txt", "the first version"));
        var before = (await HeldAsync(harness))["a.txt"];

        var result = await UploadAsync(harness, Ingester(), ("a.txt", "the second version"), ("c.txt", "another document"));

        var accepted = result.ShouldBeOfType<Accepted<UploadResponse>>().Value.ShouldNotBeNull();
        accepted.Stored.Select(s => s.FileName).ShouldBe(["c.txt"]);
        var failed = accepted.Failed.ShouldHaveSingleItem();
        failed.File.ShouldBe("a.txt");
        failed.Error.ShouldContain("destroy");
        (await HeldAsync(harness))["a.txt"].ShouldBe(before);
        (await BlobCountAsync(harness)).ShouldBe(2, "the refused content is not kept");
    }

    [Fact]
    public async Task AnUploadOfNothingButRefusedReplacementsIs403()
    {
        await using var harness = await StartAsync();
        await UploadAsync(harness, Ingester(), ("a.txt", "the first version"));
        var before = (await HeldAsync(harness))["a.txt"];

        var result = await UploadAsync(harness, Ingester(), ("a.txt", "the second version"));

        var problem = result.ShouldBeOfType<ProblemHttpResult>();
        problem.StatusCode.ShouldBe(403);
        problem.ProblemDetails.Detail.ShouldNotBeNull().ShouldContain("'a.txt'");
        (await HeldAsync(harness))["a.txt"].ShouldBe(before);
        (await BlobCountAsync(harness)).ShouldBe(1);
    }

    [Fact]
    public async Task AnIngestKeyCanSendTheSameContentAgain()
    {
        await using var harness = await StartAsync();
        await UploadAsync(harness, Ingester(), ("a.txt", "the first version"));

        var result = await UploadAsync(harness, Ingester(), ("a.txt", "the first version"));

        result.ShouldBeOfType<Accepted<UploadResponse>>().Value.ShouldNotBeNull().Failed.ShouldBeEmpty();
        (await BlobCountAsync(harness)).ShouldBe(1);
    }

    [Fact]
    public async Task ADestroyKeyReplacesByUploadAndTheOldContentIsDeleted()
    {
        await using var harness = await StartAsync();
        await UploadAsync(harness, Ingester(), ("a.txt", "the first version"));
        var before = (await HeldAsync(harness))["a.txt"];

        var result = await UploadAsync(harness, Destroyer(), ("a.txt", "the second version"));

        result.ShouldBeOfType<Accepted<UploadResponse>>().Value.ShouldNotBeNull().Failed.ShouldBeEmpty();
        (await HeldAsync(harness))["a.txt"].ShouldNotBe(before);
        (await BlobCountAsync(harness)).ShouldBe(1);
    }

    [Theory]
    [InlineData(false, 403)]
    [InlineData(true, 202)]
    public async Task AttachingOtherContentUnderADocumentsNameNeedsDestroy(bool destroy, int status)
    {
        await using var harness = await StartAsync();
        await UploadAsync(harness, Ingester(), ("a.txt", "the first version"));
        var before = (await HeldAsync(harness))["a.txt"];
        await using var db = harness.NewContext();
        var documents = harness.NewDocumentService(db);

        // Content another corpus holds, which is what a key attaches by hash.
        var papers = (await harness.NewConfiguration(db).CreateCorpusAsync(new CreateCorpusRequest("papers"), Ct)).Value!;
        var other = await documents.StoreAsync(new MemoryStream("the second version"u8.ToArray()), "other.txt", Ct);
        await documents.AttachAsync(papers, other.Sha256, "other.txt", Ct);

        var result = await DocumentEndpoints.AttachAsync(
            "notes", new AttachDocumentRequest(other.Sha256, "a.txt"), destroy ? Destroyer() : Ingester(),
            new ScopeResolver(db), documents, db,
            new IndexJobQueue(db, new WorkScheduler(harness.Settings), NullLogger<IndexJobQueue>.Instance), Ct);

        ((IStatusCodeHttpResult)result).StatusCode.ShouldBe(status);
        await using var check = harness.NewContext();
        var held = await check.Files.SingleAsync(f => f.RelativePath == "a.txt", Ct);
        held.BlobSha256.ShouldBe(destroy ? other.Sha256 : before);
    }
}
