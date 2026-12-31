using System.Text;
using Dexicon.Core.Extraction;

namespace Dexicon.Tests;

/// <summary>Jupyter notebooks are indexed as their cells' source.</summary>
public sealed class NotebookTextExtractorTests
{
    private static ExtractedText Extract(string json) =>
        new NotebookTextExtractor().Extract(new MemoryStream(Encoding.UTF8.GetBytes(json)), "a.ipynb");

    [Fact]
    public void CellSourcesAreKeptAndOutputsDropped()
    {
        var result = Extract("""
            {"nbformat":4,"cells":[
              {"cell_type":"markdown","source":["# Loading\n","The data."]},
              {"cell_type":"code","source":[]},
              {"cell_type":"code","source":"load()","outputs":[{"data":{"image/png":"aGVsbG8="}}]}
            ]}
            """);

        result.Text.ShouldBe("# Loading\nThe data.\n\nload()\n\n");
        result.Units.Select(u => u.Number).ShouldBe([1, 3]);
        result.Units[1].StartOffset.ShouldBe(result.Text.IndexOf("load()", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("{\"cells\": [")]
    [InlineData("{\"worksheets\": []}")]
    [InlineData("[1]")]
    public void AFileThatIsNotANotebookIsUnreadable(string json) =>
        Should.Throw<UnreadableDocumentException>(() => Extract(json));

    [Fact]
    public void ANotebookHasAChunkerVersionOfItsOwn() =>
        Dexicon.Core.Indexing.CodeChunker.VersionFor("work/a.ipynb")
            .ShouldNotBe(Dexicon.Core.Indexing.CodeChunker.VersionFor("work/a.json"));

    [Fact]
    public void TheRegistryPicksItByExtension() =>
        ExtractorRegistry.For("work/Analysis.IPYNB").ShouldBeOfType<NotebookTextExtractor>();
}
