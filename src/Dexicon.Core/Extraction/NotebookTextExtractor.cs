using System.Text;
using System.Text.Json;

namespace Dexicon.Core.Extraction;

/// <summary>
/// A Jupyter notebook (nbformat 4) as its cells' source, one unit per cell. Outputs and metadata are
/// left out: read as plain text, a notebook is mostly JSON punctuation, output logs and base64 images.
/// </summary>
public sealed class NotebookTextExtractor : ITextExtractor
{
    public bool CanHandle(string extension) => extension == ".ipynb";

    public ExtractedText Extract(Stream content, string fileName)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("cells", out var cells)
                || cells.ValueKind != JsonValueKind.Array)
            {
                throw new UnreadableDocumentException(
                    $"'{fileName}' has no cell list. Open it in Jupyter and save it again to convert it to notebook format 4.");
            }

            var text = new StringBuilder();
            var units = new List<ExtractedUnit>();
            var number = 0;
            foreach (var cell in cells.EnumerateArray())
            {
                // Numbered by position, empty cells included, so a citation matches the notebook.
                number++;
                var source = SourceOf(cell);
                if (string.IsNullOrWhiteSpace(source)) continue;

                units.Add(new ExtractedUnit(number, text.Length));
                text.Append(source.ReplaceLineEndings("\n").TrimEnd('\n')).Append("\n\n");
            }

            return units.Count == 0 ? ExtractedText.Empty : new ExtractedText(text.ToString(), units);
        }
        catch (Exception ex) when (ex is not ExtractionFailedException)
        {
            throw ExtractionFailures.Of(
                $"'{fileName}' could not be read as a Jupyter notebook.", null, "JSON reader", ex);
        }
    }

    /// <summary>A cell's source is one string or a list of lines that keep their line endings.</summary>
    private static string SourceOf(JsonElement cell)
    {
        if (cell.ValueKind != JsonValueKind.Object || !cell.TryGetProperty("source", out var source)) return "";

        return source.ValueKind switch
        {
            JsonValueKind.String => source.GetString() ?? "",
            JsonValueKind.Array => string.Concat(source.EnumerateArray()
                .Where(line => line.ValueKind == JsonValueKind.String)
                .Select(line => line.GetString())),
            _ => "",
        };
    }
}
