using Dexicon.Core.Indexing;
using Dexicon.Core.Search;

namespace Dexicon.Tests;

public class SparseEncoderTests
{
    [Fact]
    public void HashIsStableAcrossProcesses()
    {
        // THE critical property. string.GetHashCode() is randomised per process in
        // .NET, so using it would make an index built in one run unqueryable after a
        // restart, with no error and every keyword search returning nothing.
        // These are the FNV-1a values; if this test fails, every existing index is
        // invalidated and the change needs a migration, not a fix to the test.
        SparseEncoder.Hash("token").ShouldBe(SparseEncoder.Hash("token"));
        SparseEncoder.Hash("token").ShouldNotBe(SparseEncoder.Hash("tokens"));

        // Pinned literals: a refactor that changes the hash function must be deliberate.
        SparseEncoder.Hash("a").ShouldBe(0xe40c292cu & 0x7FFFFFFF);
        SparseEncoder.Hash("refresh").ShouldBe(SparseEncoder.Hash("refresh"));
    }

    [Fact]
    public void EncodeSplitsIdentifiersSoTokenRefreshReachesTokenServiceRefreshAsync()
    {
        // The reason identifier splitting earns its place on code.
        var doc = SparseEncoder.Encode("public async Task<TokenPair> RefreshAsync(string refreshToken)");
        var query = SparseEncoder.Encode("token refresh");

        doc.IsEmpty.ShouldBeFalse();
        query.IsEmpty.ShouldBeFalse();

        var shared = doc.Indices.Intersect(query.Indices).ToList();
        shared.ShouldNotBeEmpty("a query for 'token refresh' must share terms with TokenService.RefreshAsync");
        shared.ShouldContain(SparseEncoder.Hash("token"));
        shared.ShouldContain(SparseEncoder.Hash("refresh"));
    }

    [Theory]
    [InlineData("TokenService", new[] { "tokenservice", "token", "service" })]
    [InlineData("refresh_token", new[] { "refresh", "token" })]
    [InlineData("kebab-case-name", new[] { "kebab", "case", "name" })]
    [InlineData("HTTPServer", new[] { "httpserver", "http", "server" })]
    [InlineData("base64Encode", new[] { "base", "64", "encode" })]
    public void TokenizeProducesWholeIdentifierAndItsParts(string input, string[] expected)
    {
        var tokens = SparseEncoder.Tokenize(input).ToList();
        foreach (var e in expected) tokens.ShouldContain(e);
    }

    [Fact]
    public void EncodeTermFrequencyCountsRepeats()
    {
        var v = SparseEncoder.Encode("alpha alpha alpha beta");
        var idx = Array.IndexOf(v.Indices, SparseEncoder.Hash("alpha"));
        idx.ShouldBeGreaterThanOrEqualTo(0);
        v.Values[idx].ShouldBe(3f, "Qdrant applies IDF; we supply raw term frequency");
    }

    [Theory]
    [InlineData(1f, 1f)]
    [InlineData(2f, 1.375f)]
    public void SaturateMapsACountToTheBm25TermFrequencyCurveAtK1Of1Point2(float count, float expected)
    {
        var saturated = SparseEncoder.Saturate(new SparseVector([7u], [count]));

        saturated.Values.ShouldHaveSingleItem().ShouldBe(expected, 1e-5f);
        saturated.Indices.ShouldBe([7u]);
    }

    [Fact]
    public void TwelveSaturatesToAValueThatIsNotAWholeNumber()
    {
        var saturated = SparseEncoder.Saturate(new SparseVector([7u], [12f])).Values.ShouldHaveSingleItem();

        saturated.ShouldNotBe(MathF.Floor(saturated));
    }

    [Fact]
    public void ASaturatedVectorIsRecognisedForEveryCountFrom2To100000()
    {
        for (var count = 2; count <= 100000; count++)
        {
            var saturated = SparseEncoder.Saturate(new SparseVector([7u], [count]));

            SparseEncoder.IsSaturated(saturated).ShouldBeTrue($"count {count} saturated to {saturated.Values[0]:R}");
        }
    }

    [Fact]
    public void ACountOf1IsTheSameSaturatedAndRaw()
    {
        var counts = new SparseVector([7u], [1f]);

        SparseEncoder.Saturate(counts).Values.ShouldBe(counts.Values);
        SparseEncoder.IsSaturated(counts).ShouldBeFalse();
    }

    [Fact]
    public void ASaturatedCountStaysBelowK1PlusOneHoweverLargeTheCount()
    {
        var saturated = SparseEncoder.Saturate(new SparseVector([7u, 8u], [1000f, 100000f]));

        saturated.Values.ShouldAllBe(v => v > 2.19f && v < 2.2f + 1e-5f);
    }

    [Fact]
    public void SaturatingAnEmptyVectorLeavesItEmpty()
    {
        SparseEncoder.Saturate(SparseVector.Empty).IsEmpty.ShouldBeTrue();
    }

    [Fact]
    public void EncodeDocumentSaturatesTheCountsThatEncodeReturnsForTheSameText()
    {
        const string text = "alpha alpha alpha beta";
        var query = SparseEncoder.Encode(text);
        var document = SparseEncoder.EncodeDocument(text);

        document.Indices.ShouldBe(query.Indices);
        var alpha = Array.IndexOf(document.Indices, SparseEncoder.Hash("alpha"));
        var beta = Array.IndexOf(document.Indices, SparseEncoder.Hash("beta"));
        query.Values[alpha].ShouldBe(3f, "a query keeps raw counts");
        document.Values[alpha].ShouldBe(3f * 2.2f / 4.2f, 1e-5f);
        document.Values[beta].ShouldBe(1f, 1e-5f);
    }

    [Fact]
    public void EncodeDocumentOfTextWithNoTermsIsEmpty()
    {
        SparseEncoder.EncodeDocument("the is of a").IsEmpty.ShouldBeTrue();
    }

    [Theory]
    [InlineData(new[] { 1f, 2f, 5f }, false)]
    [InlineData(new[] { 1f, 1.375f }, true)]
    [InlineData(new[] { 1.8461539f }, true)]
    public void AVectorIsSaturatedWhenAnyValueIsNotAWholeNumber(float[] values, bool expected)
    {
        var indices = Enumerable.Range(1, values.Length).Select(i => (uint)i).ToArray();

        SparseEncoder.IsSaturated(new SparseVector(indices, values)).ShouldBe(expected);
    }

    [Fact]
    public void EncodeEmptyInputIsEmptyNotNull()
    {
        SparseEncoder.Encode(null).IsEmpty.ShouldBeTrue();
        SparseEncoder.Encode("").IsEmpty.ShouldBeTrue();
        SparseEncoder.Encode("   ").IsEmpty.ShouldBeTrue();
        SparseEncoder.Encode("a").IsEmpty.ShouldBeTrue("single characters fall under the minimum term length");
    }

    [Fact]
    public void EncodeStoplistIsShortBecauseCodeUsesCommonWordsAsIdentifiers()
    {
        // An aggressive stoplist hurts code search: `for`, `in` and `is` are frequently
        // part of an identifier that matters.
        var v = SparseEncoder.Encode("for in is");
        v.IsEmpty.ShouldBeFalse("'for' and 'in' must survive — they appear in real identifiers");
    }
}

public class GitignoreFilterTests
{
    [Theory]
    [InlineData("*.dll", "bin/Debug/App.dll", true)]
    [InlineData("*.dll", "src/App.cs", false)]
    [InlineData("node_modules/", "node_modules/react/index.js", true)]
    [InlineData("bin/", "src/bin/Debug/x.txt", true)]
    [InlineData("/root-only.txt", "root-only.txt", true)]
    [InlineData("/root-only.txt", "nested/root-only.txt", false)]
    [InlineData("**/generated/**", "a/b/generated/c.cs", true)]
    [InlineData("docs/*.md", "docs/readme.md", true)]
    [InlineData("docs/*.md", "docs/nested/readme.md", false)]
    public void IsIgnoredFollowsGitignoreSemantics(string pattern, string path, bool expected)
    {
        var rules = new IgnoreRuleSet();
        rules.AddPatterns([pattern], "test");
        rules.IsIgnored(path, isDirectory: false).ShouldBe(expected);
    }

    [Fact]
    public void ALaterNegationOverridesAnEarlierPattern()
    {
        var rules = new IgnoreRuleSet();
        rules.AddPatterns(["*.log", "!keep.log"], "test");
        rules.IsIgnored("debug.log", false).ShouldBeTrue();
        rules.IsIgnored("keep.log", false).ShouldBeFalse();
    }

    [Fact]
    public void CommentsAndBlankLinesAreIgnored()
    {
        var rules = new IgnoreRuleSet();
        rules.AddPatterns(["# a comment", "", "   ", "*.tmp"], "test");
        rules.Count.ShouldBe(1);
    }
}
