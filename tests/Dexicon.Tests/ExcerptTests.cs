using Dexicon.Core.Selection;

namespace Dexicon.Tests;

/// <summary>The part of a document a reviewer is shown.</summary>
public sealed class ExcerptTests
{
    private static Excerpt Of(string text, params string[] words) => Excerpt.Of(text, WordList.Of(words).Find(text));

    [Fact]
    public void ThePartWithTheMostDifferentWordsIsShownWithThemMarked()
    {
        var filler = string.Concat(Enumerable.Repeat("nothing here ", 60));
        var excerpt = Of($"{filler} sql sql sql {filler} the index\nof a   database {filler}", "sql", "index", "database");

        Assert.False(excerpt.FromStart);
        Assert.Contains("the index of a database", excerpt.Text);
        Assert.Equal(["index", "database"], excerpt.Marks.Select(m => excerpt.Text.Substring(m.Start, m.Length)));
        Assert.Equal([new ExcerptWord("sql", 3), new("database", 1), new("index", 1)], excerpt.Words);
        Assert.InRange(excerpt.Text.Length, 1, Excerpt.Length);
    }

    [Fact]
    public void ADocumentWithoutTheWordsShowsItsStart()
    {
        var excerpt = Excerpt.Of("\n\n  Opening\tlines", []);

        Assert.Equal(("Opening lines", true, 0), (excerpt.Text, excerpt.FromStart, excerpt.Marks.Count));
    }

    [Fact]
    public void AnEmptyTextGivesAnEmptyExcerpt() => Assert.Equal(string.Empty, Excerpt.Of(string.Empty, []).Text);

    [Fact]
    public void ACutBesideAnEmojiLeavesNoHalfCharacter()
    {
        const string emoji = "\U0001F600";
        var atTheEnd = new string('x', Excerpt.Length - 1) + emoji;
        var cut = Excerpt.Of(atTheEnd, [new Mention(60, 1, "x"), new Mention(Excerpt.Length - 1, 2, "smile")]);
        var opened = Excerpt.Of(string.Concat(Enumerable.Repeat(emoji, 50)) + "xsql", [new Mention(101, 3, "sql")]);

        Assert.All(new[] { cut, opened }, e => Assert.True(e.Text.IsNormalized()));
        Assert.Equal(new string('x', Excerpt.Length - 1), cut.Text[..(Excerpt.Length - 1)]);
        Assert.All(cut.Marks, m => Assert.InRange(m.Start + m.Length, 1, cut.Text.Length));
        Assert.False(char.IsLowSurrogate(opened.Text[0]));
    }

    [Fact]
    public void OverlappingMentionsAndACutAtTheEndKeepMarksInsideTheText()
    {
        var text = string.Concat(Enumerable.Repeat("database ", 80));
        Mention[] mentions = [.. Enumerable.Range(0, 80).SelectMany(i => new[] { new Mention(i * 9, 8, "database"), new Mention(i * 9 + 4, 4, "base") })];

        var excerpt = Excerpt.Of(text, mentions);

        Assert.NotEmpty(excerpt.Marks);
        Assert.All(excerpt.Marks, m => Assert.InRange(m.Start + m.Length, 1, excerpt.Text.Length));
    }
}
