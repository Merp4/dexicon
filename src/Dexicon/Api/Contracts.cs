using System.Text.Json;
using Dexicon.Core.Catalog;
using Dexicon.Core.Configuration;
using Dexicon.Core.Indexing;
using Dexicon.Core.Search;
using Dexicon.Infrastructure;

namespace Dexicon.Api;

// Request/response shapes for the REST surface. Deliberately separate from the
// catalogue entities: an entity is a storage concern and a contract is a promise.

/// <param name="TitleContext">Embed each file's chunks under its title. Omitted, titles are on.</param>
public sealed record CreateCorpusRequest(
    string Name,
    string? Description = null,
    string? EmbeddingProvider = null,
    string? EmbeddingModel = null,
    int? ChunkSize = null,
    int? ChunkOverlap = null,
    string? BoundaryMode = null,
    string? WorkspacePath = null,
    bool? TitleContext = null);

/// <summary>Another name for a corpus. A request of its own, so no other change to a corpus can carry it.</summary>
public sealed record RenameCorpusRequest(string Name);

/// <param name="Defaults">
/// Filters every source inherits. Sent, it REPLACES all four: they are edited together
/// on one form, and a partial update would need a way to say "leave that one alone"
/// that is indistinguishable from "unset it". Omit the field to leave the defaults
/// unchanged; send a member as null to return it to the configured value.
/// </param>
public sealed record UpdateCorpusRequest(
    string? Description = null,
    CorpusDefaults? Defaults = null);

/// <summary>
/// A new way of cutting and embedding a corpus's existing content. Omitted fields are
/// inherited from the corpus's default set, so "same as now but on another model" is a
/// two-field request.
/// </summary>
/// <param name="MakeDefault">Promote immediately instead of backfilling first. Rarely what you want.</param>
/// <param name="TitleContext">
/// Embed each file's chunks under its title. Omitted, it is inherited, and is on when the default set was made
/// before the option existed.
/// </param>
public sealed record CreateChunkSetRequest(
    string Name,
    string? Description = null,
    string? EmbeddingProvider = null,
    string? EmbeddingModel = null,
    int? ChunkSize = null,
    int? ChunkOverlap = null,
    string? BoundaryMode = null,
    string? CustomBoundaryPattern = null,
    bool? UnitAware = null,
    bool? SentenceAware = null,
    bool? HeadingContext = null,
    bool? MakeDefault = null,
    bool? TitleContext = null);

/// <summary>
/// Everything here re-chunks the set. The embedding model is absent by design: it is a
/// different vector space, so it is a NEW set and a promotion, not an edit.
/// </summary>
public sealed record UpdateChunkSetRequest(
    string? Description = null,
    int? ChunkSize = null,
    int? ChunkOverlap = null,
    string? BoundaryMode = null,
    string? CustomBoundaryPattern = null,
    bool? UnitAware = null,
    bool? SentenceAware = null,
    bool? HeadingContext = null,
    bool? TitleContext = null);

/// <param name="TitleContext">
/// Whether each file's chunks are embedded under its title. Null for a set made before the option existed, which
/// embeds without titles.
/// </param>
/// <param name="PromoteBlocker">Why promoting the set would be refused with a 409 now, or null.</param>
public sealed record ChunkSetSummary(
    string Id,
    string Name,
    string? Description,
    string EmbeddingProvider,
    string EmbeddingModel,
    int EmbeddingDimensions,
    string CollectionName,
    int ChunkSize,
    int ChunkOverlap,
    string BoundaryMode,
    string? CustomBoundaryPattern,
    bool UnitAware,
    bool SentenceAware,
    bool HeadingContext,
    bool? TitleContext,
    bool IsDefault,
    string State,
    int FileCount,
    int ChunkCount,
    int PendingCount,
    int FailedCount,
    DateTime CreatedUtc,
    DateTime? LastIndexedUtc,
    string? PromoteBlocker);

public sealed record PullModelRequest(string Model, string? Provider = null);

// ── Response shapes ──────────────────────────────────────────────────────────
//
// These were anonymous objects. A minimal API returning `Results.Ok(new { … })`
// describes nothing in the OpenAPI document, so the generated TypeScript client typed
// every one of them as `unknown`, which defeats most of the point of generating it.
// Named records make the contract explicit on both sides of the wire.

public sealed record ChunkSetCreated(ChunkSetSummary ChunkSet, JobSummary BackfillJob);

public sealed record ChunkSetUpdated(ChunkSetSummary ChunkSet, JobSummary? RechunkJob);

public sealed record ChunkSetPromoted(string Promoted, string Corpus);

public sealed record CorpusUpdated(CorpusSummary Corpus);

public sealed record FileListResponse(int Total, string ChunkSet, IReadOnlyList<FileSummary> Files);

/// <summary>What a document was chunked as, in one corpus, by one set.</summary>
public sealed record AttachedChunking(
    string Set, int ChunkSize, int ChunkOverlap, string BoundaryMode, string EmbeddingModel);

public sealed record DocumentAttached(
    string Corpus, string FileId, string FileName,
    IReadOnlyList<AttachedChunking> Chunking, JobSummary Job);

/// <param name="Preview">
/// The extracted text, truncated at 20,000 characters. Named for what it is: a caller
/// that assumed it was the whole document would be wrong for exactly the documents where
/// it matters.
/// </param>
public sealed record ExtractedTextResponse(
    string Sha256, string? Title, string Extractor, int ExtractedChars,
    DateTime ExtractedUtc, string? EmptyReason, string Preview);

public sealed record EmbeddingModelList(
    string Provider, bool Managed, string Configured,
    IReadOnlyList<EmbeddingModelInfo> Models, string? Note);

public sealed record EmbeddingProviderList(string Default, IReadOnlyList<EmbeddingProviderInfo> Providers);

public sealed record HealthDependency(bool Reachable, string Endpoint);

/// <summary>
/// Still called "ollama" on the wire. Renaming a health field to "embedding" would break
/// every dashboard reading it, for a word.
/// </summary>
/// <param name="Reachable">
/// For Ollama, that it answered and lists the model. It is not evidence that the model loads. For a hosted
/// provider, that it embedded a probe within the last hour.
/// </param>
/// <param name="Dimensions">0 when no probe is cached and no chunk set uses the model.</param>
public sealed record EmbeddingHealth(
    bool Reachable, string Endpoint, string Provider, string Model, int Dimensions, string? Error);

/// <summary>
/// A model some chunk set embeds with that its provider no longer lists.
///
/// The failure this reports is silent until someone searches: the set's vectors are still
/// in Qdrant and its row still says `ready`, but the query cannot be embedded, so the set
/// answers nothing and a re-index of it cannot start. Deleting a model refuses while a set
/// uses it, so this is what is left — a model pulled out from under the catalogue, or a
/// volume restored without it.
///
/// Only providers whose models can be listed are checked. A hosted provider cannot be
/// asked what it has, so a model missing there is indistinguishable from one configured
/// by hand, and reporting a guess would be a false alarm on a working deployment.
/// </summary>
/// <param name="Sets">`corpus:set` for each affected set, because the fix is per set.</param>
public sealed record MissingModel(string Provider, string Model, IReadOnlyList<string> Sets);

/// <summary>
/// A chunk set whose model no longer answers as it did when the set was recorded.
///
/// A set pins a model by name, and a tag that was pulled again points at other weights under the same
/// name. Vectors from two models do not share a space, so files indexed since the change rank against
/// the rest of the set by a measure that means nothing, and no search fails. The check compares the
/// model's answer to a fixed string with the one recorded for the set (<c>ModelCanary</c>).
///
/// One entry per set rather than per model, because two sets on one model can disagree: one built
/// before the change and one after.
/// </summary>
/// <param name="Set">`corpus:set`. A full reindex of the corpus re-embeds the set and clears the entry.</param>
/// <param name="Similarity">
/// Cosine similarity between the recorded answer and the current one. 0 when the dimensionality
/// differs, since the two are then not comparable.
/// </param>
/// <param name="CheckedUtc">When the model was last asked.</param>
public sealed record ChangedModel(string Set, string Provider, string Model, double Similarity, DateTime CheckedUtc);

/// <summary>
/// A chunk set whose vectors were embedded with another document template than its model's profile gives now.
///
/// The template comes from the profile when a file is embedded and when a query is sent. Editing the profile, or
/// a release that adds a built-in entry for the model, changes the queries of every set on it while the stored
/// vectors stay as they were, so a set answers with framed queries against raw vectors, or the reverse. Saving a
/// profile with a new or changed template queues a rebuild; a built-in entry added by an upgrade queues nothing.
/// </summary>
/// <param name="Set">`corpus:set`. A full reindex of the corpus re-embeds the set and clears the entry.</param>
/// <param name="Recorded">The document template the set's vectors were embedded with.</param>
/// <param name="Current">The document template the model's profile gives now.</param>
public sealed record ChangedFraming(string Set, string Provider, string Model, string Recorded, string Current);

/// <param name="Version">The running build, the same value as the MCP server info and a configuration export carry.</param>
/// <param name="PendingProposals">
/// How many removals and configuration changes agents have asked for that no one has decided. Counted for an administrator and
/// null for a key, who has no use for it and no way to act on it.
/// </param>
public sealed record HealthResponse(
    string Status, string Version, HealthDependency Qdrant, EmbeddingHealth Ollama, int Corpora, JobSummary? ActiveJob,
    IReadOnlyList<MissingModel> MissingModels, IReadOnlyList<ChangedModel> ChangedModels,
    IReadOnlyList<ChangedFraming> ChangedFramings, int? PendingProposals = null);

public sealed record ReadinessResponse(string Status, bool Qdrant, bool Catalogue);

public sealed record WorkspaceListing(string Root, string Path, IReadOnlyList<WorkspaceEntry> Entries);

/// <summary>A folder's repository, as the history source's picker reads it.</summary>
/// <param name="Path">The folder, relative to the workspace root; empty for the root itself.</param>
/// <param name="IsRepository">
/// Whether the folder is a repository's root. A subfolder of one is not: a source there
/// would walk the whole repository's history.
/// </param>
/// <param name="Listing">The refs, when it is one.</param>
public sealed record GitRefsResponse(string Path, bool IsRepository, GitRefListing? Listing);

/// <summary>A file an upload refused, or a failure of the request as a whole.</summary>
/// <param name="File">
/// The file's name. Null when the failure belongs to the request and not to a file: a body over the
/// bound, one that cannot be read, a connection that closed. A file's own name is never a marker, since
/// any name is a legal one.
/// </param>
/// <param name="Error">Why.</param>
public sealed record UploadFailure(string? File, string Error);

public sealed record UploadResponse(
    string Corpus, IReadOnlyList<UploadedDocumentResponse> Stored,
    IReadOnlyList<UploadFailure> Failed, JobSummary Job);

public sealed record ModelProfileSaved(
    string Provider, string Model, IReadOnlyList<string> Reindexing, string? Note);

/// <summary>Measure a model's real input limit without indexing anything.</summary>
public sealed record ProbeModelRequest(string Model, string? Provider = null);

/// <summary>One embedding model a provider can serve.</summary>
/// <remarks>
/// The three template fields say how text is framed for this model, and whether that is
/// saved or assumed.
///
/// <paramref name="Measured"/> is here rather than only on the probe response because the
/// moment it matters is when somebody is choosing a chunk size, and that screen was showing
/// "64-8192" with no reference to what the selected model can actually take. The probe
/// measured it once and then forgot, so the answer existed and was unreachable.
/// </remarks>
/// <param name="DocumentTemplate">How indexed text is framed for this model.</param>
/// <param name="QueryTemplate">How a search query is framed for this model.</param>
/// <param name="TemplateOrigin">
/// Whether the templates are saved (<c>Configured</c>) or assumed (<c>BuiltIn</c>, or
/// <c>None</c> for a model embedded raw).
/// </param>
/// <param name="Measured">What a probe measured about this model, or null if it has never been probed.</param>
public sealed record EmbeddingModelInfo(
    string Name, long SizeBytes, int? Dimensions, bool InUse,
    string DocumentTemplate, string QueryTemplate, string TemplateOrigin,
    ModelMeasurement? Measured);

/// <summary>A probe's findings, as a caller sees them.</summary>
public sealed record ModelMeasurement(
    int? MaxInputChars,
    bool TruncatesSilently,
    int RecommendedChunkTokens,
    double? CharsPerToken,
    DateTime MeasuredUtc);

/// <summary>
/// Saves the task framing for one model. Both templates contain <c>{text}</c>, and the document template may
/// contain <c>{title}</c>; sending
/// <c>{text}</c> alone means "embed it raw", which is correct for some models.
/// </summary>
public sealed record SaveModelProfileRequest(
    string Model,
    string DocumentTemplate,
    string QueryTemplate,
    // Required first, optional after: C# demands that order, and the two that are genuinely
    // optional are the provider (defaults to the configured one) and a note about where
    // the templates came from.
    string? Provider = null,
    string? Notes = null);

/// <summary>A configured backend, and whether its models can be pulled and deleted.</summary>
public sealed record EmbeddingProviderInfo(string Name, string Kind, bool Managed, bool Configured, string? Detail);

/// <param name="WorkspacePath">
/// The folder, relative to the workspace root. Required: an empty string is the root itself, and a
/// request that leaves it out is refused.
/// </param>
/// <param name="GitHistory">
/// Index this folder's commit history rather than its files. The folder must be a git
/// repository. A repository whose files AND history are both wanted takes two sources
/// over the same root, because a commit and a file are different units: the counts, the
/// filters and the walk all mean different things.
/// </param>
/// <param name="Git">
/// How much of each commit to index, for a git-history source. Omitted means the
/// defaults: the message and the stat, and not the patch.
/// </param>
public sealed record AddSourceRequest(string WorkspacePath, bool? UseGitignore = null, int? MaxFileBytes = null,
    IReadOnlyList<string>? IncludeGlobs = null, IReadOnlyList<string>? ExcludeGlobs = null,
    bool GitHistory = false, GitHistoryOptions? Git = null);

/// <summary>
/// What a source would index, asked before it is saved. <paramref name="Source"/> is the body that an add takes.
/// For an edit, <paramref name="ReplacesSourceId"/> names the source being edited, and the reply also says what
/// would change in the index.
/// </summary>
public sealed record PreviewSourceRequest(AddSourceRequest Source, string? ReplacesSourceId = null);

/// <summary>The files a source would index, from the same walk an indexing run makes.</summary>
/// <remarks>The request holds the source's full settings: a filter left out follows the corpus.</remarks>
/// <param name="FileCount">How many files would be indexed. The lists below can hold fewer.</param>
/// <param name="FileTypes">File counts by extension, largest first. An empty name is a file with none.</param>
/// <param name="Folders">File counts by first folder, largest first. An empty name is the source folder itself.</param>
/// <param name="Files">The first paths in order, relative to the source folder.</param>
/// <param name="Skipped">The first files the walk would skip, with the reason.</param>
/// <param name="OwnedElsewhereCount">Files left to another source of the corpus, on the same folder or a folder inside it.</param>
/// <param name="Warnings">Ignore files and lines that could not be used.</param>
public sealed record SourcePreview(
    int FileCount,
    long TotalBytes,
    IReadOnlyList<PreviewGroup> FileTypes,
    IReadOnlyList<PreviewGroup> Folders,
    IReadOnlyList<string> Files,
    int SkippedCount,
    IReadOnlyList<PreviewSkipped> Skipped,
    int OwnedElsewhereCount,
    IReadOnlyList<string> Warnings,
    PreviewChanges Changes);

public sealed record PreviewGroup(string Name, int Files);

public sealed record PreviewSkipped(string Path, string Reason);

/// <summary>What indexing these settings would add to and remove from the files indexed now.</summary>
public sealed record PreviewChanges(int AddedCount, IReadOnlyList<string> Added, int RemovedCount, IReadOnlyList<string> Removed);

/// <summary>
/// A directory that leads to this corpus's sources but which no source covers, and the
/// indexable files sitting in it.
/// </summary>
/// <remarks>
/// Separate from <see cref="CorpusSummary"/> and fetched on its own, because answering it
/// reads the filesystem. Folded into the summary it would put a directory listing behind
/// the corpus list, which is drawn on every navigation.
/// </remarks>
/// <param name="Directory">Relative to the workspace root, forward slashes. Empty for the root itself.</param>
/// <param name="Files">Paths relative to <paramref name="Directory"/>, every one of them indexable.</param>
public sealed record CoverageGap(string Directory, IReadOnlyList<string> Files);

public sealed record CoverageReport(IReadOnlyList<CoverageGap> Gaps);

/// <param name="PendingCount">
/// Discovered by a sweep and not yet indexed. Separate from
/// <paramref name="FileCount"/>, which counts only what is searchable: widening that
/// one would change what the number means on every screen that shows it beside a chunk
/// count. This is what lets a corpus say what is in it before anything has been
/// embedded. See D-32.
/// </param>
/// <param name="ChunkSets">Every way this corpus is cut. The default one is what search uses.</param>
/// <param name="Defaults">Filters every source here inherits unless it sets its own.</param>
/// <param name="Configured">
/// What a source gets where neither it nor <paramref name="Defaults"/> sets a value, so a
/// form can show what following the default gives before anything is saved.
/// </param>
public sealed record CorpusSummary(
    string Id,
    string Name,
    string? Description,
    string State,
    DateTime CreatedUtc,
    DateTime? LastIndexedUtc,
    int SourceCount,
    int FileCount,
    int ChunkCount,
    int SkippedCount,
    int FailedCount,
    int PendingCount,
    IReadOnlyList<SourceSummary> Sources,
    IReadOnlyList<ChunkSetSummary> ChunkSets,
    CorpusDefaults? Defaults = null,
    ConfiguredFilters? Configured = null);

/// <summary>The deployment's own filter values, the last layer a source's filters resolve through.</summary>
/// <param name="MaxFileBytes">The cap for code and text files.</param>
/// <param name="DocumentMaxBytes">
/// The cap for PDF, DOCX, PPTX, EPUB, HTML and Claude Code transcript files. Configuration sets it; no source or
/// corpus setting changes it.
/// </param>
public sealed record ConfiguredFilters(bool UseGitignore, int MaxFileBytes, long DocumentMaxBytes);

/// <summary>
/// One place a corpus takes content from, and the filters applied to it.
/// </summary>
/// <remarks>
/// The globs are here because they were accepted, stored and then never returned, so
/// anything setting them had no way to read them back and no way to show what a source is
/// actually doing. They are persisted as a JSON array in one column; the contract is a
/// list, because a caller should not be parsing our storage format.
///
/// The four <c>Own</c> fields say what this source sets for itself, null where it inherits
/// the corpus default. <paramref name="UseGitignore"/>, <paramref name="MaxFileBytes"/>,
/// <paramref name="IncludeGlobs"/> and <paramref name="ExcludeGlobs"/> are the EFFECTIVE
/// values, which is what indexing uses and what a reader wants to see; the <c>Own</c> fields
/// say which of them the source would keep if the corpus default changed, and they are what
/// an edit form binds to.
/// </remarks>
/// <param name="FileCount">
/// Files this source contributed. A corpus with one source does not need it, since
/// the corpus total is the source total. A corpus with ten does: without it there is no
/// way to see that one folder brought in nothing, which is what a mistyped path, an
/// over-eager exclude glob, or an index that stopped early all look like.
/// </param>
/// <param name="OwnUseGitignore">What this source sets for <paramref name="UseGitignore"/> itself, null where it inherits the corpus default.</param>
/// <param name="OwnMaxFileBytes">What this source sets for <paramref name="MaxFileBytes"/> itself, null where it inherits the corpus default.</param>
/// <param name="OwnIncludeGlobs">What this source sets for <paramref name="IncludeGlobs"/> itself, null where it inherits the corpus default.</param>
/// <param name="OwnExcludeGlobs">What this source sets for <paramref name="ExcludeGlobs"/> itself, null where it inherits the corpus default.</param>
/// <param name="Git">
/// A git-history source's settings, and null for every other kind. Returned because
/// a setting that can be written and never read back is a setting nobody can check,
/// correct or reproduce: the ref and the diff decide what every document in the
/// source holds, and they were accepted at creation and then invisible.
/// </param>
/// <param name="NewestCommit">
/// A git-history source's newest commit as its last inventory listed it: where the ref
/// points, not how far indexing got. Null for every other kind, before the first
/// pass, and when the settings select no commits.
/// Beside <paramref name="Git"/> because the ref names what to follow and this says where
/// it had got to: a ref that stopped moving is otherwise invisible.
/// </param>
/// <param name="Tracking">
/// How current the followed ref was at the last pass: the local branch it resolved to, how
/// far behind its upstream that was, and when a fetch last ran. Only when it was observed
/// for the ref the source follows now, so a changed ref never shows the old one's numbers.
/// Null for every other kind and before the first pass.
/// </param>
public sealed record SourceSummary(
    string Id,
    string Kind,
    string? RootPath,
    bool UseGitignore,
    int MaxFileBytes,
    IReadOnlyList<string> IncludeGlobs,
    IReadOnlyList<string> ExcludeGlobs,
    int FileCount = 0,
    bool? OwnUseGitignore = null,
    int? OwnMaxFileBytes = null,
    IReadOnlyList<string>? OwnIncludeGlobs = null,
    IReadOnlyList<string>? OwnExcludeGlobs = null,
    GitHistoryOptions? Git = null,
    CommitSummary? NewestCommit = null,
    GitTracking? Tracking = null);

/// <summary>A commit, by its full sha and its author date.</summary>
public sealed record CommitSummary(string Sha, DateTime AuthoredUtc);

/// <summary>
/// Filters every source of a corpus inherits unless it sets its own. Null means the
/// deployment's configured value applies.
/// </summary>
public sealed record CorpusDefaults(
    bool? UseGitignore,
    int? MaxFileBytes,
    IReadOnlyList<string>? IncludeGlobs,
    IReadOnlyList<string>? ExcludeGlobs);

/// <summary>
/// Change one source's filters. An omitted field is left alone; a field sent as null
/// clears the source's own value and returns it to inheriting the corpus default, which is
/// why every one of them is nullable and why "omitted" and "null" cannot be the same here.
/// </summary>
/// <param name="Clear">
/// Names of fields to return to inheritance: <c>useGitignore</c>, <c>maxFileBytes</c>,
/// <c>includeGlobs</c>, <c>excludeGlobs</c>. JSON cannot distinguish an absent property
/// from an explicit null once it is bound to a nullable, so clearing is said out loud.
/// </param>
/// <param name="Git">
/// Git-history sources only, and it REPLACES those settings rather than merging into
/// them: they are edited together on one form, and a partial update would need a way to
/// say "leave that one alone" that JSON cannot distinguish from "unset it". Omit the
/// field to leave them unchanged. Any setting that alters what a document holds
/// re-indexes the history, and the response says so by carrying a job.
/// </param>
public sealed record UpdateSourceRequest(
    bool? UseGitignore = null,
    int? MaxFileBytes = null,
    IReadOnlyList<string>? IncludeGlobs = null,
    IReadOnlyList<string>? ExcludeGlobs = null,
    IReadOnlyList<string>? Clear = null,
    GitHistoryOptions? Git = null);

/// <summary>
/// One indexed file: the extracted document where that is stored, and otherwise the
/// chunks of one chunk set put back together.
/// </summary>
/// <remarks>
/// Read from what was EXTRACTED rather than from disk, for the same reason the MCP
/// resource is: an uploaded PDF has no file to read, and the original would in any case
/// differ from what was indexed. What comes back is the text search is searching, which
/// is the thing worth looking at when a result is surprising.
///
/// <paramref name="Gaps"/> is not decoration. Chunks from one pass tile the file, so a gap
/// means the index really is missing those lines; the text says so inline, and this says
/// how many times, so a caller can show it without parsing prose. It is always zero when
/// <paramref name="Store"/> names a text store, because the document is not being
/// reassembled from anything.
/// </remarks>
/// <param name="StartLine">First line of the RETURNED WINDOW, not of the file.</param>
/// <param name="EndLine">Last line of the returned window.</param>
/// <param name="Truncated">More text follows this window. Fetch it with <paramref name="NextOffset"/>.</param>
/// <param name="Offset">Character offset this window starts at.</param>
/// <param name="TotalChars">Length of the whole file's indexed text, so a caller can show progress.</param>
/// <param name="NextOffset">Offset to pass for the next window, or null at the end.</param>
/// <param name="Store">
/// Where the text came from: <c>blob_texts</c>, <c>file_texts</c>, or <c>chunks</c>
/// when no document is stored and it was stitched back together. Said out loud
/// because the three differ in whether they can have holes.
/// </param>
/// <param name="Warning">
/// Present when more than one source of the corpus holds the path. The text is then one
/// source's file, the one with the most chunks, and this says so. Omitted otherwise.
/// </param>
public sealed record IndexedFileText(
    string Corpus,
    string ChunkSet,
    string Path,
    int StartLine,
    int EndLine,
    int Gaps,
    bool Truncated,
    string Text,
    int Offset = 0,
    int TotalChars = 0,
    int? NextOffset = null,
    string Store = "chunks",
    string? Warning = null);

/// <summary>
/// A source, and the job now reading it. The job is returned rather than left implicit so
/// a caller can follow the work it just caused instead of polling and hoping.
/// </summary>
public sealed record SourceAdded(SourceSummary Source, JobSummary IndexJob);

/// <param name="Queued">
/// False when a sweep was already waiting for this corpus. Not a refusal: the sweep
/// already queued has not started, so it will see whatever the tree holds when it does.
/// </param>
public sealed record SweepQueued(string Corpus, bool Queued);

/// <summary>
/// A source after its filters changed. <paramref name="IndexJob"/> is null when the
/// request left every value as it found it, because a form submitted unchanged should not
/// re-walk a library.
/// </summary>
public sealed record SourceUpdated(SourceSummary Source, JobSummary? IndexJob);

public sealed record FileSummary(
    string Id, string RelativePath, string Status, string? StatusDetail,
    string? Language, long SizeBytes, int ChunkCount, DateTime? IndexedUtc);

/// <summary>A file a job could not index: its path in the source, the chunk set being written, and why.</summary>
public sealed record JobFailureSummary(string Path, string ChunkSet, string Reason);

public sealed record JobSummary(
    string Id, string CorpusId, string? ChunkSetId, string Kind, string State, string? Phase,
    int FilesTotal, int FilesDone, int FilesSkipped, int FilesFailed, int ChunksWritten,
    string? Error, DateTime QueuedUtc, DateTime? StartedUtc, DateTime? FinishedUtc);

/// <param name="MaxCharsPerHit">
/// Characters of each hit to return, centred on what matched. Null takes the default;
/// 0 returns whole chunks, which is what a reader comparing two extractions wants and
/// what an agent almost never does.
/// </param>
/// <param name="DistinctTitles">
/// One hit per title and per identical text. Null defaults to true; false returns them all, up to
/// <paramref name="Limit"/>, which is how two extractors get compared on one title.
/// </param>
/// <param name="PathPrefix">
/// Files under this path: a folder or a file, matched at whole path segments and ignoring case, relative
/// to the source's root. "src/Auth" finds "src/Auth/a.cs" and "src/Auth/deep/b.cs", and not
/// "lib/src/Auth/b.cs", "src/Auth.Tests/t.cs" or "src/Authorization/c.cs"; "src/Au" finds nothing.
/// A backslash counts as a slash, and a value that names no segment ("/" or "./") adds no condition.
/// The path is relative to the source's root, so the value cannot name the folder a source is rooted at;
/// use <paramref name="Source"/> for that.
/// </param>
/// <param name="Phrase">
/// Words every hit must contain, in this order, ignoring case and punctuation: "chunk set id"
/// finds chunk_set_id. In hybrid and semantic mode every chunk in scope that contains it is a
/// candidate, so a short result is a complete one; keyword mode only considers chunks that share a
/// word with the query. With <paramref name="Query"/> empty, or left out, the request searches for the
/// phrase itself.
/// Costs query time on a large corpus; docs/05-search.md has the figures.
/// </param>
/// <param name="Language">
/// A language the index records for a file, such as "csharp", or several separated by commas; a hit may be in any of them.
/// Ignores case. An unknown name is refused with the list of names.
/// </param>
public sealed record SearchApiRequest(
    string Query,
    IReadOnlyList<string>? Corpus = null,
    string? Mode = null,
    int? Limit = null,
    string? PathPrefix = null,
    string? Source = null,
    string? Language = null,
    string? Symbol = null,
    int? MaxCharsPerHit = null,
    bool? DistinctTitles = null,
    string? Section = null,
    string? Phrase = null);

/// <summary>
/// The passages closest to one passage of an indexed file, compared by stored vectors, so nothing is embedded.
/// Give <paramref name="ChunkIndex"/> or <paramref name="Line"/>.
/// </summary>
/// <param name="Corpus">The corpus the passage is in, `corpus` or `corpus:set`: a hit's corpusName.</param>
/// <param name="FilePath">The file of the passage.</param>
/// <param name="SourceId">The source that holds the file, a hit's sourceId.</param>
/// <param name="ChunkIndex">The chunk of the file, a hit's chunkIndex.</param>
/// <param name="Line">A line of the passage, used when chunkIndex is left out.</param>
/// <param name="SearchCorpora">
/// The corpora to look in. Left out, every corpus you can read. A corpus on another embedding model than the
/// passage's is not searched, and the note says so.
/// </param>
/// <param name="Limit">How many passages to return, 1 to 20. Left out, 5.</param>
/// <param name="MaxCharsPerHit">Characters of each passage to return. 0 returns whole chunks.</param>
public sealed record SimilarApiRequest(
    string Corpus,
    string FilePath,
    string? SourceId = null,
    int? ChunkIndex = null,
    int? Line = null,
    IReadOnlyList<string>? SearchCorpora = null,
    int? Limit = null,
    int? MaxCharsPerHit = null);

/// <summary>A language as the index names it, and how many files of the corpora asked about are in it.</summary>
public sealed record LanguageFiles(string Language, int Files);

/// <summary>
/// One assembled passage for a query, for a caller with no agent loop. The filters are
/// the search filters; what differs is the budget, which governs the whole passage rather
/// than each hit. See docs/decisions.md D-29.
/// </summary>
/// <param name="Limit">Hits to consider. What reaches the passage is decided by the budget.</param>
/// <param name="MaxChars">
/// Characters for the whole passage, headers included. Null takes the default. The last
/// block is cut to fit when at least 300 characters of it fit, and its citation reports the
/// lines present. A budget too small for even that returns nothing and says so.
/// </param>
/// <param name="Neighbours">Chunks to include either side of each hit, for reading past what matched.</param>
/// <param name="LineNumbers">Prefix each line with its number in the file. Off by default.</param>
/// <param name="PathPrefix">As in <see cref="SearchApiRequest"/>: files under this path, at whole path segments.</param>
/// <param name="Language">As in <see cref="SearchApiRequest"/>: one language, or several separated by commas.</param>
/// <param name="Phrase">As in <see cref="SearchApiRequest"/>: words every considered hit must contain, in order.</param>
public sealed record ContextApiRequest(
    string Query,
    IReadOnlyList<string>? Corpus = null,
    string? Mode = null,
    int? Limit = null,
    string? PathPrefix = null,
    string? Source = null,
    string? Language = null,
    string? Symbol = null,
    int? MaxChars = null,
    int? Neighbours = null,
    bool? LineNumbers = null,
    bool? DistinctTitles = null,
    string? Section = null,
    string? Phrase = null);

/// <param name="ExpiresInDays">
/// Days until the key stops working, up to 36,500 (about 100 years). Omitted or zero means it does
/// not expire, and a negative number is refused.
/// </param>
/// <param name="CorpusIds">
/// Corpus ids this key may reach, at most 1,000. With <paramref name="AllCorpora"/> omitted, a list of
/// ids restricts the key to them, an omitted list means every corpus, which is what a single-user
/// install wants, and an empty list is refused because it does not say whether it means none or every
/// corpus. Editable afterwards, and read per request, so a change here reaches the agent on its next
/// call without it reconnecting.
/// </param>
/// <param name="AllCorpora">
/// True lets the key reach every corpus, including ones created later, and <c>corpusIds</c> must
/// then be empty or left out. False restricts the key to <c>corpusIds</c>, which must be sent: an
/// empty list reaches no corpus. Leave it out to let <c>corpusIds</c> decide, as above.
/// </param>
public sealed record CreateTokenRequest(
    string Name,
    IReadOnlyList<string>? Scopes = null,
    int? ExpiresInDays = null,
    IReadOnlyList<string>? CorpusIds = null,
    bool? AllCorpora = null);

/// <summary>
/// Replaces which corpora a key reaches outright. Send <c>allCorpora: true</c> for every corpus,
/// including ones created later, with <c>corpusIds</c> empty or left out. Send the corpora the key
/// may reach as <c>corpusIds</c>, at most 1,000, to restrict it to them, with <c>allCorpora: false</c>
/// or left out; an empty list with <c>allCorpora: false</c> reaches no corpus. A request that does not
/// say which of the two is meant, an empty or missing <c>corpusIds</c> without <c>allCorpora</c>, is
/// refused and changes nothing.
/// </summary>
public sealed record UpdateTokenCorporaRequest(
    IReadOnlyList<string>? CorpusIds = null,
    bool? AllCorpora = null);

/// <summary>
/// Replaces a key's scopes outright: any of <c>search</c>, <c>ingest</c>, <c>configure</c>,
/// <c>configure-with-approval</c>, <c>propose</c> and <c>destroy</c>, at least one, and not both configure scopes.
/// Takes effect on the agent's next call.
/// </summary>
public sealed record UpdateTokenScopesRequest(IReadOnlyList<string> Scopes);

public sealed record RenameTokenRequest(string Name);

/// <param name="CorpusIds">
/// The corpora the key is restricted to, empty when <paramref name="AllCorpora"/> is true. Empty
/// with <paramref name="AllCorpora"/> false means the key reaches no corpus.
/// </param>
/// <param name="AllCorpora">True when the key reaches every corpus, including ones created later.</param>
public sealed record TokenSummary(
    string Id, string Name, string Scopes,
    DateTime CreatedUtc, DateTime? LastUsedUtc, DateTime? ExpiresUtc, DateTime? RevokedUtc,
    IReadOnlyList<string> CorpusIds, bool AllCorpora);

public sealed record SignInRequest(string Password);

public sealed record SignInResponse(string Token, DateTime ExpiresUtc);

public sealed record CreatedTokenResponse(TokenSummary Token, string Secret, string McpAddCommand);

public sealed record WorkspaceEntry(string Name, string RelativePath, bool IsDirectory, int? ChildCount);

public static class Mapping
{
    /// <summary>
    /// A source as a caller reads it: the EFFECTIVE filters, plus what the source itself
    /// set. Resolution needs the corpus, so it is passed rather than reached through the
    /// navigation property, which is not always loaded.
    /// </summary>
    public static SourceSummary ToSummary(this Source s, Corpus corpus, IndexingOptions configured,
        int fileCount = 0)
    {
        var effective = SourceFilters.Resolve(corpus, s, configured);
        var git = s.Kind == SourceKind.GitHistory ? GitHistoryOptions.FromJson(s.GitOptions) : null;

        return new SourceSummary(
            s.Id,
            s.Kind.ToString().ToLowerInvariant(),
            s.RootPath,
            effective.UseGitignore,
            effective.MaxFileBytes,
            effective.IncludeGlobs,
            effective.ExcludeGlobs,
            fileCount,
            s.UseGitignore,
            s.MaxFileBytes,
            SourceFilters.Globs(s.IncludeGlobs),
            SourceFilters.Globs(s.ExcludeGlobs),
            git,
            s is { Kind: SourceKind.GitHistory, NewestCommitSha: { } sha, NewestCommitUtc: { } at }
                ? new CommitSummary(sha, at)
                : null,
            git is not null && GitTracking.FromJson(s.GitTracking) is { } tracking && tracking.Ref == git.Ref
                ? tracking
                : null);
    }

    public static CorpusDefaults DefaultsOf(this Corpus c) =>
        new(c.DefaultUseGitignore,
            c.DefaultMaxFileBytes,
            SourceFilters.Globs(c.DefaultIncludeGlobs),
            SourceFilters.Globs(c.DefaultExcludeGlobs));

    /// <summary>
    /// A stored glob column as a list. Empty rather than null when unset or unreadable:
    /// "no filter" and "a filter we could not read" look the same to a caller, and the
    /// honest one of those two is the one that does not crash a screen.
    /// </summary>
    private static List<string> Globs(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// A file as one chunk set sees it. The state argument is separate because the same
    /// attachment has a different answer per set: indexed in one, pending in another.
    /// </summary>
    public static FileSummary ToSummary(this IndexedFile f, FileChunkState? state) =>
        new(f.Id, f.RelativePath,
            (state?.Status ?? FileStatus.Pending).ToString().ToLowerInvariant(),
            state?.StatusDetail, f.Language, f.SizeBytes, state?.ChunkCount ?? 0, state?.IndexedUtc);

    /// <param name="state">
    /// Taken from <see cref="IndexingActivity"/>, not read off the row. The row holds the last
    /// outcome, and whether the set is being indexed now is not stored.
    /// </param>
    /// <param name="newestSource">When the corpus's newest source was added (see <see cref="ChunkSetEndpoints.PromoteBlocker"/>).</param>
    public static ChunkSetSummary ToSummary(this ChunkSet s,
        int fileCount, int chunkCount, int pendingCount, int failedCount, CorpusState state, DateTime? newestSource) =>
        new(s.Id, s.Name, s.Description, s.EmbeddingProvider, s.EmbeddingModel, s.EmbeddingDimensions, s.CollectionName,
            s.ChunkSize, s.ChunkOverlap, s.BoundaryMode, s.CustomBoundaryPattern,
            s.UnitAware, s.SentenceAware, s.HeadingContext, s.TitleContext, s.IsDefault,
            state.ToString().ToLowerInvariant(),
            fileCount, chunkCount, pendingCount, failedCount, s.CreatedUtc, s.LastIndexedUtc,
            ChunkSetEndpoints.PromoteBlocker(s, pendingCount, failedCount, chunkCount, newestSource)?.Detail);

    public static JobSummary ToSummary(this IndexJob j) =>
        new(j.Id, j.CorpusId, j.ChunkSetId, j.Kind.ToString().ToLowerInvariant(), j.State.ToString().ToLowerInvariant(),
            j.Phase, j.FilesTotal, j.FilesDone, j.FilesSkipped, j.FilesFailed, j.ChunksWritten,
            j.Error, j.QueuedUtc, j.StartedUtc, j.FinishedUtc);

    public static TokenSummary ToSummary(this ApiToken t) =>
        new(t.Id, t.Name, t.Scopes, t.CreatedUtc, t.LastUsedUtc, t.ExpiresUtc, t.RevokedUtc,
            t.AllCorpora ? [] : [.. t.Corpora.Select(c => c.CorpusId).Order(StringComparer.Ordinal)],
            t.AllCorpora);

    public static SearchMode ParseMode(string? mode) => mode?.ToLowerInvariant() switch
    {
        "semantic" => SearchMode.Semantic,
        "keyword" => SearchMode.Keyword,
        null or "" or "hybrid" => SearchMode.Hybrid,
        _ => throw new UnknownSearchModeException(
            $"Unknown search mode '{Shown(mode)}'. Expected hybrid, semantic or keyword."),
    };

    /// <summary>
    /// A caller's text in a message that is logged and returned: one line, and cut short. The exception
    /// is written to the console log with its message, so a line break in it would begin a line that
    /// reads as another entry. Line breaks become a space so the text still reads as it was sent; the
    /// rest of the control range, such as the escape that starts <c>\u001B[2J</c>, goes through the log
    /// sanitiser's replacement.
    /// </summary>
    internal static string Shown(string? text)
    {
        var line = DexiconAuthMiddleware.OneLine((text ?? string.Empty).ReplaceLineEndings(" "));
        return line.Length > 40 ? line[..40] + "..." : line;
    }
}

/// <summary>One search that ran. See <see cref="SearchLogRow"/> for what each field holds.</summary>
public sealed record SearchLogItem(
    long Id,
    DateTime AtUtc,
    string KeyName,
    SearchSurface Surface,
    string Corpora,
    string Mode,
    string? Query,
    int QueryChars,
    SearchLogFilters? Filters,
    int Hits,
    float? TopScore,
    long TookMs,
    bool Degraded,
    bool Noted);

/// <summary>What the log is set to do, so the screen can say what it is showing and what it is not keeping.</summary>
/// <param name="Dropped">Rows dropped since the host started: the queue was full or the catalogue refused the write.</param>
public sealed record SearchLogSettings(bool Enabled, bool StoresQueryText, int RetentionDays, long Dropped);

/// <summary>
/// A page of the log, newest first. <paramref name="NextBefore"/> is the id to send as <c>before</c> for the next page,
/// and null on the last one. <paramref name="Matching"/> counts every row the filters match, not only this page.
/// <paramref name="OldestUtc"/> is the oldest row held at all, so the window the log covers is known.
/// </summary>
public sealed record SearchLogPage(
    IReadOnlyList<SearchLogItem> Items,
    long? NextBefore,
    int Matching,
    DateTime? OldestUtc,
    SearchLogSettings Settings);
