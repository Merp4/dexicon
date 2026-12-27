using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Dexicon.Core.Catalog;

/// <summary>
/// The control plane. Everything that needs listing, filtering, joining, counting or a
/// transaction lives here; Qdrant holds only chunks and vectors and is fully
/// reconstructible from this plus the sources. See docs/03-data-model.md.
/// </summary>
public sealed class CatalogDbContext(DbContextOptions<CatalogDbContext> options) : DbContext(options)
{
    public DbSet<ApiToken> Tokens => Set<ApiToken>();
    public DbSet<TokenCorpus> TokenCorpora => Set<TokenCorpus>();
    public DbSet<AdminCredential> AdminCredentials => Set<AdminCredential>();
    public DbSet<Corpus> Corpora => Set<Corpus>();
    public DbSet<ChunkSet> ChunkSets => Set<ChunkSet>();
    public DbSet<EmbeddingModelProfile> ModelProfiles => Set<EmbeddingModelProfile>();
    public DbSet<EmbeddingModelMeasurement> ModelMeasurements => Set<EmbeddingModelMeasurement>();
    public DbSet<FileChunkState> FileChunkStates => Set<FileChunkState>();
    public DbSet<Source> Sources => Set<Source>();
    public DbSet<IndexedFile> Files => Set<IndexedFile>();
    public DbSet<SelectionSettings> Selections => Set<SelectionSettings>();
    public DbSet<SelectionInput> SelectionInputs => Set<SelectionInput>();
    public DbSet<SelectionDecision> SelectionDecisions => Set<SelectionDecision>();
    public DbSet<SelectionDocumentCloseness> SelectionCloseness => Set<SelectionDocumentCloseness>();
    public DbSet<Blob> Blobs => Set<Blob>();
    public DbSet<BlobText> BlobTexts => Set<BlobText>();
    public DbSet<FileText> FileTexts => Set<FileText>();
    public DbSet<IndexJob> Jobs => Set<IndexJob>();
    public DbSet<Proposal> Proposals => Set<Proposal>();
    public DbSet<ConfigRequest> ConfigRequests => Set<ConfigRequest>();
    public DbSet<SearchLogRow> SearchLog => Set<SearchLogRow>();

    /// <summary>
    /// UTC everywhere, converted exactly once, at the edge that renders it.
    ///
    /// SQLite has no date type, so EF stores a DateTime as text and reads it back with
    /// <c>Kind = Unspecified</c>. System.Text.Json then serialises it WITHOUT a `Z`, and
    /// <c>new Date("2026-09-16T17:08:11")</c> in a browser parses that as local time, so
    /// every timestamp in the UI was silently wrong by the viewer's UTC offset, and job
    /// times did not line up with the log.
    ///
    /// One convention fixes the whole class rather than each read site remembering:
    /// values go in as UTC and come out tagged as UTC. Nothing else in the codebase
    /// converts, and no property needs to opt in.
    /// </summary>
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
        configurationBuilder.Properties<DateTime?>().HaveConversion<NullableUtcDateTimeConverter>();
    }

    private sealed class UtcDateTimeConverter()
        : ValueConverter<DateTime, DateTime>(
            v => v.Kind == DateTimeKind.Utc ? v : v.ToUniversalTime(),
            v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

    private sealed class NullableUtcDateTimeConverter()
        : ValueConverter<DateTime?, DateTime?>(
            v => v.HasValue ? (v.Value.Kind == DateTimeKind.Utc ? v : v.Value.ToUniversalTime()) : v,
            v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ApiToken>(e =>
        {
            e.ToTable("tokens");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(40);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.Scopes).HasMaxLength(200).IsRequired();
        });

        modelBuilder.Entity<TokenCorpus>(e =>
        {
            e.ToTable("token_corpora");
            e.HasKey(x => new { x.TokenId, x.CorpusId });
            e.Property(x => x.TokenId).HasMaxLength(40);
            e.Property(x => x.CorpusId).HasMaxLength(40);
            e.HasOne(x => x.Token).WithMany(t => t.Corpora)
                .HasForeignKey(x => x.TokenId).OnDelete(DeleteBehavior.Cascade);
            // Cascade, so deleting a corpus does not leave a key mapped to a corpus that
            // no longer exists. The key keeps AllCorpora false, so losing its last row leaves
            // it reaching nothing and does not lift the restriction.
            e.HasOne(x => x.Corpus).WithMany()
                .HasForeignKey(x => x.CorpusId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.CorpusId);
        });

        modelBuilder.Entity<AdminCredential>(e =>
        {
            e.ToTable("admin_credential");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(20);
        });

        modelBuilder.Entity<Corpus>(e =>
        {
            e.ToTable("corpora");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(40);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
            // Globally unique, because the name is what an agent passes to search_index
            // and it has to resolve to one corpus. Scoping the index by owner is what let
            // two corpora share a name, of which a caller could only ever address one.
            e.HasIndex(x => x.Name).IsUnique();
        });

        modelBuilder.Entity<EmbeddingModelProfile>(e =>
        {
            e.ToTable("model_profiles");
            // Keyed on both: two providers can serve a model of the same name, and their
            // task framing is not necessarily the same.
            e.HasKey(x => new { x.Provider, x.Model });
            e.Property(x => x.Provider).HasMaxLength(40);
            e.Property(x => x.Model).HasMaxLength(200);
            e.Property(x => x.DocumentTemplate).HasMaxLength(1000).IsRequired();
            e.Property(x => x.QueryTemplate).HasMaxLength(1000).IsRequired();
            e.Property(x => x.Notes).HasMaxLength(1000);
        });

        modelBuilder.Entity<EmbeddingModelMeasurement>(e =>
        {
            e.ToTable("model_measurements");
            // Same key as a profile and a separate table: one is a measurement and the
            // other is a choice, and they have no reason to share a lifetime.
            e.HasKey(x => new { x.Provider, x.Model });
            e.Property(x => x.Provider).HasMaxLength(40);
            e.Property(x => x.Model).HasMaxLength(200);
        });

        modelBuilder.Entity<ChunkSet>(e =>
        {
            e.ToTable("chunk_sets");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(40);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.EmbeddingProvider).HasMaxLength(60).IsRequired();
            e.Property(x => x.EmbeddingModel).HasMaxLength(200).IsRequired();
            e.Property(x => x.CollectionName).HasMaxLength(300).IsRequired();
            e.Property(x => x.BoundaryMode).HasMaxLength(40).IsRequired();
            e.Property(x => x.CustomBoundaryPattern).HasMaxLength(500);
            e.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
            e.HasOne(x => x.Corpus).WithMany(c => c.ChunkSets)
                .HasForeignKey(x => x.CorpusId).OnDelete(DeleteBehavior.Cascade);
            // `corpus:set` has to resolve unambiguously, the same way a corpus name does.
            e.HasIndex(x => new { x.CorpusId, x.Name }).IsUnique();
            e.HasIndex(x => new { x.CorpusId, x.IsDefault });
        });

        modelBuilder.Entity<FileChunkState>(e =>
        {
            e.ToTable("file_chunk_states");
            e.HasKey(x => new { x.FileId, x.ChunkSetId });
            e.Property(x => x.ContentHash).HasMaxLength(64);
            // No foreign key to file_texts: a plain-text file has a hash and no row
            // there, because reading it is the extraction.
            e.Property(x => x.SourceSha256).HasMaxLength(64);
            e.Property(x => x.SettledFor).HasMaxLength(64);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.HasOne(x => x.File).WithMany(f => f.ChunkStates)
                .HasForeignKey(x => x.FileId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.ChunkSet).WithMany(s => s.Files)
                .HasForeignKey(x => x.ChunkSetId).OnDelete(DeleteBehavior.Cascade);
            // The indexer's hot read: "what does this set still have to do?"
            e.HasIndex(x => new { x.ChunkSetId, x.Status });
        });

        modelBuilder.Entity<Source>(e =>
        {
            e.ToTable("sources");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(40);
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.RootPath).HasMaxLength(1000);
            e.HasOne(x => x.Corpus).WithMany(c => c.Sources)
                .HasForeignKey(x => x.CorpusId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SelectionSettings>(e =>
        {
            e.ToTable("selections");
            e.HasKey(x => x.SourceId);
            e.Property(x => x.SourceId).HasMaxLength(40);
            e.Property(x => x.Criteria).HasMaxLength(2000).IsRequired();
            e.Property(x => x.Rules).IsRequired();
            e.HasOne(x => x.Source).WithOne()
                .HasForeignKey<SelectionSettings>(x => x.SourceId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SelectionInput>(e =>
        {
            e.ToTable("selection_inputs");
            e.HasKey(x => new { x.SourceId, x.CorpusId });
            e.Property(x => x.SourceId).HasMaxLength(40);
            e.Property(x => x.CorpusId).HasMaxLength(40);
            e.HasOne(x => x.Settings).WithMany(s => s.Inputs)
                .HasForeignKey(x => x.SourceId).OnDelete(DeleteBehavior.Cascade);
            // Restrict, so a corpus cannot be deleted while a selection reads it. The removal checks first and says
            // which curated corpus it is; this holds if one is added in between.
            e.HasOne(x => x.Corpus).WithMany()
                .HasForeignKey(x => x.CorpusId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SelectionDecision>(e =>
        {
            e.ToTable("selection_decisions");
            e.HasKey(x => x.Sequence);
            e.Property(x => x.Sequence).ValueGeneratedOnAdd();
            e.Property(x => x.SourceId).HasMaxLength(40).IsRequired();
            e.Property(x => x.Path).HasMaxLength(2000).IsRequired();
            e.Property(x => x.Sha256).HasMaxLength(64);
            e.Property(x => x.Verdict).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Method).HasMaxLength(20).IsRequired();
            e.Property(x => x.ActorId).HasMaxLength(40);
            e.Property(x => x.ActorName).HasMaxLength(200);
            e.Property(x => x.EvaluatedFor).HasMaxLength(64);
            e.Property(x => x.Reason).HasMaxLength(300);
            e.HasOne<SelectionSettings>().WithMany()
                .HasForeignKey(x => x.SourceId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.SourceId, x.Path, x.Sequence });
        });

        modelBuilder.Entity<SelectionDocumentCloseness>(e =>
        {
            e.ToTable("selection_closeness");
            e.HasKey(x => new { x.SourceId, x.Path });
            e.Property(x => x.SourceId).HasMaxLength(40);
            e.Property(x => x.Path).HasMaxLength(2000);
            e.Property(x => x.MadeFrom).HasMaxLength(64);
            e.HasOne<SelectionSettings>().WithMany()
                .HasForeignKey(x => x.SourceId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<IndexedFile>(e =>
        {
            e.ToTable("files");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(40);
            e.Property(x => x.RelativePath).HasMaxLength(1000).IsRequired();
            e.Property(x => x.MediaType).HasMaxLength(200);
            e.Property(x => x.Language).HasMaxLength(40);
            e.HasOne(x => x.Source).WithMany(s => s.Files)
                .HasForeignKey(x => x.SourceId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.SourceId, x.RelativePath }).IsUnique();
            e.Property(x => x.BlobSha256).HasMaxLength(64);
            // Restrict, not Cascade: deleting a blob that corpora still reference would
            // silently empty them. A blob is only removable once nothing attaches it.
            e.HasOne(x => x.Blob).WithMany()
                .HasForeignKey(x => x.BlobSha256).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.BlobSha256);
        });

        modelBuilder.Entity<Blob>(e =>
        {
            e.ToTable("blobs");
            e.HasKey(x => x.Sha256);
            e.Property(x => x.Sha256).HasMaxLength(64);
            e.Property(x => x.MediaType).HasMaxLength(200);
            e.Property(x => x.OriginalFileName).HasMaxLength(500);
            e.HasOne(x => x.Text).WithOne(t => t.Blob)
                .HasForeignKey<BlobText>(t => t.Sha256).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<BlobText>(e =>
        {
            e.ToTable("blob_texts");
            e.HasKey(x => x.Sha256);
            e.Property(x => x.Sha256).HasMaxLength(64);
            e.Property(x => x.Extractor).HasMaxLength(100).IsRequired();
            e.Property(x => x.Title).HasMaxLength(500);
            e.Property(x => x.EmptyReason).HasMaxLength(500);
        });

        // Same shape as blob_texts and deliberately without its foreign key: a workspace
        // file has no blob row to hang off, and the key is a content hash rather than an
        // identity, so nothing cascades onto it. A row outlives the corpus that caused it
        // and is reused by the next one to index the same bytes.
        modelBuilder.Entity<FileText>(e =>
        {
            e.ToTable("file_texts");
            // The bytes AND the extractor. Which extractor runs is chosen by extension,
            // so the same bytes under two extensions are two different parses, and a key
            // of bytes alone would serve one of them as the other.
            e.HasKey(x => new { x.Sha256, x.Extractor });
            e.Property(x => x.Sha256).HasMaxLength(64);
            e.Property(x => x.Extractor).HasMaxLength(100);
            e.Property(x => x.Title).HasMaxLength(500);
            e.Property(x => x.EmptyReason).HasMaxLength(500);
        });

        modelBuilder.Entity<IndexJob>(e =>
        {
            e.ToTable("jobs");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(40);
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.ChunkSetId).HasMaxLength(40);
            // SetNull, not Cascade: dropping a set after promoting its replacement must
            // not erase the record of the job that built it.
            e.HasOne(x => x.ChunkSet).WithMany()
                .HasForeignKey(x => x.ChunkSetId).OnDelete(DeleteBehavior.SetNull);
            e.Property(x => x.Phase).HasMaxLength(40);
            e.HasOne(x => x.Corpus).WithMany(c => c.Jobs)
                .HasForeignKey(x => x.CorpusId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.CorpusId, x.StartedUtc });
            // Every search and every /healthz poll reads the live jobs (IndexingActivity.LiveJobs). A refresh adds a
            // row per corpus per interval, so without this each of those reads scans the whole history.
            e.HasIndex(x => new { x.State, x.CorpusId });
        });

        // No foreign keys: a proposal is a record of what was asked and has to outlive the key,
        // the corpus and the thing it names. See Proposal.
        modelBuilder.Entity<Proposal>(e =>
        {
            e.ToTable("proposals");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(40);
            e.Property(x => x.TokenId).HasMaxLength(40).IsRequired();
            e.Property(x => x.TokenName).HasMaxLength(200).IsRequired();
            e.Property(x => x.CorpusId).HasMaxLength(40).IsRequired();
            e.Property(x => x.CorpusName).HasMaxLength(200).IsRequired();
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.TargetId).HasMaxLength(40).IsRequired();
            // A source's folder and a document's path are modelled up to 1,000 characters, and a source's
            // label adds files: or history: in front, so this holds any valid one whole.
            e.Property(x => x.TargetLabel).HasMaxLength(1100).IsRequired();
            e.Property(x => x.Reason).HasMaxLength(300).IsRequired();
            // The token that makes a decision a decision: the update says "where status is still
            // what I read", so the second of two approvals matches no row and is refused.
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20).IsConcurrencyToken();
            e.Property(x => x.Error).HasMaxLength(500);
            e.HasIndex(x => new { x.Status, x.CreatedUtc });
            e.HasIndex(x => new { x.TokenId, x.Status });
            e.HasIndex(x => new { x.Kind, x.TargetId, x.Status });
        });

        // No foreign keys, as for proposals. See ConfigRequest.
        modelBuilder.Entity<ConfigRequest>(e =>
        {
            e.ToTable("config_requests");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(40);
            e.Property(x => x.TokenId).HasMaxLength(40).IsRequired();
            e.Property(x => x.TokenName).HasMaxLength(200).IsRequired();
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.CorpusId).HasMaxLength(40);
            e.Property(x => x.CorpusName).HasMaxLength(200).IsRequired();
            e.Property(x => x.SourceId).HasMaxLength(40);
            e.Property(x => x.Arguments).IsRequired();
            e.Property(x => x.Reason).HasMaxLength(300).IsRequired();
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20).IsConcurrencyToken();
            e.Property(x => x.Error).HasMaxLength(500);
            e.HasIndex(x => new { x.Status, x.CreatedUtc });
            e.HasIndex(x => new { x.TokenId, x.Status });
        });

        // No foreign keys, for the same reason as proposals. Indexed on the time for the retention prune and
        // on the hit count for the list of searches that found nothing.
        modelBuilder.Entity<SearchLogRow>(e =>
        {
            e.ToTable("search_log");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.Property(x => x.TokenId).HasMaxLength(40).IsRequired();
            e.Property(x => x.TokenName).HasMaxLength(200).IsRequired();
            e.Property(x => x.Surface).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Corpora).HasMaxLength(Search.SearchLog.MaxCorporaChars).IsRequired();
            e.Property(x => x.Mode).HasMaxLength(20).IsRequired();
            e.Property(x => x.Query).HasMaxLength(Search.SearchLog.MaxQueryChars);
            // One JSON value: the screen and Search again read the filters together, and no query selects by one.
            e.Property(x => x.Filters).HasConversion(
                f => JsonSerializer.Serialize(f, JsonSerializerOptions.Web),
                s => JsonSerializer.Deserialize<Search.SearchLogFilters>(s, JsonSerializerOptions.Web));
            e.HasIndex(x => x.AtUtc);
            e.HasIndex(x => new { x.Hits, x.Id });
        });
    }
}
