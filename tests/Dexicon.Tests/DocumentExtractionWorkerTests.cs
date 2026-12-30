using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Dexicon.Core.Extraction;

namespace Dexicon.Tests;

/// <summary>Documents read by a child of this program: the real process, started the way the server starts it.</summary>
public sealed class DocumentExtractionWorkerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("dexicon-worker").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static DocumentExtraction Worker(int memoryMb = 512) => new(
        DocumentExtraction.CommandFor(typeof(Program).Assembly.Location, processPath: null), memoryMb);

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static Task<ExtractedText> Html(string path, string? sha, int timeoutSeconds = 60, int memoryMb = 512) =>
        Worker(memoryMb).ExtractAsync(
            new HtmlTextExtractor(), path, sha, "page.html", timeoutSeconds, TestContext.Current.CancellationToken);

    [Fact]
    public async Task TheChildReturnsWhatTheExtractorReads()
    {
        var bytes = Encoding.UTF8.GetBytes("<html><head><title>Kettles</title></head><body><p>Boil water.</p></body></html>");
        var path = Write("page.html", bytes);

        var text = await Html(path, Sha(bytes));

        text.Text.ShouldContain("Boil water.");
        text.Title.ShouldBe("Kettles");
    }

    [Fact]
    public async Task TextInOtherScriptsComesBackAsItWas()
    {
        var path = Write("page.html", Encoding.UTF8.GetBytes("<p>caf\u00e9 \u6c34 \ud83d\ude00</p>"));

        (await Html(path, null)).Text.ShouldContain("caf\u00e9 \u6c34 \ud83d\ude00");
    }

    [Fact]
    public async Task AFileThatCannotBeReadKeepsItsMessageAndVerdict()
    {
        var path = Write("broken.pdf", "not a PDF"u8.ToArray());

        var failure = await Should.ThrowAsync<UnreadableDocumentException>(() => Worker().ExtractAsync(
            new PdfTextExtractor(), path, null, "broken.pdf", 60, TestContext.Current.CancellationToken));

        failure.Message.ShouldContain("broken.pdf");
        failure.InnerException.ShouldBeOfType<ChildException>().TypeName.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task AChildThatCannotBeStartedIsNotAVerdictOnTheFile()
    {
        var path = Write("page.html", "<p>Fine.</p>"u8.ToArray());
        var extraction = new DocumentExtraction(["no-such-program-dexicon"], 0);

        var failure = await Should.ThrowAsync<ExtractionFailedException>(() => extraction.ExtractAsync(
            new HtmlTextExtractor(), path, null, "page.html", 60, TestContext.Current.CancellationToken));

        failure.ShouldNotBeOfType<UnreadableDocumentException>("the file was never read");
        failure.Message.ShouldBe("'page.html' could not be read: the extraction process could not be started.");
    }

    [Fact]
    public async Task ABudgetLongerThanATimerTakesStillReadsTheFile()
    {
        var path = Write("page.html", "<p>Fine.</p>"u8.ToArray());

        (await Html(path, null, timeoutSeconds: int.MaxValue)).Text.ShouldContain("Fine.");
    }

    [Fact]
    public async Task AFileReplacedSinceItWasHashedIsNotReadUnderTheOldHash()
    {
        var path = Write("page.html", "<p>new text</p>"u8.ToArray());

        var failure = await Should.ThrowAsync<ExtractionFailedException>(() => Html(path, Sha("old"u8.ToArray())));

        failure.ShouldNotBeOfType<UnreadableDocumentException>("the next pass reads it again");
        failure.Message.ShouldContain("changed while it was being read");
    }

    [Fact]
    public async Task AChildThatRunsOutOfMemoryFailsTheFileAndNotTheCaller()
    {
        // 30 MB of one paragraph against a 20 MB heap.
        var path = Write("big.html", Encoding.UTF8.GetBytes("<p>" + new string('a', 30_000_000) + "</p>"));

        var failure = await Should.ThrowAsync<ExtractionFailedException>(() => Html(path, null, memoryMb: 20));

        failure.ShouldNotBeOfType<UnreadableDocumentException>("another run may have the memory");
        failure.Message.ShouldContain("DEXICON__INDEXING__EXTRACTIONMEMORYMB");
    }

    [Fact]
    public async Task AnEpubThatRunsOutOfMemoryIsNotReadByTheArchiveFallback()
    {
        // The manifest read loads the image; the fallback would not, and would succeed without the title.
        var path = Write("book.epub", TestEpubs.WithAChapter("<p>Boil water.</p>", imageBytes: 200 << 20));

        var failure = await Should.ThrowAsync<ExtractionFailedException>(() => Worker(64).ExtractAsync(
            new EpubTextExtractor(), path, null, "book.epub", 60, TestContext.Current.CancellationToken));

        failure.ShouldNotBeOfType<UnreadableDocumentException>("another run may have the memory");
        failure.Message.ShouldContain("DEXICON__INDEXING__EXTRACTIONMEMORYMB");
    }

    [Fact]
    public async Task AReplyLargerThanTheServerHoldsFailsTheFile()
    {
        var path = Write("page.html", Encoding.UTF8.GetBytes("<p>" + new string('a', 2_000_000) + "</p>"));
        var extraction = new DocumentExtraction(
            DocumentExtraction.CommandFor(typeof(Program).Assembly.Location, processPath: null), 512, maxReplyBytes: 1 << 20);

        var failure = await Should.ThrowAsync<UnreadableDocumentException>(() => extraction.ExtractAsync(
            new HtmlTextExtractor(), path, null, "page.html", 60, TestContext.Current.CancellationToken));

        failure.Message.ShouldBe("'page.html' could not be read: its text is larger than 1 MB.");
    }

    [Fact]
    public async Task APageTreeThatOverflowsTheStackFailsTheFileAndNotTheCaller()
    {
        // Each node of the tree holds the next. The PDF library walks them by recursion, so without the child
        // this file ends the server.
        var path = Write("deep.pdf", NestedPages(depth: 100_000));

        var failure = await Should.ThrowAsync<UnreadableDocumentException>(() => Worker().ExtractAsync(
            new PdfTextExtractor(), path, null, "deep.pdf", 120, TestContext.Current.CancellationToken));

        failure.Message.ShouldContain("nested too deeply");
    }

    /// <summary>A catalogue, then <paramref name="depth"/> page tree nodes in a chain, then one page.</summary>
    private static byte[] NestedPages(int depth)
    {
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();

        void Add(string body)
        {
            offsets.Add(pdf.Length);
            pdf.Append(offsets.Count).Append(" 0 obj\n").Append(body).Append("\nendobj\n");
        }

        Add("<</Type/Catalog/Pages 2 0 R>>");
        for (var i = 2; i < depth + 2; i++)
            Add($"<</Type/Pages{(i > 2 ? $"/Parent {i - 1} 0 R" : "")}/Kids[{i + 1} 0 R]/Count 1>>");
        Add($"<</Type/Page/Parent {depth + 1} 0 R/MediaBox[0 0 10 10]>>");

        var xref = pdf.Length;
        pdf.Append("xref\n0 ").Append(offsets.Count + 1).Append("\n0000000000 65535 f \n");
        foreach (var offset in offsets) pdf.Append(offset.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        pdf.Append("trailer\n<</Size ").Append(offsets.Count + 1).Append("/Root 1 0 R>>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }

    [Fact]
    public async Task CancellingTheCallerStopsTheChild()
    {
        var path = Write("page.html", "<p>text</p>"u8.ToArray());
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => Worker().ExtractAsync(
            new HtmlTextExtractor(), path, null, "page.html", 60, cancelled.Token));
    }

    [Fact]
    public void TheHostRunsItsOwnExecutableOrTheDotnetHost()
    {
        var dll = Path.Combine("app", "Dexicon.dll");

        DocumentExtraction.CommandFor(dll, Path.Combine("app", "Dexicon.exe")).ShouldBe([Path.Combine("app", "Dexicon.exe")]);
        DocumentExtraction.CommandFor(dll, Path.Combine("sdk", "dotnet")).ShouldBe([Path.Combine("sdk", "dotnet"), dll]);
        DocumentExtraction.CommandFor(dll, Path.Combine("tests", "testhost.exe")).ShouldBe(["dotnet", dll]);
    }
}
