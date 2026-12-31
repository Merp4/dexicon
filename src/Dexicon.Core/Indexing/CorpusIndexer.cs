using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dexicon.Core.Catalog;
using Dexicon.Core.Configuration;
using Dexicon.Core.Documents;
using Dexicon.Core.Embedding;
using Dexicon.Core.Extraction;
using Dexicon.Core.Search;
using Dexicon.Core.Vectors;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Dexicon.Core.Indexing;

public sealed record IndexProgress(
    string JobId,
    string CorpusId,
    string Phase,
    int FilesTotal,
    int FilesDone,
    int FilesSkipped,
    int FilesFailed,
    int ChunksWritten,
    string? CurrentFile,
    string? Error);

/// <summary>
/// Runs one indexing job: discover, triage, extract, chunk, embed, upsert, reconcile.
///
/// Two failure rules matter more than the happy path, and both exist because the
/// alternative was observed to be catastrophic upstream:
///
///  1. A file that cannot be embedded is SKIPPED, not fatal. Aborting the scan on the
///     first bad file left a repository stuck at zero chunks for ten hours, because the
///     same file failed at the same point on every retry and everything after it in
///     enumeration order never got a chance.
///  2. A file's hash is written ONLY on success. A failed file therefore looks changed
///     next scan and is retried, instead of being remembered as done.
/// </summary>
[SuppressMessage("Dexicon.Cancellation", "TokenAfterCommit", Justification =
    "A pass's token is its job's stop signal. Its writes are ordered for a pass that stops between "
    + "them, as a restart does (a file is marked Pending with no hash before its vectors are deleted), "
    + "and the job's outcome is saved without the token.")]
public sealed class CorpusIndexer(
    CatalogDbContext db,
    WorkspaceFileReader reader,
    IVectorStore vectors,
    IEmbeddingService embedder,
    IModelProfiles profiles,
    DocumentService documents,
    CorpusLeases leases,
    IOptions<DexiconOptions> options,
    ILogger<CorpusIndexer> log)
{
    private readonly IndexingOptions _indexing = options.Value.Indexing;
    private readonly EmbeddingOptions _embedding = options.Value.Embedding;

    // This pass's reasons and whether a source was out of reach. One indexer runs one job
    // (it is resolved per work item), and RunAsync clears both anyway.
    private readonly List<string> _reasons = [];
    private bool _unreachable;

    // Sources whose tracking this pass has read. A job lists a history once per chunk set,
    // and how current the ref is has one answer per pass.
    private readonly HashSet<string> _tracked = new(StringComparer.Ordinal);

    // Ignore-file warnings this pass has logged, by source and text. A workspace source is walked once
    // per chunk set, and the same skipped line is one finding.
    private readonly HashSet<string> _warned = new(StringComparer.Ordinal);

    // Chunk sets whose model canary this pass has checked (CheckModelOnceAsync).
    private readonly HashSet<string> _modelChecked = new(StringComparer.Ordinal);

    // What each of those models answered, by chunk set, to compare with at the end of a full pass.
    private readonly Dictionary<string, float[]> _modelAnswers = new(StringComparer.Ordinal);

    // Blobs whose re-extraction failed in this pass. A job indexes an upload source once per chunk
    // set, and a document that times out would otherwise cost the whole budget once per set. Per
    // indexer, which is one per job, and cleared when a run starts so that a reused indexer retries.
    private readonly HashSet<string> _reextractionFailed = new(StringComparer.Ordinal);

    /// <summary>How a history source's tracking is read. Replaced in tests, to make it fail.</summary>
    internal Func<GitRepository, string, DateTime, CancellationToken, Task<GitTracking>> ReadTracking { get; init; }
        = GitHistory.TrackingAsync;

    private const string EmbeddingFailedReason =
        "One or more files could not be embedded and were skipped. They will be retried on the next run.";

    /// <summary>
    /// Records or checks the set's model canary (<see cref="ModelCanary"/>), the first time a pass asks
    /// for a set. Called before anything is embedded into the set, so a set recorded here has only
    /// vectors from the model that answers now, and one that changed is reported before more are added.
    /// Advisory: a failure is logged and the pass goes on, since a check that cannot run is no reason
    /// to stop indexing.
    /// </summary>
    private async Task CheckModelOnceAsync(ChunkSet set, CancellationToken ct)
    {
        if (!_modelChecked.Add(set.Id)) return;

        try { await ModelCanary.CheckAsync(db, embedder, set, log, ct, answer => _modelAnswers[set.Id] = answer); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Chunk set {Set} of corpus {CorpusId}: the model check failed and was skipped",
                set.Name, set.CorpusId);
        }
    }

    /// <summary>
    /// Records the document template for a set that has none (<see cref="ModelFraming"/>). Advisory, as
    /// <see cref="CheckModelOnceAsync"/> is.
    /// </summary>
    private async Task EnsureFramingRecordedAsync(ChunkSet set, ModelTemplates templates, CancellationToken ct)
    {
        try { await ModelFraming.EnsureRecordedAsync(db, set, templates, log, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Chunk set {Set} of corpus {CorpusId}: the document framing could not be recorded",
                set.Name, set.CorpusId);
        }
    }

    /// <summary>
    /// Replaces the set's canary and its document template after a full pass, when the vector store holds points
    /// only for files that pass indexed. Advisory, like <see cref="CheckModelOnceAsync"/>; a failure leaves the earlier
    /// records, which the next check reports against if the model or its framing changed.
    /// </summary>
    private async Task RecordModelAsync(
        ChunkSet set, IReadOnlyList<Source> sources, ModelTemplates templates, DateTime passStarted, CancellationToken ct)
    {
        int kept;
        try { kept = await PointsFromEarlierPassesAsync(set, sources, passStarted, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Chunk set {Set} of corpus {CorpusId}: the vector store could not be read after the pass, "
                + "so the current model and framing were not recorded", set.Name, set.CorpusId);
            return;
        }

        if (kept == int.MaxValue)
        {
            log.LogInformation(
                "Chunk set {Set} of corpus {CorpusId}: the vector store could not say which files hold points, "
                + "so the current model and framing were not recorded", set.Name, set.CorpusId);
            return;
        }

        if (kept > 0)
        {
            log.LogInformation(
                "Chunk set {Set} of corpus {CorpusId}: {Files} file(s) hold points this pass did not write, "
                + "so the current model and framing were not recorded", set.Name, set.CorpusId, kept);
            return;
        }

        // Two records, each in its own step: a fault in one leaves the other to be written, since every vector of
        // the set was written by this pass whichever of them fails.
        await RecordFramingAfterPassAsync(set, templates, passStarted, ct);

        try { await ModelCanary.RecordAsync(db, embedder, set, log, ct, _modelAnswers.GetValueOrDefault(set.Id)); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Chunk set {Set} of corpus {CorpusId}: the model could not be recorded after the pass",
                set.Name, set.CorpusId);
        }
    }

    /// <summary>
    /// Replaces the set's document template with the one the pass resolved at the set's start, and only if the
    /// profile stayed that. The embedding service reads the profile again for each batch, so one saved while the pass
    /// ran applies to the files embedded after it, and the set then holds two framings. The earlier record stands,
    /// the health report compares it with the profile, and the rebuild that save queued corrects the set.
    /// </summary>
    private async Task RecordFramingAfterPassAsync(
        ChunkSet set, ModelTemplates templates, DateTime passStarted, CancellationToken ct)
    {
        try
        {
            if (await ModelFraming.UnchangedSinceAsync(db, profiles, set, templates, passStarted, ct))
                await ModelFraming.RecordAsync(db, set, templates, ct);
            else
                log.LogInformation(
                    "Chunk set {Set} of corpus {CorpusId}: the profile of {Model} was saved while the pass ran, "
                    + "so the document framing was not recorded", set.Name, set.CorpusId, set.EmbeddingModel);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Chunk set {Set} of corpus {CorpusId}: the document framing could not be recorded after the pass",
                set.Name, set.CorpusId);
        }
    }

    /// <summary>
    /// How many files hold points in the vector store that this pass did not write, or <see cref="int.MaxValue"/>
    /// when the store could not say. The store is asked which files of each source hold points, and the catalogue
    /// which files were indexed since <paramref name="since"/>, the start of the pass. A file with points that is not
    /// among them failed to embed or to read, timed out, became empty or excluded, vanished, or has no catalogue row,
    /// and in each case its points were made by an earlier pass, by whatever model that used.
    ///
    /// It reads the two records after the pass and does not reason about how a file came to be left, so a way of
    /// failing that nobody listed is still counted, and a refused delete or an unreadable store is not mistaken for
    /// an empty one. The catalogue is read after each source has saved, which it has by the time this runs.
    /// </summary>
    private async Task<int> PointsFromEarlierPassesAsync(
        ChunkSet set, IReadOnlyList<Source> sources, DateTime since, CancellationToken ct)
    {
        var written = (await db.FileChunkStates.AsNoTracking()
                .Where(s => s.ChunkSetId == set.Id && s.Status == FileStatus.Indexed && s.IndexedUtc >= since)
                .Select(s => new { s.File!.SourceId, s.File.RelativePath })
                .ToListAsync(ct))
            .Select(f => (f.SourceId, f.RelativePath))
            .ToHashSet();

        var kept = 0;
        foreach (var source in sources)
        {
            var held = await vectors.CountByFileAsync(set.CollectionName, set.Id, source.Id, ct);
            if (held is null) return int.MaxValue;

            kept += held.Keys.Count(path => !written.Contains((source.Id, path)));
        }

        return kept;
    }

    public async Task<IndexJob> RunAsync(string jobId, IProgress<IndexProgress>? progress, CancellationToken ct)
    {
        var job = await db.Jobs.FirstAsync(j => j.Id == jobId, ct);
        // One statement, so the corpus, its sources and its chunk sets come from one read. EF Core 11 throws
        // DbQueryConcurrencyException when the statements of a split query cannot be correlated; on SQLite they read one
        // snapshot (ConfigExportQueryTests), so this does not depend on that. The join repeats each source for every chunk
        // set of one corpus, a few dozen rows at most.
        var corpus = await db.Corpora.Include(c => c.Sources).Include(c => c.ChunkSets).AsSingleQuery()
            .FirstAsync(c => c.Id == job.CorpusId, ct);

        // A job either targets one set, which is how a replacement is backfilled while
        // the live set keeps serving, or every set in the corpus.
        var targets = job.ChunkSetId is { Length: > 0 } only
            ? corpus.ChunkSets.Where(s => s.Id == only).ToList()
            : corpus.ChunkSets.ToList();

        var embeddingFailed = false;
        _reasons.Clear();
        _unreachable = false;
        _tracked.Clear();
        _warned.Clear();
        _modelChecked.Clear();
        _modelAnswers.Clear();
        _reextractionFailed.Clear();

        // A source this pass could not reach: a mount that is away, a folder with no
        // repository in it. Not a failure of the job and not a success either.
        var unavailable = false;

        // The caller's own cancellation, kept apart from losing the lease: one is someone
        // deciding to stop and the other is the machinery taking the corpus away, and they
        // are not the same outcome to record.
        var callerCancelled = ct;
        CorpusLeases.Hold? hold = null;

        // A deferred job did not run and must not be marked finished: it is still Queued,
        // which is what the worker reads to know to put it back.
        var deferred = false;

        try
        {
            // Inside the try, because everything that can go wrong here has to end up on
            // the job. Taking it outside left a job that could not get the lease sitting
            // Queued with no finish time, and EnqueueAsync then coalesced every later
            // request onto that stranded row without putting it back on the channel, so
            // the corpus could never be indexed again.
            //
            // Held for the whole job, so a sweep is turned away at the door rather than
            // walking the rows this is writing. Renewed in the background, so a job that
            // runs for hours keeps it without anything predicting how long it will take.
            hold = await TryTakeLeaseAsync(corpus.Id, $"{IndexingActivity.HolderPrefix}{job.Id}", ct);
            if (hold is null)
            {
                // Someone else has the corpus, so this job is not runnable yet. It stays
                // Queued and the worker puts it back: parking here would hold the single
                // indexing reader, so one corpus being swept would stop every other from
                // indexing at all.
                deferred = true;
                log.LogInformation(
                    "Corpus {Corpus} is held by another pass; deferring job {JobId}",
                    corpus.Name, job.Id);
                return job;
            }

            // Losing the lease ends the job. Carrying on would mean writing beside
            // whoever now holds the corpus, which is the overlap the lease exists for.
            using var leaseLost = CancellationTokenSource.CreateLinkedTokenSource(ct, hold.Lost);
            ct = leaseLost.Token;

            job.State = JobState.Running;
            job.StartedUtc = DateTime.UtcNow;
            job.Phase = "discover";

            // The corpus and its sets are not marked Indexing. That is read from this row and
            // the lease (see IndexingActivity), so a job that dies cannot leave it set.
            await db.SaveChangesAsync(ct);
            Report(progress, job, null);

            // The sources are read AFTER the row says Running, and the ordering is the
            // point rather than tidiness.
            //
            // `EnqueueAsync` coalesces a refresh onto a job that is still Queued, and
            // answers the caller with it: the promise is that this job covers what they
            // asked for. The corpus was loaded with its sources before the lease was
            // taken, so a source added while this job sat between those two reads was
            // never walked, and the request that added it was reported as covered by a
            // pass that could not have seen it. That is the defect the long comment in
            // EnqueueAsync describes, arrived at from the other end.
            //
            // Nothing can coalesce onto this job now, because the row is no longer
            // Queued, so reading here cannot miss a caller that was promised this pass.
            //
            // By id, so every pass takes the sources in the same order.
            var sources = await db.Sources.Where(s => s.CorpusId == corpus.Id)
                .OrderBy(s => s.Id).ToListAsync(ct);

            if (targets.Count == 0)
                throw new InvalidOperationException(
                    job.ChunkSetId is { Length: > 0 }
                        ? $"Corpus '{corpus.Name}' has no chunk set '{job.ChunkSetId}'."
                        : $"Corpus '{corpus.Name}' has no chunk sets, so there is nothing to index into.");

            // Each set is a separate vector space and a separate pass. A workspace tree is
            // therefore walked once per set: the duplication is real but bounded, and most
            // corpora carry one set. Sharing one walk across sets would mean holding the
            // whole discovery in memory, which a large monorepo makes a worse trade.
            foreach (var set in targets)
            {
                // A full pass embeds every file, so the model is loaded for it in any case. Checking here
                // also reports a change when no file gets as far as being embedded. A refresh may have
                // nothing to write, and the check is an embed call, so it waits for the first one (see
                // EmbedAndUpsertAsync).
                if (job.Kind is JobKind.Full or JobKind.Rebuild) await CheckModelOnceAsync(set, ct);

                await vectors.EnsureCollectionAsync(set.CollectionName, set.EmbeddingDimensions, ct);

                await RemovePointsOfRemovedSourcesAsync(set, sources, ct);

                // Once per set, not once per file: the templates are the same for every
                // file in it, and they are part of the staleness key for all of them.
                var templates = (await profiles.ForAsync(set.Target(), ct)).WithTitles(set.TitleContext == true);

                // Before this set's first write: the record is the template the set starts with, and a
                // change to it afterwards is reported against that.
                await EnsureFramingRecordedAsync(set, templates, ct);

                // The same, for what the model measured about itself. The chunk budget is
                // reconciled against it here rather than per file, and a set whose model
                // was never probed gets the configured size unchanged.
                var measured = await MeasuredModels.ForAsync(db, set.Target(), ct);
                var chunking = set.Options(measured);

                if (chunking.ChunkSizeTokens != set.ChunkSize)
                    log.LogWarning(
                        "Chunk set {Set}: size {Configured:N0} tokens exceeds what {Model} reads "
                        + "in one go, chunking at {Effective:N0}",
                        set.Name, set.ChunkSize, set.EmbeddingModel, chunking.ChunkSizeTokens);

                // What each source could and could not read. A source above goes by it, so the deepest go first.
                // OrderByDescending keeps id order among equals.
                var reads = new List<SourceRead>();

                foreach (var source in sources.OrderByDescending(SourceScope.Depth))
                {
                    var full = job.Kind is JobKind.Full or JobKind.Rebuild;

                    // A source's files join the total once it has been listed, so until then the counts read as
                    // complete. The phase tells a reader that there is more to list.
                    job.Phase = "discover";
                    await db.SaveChangesAsync(ct);
                    Report(progress, job, null);

                    // Every kind named, and an unknown one throws rather than being
                    // skipped. It used to be an if with an else meaning Upload, which
                    // would have indexed a repository's history as a set of attachments
                    // and found none; a switch without the default below is no better,
                    // because C# does not check a switch STATEMENT for exhaustiveness
                    // and a fourth kind would silently match nothing and be left out of
                    // its own index with the job reporting success.
                    switch (source.Kind)
                    {
                        case SourceKind.Workspace:
                            await IndexWorkspaceSourceAsync(corpus, set, templates, chunking, source, job,
                                progress, full, reads, onEmbeddingFailure: () => embeddingFailed = true, ct);
                            break;

                        case SourceKind.GitHistory:
                            // Without titles, so the setting leaves a history source's fingerprints and
                            // vectors as they are (see TitleFor).
                            await IndexGitHistorySourceAsync(corpus, set, templates.WithTitles(false), chunking, source, job,
                                progress, full, onEmbeddingFailure: () => embeddingFailed = true, ct);
                            break;

                        case SourceKind.Upload:
                            await IndexUploadSourceAsync(corpus, set, templates, chunking, source, job,
                                progress, full, onEmbeddingFailure: () => embeddingFailed = true, ct);
                            break;

                        default:
                            throw new InvalidOperationException(
                                $"Source {source.Id} is of kind {source.Kind}, which this pass "
                                + "does not know how to index.");
                    }
                }

                // A source that could not be reached sets the corpus Unavailable and
                // returns, and that outcome has to survive the assignments below. It did
                // not: a missing mount or a folder with no repository in it finished as a
                // ready corpus and a succeeded job, with only `job.Error` saying anything
                // was wrong, so a caller polling the job for success was told yes.
                //
                // Read from what this pass found, not from the row: the row holds the last
                // pass's outcome now that nothing overwrites it at the start, and an
                // Unavailable left by a source that has since come back is not this pass's.
                unavailable |= _unreachable;

                // Unavailable ahead of Degraded: a source nobody can reach needs someone to
                // look at a mount, and files that failed to embed are retried next run.
                set.State = unavailable ? CorpusState.Unavailable
                    : embeddingFailed ? CorpusState.Degraded
                    : CorpusState.Ready;

                // The start of the pass, which is before the sources were read, so a source added after that is
                // newer than this and does not count as covered.
                if (!unavailable) set.SourcesCoveredUtc = job.StartedUtc;

                if (!embeddingFailed && !unavailable)
                {
                    set.LastIndexedUtc = DateTime.UtcNow;

                    // A full pass re-embeds every file, so the set now holds only what the current model
                    // makes of them. A refresh leaves files it did not touch as they were, and does not
                    // change what the set is known to hold.
                    if (job.Kind is JobKind.Full or JobKind.Rebuild)
                        await RecordModelAsync(set, sources, templates, job.StartedUtc ?? DateTime.UtcNow, ct);
                }
            }

            job.Phase = "reconcile";
            await db.SaveChangesAsync(ct);

            // Degraded rather than Succeeded for an unreachable source: the pass did run
            // and the sources it could reach are indexed, so it is not Failed, and it is
            // not success either.
            job.State = embeddingFailed || unavailable ? JobState.Degraded : JobState.Succeeded;

            corpus.State = unavailable ? CorpusState.Unavailable
                : embeddingFailed ? CorpusState.Degraded
                : CorpusState.Ready;

            if (!embeddingFailed && !unavailable) corpus.LastIndexedUtc = DateTime.UtcNow;

            if (embeddingFailed) AddReason(job, EmbeddingFailedReason);
        }
        catch (OperationCanceledException) when (callerCancelled.IsCancellationRequested)
        {
            // The corpus and its sets keep what the last pass found. They were set Ready here
            // to clear the Indexing state the start of a pass wrote, and nothing writes it now,
            // so doing it would turn a Degraded or Unavailable corpus into a Ready one.
            job.State = JobState.Cancelled;
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Indexing job {JobId} for corpus {Corpus} failed", jobId, corpus.Name);
            job.State = JobState.Failed;

            // Files that failed to embed before the failure were recorded as such, and the
            // reason is otherwise only added once the pass completes.
            if (embeddingFailed) AddReason(job, EmbeddingFailedReason);
            AddReason(job, ReasonFor(ex));

            // Only while this job still owns the corpus. A job that never got the lease,
            // or lost it, would otherwise mark a corpus someone else is working as
            // degraded, and the save below would make that the record.
            if (Holds(hold))
            {
                // A source found out of reach before the failure still needs someone to look
                // at it, so Unavailable outranks Degraded here as at the end of a pass.
                var state = _unreachable ? CorpusState.Unavailable : CorpusState.Degraded;
                corpus.State = state;
                foreach (var s in targets) s.State = state;
            }
        }
        finally
        {
            try
            {
                // A deferred job never ran, so it is not finished: it stays Queued with no
                // finish time, which is what the worker reads to know to put it back.
                if (!deferred)
                {
                    job.Phase = null;
                    job.FinishedUtc = DateTime.UtcNow;

                    // Nothing about the corpus or its sets is written by a job that does
                    // not own it. Detaching rather than reverting, because the tracked
                    // values came from this job's own work and the holder's are whatever
                    // is in the row.
                    //
                    // The job's own row is written either way. One that never took the lease
                    // left a row reading Queued, which a later request coalesces onto and
                    // nothing runs.
                    if (!Holds(hold))
                    {
                        if (hold is not null)
                            log.LogWarning(
                                "Job {JobId} lost its lease on corpus {Corpus}. Its outcome is "
                                + "recorded, and the corpus is left to whoever holds it now",
                                job.Id, corpus.Name);

                        DetachCorpus(job, corpus, targets);
                    }

                    await SaveOutcomeAsync(job, callerCancelled);
                    Report(progress, job, null);
                }
            }
            finally
            {
                // Inner, so a failing save cannot skip it. Leaking a hold leaves the
                // renewal task extending a lease for a job nobody is running, and the
                // corpus is then blocked until the process ends rather than for the
                // expiry.
                if (hold is not null) await hold.DisposeAsync();
            }
        }

        log.LogInformation(
            "Job {JobId} {State}: {Done} indexed, {Skipped} skipped, {Failed} failed, {Chunks} chunks",
            job.Id, job.State, job.FilesDone, job.FilesSkipped, job.FilesFailed, job.ChunksWritten);

        return job;
    }

    /// <summary>
    /// Index uploaded documents. The bytes are never re-read and the PDF is never
    /// re-opened: extraction was cached against the blob hash at upload time, so this
    /// only chunks and embeds. That is what makes the same document cheap to hold in
    /// several corpora with different chunk settings, and cheap to re-chunk when those
    /// settings change.
    /// </summary>
    private async Task IndexUploadSourceAsync(Corpus corpus, ChunkSet set, ModelTemplates templates,
        ChunkOptions chunking, Source source, IndexJob job,
        IProgress<IndexProgress>? progress, bool full, Action onEmbeddingFailure, CancellationToken ct)
    {
        var attachments = await db.Files
            .Where(f => f.SourceId == source.Id && f.BlobSha256 != null)
            .ToListAsync(ct);

        var states = await StatesFor(set, attachments, ct);

        // The same comparison the workspace path makes, on a path-keyed view of the same
        // rows: an upload whose vectors were lost reaches the skip check below with a
        // matching fingerprint and stays unsearchable otherwise. The rows are the same
        // objects, so clearing a hash here is what the check reads a few lines down.
        var byPath = new Dictionary<string, FileChunkState>(attachments.Count, StringComparer.Ordinal);
        foreach (var f in attachments) byPath[f.RelativePath] = states[f.Id];

        // Every row, not only the attachments with stored text: a row without one still
        // names its path, and its points are not orphans.
        var named = (await db.Files.Where(f => f.SourceId == source.Id)
                .Select(f => f.RelativePath).ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
        await ReconcileChunkCountsAsync(set, source.Id, byPath, named.Contains, ct);

        var attached = attachments.ToDictionary(f => f.Id, StringComparer.Ordinal);

        // What each document added to the job's counts. One that is detached after it was counted moves to
        // the skipped count, so the three still add up to the documents the pass read.
        var tallied = new Dictionary<string, Tally>(StringComparer.Ordinal);
        // The record of each failed one, since another source can have a failure at the same path.
        var recorded = new Dictionary<string, JobFailure>(StringComparer.Ordinal);
        void Count(IndexedFile counted, Tally outcome)
        {
            tallied[counted.Id] = outcome;
            switch (outcome)
            {
                case Tally.Done: job.FilesDone++; break;
                case Tally.Skipped: job.FilesSkipped++; break;
                default:
                    if (RecordFailure(job, set, counted.RelativePath, states[counted.Id].StatusDetail) is { } failure)
                        recorded[counted.Id] = failure;
                    break;
            }
        }

        void Dropped(IndexedFile gone)
        {
            if (!tallied.Remove(gone.Id, out var was)) return;
            if (was == Tally.Done) job.FilesDone--;
            else if (was == Tally.Failed)
            {
                job.FilesFailed--;
                if (recorded.Remove(gone.Id, out var failure)) db.JobFailures.Remove(failure);
            }
            else return;
            job.FilesSkipped++;
        }

        var onVanished = DropUploads(set, attached, Dropped, ct);

        job.FilesTotal += attachments.Count;
        job.Phase = "extract";
        await SaveWithoutVanishedFilesAsync(onVanished, ct);
        Report(progress, job, null);

        var sinceFlush = System.Diagnostics.Stopwatch.StartNew();

        foreach (var file in attachments)
        {
            ct.ThrowIfCancellationRequested();

            // Left out by an earlier save, so there is no document to index.
            if (db.Entry(file).State == EntityState.Detached)
            {
                Count(file, Tally.Skipped);
                continue;
            }

            try
            {
                // Re-extracts first if this text came from an older extractor, so a fix
                // reaches documents that were ingested before it.
                var cached = await documents.CurrentTextFor(
                    file.BlobSha256!, file.RelativePath, _reextractionFailed, ct);
                var state = states[file.Id];

                if (cached is null)
                {
                    state.Status = FileStatus.Failed;
                    state.StatusDetail = "the stored document has no extracted text; re-upload it";
                    state.ContentHash = null;
                    Count(file, Tally.Failed);
                    continue;
                }

                if (cached.EmptyReason is { Length: > 0 } || cached.Text.Trim().Length == 0)
                {
                    // Whatever this document produced before goes now, and nothing else
                    // would remove it. The delete on the success path is below the
                    // `continue`. The workspace method's closing reconcile, which drops
                    // the vectors of files a walk stopped seeing, has no counterpart
                    // here. And ReconcileChunkCountsAsync above looks only at rows
                    // recording Indexed, while the row written here says Empty.
                    //
                    // So a document that extracted to text under an older extractor and
                    // to nothing under this one would answer searches forever: this
                    // delete is the only thing between an Empty row and live chunks.
                    //
                    // A failure here is caught below and recorded as Failed, which is the
                    // honest outcome: the row must not claim Empty over live chunks.
                    await vectors.DeleteFileChunksAsync(set.CollectionName, set.Id, file.SourceId,
                        file.RelativePath, ct);

                    state.Status = FileStatus.Empty;
                    state.StatusDetail = cached.EmptyReason ?? "no extractable text content";
                    state.ChunkCount = 0;
                    file.ExtractedChars = 0;
                    // Hash IS recorded: an empty extraction is a settled outcome, not a
                    // failure to retry. Re-uploading the file is what changes it.
                    state.ContentHash = ChunkingFingerprint(set, TextKey(cached), templates, chunking, file.RelativePath);
                    state.IndexedUtc = DateTime.UtcNow;
                    Count(file, Tally.Skipped);
                    continue;
                }

                // The fingerprint mixes the blob hash WITH the corpus's chunk settings,
                // so changing chunk size or boundary mode makes every attachment look
                // changed and re-chunks it, without touching the bytes.
                var fingerprint = ChunkingFingerprint(set, TextKey(cached), templates, chunking, file.RelativePath);
                if (!full && state.ContentHash == fingerprint && state.Status == FileStatus.Indexed)
                {
                    Count(file, Tally.Skipped);
                    continue;
                }

                // Claimed before the delete and made durable, for the same reason as the
                // workspace path: until the success assignment below, this row still
                // describes vectors that are about to stop existing.
                state.ContentHash = null;
                state.Status = FileStatus.Pending;
                await SaveWithoutVanishedFilesAsync(onVanished, ct);

                // Detached since the pass read it, so the save above left it out. Nothing is embedded for it.
                if (db.Entry(file).State == EntityState.Detached)
                {
                    job.FilesSkipped++;
                    continue;
                }

                await vectors.DeleteFileChunksAsync(set.CollectionName, set.Id, file.SourceId, file.RelativePath, ct);

                // Zero until every batch is stored, so a file that fails after the delete does not count the chunks it
                // had. Batches stored before the failure stay until the next attempt deletes them, and are not counted.
                state.ChunkCount = 0;

                var units = Documents.DocumentService.UnitsFrom(cached);
                var extracted = new ExtractedText(cached.Text, units, cached.Title);
                var language = LanguageMap.Detect(file.RelativePath);

                // Documents are chunked as prose: a C# member-boundary regex finds
                // nothing useful in extracted PDF text, so the set's boundary mode is
                // overridden here while everything else about the set is honoured.
                var pieces = CodeChunker.Chunk(file.RelativePath, cached.Text,
                    chunking with { BoundaryMode = "blank-line" }, extracted);

                var chunks = pieces.Select(p => new Chunk
                {
                    CorpusId = corpus.Id,
                    ChunkSetId = set.Id,
                    SourceId = source.Id,
                    FilePath = file.RelativePath,
                    FileHash = fingerprint,
                    MediaType = file.MediaType,
                    Language = language,
                    StartLine = p.StartLine,
                    EndLine = p.EndLine,
                    Section = p.Section ?? UnitLabelFor(extracted, p.StartLine, cached.Text),
                    Page = UnitNumberFor(extracted, p.StartLine, cached.Text),
                    Symbols = p.Symbols,
                    ChunkIndex = p.Index,
                    Content = p.Content,
                    EmbedText = p.EmbedText,
                }).ToList();

                var stored = await EmbedAndUpsertAsync(set, chunks, file.RelativePath,
                    TitleFor(set, source, file.RelativePath), job, progress, sinceFlush, ct);

                state.Status = FileStatus.Indexed;
                state.StatusDetail = null;
                state.ContentHash = fingerprint;
                state.ChunkCount = stored;
                state.IndexedUtc = DateTime.UtcNow;
                file.Language = language;
                file.ExtractedChars = cached.ExtractedChars;
                Count(file, Tally.Done);
            }
            catch (EmbeddingUnavailableException ex)
            {
                log.LogWarning(ex, "Embedding failed for uploaded {File}; skipping it and continuing", file.RelativePath);
                var failed = states[file.Id];
                failed.Status = FileStatus.Failed;
                failed.StatusDetail = $"embedding failed: {ex.Message}";
                failed.ContentHash = null;
                Count(file, Tally.Failed);
                onEmbeddingFailure();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Failed to index uploaded {File}", file.RelativePath);
                var failed = states[file.Id];
                failed.Status = FileStatus.Failed;
                failed.StatusDetail = ex.Message;
                failed.ContentHash = null;
                Count(file, Tally.Failed);
            }

            if (sinceFlush.ElapsedMilliseconds >= 1000)
            {
                await SaveWithoutVanishedFilesAsync(onVanished, ct);
                Report(progress, job, file.RelativePath);
                sinceFlush.Restart();
            }
        }

        await SaveWithoutVanishedFilesAsync(onVanished, ct);
        log.LogInformation("Upload source: {Indexed} indexed, {Skipped} skipped, {Failed} failed",
            job.FilesDone, job.FilesSkipped, job.FilesFailed);
    }

    /// <summary>What a document added to the job's counts, so that dropping it moves it to the skipped count.</summary>
    private enum Tally { Done, Skipped, Failed }

    /// <summary>
    /// What a save of an upload pass does once it has left out an attachment whose row was deleted since the
    /// pass read it (<see cref="SaveWithoutVanishedFilesAsync"/>): it tells the job's counts, then deletes
    /// the vectors the pass wrote for the document. A failure to delete them is logged and left to a later
    /// pass of the same chunk set, which removes points for a path no row names
    /// (<see cref="ReconcileChunkCountsAsync"/>) when the vector store answers its per-file count.
    /// </summary>
    /// <param name="dropped">Told of the attachment that was left out.</param>
    private Func<string, Task> DropUploads(ChunkSet set, Dictionary<string, IndexedFile> attached,
        Action<IndexedFile> dropped, CancellationToken ct) =>
        async fileId =>
        {
            if (!attached.TryGetValue(fileId, out var file)) return;

            dropped(file);
            log.LogInformation(
                "Set {SetId}: document {FileId} was detached while the pass was indexing it; its changes are dropped",
                set.Id, file.Id);
            try
            {
                await vectors.DeleteFileChunksAsync(set.CollectionName, set.Id, file.SourceId,
                    file.RelativePath, ct);
            }
            catch (Exception removal) when (removal is not OperationCanceledException)
            {
                log.LogWarning(removal,
                    "Set {SetId}: could not remove the points written for document {FileId}, which was detached; "
                    + "a later pass removes them", set.Id, file.Id);
            }
        };

    /// <summary>
    /// Save, and when the save fails because the row of a file that was loaded from the catalogue is gone,
    /// stop tracking that file and save again.
    ///
    /// A document detached while a pass runs has no row for the pass's pending update, insert or delete. The
    /// entries stay in the tracker after a failed save, so each later save fails on them too, and so does
    /// the one that records how the job ended. SQLite stops at the first command that fails, so a failed
    /// save names one file (<c>SqliteSaveFailureTests</c>), and the loop drops the next file on the next
    /// round. A failure that names no such file is thrown.
    /// </summary>
    /// <param name="afterDropping">Runs once the file has left the tracker, with its id.</param>
    /// <param name="recordingOutcome">
    /// Also stops tracking what the pass held for rows that are gone when the save is the one that records
    /// how the job ended, which has to succeed whatever the pass left in the tracker: every entry of a
    /// conflict that does not name the job's own row, and the files and chunk states the pass added when
    /// their parent is missing. The next pass redoes what the dropped entries described.
    /// </param>
    private async Task SaveWithoutVanishedFilesAsync(
        Func<string, Task>? afterDropping, CancellationToken ct, bool recordingOutcome = false)
    {
        // Each round stops tracking at least one entry that failed, so the tracker bounds the rounds.
        var rounds = db.ChangeTracker.Entries().Count() + 1;
        for (var round = 0; round < rounds; round++)
        {
            try
            {
                await db.SaveChangesAsync(ct);
                return;
            }
            catch (DbUpdateException ex) when (ex.Entries.Count > 0)
            {
                if (await VanishedFileAsync(ex, ct) is { } fileId)
                {
                    ForgetFile(fileId);
                    if (afterDropping is not null) await afterDropping(fileId);
                    continue;
                }

                if (!recordingOutcome || !StopTrackingWhatTheOutcomeCannotSave(ex)) throw;

                log.LogWarning(ex,
                    "{Count} rows changed or went missing while the pass ran and are not saved; the next pass redoes them",
                    ex.Entries.Count);
            }
        }

        throw new InvalidOperationException(
            $"The save still failed after {rounds - 1} rounds of dropping the files whose rows are gone.");
    }

    /// <summary>
    /// For the save that records the outcome: stops tracking the entries that cannot be saved because the rows
    /// they describe are gone, and says whether there were any. A conflict that names the job's own row is
    /// not one of them, since the job is what is being recorded.
    ///
    /// For a foreign-key failure every file and chunk state the pass added is dropped, not only those under the
    /// parent that is gone. A pass saves one source's files and one chunk set's states at a time, so the rows
    /// that are still tracked belong to the source and the set the failure is about; a pass over a second set
    /// does not start once this one has failed. The next pass redoes what is dropped. A failure that is not
    /// about a missing parent drops nothing, so a refused save (a full disk) keeps its rows for the retry.
    /// </summary>
    private bool StopTrackingWhatTheOutcomeCannotSave(DbUpdateException ex)
    {
        if (ex is DbUpdateConcurrencyException)
        {
            if (ex.Entries.Any(e => e.Entity is IndexJob)) return false;

            foreach (var entry in ex.Entries) entry.State = EntityState.Detached;
            return true;
        }

        if (!ex.IsForeignKeyViolation()) return false;

        var added = db.ChangeTracker.Entries()
            .Where(e => e.State == EntityState.Added && e.Entity is FileChunkState or IndexedFile).ToList();
        foreach (var entry in added) entry.State = EntityState.Detached;
        return added.Count > 0;
    }

    /// <summary>
    /// The id of a file named by a failed save whose catalogue row is gone, or null when there is none. A file
    /// the pass added is not in the catalogue yet, so it has not vanished from it.
    /// </summary>
    private async Task<string?> VanishedFileAsync(DbUpdateException ex, CancellationToken ct)
    {
        var added = db.ChangeTracker.Entries<IndexedFile>()
            .Where(e => e.State == EntityState.Added).Select(e => e.Entity.Id).ToHashSet(StringComparer.Ordinal);

        var named = ex.Entries
            .Select(e => e.Entity switch { FileChunkState state => state.FileId, IndexedFile file => file.Id, _ => null })
            .OfType<string>().Where(id => !added.Contains(id)).Distinct().ToList();

        if (named.Count == 0) return null;

        var present = await db.Files.AsNoTracking().Where(f => named.Contains(f.Id)).Select(f => f.Id).ToListAsync(ct);
        return named.Find(id => !present.Contains(id));
    }

    /// <summary>
    /// Stops tracking a file and every chunk state of it, whatever state they are in. EF Core stops tracking
    /// the chunk states of a file with it only for states that are Added, Unchanged or Modified
    /// (<c>EntityFrameworkDetachTests</c>); one that is Deleted, as the reconcile of a folder leaves for a file it
    /// no longer sees, stays tracked and fails every save after it.
    /// </summary>
    private void ForgetFile(string fileId)
    {
        foreach (var entry in db.ChangeTracker.Entries().ToList())
        {
            var owner = entry.Entity switch { IndexedFile file => file.Id, FileChunkState state => state.FileId, _ => null };
            if (owner == fileId) entry.State = EntityState.Detached;
        }
    }

    /// <summary>
    /// The title a file's chunks are embedded under, or null in a set without titles. A commit has none: on
    /// commit history, titles taken from the subject line scored lower than none (docs/benchmarks.md).
    /// </summary>
    private static string? TitleFor(ChunkSet set, Source source, string relativePath) =>
        set.TitleContext == true && source.Kind != SourceKind.GitHistory ? DocumentTitle.For(relativePath) : null;

    /// <summary>
    /// Embed and upsert a file's chunks in batches, reporting progress between them.
    ///
    /// Batched rather than one call per file, because a 437-page PDF is ONE file
    /// producing thousands of chunks: per-file progress left the UI on "0 done" for
    /// minutes with no way to tell a slow job from a hung one. It also caps peak memory
    /// at one batch of vectors instead of all of them. Shared by both source kinds.
    /// </summary>
    /// <returns>Chunks actually written, which exceeds <paramref name="chunks"/> when a split occurred.</returns>
    private async Task<int> EmbedAndUpsertAsync(ChunkSet set, List<Chunk> chunks, string label, string? title,
        IndexJob job, IProgress<IndexProgress>? progress, System.Diagnostics.Stopwatch sinceFlush,
        CancellationToken ct)
    {
        // Hand the provider MaxConcurrency batches at a time so it can run them in
        // parallel, while still reporting progress at that granularity.
        var batchSize = Math.Max(1, _embedding.BatchSize) * Math.Max(1, _embedding.MaxConcurrency);

        // Chunks are numbered as they are written rather than as they were cut, so a split
        // puts its halves between their neighbours instead of after the whole file. See
        // EmbedBatchAsync.
        var written = 0;

        for (var offset = 0; offset < chunks.Count; offset += batchSize)
        {
            ct.ThrowIfCancellationRequested();
            var batch = chunks.GetRange(offset, Math.Min(batchSize, chunks.Count - offset));
            var through = offset + batch.Count;

            await CheckModelOnceAsync(set, ct);

            job.Phase = "embed";
            Report(progress, job, $"{label} - chunk {through}/{chunks.Count}");

            var count = await EmbedBatchAsync(
                set, batch, $"{label} chunks {offset + 1}-{through}", title, written, job, ct);

            job.ChunksWritten += count;
            written += count;
            Report(progress, job, $"{label} - chunk {through}/{chunks.Count}");

            // SSE alone is not enough: /api/jobs reads the catalogue, so without a
            // persist here a single-file corpus shows zero progress to anyone polling.
            // Throttled, because SaveChanges per batch is not free.
            if (sinceFlush.ElapsedMilliseconds >= 1000)
            {
                await db.SaveChangesAsync(ct);
                sinceFlush.Restart();
            }
        }

        return written;
    }

    /// <summary>
    /// Embed a batch and upsert it, dividing anything the provider will not accept.
    ///
    /// The refusal is the only exact statement about the model's limit available here, and
    /// it costs about 350 ms flat whatever the input size, against seconds for an accepted
    /// embed. That makes it cheap enough to size by rather than predict around. The
    /// dividing itself is <see cref="DivideAndWriteAsync"/>; this supplies the writing.
    /// </summary>
    private Task<int> EmbedBatchAsync(
        ChunkSet set, List<Chunk> batch, string source, string? title, int firstIndex, IndexJob job,
        CancellationToken ct) =>
        DivideAndWriteAsync(batch, firstIndex,
            write: async numbered =>
            {
                job.Phase = "embed";

                // TextToEmbed, not Content: a set with heading context embeds each chunk
                // under its heading trail while storing the chunk verbatim.
                var embeddings = await embedder.EmbedAsync(
                    set.Target(), EmbedPurpose.Document,
                    numbered.Select(c => c.TextToEmbed).ToList(), source: source, title: title, ct: ct);

                job.Phase = "upsert";
                await vectors.UpsertAsync(set.CollectionName, numbered, embeddings, ct);
            },
            onSplit: (original, second) => log.LogInformation(
                "{Source}: chunk {Index} exceeds the model's context and was split at line {Line}",
                source, original.ChunkIndex, second.StartLine));

    /// <summary>
    /// Write a batch, halving it and then splitting a single chunk for as long as the model
    /// refuses what it is given. The recursion ends at text the model accepts, so no vector
    /// is ever stored for less text than its chunk claims. See D-31.
    ///
    /// Separated from the embedding and upsert it drives because the index arithmetic is
    /// the subtle part and the plumbing is not: a fake <paramref name="write"/> that refuses
    /// anything over a length exercises halving, recursive splitting, write-order numbering
    /// and the returned count without a catalogue, a vector store or a model.
    /// </summary>
    /// <param name="firstIndex">
    /// The chunk index the first chunk of this batch is written under. Numbering happens
    /// here rather than at the chunker, because a split adds a chunk and its halves have to
    /// sit between their neighbours: <c>ChunkIndex</c> is the ORDERING and neighbour key as
    /// well as part of the point identity. ContextService selects neighbours by
    /// <c>Math.Abs(c.ChunkIndex - hit.ChunkIndex)</c> and three other sites order by it, so
    /// a tail numbered above every other chunk in the file would be sorted to the end of
    /// its own document and fall outside its own neighbourhood.
    /// </param>
    /// <param name="write">
    /// Stores the batch under the consecutive indices already assigned to it, or throws
    /// <see cref="EmbeddingInputTooLongException"/> if the model will not read one of them.
    /// </param>
    /// <returns>Chunks written, which exceeds the batch size when a split occurred.</returns>
    internal static async Task<int> DivideAndWriteAsync(
        List<Chunk> batch, int firstIndex,
        Func<List<Chunk>, Task> write,
        Action<Chunk, Chunk>? onSplit = null)
    {
        if (batch.Count == 0) return 0;

        try
        {
            List<Chunk> numbered = [.. batch.Select((c, i) => c with { ChunkIndex = firstIndex + i })];
            await write(numbered);
            return batch.Count;
        }
        catch (EmbeddingInputTooLongException) when (batch.Count > 1)
        {
            // Which input was too long is not reported, and asking costs a call per chunk.
            // Halving finds it in log2 refusals, each of them cheap.
            var half = batch.Count / 2;
            var left = await DivideAndWriteAsync(
                batch.GetRange(0, half), firstIndex, write, onSplit);
            var right = await DivideAndWriteAsync(
                batch.GetRange(half, batch.Count - half), firstIndex + left, write, onSplit);
            return left + right;
        }
        catch (EmbeddingInputTooLongException) when (Split(batch[0]) is { } halves)
        {
            onSplit?.Invoke(batch[0], halves.Second);

            // Left first, then right at the index after however many the left half needed:
            // a half can itself be refused and split again, so the count is the offset.
            var left = await DivideAndWriteAsync([halves.First], firstIndex, write, onSplit);
            var right = await DivideAndWriteAsync([halves.Second], firstIndex + left, write, onSplit);
            return left + right;
        }
    }

    /// <summary>
    /// Divide a chunk near its middle, or null when it is a single character and there is
    /// nothing to divide.
    ///
    /// A line boundary is preferred, because a chunk is read as text and cited by line
    /// range, and a split mid-line gives both halves a range that is partly wrong. It is
    /// not always available: a minified file is one line, and a PDF page can extract as
    /// one. Falling back to a word and then to the midpoint keeps the file indexable, and
    /// both halves then carry the line range they are genuinely inside, which is the line
    /// they share.
    ///
    /// The heading trail in <see cref="Chunk.EmbedText"/> is re-applied to each half: it is
    /// a prefix on the content, so dividing the content alone would leave the second half
    /// embedded under text that no longer precedes it.
    /// </summary>
    internal static (Chunk First, Chunk Second)? Split(Chunk chunk)
    {
        var content = chunk.Content;
        if (content.Length < 2) return null;

        var mid = content.Length / 2;
        var ceiling = Math.Min(mid, content.Length - 1);

        var cut = content.LastIndexOf('\n', ceiling);
        var onNewline = cut > 0;
        if (!onNewline) cut = content.LastIndexOf(' ', ceiling);
        // Neither, so this is one unbroken run: divide it rather than fail the file.
        if (cut <= 0) cut = mid - 1;

        // A chunk's content holds its lines newline-SEPARATED, never newline-terminated:
        // measured over the chunker, no piece begins or ends with one, and Passage.Stitch
        // reconstructs a file by appending the terminator itself. So on a line cut the
        // separator belongs to neither half. Keeping it on the head made that chunk the
        // only one in the file carrying its own terminator, and Stitch turned it into a
        // blank line numbered the same as the tail's first real line. Any other cut is
        // inside a line, where the two halves simply abut.
        var head = onNewline ? content[..cut] : content[..(cut + 1)];
        var tail = content[(cut + 1)..];
        if (head.Length == 0 || tail.Length == 0) return null;

        // EmbedText is the heading trail followed by the content, so whatever precedes the
        // content is the prefix both halves need.
        var prefix = chunk.EmbedText.Length > content.Length
            ? chunk.EmbedText[..^content.Length]
            : string.Empty;

        // The head's last line, counted from the separators inside it.
        var headEnd = Math.Min(chunk.StartLine + head.Count(c => c == '\n'), chunk.EndLine);

        // On a line cut the tail opens the NEXT line, and the head must not claim it too.
        // Giving both the same line made their ranges overlap, and Passage.Stitch drops
        // the lines a chunk shares with the one before it, so the tail's first line
        // disappeared from every assembled passage. Any other cut leaves both halves
        // inside one line, which is the line they share.
        var tailStart = onNewline ? Math.Min(headEnd + 1, chunk.EndLine) : headEnd;

        return (
            chunk with
            {
                Content = head,
                EmbedText = prefix.Length > 0 ? prefix + head : string.Empty,
                EndLine = headEnd,
                Symbols = SymbolsIn(chunk.Symbols, head),
            },
            chunk with
            {
                Content = tail,
                EmbedText = prefix.Length > 0 ? prefix + tail : string.Empty,
                StartLine = tailStart,
                Symbols = SymbolsIn(chunk.Symbols, tail),
            });
    }

    /// <summary>
    /// The symbols of the whole chunk that survive into one half of it.
    ///
    /// `symbols` is an exact Qdrant filter, so carrying the parent's list into both halves
    /// makes a search for a symbol declared at the top of a chunk also return its bottom.
    /// Matching on the text is coarser than re-parsing the half, and errs the safe way: a
    /// name the half does not contain cannot be in it.
    /// </summary>
    private static IReadOnlyList<string> SymbolsIn(IReadOnlyList<string> symbols, string half) =>
        symbols.Count == 0
            ? symbols
            : [.. symbols.Where(s => half.Contains(s, StringComparison.Ordinal))];

    /// <summary>
    /// What an upload's fingerprint is built on in place of the blob hash: the hash alone when the row's
    /// text is current and reads back whole, and otherwise the hash with the extractor version and length
    /// of the text that was in hand. A pass that has to chunk older or damaged text, because
    /// re-extracting it failed, stamps the state with that, so the state never equals the fingerprint of
    /// the text a later pass reads, whichever job rewrote the row in between. The plain form for current
    /// text is what every state written so far holds, so nothing is chunked again because of this.
    /// </summary>
    internal static string TextKey(BlobText text) =>
        text.ExtractorVersion < ExtractorVersions.Current || text.Text.Length != text.ExtractedChars
            ? $"{text.Sha256}|text-v{text.ExtractorVersion}|{text.Text.Length}"
            : text.Sha256;

    /// <summary>
    /// The set's own settings, with no model measurement to reconcile them against. The
    /// indexing paths all pass the reconciled options; this is for callers that have only
    /// a set. If the two ever disagree the effect is a file that looks changed and is
    /// chunked again, never a stale chunk kept as current.
    /// </summary>
    /// <param name="relativePath">The file's path, which decides its chunker version (<see cref="CodeChunker.VersionFor"/>).</param>
    internal static string ChunkingFingerprint(
        ChunkSet set, string blobSha, ModelTemplates templates, string relativePath) =>
        ChunkingFingerprint(set, blobSha, templates, set.Options(), relativePath);

    /// <summary>
    /// Identity of "this blob, chunked THIS way". Two corpora holding the same document
    /// with different settings produce different fingerprints, so neither can mistake
    /// the other's work for its own, and changing a setting invalidates exactly the
    /// attachments it should.
    ///
    /// The staleness key: everything that determines what ends up in Qdrant. If any part
    /// changes, the file is re-chunked; if none has, it is skipped at zero embedding
    /// cost. The extractor version is in here because an extraction fix changes the text
    /// itself. Without it, improved text would be re-extracted and then skipped as
    /// "unchanged", which is the worst of both outcomes.
    /// </summary>
    /// <param name="templates">
    /// The task framing in force for this set's model. Part of the key because it changes
    /// the vectors: text embedded as `search_document: …` is not the same point as the
    /// same text embedded raw. Without it, editing a model profile would leave every
    /// existing chunk in place while every new query used the new framing, leaving the
    /// two sides of a retrieval disagreeing with no error raised.
    /// </param>
    /// <param name="relativePath">
    /// The file's path, which decides the chunker version in the key (<see cref="CodeChunker.VersionFor"/>):
    /// Markdown files carry a version of their own, so a change to Markdown output re-chunks only Markdown.
    /// </param>
    internal static string ChunkingFingerprint(
        ChunkSet set, string blobSha, ModelTemplates templates, ChunkOptions chunking, string relativePath) =>
        HashContent($"{blobSha}|{chunking.ChunkSizeTokens}|{chunking.OverlapTokens}|" +
                    $"{chunking.CharsPerToken}|{set.BoundaryMode}|" +
                    $"{set.CustomBoundaryPattern}|{set.UnitAware}|{set.SentenceAware}|{set.HeadingContext}|" +
                    $"{set.EmbeddingProvider}|{set.EmbeddingModel}|t{templates.Fingerprint}|" +
                    $"x{ExtractorVersions.Current}|c{CodeChunker.VersionFor(relativePath)}");

    /// <summary>
    /// Get-or-create the per-set state for a batch of files, in one round trip. A file
    /// attached before a set existed has no row yet, and a set added to a corpus full of
    /// documents has none for any of them.
    /// </summary>
    private async Task<Dictionary<string, FileChunkState>> StatesFor(
        ChunkSet set, IReadOnlyList<IndexedFile> files, CancellationToken ct)
    {
        var ids = files.Select(f => f.Id).ToList();
        var existing = await db.FileChunkStates
            .Where(s => s.ChunkSetId == set.Id && ids.Contains(s.FileId))
            .ToDictionaryAsync(s => s.FileId, StringComparer.Ordinal, ct);

        foreach (var file in files)
        {
            if (existing.ContainsKey(file.Id)) continue;
            var state = new FileChunkState
            {
                FileId = file.Id,
                ChunkSetId = set.Id,
                Status = FileStatus.Pending,
            };
            db.FileChunkStates.Add(state);
            existing[file.Id] = state;
        }

        return existing;
    }

    private async Task IndexWorkspaceSourceAsync(Corpus corpus, ChunkSet set, ModelTemplates templates,
        ChunkOptions chunking,
        Source source, IndexJob job,
        IProgress<IndexProgress>? progress, bool full, List<SourceRead> reads, Action onEmbeddingFailure,
        CancellationToken ct)
    {
        string root;
        try { root = ResolveWorkspacePath(source.RootPath); }
        catch (UnauthorizedAccessException ex)
        {
            // Refused, and handled like the missing mount below: nothing deleted, the other
            // sources still indexed. A path is resolved on every pass, so a source can be
            // refused without anyone editing it, and one created through a link before
            // D-35 now is. Uncaught, this failed the whole job at the first such source.
            Unreachable(corpus, job, ex.Message);
            return;
        }

        if (!Directory.Exists(root))
        {
            // Not destructive: the existing index stays searchable. A missing mount is
            // an operational condition, not a reason to delete someone's corpus.
            Unreachable(corpus, job, $"Workspace path '{SourceLabel(source.RootPath)}' is not available under {_indexing.WorkspaceRoot}.");
            return;
        }

        // The same walk the sweep uses, so the inventory it records and the files this
        // indexes are one answer rather than two that have to agree.
        WorkspaceDiscovery.Result walk;
        try { walk = WorkspaceDiscovery.Walk(corpus, source, root, _indexing, ct); }
        catch (IgnorePatternException ex)
        {
            // An ignore file or list that cannot be used or is past a limit. The source is not indexed from,
            // because skipping it would index what it was written to keep out. Handled like an unreachable
            // source: nothing already indexed is removed, the other sources are still indexed, and the job's
            // error names the file and the line. What the walk had skipped before it failed is logged too.
            LogWalkWarnings(source, ex.Warnings, ex.WarningsOmitted);
            Unreachable(corpus, job, $"Source '{SourceLabel(source.RootPath)}' was not indexed because {ex.Message}");
            reads.Add(SourceRead.Of(source, [string.Empty]));
            return;
        }

        LogWalkWarnings(source, walk.Warnings, walk.WarningsOmitted);

        // A folder that could not be read is handled like an unreachable source, for what is under it.
        var refused = walk.Unread.Where(folder => !folder.Gone).ToList();
        var folders = refused.Where(folder => folder.IgnoreFile is null).ToList();
        var ruleFiles = refused.Where(folder => folder.IgnoreFile is not null).ToList();
        if (folders.Count > 0) Unreachable(corpus, job, UnreadReason(source, folders));
        if (ruleFiles.Count > 0) Unreachable(corpus, job, UnopenedRuleFilesReason(source, ruleFiles));
        var own = SourceRead.Of(source, walk.AllUnread.Select(folder => folder.RelativePath));

        // A deeper source that looked at the file decides, so the file is held once: here only while that source
        // cannot read it. Otherwise this walk's own answer stands.
        bool WasNotRead(string path)
        {
            var full = SourceScope.InWorkspace(source, path);
            return reads.Find(read => read.Covers(full)) is { } deeper ? deeper.CouldNotRead(full) : walk.WasNotRead(path);
        }

        if (walk.ShadowedCount > 0)
            log.LogInformation(
                "Source {Source}: {Owned} of {Found} files; {Shadowed} belong to a more specific source",
                source.RootPath, walk.Owned.Count, walk.Owned.Count + walk.ShadowedCount, walk.ShadowedCount);

        await IndexUnitsAsync(corpus, set, templates, chunking, source, job, progress, full,
            walk.Owned, walk.Skipped, reader.ReadAsync, alwaysProse: false,
            fingerprintOf: null, WasNotRead, onEmbeddingFailure, ct,
            onUnopened: path => own.Unopened.Add(SourceScope.InWorkspace(source, path)));
        reads.Add(own);
    }

    /// <summary>
    /// What a workspace source made of its folder in this pass, which a source above it goes by. Paths are from the
    /// workspace root.
    /// </summary>
    /// <param name="Root">The source's folder, empty for the workspace root.</param>
    /// <param name="Unread">Folders it could not read: its own where it could not be walked at all.</param>
    /// <param name="Unopened">Files it listed and could not open, added as they are met.</param>
    private sealed record SourceRead(string Root, IReadOnlyList<string> Unread, HashSet<string> Unopened)
    {
        public static SourceRead Of(Source source, IEnumerable<string> unread) =>
            new(SourceScope.InWorkspace(source, string.Empty),
                [.. unread.Select(folder => SourceScope.InWorkspace(source, folder))],
                new HashSet<string>(WorkspaceDiscovery.PathComparer));

        public bool Covers(string path) => SourceScope.IsUnder(path, Root);

        public bool CouldNotRead(string path) =>
            Unopened.Contains(path) || Unread.Any(folder => SourceScope.IsUnder(path, folder));
    }

    /// <summary>The most folders that a job's error names for one source.</summary>
    private const int MaxFoldersNamed = 5;

    private static string UnreadReason(Source source, List<WorkspaceWalker.UnreadFolder> unread)
    {
        var label = SourceLabel(source.RootPath);
        if (unread[0].RelativePath.Length == 0)
            return $"Source '{label}' could not read its folder{Why(unread[0])}, so what was indexed before is kept. " +
                   "Check that the server can open and list it.";

        var named = Named(unread, folder => folder.RelativePath);
        var them = unread.Count == 1 ? "it" : "them";
        var example = ExcludePatternFor(unread[0].RelativePath) is { } pattern ? $" with a pattern such as '{pattern}'" : "";
        return $"Source '{label}' could not read {named}, so what was indexed from there is kept. " +
               $"Check that the server can open and list {them}, or exclude {them}{example}.";
    }

    /// <summary>The same for <c>.gitignore</c> and <c>.git/info/exclude</c> files that could not be opened.</summary>
    private static string UnopenedRuleFilesReason(Source source, List<WorkspaceWalker.UnreadFolder> unread)
    {
        var label = SourceLabel(source.RootPath);
        var named = Named(unread, folder => folder.IgnoreFile!);

        // At the source's root nothing else is walked, and there is no folder to exclude.
        if (unread[0].RelativePath.Length == 0)
            return $"Source '{label}' could not read {named}, so what was indexed before is kept. " +
                   "Check that the server can open the file, or turn off use_gitignore for the source.";

        var one = unread.Count == 1;
        var example = ExcludePatternFor(unread[0].RelativePath) is { } pattern ? $" with a pattern such as '{pattern}'" : "";
        return $"Source '{label}' could not read {named}, so what was indexed from {(one ? "its folder" : "their folders")} " +
               $"is kept. Check that the server can open {(one ? "the file" : "the files")}, " +
               $"or exclude {(one ? "its folder" : "their folders")}{example}.";
    }

    private static string Why(WorkspaceWalker.UnreadFolder folder) => folder.Reason is null ? "" : $" ({folder.Reason})";

    /// <summary>The first few paths of a message's list, quoted, each with why it could not be read.</summary>
    private static string Named(List<WorkspaceWalker.UnreadFolder> unread, Func<WorkspaceWalker.UnreadFolder, string> path)
    {
        var named = string.Join(", ", unread.Take(MaxFoldersNamed).Select(folder =>
            $"'{IgnorePatternException.Clean(path(folder))}'{Why(folder)}"));
        return unread.Count > MaxFoldersNamed ? $"{named} and {unread.Count - MaxFoldersNamed:N0} more" : named;
    }

    /// <summary>
    /// An exclude pattern for one folder, or null where it would be too long to store, or its name has characters that
    /// a pattern, or a comma-separated list of them, would read as something else. The leading slash keeps it from matching a folder of the same name
    /// further down, and the trailing slash stops the walk entering the folder, which `private/**` does not.
    /// </summary>
    private static string? ExcludePatternFor(string folder) =>
        folder.Length > SourceFilters.MaxGlobLength - 2
        || folder.IndexOfAny(['*', '?', '[', '\\', ',']) >= 0 || IgnorePatternException.Clean(folder) != folder
            ? null
            : $"/{folder}/";

    /// <summary>
    /// What the walk skipped of the .gitignore and .git/info/exclude files. The walk has no logger, so it is written
    /// out here, once per pass: each chunk set walks the source again.
    /// </summary>
    private void LogWalkWarnings(Source source, IReadOnlyList<string> warnings, int omitted)
    {
        foreach (var warning in warnings)
            if (_warned.Add($"{source.Id}\n{warning}"))
                log.LogWarning("Source {Source}: {Warning}", source.RootPath, warning);

        if (omitted > 0 && _warned.Add($"{source.Id}\n+{omitted}"))
            log.LogWarning("Source {Source}: {Omitted} more ignore-file warnings were counted and are not listed",
                source.RootPath, omitted);
    }

    /// <summary>
    /// How current the ref this source follows is, for the source's row: the stall a
    /// local branch nobody pulls produces, 52 commits behind its upstream with every count
    /// on screen correct, shows there as a number.
    ///
    /// After an inventory that answered, so a source git cannot list keeps its last
    /// record, as for the newest commit. Once per pass. A read that fails keeps the last
    /// record and changes nothing else: this is a display, and git answering the inventory
    /// but not this is no reason to call the source unavailable or the job degraded.
    /// </summary>
    private async Task RecordTrackingAsync(GitRepository repo, Source source, string @ref, CancellationToken ct)
    {
        if (!_tracked.Add(source.Id)) return;

        try
        {
            source.GitTracking = (await ReadTracking(repo, @ref, DateTime.UtcNow, ct)).ToJson();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Source {Source}: how current {Ref} is could not be read; the last record is kept",
                source.RootPath, @ref);
        }
    }

    /// <summary>
    /// One pass over a repository's history, one document per commit, and with
    /// <see cref="GitHistoryOptions.IncludeStashes"/> one per stash and one per untracked file version.
    ///
    /// The enumeration is the inventory and is deliberately cheap: shas and dates, no
    /// messages and no patches. Which of them still need reading is then settled against the
    /// catalogue before git is asked for anything else, because a commit's text is
    /// decided by its sha and this source's settings and a commit cannot change. A
    /// refresh of a repository whose tip has not moved therefore costs one `git log`.
    /// </summary>
    private async Task IndexGitHistorySourceAsync(Corpus corpus, ChunkSet set, ModelTemplates templates,
        ChunkOptions chunking,
        Source source, IndexJob job,
        IProgress<IndexProgress>? progress, bool full, Action onEmbeddingFailure, CancellationToken ct)
    {
        // Resolved into the type git is run against, so the boundary is applied again by
        // the code that starts the process rather than trusted to have happened here.
        // Null is the mount being away, which is the same condition the old
        // Directory.Exists check reported and takes the same branch.
        GitRepository? repo;
        try { repo = GitHistory.RepositoryIn(_indexing.WorkspaceRoot, source.RootPath); }
        catch (UnauthorizedAccessException ex)
        {
            // As for a workspace source (IndexWorkspaceSourceAsync).
            Unreachable(corpus, job, ex.Message);
            return;
        }

        if (repo is null)
        {
            Unreachable(corpus, job, $"Workspace path '{SourceLabel(source.RootPath)}' is not available under {_indexing.WorkspaceRoot}.");
            return;
        }

        var options = GitHistoryOptions.FromJson(source.GitOptions);

        // The source's include globs become pathspecs, so they mean whose history rather
        // than which files to read, and they narrow the diff at the same time. Excludes
        // are not passed: git's exclude pathspec syntax is its own, and quietly mapping
        // one glob language onto another is how a filter comes to mean something else.
        var filters = SourceFilters.Resolve(corpus, source, _indexing);

        IReadOnlyList<GitCommit> commits;
        var stashes = GitStashInventory.None;

        // The probe and the enumeration share one catch, because they fail the same way.
        // RunAsync raises GitHistoryException for a missing git binary and for a timeout,
        // and the probe runs git: outside this, an image built without git failed the
        // whole JOB, while the identical failure from EnumerateAsync a few lines later
        // reported the source unavailable and left the other sources to index. One
        // exception, two outcomes, decided by which call happened to run first.
        //
        // Unavailable is the right one of the two. Git being absent or timing out is the
        // machinery breaking, not a statement about this corpus, and what a job failure
        // would assert is that the corpus could not be indexed at all.
        try
        {
            if (!await GitHistory.IsRepositoryAsync(repo, ct))
            {
                // Unavailable rather than failed, and nothing is removed: a repository
                // whose mount is present but whose .git is not is the same class of
                // problem as a mount that is away, and the history indexed last time is
                // still searchable.
                Unreachable(corpus, job, $"Source '{SourceLabel(source.RootPath)}' is not a git repository, so it has no history to index.");
                return;
            }

            commits = await GitHistory.EnumerateAsync(repo, options, filters.IncludeGlobs, ct);

            // Beside the commits, and in the same catch: a stash is read by the same git. Empty
            // unless the source asks for stashes.
            stashes = await GitHistory.StashesAsync(repo, options, filters.IncludeGlobs, filters.MaxFileBytes, filters.ExcludeGlobs, ct);
        }
        catch (GitHistoryException ex)
        {
            Unreachable(corpus, job, ex.Message);
            return;
        }

        log.LogInformation("Source {Source}: {Commits} commits listed on {Ref}",
            source.RootPath, commits.Count, options.Ref);

        if (options.IncludeStashes)
            log.LogInformation("Source {Source}: {Stashes} stashes holding {Files} untracked file versions to index, {Skipped} left out",
                source.RootPath, stashes.Stashes.Count, stashes.Files.Count, stashes.Skipped.Count);

        // Newest first, so the head of the inventory is the tip of what the settings
        // select: where the ref points, which is what a source that stopped moving needs
        // to show. Written when the inventory answered and not tied to the read below,
        // because whether each commit was read and indexed is what the counts and the
        // source's state already report; tying the two made a read failure look like a
        // ref that had stopped. An inventory that failed returned above and leaves the
        // last observation, and an empty inventory is an observation.
        source.NewestCommitSha = commits.Count > 0 ? commits[0].Sha : null;
        source.NewestCommitUtc = commits.Count > 0 ? commits[0].AuthorDate.UtcDateTime : null;

        await RecordTrackingAsync(repo, source, options.Ref, ct);

        // The inventory is the whole reachable history when the source keeps what it
        // indexed, so the limit is applied here, beside the commits already held.
        var selected = GitHistory.Select(commits, options,
            await GitHistory.HeldAsync(db, source.Id, options, ct));

        // One commit per path, decided in the one place the sweep decides it too.
        //
        // Not widened to the full sha, because the arithmetic does not justify a 40
        // character path in every file list: twelve hex characters is 48 bits, so an
        // accidental collision inside one day needs on the order of 16.7 million commits
        // dated that day. Deliberate collisions are not a threat worth pricing either —
        // the only party who can add commits to the repository is the party whose commit
        // would go missing. What is worth the lines is that the loss is decided and
        // counted rather than falling out of an ordering, because at these odds nobody
        // would ever go looking.
        var distinct = GitHistory.OnePerPath(selected);

        if (distinct.Count != selected.Count)
            log.LogWarning(
                "{Dropped} of {Total} commits in {Source} share a date and a twelve-character "
                + "sha prefix with a newer one, and are not indexed",
                selected.Count - distinct.Count, selected.Count, source.RootPath);

        // Commits, then stashes and the files they held. Their paths cannot meet: each kind has
        // its own folder, and the inventory keeps one unit per path within it.
        var byPath = ((IEnumerable<GitUnit>)distinct).Concat(stashes.Units)
            .ToDictionary(u => u.RelativePath, StringComparer.Ordinal);

        // Size is the size of the document, which is not known until it is read. Zero
        // here rather than a guess: a number nobody measured is worse than none.
        var units = byPath.Values
            .Select(c => new WorkspaceWalker.Candidate(repo.FullPath, c.RelativePath, 0))
            .ToList();

        // The pathspecs go in: they are passed to git, so they decide which files the
        // stat lists and which hunks the patch holds, and the same commit under a
        // narrower filter is a different document. Left out, a corpus whose include
        // globs changed kept every old commit skipped, with a stat cut to paths nobody
        // had selected any more.
        var fingerprint = options.ContentFingerprint(filters.IncludeGlobs);

        // The same handling for a git failure DURING the pass as for one before it. The
        // catch above covered the inventory only, so a repository that went away between
        // enumerating and reading — an unmounted share, a timed-out call — reached the
        // job's generic catch and was recorded as a failed job rather than an
        // unavailable source. Same condition, and it should not depend on when it
        // happened.
        try
        {
            await IndexUnitsAsync(corpus, set, templates, chunking, source, job, progress, full,
                units, stashes.Skipped,
                (toRead, token) => ReadUnitsAsync(repo, options, byPath, toRead, filters.IncludeGlobs, token),
                alwaysProse: true,
                fingerprintOf: candidate => HashContent(
                    byPath[candidate.RelativePath].ContentKey(options, fingerprint)),
                wasNotRead: null, onEmbeddingFailure, ct);
        }
        catch (GitHistoryException ex)
        {
            Unreachable(corpus, job, ex.Message);
        }
    }

    /// <summary>
    /// The units the pass still wants, as reads the shared loop understands: commits, then the
    /// stashes, then the untracked files they held.
    ///
    /// The unit's content key is what the text is hashed from, for the same reason it is what the
    /// staleness check used: it settles the content, and hashing the document instead
    /// would mean the check could not run before the read.
    /// </summary>
    private static async IAsyncEnumerable<ReadFile> ReadUnitsAsync(
        GitRepository repo, GitHistoryOptions options, Dictionary<string, GitUnit> byPath,
        IReadOnlyList<WorkspaceWalker.Candidate> toRead, IReadOnlyList<string>? pathspecs,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        if (toRead.Count == 0) yield break;

        var fingerprint = options.ContentFingerprint(pathspecs);

        // Sections are the message, stat and diff of a commit or a stash, which the chunker starts a chunk
        // at. An untracked file's document has none.
        ReadFile Read(WorkspaceWalker.Candidate candidate, GitUnit unit, string text,
            IReadOnlyList<ExtractedSection>? sections = null) => new(
            // UTF-8 bytes, because SizeBytes is a byte count everywhere else: it
            // sorts the file list and is rendered as a size, and a commit carrying
            // non-ASCII text would otherwise report smaller than it is.
            candidate with { SizeBytes = Encoding.UTF8.GetByteCount(text) },
            new ReadText(HashContent(unit.ContentKey(options, fingerprint)),
                new ExtractedText(text, [], Sections: sections), null),
            null);

        var commits = new Dictionary<string, WorkspaceWalker.Candidate>(toRead.Count, StringComparer.Ordinal);
        var stashes = new Dictionary<string, WorkspaceWalker.Candidate>(StringComparer.Ordinal);
        var files = new Dictionary<string, WorkspaceWalker.Candidate>(StringComparer.Ordinal);

        foreach (var candidate in toRead)
            switch (byPath[candidate.RelativePath])
            {
                case GitCommit c: commits[c.Sha] = candidate; break;
                case GitStash s: stashes[s.Sha] = candidate; break;
                case GitStashFile f: files[f.RelativePath] = candidate; break;
                default: throw new InvalidOperationException($"A history source has no reader for {byPath[candidate.RelativePath].GetType().Name}.");
            }

        if (commits.Count > 0)
            await foreach (var document in
                           GitHistory.ReadAsync(repo, options, [.. commits.Keys], pathspecs, ct))
            {
                if (!commits.TryGetValue(document.Sha, out var candidate)) continue;
                yield return Read(candidate, byPath[candidate.RelativePath], document.Text, document.Sections);
            }

        if (stashes.Count > 0)
            await foreach (var document in GitHistory.ReadStashesAsync(
                               repo, options, [.. stashes.Keys.Select(k => (GitStash)byPath[stashes[k].RelativePath])],
                               pathspecs, ct))
            {
                if (!stashes.TryGetValue(document.Sha, out var candidate)) continue;
                yield return Read(candidate, byPath[candidate.RelativePath], document.Text, document.Sections);
            }

        if (files.Count > 0)
            await foreach (var (file, text) in GitHistory.ReadStashFilesAsync(
                               repo, options, [.. files.Keys.Select(k => (GitStashFile)byPath[k])], ct))
                yield return Read(files[file.RelativePath], file, text);
    }

    /// <summary>
    /// One pass over the units of one source, into one chunk set.
    ///
    /// A unit is a file for a workspace source, an attachment for an upload and a commit
    /// for a git history. Everything from here down is about text with a path, a hash and
    /// a size, and none of it knows which of the three it came from. That is deliberate:
    /// the staleness short-circuit, the four empty branches that have to drop their
    /// vectors, the claim written before the delete, the counters and the reconcile are
    /// each a defect that has already been fixed once, and a second copy of this loop is
    /// where those fixes would stop applying to half the sources.
    /// </summary>
    /// <param name="units">What to index, already filtered to what this source owns.</param>
    /// <param name="skipped">Units the discovery excluded. They get rows and are counted.</param>
    /// <param name="read">Turns the units into text, in whatever way this kind of source does.</param>
    /// <param name="alwaysProse">
    /// Chunk on blank lines whatever the path looks like. A commit is prose with a diff
    /// in it, and a path ending `.cs` under a source whose units are commits would
    /// otherwise be cut by a C# member regex.
    /// </param>
    /// <param name="fingerprintOf">
    /// The hash of a unit's content, where it is knowable without reading the unit, or
    /// null where it is not. A file's is a hash of its extracted text and so needs the
    /// extraction; a commit's is its sha, because a commit cannot change.
    /// </param>
    private async Task IndexUnitsAsync(Corpus corpus, ChunkSet set, ModelTemplates templates,
        ChunkOptions chunking,
        Source source, IndexJob job,
        IProgress<IndexProgress>? progress, bool full,
        IReadOnlyList<WorkspaceWalker.Candidate> units,
        IReadOnlyList<WorkspaceWalker.Skipped> skipped,
        Func<IReadOnlyList<WorkspaceWalker.Candidate>, CancellationToken, IAsyncEnumerable<ReadFile>> read,
        bool alwaysProse,
        Func<WorkspaceWalker.Candidate, string>? fingerprintOf,
        Func<string, bool>? wasNotRead,
        Action onEmbeddingFailure, CancellationToken ct, Action<string>? onUnopened = null)
    {
        var files = units;

        // Every file this pass will record, which is what the counters below add up to:
        // the ones it owns AND the ones the walk excluded, because both get a row and
        // both increment FilesSkipped. Counting only the owned ones reported 27,031
        // skipped against a total of 27,011, and any progress reading
        // (done + skipped + failed) / total past 1.0.
        //
        // It is also the number the Files list shows for the corpus, so the two agree.
        //
        // += , not =. A job covers every chunk set, and each set walks the tree again, so
        // an assignment here reported the files of one pass against the work done by all
        // of them: a corpus with two sets showed "24 / 12" and a progress bar past 100%.
        //
        // Shadowing applies to the first term only. WorkspaceDiscovery filters `Owned` by
        // it and returns `Skipped` as the walk produced it, so a file an exclusion caught
        // under a nested source is reported by every source above it and counted by each.
        // That inflates the total on a corpus with nested sources, but it does not break
        // what this line is for: each of those counts is matched by a FilesSkipped in the
        // same pass, so the two still add up.
        job.FilesTotal += files.Count + skipped.Count;
        job.Phase = "extract";

        // The job's counters accumulate across every source and every set, so this pass's
        // own numbers are the difference either side of it. Logging the running totals
        // reported the whole job against each source in turn: `books/manuals` owns one file
        // and its line said "96 indexed".
        var startedWith = (job.FilesDone, job.FilesSkipped, job.FilesFailed);
        await db.SaveChangesAsync(ct);
        Report(progress, job, null);

        var known = await db.Files.Where(f => f.SourceId == source.Id)
            .ToDictionaryAsync(f => f.RelativePath, f => f, StringComparer.Ordinal, ct);

        var states = (await StatesFor(set, known.Values.ToList(), ct))
            .ToDictionary(kv => known.Values.First(f => f.Id == kv.Key).RelativePath, kv => kv.Value,
                StringComparer.Ordinal);

        // Before anything is written, while the two records are both at rest.
        await ReconcileChunkCountsAsync(set, source.Id, states, known.ContainsKey, ct);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var sinceFlush = System.Diagnostics.Stopwatch.StartNew();

        // What a finished file is settled for: its size and modified time as the walk saw
        // them, and the settings it was finished under. Null for a unit with no file to
        // stat (a commit, whose own key is known without reading it) and for a file the
        // walk could not time, which is then read as it always was.
        //
        // The settings are the chunking fingerprint of an empty content hash, so the
        // extractor and chunker versions are in it: a fix to either unsettles every file
        // once, as it already re-chunks them. Taken per path, because a Markdown file has
        // a chunker version of its own.
        string? SettledKeyOf(WorkspaceWalker.Candidate c) =>
            fingerprintOf is null && c.ModifiedTicks != 0
                ? HashContent($"{c.SizeBytes}|{c.ModifiedTicks}|" +
                              ChunkingFingerprint(set, string.Empty, templates, chunking, c.RelativePath) +
                              (c.Extractor is null ? "" : $"|{c.Extractor}"))
                : null;

        // Every path below that records a file as having no chunks has to drop the
        // vectors it had. The reconcile pass at the end of this method only removes
        // files the walk stopped seeing, and all of these are files the walk DID see:
        // they are in `seen`, so nothing else will ever collect them.
        //
        // Returns false when the delete failed, so no caller writes a settled outcome
        // over chunks that are still answering searches.
        async Task<bool> ClearChunksAsync(string relativePath)
        {
            try
            {
                await vectors.DeleteFileChunksAsync(set.CollectionName, set.Id, source.Id, relativePath, ct);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Could not remove existing chunks for {File}", relativePath);
                return false;
            }
        }

        // Both empty outcomes write the same row. The success path's delete sits below
        // the `continue` that brings a file here, so it has to happen again on this
        // side of the branch.
        async Task MarkEmptyAsync(WorkspaceWalker.Candidate candidate, string fileSha, string hash,
            string reason, int extractedChars)
        {
            var cleared = await ClearChunksAsync(candidate.RelativePath);
            var (file, state) = Track(known, states, set, source.Id, candidate.RelativePath, candidate.SizeBytes);
            file.ExtractedChars = extractedChars;
            state.SourceSha256 = fileSha;
            state.IndexedUtc = DateTime.UtcNow;

            if (!cleared)
            {
                // Recording Empty would assert the file has no chunks while its old ones
                // are still searchable. Failed keeps the hash off the row, so the next
                // refresh reaches this branch again and retries the delete.
                state.Status = FileStatus.Failed;
                state.StatusDetail = $"{reason}; its previous chunks could not be removed";
                state.ContentHash = null;
                RecordFailure(job, set, candidate.RelativePath, state.StatusDetail);
                return;
            }

            state.Status = FileStatus.Empty;
            state.StatusDetail = reason;
            state.ContentHash = hash;
            state.SettledFor = SettledKeyOf(candidate);
            state.ChunkCount = 0;
            job.FilesSkipped++;
        }

        foreach (var skip in skipped)
        {
            seen.Add(skip.RelativePath);
            var (_, state) = Track(known, states, set, source.Id, skip.RelativePath, skip.SizeBytes);
            state.Status = FileStatus.Skipped;
            state.ContentHash = null;

            // An exclusion that has only just started matching leaves a file that was
            // indexed until now, and its vectors keep answering searches without this.
            if (await ClearChunksAsync(skip.RelativePath))
            {
                state.StatusDetail = skip.Reason;
                state.ChunkCount = 0;
            }
            else
            {
                // ChunkCount is left as it was: it is the only remaining record that
                // those chunks exist. The next refresh skips this file again and retries.
                state.StatusDetail = $"{skip.Reason}; its previous chunks could not be removed";
            }

            job.FilesSkipped++;
        }

        // Units whose fingerprint is knowable without reading them are settled here,
        // before anything is asked for.
        //
        // A file cannot be: its fingerprint is a hash of its EXTRACTED text, so deciding
        // it is unchanged means extracting it first, which is why the check below sits
        // after the read. A commit can, because a commit is immutable and its text is
        // decided by its sha and the source's settings. Left to the in-loop check, a
        // refresh of a repository whose tip had not moved would ask git for every patch
        // in it to discover that nothing had changed.
        //
        // They still go into `seen`. The reconcile at the end removes what a walk stopped
        // seeing, and a unit skipped as unchanged is a unit the walk very much saw.
        var toRead = files;

        if (!full && fingerprintOf is not null)
        {
            var fresh = new List<WorkspaceWalker.Candidate>(files.Count);

            foreach (var candidate in files)
            {
                var hash = ChunkingFingerprint(set, fingerprintOf(candidate), templates, chunking, candidate.RelativePath);

                if (states.TryGetValue(candidate.RelativePath, out var existing)
                    && existing.ContentHash == hash && existing.Status == FileStatus.Indexed)
                {
                    seen.Add(candidate.RelativePath);
                    job.FilesSkipped++;
                    continue;
                }

                fresh.Add(candidate);
            }

            toRead = fresh;
        }
        else if (!full && fingerprintOf is null)
        {
            // A file that is settled for what it is now is not read. Without this every
            // pass read every byte of every file, hashed it, loaded its cached text and
            // compared a fingerprint, to conclude nothing had changed: about 3.6 minutes of
            // reading per ten-minute tick across the library, measured from the job history.
            // The walk has already opened any file that is not a document, for its first 8 KB.
            //
            // Indexed, Empty and a failure that would repeat are all settled, and they are
            // not told apart here: a settled row is left alone whichever it is, and Status
            // is what says which. A full pass skips this and reads everything.
            var fresh = new List<WorkspaceWalker.Candidate>(files.Count);

            foreach (var candidate in files)
            {
                if (SettledKeyOf(candidate) is { } key
                    && states.TryGetValue(candidate.RelativePath, out var settled)
                    && settled.SettledFor == key)
                {
                    seen.Add(candidate.RelativePath);
                    job.FilesSkipped++;
                    continue;
                }

                fresh.Add(candidate);
            }

            toRead = fresh;
        }

        // Read in parallel, recorded here one at a time. Everything below this line
        // touches state belonging to this pass alone - the DbContext, the two
        // dictionaries, the job's counters - and none of it is what makes indexing slow.
        await foreach (var unit in read(toRead, ct))
        {
            var candidate = unit.Candidate;
            ct.ThrowIfCancellationRequested();
            seen.Add(candidate.RelativePath);

            // Listed and not opened. It is recorded below as a failure, and a source above keeps its copy.
            if (unit.Error is IOException or UnauthorizedAccessException) onUnopened?.Invoke(candidate.RelativePath);

            try
            {
                // Rethrown here rather than handled where it was caught, so the catch
                // blocks below stay the one place a file's failure becomes a row.
                if (unit.Error is not null) throw unit.Error;

                var (fileSha, extracted, extractor) = unit.Read!;
                var content = extracted.Text;

                // The stored hash is the CHUNKING FINGERPRINT, not the raw content hash.
                // With a content hash alone, changing a corpus's chunk size left every
                // file looking unchanged, so a refresh re-chunked nothing and the new
                // setting had no effect. Mixing the settings in marks precisely the
                // affected files as stale, and no others.
                //
                // Over `fingerprintOf` where a unit has one, because that is what the
                // pre-read check above compares against, and a value written here in
                // some other shape is one it can never match. It could not: the check
                // hashed the commit's sha and the source's settings while this hashed
                // the document text, so the skip never fired and a refresh over an
                // unmoved tip read and re-hashed every patch in the repository to
                // conclude nothing had changed. The counters could not show it, because
                // the in-loop check below then skipped every one of them.
                var hash = ChunkingFingerprint(
                    set, fingerprintOf?.Invoke(candidate) ?? HashContent(content), templates, chunking,
                    candidate.RelativePath);

                if (!full && states.TryGetValue(candidate.RelativePath, out var existing)
                          && existing.ContentHash == hash && existing.Status == FileStatus.Indexed)
                {
                    // Written here as well as on the success path below, because this is
                    // where an already-indexed corpus leaves. A hash assigned only on
                    // success would never be recorded outside a full rebuild, and the
                    // document would stay unreachable on exactly the corpora that have
                    // been indexed longest.
                    existing.SourceSha256 = fileSha;

                    // The key too: this is how a row indexed before keys existed gets one, and
                    // how a file that was only touched, its text unchanged, gets the new time.
                    existing.SettledFor = SettledKeyOf(candidate);
                    job.FilesSkipped++;
                    continue;   // unchanged — zero embedding calls, which is the point
                }

                if (content.Trim().Length == 0)
                {
                    // The same words the cache stores against these bytes, from the same
                    // place, so a file's reason does not depend on which of the two
                    // answered.
                    await MarkEmptyAsync(candidate, fileSha, hash,
                        ExtractedTextCache.EmptyReason(extractor), extractedChars: 0);
                    continue;
                }

                var language = LanguageMap.Detect(candidate.RelativePath);

                // A document is chunked as prose regardless of its extension: applying a
                // C# member-boundary regex to extracted PDF text finds nothing useful.
                var pieces = extractor is null && !alwaysProse
                    ? CodeChunker.Chunk(candidate.RelativePath, content, chunking, extracted)
                    : CodeChunker.Chunk(candidate.RelativePath, content,
                        chunking with { BoundaryMode = "blank-line" }, extracted);

                if (pieces.Count == 0)
                {
                    // Extraction found text here, so the char count is the text's, not
                    // zero: the file is empty of chunks, not empty of content.
                    await MarkEmptyAsync(candidate, fileSha, hash, "chunker produced no chunks",
                        extractedChars: content.Length);
                    continue;
                }

                // Claim the file BEFORE its vectors are touched, and make the claim
                // durable. The delete below cannot be undone, and until the success
                // assignment runs the row still describes the vectors that were just
                // removed: a pass that dies in between - a restart, a lost lease, a
                // cancel - left a row reading Indexed, with a hash and a chunk count,
                // over nothing at all. Because the hash still matched, every later
                // refresh short-circuited it, so the file was unsearchable and no
                // refresh would ever repair it. Measured on a 1,834-file corpus: three
                // files, 13,016 points, two of them holding none while reporting
                // thousands.
                //
                // Written with no hash, so the same interruption now leaves the file
                // looking stale and the next pass indexes it again.
                var (okFile, okState) = Track(known, states, set, source.Id, candidate.RelativePath, candidate.SizeBytes);
                okState.ContentHash = null;
                okState.Status = FileStatus.Pending;
                await db.SaveChangesAsync(ct);

                // Replace rather than merge: a changed file's old chunks are stale by
                // definition, and leaving them produces results pointing at lines that
                // no longer say what the result claims.
                await vectors.DeleteFileChunksAsync(set.CollectionName, set.Id, source.Id, candidate.RelativePath, ct);
                okState.ChunkCount = 0;   // until every batch is stored, as for uploads

                var chunks = pieces.Select(p => new Chunk
                {
                    CorpusId = corpus.Id,
                    ChunkSetId = set.Id,
                    SourceId = source.Id,
                    FilePath = candidate.RelativePath,
                    FileHash = hash,
                    MediaType = LanguageMap.MediaType(language),
                    Language = language,
                    StartLine = p.StartLine,
                    EndLine = p.EndLine,
                    Section = p.Section ?? UnitLabelFor(extracted, p.StartLine, content),
                    Page = UnitNumberFor(extracted, p.StartLine, content),
                    Symbols = p.Symbols,
                    ChunkIndex = p.Index,
                    Content = p.Content,
                    EmbedText = p.EmbedText,
                }).ToList();

                // Embed and upsert in batches rather than in one go. A 500-page PDF is
                // ONE file producing thousands of chunks, so per-file progress leaves the
                // UI on "0 done" for minutes with no way to tell a slow job from a hung
                // one, observed on a 3 MB PDF at roughly 17 s per 32-chunk batch, with
                // the phase still reading "extract" because it was set but never reported
                // before the long call. Batching also caps peak memory at one batch of
                // vectors instead of all of them.
                var stored = await EmbedAndUpsertAsync(set, chunks, candidate.RelativePath,
                    TitleFor(set, source, candidate.RelativePath), job, progress, sinceFlush, ct);

                okState.Status = FileStatus.Indexed;
                okState.StatusDetail = null;
                okState.ContentHash = hash;          // written ONLY here, on success
                okState.SettledFor = SettledKeyOf(candidate);
                okState.SourceSha256 = fileSha;
                okState.ChunkCount = stored;
                okState.IndexedUtc = DateTime.UtcNow;
                okFile.Language = language;
                okFile.MediaType = LanguageMap.MediaType(language);
                okFile.ExtractedChars = content.Length;

                job.FilesDone++;   // ChunksWritten is accumulated per batch above
            }
            catch (ExtractionTimeoutException ex)
            {
                // The file outran its budget and the read threw to get the thread back.
                // Recorded as failed with no content hash, so fixing the file or raising
                // the budget lets a later refresh retry it rather than skipping it
                // forever on a hash that matches.
                log.LogWarning("Extraction timed out for {File}: {Reason}",
                    candidate.RelativePath, ex.Message);
                var (_, timedOut) = Track(known, states, set, source.Id, candidate.RelativePath, candidate.SizeBytes);
                timedOut.Status = FileStatus.Failed;
                timedOut.StatusDetail = ex.Message;
                timedOut.ContentHash = null;
                RecordFailure(job, set, candidate.RelativePath, timedOut.StatusDetail);
            }
            catch (ExtractionFailedException ex)
            {
                // A recognised format we could not read: encrypted, DRM'd, or corrupt.
                // Distinct from "produced no text", which is not a failure.
                log.LogWarning(ex, "Extraction failed for {File}", candidate.RelativePath);
                var (_, failedState) = Track(known, states, set, source.Id, candidate.RelativePath, candidate.SizeBytes);
                failedState.Status = FileStatus.Failed;
                failedState.StatusDetail = ex.Message;
                failedState.ContentHash = null;

                // Settled when the file's own content is what cannot be read, which reading
                // the same bytes again would meet again: the next pass does not open it, and
                // the log does not say it again every tick. Any other failure to read is tried
                // again. The hash stays null: a failure never counts as indexed.
                //
                // A settled row says there is nothing left to do, so the chunks of an earlier,
                // readable version go first, as they do for a file that has become empty. If
                // they cannot be removed the row stays unsettled and the next pass tries again.
                if (ex is UnreadableDocumentException && await ClearChunksAsync(candidate.RelativePath))
                {
                    failedState.ChunkCount = 0;
                    failedState.SettledFor = SettledKeyOf(candidate);
                }

                RecordFailure(job, set, candidate.RelativePath, failedState.StatusDetail);
            }
            catch (EmbeddingUnavailableException ex)
            {
                // Skip the FILE, flag the job, keep scanning. See the class remark.
                log.LogWarning(ex, "Embedding failed for {File}; skipping it and continuing", candidate.RelativePath);
                var (_, embedFailed) = Track(known, states, set, source.Id, candidate.RelativePath, candidate.SizeBytes);
                embedFailed.Status = FileStatus.Failed;
                embedFailed.StatusDetail = $"embedding failed: {ex.Message}";
                embedFailed.ContentHash = null;    // deliberately unrecorded, so it retries
                RecordFailure(job, set, candidate.RelativePath, embedFailed.StatusDetail);
                onEmbeddingFailure();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Failed to index {File}", candidate.RelativePath);
                var (_, otherFailed) = Track(known, states, set, source.Id, candidate.RelativePath, candidate.SizeBytes);
                otherFailed.Status = FileStatus.Failed;
                otherFailed.StatusDetail = ex.Message;
                otherFailed.ContentHash = null;
                RecordFailure(job, set, candidate.RelativePath, otherFailed.StatusDetail);
            }

            // Flush on EITHER a file count or a time budget. Count alone means a corpus
            // with fewer files than the batch size reports nothing at all until it
            // finishes, observed on a 12-file corpus sitting at done=0 for 24 seconds,
            // which is indistinguishable from a hung job.
            var processed = job.FilesDone + job.FilesSkipped + job.FilesFailed;
            if (processed % 25 == 0 || sinceFlush.ElapsedMilliseconds >= 1000)
            {
                await db.SaveChangesAsync(ct);
                Report(progress, job, candidate.RelativePath);
                sinceFlush.Restart();
            }
        }

        // Reconcile: anything the catalogue knows that the walk no longer saw is gone. A file under a folder that
        // could not be read was not looked for, so it stays.
        var vanished = known.Keys.Except(seen, StringComparer.Ordinal)
            .Where(path => wasNotRead?.Invoke(path) != true)
            .ToList();
        foreach (var path in vanished)
        {
            try
            {
                // Vectors belong to this SET; the catalogue row belongs to the corpus. A
                // file deleted from disk has to leave every set's collection, and this
                // pass only owns one of them, so the row survives until the last set has
                // let go of it. Removing it here would strand the other sets' vectors
                // with nothing left to name them.
                await vectors.DeleteFileChunksAsync(set.CollectionName, set.Id, source.Id, path, ct);

                var file = known[path];
                if (states.TryGetValue(path, out var state)) db.FileChunkStates.Remove(state);

                var remaining = await db.FileChunkStates
                    .CountAsync(s => s.FileId == file.Id && s.ChunkSetId != set.Id, ct);
                if (remaining == 0) db.Files.Remove(file);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Failed to remove index entries for deleted file {File}", path);
            }
        }

        await db.SaveChangesAsync(ct);
        log.LogInformation("Source {Source}: {Indexed} indexed, {Skipped} skipped, {Failed} failed, {Removed} removed",
            source.RootPath,
            job.FilesDone - startedWith.FilesDone,
            job.FilesSkipped - startedWith.FilesSkipped,
            job.FilesFailed - startedWith.FilesFailed,
            vanished.Count);
    }

    /// <summary>
    /// A source's path as a job message shows it. A source rooted at the workspace root has an
    /// empty path, which reads as a missing value inside quotes.
    /// </summary>
    internal static string SourceLabel(string? rootPath) =>
        string.IsNullOrEmpty(rootPath) ? "(workspace root)" : rootPath;

    /// <summary>
    /// Resolve a source path inside the workspace root and refuse anything that escapes
    /// it. A relative path with <c>..</c>, or an absolute one, must not be able to reach
    /// the container filesystem.
    /// </summary>
    public string ResolveWorkspacePath(string? relative) =>
        WorkspaceDiscovery.Resolve(_indexing.WorkspaceRoot, relative);

    /// <summary>
    /// Counts a file the run could not index, and records which one while there is room. Returns the record, or
    /// null when there was no room for one.
    /// </summary>
    private JobFailure? RecordFailure(IndexJob job, ChunkSet set, string path, string? reason)
    {
        job.FilesFailed++;
        if (job.FilesFailed > JobFailure.MaxPerJob) return null;

        var text = reason ?? "no reason was recorded";
        if (text.Length > JobFailure.MaxReasonLength) text = text[..JobFailure.MaxReasonLength] + "…";
        var failure = new JobFailure { JobId = job.Id, ChunkSet = set.Name, Path = path, Reason = text };
        db.JobFailures.Add(failure);
        return failure;
    }

    /// <summary>
    /// A source this pass could not reach. Nothing already indexed is removed; the corpus
    /// is Unavailable and the reason joins the job's others.
    /// </summary>
    private void Unreachable(Corpus corpus, IndexJob job, string reason)
    {
        _unreachable = true;
        corpus.State = CorpusState.Unavailable;

        // Once per pass: each chunk set finds the same source out of reach.
        if (AddReason(job, reason)) log.LogWarning("{Reason}", reason);
    }

    /// <summary>
    /// What the job's error says of a failure. A save that fails because a row it held is gone says so in
    /// words, and the exception, with the details of the save, is in the log.
    /// </summary>
    private static string ReasonFor(Exception ex) =>
        ex is DbUpdateConcurrencyException || ex is DbUpdateException update && update.IsForeignKeyViolation()
            ? "A chunk set, source or document was removed while the pass ran."
            : ex.Message;

    /// <summary>
    /// Adds a reason to the job's error rather than replacing what is there. One string
    /// serves the whole job, and each reason used to overwrite the last: two unreachable
    /// sources reported only the second, and an embedding failure at the end of the pass
    /// hid an unreachable source altogether.
    ///
    /// Joined as sentences, since the Jobs view shows it as one paragraph and index_status
    /// as one line. Once each, compared whole: every chunk set is its own pass over the
    /// sources, so a missing source is found once per set, and a reason that merely
    /// appears inside another is still a different reason.
    /// </summary>
    private bool AddReason(IndexJob job, string reason)
    {
        var sentence = reason.Trim();
        if (!sentence.EndsWith('.')) sentence += ".";
        if (_reasons.Contains(sentence)) return false;

        _reasons.Add(sentence);
        job.Error = string.Join(' ', _reasons);
        return true;
    }


    /// <summary>
    /// Whether this job still owns the corpus, which is what licenses it to write shared
    /// state. Null means the lease was never taken; a cancelled token means it was taken
    /// from us while we worked.
    /// </summary>
    private static bool Holds(CorpusLeases.Hold? hold) =>
        hold is not null && !hold.Lost.IsCancellationRequested;

    /// <summary>
    /// Stop the context writing the corpus and its sets, and keep it writing the job.
    ///
    /// Detaching the corpus detaches everything tracked through it, and the job is one of
    /// those: it sits in <see cref="Corpus.Jobs"/>. The save that followed found nothing to
    /// write and returned without error, so a job that never took the lease stayed Queued
    /// with no reason and no finish time.
    ///
    /// The job goes back as Unchanged with the columns it had changed marked, which is what
    /// the tracker would have written had the corpus stayed attached. Marking the whole row
    /// would write columns the job did not touch, a ChunkSetId included, which the database
    /// clears when its set is deleted. The job still points at the detached corpus, and the
    /// save does not re-add it: only the job is tracked afterwards.
    /// </summary>
    private void DetachCorpus(IndexJob job, Corpus corpus, List<ChunkSet> targets)
    {
        // Read first: the detach below takes the job's tracking with it.
        db.ChangeTracker.DetectChanges();
        var changed = db.Entry(job).Properties
            .Where(p => p.IsModified).Select(p => p.Metadata.Name).ToList();

        // The failures not yet saved are detached with the job, so they are added again below.
        var failures = db.ChangeTracker.Entries<JobFailure>()
            .Where(e => e.State == EntityState.Added).Select(e => e.Entity).ToList();

        db.Entry(corpus).State = EntityState.Detached;
        foreach (var s in targets) db.Entry(s).State = EntityState.Detached;

        var entry = db.Entry(job);
        entry.State = EntityState.Unchanged;
        foreach (var name in changed) entry.Property(name).IsModified = true;
        db.JobFailures.AddRange(failures);
    }

    /// <summary>Tries at recording how a job ended, the first included.</summary>
    internal const int SaveAttempts = 5;

    /// <summary>
    /// The wait before the first retry of that save, doubled after each. Fifteen seconds in
    /// all at the default, which is well inside the lease: a retry still running after the
    /// lease had lapsed could be writing the corpus after another job had taken it. Replaced
    /// in tests, so a run does not wait it out.
    /// </summary>
    internal TimeSpan SaveRetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Record how the job ended, trying again a bounded number of times.
    ///
    /// This is the write the job row cannot do without: it says Running until it lands. It
    /// failed once, when a full disk refused every catalogue write for about four minutes,
    /// and with a single attempt two jobs were left Running. Most faults of this kind are
    /// shorter, and the retries recover those here. A longer one is not recovered: after
    /// <see cref="SaveAttempts"/> tries the last exception is thrown to the worker. The row
    /// then reads Running, which nothing treats as work once its lease lapses
    /// (<see cref="IndexingActivity"/>), and the next start marks it failed.
    ///
    /// The same context saves again, which carries everything the failed save held, since a
    /// failed SaveChanges leaves its changes tracked.
    /// </summary>
    /// <param name="stop">
    /// The host's token, used only to stop waiting. Shutdown is not a reason to sit out the
    /// delays, and startup reconciles whatever is left.
    /// </param>
    private async Task SaveOutcomeAsync(IndexJob job, CancellationToken stop)
    {
        var delay = SaveRetryDelay;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await SaveWithoutVanishedFilesAsync(null, CancellationToken.None, recordingOutcome: true);

                if (attempt > 1)
                    log.LogWarning("Recorded the outcome of job {JobId} on attempt {Attempt} of {Attempts}",
                        job.Id, attempt, SaveAttempts);
                return;
            }
            catch (Exception ex) when (attempt < SaveAttempts && !stop.IsCancellationRequested)
            {
                // A job whose row was deleted is not saved by waiting for it.
                if (ex is DbUpdateConcurrencyException && await JobRowIsGoneAsync(job))
                {
                    await GaveUpAsync(job, attempt, ex);
                    throw;
                }

                log.LogWarning(ex,
                    "Could not record the outcome of job {JobId} (attempt {Attempt} of {Attempts}); "
                    + "trying again in {Delay}", job.Id, attempt, SaveAttempts, delay);
            }
            catch (Exception ex)
            {
                await GaveUpAsync(job, attempt, ex);
                throw;
            }

            try { await Task.Delay(delay, stop); }
            catch (OperationCanceledException) { /* shutting down: the next attempt is the last */ }

            delay *= 2;
        }
    }

    private async Task<bool> JobRowIsGoneAsync(IndexJob job)
    {
        try { return !await db.Jobs.AsNoTracking().AnyAsync(j => j.Id == job.Id, CancellationToken.None); }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// Say that the outcome was not recorded and what the catalogue still holds.
    ///
    /// The job is read back rather than inferred from the tracked entity, which holds the
    /// outcome the failed save was meant to record and not what the catalogue holds. A job
    /// that failed before it reached Running is still Queued there, and a Queued row counts
    /// as work: only a start clears it.
    /// </summary>
    private async Task GaveUpAsync(IndexJob job, int attempts, Exception ex)
    {
        JobState? recorded = null;

        try
        {
            recorded = await db.Jobs.AsNoTracking()
                .Where(j => j.Id == job.Id)
                .Select(j => (JobState?)j.State)
                .FirstOrDefaultAsync(CancellationToken.None);
        }
        catch (Exception read)
        {
            log.LogWarning(read, "Could not read job {JobId} back to say what was left behind", job.Id);
        }

        log.LogError(ex,
            "Gave up recording the outcome of job {JobId} ({Outcome}) after {Attempts} attempts. "
            + "Left behind: the job reads {Recorded} in the catalogue. The next start marks a job "
            + "that reads Queued or Running failed",
            job.Id, job.State, attempts, recorded?.ToString() ?? "an unknown state");
    }

    /// <summary>
    /// Take the corpus, or give up quickly and let the job be put back.
    ///
    /// Short on purpose. The indexing queue has one reader, so waiting here does not wait
    /// for this corpus alone: it stops every other corpus indexing for as long as the wait
    /// lasts. A sweep of a code repository was measured at 6m37s, which is a long time to
    /// stop unrelated work for.
    ///
    /// A few seconds, because the common case is a sweep that has just started or is about
    /// to finish, and returning immediately would bounce the job round the queue for no
    /// reason. Longer than that is the worker's problem, not this method's.
    /// </summary>
    private async Task<CorpusLeases.Hold?> TryTakeLeaseAsync(
        string corpusId, string holder, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);

        while (true)
        {
            var hold = await leases.TryAcquireAsync(corpusId, holder, ct);
            if (hold is not null) return hold;
            if (DateTime.UtcNow >= deadline) return null;

            await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
        }
    }

    /// <summary>
    /// Whether a resolved path is the root or sits beneath it.
    ///
    /// A bare StartsWith is NOT this test, and the difference is a directory boundary: with
    /// a root of <c>/workspaces</c>, the string <c>/workspaces-secret</c> starts with it and
    /// is not inside it. `..` was caught, which is what made the gap easy to miss: the
    /// escape that got through never needed to traverse anywhere, only a sibling
    /// whose name shares the prefix.
    /// </summary>
    internal static bool IsInside(string candidate, string root)
    {
        var bounded = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                      + Path.DirectorySeparatorChar;

        var trimmed = candidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        // The root itself is inside the root: browsing the mount with no relative path is
        // the workspace picker's opening call, not an escape.
        return string.Equals(trimmed, bounded.TrimEnd(Path.DirectorySeparatorChar), PathComparison)
            || candidate.StartsWith(bounded, PathComparison);
    }

    /// <summary>
    /// Case-insensitive only where the filesystem is. On Linux, which is every container
    /// this ships in, <c>/Workspaces</c> and <c>/workspaces</c> are different directories, and
    /// comparing them as equal is the containment check agreeing to something the kernel
    /// does not.
    /// </summary>
    internal static StringComparison PathComparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    /// <summary>
    /// Deletes the set's points whose source has been removed. A pass that was running during the removal can write
    /// them after it, and search returns them although no source holds the file. This pass holds the corpus, so
    /// nothing else is writing points for it, and a source added since <paramref name="sources"/> was read has none.
    /// </summary>
    private async Task RemovePointsOfRemovedSourcesAsync(ChunkSet set, IReadOnlyList<Source> sources, CancellationToken ct)
    {
        try
        {
            await vectors.DeleteOtherSourcesAsync(set.CollectionName, set.Id, [.. sources.Select(s => s.Id)], ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Left for the next pass rather than failing this one.
            log.LogWarning(ex, "{Set}: could not remove the points of removed sources", set.Name);
        }
    }

    /// <summary>
    /// Clear the hash of any file whose recorded chunk count and the vector store's own
    /// disagree, so the staleness check below re-indexes it.
    ///
    /// Either direction counts. A deficit is the one that prompted this, but a surplus
    /// is the same disagreement and the same repair, and the pass cannot tell which of
    /// the two records is the wrong one.
    ///
    /// The catalogue and the vector store are two records of the same fact, written at
    /// different moments, and nothing else compares them. A pass that dies between
    /// deleting a file's vectors and writing its row leaves the row describing points
    /// that no longer exist; because the hash still matches, every later refresh
    /// short-circuits the file and it stays unsearchable for good. Found on a
    /// 1,834-file corpus: three files short by 13,016 points, two of them holding none
    /// while reporting thousands, and no refresh repaired them.
    ///
    /// For a file with a row, it only ever clears a hash. It never writes a count and never
    /// touches a file the two records agree on, so the worst it can cost is re-embedding a
    /// file that did not need it.
    ///
    /// Points for a path with no row at all are deleted. Nothing names them, so no later
    /// pass would look at them: the vanished-file sweep walks rows. A pass interrupted after
    /// writing a file's points and before saving its row leaves exactly this, and a live
    /// index held 11 such points for a file its source had since excluded, still returned
    /// by search. It runs before anything is written, and a file still in scope is then
    /// indexed from nothing.
    /// </summary>
    /// <param name="hasRow">Whether the catalogue holds a row for a path in this source.</param>
    private async Task ReconcileChunkCountsAsync(ChunkSet set, string sourceId,
        Dictionary<string, FileChunkState> states, Func<string, bool> hasRow, CancellationToken ct)
    {
        IReadOnlyDictionary<string, int>? actual;
        try
        {
            actual = await vectors.CountByFileAsync(set.CollectionName, set.Id, sourceId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A read that failed is not a report of an empty index, and the action this
            // drives is re-embedding. Leaving a mismatch for the next pass costs far
            // less than putting a corpus back through the model because Qdrant blinked.
            log.LogWarning(ex,
                "Could not read per-file point counts for set {Set}; no count comparison this pass", set.Name);
            return;
        }

        // Null means the answer was incomplete. Absent and zero are the same shape here,
        // so an incomplete answer would mark everything past the cutoff for re-embedding.
        if (actual is null) return;

        foreach (var (path, held) in actual)
        {
            if (hasRow(path)) continue;
            try
            {
                await vectors.DeleteFileChunksAsync(set.CollectionName, set.Id, sourceId, path, ct);
                log.LogWarning("{Set}: removed {Held:N0} points for {File}, which has no catalogue row",
                    set.Name, held, path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Left for the next pass rather than failing this one.
                log.LogWarning(ex, "{Set}: could not remove points for {File}, which has no catalogue row",
                    set.Name, path);
            }
        }

        var mismatched = 0;
        foreach (var (path, state) in states)
        {
            if (state.Status != FileStatus.Indexed) continue;

            var held = actual.GetValueOrDefault(path);
            if (held == state.ChunkCount) continue;

            // Neutral about the direction. A surplus is as much a disagreement as a
            // deficit and is re-indexed the same way, so wording that assumes a shortfall
            // would misdescribe half the cases to whoever is reading the log.
            log.LogWarning(
                "{Set}: {File} records {Recorded:N0} chunks, the index holds {Held:N0}; re-indexing it",
                set.Name, path, state.ChunkCount, held);
            state.ContentHash = null;
            state.SettledFor = null;    // or the next pass would skip the file it is meant to redo
            mismatched++;
        }

        if (mismatched > 0)
        {
            await SaveWithoutVanishedFilesAsync(null, ct);
            log.LogWarning(
                "Set {Set}: {Count} file(s) whose recorded chunk count and the index disagree; "
                + "they will be re-indexed",
                set.Name, mismatched);
        }
    }

    /// <summary>
    /// Get-or-create both halves of a file's record: the attachment, which is shared by
    /// every chunk set, and this set's view of it. Returning the pair rather than taking a
    /// mutator keeps each call site explicit about which half it is writing to. The split
    /// between "what the file is" and "what this set made of it" is easy to get wrong.
    /// </summary>
    /// <param name="sizeBytes">
    /// What the walk measured, recorded HERE rather than on the paths that succeed.
    ///
    /// It used to be written on the success and empty branches only, so a file that
    /// failed to read kept the default and the Files list showed it as 0 bytes. On a
    /// live index the eight failures in one corpus were among its largest files and
    /// every one of them displayed as empty, while the failure's own detail quoted the
    /// real size. The walk already knew it before the read was attempted, and this is
    /// the one place every path goes through, so no future branch can forget it.
    ///
    /// Zero is left alone rather than written, because zero here means "not measured":
    /// a walk that could not stat a file reports no size, and the walk never produces a
    /// zero-length candidate, since an empty file is skipped as empty.
    /// </param>
    private (IndexedFile File, FileChunkState State) Track(
        Dictionary<string, IndexedFile> known, Dictionary<string, FileChunkState> states,
        ChunkSet set, string sourceId, string relativePath, long sizeBytes)
    {
        if (!known.TryGetValue(relativePath, out var file))
        {
            file = new IndexedFile
            {
                Id = Ulid.NewUlid().ToString(),
                SourceId = sourceId,
                RelativePath = relativePath,
            };
            known[relativePath] = file;
            db.Files.Add(file);
        }

        if (sizeBytes > 0) file.SizeBytes = sizeBytes;

        if (!states.TryGetValue(relativePath, out var state))
        {
            state = new FileChunkState
            {
                FileId = file.Id,
                ChunkSetId = set.Id,
                Status = FileStatus.Pending,   // discovered, not yet chunked
            };
            states[relativePath] = state;
            db.FileChunkStates.Add(state);
        }

        // Every pass that touches a row unsettles it, and the ones that finish it set the key
        // again. Done here, with the size, because this is where every path goes through: a
        // branch added later that forgets to settle costs a read, where one that forgot to
        // unsettle would leave a file skipped on a key from before it failed.
        state.SettledFor = null;

        return (file, state);
    }

    private static void Report(IProgress<IndexProgress>? progress, IndexJob job, string? currentFile) =>
        progress?.Report(new IndexProgress(job.Id, job.CorpusId, job.Phase ?? job.State.ToString(),
            job.FilesTotal, job.FilesDone, job.FilesSkipped, job.FilesFailed, job.ChunksWritten,
            currentFile, job.Error));

    /// <summary>
    /// Map a chunk's first line back to the page / slide / chapter it came from, so a
    /// PDF citation can say "p. 34" rather than "chunk 87".
    /// </summary>
    private static int? UnitNumberFor(ExtractedText extracted, int startLine, string content)
    {
        if (extracted.Units.Count == 0) return null;
        var offset = OffsetOfLine(content, startLine);
        ExtractedUnit? found = null;
        foreach (var u in extracted.Units)
        {
            if (u.StartOffset > offset) break;
            found = u;
        }
        return found?.Number;
    }

    private static string? UnitLabelFor(ExtractedText extracted, int startLine, string content)
    {
        if (extracted.Units.Count == 0) return null;
        var offset = OffsetOfLine(content, startLine);
        ExtractedUnit? found = null;
        foreach (var u in extracted.Units)
        {
            if (u.StartOffset > offset) break;
            found = u;
        }
        return found?.Label;
    }

    private static int OffsetOfLine(string content, int oneBasedLine)
    {
        var line = 1;
        for (var i = 0; i < content.Length; i++)
        {
            if (line >= oneBasedLine) return i;
            if (content[i] == '\n') line++;
        }
        return content.Length;
    }

    internal static string HashContent(string content) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
}
