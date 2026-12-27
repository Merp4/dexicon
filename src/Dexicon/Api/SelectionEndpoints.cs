using Dexicon.Core.Auth;
using Dexicon.Infrastructure;

namespace Dexicon.Api;

/// <summary>
/// The selection of a curated corpus. For administrators only, reads included: the document list shows titles from every
/// input, which a key that reaches the curated corpus may not reach.
/// </summary>
public static class SelectionEndpoints
{
    public static void MapSelectionEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/corpora/{nameOrId}/selection").WithTags("Selections");

        g.MapGet("/", async (string nameOrId, RequestContext rc, ScopeResolver scopes, SelectionReview review,
            CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;
            var corpus = await scopes.ResolveWritableAsync(rc.RequirePrincipal(), nameOrId, ct);
            return Answer(await review.ViewAsync(corpus, ct));
        }).Produces<SelectionView>();

        g.MapPut("/", async (string nameOrId, SelectionRequest body, RequestContext rc, ScopeResolver scopes,
            SelectionService selections, CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;
            var corpus = await scopes.ResolveWritableAsync(rc.RequirePrincipal(), nameOrId, ct);
            return Answer(await selections.SaveAsync(corpus, body, ct));
        }).Produces<SelectionView>();

        g.MapPost("/preview", async (string nameOrId, SelectionRequest body, RequestContext rc, ScopeResolver scopes,
            SelectionPreviewer previewer, CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;
            var corpus = await scopes.ResolveWritableAsync(rc.RequirePrincipal(), nameOrId, ct);
            return Answer(await previewer.PreviewAsync(corpus, body, ct));
        }).Produces<SelectionPreview>();

        g.MapGet("/documents", async (string nameOrId, string? verdict, string? method, string? input, string? text,
            bool? changed, string? rule, bool? suggested, SelectionOrder? order, int? offset, int? limit, RequestContext rc,
            ScopeResolver scopes, SelectionReview review, CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;
            var corpus = await scopes.ResolveWritableAsync(rc.RequirePrincipal(), nameOrId, ct);
            return Answer(await review.ListAsync(corpus,
                new SelectionFilter(verdict, method, input, text, changed ?? false, rule, suggested ?? false),
                order ?? SelectionOrder.Closest, offset ?? 0, limit ?? 50, ct));
        }).Produces<SelectionDocumentPage>();

        // A POST for its body: fifty paths do not fit in a request line.
        g.MapPost("/excerpts", async (string nameOrId, SelectionExcerptRequest body, RequestContext rc, ScopeResolver scopes,
            SelectionReview review, CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;
            var corpus = await scopes.ResolveWritableAsync(rc.RequirePrincipal(), nameOrId, ct);
            return Answer(await review.ExcerptsAsync(corpus, body, ct));
        }).Produces<IReadOnlyList<SelectionExcerpt>>();

        g.MapGet("/history", async (string nameOrId, string path, RequestContext rc, ScopeResolver scopes,
            SelectionReview review, CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;
            var corpus = await scopes.ResolveWritableAsync(rc.RequirePrincipal(), nameOrId, ct);
            return Answer(await review.HistoryAsync(corpus, path, ct));
        }).Produces<IReadOnlyList<SelectionHistoryEntry>>();

        g.MapPost("/decisions", async (string nameOrId, SelectionDecisionRequest body, RequestContext rc,
            ScopeResolver scopes, SelectionService selections, CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;
            var corpus = await scopes.ResolveWritableAsync(rc.RequirePrincipal(), nameOrId, ct);
            return Answer(await selections.DecideAsync(corpus, body, rc.RequirePrincipal(), ct));
        }).Produces<SelectionView>();
    }

    private static IResult Answer<T>(ConfigOutcome<T> outcome) =>
        outcome.Refusal is { } refused ? refused.ToResult() : Results.Ok(outcome.Value);
}
