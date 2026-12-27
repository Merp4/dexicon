using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Dexicon.Core.Catalog;
using Dexicon.Core.Configuration;
using Dexicon.Core.Indexing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Dexicon.Core.Selection;

/// <summary>
/// A selection's part of a refresh: lists the documents, runs the rules on those they have not judged as they are now,
/// records the verdicts, and hands the included ones over as files to index. The choosing itself is in
/// <see cref="SelectionRules"/> and <see cref="SelectionRecord"/>.
/// </summary>
[SuppressMessage("Dexicon.Cancellation", "TokenAfterCommit", Justification =
    "A pass's token is its job's stop signal. Each batch of verdicts is complete by itself, and a document whose verdict "
    + "was not saved is judged again by the next pass.")]
public sealed class SelectionPass(
    CatalogDbContext db,
    SelectionInventory inventory,
    SelectionRecord record,
    WorkspaceFileReader reader,
    IOptions<DexiconOptions> options)
{
    private readonly string _workspaceRoot = options.Value.Indexing.WorkspaceRoot;

    /// <param name="Files">The included documents that are on disk.</param>
    /// <param name="Unavailable">A folder that is not there, or null. Set, nothing may be removed from the index.</param>
    public sealed record Members(IReadOnlyList<WorkspaceWalker.Candidate> Files, string? Unavailable);

    /// <exception cref="InvalidOperationException">
    /// The selection has no settings, or its rules cannot be read. Nothing is decided, so nothing is removed.
    /// </exception>
    public async Task<Members> RunAsync(string sourceId, CancellationToken ct)
    {
        var settings = await db.Selections.AsNoTracking().FirstOrDefaultAsync(s => s.SourceId == sourceId, ct)
            ?? throw new InvalidOperationException($"Selection {sourceId} has no settings.");

        if (!SelectionRules.TryCompile(SelectionRules.Read(settings.Rules), out var rules, out var problem))
            throw new InvalidOperationException($"The rules of this corpus cannot be used. {problem}");

        var documents = await inventory.ListAsync(sourceId, ct);
        var decisions = await record.ReadAsync(sourceId, ct);

        await EvaluateAsync(settings, rules!, documents, decisions, ct);

        // Read again, so the members come from what was recorded, including a verdict given while the rules ran.
        decisions = await record.ReadAsync(sourceId, ct);

        return FilesFor(documents.Where(d =>
            decisions.TryGetValue(d.Path, out var held) && held.Standing?.Verdict == Verdict.Include));
    }

    private async Task EvaluateAsync(SelectionSettings settings, SelectionRules rules,
        IReadOnlyList<InputDocument> documents, IReadOnlyDictionary<string, DocumentDecisions> decisions,
        CancellationToken ct)
    {
        var due = documents
            .Where(d => decisions.GetValueOrDefault(d.Path)?.Rule?.EvaluatedFor != KeyOf(settings, d))
            .ToDictionary(d => d.Path, StringComparer.Ordinal);

        var entries = new List<SelectionDecision>();

        // The path tests first, on every document: most lists decide most documents without opening one.
        foreach (var document in due.Values.ToList())
        {
            if (rules.Evaluate(new SelectableDocument(document.Path, document.Inputs, Text: null)) is not { } verdict)
                continue;

            entries.Add(EntryFor(settings, document, document.Sha256, verdict));
            due.Remove(document.Path);
        }

        await record.AppendAsync(entries, ct);
        entries.Clear();

        // What is left needs its text. A file that cannot be read keeps the verdict it has and is tried next time.
        await foreach (var read in reader.ReadAsync(FilesFor(due.Values).Files, ct))
        {
            if (read.Read is not { } text) continue;

            var document = due[read.Candidate.RelativePath];
            var verdict = rules.Evaluate(new SelectableDocument(document.Path, document.Inputs, text.Text.Text))!;

            entries.Add(EntryFor(settings, document, text.Sha256, verdict));
            if (entries.Count < 200) continue;

            await record.AppendAsync(entries, ct);
            entries.Clear();
        }

        await record.AppendAsync(entries, ct);
    }

    private static SelectionDecision EntryFor(
        SelectionSettings settings, InputDocument document, string? sha256, RuleVerdict verdict) => new()
        {
            SourceId = settings.SourceId,
            Path = document.Path,
            Sha256 = sha256,
            Verdict = verdict.Verdict,
            Method = DecisionMethods.Rule,
            RulesVersion = settings.RulesVersion,
            CriteriaVersion = settings.CriteriaVersion,
            EvaluatedFor = KeyOf(settings, document),
            Reason = verdict.Rule is { } rule ? $"Rule {rule + 1}" : "No rule matched",
            DecidedUtc = DateTime.UtcNow,
        };

    private static string KeyOf(SelectionSettings settings, InputDocument document) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{document.Sha256}|{settings.RulesVersion}|{string.Join(',', document.Inputs)}")));

    /// <summary>
    /// The files behind some documents. The path is checked against the workspace boundary again here, because a
    /// folder can have been replaced by a link since the input walked it.
    /// </summary>
    private Members FilesFor(IEnumerable<InputDocument> documents)
    {
        var files = new List<WorkspaceWalker.Candidate>();
        var folders = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? unavailable = null;

        // Null for a folder that is missing or that the boundary refuses.
        string? Folder(string relative)
        {
            if (folders.TryGetValue(relative, out var known)) return known;

            string? full;
            try
            {
                full = WorkspaceDiscovery.Resolve(_workspaceRoot, relative);
                if (!Directory.Exists(full)) full = null;
            }
            catch (UnauthorizedAccessException) { full = null; }

            return folders[relative] = full;
        }

        foreach (var document in documents)
        {
            // Any one of them: a file two sources reach is there if either folder is.
            if (!document.Roots.Any(r => Folder(r) is not null))
            {
                unavailable ??= document.Roots[0];
                continue;
            }

            var slash = document.Path.LastIndexOf('/');
            if (Folder(slash < 0 ? string.Empty : document.Path[..slash]) is not { } folder) continue;

            var info = new FileInfo(Path.Combine(folder, document.Path[(slash + 1)..]));
            if (!info.Exists || info.LinkTarget is not null) continue;

            files.Add(new WorkspaceWalker.Candidate(info.FullName, document.Path, info.Length, info.LastWriteTimeUtc.Ticks,
                Extraction.ExtractorRegistry.For(document.Path, info.FullName) is Extraction.IContentGatedExtractor gated
                    ? gated.GetType().Name
                    : null));
        }

        return new Members(files, unavailable);
    }
}
