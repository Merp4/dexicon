using System.Text;
using Dexicon.Core.Catalog;
using Dexicon.Core.Indexing;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace Dexicon.Tests;

/// <summary>
/// UTF-16 text in a workspace folder, as SQL Server writes its generated scripts. Every other byte of it is NUL,
/// which is what the binary test looks for, so the byte order mark has to be read first.
/// </summary>
public sealed class Utf16WorkspaceFileTests
{
    private const string Script = "CREATE TABLE dbo.Invoices (Id int NOT NULL);\r\n-- café\r\n";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AUtf16FileWithAByteOrderMarkIsIndexedAsItsText(bool bigEndian)
    {
        await using var harness = await IndexingHarness.StartAsync("sql");
        await harness.SeedCorpusAsync(SourceKind.Workspace);
        var encoding = new UnicodeEncoding(bigEndian, byteOrderMark: true);
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(Path.Combine(harness.SourceDirectory, "schema.sql"), Script, encoding, ct);

        await harness.RunIndexAsync(cancel: ct);

        await using var db = harness.NewContext();
        var set = await db.ChunkSets.SingleAsync(ct);
        var chunks = await harness.Vectors.GetFileChunksAsync(IndexingHarness.Collection, set.Id, "schema.sql", ct);
        var text = chunks.ShouldHaveSingleItem().Content;
        text.ShouldContain("CREATE TABLE dbo.Invoices (Id int NOT NULL);");
        text.ShouldContain("-- café");
        text.ShouldNotContain("\0");
    }

    [Fact]
    public void AFileWithNulBytesAndNoByteOrderMarkIsStillBinary() =>
        WorkspaceWalker.LooksBinary([0x41, 0x00, 0x42, 0x00]).ShouldBeTrue();
}
