namespace Dexicon.Core.Catalog;

/// <summary>
/// An agent's credential. Stored as PBKDF2-HMAC-SHA256 with a per-token salt; the secret
/// itself is shown once at creation and has no retrieval path.
///
/// A key carries one or more of <c>search</c>, <c>ingest</c> and <c>configure</c>, never
/// <c>admin</c>. Admin comes from the password alone, because an agent's configuration
/// file is the wrong place to keep a credential that can delete a corpus. See
/// docs/decisions.md D-28 and D-36.
/// </summary>
public sealed class ApiToken
{
    public required string Id { get; set; }              // public id, appears in the token
    public required string Name { get; set; }
    public required byte[] TokenHash { get; set; }
    public required byte[] TokenSalt { get; set; }
    public required string Scopes { get; set; }          // csv: search, ingest, configure, configure-with-approval, propose, destroy
    public DateTime CreatedUtc { get; set; }
    public DateTime? LastUsedUtc { get; set; }
    public DateTime? ExpiresUtc { get; set; }
    public DateTime? RevokedUtc { get; set; }

    /// <summary>
    /// Whether the key reaches every corpus, including ones created later. This is what a
    /// single-user install wants and what keeps the mapping optional rather than a step in
    /// issuing a key. When false the key reaches the corpora in <see cref="Corpora"/> and no
    /// others, and an empty list reaches nothing.
    ///
    /// Stored as a setting of its own. Read from the absence of rows instead, a corpus
    /// removal that took a key's last row (the join row is deleted with the corpus) turned a
    /// key restricted to that corpus into one that reached every corpus.
    ///
    /// False for a row built without it, so a key someone forgets to configure reaches nothing.
    /// </summary>
    public bool AllCorpora { get; set; }

    /// <summary>
    /// The corpora this key may reach when <see cref="AllCorpora"/> is false, and ignored when
    /// it is true. A corpus removal deletes its row, which leaves the key with one corpus fewer.
    ///
    /// Resolved per request rather than carried on the cached principal: the principal
    /// cache has a 60-second TTL, and caching the mapping there would make that TTL decide
    /// how long a change in the UI took to reach the agent.
    /// </summary>
    public List<TokenCorpus> Corpora { get; set; } = [];

    public bool IsActive(DateTime nowUtc) =>
        RevokedUtc is null && (ExpiresUtc is null || ExpiresUtc > nowUtc);
}

/// <summary>
/// One corpus a key may reach. Rows are added and removed in the UI while everything
/// keeps running; the next call the agent makes sees the new set.
/// </summary>
public sealed class TokenCorpus
{
    public required string TokenId { get; set; }
    public ApiToken? Token { get; set; }
    public required string CorpusId { get; set; }
    public Corpus? Corpus { get; set; }
}

/// <summary>
/// The administrator's password, hashed exactly as a token's secret is.
///
/// One row, because there is one administrator. Several would be user accounts, which
/// D-10 rejected and D-28 did not reinstate. The row holds no session: a verified
/// password is exchanged for a short-lived bearer that lives in memory, so nothing
/// durable ever carries the <c>admin</c> scope.
/// </summary>
public sealed class AdminCredential
{
    /// <summary>Always <see cref="SingletonId"/>, so the table can hold exactly one row.</summary>
    public required string Id { get; set; }

    public const string SingletonId = "admin";

    public required byte[] PasswordHash { get; set; }
    public required byte[] PasswordSalt { get; set; }
    public DateTime UpdatedUtc { get; set; }
}

/// <summary>
/// What a corpus or one of its sets reads. Ready, Degraded and Unavailable are outcomes and are
/// stored: what the last pass found. Indexing is not stored. It is reported while a job works
/// on the corpus (see <see cref="Indexing.IndexingActivity"/>), so no row ever holds it, and a
/// job that dies cannot leave one reading it.
/// </summary>
public enum CorpusState { Ready = 0, Indexing = 1, Degraded = 2, Unavailable = 3 }

/// <summary>
/// A named, searchable body of content. The unit of reindexing and of search scope, and
/// the <c>is_tenant</c> key in Qdrant.
///
/// It has no owner. Which keys may read it is a property of those keys, held in
/// <see cref="TokenCorpus"/>, so sharing a corpus is listing it against a second key
/// rather than a visibility setting plus a grant table.
/// </summary>
public sealed class Corpus
{
    public required string Id { get; set; }              // ULID
    public required string Name { get; set; }
    public string? Description { get; set; }

    public CorpusState State { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime? LastIndexedUtc { get; set; }

    /// <summary>
    /// Who is working this corpus, and until when. Taken and released by
    /// <see cref="Indexing.CorpusLeases"/>; nothing else writes them.
    ///
    /// Two passes now want a corpus: an index job and a discovery sweep, on separate lanes
    /// (D-32). Reading <see cref="State"/> to decide between them cannot exclude either,
    /// because it is set inside the indexer once a job is already running, so a sweep that
    /// reads it and then starts can be overtaken by a job starting in the gap. A claim is
    /// one conditional update whose row count says whether it was won.
    ///
    /// <see cref="HeldUntilUtc"/> is renewed while the holder runs rather than set to a
    /// guess at how long the work will take. A crashed holder becomes reclaimable once it
    /// stops renewing, and nothing anywhere has to predict how long indexing a library of
    /// this size takes.
    /// </summary>
    public string? HeldBy { get; set; }
    public DateTime? HeldUntilUtc { get; set; }

    /// <summary>
    /// Filters every source of this corpus inherits unless it sets its own. Stored as the
    /// same shapes a source stores, so resolution is a coalesce and nothing has to
    /// translate between two representations.
    ///
    /// Inherited LIVE, not copied when a source is added: a corpus with ten folders under
    /// one parent is the case this exists for, and a default that only applied to the
    /// eleventh would leave the other ten to be edited one at a time, which is the problem.
    /// </summary>
    public string? DefaultIncludeGlobs { get; set; }     // json array
    public string? DefaultExcludeGlobs { get; set; }     // json array
    public bool? DefaultUseGitignore { get; set; }
    public int? DefaultMaxFileBytes { get; set; }

    public List<Source> Sources { get; set; } = [];
    public List<IndexJob> Jobs { get; set; } = [];

    /// <summary>
    /// How this corpus's content is cut and embedded, one entry per variation. The
    /// embedding model and chunk settings used to live on the corpus itself, which made
    /// them a property of the content rather than of a way of reading it.
    /// </summary>
    public List<ChunkSet> ChunkSets { get; set; } = [];
}

/// <summary>
/// One way of cutting and embedding a corpus's content: a model, a vector space, and a
/// chunking strategy. A corpus can carry several, over exactly the same documents.
///
/// This is what makes a model change safe. The collection name encodes the model and its
/// dimensionality, so switching models means writing into a different vector space,
/// measured at roughly twenty minutes for a modest book corpus on CPU Ollama. With one
/// configuration per corpus, that is twenty minutes of half-populated results. With
/// several, the new set is built alongside the old one, promoted when it is complete, and
/// the old one dropped: search never sees a partial index.
///
/// It is also the honest home for "the same document, chunked two ways". That worked
/// before only by duplicating the corpus, which duplicated its grants and its sources
/// along with it.
/// </summary>
public sealed class ChunkSet
{
    public required string Id { get; set; }              // ULID
    public required string CorpusId { get; set; }
    public Corpus? Corpus { get; set; }

    /// <summary>Unique within the corpus. Addressable from search as `corpus:set`.</summary>
    public required string Name { get; set; }
    public string? Description { get; set; }

    /// <summary>
    /// Which configured backend embeds this set: <c>ollama</c>, <c>openai</c>, an Azure
    /// deployment. The name of a provider, resolved against configuration at use; the
    /// credentials for it never touch the catalogue.
    /// </summary>
    public string EmbeddingProvider { get; set; } = "ollama";

    /// <summary>
    /// The vector space. Pinned per set: changing a set's model in place would strand its
    /// existing vectors in a collection nothing addresses any more, so the model is
    /// changed by building a NEW set and promoting it.
    /// </summary>
    public required string EmbeddingModel { get; set; }
    public int EmbeddingDimensions { get; set; }
    public required string CollectionName { get; set; }

    /// <summary>
    /// The model's answer to <see cref="Embedding.ModelCanary.Text"/> when this set was last known
    /// to hold only vectors from the model it names, as little-endian float32. Null until the set
    /// is first checked, which records it. A name does not identify a model (a tag can be pulled
    /// again and point at different weights), so this is what a later check compares against.
    /// </summary>
    public byte[]? CanaryVector { get; set; }

    /// <summary>
    /// Cosine similarity between <see cref="CanaryVector"/> and the model's answer at the last
    /// check: 1 for a set recorded just now, and below <see cref="Embedding.ModelCanary.SameModel"/>
    /// when the model behind the name has changed. Whether a set counts as changed is computed from
    /// this and that constant, so moving the constant moves every set at once.
    /// </summary>
    public double? CanarySimilarity { get; set; }

    public DateTime? CanaryCheckedUtc { get; set; }

    /// <summary>
    /// The document template the model's profile gave when this set's vectors were last all embedded
    /// with one framing: at the first check of a set with no record, and when a full pass replaces every
    /// vector. Null until recorded. The health report compares it with the template the profile gives now
    /// (<see cref="Embedding.ModelFraming"/>); only the document template is kept, because the query
    /// template changes what a search sends and leaves the stored vectors as they are.
    /// </summary>
    public string? FramingRecorded { get; set; }

    public int ChunkSize { get; set; }
    public int ChunkOverlap { get; set; }
    public required string BoundaryMode { get; set; }

    /// <summary>Required when <see cref="BoundaryMode"/> is <c>custom</c>; ignored otherwise.</summary>
    public string? CustomBoundaryPattern { get; set; }

    /// <summary>
    /// Prefer the document's own structure (page, chapter, slide) as a chunk boundary.
    /// The offsets already exist for citations; this feeds them into chunking too.
    /// </summary>
    public bool UnitAware { get; set; }

    /// <summary>Cut at a sentence rather than a line when a split lands mid-paragraph.</summary>
    public bool SentenceAware { get; set; }

    /// <summary>
    /// Prepend the heading trail to each chunk's EMBEDDED text, so a chunk carries the
    /// context it was found under rather than floating free of it.
    /// </summary>
    public bool HeadingContext { get; set; }

    /// <summary>
    /// Embed each chunk of a file under the file's title, for a model whose document template has
    /// <c>{title}</c> (<see cref="Embedding.ModelTemplates.WithTitles"/>). Git history has no titles. Null for a
    /// set made before the option existed: its chunks are embedded without titles, and a set that
    /// inherits its settings has titles on. A set made with titles off stores false, which is inherited.
    /// </summary>
    public bool? TitleContext { get; set; }

    /// <summary>The set search uses when none is named. Exactly one per corpus.</summary>
    public bool IsDefault { get; set; }

    public CorpusState State { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime? LastIndexedUtc { get; set; }

    /// <summary>
    /// When the latest pass that reached the end of every source for this set started, whether or not some files
    /// failed. <see cref="LastIndexedUtc"/> is written only by a pass without an embedding failure, so it cannot
    /// say this of a set with a file that never embeds. A pass that is cancelled, fails or cannot reach a source
    /// leaves it as it was. Null until then. A version without the column does not write it, so after an upgrade it is
    /// null, and after a rollback and a second upgrade it is the value from before the rollback, until the next pass.
    /// </summary>
    public DateTime? SourcesCoveredUtc { get; set; }

    /// <summary>
    /// When a pass last covered every source of this set, or null when none has. A set last indexed by a version
    /// without <see cref="SourcesCoveredUtc"/> has only <see cref="LastIndexedUtc"/>. Not stored.
    /// </summary>
    public DateTime? CoveredUtc => SourcesCoveredUtc ?? LastIndexedUtc;

    /// <summary>Whether a pass has covered every source the corpus has now, so a search of this set misses no source.</summary>
    /// <param name="newestSource">When the corpus's newest source was added, or null when it has none.</param>
    public bool Covers(DateTime? newestSource) => CoveredUtc is { } covered && !(newestSource > covered);

    public List<FileChunkState> Files { get; set; } = [];
}

/// <summary>
/// Where a source's content comes from, and therefore what a unit of it is.
///
/// <see cref="GitHistory"/> is its own kind rather than a flag on a workspace source,
/// because the unit is a commit and not a file: the filters mean which paths' history
/// rather than which files to read, the walk is a `git log` rather than a directory
/// descent, and the counts stay legible instead of mixing 27,000 files with 5,000
/// commits under one source. Adding one is a checkbox on the add-source form, so a
/// repository whose files and history are both wanted is the same folder added twice.
///
/// A selection is the only source of a curated corpus. Its documents are workspace files that other corpora index, its
/// root is the workspace root, and which of them it holds is decided by the record in <see cref="SelectionDecision"/>
/// and never by a walk.
/// </summary>
public enum SourceKind { Workspace = 0, Upload = 1, GitHistory = 2, Selection = 3 }

public sealed class Source
{
    public required string Id { get; set; }
    public required string CorpusId { get; set; }
    public Corpus? Corpus { get; set; }
    public SourceKind Kind { get; set; }

    /// <summary>Workspace sources only: path relative to the workspace root.</summary>
    public string? RootPath { get; set; }

    /// <summary>
    /// This source's own filters, or null to inherit the corpus default.
    ///
    /// Null and empty are different, and the difference is the whole of inheritance: null
    /// is "I have no opinion, use the corpus's", and an empty array is "none, whatever the
    /// corpus says". Resolve through <see cref="Indexing.SourceFilters"/> rather than
    /// reading these directly, or a source will be indexed by its own opinion where it
    /// meant to hold none.
    /// </summary>
    public string? IncludeGlobs { get; set; }            // json array, null = inherit
    public string? ExcludeGlobs { get; set; }            // json array, null = inherit
    public bool? UseGitignore { get; set; }
    public int? MaxFileBytes { get; set; }

    /// <summary>
    /// Git-history sources only: which ref, and how much of each commit. JSON, because
    /// these are one cluster of settings that travel together and only one kind of
    /// source has any of them; a column each would be seven nullable columns that every
    /// other source leaves empty. Read through
    /// <see cref="Indexing.GitHistoryOptions.FromJson"/>, which supplies the defaults.
    /// </summary>
    public string? GitOptions { get; set; }

    /// <summary>
    /// Git-history sources only: the newest commit the last inventory found, and its
    /// author date. What the pass saw rather than a live read of the repository, so a ref
    /// that has stopped moving shows as a date that stops moving: a source over a local
    /// branch nobody pulled indexed the same 174 commits for three days with nothing on
    /// screen to say so.
    ///
    /// Where the ref points, not how far indexing got: the counts and the source's state
    /// say that. Null before any pass has listed the history, and after one whose settings
    /// selected no commits. Written by the index pass from each inventory that answers,
    /// and never from one that failed, so a failed one leaves both as they were. Each
    /// chunk set lists the history in its own pass; one set failing does not undo
    /// another's listing, since both describe the same ref. The discovery sweep lists the
    /// history too and leaves these alone: a sweep only ever adds rows (see
    /// <see cref="Indexing.CorpusLeases"/>), and the index pass it precedes writes them.
    /// </summary>
    public string? NewestCommitSha { get; set; }
    public DateTime? NewestCommitUtc { get; set; }

    /// <summary>
    /// Git-history sources only: how current the followed ref was when the last pass
    /// listed the history. The local branch it resolved to, that branch's upstream and
    /// how far behind it was, and when a fetch last ran. JSON, read through
    /// <see cref="Indexing.GitTracking.FromJson"/>, for the reason <see cref="GitOptions"/>
    /// is. Written once per pass after an inventory that answered; a read of it that fails
    /// leaves the last record, and the sweep leaves it alone, as for the newest commit.
    /// </summary>
    public string? GitTracking { get; set; }

    public DateTime CreatedUtc { get; set; }

    public List<IndexedFile> Files { get; set; } = [];
}

/// <summary>The settings of a <see cref="SourceKind.Selection"/> source: what belongs in it and the rules that decide.</summary>
public sealed class SelectionSettings
{
    public required string SourceId { get; set; }
    public Source? Source { get; set; }

    /// <summary>What belongs in the corpus, in words. Orders the documents for a reviewer and suggests ones no rule matches.</summary>
    public string Criteria { get; set; } = string.Empty;

    /// <summary>JSON, read and written through <see cref="Selection.SelectionRules"/>.</summary>
    public string Rules { get; set; } = "[]";

    /// <summary>
    /// Raised when the rules or the criteria change, separately, because each makes a different set of decisions out
    /// of date. Recorded on every decision.
    /// </summary>
    public int RulesVersion { get; set; } = 1;
    public int CriteriaVersion { get; set; } = 1;

    public List<SelectionInput> Inputs { get; set; } = [];
}

/// <summary>A corpus whose documents a selection chooses from.</summary>
public sealed class SelectionInput
{
    public required string SourceId { get; set; }
    public SelectionSettings? Settings { get; set; }
    public required string CorpusId { get; set; }
    public Corpus? Corpus { get; set; }
}

/// <summary>
/// One entry of a selection's record: what was decided about one document, by whom and why. Entries are added and never
/// changed or removed while the selection exists. Read and written through <see cref="Selection.SelectionRecord"/>,
/// which says which entry counts.
///
/// Keyed by the document's path and not by a file row, because the index removes the row of a document that is left out
/// or gone and the record has to outlive it.
/// </summary>
public sealed class SelectionDecision
{
    /// <summary>Assigned by the database, in the order entries are added.</summary>
    public long Sequence { get; set; }

    public required string SourceId { get; set; }

    /// <summary>The path in the workspace, with forward slashes.</summary>
    public required string Path { get; set; }

    /// <summary>SHA-256 of the file's bytes as an input last read them, or null when none has.</summary>
    public string? Sha256 { get; set; }

    /// <summary>Null when a reviewer withdraws their verdict, which leaves the document to the rules.</summary>
    public Selection.Verdict? Verdict { get; set; }

    /// <summary>One of <see cref="Selection.DecisionMethods"/>.</summary>
    public required string Method { get; set; }

    /// <summary>The id of the key that decided, "admin-session" for a person signed in to the UI, or null for a rule.</summary>
    public string? ActorId { get; set; }
    public string? ActorName { get; set; }

    public int RulesVersion { get; set; }
    public int CriteriaVersion { get; set; }

    /// <summary>
    /// For a rule's verdict, what it was worked out from: the content, the rules and the inputs holding the document.
    /// While that is unchanged the rules are not run on the document again.
    /// </summary>
    public string? EvaluatedFor { get; set; }

    /// <summary>
    /// For a rule's verdict, the position of the rule from 1 in the rules of <see cref="RulesVersion"/>. Null when no
    /// rule matched.
    /// </summary>
    public int? Rule { get; set; }

    /// <summary>Why, in the words of whoever decided. Null for a rule's verdict.</summary>
    public string? Reason { get; set; }
    public DateTime DecidedUtc { get; set; }
}

/// <summary>
/// How close one document of a selection's inputs is in meaning to the selection's description. Worked out and read by
/// <see cref="Selection.SelectionCloseness"/>. It orders documents for the people who review them and decides nothing.
/// </summary>
public sealed class SelectionDocumentCloseness
{
    public required string SourceId { get; set; }

    /// <summary>The path in the workspace, with forward slashes.</summary>
    public required string Path { get; set; }

    /// <summary>
    /// What <see cref="Vector"/> was made from: the document's content and the model with its template. While that is
    /// unchanged the document is not embedded again.
    /// </summary>
    public required string MadeFrom { get; set; }

    /// <summary>The title and the start of the document, embedded. Little-endian float32. Kept so a new topic embeds only itself.</summary>
    public required byte[] Vector { get; set; }

    /// <summary>The cosine similarity to the topic of <see cref="CriteriaVersion"/>. 0, and not read, while there is no topic.</summary>
    public double Score { get; set; }
    public int CriteriaVersion { get; set; }
}

/// <summary>
/// Persisted by name, so these numbers are free to change, but the order matters:
/// Pending must be the zero value. It used to be Indexed, which meant a file was born
/// claiming to be indexed and the library listed freshly uploaded documents as
/// "indexed, 0 chunks". Defaulting to the pessimistic state makes a missed
/// assignment show up as work outstanding rather than as work falsely complete.
/// </summary>
public enum FileStatus { Pending = 0, Indexed = 1, Skipped = 2, Failed = 3, Empty = 4 }

public sealed class IndexedFile
{
    public required string Id { get; set; }
    public required string SourceId { get; set; }
    public Source? Source { get; set; }

    /// <summary>Forward slashes, always, relative to the source root. Never absolute.</summary>
    public required string RelativePath { get; set; }

    /// <summary>
    /// Set for upload-sourced files: the content-addressed blob this is an attachment
    /// of. Several corpora can point at the same blob and chunk it differently; that is
    /// the whole point of keeping bytes and chunking apart.
    /// </summary>
    public string? BlobSha256 { get; set; }
    public Blob? Blob { get; set; }

    public long SizeBytes { get; set; }
    public string? MediaType { get; set; }
    public string? Language { get; set; }
    public int ExtractedChars { get; set; }

    /// <summary>
    /// Indexing state, one row per chunk set. It used to live on this entity, which
    /// implicitly asserted that a file has one chunking, true only while a corpus had one
    /// configuration. A hash, a chunk count and a status are properties of a file *as cut
    /// by a particular set*, not of the attachment.
    /// </summary>
    public List<FileChunkState> ChunkStates { get; set; } = [];
}

/// <summary>
/// One file as seen by one chunk set: whether it is indexed, under what fingerprint, and
/// into how many chunks. The same document in the same corpus can be freshly indexed in
/// one set and still pending in another.
/// </summary>
public sealed class FileChunkState
{
    public required string FileId { get; set; }
    public IndexedFile? File { get; set; }
    public required string ChunkSetId { get; set; }
    public ChunkSet? ChunkSet { get; set; }

    /// <summary>
    /// The chunking fingerprint. Null until this set has indexed this file successfully,
    /// which is what makes a failure retry rather than be skipped as up to date.
    /// </summary>
    public string? ContentHash { get; set; }

    /// <summary>
    /// SHA-256 of the file's BYTES as this set last read them: the key into
    /// <see cref="FileText"/>, and so the only way to reach a workspace document whole.
    /// Null for uploads, where <see cref="IndexedFile.BlobSha256"/> already serves that.
    ///
    /// Per set rather than on the attachment, because a job can target one set while the
    /// others keep serving. A file-wide hash written by that job would point a reader for
    /// a still-old set at the new document, and the line numbers on that set's hits
    /// address the old one.
    /// </summary>
    public string? SourceSha256 { get; set; }

    /// <summary>
    /// What this row is settled for: a hash of the file's size and modified time as the walk
    /// saw them, and of everything that decides what is indexed from it (the chunking
    /// fingerprint, which carries the extractor and chunker versions). When the walk finds a
    /// file with the same key, nothing about it can have changed, and it is not read again.
    ///
    /// Written only where an outcome is final for that key: indexed, empty, or a failure
    /// that reading the same bytes again would repeat. Never for a failure that may not
    /// recur, such as an embedding service that was down or a mount that blinked.
    /// <c>Indexed</c>, <c>Empty</c> and <c>Failed</c> are told apart by <see cref="Status"/>
    /// and not here: a settled row is not looked at again whichever it is.
    ///
    /// Cleared by every pass that touches the row (<c>CorpusIndexer.Track</c>) and set again
    /// by the ones that settle it, so a branch that forgets to settle only costs a read.
    /// Null for uploads and commits, whose own keys are known without reading anything.
    /// </summary>
    public string? SettledFor { get; set; }

    public int ChunkCount { get; set; }
    public FileStatus Status { get; set; }

    /// <summary>Why, in words. The thing the UI shows for skipped/failed/empty.</summary>
    public string? StatusDetail { get; set; }

    public DateTime? IndexedUtc { get; set; }
}

/// <summary>
/// An uploaded document's bytes, content-addressed. Two uploads of the same file are
/// one blob, and the blob carries no name: the same PDF can be attached to different
/// corpora under different names, so the name belongs to the attachment.
/// </summary>
public sealed class Blob
{
    public required string Sha256 { get; set; }
    public long SizeBytes { get; set; }
    public string? MediaType { get; set; }

    /// <summary>The name it was first uploaded under. Display only; the attachment owns the real name.</summary>
    public string? OriginalFileName { get; set; }

    public DateTime CreatedUtc { get; set; }

    public BlobText? Text { get; set; }
}

/// <summary>
/// Extracted text for a WORKSPACE file, cached against the bytes it came from.
///
/// <see cref="BlobText"/> does this for uploads, and is why "changing a chunk size never
/// re-opens the file" is true of them. A workspace file had no equivalent: the indexer
/// extracted on every pass and discarded the text after chunking, so a refresh over an
/// unchanged tree still re-opened and re-parsed every PDF, and a re-chunk paid the whole
/// extraction cost again. One intact 84 MB PDF in this corpus costs 13.4s of that.
///
/// Keyed on a hash of the FILE'S BYTES rather than of the extracted text, because the key
/// has to be computable without doing the work it exists to avoid. Hashing bytes is one
/// sequential read; extracting is seconds. Two corpora indexing the same file share a row.
///
/// It is also the only place a workspace document exists whole. Chunks carry their own
/// text, so without this the content survives only as pieces, which is what forces a chunk
/// to be the unit a caller reads rather than merely the unit a search finds. See D-31.
/// </summary>
public sealed class FileText
{
    /// <summary>SHA-256 of the file's bytes, not of the text extracted from them.</summary>
    public required string Sha256 { get; set; }

    /// <summary>
    /// Which extractor produced this, and part of the key with the hash. The extractor
    /// is chosen by extension, so identical bytes reached through two extensions are two
    /// different parses; keyed on the bytes alone, an EPUB copied to a <c>.docx</c> name
    /// would be handed the EPUB's text and recorded as indexed.
    /// </summary>
    public required string Extractor { get; set; }

    public required string Text { get; set; }

    /// <summary>JSON array of extraction units: page, slide or chapter offsets.</summary>
    public string? UnitsJson { get; set; }

    public string? Title { get; set; }
    public int ExtractedChars { get; set; }

    /// <summary>
    /// <c>ExtractorVersions.Current</c> when this text was produced. Anything OLDER is
    /// re-extracted rather than trusted, which is what lets an extractor fix reach files
    /// indexed before it. Anything newer is kept: it was produced by a later build of
    /// this code, and a rollback overwriting it would make the two versions take turns
    /// re-extracting the same library.
    /// </summary>
    public int ExtractorVersion { get; set; }

    public DateTime ExtractedUtc { get; set; }

    /// <summary>Set when the format was readable but yielded nothing, such as a scanned PDF.</summary>
    public string? EmptyReason { get; set; }
}

/// <summary>
/// Extracted text for a blob, cached. This is what makes re-chunking cheap and what
/// lets the SAME document be chunked differently per corpus.
///
/// Extraction is deterministic in the bytes and expensive: a 437-page PDF costs about
/// 1.5 s of layout analysis. Chunking is cheap and corpus-specific. Splitting them means
/// changing a corpus's chunk size, or attaching a document to a second corpus with
/// different settings, re-chunks and re-embeds without ever re-opening the PDF.
/// </summary>
public sealed class BlobText
{
    public required string Sha256 { get; set; }
    public Blob? Blob { get; set; }

    public required string Text { get; set; }

    /// <summary>JSON array of extraction units: page, slide or chapter offsets for provenance.</summary>
    public string? UnitsJson { get; set; }

    public string? Title { get; set; }
    public int ExtractedChars { get; set; }

    /// <summary>Which extractor produced this.</summary>
    public required string Extractor { get; set; }

    /// <summary>
    /// <c>ExtractorVersions.Current</c> when this text was produced. Anything older is
    /// re-extracted on next use, which is what makes an extractor fix reach documents
    /// that were ingested before it.
    /// </summary>
    public int ExtractorVersion { get; set; }

    public DateTime ExtractedUtc { get; set; }

    /// <summary>Set when the format was readable but yielded nothing, such as a scanned PDF.</summary>
    public string? EmptyReason { get; set; }
}

/// <summary>
/// A saved task-template override for one embedding model.
///
/// Rows, not constants, because models are added at RUNTIME through the UI. A build that
/// hard-coded the framing for the models it knew about would give every model pulled
/// afterwards incorrect framing, and incorrect framing does not fail; it retrieves
/// badly. See <c>IModelProfiles</c> for the resolution order.
/// </summary>
public sealed class EmbeddingModelProfile
{
    public required string Provider { get; set; }
    public required string Model { get; set; }

    /// <summary>Template for indexed text. Contains <c>{text}</c>, and <c>{title}</c> where the model takes a title.</summary>
    public required string DocumentTemplate { get; set; }

    /// <summary>Template for search queries. Contains <c>{text}</c>.</summary>
    public required string QueryTemplate { get; set; }

    /// <summary>Why these values, in the operator's words. Free text.</summary>
    public string? Notes { get; set; }

    public DateTime CreatedUtc { get; set; }

    /// <summary>
    /// When a template last changed. A save of the same templates, with or without new notes, leaves it as it was
    /// (<c>ModelFraming.UnchangedSinceAsync</c> reads it).
    /// </summary>
    public DateTime UpdatedUtc { get; set; }
}

/// <summary>
/// What a probe measured about a model, kept so it does not have to be measured again.
/// </summary>
/// <remarks>
/// Intentionally not on <see cref="EmbeddingModelProfile"/>. That row is a choice, the
/// task framing someone configured, and it resolves ahead of the built-in defaults, so
/// writing one to hold a measurement would override the framing as well. A measurement is
/// a fact about the model; a profile is a decision about how to use it.
///
/// Every field is nullable because a probe can be interrupted and a provider can decline
/// to answer. Absent means "not measured", which is different from zero and must stay
/// different.
/// </remarks>
public sealed class EmbeddingModelMeasurement
{
    public required string Provider { get; set; }
    public required string Model { get; set; }

    public int Dimensions { get; set; }

    /// <summary>Longest input whose tail still moves the vector. Null = no limit found.</summary>
    public int? MaxInputChars { get; set; }

    /// <summary>True when over-long input returns a vector instead of an error.</summary>
    public bool TruncatesSilently { get; set; }

    public int RecommendedChunkChars { get; set; }
    public int RecommendedChunkTokens { get; set; }

    /// <summary>Measured with the model's own tokenizer. Null when the provider is silent.</summary>
    public double? CharsPerToken { get; set; }

    /// <summary>
    /// How many tokens the model reads in one go, counted with its own tokenizer. A chunk
    /// budget above this is a budget whose tail is embedded by nothing.
    ///
    /// Null when the provider reports no token counts, in which case there is no ceiling
    /// to clamp to and the configured size stands.
    /// </summary>
    public int? ContextTokens { get; set; }

    public DateTime MeasuredUtc { get; set; }
}

/// <summary>
/// Persisted by NAME, so the numbers are free to change.
///
/// <c>Rebuild</c> is a full pass targeting ONE chunk set: the backfill that builds a
/// replacement while the live set keeps serving. It behaves like <c>Full</c> and is named
/// separately so the jobs list can tell "backfilling a new set" from "re-indexing
/// everything", which are different reasons for a corpus to be busy.
///
/// A <c>Delete</c> kind existed and was never read or written: deletes are synchronous,
/// because a delete that is queued behind an hour of indexing is a delete that has not
/// happened.
/// </summary>
public enum JobKind { Full = 0, Refresh = 1, Rebuild = 2 }

public enum JobState { Queued = 0, Running = 1, Succeeded = 2, Failed = 3, Degraded = 4, Cancelled = 5 }

public sealed class IndexJob
{
    public required string Id { get; set; }
    public required string CorpusId { get; set; }
    public Corpus? Corpus { get; set; }

    /// <summary>
    /// The one chunk set this job targets, or null for every set in the corpus. Naming a
    /// set is what lets a new one be backfilled while the live set keeps serving search.
    /// </summary>
    public string? ChunkSetId { get; set; }
    public ChunkSet? ChunkSet { get; set; }

    public JobKind Kind { get; set; }
    public JobState State { get; set; }

    /// <summary>discover | extract | embed | upsert | reconcile</summary>
    public string? Phase { get; set; }

    public int FilesTotal { get; set; }
    public int FilesDone { get; set; }
    public int FilesSkipped { get; set; }
    public int FilesFailed { get; set; }
    public int ChunksWritten { get; set; }
    public string? Error { get; set; }

    /// <summary>
    /// When the job was queued. Never null, which is the point: ordering on StartedUtc
    /// put every job that never started -- including ones that FAILED before starting --
    /// permanently at the top of the list, above whatever is actually running.
    /// </summary>
    public DateTime QueuedUtc { get; set; }

    public DateTime? StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
}

public enum ProposalKind { Source = 0, ChunkSet = 1, Document = 2, Corpus = 3 }

public enum ProposalStatus { Pending = 0, Approved = 1, Rejected = 2, Failed = 3 }

/// <summary>
/// A removal an agent has asked for and a person has yet to decide, or the record of how it
/// was decided. Approving it runs the code the admin's DELETE endpoint runs; nothing here
/// removes anything by itself (docs/decisions.md D-39).
///
/// Deliberately without foreign keys, like <see cref="FileText"/>: it is a record of what was
/// asked, and it has to outlive the key that asked, the corpus it names and the thing it
/// names. The names are copied in for the same reason, so a row reads correctly after any of
/// them is renamed, revoked or gone. The target is held by id, so a source or corpus recreated
/// under the same name is never the thing that gets removed.
///
/// There is no running state. Approving removes the target and sets <see cref="Status"/> in one
/// save, so a crash leaves it pending and the next approval retries, and <see cref="Status"/> is
/// a concurrency token so two decisions cannot both be made.
/// </summary>
public sealed class Proposal
{
    public required string Id { get; set; }
    public DateTime CreatedUtc { get; set; }

    /// <summary>The key that asked: its id and, as it was then, its name.</summary>
    public required string TokenId { get; set; }
    public required string TokenName { get; set; }

    public required string CorpusId { get; set; }
    public required string CorpusName { get; set; }

    public ProposalKind Kind { get; set; }

    /// <summary>The id of the source, chunk set, file or corpus.</summary>
    public required string TargetId { get; set; }

    /// <summary>What the target was called when it was proposed: a folder, a set name, a path. Kept whole.</summary>
    public required string TargetLabel { get; set; }

    /// <summary>The agent's own words, one line. Shown as text, and never used to describe the change.</summary>
    public required string Reason { get; set; }

    public ProposalStatus Status { get; set; }
    public DateTime? DecidedUtc { get; set; }

    /// <summary>Why a proposal failed: what was no longer there when it was approved.</summary>
    public string? Error { get; set; }
}

public enum ConfigRequestKind { CreateCorpus = 0, ChangeCorpus = 1, AddSource = 2, ChangeSource = 3 }

/// <summary>
/// A configuration change an agent has asked for and a person has yet to decide, or the record of how it was
/// decided (docs/decisions.md D-56). Kept apart from <see cref="Proposal"/>, whose kinds are removals.
///
/// What is stored is what the agent sent, with the folder and source kind in their canonical spelling and, for a
/// change, only the settings it would move. Approving runs it against the
/// corpus as it is then, under the rules an agent's direct change is held to, so a setting the request did not
/// name keeps whatever it has by that time.
///
/// Without foreign keys, as <see cref="Proposal"/> is, and with <see cref="Status"/> as its concurrency token.
/// </summary>
public sealed class ConfigRequest
{
    public required string Id { get; set; }
    public DateTime CreatedUtc { get; set; }

    /// <summary>The key that asked: its id and, as it was then, its name.</summary>
    public required string TokenId { get; set; }
    public required string TokenName { get; set; }

    public ConfigRequestKind Kind { get; set; }

    /// <summary>
    /// The corpus to change. For <see cref="ConfigRequestKind.CreateCorpus"/>, null until the request is approved
    /// and then the corpus it created.
    /// </summary>
    public string? CorpusId { get; set; }

    /// <summary>The corpus's name, or the name a new one would have.</summary>
    public required string CorpusName { get; set; }

    /// <summary>The source to change, for <see cref="ConfigRequestKind.ChangeSource"/>.</summary>
    public string? SourceId { get; set; }

    /// <summary>The tool's arguments, as JSON.</summary>
    public required string Arguments { get; set; }

    /// <summary>The agent's own words, one line. Shown as text, and never used to describe the change.</summary>
    public required string Reason { get; set; }

    public ProposalStatus Status { get; set; }
    public DateTime? DecidedUtc { get; set; }

    /// <summary>Why the request failed, or what did not finish after it was applied.</summary>
    public string? Error { get; set; }
}

/// <summary>Which interface a search came in by. <see cref="Other"/> is a caller that did not say, and reads as a defect in the log.</summary>
public enum SearchSurface { Other = 0, Api = 1, Mcp = 2, Context = 3 }

/// <summary>
/// One search that ran: who asked, where, what and how it went, written after the result is built.
/// A search that was refused before it ran (an unknown corpus, an empty scope) is not a row.
///
/// No foreign keys, for the reason <see cref="Proposal"/> has none: it records what was asked and has to
/// outlive the key and the corpora it names, so both are kept as the names they had then. The id is
/// assigned in arrival order and is what a page of the list continues from.
/// </summary>
public sealed class SearchLogRow
{
    public long Id { get; set; }
    public DateTime AtUtc { get; set; }

    public required string TokenId { get; set; }
    public required string TokenName { get; set; }

    public SearchSurface Surface { get; set; }

    /// <summary>The corpora searched, as the caller names them (<c>books</c> or <c>books:fine</c>), comma separated.</summary>
    public required string Corpora { get; set; }

    /// <summary>The mode that ran: keyword when a search asked for more and embeddings were unavailable (see <see cref="Degraded"/>).</summary>
    public required string Mode { get; set; }

    /// <summary>
    /// The query that ran, cut at <see cref="Search.SearchLog.MaxQueryChars"/> characters. Null when
    /// <c>DEXICON__SEARCHLOG__STOREQUERYTEXT</c> is off.
    /// </summary>
    public string? Query { get; set; }

    /// <summary>Length of the whole query in characters, kept when the text is not.</summary>
    public int QueryChars { get; set; }

    /// <summary>
    /// The limit and the filters of the search. Null on rows written before they were recorded, where it does not mean
    /// that the search had none.
    /// </summary>
    public Search.SearchLogFilters? Filters { get; set; }

    public int Hits { get; set; }

    /// <summary>
    /// The first hit's score, in the units of the mode that ran: a cosine for semantic, the fused value for
    /// hybrid, the sparse match for keyword. Null with no hits. Not comparable across modes.
    /// </summary>
    public float? TopScore { get; set; }

    public long TookMs { get; set; }
    public bool Degraded { get; set; }

    /// <summary>The result carried a note (a corpus still indexing, unavailable, or short).</summary>
    public bool Noted { get; set; }
}
