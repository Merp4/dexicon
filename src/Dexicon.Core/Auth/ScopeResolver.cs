using Dexicon.Core.Catalog;
using Dexicon.Core.Indexing;
using Dexicon.Core.Search;
using Microsoft.EntityFrameworkCore;

namespace Dexicon.Core.Auth;

/// <summary>
/// Raised when a caller's authorised corpus set would be empty, or when they named a
/// corpus they cannot see. Never degraded into "search everything" and never silently
/// narrowed: a caller who asked for a corpus they cannot read gets a named error,
/// because dropping it would return incomplete results without saying so.
/// </summary>
public sealed class ScopeResolutionException(string message, IReadOnlyList<string> visibleNames)
    : Exception(message)
{
    public IReadOnlyList<string> VisibleNames { get; } = visibleNames;
}

/// <summary>
/// One corpus in a resolved scope, together with the chunk set the caller will actually
/// search. The corpus is the authorisation unit; the set is the vector space.
/// </summary>
public sealed record ScopedCorpus(Corpus Corpus, ChunkSet Set)
{
    public string Id => Corpus.Id;
    public string Name => Corpus.Name;

    /// <summary>What the caller asked for: `books`, or `books:fine` for a named set.</summary>
    public string QualifiedName => Set.IsDefault ? Corpus.Name : $"{Corpus.Name}:{Set.Name}";
}

public sealed record ResolvedScope(IReadOnlyList<ScopedCorpus> Targets)
{
    public IReadOnlyList<Corpus> Corpora => Targets.Select(t => t.Corpus).ToList();
    public IReadOnlyList<string> Ids => Targets.Select(t => t.Corpus.Id).ToList();

    /// <summary>
    /// A collection is one vector space, so a scope spanning two embedding models is two
    /// queries. Grouped by the chunk set's collection: two corpora can share a model while
    /// one of them is mid-migration to another, and each is searched in the space its own
    /// set actually lives in.
    /// </summary>
    public IEnumerable<IGrouping<string, ScopedCorpus>> ByCollection =>
        Targets.GroupBy(t => t.Set.CollectionName, StringComparer.Ordinal);
}

/// <summary>
/// The authorization boundary. One function, one place, called by every read path.
/// See docs/07-auth.md. This is the application-level guard; the repository refuses an
/// unfiltered query, and the storage layout makes one useless.
/// </summary>
public sealed class ScopeResolver(CatalogDbContext db, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>
    /// The most characters of a name or path a caller sent that an error repeats. A corpus name is at most
    /// 200 characters, so one that exists is shown whole.
    /// </summary>
    public const int ShownMax = 200;

    /// <summary>The most characters of a list of names that an error writes.</summary>
    public const int ListedMax = 1_500;

    /// <summary>How many of the names a caller asked for that are not corpora an error quotes.</summary>
    internal const int UnknownShownMax = 3;

    /// <summary>
    /// The names, comma separated, each cut at <see cref="ShownMax"/>, written while the list stays within
    /// <see cref="ListedMax"/> characters and ending at a whole name, then "(and N more)" for those left out.
    /// The names are the server's, so a long list is shortened here and not by cutting the message, which
    /// would lose the end of it. A name is cut because the first one is always written, and one of
    /// thousands of characters would otherwise be the whole bound.
    /// </summary>
    public static string Listed(IReadOnlyList<string> names)
    {
        var written = new System.Text.StringBuilder();
        var shown = 0;

        foreach (var name in names)
        {
            var text = Shown(name);
            var next = (shown == 0 ? 0 : 2) + text.Length;
            if (written.Length + next > ListedMax) break;

            if (shown > 0) written.Append(", ");
            written.Append(text);
            shown++;
        }

        if (shown < names.Count) written.Append(" (and ").Append(names.Count - shown).Append(" more)");
        return written.ToString();
    }

    /// <summary>
    /// The first <see cref="UnknownShownMax"/> of the names a caller asked for that are not corpora, each
    /// quoted and cut, then "(and N more)". The caller's list has no bound of its own, and each name
    /// is theirs to make long.
    /// </summary>
    internal static string QuotedUnknown(IReadOnlyList<string> unknown)
    {
        var written = string.Join(", ", unknown.Take(UnknownShownMax).Select(u => $"'{Shown(u)}'"));
        return unknown.Count > UnknownShownMax ? $"{written} (and {unknown.Count - UnknownShownMax} more)" : written;
    }

    /// <summary>What a caller sent, as an error repeats it: cut, so a very long one is not echoed whole.</summary>
    private static string Shown(string? text)
    {
        if (text is null) return string.Empty;
        if (text.Length <= ShownMax) return text;

        // Not between the halves of a surrogate pair.
        var cut = char.IsHighSurrogate(text[ShownMax - 1]) ? ShownMax - 1 : ShownMax;
        return string.Concat(text.AsSpan(0, cut), "...");
    }

    /// <summary>What is indexing now, for the corpora in an already-resolved scope.</summary>
    public Task<IndexingActivity> IndexingAsync(IReadOnlyCollection<string> corpusIds, CancellationToken ct = default) =>
        IndexingActivity.ReadAsync(db, corpusIds, ct);

    /// <summary>
    /// The sets a job is working on whose search can miss files, by id. True when no pass has covered every source
    /// of the set, false when one has and the job has reached a file it has to index. The others are left out: a
    /// refresh leaves the chunks of an unchanged file in place, so while it finds nothing the results are complete.
    ///
    /// How many files are missing is not known. A pass finds the new ones as it reaches them, and until it reaches
    /// the first, a set with new files is among those left out.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, bool>> UnfinishedAsync(
        IReadOnlyCollection<ChunkSet> sets, IndexingActivity activity, CancellationToken ct = default)
    {
        var working = sets.Where(s => activity.Of(s) == CorpusState.Indexing).ToList();
        var unfinished = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (working.Count == 0) return unfinished;

        var corpusIds = working.Select(s => s.CorpusId).Distinct().ToList();
        var newest = await db.Sources.Where(s => corpusIds.Contains(s.CorpusId))
            .GroupBy(s => s.CorpusId)
            .Select(g => new { CorpusId = g.Key, At = g.Max(s => s.CreatedUtc) })
            .ToDictionaryAsync(g => g.CorpusId, g => (DateTime?)g.At, ct);

        // The file a pass is on, and an upload waiting for one, which FilesDone does not count.
        var setIds = working.Select(s => s.Id).ToList();
        var pending = await db.FileChunkStates
            .Where(f => setIds.Contains(f.ChunkSetId) && f.Status == FileStatus.Pending)
            .Select(f => f.ChunkSetId).Distinct().ToListAsync(ct);

        foreach (var set in working)
        {
            if (!set.Covers(newest.GetValueOrDefault(set.CorpusId))) unfinished[set.Id] = true;
            else if (activity.HasIndexed(set) || pending.Contains(set.Id)) unfinished[set.Id] = false;
        }

        return unfinished;
    }

    /// <summary>Root path per source id, for every source of the corpora in scope, and whether it is a selection.</summary>
    public async Task<IReadOnlyDictionary<string, (string Path, bool Selection)>> SourceRootsAsync(
        IReadOnlyList<string> corpusIds, CancellationToken ct = default)
    {
        var rows = await db.Sources
            .Where(s => corpusIds.Contains(s.CorpusId) && s.RootPath != null)
            .Select(s => new { s.Id, s.RootPath, s.Kind })
            .ToListAsync(ct);

        return rows.ToDictionary(
            s => s.Id, s => (s.RootPath!, s.Kind == SourceKind.Selection), StringComparer.Ordinal);
    }

    /// <summary>
    /// The sources within an already-authorised scope whose root path matches
    /// <paramref name="rootPath"/>, exactly or as a parent folder.
    ///
    /// Takes corpus ids that resolution has ALREADY authorised, so this cannot widen a
    /// scope, only narrow one. Matching a parent is what makes `manuals` mean all ten topic
    /// folders beneath it and `manuals/AI` mean one.
    /// </summary>
    public async Task<IReadOnlyList<string>> SourceIdsAsync(
        IReadOnlyList<string> corpusIds, string rootPath, CancellationToken ct = default)
    {
        var needle = rootPath.Trim('/', '\\').Replace('\\', '/');

        var candidates = await db.Sources
            .Where(s => corpusIds.Contains(s.CorpusId))
            .Select(s => new { s.Id, s.RootPath, s.Kind })
            .ToListAsync(ct);

        // An upload source has no root path at all; it can never match a folder.
        var rooted = candidates.Where(s => s.RootPath is not null).ToList();

        var matched = rooted
            .Where(s => string.Equals(s.RootPath, needle, StringComparison.OrdinalIgnoreCase)
                        || s.RootPath!.StartsWith(needle + "/", StringComparison.OrdinalIgnoreCase))
            .Select(s => s.Id)
            .ToList();

        if (matched.Count == 0)
        {
            // The roots go in the MESSAGE, not only in VisibleNames. A caller that guessed
            // wrong is told what to guess instead, which is what the corpus-level error has
            // always done; this one carried the same list and printed none of it, so the
            // only way forward was another guess.
            // A source at the workspace root has an empty path, and "/" is the filter that selects it.
            var roots = rooted.Where(s => s.Kind != SourceKind.Selection)
                .Select(s => SearchHit.SourceLabel(s.RootPath)!).Distinct().Order(StringComparer.Ordinal).ToList();
            var none = candidates.Any(s => s.Kind == SourceKind.Selection)
                ? "They contain only curated or uploaded documents, which have no source folder. Search without a source filter."
                : "They contain only uploaded documents, which have no source folder.";

            throw new ScopeResolutionException(
                $"No source at '{Shown(rootPath)}' in the corpora searched. " +
                (roots.Count == 0
                    ? none
                    : $"Sources: {Listed(roots)}. To search several sources at once, give the folder that contains them."),
                roots);
        }

        return matched;
    }

    public async Task<ResolvedScope> ResolveReadableAsync(
        Principal principal, IReadOnlyList<string>? requestedNamesOrIds, CancellationToken ct = default)
    {
        var visible = await VisibleAsync(principal, ct);

        // A JSON null in the list binds as a null element, and Split would throw on it.
        if (requestedNamesOrIds is not null && requestedNamesOrIds.Any(r => r is null))
            throw new ScopeResolutionException(
                "A corpus name or id cannot be null.", [.. visible.Select(c => c.Name).Order(StringComparer.Ordinal)]);

        if (requestedNamesOrIds is { Count: > 0 })
        {
            var selected = new List<ScopedCorpus>();
            var unknown = new List<string>();

            foreach (var requested in requestedNamesOrIds.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                // `books` is the corpus's default set; `books:fine` names one explicitly.
                // Qualifying the name rather than adding a parameter keeps the MCP surface
                // as wide as it was; see D-11 on why the tool count is a budget.
                var (corpusPart, setPart) = Split(requested);

                var match = visible.FirstOrDefault(c =>
                    string.Equals(c.Name, corpusPart, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(c.Id, corpusPart, StringComparison.Ordinal));

                if (match is null) { unknown.Add(requested); continue; }

                var set = setPart is null
                    ? DefaultSetOf(match)
                    : match.ChunkSets.FirstOrDefault(s =>
                        string.Equals(s.Name, setPart, StringComparison.OrdinalIgnoreCase));

                if (set is null)
                {
                    var sets = match.ChunkSets.Select(s => s.Name).Order(StringComparer.Ordinal).ToList();
                    throw new ScopeResolutionException(
                        $"Corpus '{match.Name}' has no chunk set named '{Shown(setPart)}'. " +
                        (sets.Count == 0
                            ? "It has no chunk sets at all, which means nothing is indexed."
                            : $"Its sets: {Listed(sets)}."),
                        visible.Select(c => c.Name).ToList());
                }

                if (!selected.Exists(s => s.Set.Id == set.Id)) selected.Add(new ScopedCorpus(match, set));
            }

            if (unknown.Count > 0)
            {
                var names = visible.Select(c => c.Name).Order(StringComparer.Ordinal).ToList();
                throw new ScopeResolutionException(
                    $"Unknown corpus {QuotedUnknown(unknown)}. " +
                    (names.Count == 0
                        ? $"Key '{principal.Name}' can reach no corpora at all."
                        : $"Corpora this key can reach: {Listed(names)}."),
                    names);
            }

            return new ResolvedScope(selected);
        }

        if (visible.Count == 0)
            throw new ScopeResolutionException(
                $"Key '{principal.Name}' can reach no corpora. Create one in the UI, or check " +
                "which corpora this key is mapped to under Access.", []);

        // Unqualified scope is every reachable corpus at its DEFAULT set. A corpus whose
        // replacement set is still backfilling keeps serving from the live one.
        var all = visible
            .Select(c => (Corpus: c, Set: DefaultSetOf(c)))
            .Where(x => x.Set is not null)
            .Select(x => new ScopedCorpus(x.Corpus, x.Set!))
            .ToList();

        if (all.Count == 0)
            throw new ScopeResolutionException(
                $"Key '{principal.Name}' can reach {visible.Count} " +
                $"{(visible.Count == 1 ? "corpus" : "corpora")}, but none has a chunk set. " +
                "Nothing is indexed yet.", visible.Select(c => c.Name).ToList());

        return new ResolvedScope(all);
    }

    /// <summary>
    /// Splits `corpus:set`. A corpus name cannot contain a colon, so this is unambiguous;
    /// an id cannot either, being a ULID.
    /// </summary>
    private static (string Corpus, string? Set) Split(string nameOrId)
    {
        var i = nameOrId.IndexOf(':');
        return i < 0 ? (nameOrId, null) : (nameOrId[..i], nameOrId[(i + 1)..]);
    }

    /// <summary>
    /// The set marked default, or the only one, or the oldest. The fallbacks matter: a
    /// corpus with no default flag set must still be searchable rather than invisible.
    /// </summary>
    private static ChunkSet? DefaultSetOf(Corpus c) =>
        c.ChunkSets.FirstOrDefault(s => s.IsDefault)
        ?? c.ChunkSets.OrderBy(s => s.Id, StringComparer.Ordinal).FirstOrDefault();

    /// <summary>
    /// The corpora this principal may reach.
    ///
    /// An admin session reaches everything: it is the operator, and the UI has to list a
    /// corpus in order to map a key to it. A key whose <see cref="ApiToken.AllCorpora"/> is
    /// set reaches everything, which is what keeps a single-user install from having to
    /// configure anything. Any other key reaches the corpora mapped to it, and nothing when
    /// none is mapped or when the key does not exist, is revoked or has expired.
    ///
    /// Read from the catalogue on every call. Caching this on the principal would put it
    /// behind that cache's 60-second TTL, and an operator who ticks a corpus and watches an
    /// agent keep missing it for a minute concludes the feature is broken.
    /// </summary>
    public async Task<List<Corpus>> VisibleAsync(Principal principal, CancellationToken ct = default) =>
        await VisibleQuery(principal).Include(c => c.ChunkSets)
            .OrderBy(c => c.Name).ToListAsync(ct);

    /// <summary>
    /// The ids of the corpora <see cref="VisibleAsync"/> returns, by the same rule, for a
    /// caller that asks again and again: the progress stream re-reads it while it is open.
    /// </summary>
    public async Task<HashSet<string>> VisibleIdsAsync(Principal principal, CancellationToken ct = default) =>
        (await VisibleQuery(principal).AsNoTracking().Select(c => c.Id).ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// One query, so the setting and the mapping are read together. A key that has no row in
    /// <c>tokens</c>, or that is revoked or expired, matches nothing. A request is refused for such a
    /// key when it is verified, but the progress stream holds the principal it was opened with and
    /// reads this on every heartbeat, so a key revoked while it is open stops receiving reports.
    /// </summary>
    private IQueryable<Corpus> VisibleQuery(Principal principal)
    {
        if (principal.Has(Scopes.Admin)) return db.Corpora;

        var tokenId = principal.TokenId;
        var now = _clock.GetUtcNow().UtcDateTime;
        return db.Corpora.Where(c => db.Tokens.Any(t =>
            t.Id == tokenId
            && t.RevokedUtc == null && (t.ExpiresUtc == null || t.ExpiresUtc > now)
            && (t.AllCorpora || t.Corpora.Any(tc => tc.CorpusId == c.Id))));
    }

    /// <summary>
    /// The corpus a write targets, resolved within what the caller can reach.
    ///
    /// There is no owner to check any more, so this narrows and never widens: the scope
    /// guard at the endpoint decides whether the caller may write at all, and this decides
    /// which corpus they meant. Both are required, and neither substitutes for the other.
    /// </summary>
    public async Task<Corpus> ResolveWritableAsync(
        Principal principal, string nameOrId, CancellationToken ct = default)
    {
        var visible = await VisibleAsync(principal, ct);

        var corpus = visible.FirstOrDefault(c =>
            string.Equals(c.Name, nameOrId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.Id, nameOrId, StringComparison.Ordinal));

        if (corpus is not null) return corpus;

        var names = visible.Select(c => c.Name).Order(StringComparer.Ordinal).ToList();
        throw new ScopeResolutionException(
            $"No corpus named '{Shown(nameOrId)}' is reachable by key '{principal.Name}'. " +
            (names.Count == 0
                ? "It is mapped to no corpora that exist."
                : $"Corpora this key can reach: {Listed(names)}."),
            names);
    }
}
