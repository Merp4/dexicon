using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Core.Indexing;
using Dexicon.Infrastructure;
using Dexicon.Mcp;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;

namespace Dexicon.Api;

/// <summary>One setting a request would set.</summary>
/// <param name="From">What it is now. Absent for something new, and for a decided request in a list.</param>
public sealed record ConfigChangeLine(string Setting, string To, string? From = null);

/// <summary>The nullable members trail with a default, as <see cref="ProposalView"/>'s do.</summary>
/// <param name="Folder">The folder a source reads, or a new corpus's first. Empty is the whole workspace.</param>
/// <param name="Changes">Worked out when a person looks, from what was sent and what is there now.</param>
/// <param name="Gone">The corpus or source is no longer there, so approving would record the request as failed.</param>
/// <param name="Blocker">Why approving it would be refused now, or absent when nothing stands in the way.</param>
/// <param name="PreviewKey">
/// Changes when the corpus's default filters or file sources do, so that a file preview made before is out of date.
/// Absent when there is no corpus yet, or nothing is waiting.
/// </param>
public sealed record ConfigRequestView(
    string Id, DateTime CreatedUtc, string KeyName, string CorpusName, string Kind, string Reason, string Status,
    IReadOnlyList<ConfigChangeLine> Changes, bool Gone, string? Folder = null, string? SourceKind = null,
    DateTime? DecidedUtc = null, string? Error = null, string? Blocker = null, string? PreviewKey = null);

/// <param name="Request">Absent when the values sent are the ones already there, so nothing was recorded.</param>
public sealed record ConfigFiled(ConfigRequest? Request, bool AlreadyPending = false);

/// <summary>The spellings the API uses for a request's kind.</summary>
public static class ConfigRequestKinds
{
    public static string Name(ConfigRequestKind kind) => kind switch
    {
        ConfigRequestKind.CreateCorpus => "create_corpus",
        ConfigRequestKind.ChangeCorpus => "change_corpus",
        ConfigRequestKind.AddSource => "add_source",
        ConfigRequestKind.ChangeSource => "change_source",
        _ => "unknown",
    };

    internal static bool IsChange(ConfigRequestKind kind) =>
        kind is ConfigRequestKind.ChangeCorpus or ConfigRequestKind.ChangeSource;
}

/// <summary>
/// Configuration changes an agent asks for and a person decides, for a key holding
/// <c>configure-with-approval</c> (docs/decisions.md D-56).
///
/// A request stores the tool's arguments. Filing it, showing it and approving it each run
/// <see cref="ConfigureTools.CorpusChangeAsync"/> or <see cref="ConfigureTools.SourceChangeAsync"/>, the path
/// a <c>configure</c> key's change takes: checked only for the first two, applied for the third. So an
/// approved change is held to the rules as they stand when it is approved.
///
/// As with a removal (<see cref="ProposalService"/>), the request is marked decided on the tracked row before
/// the change runs, and the change's own save writes both.
///
/// Lock order: <see cref="Deciding"/> here, then the locks a change takes itself (the tool's lock for adding a
/// source, <see cref="CorpusConfiguration.Naming"/>). <see cref="ProposalService.Proposing"/> covers filing
/// only, and nothing that takes <c>Naming</c> runs under it.
/// </summary>
public sealed class ConfigRequestService(
    CatalogDbContext db,
    CorpusConfiguration config,
    ScopeResolver scopes,
    ILoggerFactory logs,
    TimeProvider clock)
{
    /// <summary>How many a key may have waiting, counted apart from its removal requests.</summary>
    public const int MaxPendingPerKey = 10;

    /// <summary>The most characters of arguments a request stores: a list of globs is the caller's to size.</summary>
    public const int ArgumentsMax = 16_000;

    private static readonly SemaphoreSlim Deciding = new(1, 1);

    // Relaxed, so that ordinary letters outside ASCII are stored, and counted against the size limit, as themselves
    // rather than as six characters each. The text is stored in the catalogue and read back here; it is not written
    // into a page.
    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly ILogger log = logs.CreateLogger("Dexicon.Configure");

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>A refusal from <see cref="CorpusConfiguration"/> while a change is being approved, kept whole.</summary>
    private sealed class Refusal(ConfigRefusal refused) : Exception(refused.Detail)
    {
        public ConfigRefusal Refused { get; } = refused;
    }

    // ---- asking -----------------------------------------------------------------------------

    /// <summary>
    /// Records a change for a person to decide, or finds the same one already waiting. What the change tool
    /// would refuse is refused now, by the exception it throws; <paramref name="refuse"/> words a refusal from
    /// <see cref="CorpusConfiguration"/>.
    /// </summary>
    [SuppressMessage("Dexicon.Cancellation", "TokenAfterCommit", Justification =
        "RunAsync is called with CheckOnly, which returns before any write. The one write here is the last save.")]
    internal async Task<ConfigOutcome<ConfigFiled>> FileAsync(
        Principal principal, ConfigRequestKind kind, string corpus, ConfigArguments args, string? reason,
        Func<ConfigRefusal, Exception> refuse, CancellationToken ct)
    {
        var why = (reason ?? string.Empty).ReplaceLineEndings(" ").Trim();
        if (why.Length > ProposalService.ReasonMax)
            return new ConfigRefusal("The reason is too long",
                $"A reason is at most {ProposalService.ReasonMax} characters and this one is {why.Length}.", 400);

        if (JsonSerializer.Serialize(args, Json).Length is var size && size > ArgumentsMax)
            return new ConfigRefusal("The request is too large",
                $"What was sent is {size:N0} characters and a request holds at most {ArgumentsMax:N0}. "
                + "Send fewer or shorter patterns.", 400);

        var run = new ConfigRun(principal, scopes, db, config, logs, CheckOnly: true, refuse);
        await RunAsync(run, kind, corpus, args, ct);
        var target = run.Target ?? throw new InvalidOperationException("The check did not say what the request is for.");

        // The folder and kind as they resolve, so that one of either sent two ways is one request, and the
        // screen reads the kind that will be applied.
        args = args with { Folder = target.Folder, SourceKind = args.SourceKind?.Trim().ToLowerInvariant() };

        var request = new ConfigRequest
        {
            Id = Ulid.NewUlid().ToString(),
            CreatedUtc = Now,
            TokenId = principal.TokenId,
            TokenName = principal.TokenName,
            Kind = kind,
            CorpusId = target.CorpusId,
            CorpusName = target.CorpusName,
            SourceId = target.SourceId,
            Arguments = JsonSerializer.Serialize(args, Json),
            Reason = why,
            Status = ProposalStatus.Pending,
        };

        if (ConfigRequestKinds.IsChange(kind))
        {
            var (corpusNow, sourceNow) = await TargetsAsync(request, ct);
            var moving = Describe(kind, args, corpusNow, sourceNow)
                .Where(l => l.From != l.To).Select(l => l.Setting).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (moving.Count == 0) return new ConfigFiled(null);

            // Only what moves is kept. A setting sent at the value it has would otherwise be applied again at
            // approval, over whatever had been done to it since.
            args = Only(args, moving);
            request.Arguments = JsonSerializer.Serialize(args, Json);
        }

        var stored = request.Arguments;

        // Asked for only once there is something to decide, so a call that reads what is there needs none.
        if (why.Length == 0)
            return new ConfigRefusal("A reason is required",
                "Give a reason of one line that says why you want this change. The person who decides reads it.", 400);

        await ProposalService.Proposing.WaitAsync(ct);
        try
        {
            var waiting = await db.ConfigRequests.AsNoTracking()
                .Where(r => r.TokenId == principal.TokenId && r.Status == ProposalStatus.Pending)
                .ToListAsync(ct);
            var same = waiting.Find(r => r.Kind == kind && r.CorpusId == request.CorpusId && r.SourceId == request.SourceId
                                         && r.Arguments == stored
                                         && string.Equals(r.CorpusName, request.CorpusName, StringComparison.OrdinalIgnoreCase));
            if (same is not null) return new ConfigFiled(same, AlreadyPending: true);
            if (waiting.Count >= MaxPendingPerKey)
                return new ConfigRefusal("Too many requests waiting",
                    $"This key has {waiting.Count} changes waiting for a decision, which is the most it may have. "
                    + "Whoever runs Dexicon has to decide them first.", 429);

            // Read under the lock a rename holds too: the copies above are from before it.
            if (request.CorpusId is { } corpusId)
                request.CorpusName = await db.Corpora.Where(c => c.Id == corpusId).Select(c => c.Name).FirstOrDefaultAsync(ct)
                                     ?? request.CorpusName;
            request.TokenName = await db.Tokens.Where(t => t.Id == principal.TokenId).Select(t => t.Name).FirstOrDefaultAsync(ct)
                                ?? request.TokenName;

            db.ConfigRequests.Add(request);
            await db.SaveChangesAsync(ct);
        }
        finally { ProposalService.Proposing.Release(); }

        log.LogInformation("Key {Key} asked to {Kind} for corpus {Corpus}: {Reason}",
            LogText.OneLine(request.TokenName), ConfigRequestKinds.Name(kind), LogText.OneLine(request.CorpusName),
            LogText.OneLine(why));
        return new ConfigFiled(request);
    }

    private static Task<string> RunAsync(
        ConfigRun run, ConfigRequestKind kind, string corpus, ConfigArguments args, CancellationToken ct) => kind switch
        {
            ConfigRequestKind.CreateCorpus => ConfigureTools.CorpusChangeAsync(run, corpus, create: true, args, ct),
            ConfigRequestKind.ChangeCorpus => ConfigureTools.CorpusChangeAsync(run, corpus, create: false, args, ct),
            ConfigRequestKind.AddSource => ConfigureTools.SourceChangeAsync(run, corpus, create: true, args, ct),
            ConfigRequestKind.ChangeSource => ConfigureTools.SourceChangeAsync(run, corpus, create: false, args, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown request kind."),
        };

    /// <summary>Who an approval or a check runs as: the key that asked, so its reach as it is now applies.</summary>
    private static Principal Asker(ConfigRequest r) =>
        new(r.TokenId, r.TokenName, new HashSet<string>(StringComparer.Ordinal) { Scopes.Configure });

    private static ConfigArguments Arguments(ConfigRequest r) =>
        JsonSerializer.Deserialize<ConfigArguments>(r.Arguments, Json)
        ?? throw new InvalidOperationException($"Request {r.Id} has no arguments.");

    private async Task<(Corpus? Corpus, Source? Source)> TargetsAsync(ConfigRequest r, CancellationToken ct)
    {
        var corpus = r.CorpusId is null ? null : await db.Corpora.AsNoTracking().FirstOrDefaultAsync(c => c.Id == r.CorpusId, ct);
        var source = r.SourceId is null ? null
            : await db.Sources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == r.SourceId && s.CorpusId == r.CorpusId, ct);
        return (corpus, source);
    }

    private static bool IsGone(ConfigRequest r, Corpus? corpus, Source? source) =>
        (r.Kind != ConfigRequestKind.CreateCorpus && corpus is null) || (r.Kind == ConfigRequestKind.ChangeSource && source is null);

    // ---- what a request would do ------------------------------------------------------------

    /// <summary>
    /// Every setting a request sets, from what was sent. Given the corpus or source it changes, each line also
    /// says what is there now, which may be what is asked for: approving applies each line.
    /// </summary>
    internal static List<ConfigChangeLine> Describe(
        ConfigRequestKind kind, ConfigArguments a, Corpus? corpus, Source? source)
    {
        var lines = new List<ConfigChangeLine>();
        var resets = new HashSet<string>((a.Reset ?? []).Where(n => n is not null).Select(n => n.Trim()), StringComparer.OrdinalIgnoreCase);
        var onSource = kind is ConfigRequestKind.AddSource or ConfigRequestKind.ChangeSource;
        var unset = onSource ? "follows the corpus" : "the server's setting";
        var current = onSource ? source is not null : corpus is not null;

        void Line(string setting, bool sent, string? to, string? from)
        {
            var reset = resets.Contains(setting);
            if (!sent && !reset) return;
            lines.Add(new ConfigChangeLine(setting, reset ? unset : to ?? unset, current ? from ?? unset : null));
        }

        if (a.Description is not null)
            lines.Add(new ConfigChangeLine("description", a.Description, corpus?.Description));

        // An empty include list is no include filter, which lets every file in.
        const string Unfiltered = "none, so every file is included";
        Line("include", a.Include is not null, List(a.Include, Unfiltered),
            List(SourceFilters.Globs(onSource ? source?.IncludeGlobs : corpus?.DefaultIncludeGlobs), Unfiltered));
        Line("exclude", a.Exclude is not null, List(a.Exclude),
            List(SourceFilters.Globs(onSource ? source?.ExcludeGlobs : corpus?.DefaultExcludeGlobs)));
        Line("gitignore", a.Gitignore is not null, OnOff(a.Gitignore),
            OnOff(onSource ? source?.UseGitignore : corpus?.DefaultUseGitignore));
        Line("maxFileKb", a.MaxFileKb is not null, a.MaxFileKb?.ToString(CultureInfo.InvariantCulture),
            Kb(onSource ? source?.MaxFileBytes : corpus?.DefaultMaxFileBytes));

        if (onSource) History(lines, a, resets, source);
        return lines;
    }

    private static void History(
        List<ConfigChangeLine> lines, ConfigArguments a, HashSet<string> resets, Source? source)
    {
        var historyResets = resets.Where(n => Settings.Any(s => string.Equals(s.Name, n, StringComparison.OrdinalIgnoreCase))).ToList();
        if (a.History is null && historyResets.Count == 0) return;
        if (!string.Equals(a.SourceKind?.Trim(), "history", StringComparison.OrdinalIgnoreCase)) return;

        var before = source is null ? new GitHistoryOptions() : GitHistoryOptions.FromJson(source.GitOptions);
        var after = ConfigureTools.Merge(before, a.History, historyResets);
        foreach (var (name, read, sent) in Settings)
        {
            var reset = resets.Contains(name);
            if (!reset && (a.History is null || !sent(a.History))) continue;
            lines.Add(new ConfigChangeLine(name, read(after), source is null ? null : read(before)));
        }
    }

    /// <summary>A history setting by the name configure_source uses, as text, and whether a request sent it.</summary>
    private static readonly (string Name, Func<GitHistoryOptions, string> Read, Func<HistorySettings, bool> Sent)[] Settings =
    [
        ("follow", o => o.Ref, h => h.Follow is not null),
        ("message", o => OnOff(o.IncludeMessage)!, h => h.Message is not null),
        ("stat", o => OnOff(o.IncludeStat)!, h => h.Stat is not null),
        ("diff", o => OnOff(o.IncludeDiff)!, h => h.Diff is not null),
        ("maxDiffKb", o => Kb(o.MaxDiffBytes)!, h => h.MaxDiffKb is not null),
        ("merges", o => OnOff(o.IncludeMerges)!, h => h.Merges is not null),
        ("maxCommits", o => o.MaxCommits?.ToString(CultureInfo.InvariantCulture) ?? "all", h => h.MaxCommits is not null),
        ("keepIndexed", o => OnOff(o.KeepIndexed)!, h => h.KeepIndexed is not null),
        ("since", o => o.Since?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "any date", h => h.Since is not null),
        ("stashes", o => OnOff(o.IncludeStashes)!, h => h.Stashes is not null),
    ];

    /// <summary>The settings named in <paramref name="moving"/>, and what says where they are set.</summary>
    private static ConfigArguments Only(ConfigArguments a, HashSet<string> moving)
    {
        var history = a.History is not { } h ? null : h with
        {
            Follow = moving.Contains("follow") ? h.Follow : null,
            Message = moving.Contains("message") ? h.Message : null,
            Stat = moving.Contains("stat") ? h.Stat : null,
            Diff = moving.Contains("diff") ? h.Diff : null,
            MaxDiffKb = moving.Contains("maxDiffKb") ? h.MaxDiffKb : null,
            Merges = moving.Contains("merges") ? h.Merges : null,
            // keepIndexed applies only with maxCommits and changes what it removes, so the two stay together.
            MaxCommits = moving.Contains("maxCommits") || moving.Contains("keepIndexed") ? h.MaxCommits : null,
            KeepIndexed = moving.Contains("keepIndexed") || moving.Contains("maxCommits") ? h.KeepIndexed : null,
            Since = moving.Contains("since") ? h.Since : null,
            Stashes = moving.Contains("stashes") ? h.Stashes : null,
        };
        var reset = a.Reset?.Where(n => n is not null && moving.Contains(n.Trim())).ToList();

        return a with
        {
            Description = moving.Contains("description") ? a.Description : null,
            Include = moving.Contains("include") ? a.Include : null,
            Exclude = moving.Contains("exclude") ? a.Exclude : null,
            Gitignore = moving.Contains("gitignore") ? a.Gitignore : null,
            MaxFileKb = moving.Contains("maxFileKb") ? a.MaxFileKb : null,
            Reset = reset is { Count: > 0 } ? reset : null,
            History = history == new HistorySettings() ? null : history,
        };
    }

    /// <summary>
    /// Each pattern quoted, so that one holding a comma does not read as two, and none reads as the words for
    /// an unset list. Two lists that differ give two texts, which is what <see cref="Only"/> compares.
    /// </summary>
    private static string? List(IReadOnlyList<string>? globs, string empty = "none") =>
        globs is null ? null : globs.Count == 0 ? empty
            : string.Join(", ", globs.Select(g => "\"" + g.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""));

    private static string? OnOff(bool? value) => value is null ? null : value.Value ? "on" : "off";

    /// <summary>To four places, which tells any two byte counts apart: a limit set in the UI in MB is rarely whole KB.</summary>
    private static string? Kb(int? bytes) => bytes is null ? null : (bytes.Value / 1024.0).ToString("0.####", CultureInfo.InvariantCulture);

    // ---- showing ----------------------------------------------------------------------------

    /// <summary>
    /// A value as the approval screen shows it. A character that displays as nothing, reorders the text around it
    /// or passes for an ordinary space is written as its code point, so that the screen shows what is applied.
    /// <paramref name="prose"/> keeps line breaks and tabs, for a description.
    /// </summary>
    internal static string Visible(string value, bool prose = false)
    {
        var shown = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
        {
            if (Hidden(rune) && !(prose && rune.Value is '\n' or '\r' or '\t'))
                shown.Append(CultureInfo.InvariantCulture, $"⟨U+{rune.Value:X4}⟩");
            else
                shown.Append(rune);
        }

        return shown.ToString();
    }

    /// <summary>
    /// A pattern, a folder or a new corpus name: <see cref="Visible"/>, with every other character outside ASCII
    /// named after it, since letters and symbols among them look the same as ASCII ones.
    /// </summary>
    internal static string Identifier(string value)
    {
        const int Named = 8;
        var others = value.EnumerateRunes()
            .Where(r => !r.IsAscii && !Hidden(r))
            .Select(r => $"U+{r.Value:X4}").Distinct().ToList();
        if (others.Count == 0) return Visible(value);

        var more = others.Count > Named ? $" and {others.Count - Named} more" : "";
        return $"{Visible(value)} [non-ASCII: {string.Join(", ", others.Take(Named))}{more}]";
    }

    private static bool Hidden(Rune rune) =>
        rune.Value != ' '
        && (LogText.IsHostile(rune, includeC0: true)
            || Rune.GetUnicodeCategory(rune) is UnicodeCategory.SpaceSeparator or UnicodeCategory.PrivateUse
                or UnicodeCategory.OtherNotAssigned
            // The brackets the code points are written in, so that typed text cannot pass for one of them.
            || rune.Value is 0x27E8 or 0x27E9
            // Displayed as nothing, and in none of those categories: joiners, fillers, variation selectors and
            // the blank braille pattern.
            || rune.Value is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or 0x2800 or 0x3164 or 0xFFA0
                or (>= 0x180B and <= 0x180F) or (>= 0xFE00 and <= 0xFE0F) or (>= 0xE0000 and <= 0xE0FFF));

    // ---- reading ----------------------------------------------------------------------------

    public Task<int> PendingCountAsync(CancellationToken ct) =>
        db.ConfigRequests.CountAsync(r => r.Status == ProposalStatus.Pending, ct);

    /// <summary>What is waiting, oldest first, or what has been decided, newest first.</summary>
    [SuppressMessage("Dexicon.Cancellation", "TokenAfterCommit", Justification =
        "BlockerAsync runs the change with CheckOnly, which returns before any write. Listing writes nothing.")]
    public async Task<List<ConfigRequestView>> ListAsync(bool decided, int take, CancellationToken ct)
    {
        var rows = decided
            ? await db.ConfigRequests.AsNoTracking().Where(r => r.Status != ProposalStatus.Pending)
                .OrderByDescending(r => r.DecidedUtc).ThenByDescending(r => r.Id).Take(take).ToListAsync(ct)
            : await db.ConfigRequests.AsNoTracking().Where(r => r.Status == ProposalStatus.Pending)
                .OrderBy(r => r.CreatedUtc).ThenBy(r => r.Id).Take(take).ToListAsync(ct);

        var views = new List<ConfigRequestView>(rows.Count);
        foreach (var r in rows)
        {
            if (decided)
            {
                views.Add(View(r, Describe(r.Kind, Arguments(r), null, null)));
                continue;
            }

            var (corpus, source) = await TargetsAsync(r, ct);
            var gone = IsGone(r, corpus, source);
            var blocker = gone ? null : await DeadKeyAsync(r, ct) ?? await BlockerAsync(r, ct);
            var view = View(r, Describe(r.Kind, Arguments(r), corpus, source), gone, blocker);
            views.Add(r.Kind == ConfigRequestKind.AddSource && corpus is not null
                ? view with { PreviewKey = await PreviewKeyAsync(corpus, ct) }
                : view);
        }

        return views;
    }

    /// <summary>A hash of the settings a preview of a new source on this corpus is computed from.</summary>
    private async Task<string> PreviewKeyAsync(Corpus corpus, CancellationToken ct)
    {
        var sources = await db.Sources.AsNoTracking()
            .Where(s => s.CorpusId == corpus.Id && s.Kind == SourceKind.Workspace)
            .OrderBy(s => s.Id)
            .Select(s => new { s.Id, s.RootPath, s.IncludeGlobs, s.ExcludeGlobs, s.UseGitignore, s.MaxFileBytes })
            .ToListAsync(ct);
        var settings = JsonSerializer.SerializeToUtf8Bytes(new
        {
            corpus.DefaultIncludeGlobs,
            corpus.DefaultExcludeGlobs,
            corpus.DefaultUseGitignore,
            corpus.DefaultMaxFileBytes,
            sources,
        });
        return Convert.ToHexString(SHA256.HashData(settings));
    }

    /// <summary>
    /// Why the key that asked can no longer act, or null. Approving runs as that key: a revoked or expired key,
    /// or one whose configure scopes have been taken away, has its requests refused, and a corpus it asked to
    /// create would otherwise be granted to it.
    /// </summary>
    private async Task<string?> DeadKeyAsync(ConfigRequest r, CancellationToken ct)
    {
        var key = await db.Tokens.AsNoTracking().Where(t => t.Id == r.TokenId)
            .Select(t => new { t.RevokedUtc, t.ExpiresUtc, t.Scopes }).FirstOrDefaultAsync(ct);
        if (key is null || key.RevokedUtc is not null) return "The key that asked has been revoked.";
        if (key.ExpiresUtc <= Now) return "The key that asked has expired.";

        var held = key.Scopes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return held.Contains(Scopes.ConfigureWithApproval) || held.Contains(Scopes.Configure)
            ? null
            : "The key that asked may no longer configure.";
    }

    /// <summary>What approving would be refused with now, or null.</summary>
    private async Task<string?> BlockerAsync(ConfigRequest r, CancellationToken ct)
    {
        try
        {
            var run = new ConfigRun(Asker(r), scopes, db, config, logs, CheckOnly: true, refused => new Refusal(refused));
            await RunAsync(run, r.Kind, r.CorpusId ?? r.CorpusName, Arguments(r), ct);
            return null;
        }
        catch (Refusal ex) { return ForApprover(ex.Refused); }
        catch (McpException ex) { return Told(ex.Message); }
    }

    /// <summary>A refusal worded for the agent that would make the call is said to be.</summary>
    private static string Told(string refusal) => $"The agent's call would be told: {refusal}";

    /// <summary>
    /// What the approver is shown. A refusal with separate wording for an agent has a detail written for whoever
    /// administers the server; one without was worded for the caller.
    /// </summary>
    internal static string ForApprover(ConfigRefusal refused) =>
        refused.AgentDetail is null ? Told(refused.Detail) : refused.Detail;

    private static ConfigRequestView View(
        ConfigRequest r, IReadOnlyList<ConfigChangeLine> changes, bool gone = false, string? blocker = null)
    {
        var args = Arguments(r);
        var onSource = r.Kind is ConfigRequestKind.AddSource or ConfigRequestKind.ChangeSource;
        var shown = changes.Select(c => c.Setting switch
        {
            "description" => new ConfigChangeLine(c.Setting, Visible(c.To, prose: true), c.From is null ? null : Visible(c.From, prose: true)),
            "include" or "exclude" => new ConfigChangeLine(c.Setting, Identifier(c.To), c.From is null ? null : Identifier(c.From)),
            _ => new ConfigChangeLine(c.Setting, Visible(c.To), c.From is null ? null : Visible(c.From)),
        }).ToList();
        return new ConfigRequestView(
            r.Id, r.CreatedUtc, Visible(r.TokenName),
            r.Kind == ConfigRequestKind.CreateCorpus ? Identifier(r.CorpusName) : Visible(r.CorpusName),
            ConfigRequestKinds.Name(r.Kind), Visible(r.Reason),
            r.Status.ToString().ToLowerInvariant(), shown, gone,
            args.Folder is null ? null : Identifier(args.Folder), onSource ? args.SourceKind : null,
            r.DecidedUtc, r.Error is null ? null : Visible(r.Error), blocker is null ? null : Visible(blocker));
    }

    /// <summary>
    /// What this key has asked for and how each was decided, waiting ones first and newest first within each.
    /// For one corpus when <paramref name="corpus"/> is given, and empty when there are none.
    /// </summary>
    internal static async Task<string> RenderOwnAsync(
        CatalogDbContext db, Principal principal, Corpus? corpus, CancellationToken ct)
    {
        const int Shown = 20;
        var query = db.ConfigRequests.AsNoTracking().Where(r => r.TokenId == principal.TokenId);
        if (corpus is not null) query = query.Where(r => r.CorpusId == corpus.Id);

        var own = await query
            .OrderBy(r => r.Status == ProposalStatus.Pending ? 0 : 1)
            .ThenByDescending(r => r.CreatedUtc).ThenByDescending(r => r.Id)
            .Take(Shown + 1)
            .ToListAsync(ct);
        if (own.Count == 0) return string.Empty;

        var indent = corpus is null ? string.Empty : "  ";
        var sb = new StringBuilder($"{indent}configuration changes this key has asked for:\n");
        foreach (var r in own.Take(Shown))
        {
            var folder = Arguments(r).Folder;
            var where = folder is null ? "" : folder.Length == 0 ? " the workspace root" : $" {DexiconTools.OneLine(folder)}";
            var name = DexiconTools.OneLine(r.CorpusName);
            var what = r.Kind switch
            {
                ConfigRequestKind.CreateCorpus => $"create corpus {name}",
                ConfigRequestKind.ChangeCorpus => $"change corpus {name}",
                ConfigRequestKind.AddSource => $"add{where} to {name}",
                _ => $"change{where} in {name}",
            };

            sb.Append($"{indent}  {r.Id}  {what}  ");
            sb.Append(r.Status switch
            {
                ProposalStatus.Pending => $"waiting since {r.CreatedUtc:u}",
                ProposalStatus.Approved => $"approved {r.DecidedUtc:u}: it has been applied"
                                           + (r.Error is null ? "" : $" ({DexiconTools.OneLine(r.Error)})"),
                ProposalStatus.Rejected => $"rejected {r.DecidedUtc:u}: nothing changed",
                _ => $"could not be done ({DexiconTools.OneLine(r.Error ?? "no reason recorded")})",
            });
            sb.Append('\n');
        }

        if (own.Count > Shown) sb.Append($"{indent}  (older ones are not listed)\n");
        return sb.ToString();
    }

    // ---- looking before deciding --------------------------------------------------------------

    /// <summary>
    /// The files a pending request's new source would index, from the walk <see cref="SourcePreviewer"/> makes for the
    /// UI's own add. For a request that adds a folder of files: a source on an existing corpus, or a new corpus with one.
    /// </summary>
    [SuppressMessage("Dexicon.Cancellation", "TokenAfterCommit", Justification =
        "BlockerAsync runs the change with CheckOnly, which returns before any write. A preview writes nothing.")]
    public async Task<ConfigOutcome<SourcePreview>> PreviewAsync(string id, SourcePreviewer previewer, CancellationToken ct)
    {
        var r = await db.ConfigRequests.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (r is null) return new ConfigRefusal("No such request", "There is no configuration request with that id.", 404);

        var args = Arguments(r);
        var adds = r.Kind is ConfigRequestKind.AddSource or ConfigRequestKind.CreateCorpus;
        if (r.Status != ProposalStatus.Pending || !adds || args.Folder is null
            || string.Equals(args.SourceKind, "history", StringComparison.OrdinalIgnoreCase))
            return new ConfigRefusal("Nothing to preview",
                "Only a waiting request that adds a folder of files has a file preview.", 400);

        var (existing, _) = await TargetsAsync(r, ct);
        // A request that approval would refuse indexes nothing, so it is not listed as if it would.
        if (!IsGone(r, existing, null) && (await DeadKeyAsync(r, ct) ?? await BlockerAsync(r, ct)) is { } blocker)
            return new ConfigRefusal("It cannot be approved now", Visible(blocker), 409);

        // A corpus not created yet has no sources and no defaults, so the request's filters go on the source.
        var corpus = r.Kind == ConfigRequestKind.CreateCorpus
            ? new Corpus { Id = Ulid.NewUlid().ToString(), Name = r.CorpusName }
            : existing;
        if (corpus is null) return new ConfigRefusal("No such corpus", "The corpus has been removed.", 404);

        var source = new AddSourceRequest(
            args.Folder, args.Gitignore, args.MaxFileKb * 1024, args.Include, args.Exclude);
        return await previewer.PreviewAsync(corpus, new PreviewSourceRequest(source), ct);
    }

    // ---- deciding ---------------------------------------------------------------------------

    public async Task<ConfigOutcome<ConfigRequestView>> RejectAsync(string id, CancellationToken ct)
    {
        await Deciding.WaitAsync(ct);
        try
        {
            var r = await db.ConfigRequests.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (r is null) return NotFound(id);
            if (r.Status != ProposalStatus.Pending) return AlreadyDecided(r);

            r.Status = ProposalStatus.Rejected;
            r.DecidedUtc = Now;
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException) { return DecidedElsewhere(); }

            log.LogInformation("Request {Id} by key {Key} to {Kind} for corpus {Corpus} was rejected",
                r.Id, LogText.OneLine(r.TokenName), ConfigRequestKinds.Name(r.Kind), LogText.OneLine(r.CorpusName));
            return View(r, Describe(r.Kind, Arguments(r), null, null));
        }
        finally { Deciding.Release(); }
    }

    /// <summary>
    /// Applies the change and records the approval in the change's own save. Refused, and left waiting, when
    /// the change is (a name since taken, a folder that is away): that can be put right, and the person decides
    /// again. A corpus or source that is no longer there fails the request.
    /// </summary>
    public async Task<ConfigOutcome<ConfigRequestView>> ApproveAsync(string id, CancellationToken ct)
    {
        await Deciding.WaitAsync(ct);
        try { return await ApproveHeldAsync(id, ct); }
        finally { Deciding.Release(); }
    }

    private async Task<ConfigOutcome<ConfigRequestView>> ApproveHeldAsync(string id, CancellationToken ct)
    {
        var r = await db.ConfigRequests.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (r is null) return NotFound(id);
        if (r.Status != ProposalStatus.Pending) return AlreadyDecided(r);

        var (corpus, source) = await TargetsAsync(r, ct);
        if (IsGone(r, corpus, source))
            return await FailAsync(r, r.CorpusId is not null && corpus is null
                ? "The corpus is no longer there."
                : "The source is no longer there.", ct);
        if (await DeadKeyAsync(r, ct) is { } dead)
            return new ConfigRefusal("Cannot be applied", $"{dead} Reject the request.", 409);

        var args = Arguments(r);
        // What there is now, read before the change, for the answer.
        var lines = Describe(r.Kind, args, corpus, source);

        r.Status = ProposalStatus.Approved;
        r.DecidedUtc = Now;
        var entry = db.Entry(r);
        var run = new ConfigRun(Asker(r), scopes, db, config, logs, CheckOnly: false, refused => new Refusal(refused));

        try
        {
            await RunAsync(run, r.Kind, r.CorpusId ?? r.CorpusName, args, ct);

            // A change that found nothing to move saves nothing, and the decision has still to be written.
            if (entry.State != EntityState.Unchanged) await db.SaveChangesAsync(CancellationToken.None);

            // A creation had no corpus to name when it was filed. Held by id, so that the key's listing for the
            // corpus follows it through a rename.
            if (r.Kind == ConfigRequestKind.CreateCorpus && run.Target?.CorpusId is { } made)
            {
                await db.ConfigRequests.Where(x => x.Id == r.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.CorpusId, made), CancellationToken.None);
            }
        }
        catch (DbUpdateConcurrencyException) { return await ConflictAsync(id, ct); }
        catch (Exception ex) when (entry.State == EntityState.Unchanged)
        {
            // The change and the approval are saved; what failed came after them. The note is written by id:
            // a save here would also write whatever the failed step left on the context, such as a job
            // that nothing was told to run.
            log.LogError(ex, "Request {Id} was applied, but a step after it failed", r.Id);
            var note = "Applied, but a step after it failed. Dexicon's log has the cause.";
            var corpusId = run.Target?.CorpusId ?? r.CorpusId;
            db.ChangeTracker.Clear();
            await db.ConfigRequests.Where(x => x.Id == r.Id).ExecuteUpdateAsync(
                s => s.SetProperty(x => x.Error, note).SetProperty(x => x.CorpusId, corpusId), CancellationToken.None);
            r.Error = note;
        }
        catch (Refusal ex)
        {
            Undecide(r);
            // Kept on the request, the text is read back by the agent too, so it is the agent's wording, unlabelled.
            return ex.Refused.Status == 404
                ? await FailAsync(r, ex.Refused.AgentDetail ?? ex.Refused.Detail, ct)
                : ex.Refused with { Detail = ForApprover(ex.Refused) };
        }
        catch (McpException ex)
        {
            Undecide(r);
            return new ConfigRefusal("Cannot be applied", Told(ex.Message), 409);
        }
        catch
        {
            Undecide(r);
            throw;
        }

        log.LogInformation("Request {Id} by key {Key} to {Kind} for corpus {Corpus} was approved by the administrator",
            r.Id, LogText.OneLine(r.TokenName), ConfigRequestKinds.Name(r.Kind), LogText.OneLine(r.CorpusName));
        return View(r, lines);
    }

    /// <summary>
    /// The change's save conflicted: the request was decided by someone else, or a row the change was writing
    /// was removed. The stored status says which.
    /// </summary>
    private async Task<ConfigOutcome<ConfigRequestView>> ConflictAsync(string id, CancellationToken ct)
    {
        // The failed save left its pending changes on the context; none of them is wanted now.
        db.ChangeTracker.Clear();

        var stored = await db.ConfigRequests.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (stored is null) return NotFound(id);
        if (stored.Status != ProposalStatus.Pending) return DecidedElsewhere();

        return await FailAsync(stored, "What it would change was removed while this was being approved.", ct);
    }

    private static void Undecide(ConfigRequest r)
    {
        r.Status = ProposalStatus.Pending;
        r.DecidedUtc = null;
    }

    private async Task<ConfigOutcome<ConfigRequestView>> FailAsync(ConfigRequest r, string reason, CancellationToken ct)
    {
        r.Status = ProposalStatus.Failed;
        r.DecidedUtc = Now;
        r.Error = reason.Length <= 500 ? reason : reason[..500];
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return DecidedElsewhere(); }

        log.LogInformation("Request {Id} to {Kind} for corpus {Corpus} failed: {Reason}",
            r.Id, ConfigRequestKinds.Name(r.Kind), LogText.OneLine(r.CorpusName), LogText.OneLine(reason));
        return View(r, Describe(r.Kind, Arguments(r), null, null));
    }

    private static ConfigRefusal NotFound(string id) =>
        new("No such request", $"There is no request '{LogText.Echo(id, ScopeResolver.ShownMax)}'.", 404);

    private static ConfigRefusal AlreadyDecided(ConfigRequest r) =>
        new("Already decided", $"This request was already {r.Status.ToString().ToLowerInvariant()}.", 409);

    private static ConfigRefusal DecidedElsewhere() =>
        new("Already decided", "This request was decided by someone else a moment ago. Reload to see how.", 409);
}
