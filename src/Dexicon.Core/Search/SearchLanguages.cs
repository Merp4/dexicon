using Dexicon.Core.Indexing;

namespace Dexicon.Core.Search;

/// <summary>
/// A <c>language</c> filter that names a language the indexer never records. An <see cref="ArgumentException"/> with no
/// parameter name, because the message goes to the caller: the exception handler answers 400 and the MCP tool raises it as
/// a tool error. The message does not repeat what was sent, which is the caller's text and may hold anything.
/// </summary>
public sealed class UnknownLanguageException(string message) : ArgumentException(message);

/// <summary>
/// The <c>language</c> argument of a search: one language, or several separated by commas, and a hit may be in any of them.
/// The names are the ones <see cref="LanguageMap"/> records for a file, matched ignoring case. A name outside that list
/// matches no chunk, and an empty result for "C#" would read as "not in the index", so it is refused with the list.
/// </summary>
public static class SearchLanguages
{
    /// <summary>The languages asked for, each once and as the index spells them. Empty when the argument names none.</summary>
    /// <exception cref="UnknownLanguageException">A name is not a language the indexer records.</exception>
    public static IReadOnlyList<string> Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];

        var languages = new List<string>();
        foreach (var asked in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // Refused at the first one, so a long list of anything else is not read to its end.
            var name = LanguageMap.Names.FirstOrDefault(n => n.Equals(asked, StringComparison.OrdinalIgnoreCase))
                ?? throw new UnknownLanguageException(
                    (value.Contains(',') ? "One of the languages is not one that the index uses." : "The language is not one that the index uses.")
                    + $" Use one of these, or several separated by commas: {string.Join(", ", LanguageMap.Names)}.");
            if (!languages.Contains(name)) languages.Add(name);
        }

        return languages;
    }
}
