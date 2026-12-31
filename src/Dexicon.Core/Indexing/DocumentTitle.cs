using Dexicon.Core.Extraction;

namespace Dexicon.Core.Indexing;

/// <summary>
/// The title a file's chunks are embedded under in a chunk set with titles on (D-60). A document whose
/// extension selects an extractor (PDF, DOCX, PPTX, EPUB, HTML, Jupyter notebook) is titled by its file name without the extension,
/// and any other file by its path, since a source file's folders say what it belongs to. This is the rule measured
/// in docs/benchmarks.md, with a length limit added.
/// </summary>
public static class DocumentTitle
{
    /// <summary>A longer title loses its start, so a path keeps its file name.</summary>
    public const int MaxLength = 200;

    public static string For(string relativePath)
    {
        var title = relativePath;
        if (ExtractorRegistry.For(relativePath) is not null)
        {
            var name = relativePath[(relativePath.LastIndexOf('/') + 1)..];
            var dot = name.LastIndexOf('.');
            title = dot > 0 ? name[..dot] : name;
        }

        if (title.Length > MaxLength)
        {
            var start = title.Length - MaxLength;
            // Not between the two halves of a surrogate pair.
            if (char.IsLowSurrogate(title[start])) start++;
            title = title[start..];
        }

        // A file name on Linux can hold a line break, and the template is one line.
        return string.Create(title.Length, title, static (span, from) =>
        {
            for (var i = 0; i < span.Length; i++) span[i] = char.IsControl(from[i]) ? ' ' : from[i];
        });
    }
}
