using Dexicon.Core.Selection;

namespace Dexicon.Tests;

/// <summary>What a word or phrase of a rule finds in a title or a text.</summary>
public sealed class WordListTests
{
    [Theory]
    [InlineData("raft", "The Raft paper", true)]
    [InlineData("raft", "A draft of the paper", false)]
    [InlineData("raft", "Rafting", false)]
    [InlineData("database", "Distributed databases", true)]
    [InlineData("index", "Two INDEXES", true)]
    [InlineData("index", "Indexing", false)]
    [InlineData("index*", "Indexing", true)]
    [InlineData("index*", "reindexing", false)]
    [InlineData("exploit", "Exploiting parallelism", false)]
    [InlineData("sql", "MySQLNotesForProfessionals", true)]
    [InlineData("sql", "Inside PostgreSQL", true)]
    [InlineData("server", "MicrosoftSQLServerNotes", true)]
    [InlineData("sql", "nosqlite", false)]
    [InlineData("sql", "sql_mode", true)]
    [InlineData("c++", "Modern C++ design", true)]
    [InlineData(".net", "Pro .NET memory", true)]
    [InlineData("b-tree", "Shadowed B-trees", true)]
    [InlineData("lock free", "a lock\r\n  free queue", true)]
    [InlineData("lock free", "a lockfree queue", false)]
    [InlineData("lock free", "a lock", false)]
    [InlineData("数据库", "分布式数据库系统", true)]
    [InlineData("cafe", "cafe\u0301", false)]
    [InlineData("pdf", "PDFs", true)]
    [InlineData("\u0915\u092E", "\u0915\u092E\u0940", false)]
    public void AnEntryFindsWholeWords(string entry, string text, bool found) =>
        Assert.Equal(found, WordList.Of([entry]).IsIn(text));

    [Fact]
    public void MentionsAreInOrderAndTheLongestEntryAtAPlaceCountsOnce()
    {
        var found = WordList.Of(["sql", "SQL server", "table"]).Find("A table in SQL  Server, and SQL tables").ToList();

        Assert.Equal(
            [new Mention(2, 5, "table"), new Mention(11, 11, "SQL server"), new Mention(28, 3, "sql"), new Mention(32, 6, "table")],
            found);
    }

    [Fact]
    public void AnAsteriskAloneIsNoEntry()
    {
        Assert.False(WordList.IsUsable(" * "));
        Assert.True(WordList.IsUsable("a*"));
    }
}
