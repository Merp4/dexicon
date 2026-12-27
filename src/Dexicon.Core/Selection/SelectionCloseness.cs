using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Dexicon.Core.Catalog;
using Dexicon.Core.Embedding;
using Dexicon.Core.Indexing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Dexicon.Core.Selection;

/// <summary>
/// How close each document of a selection's inputs is in meaning to the selection's topic. Embeds the title and
/// opening text of a document once, with the model of the curated corpus, so inputs that use different models can be
/// compared. The result orders documents for a reviewer. No document is included or left out because of it.
/// </summary>
public sealed class SelectionCloseness(
    CatalogDbContext db,
    SelectionInventory inventory,
    SelectionTexts texts,
    IEmbeddingService embedder,
    IModelProfiles profiles,
    ILogger<SelectionCloseness> log)
{
    /// <summary>How many characters of a document are embedded, or fewer when the model refuses that many.</summary>
    private const int OpeningLength = 1800;
    private const int BatchSize = 64;

    /// <summary>
    /// How long a preview waits for the model to embed the topic. The rules' counts are in the same answer, so it is not
    /// held for as long as a refresh would wait.
    /// </summary>
    public TimeSpan PreviewWait { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The score of every document that has one, by path, highest for the closest. Empty when the selection has no
    /// topic or no refresh has compared the documents with it, as when the topic was just changed.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, double>> ReadAsync(SelectionSettings settings, CancellationToken ct) =>
        settings.Criteria.Length == 0
            ? new Dictionary<string, double>()
            : await db.SelectionCloseness.AsNoTracking().Where(c => c.SourceId == settings.SourceId && c.CriteriaVersion == settings.CriteriaVersion)
                .ToDictionaryAsync(c => c.Path, c => c.Score, StringComparer.Ordinal, ct);

    /// <summary>
    /// How close each of some documents is to a topic that is not saved, by path. Only for those a refresh has embedded as
    /// they are now, with this model. Null when the model does not answer. Saves nothing.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, double>?> TryAsync(
        string sourceId, ChunkSet set, IReadOnlyList<InputDocument> documents, string topic, CancellationToken ct)
    {
        float[] wanted;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(PreviewWait);
        try { wanted = await TopicAsync(topic, set, deadline.Token); }
        catch (Exception ex) when (ex is EmbeddingUnavailableException or UnknownEmbeddingProviderException
            || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            log.LogWarning(ex, "Selection {Source}: the topic could not be previewed", sourceId);
            return null;
        }

        var templates = await profiles.ForAsync(set.Target(), ct);
        var keys = documents.ToDictionary(d => d.Path, d => KeyOf(d, set, templates), StringComparer.Ordinal);
        var scores = new Dictionary<string, double>(StringComparer.Ordinal);
        await foreach (var row in db.SelectionCloseness.AsNoTracking().Where(c => c.SourceId == sourceId)
                           .Select(c => new { c.Path, c.MadeFrom, c.Vector }).AsAsyncEnumerable().WithCancellation(ct))
            if (keys.GetValueOrDefault(row.Path) == row.MadeFrom)
                scores[row.Path] = ModelCanary.Similarity(wanted, ModelCanary.Unpack(row.Vector));

        return scores;
    }

    /// <summary>
    /// Brings the vectors and scores up to date with the documents, the topic and the model of <paramref name="set"/>. The
    /// documents are embedded without a topic too, so that one can be tried out before it is saved. Calls the model only
    /// when one of those changed. When the model cannot be reached the scores stay as they are. When it
    /// stops answering part of the way, the documents that were left have no score. The next refresh tries again.
    /// </summary>
    [SuppressMessage("Dexicon.Cancellation", "TokenAfterCommit", Justification =
        "The token is the refresh's stop signal. Each batch of rows is complete by itself, and the next refresh finds the "
        + "rows that are missing or out of date by comparing MadeFrom and CriteriaVersion.")]
    public async Task UpdateAsync(string sourceId, ChunkSet set, CancellationToken ct)
    {
        var settings = await db.Selections.AsNoTracking().FirstOrDefaultAsync(s => s.SourceId == sourceId, ct);
        if (settings is null) return;

        var documents = (await inventory.ListAsync(sourceId, ct)).ToDictionary(d => d.Path, StringComparer.Ordinal);
        var templates = await profiles.ForAsync(set.Target(), ct);
        var rows = db.SelectionCloseness.Where(c => c.SourceId == sourceId);
        var held = await rows.AsNoTracking().Select(c => new { c.Path, c.MadeFrom, c.CriteriaVersion })
            .ToDictionaryAsync(c => c.Path, StringComparer.Ordinal, ct);

        foreach (var gone in held.Keys.Where(p => !documents.ContainsKey(p)).Chunk(500))
            await rows.Where(c => gone.Contains(c.Path)).ExecuteDeleteAsync(ct);

        var stale = documents.Values.Where(d => held.GetValueOrDefault(d.Path)?.MadeFrom != KeyOf(d, set, templates)).ToList();
        var hasTopic = settings.Criteria.Length > 0;
        var renew = hasTopic && held.Values.Any(h => h.CriteriaVersion != settings.CriteriaVersion);
        if (stale.Count == 0 && !renew) return;

        try
        {
            float[]? wanted = null;
            var cleared = false;
            if (renew) await ScoreAgainAsync((await WantedAsync())!);

            foreach (var batch in stale.Chunk(BatchSize))
            {
                var openings = new List<DocumentText>();
                await foreach (var opening in texts.ReadAsync(batch, OpeningLength, ct)) openings.Add(opening);

                // One that cannot be read, as when its folder is away, is tried again by the next refresh.
                if (openings.Count > 0) await EmbedAsync(openings, await WantedAsync());
            }

            async Task<float[]?> WantedAsync()
            {
                if (!hasTopic || wanted is not null) return wanted;
                wanted = await TopicAsync(settings.Criteria, set, ct);
                await ClearAsync();
                return wanted;
            }

            // Once the model answers, the rows to make again go first: their scores can be of another model, and must not
            // be listed beside the new ones if this stops part of the way.
            async Task ClearAsync()
            {
                if (cleared) return;
                cleared = true;
                foreach (var paths in stale.Select(d => d.Path).Where(held.ContainsKey).Chunk(500))
                    await rows.Where(c => paths.Contains(c.Path)).ExecuteDeleteAsync(ct);
            }

            async Task EmbedAsync(List<DocumentText> openings, float[]? topic)
            {
                // A document with no text in it is compared by its title.
                var vectors = await VectorsAsync([.. openings.Select(o => (DocumentTitle.For(o.Document.Path), o.Text))]);
                await ClearAsync();

                var added = openings.Zip(vectors, (opening, vector) => new SelectionDocumentCloseness
                {
                    SourceId = sourceId,
                    Path = opening.Document.Path,
                    MadeFrom = KeyOf(opening.Document, set, templates),
                    Vector = ModelCanary.Pack(vector),
                    // Not read while there is no topic. Saving one raises the version, and the next refresh sets the score.
                    Score = topic is null ? 0 : ModelCanary.Similarity(topic, vector),
                    CriteriaVersion = settings.CriteriaVersion,
                }).ToList();

                db.SelectionCloseness.AddRange(added);
                await SaveAsync(added);
            }
        }
        catch (Exception ex) when (ex is EmbeddingUnavailableException or UnknownEmbeddingProviderException)
        {
            log.LogWarning(ex, "Selection {Source}: documents could not be compared with the topic", sourceId);
        }

        async Task ScoreAgainAsync(float[] wanted)
        {
            var older = await rows.Where(c => c.CriteriaVersion != settings.CriteriaVersion).ToListAsync(ct);
            foreach (var row in older)
            {
                row.Score = ModelCanary.Similarity(wanted, ModelCanary.Unpack(row.Vector));
                row.CriteriaVersion = settings.CriteriaVersion;
            }

            await SaveAsync(older);
        }

        string Framed(string title, string opening) => templates.TakesTitle
            ? templates.Apply(EmbedPurpose.Document, opening, title)
            : templates.Apply(EmbedPurpose.Document, $"{title}\n{opening}".Trim());

        async Task<IReadOnlyList<float[]>> VectorsAsync(IReadOnlyList<(string Title, string Opening)> inputs)
        {
            try
            {
                // Raw, because the template is already applied: the embedder takes one title for a whole call.
                return await embedder.EmbedAsync(set.Target(), EmbedPurpose.Raw,
                    [.. inputs.Select(i => Framed(i.Title, i.Opening))], source: "selection documents", ct: ct);
            }
            catch (EmbeddingInputTooLongException) when (inputs.Any(i => i.Opening.Length > 0))
            {
                // One dense text is refused with the rest of its batch. It is halved until the model takes it.
                if (inputs is [var (title, opening)]) return await VectorsAsync([(title, opening[..(opening.Length / 2)])]);

                var each = new List<float[]>();
                foreach (var input in inputs) each.AddRange(await VectorsAsync([input]));
                return each;
            }
        }

        async Task SaveAsync(List<SelectionDocumentCloseness> changed)
        {
            // Detached after a failed save too: the refresh saves the job's outcome with the same context.
            try { await db.SaveChangesAsync(ct); }
            finally { foreach (var row in changed) db.Entry(row).State = EntityState.Detached; }
        }
    }

    private async Task<float[]> TopicAsync(string topic, ChunkSet set, CancellationToken ct)
    {
        try
        {
            return (await embedder.EmbedAsync(
                set.Target(), EmbedPurpose.Query, [topic], source: "selection topic", ct: ct))[0];
        }
        catch (EmbeddingInputTooLongException) when (topic.Length > 1)
        {
            return await TopicAsync(topic[..(topic.Length / 2)], set, ct);
        }
    }

    private static string KeyOf(InputDocument document, ChunkSet set, ModelTemplates templates) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{document.Sha256}|{set.EmbeddingProvider}|{set.Target().CanonicalModel}|{templates.Document}|{templates.Query}|{OpeningLength}")));
}
