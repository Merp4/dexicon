using System.Text.RegularExpressions;
using Dexicon.Core.Indexing;
using Shouldly;

namespace Dexicon.Tests;

/// <summary>
/// What <see cref="GlobMatcher"/> matches, as a table of the gitignore documentation's examples, and how much work a
/// match may take. <see cref="GlobDifferentialTests"/> compares the matcher with a regular expression translation of each pattern.
/// </summary>
public sealed class GlobMatcherTests
{
    private static bool Ignored(string pattern, string path, bool isDirectory = false)
    {
        var rules = new IgnoreRuleSet();
        rules.AddPatterns([pattern], "test");
        return rules.IsIgnored(path, isDirectory);
    }

    [Theory]
    // A name with no slash matches at any depth, and a directory that matches takes everything beneath it.
    [InlineData("foo", "foo", false, true)]
    [InlineData("foo", "a/b/foo", false, true)]
    [InlineData("foo", "foo/bar", false, true)]
    [InlineData("foo", "a/foo/bar/baz", false, true)]
    [InlineData("foo", "food", false, false)]
    [InlineData("foo", "afoo", false, false)]
    // A leading slash anchors at the root.
    [InlineData("/foo", "foo", false, true)]
    [InlineData("/foo", "a/foo", false, false)]
    // A trailing slash is for directories, and what is beneath one.
    [InlineData("foo/", "foo", false, false)]
    [InlineData("foo/", "foo", true, true)]
    [InlineData("foo/", "a/foo/x", false, true)]
    [InlineData("foo/", "a/foo", true, true)]
    // A slash inside anchors, and * does not cross one.
    [InlineData("*.md", "a/b.md", false, true)]
    [InlineData("*.md", "a/b.mdx", false, false)]
    [InlineData("doc/*.md", "doc/a.md", false, true)]
    [InlineData("doc/*.md", "doc/sub/a.md", false, false)]
    [InlineData("doc/*.md", "x/doc/a.md", false, false)]
    [InlineData("a*/b", "a1/b", false, true)]
    [InlineData("a*/b", "a1/x/b", false, false)]
    // A ** segment is zero or more directories.
    [InlineData("a/**/b", "a/b", false, true)]
    [InlineData("a/**/b", "a/x/b", false, true)]
    [InlineData("a/**/b", "a/x/y/b", false, true)]
    [InlineData("a/**/b", "ab", false, false)]
    [InlineData("a/**/b", "x/a/b", false, false)]
    [InlineData("**/foo", "foo", false, true)]
    [InlineData("**/foo", "a/b/foo", false, true)]
    [InlineData("foo/**", "foo/a/b", false, true)]
    [InlineData("foo/**", "foo", false, false)]
    [InlineData("**", "a/b", false, true)]
    // Three or more stars that make a whole segment are one `**`, as in git.
    [InlineData("***/foo", "foo", false, true)]
    [InlineData("***/foo", "a/b/foo", false, true)]
    [InlineData("a/***/b", "a/b", false, true)]
    [InlineData("a/****/b", "a/x/y/b", false, true)]
    [InlineData("a/***", "a/x/y", false, true)]
    [InlineData("a/***", "a", false, false)]
    // ? is one character that is not a slash.
    [InlineData("a?c", "abc", false, true)]
    [InlineData("a?c", "a/c", false, false)]
    [InlineData("a?c", "ac", false, false)]
    // Classes.
    [InlineData("[abc]x", "bx", false, true)]
    [InlineData("[abc]x", "dx", false, false)]
    [InlineData("[a-c]x", "bx", false, true)]
    [InlineData("[!abc]x", "dx", false, true)]
    [InlineData("[!abc]x", "ax", false, false)]
    [InlineData("[^abc]x", "dx", false, true)]
    // Case is ignored.
    [InlineData("README.md", "readme.MD", false, true)]
    [InlineData("*.MD", "docs/guide.md", false, true)]
    [InlineData("[a-c]x", "BX", false, true)]
    public void TheDocumentedPatternsMatchAsDocumented(string pattern, string path, bool isDirectory, bool expected)
    {
        Ignored(pattern, path, isDirectory).ShouldBe(expected);
    }

    [Theory]
    // The search for the longest literal run restarts inside a partial match as Knuth-Morris-Pratt does, so a run that
    // begins inside an earlier near miss is found.
    [InlineData("*aab*", "aaab", true)]
    [InlineData("*aab*", "xaaab", true)]
    [InlineData("*abcabd*", "abcabcabd", true)]
    [InlineData("*abcabd*", "abcabcabc", false)]
    [InlineData("*AAB*", "aAab", true)]
    [InlineData("*aabaab*", "aabaaab", false)]
    [InlineData("*aabaaab*", "aabaaab", true)]
    [InlineData("*abab*", "ababab", true)]
    [InlineData("*aabaaab*", "aabaabaaab", true)]
    [InlineData("*abacabab*", "abacabacabab", true)]
    [InlineData("*abacabab*", "abacabacabaa", false)]
    [InlineData("*aabaaaa*", "aabaaabaaaa", true)]
    [InlineData("*aabbaaaa*", "aabbaaabbaaaa", true)]
    [InlineData("*aabaaaab*", "aabaaabaaaab", true)]
    public void ALiteralRunIsFoundWhereverItBeginsInsideAnEarlierNearMiss(string pattern, string path, bool expected)
    {
        Ignored(pattern, path).ShouldBe(expected);
    }

    [Theory]
    // A line feed in a name is an ordinary character, as git reads it: `**` crosses it, and `*.md` does not match a
    // name that ends in one after `.md`. A regular expression translation would stop `**` at a line feed and let `$`
    // match before a final one.
    [InlineData("*.md", "x.md\n", false)]
    [InlineData("a*b", "a\nb", true)]
    [InlineData("**/c", "a\nb/c", true)]
    [InlineData("a**b", "a\nb", true)]
    [InlineData("a?b", "a\nb", true)]
    [InlineData("[!x]y", "\ny", true)]
    public void ALineFeedInANameIsAnOrdinaryCharacter(string pattern, string path, bool expected)
    {
        Ignored(pattern, path).ShouldBe(expected);
    }

    public static TheoryData<string> PathologicalGlobs() =>
    [
        "*a*a*a*a*a*a*a*a*a*a*a*a*b",
        string.Concat(Enumerable.Repeat("**/", 10)) + "x",
        string.Concat(Enumerable.Repeat("**/", 10)),
        string.Concat(Enumerable.Repeat("*a", 250)),
        string.Concat(Enumerable.Repeat("*a", 249)) + "*b",
        new string('?', 500),
        string.Concat(Enumerable.Repeat("[ab]*", 100)),
        string.Concat(Enumerable.Repeat("**/a", 125)),
        "a/" + string.Concat(Enumerable.Repeat("**/", 100)) + "z",
        "*" + new string('a', 498),
    ];

    private static readonly string[] Endings = ["", "b", "x", "z"];

    /// <summary>
    /// Paths of about <paramref name="length"/> characters: one segment, deep, and segments of three and fifteen characters,
    /// each ending in nothing and in each letter the globs above end in, so that the match reaches the end of the pattern
    /// and is not turned away by a search for its last literal.
    /// </summary>
    private static IEnumerable<string> LongPaths(int length)
    {
        foreach (var ending in Endings)
        {
            yield return new string('a', length) + ending;
            yield return new string('a', length - 1) + "b" + ending;
            yield return string.Concat(Enumerable.Repeat("a/", length / 2)) + ending;
            yield return string.Concat(Enumerable.Repeat("ab/", length / 3)) + ending;
            yield return string.Join('/', Enumerable.Repeat(new string('a', 15), length / 16)) + ending;
        }
    }

    private const int ShapeCount = 20;

    private static long Steps(GlobMatcher matcher, string path, bool beneath = false)
    {
        long steps = 0;
        if (beneath) matcher.IsMatchBeneath(path, ref steps);
        else matcher.IsMatch(path, ref steps);
        return steps;
    }

    /// <summary>A walk that does not finish cannot fail itself, so the loop is given a limit the test can fail on.</summary>
    private static void Bounded(Action action) => Should.CompleteIn(action, TimeSpan.FromSeconds(60));

    /// <summary>The most steps a match can take: see the cost paragraph of <see cref="GlobMatcher"/>.</summary>
    private static long Bound(GlobMatcher matcher, string glob, string path)
    {
        var words = (path.Length >> 6) + 1;
        var classes = glob.Count(c => c == '[');
        return (matcher.TokenCount + 1L) * words + classes * (path.Length + 1L) + path.Length;
    }

    [Theory]
    [MemberData(nameof(PathologicalGlobs))]
    public void AMatchTakesNoMoreStepsThanTokensTimesWordsPlusAClassTestForEachPositionPlusOnePassOverThePath(string glob)
    {
        var matcher = GlobMatcher.Compile(glob, "");
        var checkedShapes = 0;

        Bounded(() =>
        {
            foreach (var path in LongPaths(4096))
            {
                var bound = Bound(matcher, glob, path);
                Steps(matcher, path).ShouldBeLessThanOrEqualTo(bound, $"path of {path.Length} characters");
                Steps(matcher, path, beneath: true).ShouldBeLessThanOrEqualTo(bound, $"path of {path.Length} characters, beneath");
                checkedShapes++;
            }
        });

        checkedShapes.ShouldBe(ShapeCount);
    }

    [Theory]
    [MemberData(nameof(PathologicalGlobs))]
    public void DoublingThePathAtMostDoublesTheSteps(string glob)
    {
        // Steps are counted and not timed, so this holds on a loaded machine. A scan that squared the count would show
        // as a ratio near 4. Shapes that cost under 200 steps are too small to give a ratio and are not counted;
        // the test fails if fewer than four shapes of a glob were.
        var matcher = GlobMatcher.Compile(glob, "");
        var half = LongPaths(2048).ToList();
        var full = LongPaths(4096).ToList();
        var ratios = new List<double>();

        Bounded(() =>
        {
            for (var i = 0; i < half.Count; i++)
            {
                var small = Steps(matcher, half[i]);
                var large = Steps(matcher, full[i]);
                if (small < 200) continue;

                ratios.Add((double)large / small);
            }
        });

        ratios.Count.ShouldBeGreaterThanOrEqualTo(4, "shapes that were large enough to measure");
        ratios.ShouldAllBe(r => r < 2.6, $"ratios: {string.Join(", ", ratios.Select(r => r.ToString("F2")))}");
    }

    [Fact]
    public void AFileAgainstADirectoryOnlyRuleCostsOnePassAndNotOneForEachDirectoryAbove()
    {
        // A rule for directories is asked of a file by whether some match ends at a slash before the end of the
        // path, in one pass. Asked once for each directory above the file, the steps would grow with the square of
        // the depth, and doubling the depth here must at most double them.
        var rule = GlobMatcher.Compile(string.Concat(Enumerable.Repeat("*a", 248)) + "*b", "");
        var deep = string.Concat(Enumerable.Repeat("a/", 2_040));
        var deeper = string.Concat(Enumerable.Repeat("a/", 4_080));

        var steps = 0L;
        var more = 0L;
        Bounded(() =>
        {
            steps = Steps(rule, deep, beneath: true);
            more = Steps(rule, deeper, beneath: true);
        });

        steps.ShouldBeLessThanOrEqualTo(Bound(rule, string.Concat(Enumerable.Repeat("*a", 248)) + "*b", deep));
        ((double)more / steps).ShouldBeLessThan(2.6);
    }

    [Theory]
    // glob, path, beneath, matched, steps. A path of under 64 characters is one word, so a step is a token, a
    // position a class is asked about, or a character the literal search reads. `bin` is the any-depth prefix and three
    // literals (4) and the search reads `bin` (3).
    [InlineData("*a*b", "aab", false, true, 6L)]
    [InlineData("**/x", "a/b/x", false, true, 3L)]
    [InlineData("a?c", "abc", false, true, 5L)]
    [InlineData("bin", "src/bin/x.dll", true, true, 7L)]
    [InlineData("bin", "src/bin", true, false, 7L)]
    [InlineData("bin", "src/bin/x.dll", false, true, 7L)]
    [InlineData("docs/*.md", "docs/a.md", false, true, 14L)]
    [InlineData("[a-c]*x", "bcx", false, true, 6L)]
    [InlineData("a*a*a*b", "aaaa", false, false, 9L)]
    public void TheStepsOfASmallMatchAreWhatTheCostModelSays(string glob, string path, bool beneath, bool matched, long expected)
    {
        var matcher = GlobMatcher.Compile(glob, "");
        long steps = 0;

        (beneath ? matcher.IsMatchBeneath(path, ref steps) : matcher.IsMatch(path, ref steps)).ShouldBe(matched);

        steps.ShouldBe(expected);
    }

    [Theory]
    // A path of 200 characters is 4 words. The any-depth prefix reaches into the 3 words after the first, which a `*`
    // and `**` then fill the same way, and `?` moves the one position it holds and extends nothing.
    [InlineData("*", true, 8L)]
    [InlineData("**", true, 8L)]
    [InlineData("?", false, 5L)]
    public void TheStepsOnAPathOfSeveralWordsCountTheWordsAWildcardFills(string glob, bool matched, long expected)
    {
        var matcher = GlobMatcher.Compile(glob, "");
        long steps = 0;

        matcher.IsMatch(new string('a', 200), ref steps).ShouldBe(matched);

        steps.ShouldBe(expected);
    }

    [Fact]
    public void ARentedBufferThatOneMatchLeftFullDoesNotChangeTheAnswerOfTheNext()
    {
        // 8,200 characters is 129 words, so the match is run in a rented array. `**` leaves every position set in
        // it, and a class adds to the array it writes into, so a stale bit would be a position the class never reached.
        // Here the class is followed by a literal, and `a/` repeated has a slash at every odd position: with the stale
        // bits the pattern would end at one of them.
        var path = string.Concat(Enumerable.Repeat("a/", 4_100));
        var everything = GlobMatcher.Compile("**", "");
        var classThenLiteral = GlobMatcher.Compile("[a]a", "");

        for (var round = 0; round < 3; round++)
        {
            everything.IsMatch(path).ShouldBeTrue();
            classThenLiteral.IsMatch(path).ShouldBeFalse();
        }
    }

    [Fact]
    public void TheTwoReportedGlobsFinishQuicklyOnAHundredCharacterNameAndAThirtyDeepPath()
    {
        var stars = GlobMatcher.Compile("*a*a*a*a*a*a*a*a*a*a*a*a*b", "");
        var slashes = GlobMatcher.Compile(string.Concat(Enumerable.Repeat("**/", 10)) + "x", "");
        var name = new string('a', 100);
        var deep = string.Join('/', Enumerable.Repeat("d", 30)) + "/y";

        Should.CompleteIn(() =>
        {
            for (var i = 0; i < 1_000; i++)
            {
                stars.IsMatch(name).ShouldBeFalse();
                slashes.IsMatch(deep).ShouldBeFalse();
            }
        }, TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void AnyDepthTokenStartingAtTheLastBitOfAWordStaysOutsideTheDirectoryPrefix()
    {
        // The prefix `a/` plus 60 `b` is 62 characters, so the first position the rule can start at is 63, the last bit
        // of a word. A 64-bit shift by 64 is a shift by 0 in C#, which would put the position just after the `a/`
        // (inside the prefix, where the 60 `b` spell a name that `b*` matches) back into the set.
        var prefix = "a/" + new string('b', 60);
        var matcher = GlobMatcher.Compile("b*", prefix);

        matcher.IsMatch(prefix + "/zbz").ShouldBeFalse("the name beneath the prefix is zbz, which does not start with b");
        matcher.IsMatch(prefix + "/bzz").ShouldBeTrue();
    }

    [Fact]
    public void ThePathMasksOfOneCallAreReusedByTheNextAndTheirStorageDoesNotGrowWithTheCalls()
    {
        // 257 different characters is 257 runs of five words in the slab. Reset on every call it is allocated once; if the
        // count of words in use were not reset, each call would add another 10 KB and 1,000 calls would allocate 10 MB.
        var rules = new IgnoreRuleSet();
        rules.AddPatterns(["x*y"], "test");
        var path = "x" + string.Concat(Enumerable.Range(0x4E00, 255).Select(c => (char)c)) + "y";
        for (var warm = 0; warm < 5; warm++) rules.IsIgnored(path, isDirectory: false).ShouldBeTrue();

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var call = 0; call < 1_000; call++) rules.IsIgnored(path, isDirectory: false);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        allocated.ShouldBeLessThan(1024 * 1024, $"1,000 calls allocated {allocated:N0} bytes");
    }

    [Theory]
    [InlineData('a', true)]
    [InlineData('c', true)]
    [InlineData('d', true)]
    [InlineData('e', true)]
    [InlineData('f', true)]
    [InlineData('q', true)]
    [InlineData('x', true)]
    [InlineData('z', true)]
    [InlineData('`', false)]
    [InlineData('g', false)]
    [InlineData('p', false)]
    [InlineData('r', false)]
    [InlineData('w', false)]
    [InlineData('{', false)]
    [InlineData('ж', false)]
    [InlineData('￿', false)]
    public void AClassFindsACharacterInMembersGivenOutOfOrderOverlappingTouchingAndRepeated(char c, bool member)
    {
        // a-c and d-f touch, c-e overlaps both, x-z comes first in the list, and q is given twice.
        var members = new (char, char)[] { ('x', 'z'), ('a', 'c'), ('d', 'f'), ('c', 'e'), ('q', 'q'), ('q', 'q') };

        new GlobMatcher.CharClass(members, negated: false).Matches(c).ShouldBe(member);
        new GlobMatcher.CharClass(members, negated: true).Matches(c).ShouldBe(!member);
    }

    [Fact]
    public void AClassOfTheLastCharactersOfTheRangeFindsThemAndDoesNotWrapAround()
    {
        var cls = new GlobMatcher.CharClass([('￰', '￿'), ('￯', '￯')], negated: false);

        cls.Matches('￿').ShouldBeTrue();
        cls.Matches('￯').ShouldBeTrue();
        cls.Matches('￮').ShouldBeFalse();
        cls.Matches('\0').ShouldBeFalse();
    }

    [Fact]
    public void AClassHoldingOneCaseOfANonAsciiLetterMatchesTheOtherCase()
    {
        // U+03B9 is small iota and U+0399 capital iota; the class holds a character if it holds any case of it.
        var cls = new GlobMatcher.CharClass([('а', 'а'), ('ι', 'ι')], negated: false);

        cls.Matches('Ι').ShouldBeTrue();
        cls.Matches('А').ShouldBeTrue("capital a of Cyrillic against the small one");
        cls.Matches('κ').ShouldBeFalse("small kappa");
    }

    [Fact]
    public void TheTimeOfAClassOfManyMembersDoesNotGrowWithTheirNumber()
    {
        // The same 116 rules of `*[members]` against 2,046 Greek letters, once with 495 members and once with 5, every
        // second character from U+0100 so that none merge and none is the iota the path is made of. Scanning the members
        // for each case variant of each position made the first set 8 to 15 times slower than the second; the search of
        // the merged members makes it about as fast. The two are timed alternately, best of seven, so that a loaded host
        // slows both, and the bound is a ratio and not a time.
        RuleBudget Budget() => RuleBudget.ForIgnoreFiles();
        IgnoreRuleSet Rules(int members)
        {
            var text = string.Concat(Enumerable.Range(0, members).Select(i => (char)(0x0100 + 2 * i)));
            var set = new IgnoreRuleSet();
            var budget = Budget();
            for (var added = 0; added < 116; added++) set.AddPatterns([$"*[{text}]"], "test", budget: budget);
            return set;
        }

        var many = Rules(495);
        var few = Rules(5);
        var path = new string('ι', 2_046);
        many.IsIgnored(path, isDirectory: false).ShouldBeFalse();
        few.IsIgnored(path, isDirectory: false).ShouldBeFalse();

        var bestMany = TimeSpan.MaxValue;
        var bestFew = TimeSpan.MaxValue;
        for (var run = 0; run < 7; run++)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            many.IsIgnored(path, isDirectory: false);
            if (clock.Elapsed < bestMany) bestMany = clock.Elapsed;

            clock.Restart();
            few.IsIgnored(path, isDirectory: false);
            if (clock.Elapsed < bestFew) bestFew = clock.Elapsed;
        }

        bestMany.ShouldBeLessThan(bestFew * 4, $"495 members {bestMany.TotalMilliseconds:F1} ms, 5 members {bestFew.TotalMilliseconds:F1} ms");
    }
    [Fact]
    public void ARuleHoldsOnlyItsTokens()
    {
        // A rule holds its tokens: a 500-character glob is 501 tokens at most.
        GlobMatcher.Compile(new string('a', 500), "").TokenCount.ShouldBe(501);
        GlobMatcher.Compile(string.Concat(Enumerable.Repeat("*a", 250)), "").TokenCount.ShouldBeLessThanOrEqualTo(501);
    }

    [Fact]
    public void ThePrefixOfANestedFileIsMatchedBeforeAnythingElse()
    {
        var rules = new IgnoreRuleSet();
        rules.AddPatterns(["secret.txt"], "sub/.gitignore", "sub");

        rules.IsIgnored("sub/secret.txt", false).ShouldBeTrue();
        rules.IsIgnored("sub/a/b/SECRET.TXT", false).ShouldBeTrue();
        rules.IsIgnored("other/secret.txt", false).ShouldBeFalse();
        rules.IsIgnored("subsecret.txt", false).ShouldBeFalse();
        rules.IsIgnored("su", false).ShouldBeFalse();
    }
}

/// <summary>
/// <see cref="Fold"/> against the case equivalence of <c>RegexOptions.IgnoreCase</c>, over every code point of the BMP
/// that has a case, so the matcher and the regular expression's case-insensitive comparison agree on what ignoring case
/// means. With ICU, three pairs the test lists differ.
/// </summary>
public sealed class CaseFoldTests
{
    [Fact]
    public void FoldPairsEveryCharacterAsTheRegularExpressionDoes()
    {
        var cased = new List<char>();
        for (var i = 0; i <= char.MaxValue; i++)
        {
            var c = (char)i;
            if (char.IsSurrogate(c)) continue;
            if (char.ToUpperInvariant(c) != c || char.ToLowerInvariant(c) != c) cased.Add(c);
        }

        var disagreements = new List<string>();
        foreach (var a in cased)
        {
            var regex = new Regex("^" + Regex.Escape(a.ToString()) + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            foreach (var b in cased)
                if (regex.IsMatch(b.ToString()) != Fold.Equal(a, b))
                    disagreements.Add($"U+{(int)a:X4} and U+{(int)b:X4}");
        }

        // With ICU on .NET 11.0.1 (invariant globalization off) `char.ToLowerInvariant` maps U+A7CE, U+A7D2 and U+A7D4 to U+A7CF,
        // U+A7D3 and U+A7D5, and the regular expression's case equivalence does not match those pairs, so the matcher folds them
        // and the regular expression leaves them apart (`GetUnicodeCategory` reports the three upper-case code points as
        // unassigned). Under invariant globalization, which the projects set, there is no disagreement. The list is closed:
        // a pair outside it fails.
        string[] newerThanTheRegexTable =
        [
            "U+A7CE and U+A7CF", "U+A7CF and U+A7CE", "U+A7D2 and U+A7D3", "U+A7D3 and U+A7D2", "U+A7D4 and U+A7D5", "U+A7D5 and U+A7D4",
        ];
        disagreements.Except(newerThanTheRegexTable).Take(10).ShouldBeEmpty($"of {cased.Count} cased code points");

        // 2,366 code points have a case under invariant globalization on .NET 11.0.1 (the number .NET 10 has) and 2,373
        // with ICU, so the bound is a floor that fails a scan which read nothing.
        cased.Count.ShouldBeGreaterThan(2_300, "the scan found no, or too few, code points with a case");
    }

    [Fact]
    public void TheFoldsThatDifferFromUpperCaseComparisonAreTheOnesTheRegularExpressionKeeps()
    {
        Fold.Equal('k', (char)0x212A).ShouldBeTrue("the Kelvin sign is a k");
        Fold.Equal((char)0xDF, (char)0x1E9E).ShouldBeTrue("capital sharp s is sharp s");
        Fold.Equal('s', (char)0x17F).ShouldBeFalse("the long s is not an s, as in the regular expression's comparison");
        Fold.Equal((char)0x3C3, (char)0x3C2).ShouldBeFalse("final sigma is not sigma");
        Fold.Equal((char)0x3C3, (char)0x3A3).ShouldBeTrue();
        Fold.Equal((char)0x1C5, (char)0x1C6).ShouldBeTrue("the titlecase digraph is the digraph");
        Fold.Equal('i', (char)0x131).ShouldBeFalse("dotless i is not an i");
        Fold.Equal('i', (char)0x130).ShouldBeFalse("dotted capital I is not an i");
    }

    [Theory]
    [InlineData("k", "K", true)]
    [InlineData("[k]", "K", true)]
    [InlineData("[a-z]", "K", true)]
    [InlineData("[!a-z]", "K", false)]
    public void AClassIsHeldToTheSameEquivalence(string glob, string path, bool expected)
    {
        // The Kelvin sign is the character after the glob's own letter here: written as a code point so the source
        // holds no look-alike. It is in [a-z] by way of k, and in [k].
        var kelvin = ((char)0x212A).ToString();
        var rules = new IgnoreRuleSet();
        rules.AddPatterns([glob], "test");

        rules.IsIgnored(path == "K" ? kelvin : path, false).ShouldBe(expected);
    }

    [Fact]
    public void ADirectoryIsNotPrunedWhenARuleReincludesBeneathItUnderACaseVariantOfItsName()
    {
        // The matcher pairs the Kelvin sign with k, so `k/` is ignored, `k/f.txt` is re-included by the second rule,
        // and the walk must go into `k` to find it.
        var kelvin = ((char)0x212A).ToString();
        var rules = new IgnoreRuleSet();
        rules.AddPatterns(["/k/", $"!/{kelvin}/f.txt"], "test");

        rules.IsIgnored("k", isDirectory: true).ShouldBeTrue();
        rules.IsIgnored("k/f.txt", isDirectory: false).ShouldBeFalse();
        rules.MayReincludeBeneath("k").ShouldBeTrue();
        rules.MayReincludeBeneath("k/sub").ShouldBeFalse("nothing is re-included inside k/sub that k/f.txt is not");
    }
}
