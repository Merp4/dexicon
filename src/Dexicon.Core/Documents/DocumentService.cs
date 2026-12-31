using System.Buffers;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dexicon.Core.Auth;
using Dexicon.Core.Catalog;
using Dexicon.Core.Configuration;
using Dexicon.Core.Extraction;
using Dexicon.Core.Indexing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Dexicon.Core.Documents;

public sealed record StoredDocument(
    string Sha256,
    long SizeBytes,
    string FileName,
    string? Title,
    int ExtractedChars,
    bool AlreadyExisted,
    string? EmptyReason);

/// <summary>
/// An attachment and the chunk sets it was given a state for: the sets the corpus had when the attachment
/// was saved, which are not always the ones the request resolved.
/// </summary>
public sealed record Attachment(IndexedFile File, IReadOnlyList<ChunkSet> Sets);

/// <summary>An uploaded document's file row as it was when a detach deleted it.</summary>
public sealed record DetachedFile(string SourceId, string RelativePath);

/// <summary>
/// Uploaded documents, stored once and chunked many times.
///
/// The separation that matters: BYTES are content-addressed and EXTRACTION is cached
/// against them, because both are deterministic and extraction is expensive. CHUNKING
/// is a property of the corpus, because it is cheap and it is the thing people actually
/// want to vary.
///
/// That gives three things for free:
///   - uploading the same PDF twice stores one blob and extracts once (two uploads at the same moment
///     each extract, and the one saved second keeps the other's text)
///   - attaching one document to two corpora with different chunk sizes produces two
///     independent chunk sets without re-opening the file
///   - changing a corpus's chunk settings re-chunks and re-embeds from cached text
///
/// See docs/04-ingestion.md.
/// </summary>
public sealed class DocumentService(
    CatalogDbContext db,
    IOptions<DexiconOptions> options,
    IndexingLimits limits,
    ILogger<DocumentService> log,
    DocumentExtraction? isolated = null)
{
    /// <summary>
    /// The stored files that an upload is using and has not yet saved a row for, with the number of uploads using
    /// each. <see cref="ReleaseAsync"/> leaves their bytes. Locked for every read and write.
    /// </summary>
    private static readonly Dictionary<string, int> InUse = new(StringComparer.Ordinal);

    /// <summary>Marks one stored file as in use by an upload until disposed.</summary>
    private sealed class UploadHold : IDisposable
    {
        private string? _path;

        public void Take(string path)
        {
            lock (InUse) InUse[path] = InUse.GetValueOrDefault(path) + 1;
            _path = path;
        }

        public void Dispose()
        {
            if (_path is not { } path) return;
            _path = null;
            lock (InUse)
            {
                if (--InUse[path] == 0) InUse.Remove(path);
            }
        }
    }

    private readonly StorageOptions _storage = options.Value.Storage;
    private readonly UploadOptions _upload = options.Value.Upload;
    private readonly IndexingOptions _indexing = options.Value.Indexing;

    /// <summary>
    /// Orders the writes to a corpus's attachment rows, which an attachment reads and then saves against.
    /// Held by:
    /// <list type="bullet">
    /// <item>an attachment, from its entry to its save: it checks that the corpus is still there, reads the
    /// corpus's sets, and looks for the upload source and the document's existing attachment, so two
    /// attachments cannot both find none (a corpus has one upload source and holds a blob once, and no
    /// unique index says so);</item>
    /// <item>a detach, for the lookup, the delete of the row and the release of the document
    /// (<see cref="DetachFileAsync"/>, <see cref="ReleaseAsync"/>), so an attachment that read the blob does not
    /// save a file row for one the release has since deleted;</item>
    /// <item>the removal of a source, a chunk set or a corpus, for the delete of its row
    /// (<see cref="HoldAttachmentsAsync"/>), because an attachment saves a file row that names a source and
    /// a chunk state that names each set, and a removal checks its target again under the lock; the removal of a
    /// source or a corpus also reads its documents and releases them there;</item>
    /// <item>the promotion of a chunk set to the default, which reads the sets and writes the flag, so that a
    /// removal cannot delete a set that has just become the default.</item>
    /// </list>
    /// Adding a source or a chunk set does not take it: their rows name a corpus, and the removal of that
    /// corpus at the same moment fails their save with a foreign-key error.
    ///
    /// Nothing holds it across a call to the vector store. One lock for all corpora, because each of these
    /// is a few queries and a save. Dexicon is one process owning its catalogue (D-01), so one lock is
    /// enough, and a second process writing the file is not covered, as for
    /// <c>CorpusConfiguration.Naming</c>.
    ///
    /// The indexer does not take it. A document detached while a pass runs is left out of the pass's saves
    /// (<c>CorpusIndexer.SaveWithoutVanishedFilesAsync</c>). The saves that insert chunk states, claim a
    /// document, flush after one and end the source also delete the vectors the pass wrote for it; the count
    /// reconcile and the save that records the job's outcome only leave it out, and a later pass of the same
    /// chunk set deletes its points.
    ///
    /// Lock order: <c>ProposalService</c> holds its decision lock and then takes this one inside the removal
    /// it runs. Nothing waits for another lock while holding this one: the refresh that a refused chunk set
    /// removal asks for is queued after the lock is released, and the queue's own lock is always the last one
    /// taken.
    /// </summary>
    private static readonly SemaphoreSlim Attaching = new(1, 1);

    /// <summary>The longest file name stored, in UTF-16 characters.</summary>
    public const int MaxFileNameLength = 260;

    /// <summary>
    /// Why <paramref name="fileName"/> cannot be stored as a file's path, or null when it can: it is
    /// blank, longer than <see cref="MaxFileNameLength"/>, or holds a control character (a line break
    /// among them, including U+2028 and U+2029) or a bidirectional override. A listing, a search hit and a log line show the name.
    /// The text does not repeat the name, because the upload endpoint reports it to whoever sent the
    /// file and the attach endpoint puts it in a problem detail.
    /// </summary>
    public static string? FileNameProblem(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return "A file name is required.";
        if (fileName.Length > MaxFileNameLength)
            return $"A file name is limited to {MaxFileNameLength} characters.";
        if (fileName.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029' || IsBidirectionalOverride(c)))
            return "A file name cannot hold a control character, such as a line break, or a bidirectional override.";

        return null;
    }

    /// <summary>
    /// The embedding and override characters U+202A to U+202E and the isolates U+2066 to U+2069, which
    /// reorder the text around them and so can make a name read as another in a listing. Other format
    /// characters stay allowed: U+200C and U+200D are part of Persian and of emoji sequences.
    /// </summary>
    private static bool IsBidirectionalOverride(char c) => c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069';

    /// <summary>
    /// Takes the lock attachments hold, for a writer that deletes a source, a chunk set or a corpus. Dispose
    /// it as soon as the catalogue delete is saved, and call nothing slow, such as the vector store, while
    /// holding it: every attachment and detach in the process waits for it.
    /// </summary>
    public static async Task<IDisposable> HoldAttachmentsAsync(CancellationToken ct = default)
    {
        await Attaching.WaitAsync(ct);
        return new AttachmentsHold();
    }

    private sealed class AttachmentsHold : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) Attaching.Release();
        }
    }

    /// <summary>Where a blob's bytes live: /data/blobs/ab/abcdef…, with two hex chars of fan-out.</summary>
    public string PathFor(string sha256) =>
        Path.Combine(_storage.BlobRoot, sha256[..2], sha256);

    /// <summary>
    /// Store bytes, extract text once, and return what happened. Does NOT attach the
    /// document to anything; attachment is a separate, per-corpus operation.
    /// </summary>
    public async Task<StoredDocument> StoreAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        // Before the bytes are read: a refused name costs the upload nothing. No paramName, as below.
        if (FileNameProblem(fileName) is { } problem) throw new ArgumentException(problem);

        // Buffer to a temp file rather than memory: a 200 MB upload should not be a
        // 200 MB allocation, and the hash is only known after the whole stream is read.
        Directory.CreateDirectory(_storage.BlobRoot);
        var temp = Path.Combine(_storage.BlobRoot, $".incoming-{Guid.NewGuid():N}");

        string sha;
        long size;
        // Held to the end of this method, past the save of the blob row.
        using var hold = new UploadHold();
        try
        {
            await using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             bufferSize: 81920, useAsync: true))
            {
                size = await CopyCappedAsync(content, fs, _upload.MaxFileBytes, fileName, ct);
            }

            // No paramName on either: the upload endpoint lists these messages for whoever sent the file.
            if (size == 0) throw new ArgumentException($"'{fileName}' is empty.");

            await using (var fs = File.OpenRead(temp))
                sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, ct));

            var final = PathFor(sha);
            Directory.CreateDirectory(Path.GetDirectoryName(final)!);

            // Before the move: a release that runs from here on leaves these bytes.
            hold.Take(final);

            // The move does not replace a file. Bytes that are stored already, from an earlier upload or one
            // that finished between this one's hash and its move, are the file this upload would have
            // written, so its copy is dropped. One path for both, so an upload of stored bytes reaches it.
            try
            {
                File.Move(temp, final);
            }
            catch (IOException) when (File.Exists(final))
            {
                File.Delete(temp);
            }
        }
        catch
        {
            if (File.Exists(temp)) File.Delete(temp);
            throw;
        }

        if (await ExistingAsync(sha, fileName, ct) is { } existing)
        {
            log.LogInformation("Upload '{File}' is an existing blob {Sha}; stored once, extraction reused",
                fileName, sha[..12]);
            return existing;
        }

        var blob = new Blob
        {
            Sha256 = sha,
            SizeBytes = size,
            MediaType = MediaTypeFor(fileName),
            OriginalFileName = fileName,
            CreatedUtc = DateTime.UtcNow,
        };

        // Extracted before either row is added to the context. A timeout, or another failure that is not
        // a verdict on the bytes, leaves nothing tracked, so the save of the next file's attachment, or
        // the one that queues the job, cannot write a blob that has no text. No document record is
        // created: the bytes stay in the blob store, which a concurrent upload of the same bytes may
        // be relying on, and a later upload of them extracts again.
        BlobText text;
        try
        {
            await limits.UploadExtractions.WaitAsync(ct);
            try
            {
                text = await ExtractAsync(sha, fileName, ct);
            }
            finally { limits.UploadExtractions.Release(); }
        }
        catch (ExtractionFailedException ex)
        {
            // The same bytes were uploaded at the same moment and the other upload saved its blob while
            // this one was extracting. This upload reports that blob and is not told to send the file again.
            // Not cancellable, as for the duplicate key below: the read only decides the reply. A lookup
            // that fails (a busy catalogue) is logged and the extraction failure stays the answer, so a
            // file's failure does not become the batch's.
            StoredDocument? saved = null;
            try
            {
                saved = await ExistingAsync(sha, fileName, CancellationToken.None);
            }
            catch (Exception lookup)
            {
                log.LogWarning(lookup,
                    "Looking for a blob of {Sha} saved by another upload failed after the extraction of uploaded '{File}' failed",
                    sha[..12], fileName);
            }

            if (saved is null)
            {
                log.LogWarning(ex, "Extraction of uploaded '{File}' {Outcome}; no document record was created",
                    fileName,
                    ex is ExtractionTimeoutException
                        ? $"did not finish within {_indexing.ExtractionTimeoutSeconds} s"
                        : "failed for a reason that is not a verdict on the file");
                throw;
            }

            log.LogInformation("Upload '{File}' of {Sha} was saved by another upload while this one failed to extract it",
                fileName, sha[..12]);
            return saved;
        }

        db.Blobs.Add(blob);
        db.BlobTexts.Add(text);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsDuplicateKey())
        {
            // The same bytes were uploaded at the same moment, and the other upload saved its blob
            // while this one was extracting: both had looked, found none, and gone on. The blob is
            // there and holds the same bytes, so this upload reports it as it would one that
            // arrived later, and the extraction it did is dropped. If no blob with this hash is
            // there, the duplicate was something else and stays an error, as does any other failure.
            db.Entry(blob).State = EntityState.Detached;
            db.Entry(text).State = EntityState.Detached;

            // Not cancellable: the other upload's blob is committed, and this read only decides the reply.
            if (await ExistingAsync(sha, fileName, CancellationToken.None) is not { } winner) throw;
            log.LogInformation("Upload '{File}' of {Sha} was saved by another upload first; its extraction is dropped",
                fileName, sha[..12]);
            return winner;
        }

        log.LogInformation("Stored '{File}' as {Sha} ({Size:N0} bytes, {Chars:N0} chars extracted)",
            fileName, sha[..12], size, text.ExtractedChars);

        return new StoredDocument(sha, size, fileName, text.Title, text.ExtractedChars,
            AlreadyExisted: false, text.EmptyReason);
    }

    /// <summary>The stored document for bytes already in the library, or null when they are not.</summary>
    private async Task<StoredDocument?> ExistingAsync(string sha, string fileName, CancellationToken ct)
    {
        var existing = await db.Blobs.Include(b => b.Text).FirstOrDefaultAsync(b => b.Sha256 == sha, ct);
        if (existing is null) return null;

        return new StoredDocument(sha, existing.SizeBytes, fileName, existing.Text?.Title,
            existing.Text?.ExtractedChars ?? 0, AlreadyExisted: true, existing.Text?.EmptyReason);
    }

    /// <summary>
    /// Copy to the destination and refuse anything over the cap WITHOUT reading past it.
    ///
    /// The check used to run on the finished file, which meant a 2 GB upload was written
    /// to /data in full and hashed before being told it was too big: the refusal was
    /// correct and the disk had already paid for it. Stopping one byte over the cap makes
    /// the limit a limit rather than a verdict.
    ///
    /// The message cannot name the file's real size for the same reason, since the rest of
    /// the stream is never read, so it names the cap and the setting that changes it, which
    /// is the actionable part.
    /// </summary>
    private static async Task<long> CopyCappedAsync(
        Stream source, Stream destination, long cap, string fileName, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                total += read;
                if (total > cap)
                    // No paramName: the endpoint reports this message to whoever uploaded
                    // the file, and "(Parameter 'source')" is the name of an argument they
                    // cannot see and did not pass.
                    throw new ArgumentException(
                        $"'{fileName}' is over the {cap:N0} byte upload limit " +
                        "(DEXICON__UPLOAD__MAXFILEBYTES).");

                await destination.WriteAsync(buffer.AsMemory(0, read), ct);
            }

            return total;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// The extractor for a file name, <see cref="ExtractorRegistry.For"/> unless a test replaces it:
    /// the registered extractors read a file in a few milliseconds and cannot be made slow.
    /// </summary>
    internal Func<string, ITextExtractor?> ExtractorFor { get; init; } = ExtractorRegistry.For;

    /// <param name="keepOnUnexpected">
    /// Whether a verdict made from an exception type that points at a fault in the extractor is thrown
    /// and not recorded. A stored document being extracted again has good cached text, which such a
    /// fault should not replace.
    /// </param>
    private async Task<BlobText> ExtractAsync(string sha, string fileName, CancellationToken ct,
        bool keepOnUnexpected = false)
    {
        var path = PathFor(sha);
        // By name, then for a shared extension (.jsonl) by the start of the stored file, as a workspace file is.
        var extractor = ExtractorFor(fileName)
            ?? ExtractorRegistry.For(fileName, path) as IContentGatedExtractor;
        DeadlineStream? deadline = null;

        try
        {
            ExtractedText extracted;
            if (extractor is null)
            {
                // Not a document format: treat as plain text, the same as a code file, and refuse binary
                // content by the walker's test. Decoded, an image or archive became a few dozen characters
                // of noise that was chunked, embedded and matched keyword searches. UTF-16 text has a NUL
                // in every other byte, so the test passes a file with a byte order mark. Only a
                // first extraction refuses: a stored document read again (keepOnUnexpected) keeps the text
                // it was stored with rather than being emptied by a rule newer than it.
                var raw = await File.ReadAllBytesAsync(path, ct);
                if (!keepOnUnexpected && Indexing.WorkspaceWalker.LooksBinary(raw))
                    throw new UnreadableDocumentException(
                        $"'{fileName}' is a binary file, so it cannot be read as text. Text files and PDF, DOCX, "
                        + "PPTX, EPUB and HTML documents can be read. "
                        + $"(It has a NUL byte in its first {Indexing.WorkspaceWalker.BinarySniffBytes:N0} bytes.)");
                extracted = new ExtractedText(TextFileEncoding.Decode(raw), []);
            }
            else if (isolated is not null && DocumentExtraction.Isolates(extractor))
            {
                extracted = await isolated.ExtractAsync(
                    extractor, path, sha, fileName, _indexing.ExtractionTimeoutSeconds, ct);
            }
            else
            {
                await using var stream = File.OpenRead(path);

                // The deadline the indexing path puts on a workspace file (ExtractedTextCache.ParseAsync):
                // without it a file that keeps reading holds the request, and the files after it in an
                // upload, for as long as it takes. 0 disables it, as there.
                var timeoutSeconds = _indexing.ExtractionTimeoutSeconds;
                if (timeoutSeconds > 0)
                {
                    deadline = new DeadlineStream(stream, TimeSpan.FromSeconds(timeoutSeconds), fileName);
                    extracted = extractor.Extract(deadline, fileName);

                    // An extractor that caught the timeout and went on has read part of the file.
                    if (deadline.Expired) throw deadline.TimedOut();
                }
                else
                {
                    extracted = extractor.Extract(stream, fileName);
                }
            }

            // Whatever produced it. A repair that wrote the same NUL-bearing text back would
            // fail the length check again on the next read, and clear the chunk states again.
            extracted = extracted.WithoutNul();

            // "Produced no text" is not a failure, and saying WHY is the difference
            // between a user finding their scanned PDF in the UI and concluding the
            // upload silently vanished.
            var emptyReason = extracted.Text.Trim().Length > 0
                ? null
                : extractor is PdfTextExtractor
                    ? "no text layer (probably a scanned PDF), and OCR is not supported"
                    : "no extractable text content";

            return new BlobText
            {
                Sha256 = sha,
                Text = extracted.Text,
                UnitsJson = extracted.Units.Count > 0 ? JsonSerializer.Serialize(extracted.Units) : null,
                Title = extracted.Title,
                ExtractedChars = extracted.Text.Length,
                Extractor = extractor?.GetType().Name ?? "PlainText",
                ExtractorVersion = ExtractorVersions.Current,
                ExtractedUtc = DateTime.UtcNow,
                EmptyReason = emptyReason,
            };
        }
        // A timeout says how busy the host was when it ran, not what is in the document, so it is not
        // recorded as the blob's text: a row at the current extractor version is never extracted
        // again, and the same bytes uploaded again would reuse it. It reaches the caller, which
        // leaves what it has. An extractor may wrap the exception in its own, or fail with another one
        // after the deadline passed, so the deadline's own flag is read as well as the type.
        // A cancellation the caller asked for is theirs and passes. One raised after the budget ran out, by
        // the parse that the clock cancelled, is the timeout.
        catch (Exception ex) when ((ex is not OperationCanceledException || !ct.IsCancellationRequested)
                                   && (ex is ExtractionTimeoutException || deadline is { Expired: true }))
        {
            if (ex is ExtractionTimeoutException) throw;
            throw deadline!.TimedOut(ex);
        }
        // Whatever an extractor or the read of the blob throws is classified as the indexing path
        // classifies a parser's exception (ExtractionFailures.Of). Only the verdict on the bytes is
        // recorded: a file that is encrypted or corrupt reads the same way every time, so the row says
        // why it is empty. Every other failure (an I/O error, a refused permission, a shortage of
        // memory, a TimeoutException, or an extraction failure that wraps one of those) says how the
        // host was when it ran, so it reaches the caller as a timeout does and no row is written.
        // A cancellation the caller did not ask for is how a library reports a timeout of its own, so it
        // is a failure that is not a verdict on the file. One the caller asked for is theirs and
        // propagates.
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ExtractionFailedException(
                $"'{fileName}' could not be read." + ExtractionFailures.Detail("cause", ex.Message), ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var failure = ex as ExtractionFailedException
                ?? ExtractionFailures.Of($"'{fileName}' could not be read.", null, "cause", ex);
            if (failure is not UnreadableDocumentException { } verdict
                || (keepOnUnexpected && verdict.Unexpected))
            {
                if (ReferenceEquals(failure, ex)) throw;
                throw failure;
            }

            // Recorded rather than thrown away: the blob exists, so the UI can show it
            // as failed with a reason instead of the upload appearing to have worked.
            log.LogWarning(failure, "Extraction failed for uploaded '{File}'", fileName);
            return new BlobText
            {
                Sha256 = sha,
                Text = string.Empty,
                ExtractedChars = 0,
                Extractor = extractor?.GetType().Name ?? "PlainText",
                ExtractorVersion = ExtractorVersions.Current,
                ExtractedUtc = DateTime.UtcNow,
                EmptyReason = failure.Message,
            };
        }
    }

    /// <summary>
    /// Attach a stored document to a corpus. The SAME blob may be attached to any number
    /// of corpora; each chunks it with its own settings, producing independent chunk
    /// sets that never see each other.
    /// </summary>
    /// <exception cref="NameTakenException">
    /// The bytes are already attached to the corpus under another name, and the name asked for is another
    /// document's.
    /// </exception>
    /// <exception cref="DocumentGoneException">
    /// No blob has the hash: the last corpus that held the document detached it, which deletes it.
    /// </exception>
    /// <exception cref="ReplaceNotAllowedException">
    /// Another document of the corpus has the name, with different content, and <paramref name="mayReplace"/>
    /// is false. Nothing is changed.
    /// </exception>
    /// <param name="mayReplace">
    /// Whether the caller may take a document out of the corpus by sending different content under its name,
    /// which takes the <c>destroy</c> scope. Left out, it may not.
    /// </param>
    public async Task<IndexedFile> AttachAsync(Corpus corpus, string sha256, string fileName,
        bool mayReplace, CancellationToken ct = default) =>
        (await AttachWithSetsAsync(corpus, sha256, fileName, mayReplace, ct)).File;

    /// <summary>Attach without replacing: a name another document holds is refused.</summary>
    /// <exception cref="ReplaceNotAllowedException">As the overload that takes <c>mayReplace</c>.</exception>
    public Task<IndexedFile> AttachAsync(Corpus corpus, string sha256, string fileName,
        CancellationToken ct = default) =>
        AttachAsync(corpus, sha256, fileName, mayReplace: false, ct);

    /// <summary><see cref="AttachAsync"/>, answering also with the chunk sets the attachment was given states for.</summary>
    /// <exception cref="NameTakenException">As <see cref="AttachAsync"/>.</exception>
    /// <exception cref="DocumentGoneException">As <see cref="AttachAsync"/>.</exception>
    /// <exception cref="ReplaceNotAllowedException">As <see cref="AttachAsync"/>.</exception>
    public async Task<Attachment> AttachWithSetsAsync(Corpus corpus, string sha256, string fileName,
        bool mayReplace, CancellationToken ct = default)
    {
        // As StoreAsync: no paramName, so the message reads the same to whoever is told it.
        if (FileNameProblem(fileName) is { } problem) throw new ArgumentException(problem);

        await Attaching.WaitAsync(ct);
        try { return await AttachHeldAsync(corpus, sha256, fileName, mayReplace, ct); }
        finally { Attaching.Release(); }
    }

    private async Task<Attachment> AttachHeldAsync(Corpus corpus, string sha256, string fileName,
        bool mayReplace, CancellationToken ct)
    {
        // The request resolved the corpus before it waited for the lock, and a removal that held the lock
        // meanwhile can have deleted it. The upload source and the file are looked up below, under the lock.
        // The caller answers this as it answers a corpus that was not there to begin with.
        if (!await db.Corpora.AsNoTracking().AnyAsync(c => c.Id == corpus.Id, ct))
            throw new ScopeResolutionException(
                $"Corpus '{corpus.Name}' was removed while this request waited.", []);

        var blob = await db.Blobs.FirstOrDefaultAsync(b => b.Sha256 == sha256, ct)
            ?? throw new DocumentGoneException(
                "The document was deleted while it waited to be attached, because the last corpus that held it detached it. "
                + "Upload it again.");

        // Needed to give the new attachment a state row per set. Read here, under the lock, and not from
        // corpus.ChunkSets: a corpus resolved with its sets included holds them as they were when the request
        // was resolved, which is as old as the request for the later files of an upload.
        var sets = await db.ChunkSets.AsNoTracking().Where(s => s.CorpusId == corpus.Id).ToListAsync(ct);

        var source = await UploadSourceFor(corpus, ct);

        // ONE BLOB, ONE ATTACHMENT PER CORPUS. Look up by blob first, not by name.
        //
        // Matching on name alone let the same document attach twice to one corpus under
        // two spellings, observed when the same PDF was uploaded once with a mangled
        // filename and once correctly. Two attachments of identical bytes means the
        // content is chunked and embedded twice, and every search over that corpus
        // returns each hit twice. A rename is a rename, not a second document.
        var byBlob = await db.Files.FirstOrDefaultAsync(
            f => f.SourceId == source.Id && f.BlobSha256 == sha256, ct);

        if (byBlob is not null)
        {
            if (!string.Equals(byBlob.RelativePath, fileName, StringComparison.Ordinal))
            {
                // These bytes are attached here already, under another name. Moving them to a name another
                // document holds would replace that document too, and a path is unique within a source, so
                // the rename is refused. Bytes that are not attached yet replace the document of that name,
                // below.
                if (await db.Files.AnyAsync(f => f.SourceId == source.Id && f.RelativePath == fileName, ct))
                    throw new NameTakenException(
                        $"'{fileName}' is the name of another document in this corpus. These bytes are already "
                        + $"attached to it as '{byBlob.RelativePath}'; use another name, or detach one of the two first.");

                // Renaming invalidates the old chunks, which are keyed by file_path.
                // Cleared here; the caller's reindex writes them back under the new name.
                byBlob.RelativePath = fileName;
                await InvalidateAsync(byBlob.Id, ct);
            }
            byBlob.SizeBytes = blob.SizeBytes;
            await db.SaveChangesAsync(ct);
            return new Attachment(byBlob, sets);
        }

        var existing = await db.Files.FirstOrDefaultAsync(
            f => f.SourceId == source.Id && f.RelativePath == fileName, ct);

        if (existing is not null)
        {
            // Same name, different bytes: a replacement. The fingerprint changes, so
            // the incremental pass sees it as changed and re-chunks it.
            //
            // Judged here, under the lock, so that a name taken after the request began is judged too. Every
            // replacement is judged, not only one that would delete the old bytes: whether another corpus
            // holds them is not something a refusal may tell a key that cannot reach that corpus.
            if (!mayReplace) throw new ReplaceNotAllowedException(fileName);

            var replaced = existing.BlobSha256;
            existing.BlobSha256 = sha256;
            existing.SizeBytes = blob.SizeBytes;
            await InvalidateAsync(existing.Id, ct);
            await db.SaveChangesAsync(ct);

            // The bytes it replaced are held by no corpus unless another one has them.
            if (replaced is not null && replaced != sha256) await ReleaseAsync(db, _storage.BlobRoot, [replaced], log);
            return new Attachment(existing, sets);
        }

        var file = new IndexedFile
        {
            Id = Ulid.NewUlid().ToString(),
            SourceId = source.Id,
            RelativePath = fileName,
            BlobSha256 = sha256,
            SizeBytes = blob.SizeBytes,
            MediaType = blob.MediaType,
        };

        db.Files.Add(file);

        // A row per chunk set, all Pending: a new attachment is outstanding work for
        // every way this corpus cuts its content, not just the default one.
        foreach (var set in sets)
        {
            db.FileChunkStates.Add(new FileChunkState
            {
                FileId = file.Id,
                ChunkSetId = set.Id,
                Status = FileStatus.Pending,
            });
        }

        await db.SaveChangesAsync(ct);
        return new Attachment(file, sets);
    }

    /// <summary>
    /// Stop tracking changes that were not saved. After a save that was cancelled or failed the context
    /// still holds what that save was going to write, and the next save, from anything sharing the
    /// context, would write it. Called when the caller goes on to a save of its own after the failed step.
    /// </summary>
    public void DiscardUnsavedChanges() => db.ChangeTracker.Clear();

    /// <summary>
    /// Mark a file as needing re-indexing in EVERY chunk set. A rename invalidates chunks
    /// keyed by file path, and replaced bytes invalidate the chunks themselves, in both
    /// cases for all sets at once, because they all read the same attachment.
    /// </summary>
    private async Task InvalidateAsync(string fileId, CancellationToken ct)
    {
        var states = await db.FileChunkStates.Where(s => s.FileId == fileId).ToListAsync(ct);
        foreach (var state in states)
        {
            state.ContentHash = null;
            state.Status = FileStatus.Pending;
            state.StatusDetail = null;
        }
    }

    /// <summary>
    /// Every corpus gets at most one upload source, created on first attachment. A new one is added
    /// to the context and saved with the attachment it was made for: saved on its own, a cancel
    /// before the attachment's save left a source with nothing in it.
    /// </summary>
    private async Task<Source> UploadSourceFor(Corpus corpus, CancellationToken ct)
    {
        var source = await db.Sources.FirstOrDefaultAsync(
            s => s.CorpusId == corpus.Id && s.Kind == SourceKind.Upload, ct);

        if (source is not null) return source;

        source = new Source
        {
            Id = Ulid.NewUlid().ToString(),
            CorpusId = corpus.Id,
            Kind = SourceKind.Upload,
            UseGitignore = false,
            MaxFileBytes = int.MaxValue,
            CreatedUtc = DateTime.UtcNow,
        };
        db.Sources.Add(source);
        return source;
    }

    /// <summary>
    /// Deletes the stored documents among <paramref name="shas"/> that no corpus holds: the blob row, its
    /// extracted text, which cascades from it, and the bytes under <paramref name="blobRoot"/>. A document is
    /// held while any file row points at it, and the delete is one statement that says so, so an attachment
    /// that saved first keeps the document and one that comes after finds none. Returns how many were
    /// deleted.
    ///
    /// Called when a file row goes (a detach, a replacement, the removal of an upload source or a corpus), and
    /// at startup for any that an earlier version left behind. A document is not kept for a later attachment:
    /// uploading the same bytes again stores and extracts them again.
    ///
    /// A file that cannot be deleted is logged and left. Nothing refers to it, and a later upload of the same
    /// bytes finds it in place and uses it. The same holds when the check for a blob stored again is refused.
    /// The sweep at the next start (<see cref="StrayBlobBytes"/>) deletes such a file. A catalogue that refuses the delete of the blob row (a locked or full
    /// database) is logged and the document is left: the caller's change has been saved by then, and the next
    /// start deletes the document.
    ///
    /// Takes no cancellation token. It runs after the rows that held the documents are gone, and a stop part
    /// way would leave documents that nothing lists.
    /// </summary>
    public static async Task<int> ReleaseAsync(
        CatalogDbContext db, string blobRoot, IEnumerable<string> shas, ILogger? log = null)
    {
        var deleted = 0;
        foreach (var sha in shas.Distinct(StringComparer.Ordinal))
        {
            if (sha.Length < 3) continue;

            int removed;
            try
            {
                removed = await db.Blobs
                    .Where(b => b.Sha256 == sha && !db.Files.Any(f => f.BlobSha256 == sha))
                    .ExecuteDeleteAsync(CancellationToken.None);
            }
            catch (DbException ex)
            {
                log?.LogWarning(ex, "Could not delete document {Sha} after its last attachment went; "
                                    + "the next start deletes it", sha[..12]);
                continue;
            }

            if (removed == 0) continue;
            deleted++;

            // The delete went straight to the catalogue. The context can still track the rows it read, and a
            // later upload of the same bytes in the same request adds a blob with the same key.
            foreach (var entry in db.ChangeTracker.Entries()
                         .Where(e => e.Entity is Blob b && b.Sha256 == sha || e.Entity is BlobText t && t.Sha256 == sha)
                         .ToList())
                entry.State = EntityState.Detached;

            // An upload of the same bytes stores no file when the bytes are in place (StoreAsync takes no lock),
            // and saves a new blob row. The bytes are then that blob's. One that has not saved its row yet holds
            // the file in InUse.
            bool stored;
            try
            {
                stored = await db.Blobs.AsNoTracking().AnyAsync(b => b.Sha256 == sha, CancellationToken.None);
            }
            catch (DbException ex)
            {
                log?.LogWarning(ex, "Could not check whether document {Sha} was stored again; its bytes are left", sha[..12]);
                continue;
            }

            if (stored) continue;

            var path = Path.Combine(blobRoot, sha[..2], sha);
            try
            {
                // Checked again under the lock an upload takes to hold a file: one can have saved its row and ended
                // its hold since the check above. With neither a hold nor a row the bytes belong to nobody, and an
                // upload that holds the file afterwards finds none and writes them again.
                lock (InUse)
                {
                    if (!InUse.ContainsKey(path) && !db.Blobs.AsNoTracking().Any(b => b.Sha256 == sha)) File.Delete(path);
                }
            }
            catch (DbException ex)
            {
                log?.LogWarning(ex, "Could not check whether document {Sha} was stored again; its bytes are left", sha[..12]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log?.LogWarning(ex, "Could not delete the bytes of document {Sha} after its last attachment went; "
                                    + "nothing refers to them", sha[..12]);
            }
        }

        return deleted;
    }

    /// <summary>
    /// Detach an uploaded document from one corpus, and delete it when no other corpus holds it
    /// (<see cref="ReleaseAsync"/>). A file a source read from a folder or a commit is not a document and is
    /// not detached.
    /// Answers with the file as it was when its row was deleted: an attachment can have renamed or replaced
    /// it since the caller last read it, and the name here is the one a pass may have written vectors
    /// under. Null when there was no such file.
    /// </summary>
    public async Task<DetachedFile?> DetachFileAsync(string corpusId, string fileId, CancellationToken ct = default)
    {
        // Under the lock attaching holds: an attachment that found this file and was about to rename or
        // replace it saved against a row the detach had deleted, and the save failed on it.
        await Attaching.WaitAsync(ct);
        try
        {
            var file = await db.Files.Include(f => f.Source)
                .FirstOrDefaultAsync(f => f.Id == fileId && f.Source!.CorpusId == corpusId
                                          && f.Source.Kind == SourceKind.Upload, ct);

            if (file is null) return null;

            // Read again outside the tracker. A caller that read this row earlier on the same context holds
            // it with the name it had then, and the query above returns that instance as it is.
            var current = await db.Files.AsNoTracking().Where(f => f.Id == fileId)
                .Select(f => new DetachedFile(f.SourceId, f.RelativePath)).SingleAsync(ct);

            var sha = file.BlobSha256;
            db.Files.Remove(file);
            await db.SaveChangesAsync(ct);

            if (sha is not null) await ReleaseAsync(db, _storage.BlobRoot, [sha], log);
            return current;
        }
        finally { Attaching.Release(); }
    }

    /// <summary><see cref="DetachFileAsync"/> for a caller that needs only whether a document was detached.</summary>
    internal async Task<bool> DetachAsync(string corpusId, string fileId, CancellationToken ct = default) =>
        await DetachFileAsync(corpusId, fileId, ct) is not null;

    public Task<BlobText?> TextFor(string sha256, CancellationToken ct = default) =>
        db.BlobTexts.AsNoTracking().FirstOrDefaultAsync(t => t.Sha256 == sha256, ct);

    /// <summary>
    /// The cached text for a blob, re-extracting first if it was produced by an older
    /// extractor or no longer reads back as long as it was written. Called on the indexing
    /// path, so an extractor fix reaches a library that was ingested before it without
    /// anyone re-uploading anything.
    ///
    /// A re-extraction that fails for a reason that is not a verdict on the bytes (a timeout, an I/O
    /// error, a refused permission, a shortage of memory, or an extraction failure that wraps one of
    /// those), or whose exception points at a fault in the extractor (such as a null reference, an invalid
    /// operation), leaves the row as it was and returns it, so a later pass tries again.
    ///
    /// Null when the blob has no text row, including when the document was deleted
    /// (<see cref="ReleaseAsync"/>) while it was being extracted again.
    /// </summary>
    /// <param name="failedThisPass">
    /// Hashes whose re-extraction has failed in this pass. The indexer calls this once per chunk set for
    /// every attachment, so a slow document would cost its whole time budget once per set. A hash that
    /// fails is added here, and one already here is not extracted again.
    /// </param>
    public async Task<BlobText?> CurrentTextFor(string sha256, string fileName,
        ISet<string>? failedThisPass = null, CancellationToken ct = default)
    {
        // Check the version alone before loading anything. Extracted text runs to
        // hundreds of thousands of characters, and the usual answer is "already current"
        // There is no reason to materialise and change-track a book to learn that.
        //
        // The length is screened the same way. SQLite counts code points and stops at a
        // U+0000, .NET counts UTF-16 units, so a shorter count here only says the row may be
        // damaged; the exact comparison is made on the loaded text below.
        var head = await db.BlobTexts.AsNoTracking()
            .Where(t => t.Sha256 == sha256)
            .Select(t => new { t.ExtractorVersion, Suspect = t.Text.Length < t.ExtractedChars })
            .FirstOrDefaultAsync(ct);

        if (head is null) return null;
        if (head.ExtractorVersion >= ExtractorVersions.Current && !head.Suspect) return await TextFor(sha256, ct);

        // Stale or suspect: this one is tracked, because it may be about to be rewritten.
        var cached = await db.BlobTexts.FirstAsync(t => t.Sha256 == sha256, ct);

        // The text of some PDFs holds U+0000, which SQLite ends a value at, so the row was
        // cut there while recording the length of the whole. Handing it out would index the
        // head of the document.
        var damaged = cached.Text.Length != cached.ExtractedChars;
        if (cached.ExtractorVersion >= ExtractorVersions.Current && !damaged) return cached;

        if (!File.Exists(PathFor(sha256)))
        {
            // The bytes are gone, so the old text is all there is. Better stale than none.
            log.LogWarning("Cannot re-extract {Sha}: the blob is missing, keeping v{Version} text",
                sha256[..12], cached.ExtractorVersion);
            return cached;
        }

        // Already failed in this pass, for another chunk set: the cost of a slow document is paid once.
        if (failedThisPass?.Contains(sha256) == true) return cached;

        BlobText fresh;
        try
        {
            // An indexing pass is what gets here, so it takes a permit of the indexing limit.
            await limits.Extractions.WaitAsync(ct);
            try { fresh = await ExtractAsync(sha256, fileName, ct, keepOnUnexpected: true); }
            finally { limits.Extractions.Release(); }
        }
        catch (ExtractionFailedException ex)
        {
            // A timeout, an I/O error, a refused permission, a shortage of memory or a failure that wraps
            // one of those says how the host was and not what the document holds, and a fault in the
            // extractor says nothing certain about bytes that read well before. The row stays as it was,
            // version included, so a later pass extracts again, and the caller carries on with the text it
            // had.
            failedThisPass?.Add(sha256);
            var outcome = ex switch
            {
                ExtractionTimeoutException => "timed out",
                UnreadableDocumentException { Unexpected: true } =>
                    $"hit an unexpected {(ex.GetBaseException() is ChildException child ? child.TypeName : ex.GetBaseException().GetType().Name)} in {ExtractorFor(fileName)?.GetType().Name ?? "the reader"}",
                _ => "failed",
            };
            log.LogWarning(ex,
                "Re-extraction of {File} ({Sha}) {Outcome}; keeping the cached v{Version} text and trying again on a later pass",
                fileName, sha256[..12], outcome, cached.ExtractorVersion);
            return cached;
        }

        // A pass cancelled while the extraction ran does not go on to rewrite the row. The extraction is
        // synchronous and takes no token, so this is the first point at which the token is looked at.
        ct.ThrowIfCancellationRequested();

        if (damaged)
        {
            log.LogWarning(
                "Cached text for {Sha} reads back {Read:N0} of the {Written:N0} characters stored with it; extracted again",
                sha256[..12], cached.Text.Length, cached.ExtractedChars);

            // A state chunked from this text before the repair is stamped with the plain fingerprint, which
            // the repaired text also has, so the skip check would pass it and the head of the document would
            // stay searchable. Cleared the way the indexer clears a file it is about to redo, in every set
            // that holds this blob, and in the same save as the text so a crash leaves neither half. Read
            // before the row is changed: a token cancelled during the read then leaves the tracked row as it
            // was, and the save that records the job's outcome does not write half of this. A pass that
            // chunks the damaged text from here on is stamped with a fingerprint that names the damage
            // (CorpusIndexer.TextKey), so it does not need this.
            var attached = await db.FileChunkStates
                .Where(s => s.File!.BlobSha256 == sha256).ToListAsync(ct);
            Rewrite(cached, fresh);
            foreach (var state in attached)
            {
                state.ContentHash = null;
                state.Status = FileStatus.Pending;
                state.StatusDetail = null;
            }
        }
        else
        {
            log.LogInformation(
                "Re-extracted {Sha} with extractor v{Version}: {Before:N0} -> {After:N0} chars",
                sha256[..12], ExtractorVersions.Current, cached.ExtractedChars, fresh.ExtractedChars);

            // A state chunked from the older text is stamped with a fingerprint that names its version
            // (CorpusIndexer.TextKey), which the rewritten row does not have, so each set chunks it again.
            Rewrite(cached, fresh);
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException) when (db.Entry(cached).State == EntityState.Modified)
        {
            // The text row is gone if the last corpus holding the document detached it while this extracted, and
            // ReleaseAsync deleted it. That is the document being gone and not a failure of the extraction, so
            // the caller is told there is no text, and the pass drops the file it read, which a detach leaves
            // without a row. Any other cause of the conflict is thrown.
            if (await db.Blobs.AsNoTracking().AnyAsync(b => b.Sha256 == sha256, ct)) throw;

            foreach (var entry in db.ChangeTracker.Entries().Where(e => e.Entity is BlobText t && t.Sha256 == sha256).ToList())
                entry.State = EntityState.Detached;
            return null;
        }

        return cached;
    }

    private static void Rewrite(BlobText row, BlobText fresh)
    {
        row.Text = fresh.Text;
        row.UnitsJson = fresh.UnitsJson;
        row.Title = fresh.Title;
        row.ExtractedChars = fresh.ExtractedChars;
        row.Extractor = fresh.Extractor;
        row.ExtractorVersion = fresh.ExtractorVersion;
        row.ExtractedUtc = fresh.ExtractedUtc;
        row.EmptyReason = fresh.EmptyReason;
    }

    public static IReadOnlyList<ExtractedUnit> UnitsFrom(BlobText? text) =>
        string.IsNullOrEmpty(text?.UnitsJson)
            ? []
            : JsonSerializer.Deserialize<List<ExtractedUnit>>(text.UnitsJson) ?? [];

    private static string MediaTypeFor(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ".epub" => "application/epub+zip",
        ".html" or ".htm" => "text/html",
        ".md" => "text/markdown",
        ".json" => "application/json",
        ".ipynb" => "application/x-ipynb+json",
        _ => "text/plain",
    };
}
