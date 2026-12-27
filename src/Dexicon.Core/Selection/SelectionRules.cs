using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Dexicon.Core.Indexing;

namespace Dexicon.Core.Selection;

/// <summary>What was decided about one document of a curated corpus's inputs.</summary>
public enum Verdict
{
    /// <summary>Waiting for a reviewer. The zero value, so a verdict nobody assigned includes nothing.</summary>
    Review = 0,
    Include = 1,
    Exclude = 2,

    /// <summary>Waiting for a person, whatever other kinds of reviewer there are.</summary>
    NeedsPerson = 3,
}

/// <summary>
/// One test-and-verdict of a selection. Every test that is set has to pass, and a rule with none matches every
/// document. A list passes when any of its entries does.
/// </summary>
/// <param name="Inputs">Ids of input corpora. Passes when the document is in one of them.</param>
/// <param name="Paths">
/// Globs over the workspace path, in the syntax of a source's include list. Also how a rule selects a format, as
/// <c>*.pdf</c>: <see cref="LanguageMap.Detect"/> calls a PDF and a text file both "text".
/// </param>
/// <param name="TitleContains">Text to find in the title, ignoring case.</param>
/// <param name="TextContains">Text to find in the document, ignoring case.</param>
/// <param name="TextPattern">A regular expression to find in the document, ignoring case.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SelectionRule(
    [property: JsonRequired] Verdict Verdict,
    IReadOnlyList<string>? Inputs = null,
    IReadOnlyList<string>? Paths = null,
    IReadOnlyList<string>? TitleContains = null,
    IReadOnlyList<string>? TextContains = null,
    string? TextPattern = null);

/// <summary>One document as the rules see it.</summary>
/// <param name="Path">The path in the workspace, with forward slashes.</param>
/// <param name="Inputs">Ids of the input corpora that hold it.</param>
/// <param name="Text">The extracted text, or null where it was not read.</param>
public sealed record SelectableDocument(string Path, IReadOnlyCollection<string> Inputs, string? Text);

/// <param name="Rule">The zero-based position of the rule that matched, or null for the verdict given when none did.</param>
public sealed record RuleVerdict(Verdict Verdict, int? Rule);

/// <summary>
/// An ordered list of rules, ready to run. The first rule that matches gives the verdict, and a document that none
/// matches is left out. Looks at one document at a time, and reads and writes nothing.
/// </summary>
public sealed class SelectionRules
{
    public const int MaxRules = 100;
    public const int MaxEntriesPerList = 200;
    public const int MaxEntryLength = 500;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly Compiled[] _rules;

    private SelectionRules(Compiled[] rules) => _rules = rules;

    /// <summary>
    /// The rules ready to run, or in <paramref name="problem"/> why one of them cannot be used, naming it by its
    /// position from 1.
    /// </summary>
    public static bool TryCompile(IReadOnlyList<SelectionRule> rules, out SelectionRules? compiled, out string? problem)
    {
        compiled = null;

        if (rules.Count > MaxRules)
        {
            problem = $"A selection can have at most {MaxRules} rules. This one has {rules.Count}.";
            return false;
        }

        var ready = new Compiled[rules.Count];
        for (var i = 0; i < rules.Count; i++)
        {
            if (Compiled.TryFrom(rules[i], out var rule, out var why))
            {
                ready[i] = rule!;
                continue;
            }

            problem = $"Rule {i + 1}: {why}";
            return false;
        }

        compiled = new SelectionRules(ready);
        problem = null;
        return true;
    }

    /// <summary>
    /// The verdict on one document, or null when a rule needs text that was not read. Null is not "no match": a later
    /// rule could include a document that the unread text would have left out.
    /// </summary>
    public RuleVerdict? Evaluate(SelectableDocument document)
    {
        for (var i = 0; i < _rules.Length; i++)
        {
            switch (_rules[i].Matches(document))
            {
                case true: return new RuleVerdict(_rules[i].Verdict, i);
                case null: return null;
            }
        }

        return new RuleVerdict(Verdict.Exclude, null);
    }

    public static string Store(IReadOnlyList<SelectionRule> rules) => JsonSerializer.Serialize(rules, Json);

    /// <exception cref="JsonException">The stored rules cannot be read. Not an empty list, which would leave everything out.</exception>
    public static IReadOnlyList<SelectionRule> Read(string stored) =>
        JsonSerializer.Deserialize<List<SelectionRule>>(stored, Json)
        ?? throw new JsonException("The stored rules are null.");

    private sealed class Compiled
    {
        private readonly SelectionRule _rule;
        private readonly GlobMatcher[]? _paths;
        private readonly Regex? _pattern;

        private Compiled(SelectionRule rule, GlobMatcher[]? paths, Regex? pattern) =>
            (_rule, _paths, _pattern) = (rule, paths, pattern);

        public Verdict Verdict => _rule.Verdict;

        public bool ReadsText => _rule.TextContains is not null || _pattern is not null;

        public static bool TryFrom(SelectionRule rule, out Compiled? compiled, out string? problem)
        {
            compiled = null;

            if (!Enum.IsDefined(rule.Verdict))
            {
                problem = "the verdict is not one of include, exclude, review or needsPerson.";
                return false;
            }

            problem = ListProblem("inputs", rule.Inputs)
                      ?? ListProblem("paths", rule.Paths)
                      ?? ListProblem("titleContains", rule.TitleContains)
                      ?? ListProblem("textContains", rule.TextContains);
            if (problem is not null) return false;

            GlobMatcher[]? paths = null;
            if (rule.Paths is not null)
            {
                paths = new GlobMatcher[rule.Paths.Count];
                for (var i = 0; i < paths.Length; i++)
                {
                    if (!GlobMatcher.TryCompile(rule.Paths[i], string.Empty, out var matcher, out var why))
                    {
                        problem = $"the path '{rule.Paths[i]}' cannot be used: {why}";
                        return false;
                    }

                    paths[i] = matcher!;
                }
            }

            Regex? pattern = null;
            if (rule.TextPattern is not null)
            {
                if (rule.TextPattern.Length is 0 or > MaxEntryLength)
                {
                    problem = $"the text pattern must be 1 to {MaxEntryLength} characters long.";
                    return false;
                }

                // Runs in time linear in the text, whatever the text is. A large counted repeat multiplies it: a.{0,3000}c
                // took 5.5 s on 200,000 characters without a line break. Only an administrator can write one.
                try
                {
                    pattern = new Regex(rule.TextPattern,
                        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
                        | RegexOptions.Multiline);
                }
                catch (ArgumentException ex)
                {
                    problem = $"the text pattern cannot be read: {ex.Message}";
                    return false;
                }
                catch (NotSupportedException)
                {
                    problem = "the text pattern uses a lookahead, lookbehind, backreference or atomic group, "
                              + "which are not supported here, or is too large.";
                    return false;
                }
            }

            compiled = new Compiled(rule, paths, pattern);
            return true;
        }

        /// <summary>Null when the other tests pass and the text one could not be made.</summary>
        public bool? Matches(SelectableDocument document)
        {
            if (_rule.Inputs is { } inputs && !inputs.Any(document.Inputs.Contains)) return false;
            if (_paths is not null && !_paths.Any(p => p.IsMatch(document.Path))) return false;

            if (_rule.TitleContains is { } words)
            {
                var title = DocumentTitle.For(document.Path);
                if (!words.Any(w => title.Contains(w, StringComparison.OrdinalIgnoreCase))) return false;
            }

            if (!ReadsText) return true;
            if (document.Text is not { } text) return null;

            return (_rule.TextContains is not { } phrases
                    || phrases.Any(p => text.Contains(p, StringComparison.OrdinalIgnoreCase)))
                   && (_pattern is null || _pattern.IsMatch(text));
        }

        /// <summary>An empty list is refused, because it reads as "no test" and would match nothing.</summary>
        private static string? ListProblem(string name, IReadOnlyList<string>? entries) =>
            entries switch
            {
                null => null,
                { Count: 0 } => $"{name} is empty. Leave it out to skip this test.",
                { Count: > MaxEntriesPerList } => $"{name} can have at most {MaxEntriesPerList} entries.",
                _ when entries.Any(string.IsNullOrWhiteSpace) => $"{name} has a blank entry.",
                _ when entries.Any(e => e.Length > MaxEntryLength) =>
                    $"an entry of {name} is longer than {MaxEntryLength} characters.",
                _ => null,
            };
    }
}
