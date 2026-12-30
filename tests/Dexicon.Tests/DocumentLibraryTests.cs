using System.Security.Cryptography;
using System.Text;
using Dexicon.Core.Catalog;
using Dexicon.Core.Configuration;
using Dexicon.Core.Documents;
using Dexicon.Core.Embedding;
using Dexicon.Core.Indexing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Dexicon.Tests;

/// <summary>
/// The document library's load-bearing properties: bytes stored once, extraction cached
/// against them, and chunking owned by the corpus. See docs/04-ingestion.md.
/// </summary>
public sealed class DocumentLibraryTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private CatalogDbContext _db = null!;
    private IndexingLimits _limits = null!;
    private string _blobRoot = null!;
    private DocumentService _documents = null!;
    private string _dataPath = null!;

    public async ValueTask InitializeAsync()
    {
        _dataPath = Path.Combine(Path.GetTempPath(), $"dexicon-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataPath);

        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        _db = new CatalogDbContext(new DbContextOptionsBuilder<CatalogDbContext>()
            .UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();

        await _db.SaveChangesAsync();

        var options = Options.Create(new DexiconOptions { Storage = new StorageOptions { DataPath = _dataPath } });
        _limits = new IndexingLimits(options);
        _blobRoot = options.Value.Storage.BlobRoot;
        _documents = new DocumentService(_db, options, _limits, NullLogger<DocumentService>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
        try { Directory.Delete(_dataPath, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task AnUploadWaitsForASlotAndADetachMeanwhileLeavesItsBytes()
    {
        var ct = TestContext.Current.CancellationToken;
        const string content = "bytes that two people have";
        var sha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        var path = Path.Combine(_blobRoot, sha[..2], sha);

        // Every slot taken, so the upload stops after it has stored the bytes and before it reads them.
        var slots = new IndexingOptions().MaxConcurrentExtractions;
        for (var i = 0; i < slots; i++) await _limits.UploadExtractions.WaitAsync(ct);
        var upload = _documents.StoreAsync(TextStream(content), "a.md", ct);
        while (!File.Exists(path) && !upload.IsCompleted) await Task.Delay(10, ct);
        await Task.Delay(100, ct);
        upload.IsCompleted.ShouldBeFalse("no slot is free");

        // The last other copy is detached: its row goes, and the release looks for the bytes to delete.
        await using var other = new CatalogDbContext(new DbContextOptionsBuilder<CatalogDbContext>()
            .UseSqlite(_connection).Options);
        other.Blobs.Add(new Blob
        {
            Sha256 = sha,
            SizeBytes = content.Length,
            MediaType = "text/markdown",
            OriginalFileName = "a.md",
            CreatedUtc = DateTime.UtcNow
        });
        await other.SaveChangesAsync(ct);
        (await DocumentService.ReleaseAsync(other, _blobRoot, [sha])).ShouldBe(1);

        File.Exists(path).ShouldBeTrue("the upload is using the bytes");

        _limits.UploadExtractions.Release(slots);
        (await upload).Sha256.ShouldBe(sha);
        File.Exists(path).ShouldBeTrue();

        // The hold ends with the upload, so a later release deletes them.
        other.ChangeTracker.Clear();
        (await DocumentService.ReleaseAsync(other, _blobRoot, [sha])).ShouldBe(1);
        File.Exists(path).ShouldBeFalse();
    }

    /// <summary>A corpus with one default chunk set, which is how the API creates them.</summary>
    private Corpus AddCorpus(string name, int chunkSize, int overlap, string boundary = "blank-line")
    {
        var c = new Corpus
        {
            Id = $"id-{name}",
            Name = name,
            State = CorpusState.Ready,
            CreatedUtc = DateTime.UtcNow,
        };
        c.ChunkSets.Add(AddSet(c, "default", chunkSize, overlap, boundary, isDefault: true));
        _db.Corpora.Add(c);
        _db.SaveChanges();
        return c;
    }

    private static ChunkSet AddSet(Corpus c, string name, int chunkSize, int overlap,
        string boundary = "blank-line", bool isDefault = false, string model = "nomic-embed-text") => new()
        {
            Id = $"set-{c.Id}-{name}",
            CorpusId = c.Id,
            Name = name,
            EmbeddingModel = model,
            EmbeddingDimensions = 768,
            CollectionName = $"dexicon__{model}__768",
            ChunkSize = chunkSize,
            ChunkOverlap = overlap,
            BoundaryMode = boundary,
            IsDefault = isDefault,
            State = CorpusState.Ready,
            CreatedUtc = DateTime.UtcNow,
        };

    /// <summary>The corpus's default set: what an unqualified search reaches.</summary>
    private static ChunkSet DefaultSet(Corpus c) => c.ChunkSets.First(s => s.IsDefault);

    private FileChunkState StateOf(IndexedFile file, Corpus corpus) =>
        _db.FileChunkStates.Single(s => s.FileId == file.Id && s.ChunkSetId == DefaultSet(corpus).Id);

    private static MemoryStream TextStream(string s) => new MemoryStream(Encoding.UTF8.GetBytes(s));

    [Fact]
    public async Task SameBytesUploadedTwiceAreStoredOnceAndExtractedOnce()
    {
        var content = string.Join("\n\n", Enumerable.Range(1, 40).Select(i => $"Paragraph {i} of the document."));

        var first = await _documents.StoreAsync(TextStream(content), "notes.md", TestContext.Current.CancellationToken);
        var second = await _documents.StoreAsync(TextStream(content), "a-different-name.md", TestContext.Current.CancellationToken);

        second.Sha256.ShouldBe(first.Sha256);
        second.AlreadyExisted.ShouldBeTrue();

        (await _db.Blobs.CountAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBe(1);
        (await _db.BlobTexts.CountAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBe(1);

        var onDisk = Directory.EnumerateFiles(Path.Combine(_dataPath, "blobs"), "*", SearchOption.AllDirectories).ToList();
        onDisk.Count.ShouldBe(1, "the bytes must be stored once, not once per upload");
    }

    [Fact]
    public async Task OneDocumentAttachedToTwoCorporaIsChunkedDifferentlyInEach()
    {
        // The headline capability. Extraction happens once; each corpus chunks it its
        // own way, and the two must not be able to see each other's work.
        var content = string.Join("\n\n", Enumerable.Range(1, 120)
            .Select(i => $"Paragraph {i}. " + string.Join(' ', Enumerable.Repeat("word", 30))));

        var stored = await _documents.StoreAsync(TextStream(content), "shared.md", TestContext.Current.CancellationToken);

        var coarse = AddCorpus("coarse", 768, 100);
        var fine = AddCorpus("fine", 256, 40);

        await _documents.AttachAsync(coarse, stored.Sha256, "shared.md", TestContext.Current.CancellationToken);
        await _documents.AttachAsync(fine, stored.Sha256, "shared.md", TestContext.Current.CancellationToken);

        var text = await _documents.TextFor(stored.Sha256, TestContext.Current.CancellationToken);
        text.ShouldNotBeNull();

        var coarseChunks = CodeChunker.Chunk("shared.md", text.Text, DefaultSet(coarse).Options());
        var fineChunks = CodeChunker.Chunk("shared.md", text.Text, DefaultSet(fine).Options());

        fineChunks.Count.ShouldBeGreaterThan(coarseChunks.Count,
            "the same document must chunk differently under different chunk sets");

        // Still one blob and one extraction behind both.
        (await _db.Blobs.CountAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBe(1);
        (await _db.BlobTexts.CountAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBe(1);
        (await _db.Files.CountAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBe(2);
    }

    [Fact]
    public async Task ChunkingFingerprintDiffersPerCorpusAndChangesWithTheSettings()
    {
        var coarse = AddCorpus("coarse", 768, 100);
        var fine = AddCorpus("fine", 256, 40);
        const string blob = "abc123";

        var a = CorpusIndexer.ChunkingFingerprint(DefaultSet(coarse), blob, ModelTemplates.Raw, "doc.txt");
        var b = CorpusIndexer.ChunkingFingerprint(DefaultSet(fine), blob, ModelTemplates.Raw, "doc.txt");
        a.ShouldNotBe(b, "two chunk sets must not mistake each other's chunking for their own");

        DefaultSet(coarse).ChunkSize = 512;
        CorpusIndexer.ChunkingFingerprint(DefaultSet(coarse), blob, ModelTemplates.Raw, "doc.txt").ShouldNotBe(a,
            "changing a chunk setting must invalidate the existing chunks");
    }

    [Fact]
    public async Task AttachingTheSameBlobTwiceToOneCorpusRenamesRatherThanDuplicating()
    {
        // Regression: matching on name alone let identical bytes attach twice under two
        // spellings, so the content was embedded twice and every search returned each
        // hit twice. Observed with a filename mangled by one client and correct from
        // another.
        var stored = await _documents.StoreAsync(TextStream("some content here\n\nand more"), "doc.md", TestContext.Current.CancellationToken);
        var corpus = AddCorpus("one", 768, 100);

        var first = await _documents.AttachAsync(corpus, stored.Sha256, "mangled-name.md", TestContext.Current.CancellationToken);
        var second = await _documents.AttachAsync(corpus, stored.Sha256, "correct-name.md", TestContext.Current.CancellationToken);

        second.Id.ShouldBe(first.Id, "the second attach should rename the first, not create a sibling");
        second.RelativePath.ShouldBe("correct-name.md");
        StateOf(second, corpus).ContentHash.ShouldBeNull(
            "a rename invalidates chunks keyed by the old path");

        var files = await _db.Files.Where(f => f.BlobSha256 == stored.Sha256).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        files.Count.ShouldBe(1);
    }

    [Fact]
    public async Task DetachingFromOneCorpusLeavesTheBlobForTheOther()
    {
        var stored = await _documents.StoreAsync(TextStream("shared content\n\nmore"), "shared.md", TestContext.Current.CancellationToken);
        var a = AddCorpus("a", 768, 100);
        var b = AddCorpus("b", 256, 40);

        await _documents.AttachAsync(a, stored.Sha256, "shared.md", TestContext.Current.CancellationToken);
        await _documents.AttachAsync(b, stored.Sha256, "shared.md", TestContext.Current.CancellationToken);

        (await _documents.DetachAsync(a.Id, (await _db.Files.FirstAsync(f => f.Source!.CorpusId == a.Id, cancellationToken: TestContext.Current.CancellationToken)).Id, TestContext.Current.CancellationToken))
            .ShouldBeTrue();

        (await _db.Blobs.CountAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBe(1, "the blob survives — another corpus still holds it");
        (await _db.BlobTexts.CountAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBe(1);
        (await _db.Files.CountAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBe(1);
    }

    [Fact]
    public async Task OneCorpusCanHoldTwoChunkSetsOverTheSameDocument()
    {
        // The headline capability of chunk sets: two chunkings, one document library, one
        // set of grants. Before, this meant duplicating the corpus and its permissions.
        var corpus = AddCorpus("library", 768, 100);
        var fine = AddSet(corpus, "fine", 256, 40);
        _db.ChunkSets.Add(fine);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var stored = await _documents.StoreAsync(TextStream(string.Join("\n\n", Enumerable.Range(1, 40).Select(i => $"Paragraph {i}."))), "doc.md", TestContext.Current.CancellationToken);

        var file = await _documents.AttachAsync(corpus, stored.Sha256, "doc.md", TestContext.Current.CancellationToken);

        // One attachment, one blob, one extraction, but outstanding work in both sets.
        (await _db.Files.CountAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBe(1);
        (await _db.Blobs.CountAsync(cancellationToken: TestContext.Current.CancellationToken)).ShouldBe(1);

        var states = await _db.FileChunkStates.Where(s => s.FileId == file.Id).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        states.Count.ShouldBe(2, "a new attachment is pending in every set, not just the default");
        states.ShouldAllBe(s => s.Status == FileStatus.Pending);

        // And the two sets must not mistake each other's chunking for their own.
        CorpusIndexer.ChunkingFingerprint(DefaultSet(corpus), stored.Sha256, ModelTemplates.Raw, "doc.txt")
            .ShouldNotBe(CorpusIndexer.ChunkingFingerprint(fine, stored.Sha256, ModelTemplates.Raw, "doc.txt"));
    }

    [Fact]
    public async Task AChunkSetOnADifferentModelGetsADifferentFingerprint()
    {
        // The model is part of the fingerprint, so promoting a set on a new model
        // re-embeds rather than trusting vectors from another vector space.
        var corpus = AddCorpus("library", 768, 100);
        var other = AddSet(corpus, "gemma", 768, 100, model: "embeddinggemma");

        CorpusIndexer.ChunkingFingerprint(DefaultSet(corpus), "abc", ModelTemplates.Raw, "doc.txt")
            .ShouldNotBe(CorpusIndexer.ChunkingFingerprint(other, "abc", ModelTemplates.Raw, "doc.txt"));
    }

    [Fact]
    public async Task EmptyUploadIsRejectedWithAReason()
    {
        var ex = await Should.ThrowAsync<ArgumentException>(
            () => _documents.StoreAsync(new MemoryStream([]), "empty.txt"));
        ex.Message.ShouldBe("'empty.txt' is empty.", "the message is shown to whoever sent the file, with no argument name");
        ex.ParamName.ShouldBeNull();
    }

    [Fact]
    public async Task ABlankFileNameIsRejectedWithAReasonThatNamesNoArgument()
    {
        var ex = await Should.ThrowAsync<ArgumentException>(
            () => _documents.StoreAsync(new MemoryStream("some text"u8.ToArray()), " "));
        ex.Message.ShouldBe("A file name is required.");
        ex.ParamName.ShouldBeNull();
    }

    [Fact]
    public async Task OversizeUploadIsRejectedAndNamesTheSettingThatMovesTheLimit()
    {
        var documents = ServiceCapping(64);

        var ex = await Should.ThrowAsync<ArgumentException>(
            () => documents.StoreAsync(new MemoryStream(new byte[65]), "too-big.bin"));

        ex.Message.ShouldContain("too-big.bin");
        ex.Message.ShouldContain("DEXICON__UPLOAD__MAXFILEBYTES",
            customMessage: "the error has to say which knob moves the limit, or the answer is a search");
    }

    [Fact]
    public async Task AnUploadExactlyAtTheLimitIsStored()
    {
        // Off-by-one guard. The cap is the largest ACCEPTABLE size, and a limit that
        // refuses the value it advertises is a limit one byte lower than documented.
        var documents = ServiceCapping(64);

        var stored = await documents.StoreAsync(new MemoryStream(new byte[64]), "exact.bin", TestContext.Current.CancellationToken);

        stored.SizeBytes.ShouldBe(64);
    }

    [Fact]
    public async Task OversizeUploadStopsReadingAtTheCapInsteadOfBufferingTheWholeStream()
    {
        // The reason this is enforced during the copy and not on the finished file: the
        // old check hashed a 2 GB upload in full before refusing it, so a rejected file
        // still cost the disk. CountingStream reports how far the read actually got.
        var documents = ServiceCapping(1024);
        var source = new CountingStream(10 * 1024 * 1024);

        await Should.ThrowAsync<ArgumentException>(
            () => documents.StoreAsync(source, "huge.bin"));

        source.BytesRead.ShouldBeLessThan(
            source.Length, "the stream was drained before the size was judged");
    }

    private DocumentService ServiceCapping(long maxFileBytes) =>
        new(_db,
            Options.Create(new DexiconOptions
            {
                Storage = new StorageOptions { DataPath = _dataPath },
                Upload = new UploadOptions { MaxFileBytes = maxFileBytes },
            }),
            _limits,
            NullLogger<DocumentService>.Instance);

    /// <summary>A readable stream of the given length that remembers how much was taken.</summary>
    private sealed class CountingStream(long length) : Stream
    {
        public long BytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;

        public override long Position
        {
            get => BytesRead;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var remaining = length - BytesRead;
            if (remaining <= 0) return 0;

            var n = (int)Math.Min(count, remaining);
            Array.Clear(buffer, offset, n);
            BytesRead += n;
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task PlainTextUploadIsExtractedNotTreatedAsAnUnknownBinary()
    {
        var stored = await _documents.StoreAsync(TextStream("# Title\n\nSome prose."), "readme.md", TestContext.Current.CancellationToken);
        stored.ExtractedChars.ShouldBeGreaterThan(0);
        stored.EmptyReason.ShouldBeNull();

        var text = await _documents.TextFor(stored.Sha256, TestContext.Current.CancellationToken);
        text!.Text.ShouldContain("Some prose.");
        text.Extractor.ShouldBe("PlainText");
    }

    [Fact]
    public async Task AFreshlyAttachedDocumentIsPendingNotIndexed()
    {
        // Regression: FileStatus.Indexed was the enum's zero value, so an attachment was
        // born claiming to be indexed. The library then showed every just-uploaded
        // document as "indexed", next to a chunk count of 0, and a corpus whose
        // indexing job was interrupted looked finished.
        var corpus = AddCorpus("books", 512, 64);
        var stored = await _documents.StoreAsync(TextStream("some prose to chunk"), "book.md", TestContext.Current.CancellationToken);

        var file = await _documents.AttachAsync(corpus, stored.Sha256, "book.md", TestContext.Current.CancellationToken);

        var state = StateOf(file, corpus);
        state.Status.ShouldBe(FileStatus.Pending);
        state.ChunkCount.ShouldBe(0);
        state.ContentHash.ShouldBeNull();
    }

    [Fact]
    public void PendingIsTheDefaultFileStatus()
    {
        // The property this rests on: the safe state must be the one you get by
        // forgetting to set it.
        default(FileStatus).ShouldBe(FileStatus.Pending);
    }

    [Fact]
    public async Task RenamingAnAttachmentMakesItPendingAgain()
    {
        // A rename invalidates the chunks, which are keyed by file path. Leaving the
        // status at Indexed would claim chunks exist under a name nothing wrote.
        var corpus = AddCorpus("books", 512, 64);
        var stored = await _documents.StoreAsync(TextStream("some prose to chunk"), "book.md", TestContext.Current.CancellationToken);

        var file = await _documents.AttachAsync(corpus, stored.Sha256, "book.md", TestContext.Current.CancellationToken);
        var state = StateOf(file, corpus);
        state.Status = FileStatus.Indexed;
        state.ContentHash = "whatever-the-last-index-wrote";
        state.ChunkCount = 3;
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var renamed = await _documents.AttachAsync(corpus, stored.Sha256, "better-name.md", TestContext.Current.CancellationToken);

        renamed.Id.ShouldBe(file.Id, "a rename is a rename, not a second attachment");
        StateOf(renamed, corpus).Status.ShouldBe(FileStatus.Pending);
        StateOf(renamed, corpus).ContentHash.ShouldBeNull();
    }

    [Fact]
    public async Task ACachedUploadThatReadsBackShortIsExtractedAgain()
    {
        // The text of some PDFs holds U+0000 and SQLite ends a value at the first one, so a
        // row was cut there while it recorded the length of the whole.
        var stored = await _documents.StoreAsync(TextStream("first paragraph of the upload.\n\nsecond paragraph, which a cut would lose."), "notes.md", TestContext.Current.CancellationToken);
        var whole = (await _documents.TextFor(stored.Sha256, TestContext.Current.CancellationToken))!.Text;

        await _db.BlobTexts.ExecuteUpdateAsync(u => u.SetProperty(t => t.Text, "first paragraph"), cancellationToken: TestContext.Current.CancellationToken);
        _db.ChangeTracker.Clear();

        var current = await _documents.CurrentTextFor(stored.Sha256, "notes.md", ct: TestContext.Current.CancellationToken);

        current!.Text.ShouldBe(whole);
        (await _documents.TextFor(stored.Sha256, TestContext.Current.CancellationToken))!.Text.ShouldBe(whole, "and the row was replaced, not only returned");
    }

    [Fact]
    public async Task RepairingACachedUploadMakesEveryAttachmentPendingWithoutItsOldReason()
    {
        var first = AddCorpus("books", 512, 64);
        var second = AddCorpus("papers", 256, 32);
        var stored = await _documents.StoreAsync(TextStream("first paragraph of the upload.\n\nsecond paragraph, which a cut would lose."), "notes.md", TestContext.Current.CancellationToken);
        var inFirst = await _documents.AttachAsync(first, stored.Sha256, "notes.md", TestContext.Current.CancellationToken);
        var inSecond = await _documents.AttachAsync(second, stored.Sha256, "notes.md", TestContext.Current.CancellationToken);

        // One indexed, one failed with a reason that stops being true once the text is repaired.
        var a = StateOf(inFirst, first);
        a.Status = FileStatus.Indexed; a.ContentHash = "old"; a.ChunkCount = 2;
        var b = StateOf(inSecond, second);
        b.Status = FileStatus.Failed; b.StatusDetail = "an old reason"; b.ContentHash = "old"; b.ChunkCount = 2;
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        await _db.BlobTexts.ExecuteUpdateAsync(u => u.SetProperty(t => t.Text, "first paragraph"), cancellationToken: TestContext.Current.CancellationToken);
        _db.ChangeTracker.Clear();

        await _documents.CurrentTextFor(stored.Sha256, "notes.md", ct: TestContext.Current.CancellationToken);

        foreach (var (file, corpus) in new[] { (inFirst, first), (inSecond, second) })
        {
            var state = StateOf(file, corpus);
            state.Status.ShouldBe(FileStatus.Pending, corpus.Name);
            state.ContentHash.ShouldBeNull(corpus.Name);
            state.StatusDetail.ShouldBeNull(corpus.Name);
        }
    }

    [Fact]
    public async Task AnUploadWhoseTextHoldsNulIsStoredWholeAndIsNotRepairedAgainAndAgain()
    {
        // Plain text is accepted as it is, so a U+0000 in it reached the table, which cut the
        // value there. Every read then failed the length check, repaired the row with the same
        // text, and cleared the chunk states: re-embedding the upload on every pass. The NULs
        // sit past the first 8 KB, which a NUL inside would refuse as binary.
        var corpus = AddCorpus("books", 512, 64);
        var head = new string('h', WorkspaceWalker.BinarySniffBytes) + "\n\n";
        var stored = await _documents.StoreAsync(TextStream(head + "alpha\0beta\n\ngamma\0delta"), "notes.md", TestContext.Current.CancellationToken);
        var file = await _documents.AttachAsync(corpus, stored.Sha256, "notes.md", TestContext.Current.CancellationToken);

        var row = (await _documents.TextFor(stored.Sha256, TestContext.Current.CancellationToken))!;
        row.Text.ShouldBe(head + "alphabeta\n\ngammadelta");
        row.Text.Length.ShouldBe(row.ExtractedChars, "what the table returns is as long as what was written");

        var state = StateOf(file, corpus);
        state.Status = FileStatus.Indexed; state.ContentHash = "indexed"; state.ChunkCount = 2;
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        _db.ChangeTracker.Clear();

        await _documents.CurrentTextFor(stored.Sha256, "notes.md", ct: TestContext.Current.CancellationToken);
        await _documents.CurrentTextFor(stored.Sha256, "notes.md", ct: TestContext.Current.CancellationToken);

        var after = StateOf(file, corpus);
        after.Status.ShouldBe(FileStatus.Indexed, "the text was never damaged, so nothing was invalidated");
        after.ContentHash.ShouldBe("indexed");
        (await _documents.TextFor(stored.Sha256, TestContext.Current.CancellationToken))!.ExtractedUtc.ShouldBe(row.ExtractedUtc);
    }

    [Fact]
    public async Task AnUploadWithNoDocumentFormatAndBinaryContentIsStoredWithNoTextAndSaysWhy()
    {
        // A PNG has no extractor, so it was decoded as text: 69 bytes became 49 characters of
        // noise, indexed as one chunk that matched a keyword search for "IHDR IDAT".
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52];
        var stored = await _documents.StoreAsync(new MemoryStream(png), "image.png", TestContext.Current.CancellationToken);

        stored.ExtractedChars.ShouldBe(0);
        stored.EmptyReason.ShouldNotBeNull().ShouldBe("'image.png' is a binary file, so it cannot be read as text. Text files and PDF, DOCX, PPTX, EPUB "
            + "and HTML documents can be read. (It has a NUL byte in its first 8,192 bytes.)");
    }

    [Fact]
    public async Task AnUploadOfUtf16TextWithAByteOrderMarkIsReadAsText()
    {
        // UTF-16 has a NUL in every other byte of ASCII text, which the binary test alone would refuse.
        var bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("hello from notepad\n")).ToArray();
        var stored = await _documents.StoreAsync(new MemoryStream(bytes), "notes.txt", TestContext.Current.CancellationToken);

        stored.EmptyReason.ShouldBeNull();
        (await _documents.TextFor(stored.Sha256, TestContext.Current.CancellationToken))!.Text.ShouldBe("hello from notepad\n");
    }

    [Fact]
    public async Task AStoredDocumentReadAgainKeepsItsTextWhenItsBytesHoldANulTheNewRuleWouldRefuse()
    {
        // Text stored before the binary test existed can hold a NUL early on. A repair of its row reads the bytes
        // again, and must not empty a document that was searchable.
        var stored = await _documents.StoreAsync(TextStream("alpha beta gamma"), "notes.md", TestContext.Current.CancellationToken);
        var blob = Directory.EnumerateFiles(Path.Combine(_dataPath, "blobs"), stored.Sha256, SearchOption.AllDirectories).Single();
        await File.WriteAllBytesAsync(blob, Encoding.UTF8.GetBytes("alpha\0beta gamma"), TestContext.Current.CancellationToken);
        var row = await _db.BlobTexts.SingleAsync(t => t.Sha256 == stored.Sha256, TestContext.Current.CancellationToken);
        row.ExtractedChars += 1;   // read back shorter than recorded: the damaged-row repair runs
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        _db.ChangeTracker.Clear();

        var text = (await _documents.CurrentTextFor(stored.Sha256, "notes.md", ct: TestContext.Current.CancellationToken))!;

        text.EmptyReason.ShouldBeNull();
        text.Text.ShouldBe("alphabeta gamma");
    }

    [Fact]
    public async Task AnUploadWithNoDocumentFormatWhoseFirstBytesAreTextIsStillReadAsText()
    {
        var stored = await _documents.StoreAsync(TextStream("key = value\nother = 2\n"), "settings.toml", TestContext.Current.CancellationToken);

        stored.EmptyReason.ShouldBeNull();
        stored.ExtractedChars.ShouldBe("key = value\nother = 2\n".Length);
    }

    [Fact]
    public async Task ARowThatDiffersOnlyInHowCharactersAreCountedIsNotExtractedAgain()
    {
        // SQLite counts code points and .NET counts UTF-16 units, so a character outside the
        // basic plane makes a row look shorter to one and not to the other.
        var stored = await _documents.StoreAsync(TextStream("a variable \U0001D465 and another \U0001D466 in a note"), "maths.md", TestContext.Current.CancellationToken);
        var before = (await _documents.TextFor(stored.Sha256, TestContext.Current.CancellationToken))!.ExtractedUtc;
        _db.ChangeTracker.Clear();

        var current = await _documents.CurrentTextFor(stored.Sha256, "maths.md", ct: TestContext.Current.CancellationToken);

        current!.ExtractedUtc.ShouldBe(before, "the text is whole, so it was served and not extracted again");
    }
}
