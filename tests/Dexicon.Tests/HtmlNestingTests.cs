using System.Text;
using AngleSharp.Html.Parser;
using Dexicon.Core.Extraction;

namespace Dexicon.Tests;

/// <summary>
/// Deeply nested and very large HTML. The text walk used to recurse and overflowed the stack. The walk keeps
/// its own stack, the parse runs under the extraction clock, which cancels it, and the number of tags is
/// limited because the parser's memory grows with it. No count of nested tags taken beforehand is exact, so
/// none is used: a deep document that parses within the budget is extracted.
/// </summary>
public sealed class HtmlNestingTests
{
    /// <summary>
    /// A budget the inputs below overrun: <see cref="Levels"/> <c>&lt;div&gt;&lt;/span&gt;</c> pairs, which
    /// AngleSharp 1.11.1 nests 512 deep, took 1.2 s to parse on a loaded machine.
    /// </summary>
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(100);

    /// <summary>A budget a document that parses in time cannot spend.</summary>
    private static readonly TimeSpan Roomy = TimeSpan.FromSeconds(10);

    /// <summary>As many as fit under the tag limit, at two tags for each div in the stray end tag inputs.</summary>
    private const int Levels = 490_000;

    private static ExtractedText Extract(
        string html, Encoding? encoding = null, TimeSpan? budget = null, HtmlTextExtractor? extractor = null)
    {
        encoding ??= new UTF8Encoding(false);
        Stream content = new MemoryStream([.. encoding.GetPreamble(), .. encoding.GetBytes(html)]);
        if (budget is { } clock) content = new DeadlineStream(content, clock, "page.html");

        return BoundedCalls.Within(
            BoundedCalls.Generous, () => (extractor ?? new HtmlTextExtractor()).Extract(content, "page.html"));
    }

    private static string Repeat(string markup, int times) => string.Concat(Enumerable.Repeat(markup, times));

    [Fact]
    public void TheWalkOfADeepTreeDoesNotUseTheCallStack()
    {
        // The walk recursed once per level and overflowed at about 3,100 levels. The parser stops nesting long
        // before that, so the tree is built by hand.
        using var document = new HtmlParser().ParseDocument("<html><body></body></html>");
        var top = document.CreateElement("div");
        top.TextContent = "text";
        for (var level = 1; level < 20_000; level++)
        {
            var outer = document.CreateElement("div");
            outer.AppendChild(top);
            top = outer;
        }

        document.Body!.AppendChild(top);
        var text = new StringBuilder();

        HtmlText.AppendBlocks(document.Body, text);

        text.ToString().ShouldBe("text\n");
    }

    [Fact]
    public void DeepMarkupThatParsesInTimeIsExtracted()
    {
        Extract($"<html><body>{Repeat("<div>", 3_000)}text</body></html>", budget: TimeSpan.FromSeconds(60)).Text.ShouldBe("text");
    }

    [Theory]
    [InlineData("<a href=x>l", 600)]
    [InlineData("<h1>l", 600)]
    [InlineData("<p><b>l", 2_000)]
    [InlineData("<form><div>l", 700)]
    [InlineData("<div></span>l", 2_000)]
    public void MarkupAHandWrittenCountOfTagsGotWrongIsExtracted(string unit, int times)
    {
        // Each of these made a scan of the tags either miss the depth or invent it. The parser decides.
        Extract($"<html><body>{Repeat(unit, times)}</body></html>", budget: TimeSpan.FromSeconds(60)).Text.ShouldContain("l");
    }

    [Fact]
    public void ADeepStrayEndTagDocumentStopsAtTheBudget()
    {
        var html = $"<html><body>{Repeat("<div></span>", Levels)}</body></html>";

        Should.Throw<ExtractionTimeoutException>(() => Extract(html, budget: Short));
    }

    [Fact]
    public void NineHundredThousandNestedDivsStopAtTheBudgetWithoutCrashing()
    {
        var html = $"<html><body>{Repeat("<div>", 900_000)}</body></html>";

        Should.Throw<ExtractionTimeoutException>(() => Extract(html, budget: Short));
    }

    [Fact]
    public void ADeepDocumentWrittenAsUtf16StopsAtTheBudgetToo()
    {
        // A scan of the bytes as Latin-1 never saw tags written in UTF-16. The parse reads what the text reader decoded.
        var html = $"<html><body>{Repeat("<div></span>", Levels)}</body></html>";

        Should.Throw<ExtractionTimeoutException>(() => Extract(html, new UnicodeEncoding(false, true), Short));
    }

    [Fact]
    public void ATimeoutFromTheParseCarriesTheCancellationThatEndedIt()
    {
        // The budget has passed when the parse starts and nothing reads the stream, so only the parse can
        // report it, however fast the machine.
        var spent = new DeadlineStream(Stream.Null, TimeSpan.Zero, "page.html");
        var html = $"<html><body>{Repeat("<div>", 900_000)}</body></html>";

        var thrown = Should.Throw<ExtractionTimeoutException>(() => HtmlText.Parse(new HtmlParser(), html, spent));

        thrown.InnerException.ShouldNotBeNull().ShouldBeAssignableTo<OperationCanceledException>();
    }

    [Fact]
    public void ABudgetBeyondWhatTheCancellationTimerTakesIsNoBudget()
    {
        // CancelAfter takes up to about 49 days. A budget of 5,000,000 s made every HTML file unreadable.
        var content = new DeadlineStream(
            new MemoryStream("<html><body><p>kept</p></body></html>"u8.ToArray()), TimeSpan.FromSeconds(5_000_000), "page.html");

        new HtmlTextExtractor().Extract(content, "page.html").Text.ShouldBe("kept");
    }

    // The memory bound: the parse costs 290 to 560 bytes per tag, so the tags are counted before it starts.

    private static string Tags(int count) => $"<html><body>{Repeat("<p>x", count - 4)}</body></html>";

    [Fact]
    public void ADocumentWithExactlyTheMostTagsIsExtracted()
    {
        Extract(Tags(100), extractor: new HtmlTextExtractor(maxTags: 100)).Text.ShouldContain("x");
    }

    [Fact]
    public void ADocumentWithOneTagMoreIsRefused()
    {
        var thrown = Should.Throw<UnreadableDocumentException>(
            () => Extract(Tags(101), extractor: new HtmlTextExtractor(maxTags: 100)));

        thrown.Message.ShouldBe("'page.html' has more than 100 tags, which is over the limit for one document or chapter.");
        thrown.Unexpected.ShouldBeFalse();
    }

    [Fact]
    public void TheTagsOfADocumentWrittenAsUtf16AreCountedToo()
    {
        Should.Throw<UnreadableDocumentException>(
            () => Extract(Tags(101), new UnicodeEncoding(false, true), extractor: new HtmlTextExtractor(maxTags: 100)));
    }

    [Fact]
    public void TheDefaultLimitIsAMillionTags()
    {
        HtmlText.MaxTags.ShouldBe(1_000_000);
    }

    // An undefined entity makes the chapter XML that is not well formed, so the XML check of the package
    // leaves it to the parse, as it does a chapter written as HTML.
    private const string NotXml = "<p>&nbsp;</p>";

    private static ExtractedText Within(byte[] epub, TimeSpan budget, int maxTags = HtmlText.MaxTags) =>
        BoundedCalls.Within(
            BoundedCalls.Generous,
            () => new EpubTextExtractor(maxTags).Extract(new DeadlineStream(new MemoryStream(epub), budget, "book.epub"), "book.epub"));

    [Fact]
    public void AnEpubChapterReadByItsManifestStopsAtTheBudget()
    {
        var epub = TestEpubs.WithAChapter(NotXml + Repeat("<div></span>", Levels));

        Should.Throw<ExtractionTimeoutException>(() => Within(epub, Short));
    }

    [Fact]
    public void AnEpubEntryReadFromTheArchiveStopsAtTheBudget()
    {
        var epub = TestEpubs.WithAnEntry(NotXml + Repeat("<div></span>", Levels));

        Should.Throw<ExtractionTimeoutException>(() => Within(epub, Short));
    }

    [Fact]
    public void AnEpubChapterThatParsesInTimeIsExtracted()
    {
        var epub = TestEpubs.WithAChapter(NotXml + Repeat("<div>", 600) + "<p>kept</p>");

        Within(epub, Roomy).Text.ShouldContain("kept");
    }

    [Fact]
    public void AnEpubEntryThatParsesInTimeIsExtracted()
    {
        var epub = TestEpubs.WithAnEntry(NotXml + Repeat("<div>", 600) + "<p>kept</p>");

        Within(epub, Roomy).Text.ShouldContain("kept");
    }

    // The chapter file holds four tags of its own (html and body, opened and closed).

    [Fact]
    public void AnEpubChapterReadByItsManifestWithExactlyTheMostTagsIsExtracted()
    {
        var epub = TestEpubs.WithAChapter("&nbsp;" + Repeat("<p>x", 96));

        Within(epub, Roomy, maxTags: 100).Text.ShouldContain("x");
    }

    [Fact]
    public void AnEpubChapterReadByItsManifestWithOneTagMoreIsRefused()
    {
        var epub = TestEpubs.WithAChapter("&nbsp;" + Repeat("<p>x", 97));

        Should.Throw<UnreadableDocumentException>(() => Within(epub, Roomy, maxTags: 100))
            .Message.ShouldBe("Chapter 1 has more than 100 tags, which is over the limit for one document or chapter.");
    }

    [Fact]
    public void AnEpubEntryReadFromTheArchiveWithExactlyTheMostTagsIsExtracted()
    {
        var epub = TestEpubs.WithAnEntry("&nbsp;" + Repeat("<p>x", 96));

        Within(epub, Roomy, maxTags: 100).Text.ShouldContain("x");
    }

    [Fact]
    public void AnEpubEntryReadFromTheArchiveWithOneTagMoreIsRefused()
    {
        var epub = TestEpubs.WithAnEntry("&nbsp;" + Repeat("<p>x", 97));

        Should.Throw<UnreadableDocumentException>(() => Within(epub, Roomy, maxTags: 100))
            .Message.ShouldBe("OEBPS/ch1.xhtml has more than 100 tags, which is over the limit for one document or chapter.");
    }
}
