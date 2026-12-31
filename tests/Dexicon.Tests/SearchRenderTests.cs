using Dexicon.Core.Catalog;
using Dexicon.Core.Search;
using Dexicon.Mcp;

namespace Dexicon.Tests;

/// <summary>
/// What search_index actually says to an agent.
///
/// Most MCP clients show this text verbatim, so it IS the product's interface for the
/// only caller that matters. It had no tests at all, which is how a hit in a book came to
/// be cited as `book.epub#chapter=7` and nothing else: a correct citation that an agent
/// cannot do anything further with, because the tool for reading on takes a line.
/// </summary>
public sealed class SearchRenderTests
{
    private static SearchHit Hit(
        string path,
        int startLine = 10,
        int endLine = 20,
        int? page = null,
        string? section = null,
        string? sourceRoot = null) => new()
        {
            CorpusId = "c1",
            CorpusName = "library",
            SourceRoot = sourceRoot,
            FilePath = path,
            StartLine = startLine,
            EndLine = endLine,
            Page = page,
            Section = section,
            Content = "the matched text",
            Score = 0.8f,
        };

    private static SearchResult Result(params SearchHit[] hits) => new()
    {
        Query = "a question",
        Mode = SearchMode.Hybrid,
        Scope = [new SearchResult.ScopeEntry("c1", "library", CorpusState.Ready)],
        Hits = hits,
    };

    [Fact]
    public void AQueryAndAPathWithLineBreaksAndEscapesAreShownOnOneLineEach()
    {
        // The query is the caller's, and a path or section can come from a file name that holds a line break.
        var forged = "[10:00:00Z INF] forged";
        var hit = Hit($"a\n{forged}\u001B[2J.md", section: $"s\r\n{forged}", sourceRoot: $"r\n{forged}");
        var result = new SearchResult
        {
            Query = $"q\n{forged}",
            Mode = SearchMode.Hybrid,
            Scope = [new SearchResult.ScopeEntry("c1", "library", CorpusState.Ready)],
            Hits = [hit, Hit("b.md", sourceRoot: "other")],
        };

        var lines = DexiconTools.Render(result).Split('\n');

        lines.ShouldNotContain(l => l.StartsWith(forged, StringComparison.Ordinal));
        lines.ShouldContain(l => l.StartsWith("2 results for \"q ", StringComparison.Ordinal));
        string.Concat(lines).ShouldNotContain("\u001B");
    }

    private static TextLocation Copy(string path, string? sourceRoot = null) =>
        new("c1", "library", "s", sourceRoot, path, $"{path}:10-20", 10, 20);

    [Fact]
    public void AHitNamesTheOtherFilesThatHoldItsText()
    {
        var hit = Hit("notes.md", sourceRoot: "docs");
        hit.SameTextAt = [Copy("a/notes.md", "docs"), Copy("notes.md", "backup")];

        DexiconTools.Render(Result(hit))
            .ShouldContain("   Same text also in: a/notes.md:10-20, notes.md:10-20 (in backup)\n   the matched text\n");
    }

    [Fact]
    public void AHitNamesItsOwnFolderWhenOnlyACopyIsInAnother()
    {
        var hit = Hit("LICENSE", sourceRoot: "repos/a");
        hit.SameTextAt = [Copy("LICENSE", "repos/b")];

        var text = DexiconTools.Render(Result(hit));

        text.ShouldContain("LICENSE:10-20  · in repos/a\n");
        text.ShouldContain("LICENSE:10-20 (in repos/b)\n");
    }

    [Fact]
    public void AHitWithManyCopiesNamesFiveAndCountsTheRest()
    {
        var hit = Hit("notes.md");
        hit.SameTextAt = [.. Enumerable.Range(1, 8).Select(i => Copy($"{i}/notes.md"))];

        DexiconTools.Render(Result(hit)).ShouldContain("5/notes.md:10-20, and 3 more\n");
    }

    [Fact]
    public void ACopyWhosePathHoldsALineBreakStaysOnItsLine()
    {
        var hit = Hit("notes.md");
        hit.SameTextAt = [Copy("a\n[10:00:00Z INF] forged.md")];

        DexiconTools.Render(Result(hit)).Split('\n').ShouldNotContain(l => l.StartsWith("[10:00:00Z", StringComparison.Ordinal));
    }

    [Fact]
    public void AHitFromTheWorkspaceRootNamesItsSourceAsASlash()
    {
        var text = DexiconTools.Render(Result(Hit("README.md", sourceRoot: ""), Hit("a.md", sourceRoot: "docs"), Hit("up.pdf")));

        text.ShouldContain("README.md:10-20  · in /\n");
        text.ShouldContain("a.md:10-20  · in docs\n");
        text.ShouldContain("up.pdf:10-20\n");
    }

    [Fact]
    public void HitsFromTheWorkspaceRootAloneDoNotNameTheirSource() =>
        DexiconTools.Render(Result(Hit("a.md", sourceRoot: ""), Hit("b.md", sourceRoot: ""))).ShouldNotContain("· in");

    [Fact]
    public void ACodeHitIsCitedByLine()
    {
        var text = DexiconTools.Render(Result(Hit("src/Api/Search.cs", 228, 265)));

        text.ShouldContain("src/Api/Search.cs:228-265");
    }

    [Fact]
    public void ABookHitCarriesBothItsCitationAndALineToReadOnFrom()
    {
        // `#chapter=` is the right citation and the wrong argument: get_context centres on
        // a line. Without the line span an agent can find a passage in a book and then has
        // no way to read the next page of it.
        var text = DexiconTools.Render(Result(Hit("moby-dick.epub", 4210, 4260, page: 7)));

        text.ShouldContain("moby-dick.epub#chapter=7");
        text.ShouldContain("lines 4210-4260");
    }

    [Fact]
    public void APdfIsCitedAsAPageAndASlideDeckAsASlide()
    {
        // A confidently wrong citation propagates: it is the part a model repeats verbatim.
        DexiconTools.Render(Result(Hit("report.pdf", page: 14))).ShouldContain("report.pdf#page=14");
        DexiconTools.Render(Result(Hit("deck.pptx", page: 14))).ShouldContain("deck.pptx#slide=14");
    }

    [Fact]
    public void ALineHitIsNotGivenARedundantLineSpan()
    {
        // The citation already is the line span; repeating it would be noise on every hit
        // in every code search.
        var text = DexiconTools.Render(Result(Hit("src/Api/Search.cs", 228, 265)));

        text.ShouldNotContain("lines 228-265");
    }

    [Fact]
    public void NothingFoundSaysWhatToCheck()
    {
        // An empty result is the moment an agent decides the content is not there. It may
        // simply not be indexed yet, and saying so is the difference between retrying and
        // giving up.
        var text = DexiconTools.Render(Result());

        text.ShouldContain("No results");
        text.ShouldContain("index_status");
    }

    [Fact]
    public void DegradationIsAnnouncedRatherThanImplied()
    {
        // Keyword-only results that look like full results are a lie by omission: the
        // absence of a semantic match is not the absence of the content.
        var result = Result(Hit("a.md")) with
        {
            Degraded = true,
            DegradedReason = "Embeddings unavailable; keyword only.",
        };

        DexiconTools.Render(result).ShouldContain("DEGRADED: Embeddings unavailable");
    }

    [Fact]
    public void AMidIndexCorpusSaysSoBeforeTheResults()
    {
        var result = Result(Hit("a.md")) with { Note = "library is still indexing." };

        DexiconTools.Render(result).ShouldContain("library is still indexing.");
    }

    [Fact]
    public void TheCorpusIsNamedOnEachHitOnlyWhenSeveralWereSearched()
    {
        var one = DexiconTools.Render(Result(Hit("a.md")));
        one.ShouldNotContain("[library]");

        var many = Result(Hit("a.md")) with
        {
            Scope =
            [
                new SearchResult.ScopeEntry("c1", "library", CorpusState.Ready),
                new SearchResult.ScopeEntry("c2", "api-repo", CorpusState.Ready),
            ],
        };
        DexiconTools.Render(many).ShouldContain("[library]");
    }

    [Fact]
    public void TwoSourcesHoldingOneFilenameAreToldApart()
    {
        // The books corpus has sources manuals/AI and manuals/Philosophy, and BOTH contain
        // "Installation Guide, 2nd Edition.pdf". Rendered without their folders the two
        // results are identical down to the path, and an agent citing one may be quoting
        // the other.
        var text = DexiconTools.Render(Result(
            Hit("Installation Guide, 2nd Edition.pdf", page: 40, sourceRoot: "manuals/AI"),
            Hit("Installation Guide, 2nd Edition.pdf", page: 61, sourceRoot: "manuals/Philosophy")));

        text.ShouldContain("in manuals/AI");
        text.ShouldContain("in manuals/Philosophy");
    }

    [Fact]
    public void OneSourceDoesNotRepeatItsFolderOnEveryLine()
    {
        // Noise that never disambiguates anything is still noise, and every token of it is
        // read by something paying per token.
        var text = DexiconTools.Render(Result(
            Hit("a.pdf", sourceRoot: "manuals/AI"),
            Hit("b.pdf", sourceRoot: "manuals/AI")));

        text.ShouldNotContain("in manuals/AI");
    }
}
