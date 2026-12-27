using System.Text.Json;
using System.Text.Json.Serialization;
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
    public void OneForbiddenWordIsEnoughNotToMatch()
    {
        var rules = Compile(new SelectionRule(Verdict.Include,
            TitleContains: ["exploit*"], TitleDoesNotContain: ["parallelism", "SIMD"], TextDoesNotContain: ["GPU"]));

        Verdict On(string path, string text) => rules.Evaluate(Document(path, text))!.Verdict;

        Assert.Equal(Verdict.Include, On("Kernel exploitation.pdf", "A pool overflow"));
        Assert.Equal(Verdict.Exclude, On("Exploiting SIMD.pdf", "A pool overflow"));
        Assert.Equal(Verdict.Exclude, On("Kernel exploitation.pdf", "A pool overflow on a GPU"));
    }

    /// <summary>6,000 characters count as 1,000 words, so a rate of 3 asks for three mentions in them.</summary>
    [Theory]
    [InlineData(2, 6000, Verdict.Exclude)]
    [InlineData(3, 6000, Verdict.Include)]
    [InlineData(3, 6100, Verdict.Exclude)]
    [InlineData(1, 60, Verdict.Include)]
    [InlineData(0, 60, Verdict.Exclude)]
    public void ARateCountsMentionsAgainstTheLengthOfTheText(int mentions, int length, Verdict expected)
    {
        var rules = Compile(new SelectionRule(Verdict.Include, TextContains: ["sql", "database"], TextMinPerThousand: 3));
        var words = string.Concat(Enumerable.Range(0, mentions).Select(i => i % 2 == 0 ? "sql " : "databases "));

        Assert.Equal(expected, rules.Evaluate(Document("a.pdf", words.PadRight(length, '.')))!.Verdict);
    }

    [Fact]
    public void MentionsAreTheWordsThatMakeADocumentMatch()
    {
        var rules = Compile(
            new SelectionRule(Verdict.Exclude, TextContains: ["cooking"]),
            new SelectionRule(Verdict.Include, TextContains: ["index"], TextDoesNotContain: ["recipe"]),
            new SelectionRule(Verdict.Review, TitleContains: ["join"], TextPattern: @"b\w+e\b"));

        Assert.Equal(["join", @"b\w+e\b", "index"],
            rules.FindMentions("join a btree cooking recipe index", 10, TestContext.Current.CancellationToken).Select(m => m.Entry));
    }

    [Fact]
    public void FindingMentionsStopsAtTheLimitOfEachSourceAndWhenCancelled()
    {
        var rules = Compile(new SelectionRule(Verdict.Include, TextContains: ["a"], TextPattern: "b"));
        var text = string.Concat(Enumerable.Repeat("a b ", 50));

        Assert.Equal(6, rules.FindMentions(text, 3, TestContext.Current.CancellationToken).Count());
        Assert.Throws<OperationCanceledException>(() => rules.FindMentions(text, 3, new CancellationToken(canceled: true)).ToList());
    }

    [Fact]
    public void ADocumentWithNoTextPassesNoTestOnTheText()
    {
        var rules = Compile(
            new SelectionRule(Verdict.Include, TextDoesNotContain: ["draft"]),
            new SelectionRule(Verdict.Include, TextPattern: "x*"),
            new SelectionRule(Verdict.Review));

        Assert.Equal(new RuleVerdict(Verdict.Review, 2), rules.Evaluate(Document("scan.pdf", " \n")));
        Assert.Equal(new RuleVerdict(Verdict.Include, 0), rules.Evaluate(Document("a.pdf", "words")));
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
        Assert.Contains("asterisk", Problem(new SelectionRule(Verdict.Include, TextDoesNotContain: ["*"])));
        Assert.Contains("textContains", Problem(new SelectionRule(Verdict.Include, TextMinPerThousand: 3)));
        foreach (var rate in new[] { 0, -1, 1001, double.NaN })
            Assert.Contains("more than 0", Problem(new SelectionRule(Verdict.Include, TextContains: ["a"], TextMinPerThousand: rate)));
        Assert.Contains("verdict", Problem(new SelectionRule((Verdict)9)));
        Assert.Contains("at most", Problem([.. Enumerable.Repeat(good, SelectionRules.MaxRules + 1)]));
    }

    [Fact]
    public void StoredRulesReadBackTheSame()
    {
        SelectionRule[] rules =
        [
            new(Verdict.NeedsPerson, Inputs: ["one"], TextPattern: "a|b"),
            new(Verdict.Include, Paths: ["x/**"], TitleContains: ["t"], TextContains: ["c"],
                TitleDoesNotContain: ["u"], TextMinPerThousand: 2.5, TextDoesNotContain: ["d"]),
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
