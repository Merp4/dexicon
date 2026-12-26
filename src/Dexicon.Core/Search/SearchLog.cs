using System.Threading.Channels;
using Dexicon.Core.Catalog;
using Dexicon.Core.Configuration;
using Microsoft.Extensions.Options;

namespace Dexicon.Core.Search;

/// <summary>
/// Where a finished search is recorded. Takes the row and returns at once: a search never waits on its own
/// record, and a record that cannot be kept is counted and dropped rather than raised.
/// </summary>
public interface ISearchLog
{
    void Record(SearchLogRow row);
}

/// <summary>
/// What narrowed a search, as the search log keeps it. Search history lists the filters, and Search again restores them
/// and the limit. The characters returned per hit are left out: they change how a hit is shown and not which hits are found.
/// </summary>
public sealed record SearchLogFilters
{
    public required int Limit { get; init; }
    public string? PathPrefix { get; init; }
    public string? Source { get; init; }

    /// <summary>The languages the search was limited to, separated by commas.</summary>
    public string? Language { get; init; }
    public string? Symbol { get; init; }
    public string? Section { get; init; }
    public string? Phrase { get; init; }

    /// <summary>False when the search asked for every copy of a document.</summary>
    public bool DistinctTitles { get; init; } = true;

    /// <summary>
    /// At least one text above was cut at <see cref="SearchLog.MaxQueryChars"/> characters, so these are not the filters
    /// that ran.
    /// </summary>
    public bool Cut { get; init; }

    /// <summary>The filters of a request. A blank text is no filter, as it is in the search.</summary>
    internal static SearchLogFilters Of(SearchRequest request, SearchPhrase? phrase, IReadOnlyList<string> languages) => new()
    {
        Limit = request.Limit,
        PathPrefix = Set(request.PathPrefix),
        Source = Set(request.Source),
        Language = Set(string.Join(',', languages)),
        Symbol = Set(request.Symbol),
        Section = Set(request.Section),
        Phrase = phrase?.Text,
        DistinctTitles = request.DistinctTitles,
    };

    /// <summary>The same filters with each text within the log's length.</summary>
    internal SearchLogFilters Shortened()
    {
        var kept = this with
        {
            PathPrefix = SearchLog.Cut(PathPrefix, SearchLog.MaxQueryChars),
            Source = SearchLog.Cut(Source, SearchLog.MaxQueryChars),
            Language = SearchLog.Cut(Language, SearchLog.MaxQueryChars),
            Symbol = SearchLog.Cut(Symbol, SearchLog.MaxQueryChars),
            Section = SearchLog.Cut(Section, SearchLog.MaxQueryChars),
            Phrase = SearchLog.Cut(Phrase, SearchLog.MaxQueryChars),
        };
        return kept == this ? this : kept with { Cut = true };
    }

    /// <summary>The limit and the switch, without anything a caller typed.</summary>
    internal SearchLogFilters WithoutText() => new() { Limit = Limit, DistinctTitles = DistinctTitles };

    private static string? Set(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

/// <summary>Records nothing. What a <see cref="SearchService"/> built without a log uses.</summary>
public sealed class NullSearchLog : ISearchLog
{
    public static readonly NullSearchLog Instance = new();

    public void Record(SearchLogRow row)
    {
    }
}

/// <summary>
/// The queue between searches and <see cref="SearchLogWriter"/>. Bounded, because the writer shares the
/// catalogue's single writer with indexing and a long wait there must not become memory: when the queue is
/// full the new row is dropped, and <see cref="Dropped"/> counts it for the Search history screen.
///
/// The text policy lives here, in one place, so no caller decides what is kept: the query and each filter's text are cut at
/// <see cref="MaxQueryChars"/> characters, and removed when <c>StoreQueryText</c> is off.
/// </summary>
public sealed class SearchLog(IOptions<DexiconOptions> options) : ISearchLog
{
    /// <summary>
    /// Characters of a query kept. A prompt sent by the context hook can be many thousands, and the first part says
    /// what it was about.
    /// </summary>
    public const int MaxQueryChars = 500;

    /// <summary>Characters of the list of corpora kept. Names are at most 200 each, so a scope of several is cut.</summary>
    public const int MaxCorporaChars = 500;

    /// <summary>Rows waiting for the writer. A search every few seconds never nears it.</summary>
    internal const int Capacity = 1_000;

    private readonly Channel<SearchLogRow> _queue = Channel.CreateBounded<SearchLogRow>(
        new BoundedChannelOptions(Capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
        });

    private long _dropped;

    internal ChannelReader<SearchLogRow> Reader => _queue.Reader;

    /// <summary>Rows dropped since the host started: the queue was full, or the catalogue refused the write.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    internal void CountDropped(int rows) => Interlocked.Add(ref _dropped, rows);

    public void Record(SearchLogRow row)
    {
        var settings = options.Value.SearchLog;
        if (!settings.Enabled) return;

        row.Query = settings.StoreQueryText ? Cut(row.Query, MaxQueryChars) : null;
        row.Filters = settings.StoreQueryText ? row.Filters?.Shortened() : row.Filters?.WithoutText();
        row.Corpora = CutList(row.Corpora, MaxCorporaChars);

        // Wait mode with TryWrite refuses when full instead of blocking, which is the drop.
        if (!_queue.Writer.TryWrite(row)) CountDropped(1);
    }

    /// <summary>
    /// A comma separated list cut at a whole name when it is longer than <paramref name="max"/>, with <c>,…</c> at the
    /// end to say names are missing. A cut in the middle of a name would read as a corpus that does not exist.
    /// </summary>
    internal static string CutList(string list, int max)
    {
        if (list.Length <= max) return list;

        var room = max - 2;
        var comma = list.LastIndexOf(',', room);
        return comma > 0 ? list[..comma] + ",…" : (Cut(list, max - 1) ?? string.Empty) + "…";
    }

    /// <summary>The text cut at <paramref name="max"/> characters, never between the halves of a surrogate pair.</summary>
    internal static string? Cut(string? text, int max)
    {
        if (text is null || text.Length <= max) return text;

        var end = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
        return text[..end];
    }
}
