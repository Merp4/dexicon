using System.Text.Json.Serialization;
using System.Text.Json;
using Dexicon.Api;
using Dexicon.Core.Selection;

namespace Dexicon.Tests;

/// <summary>The rules of a curated corpus: which one decides, what each test reads, and what is refused.</summary>
public sealed class SelectionRulesTests
{
    private static SelectionRules Compile(params SelectionRule[] rules)
    {
        Assert.True(SelectionRules.TryCompile(rules, out var compiled, out var problem), problem);
        return compiled!;
    }

    private static string Problem(params SelectionRule[] rules)
    {
        Assert.False(SelectionRules.TryCompile(rules, out _, out var problem));
        return problem!;
    }

    private static SelectableDocument Document(string path, string? text = "", params string[] inputs) =>
        new(path, inputs, text);

    [Fact]
    public void TheFirstRuleThatMatchesDecides()
    {
        var rules = Compile(
            new SelectionRule(Verdict.Exclude, TitleContains: ["draft"]),
            new SelectionRule(Verdict.Include, Paths: ["shelf/**"]));

        Assert.Equal(new RuleVerdict(Verdict.Exclude, 0), rules.Evaluate(Document("shelf/draft notes.pdf")));
        Assert.Equal(new RuleVerdict(Verdict.Include, 1), rules.Evaluate(Document("shelf/notes.pdf")));
    }

    [Fact]
    public void ADocumentNoRuleMatchesIsLeftOut()
    {
        Assert.Equal(new RuleVerdict(Verdict.Exclude, null), Compile().Evaluate(Document("a.pdf")));
        Assert.Equal(new RuleVerdict(Verdict.Exclude, null),
            Compile(new SelectionRule(Verdict.Include, Paths: ["b/**"])).Evaluate(Document("a.pdf")));
    }

    [Fact]
    public void ARuleWithNoTestsMatchesEveryDocument() =>
        Assert.Equal(new RuleVerdict(Verdict.Review, 0),
            Compile(new SelectionRule(Verdict.Review)).Evaluate(Document("a.pdf", text: null)));

    [Fact]
    public void EveryTestOfARuleHasToPass()
    {
        var rules = Compile(new SelectionRule(Verdict.Include,
            Inputs: ["one"], Paths: ["shelf/**"], TitleContains: ["query"],
            TextContains: ["index"], TextPattern: @"\bjoin\b"));

        Verdict On(string path, string text, string input) => rules.Evaluate(Document(path, text, input))!.Verdict;

        Assert.Equal(Verdict.Include, On("shelf/Query plans.pdf", "An INDEX and a JOIN", "one"));
        Assert.Equal(Verdict.Exclude, On("shelf/Query plans.pdf", "An index and a join", "two"));
        Assert.Equal(Verdict.Exclude, On("other/Query plans.pdf", "An index and a join", "one"));
        Assert.Equal(Verdict.Exclude, On("shelf/Plans.pdf", "An index and a join", "one"));
        Assert.Equal(Verdict.Exclude, On("shelf/Query plans.pdf", "A join", "one"));
        Assert.Equal(Verdict.Exclude, On("shelf/Query plans.pdf", "An index and a joiner", "one"));
    }

    [Fact]
    public void APathGlobSelectsAFormat()
    {
        var rules = Compile(new SelectionRule(Verdict.Include, Paths: ["*.pdf"]));

        Assert.Equal(Verdict.Include, rules.Evaluate(Document("shelf/deep/a.PDF"))!.Verdict);
        Assert.Equal(Verdict.Exclude, rules.Evaluate(Document("shelf/deep/a.epub"))!.Verdict);
    }

    [Fact]
    public void ADocumentInTwoInputsPassesATestForEither()
    {
        var rules = Compile(new SelectionRule(Verdict.Include, Inputs: ["two"]));

        Assert.Equal(Verdict.Include, rules.Evaluate(Document("a.pdf", "", "one", "two"))!.Verdict);
    }

    [Fact]
    public void TextThatWasNotReadGivesNoVerdict()
    {
        var rules = Compile(
            new SelectionRule(Verdict.Exclude, TextContains: ["obsolete"]),
            new SelectionRule(Verdict.Include));

        Assert.Null(rules.Evaluate(Document("a.pdf", text: null)));
    }

    [Fact]
    public void AnEarlierRuleDecidesWithoutTheText()
    {
        var rules = Compile(
            new SelectionRule(Verdict.Include, Paths: ["shelf/**"]),
            new SelectionRule(Verdict.Exclude, TextContains: ["obsolete"]));

        Assert.Equal(Verdict.Include, rules.Evaluate(Document("shelf/a.pdf", text: null))!.Verdict);
    }

    [Fact]
    public void AnUnusableRuleIsRefusedByItsPosition()
    {
        var good = new SelectionRule(Verdict.Include);

        Assert.StartsWith("Rule 2: ", Problem(good, new SelectionRule(Verdict.Include, TextPattern: "(")));
        Assert.Contains("lookahead", Problem(new SelectionRule(Verdict.Include, TextPattern: "a(?=b)")));
        Assert.Contains("paths is empty", Problem(new SelectionRule(Verdict.Include, Paths: [])));
        Assert.Contains("blank entry", Problem(new SelectionRule(Verdict.Include, TitleContains: [" "])));
        Assert.Contains("verdict", Problem(new SelectionRule((Verdict)9)));
        Assert.Contains("at most", Problem([.. Enumerable.Repeat(good, SelectionRules.MaxRules + 1)]));
    }

    [Fact]
    public void StoredRulesReadBackTheSame()
    {
        SelectionRule[] rules =
        [
            new(Verdict.NeedsPerson, Inputs: ["one"], TextPattern: "a|b"),
            new(Verdict.Include, Paths: ["x/**"], TitleContains: ["t"], TextContains: ["c"]),
        ];

        var stored = SelectionRules.Store(rules);

        Assert.Equal(stored, SelectionRules.Store(SelectionRules.Read(stored)));
        Assert.Contains("needsPerson", stored);
        Assert.Throws<JsonException>(() => SelectionRules.Read("null"));
        Assert.Throws<JsonException>(() => SelectionRules.Read("{"));
    }

    /// <summary>A misspelt test would otherwise leave a rule that matches every document.</summary>
    [Theory]
    [InlineData("""{"inputs":["one"],"rules":[{"verdict":"Include","textContain":["sql"]}]}""")]
    [InlineData("""{"inputs":["one"],"rules":[{"textContains":["sql"]}]}""")]
    [InlineData("""{"inputs":["one"],"rule":[]}""")]
    public void AnUnknownOrMissingFieldIsRefused(string json)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<SelectionRequest>(json, options));
    }
}
