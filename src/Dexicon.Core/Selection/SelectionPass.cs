using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Dexicon.Core.Catalog;
using Dexicon.Core.Indexing;
using Microsoft.EntityFrameworkCore;

namespace Dexicon.Core.Selection;

/// <summary>
/// A selection's part of a refresh: lists the documents, runs the rules on those they have not judged as they are now,
/// records the verdicts, and hands the included ones over as files to index. The choosing itself is in
/// <see cref="SelectionRules"/> and <see cref="SelectionRecord"/>.
/// </summary>
[SuppressMessage("Dexicon.Cancellation", "TokenAfterCommit", Justification =
    "A pass's token is its job's stop signal. Each batch of verdicts is complete by itself, and the next pass judges a "
    + "document again if EvaluateAsync did not save its verdict. RecordAsync says what happens when it is not reached.")]
public sealed class SelectionPass(
    CatalogDbContext db,
    SelectionInventory inventory,
    SelectionRecord record,
    SelectionFiles files,
    SelectionTexts texts,
    WorkspaceFileReader reader)
{
    /// <param name="Files">The included documents that are on disk.</param>
    /// <param name="Unavailable">A folder that is not there, or null. Set, nothing may be removed from the index.</param>
    public sealed record Members(IReadOnlyList<WorkspaceWalker.Candidate> Files, string? Unavailable)
    {
        /// <summary>What the members were chosen from, for <see cref="ReadAsync"/>.</summary>
        internal Basis? ChosenFrom { get; init; }

        /// <summary>Verdicts made while the files were read, for <see cref="RecordAsync"/>.</summary>
        internal List<SelectionDecision> Rejudged { get; } = [];

        /// <summary>How many files <see cref="ReadAsync"/> read and did not return.</summary>
        internal int Withheld { get; set; }
    }

    internal sealed record Basis(
        SelectionSettings Settings, SelectionRules Rules, IReadOnlyDictionary<string, InputDocument> Documents,
        IReadOnlyDictionary<string, DocumentDecisions> Decisions);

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

        var (members, unavailable) = files.For(documents.Where(d =>
            decisions.TryGetValue(d.Path, out var held) && held.Standing?.Verdict == Verdict.Include));

        return new Members(members, unavailable)
        {
            ChosenFrom = new Basis(settings, rules!, documents.ToDictionary(d => d.Path, StringComparer.Ordinal), decisions),
        };
    }

    /// <summary>
    /// Reads members for indexing. The rules' verdict is for the content an input last read, and the file can have changed
    /// since. If so, and the rules need the text, they judge it again. A document that is in by their verdict is left out
    /// of the result when they no longer include it, and the indexer removes a member it is not given. One that a person
    /// included stays, and the new verdict is there if they withdraw theirs.
    /// </summary>
    public async IAsyncEnumerable<ReadFile> ReadAsync(Members members, IReadOnlyList<WorkspaceWalker.Candidate> wanted,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var (settings, rules, documents, decisions) = members.ChosenFrom
            ?? throw new ArgumentException("These members were not chosen by a pass.", nameof(members));

        await foreach (var read in reader.ReadAsync(wanted, ct))
        {
            var document = documents[read.Candidate.RelativePath];
            var held = decisions[document.Path];

            if (read.Read is { } text && held.Rule is { } judged && judged.Sha256 != text.Sha256
                && rules.Evaluate(new SelectableDocument(document.Path, document.Inputs, Text: null)) is null)
            {
                var verdict = rules.Evaluate(new SelectableDocument(document.Path, document.Inputs, text.Text.Text))!;
                members.Rejudged.Add(EntryFor(settings, document, text.Sha256, verdict));
                if (verdict.Verdict != Verdict.Include && held.Standing == judged)
                {
                    members.Withheld++;
                    continue;
                }
            }

            yield return read;
        }
    }

    /// <summary>
    /// Saves the verdicts that <see cref="ReadAsync"/> made. Called when the files are indexed and not between them,
    /// because the save would write the indexer's half-finished rows too. If it is not reached, a document that was left
    /// out is judged again by the next pass. One that a person included can keep the rules' earlier verdict until the input
    /// reads the changed file.
    /// </summary>
    public Task RecordAsync(Members members, CancellationToken ct) => record.AppendAsync(members.Rejudged, ct);

    private async Task EvaluateAsync(SelectionSettings settings, SelectionRules rules,
        IReadOnlyList<InputDocument> documents, IReadOnlyDictionary<string, DocumentDecisions> decisions,
        CancellationToken ct)
    {
        var due = documents
            .Where(d => decisions.GetValueOrDefault(d.Path)?.Rule?.EvaluatedFor != KeyOf(settings, d, d.Sha256))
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
        await foreach (var (document, sha256, text) in TextsAsync())
        {
            var verdict = rules.Evaluate(new SelectableDocument(document.Path, document.Inputs, text))!;

            // Where the input has not read the file as it is now, the document is due on every pass until it does. One
            // entry for the same content is enough.
            var entry = EntryFor(settings, document, sha256, verdict);
            if (decisions.GetValueOrDefault(document.Path)?.Rule?.EvaluatedFor == entry.EvaluatedFor) continue;

            entries.Add(entry);
            if (entries.Count < 200) continue;

            await record.AppendAsync(entries, ct);
            entries.Clear();
        }

        await record.AppendAsync(entries, ct);

        // The last verdict was for other content than the input read. That content is older, or it is newer because the
        // file changed and ReadAsync judged it as it is now. Only the file tells which, and judging the input's text in
        // the second case would bring the older verdict back on every pass.
        async IAsyncEnumerable<DocumentText> TextsAsync()
        {
            var unclear = due.Values.ToLookup(d => decisions.GetValueOrDefault(d.Path)?.Rule is { } last && last.Sha256 != d.Sha256);
            await foreach (var text in texts.ReadAsync([.. unclear[false]], length: null, ct)) yield return text;
            await foreach (var text in texts.ReadFilesAsync([.. unclear[true]], length: null, ct)) yield return text;
        }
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
            EvaluatedFor = KeyOf(settings, document, sha256),
            Rule = verdict.Rule + 1,
            DecidedUtc = DateTime.UtcNow,
        };

    /// <param name="sha256">Of the content that was judged, which is newer than the input's when the file has changed since.</param>
    private static string KeyOf(SelectionSettings settings, InputDocument document, string? sha256) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{sha256}|{settings.RulesVersion}|{string.Join(',', document.Inputs)}")));
}
