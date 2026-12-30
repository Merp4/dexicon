using System.Text.Json;

namespace Dexicon.Tests;

/// <summary>
/// The two OpenAPI documents the build writes, checked as contracts rather than as files.
///
/// Both failure modes are silent. Selecting an endpoint into the integration document
/// with a group name also removes it from the full one under the stock rule, and what
/// notices is the web client, which is generated from the full document and simply loses
/// the method. And an endpoint that gains a group name by being copied from its neighbour
/// joins a published contract without anyone deciding that it should.
///
/// See docs/decisions.md D-29.
/// </summary>
public sealed class IntegrationDocumentTests
{
    /// <summary>
    /// What the integration document describes. Adding a line here is a decision to
    /// support that endpoint for other software; a change that adds one without it fails.
    /// </summary>
    private static readonly string[] Published =
    [
        "/api/context",
        "/api/corpora",
        "/api/corpora/{nameOrId}",
        "/api/corpora/{nameOrId}/reindex",
        "/api/jobs",
        "/api/jobs/{id}",
        "/api/search",
    ];

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Dexicon.slnx"))
                               && !File.Exists(Path.Combine(dir.FullName, "LICENSE")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Could not locate the repository root.");
    }

    private static JsonElement Document(string file) =>
        JsonElement.Parse(File.ReadAllText(
            Path.Combine(RepoRoot(), "clients", "web-ui", file)));

    private static string[] Paths(string file) =>
        [.. Document(file).GetProperty("paths").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)];

    [Fact]
    public void TheIntegrationDocumentDescribesExactlyTheSubset() =>
        Paths("Dexicon_integration.json").ShouldBe(Published);

    [Fact]
    public void TheAdminSurfaceIsNotPublished()
    {
        // The screens' own plumbing. Publishing these as an integration contract would
        // commit the project to the shape of the UI.
        string[] withheld =
        [
            "/api/session", "/api/tokens", "/api/workspaces", "/api/events",
            "/api/embedding-models", "/api/embedding-providers", "/healthz",
        ];

        var published = Paths("Dexicon_integration.json");
        foreach (var path in withheld)
            published.ShouldNotContain(path);
    }

    [Fact]
    public void CreatingAndDeletingACorpusIsNotPublished()
    {
        // GET /api/corpora is in the contract and POST is not, so the check is per method
        // rather than per path.
        var methods = Document("Dexicon_integration.json")
            .GetProperty("paths").GetProperty("/api/corpora")
            .EnumerateObject().Select(m => m.Name).ToList();

        methods.ShouldBe(["get"]);
    }

    [Fact]
    public void TheContextResponseDeclaresWhatItLeftOut()
    {
        // A passage can now be cut to fit, so a caller has to be able to tell a whole block
        // from a shortened one without reading the prose. These fields are the contract
        // that makes the disclosure machine-readable, and losing one would be silent.
        var schema = Document("Dexicon_integration.json")
            .GetProperty("components").GetProperty("schemas");

        var result = schema.GetProperty("ContextResult").GetProperty("properties")
            .EnumerateObject().Select(p => p.Name).ToList();

        result.ShouldContain("partialBlocks");
        result.ShouldContain("truncated");
        result.ShouldContain("droppedHits");

        var citation = schema.GetProperty("Citation").GetProperty("properties")
            .EnumerateObject().Select(p => p.Name).ToList();

        citation.ShouldContain("partial");
        citation.ShouldContain("omittedChars");
        citation.ShouldContain("startLine");
        citation.ShouldContain("endLine");
    }

    [Fact]
    public void TheFullDocumentStillDescribesTheIntegrationEndpoints()
    {
        // The regression this exists for: a group name removes an endpoint from every
        // other document under the stock rule, and the web client is generated from the
        // full one.
        var full = Paths("Dexicon.json");
        foreach (var path in Published)
            full.ShouldContain(path);
    }

    [Fact]
    public void TheFullDocumentIsStillTheWholeSurface()
    {
        var full = Paths("Dexicon.json");

        full.Length.ShouldBeGreaterThan(Published.Length);
        full.ShouldContain("/api/workspaces");
        full.ShouldContain("/api/tokens");
    }

    [Fact]
    public void BothDocumentsRequireABearer()
    {
        foreach (var file in new[] { "Dexicon.json", "Dexicon_integration.json" })
        {
            var doc = Document(file);

            doc.GetProperty("components").GetProperty("securitySchemes")
                .TryGetProperty("bearer", out _).ShouldBeTrue($"{file} declares no bearer scheme");

            doc.TryGetProperty("security", out var security).ShouldBeTrue($"{file} declares no security");
            security.GetArrayLength().ShouldBe(1);
        }
    }

    [Theory]
    [InlineData("Dexicon.json")]
    [InlineData("Dexicon_integration.json")]
    public void ANullTheApiLeavesOutIsNotPublishedAsRequired(string file)
    {
        // The API writes no JSON null (Program.cs), and a record member without a default is published as
        // required, so a client following the document would expect a key the server never sends.
        var checkedMembers = 0;
        var wronglyRequired = new List<string>();
        foreach (var schema in Document(file).GetProperty("components").GetProperty("schemas").EnumerateObject())
        {
            if (!schema.Value.TryGetProperty("properties", out var properties)) continue;
            var required = schema.Value.TryGetProperty("required", out var names)
                ? names.EnumerateArray().Select(e => e.GetString()!).ToHashSet(StringComparer.Ordinal)
                : [];

            foreach (var member in properties.EnumerateObject().Where(p => AllowsNull(p.Value)))
            {
                checkedMembers++;
                if (required.Contains(member.Name)) wronglyRequired.Add($"{schema.Name}.{member.Name}");
            }
        }

        checkedMembers.ShouldBeGreaterThan(10, "the premise: the schemas have members that can be null");
        wronglyRequired.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("ExportedSource", "rootPath")]
    public void AMemberThatARequestIsRefusedWithoutIsPublishedAsRequired(string schemaName, string member)
    {
        var schema = Document("Dexicon.json").GetProperty("components").GetProperty("schemas").GetProperty(schemaName);

        schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ShouldContain(member);
        AllowsNull(schema.GetProperty("properties").GetProperty(member)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("CorpusSummary", "id")]
    [InlineData("JobSummary", "state")]
    [InlineData("SearchHit", "filePath")]
    public void AMemberThatCannotBeNullStaysRequired(string schemaName, string member)
    {
        var schema = Document("Dexicon.json").GetProperty("components").GetProperty("schemas").GetProperty(schemaName);

        schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ShouldContain(member);
    }

    private static bool AllowsNull(JsonElement property) =>
        (property.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Array
            && type.EnumerateArray().Any(t => t.GetString() == "null"))
        || (property.TryGetProperty("oneOf", out var one)
            && one.EnumerateArray().Any(o => o.TryGetProperty("type", out var t) && t.GetString() == "null"));

    [Fact]
    public void BothDocumentsCarryTheSameApiVersion()
    {
        var full = Document("Dexicon.json").GetProperty("info").GetProperty("version").GetString();
        var integration = Document("Dexicon_integration.json")
            .GetProperty("info").GetProperty("version").GetString();

        integration.ShouldBe(full);
    }
}
