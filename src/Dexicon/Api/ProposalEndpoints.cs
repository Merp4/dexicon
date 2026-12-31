using Dexicon.Core.Auth;
using Dexicon.Infrastructure;

namespace Dexicon.Api;

/// <summary>
/// Deciding the removals and configuration changes agents have asked for. Administration only, and no key can
/// hold it (D-28), so a key that asked cannot also approve. See docs/decisions.md D-39 and D-56.
/// </summary>
public static class ProposalEndpoints
{
    /// <summary>How many a listing returns. The waiting ones are capped per key; decided ones are only a record.</summary>
    private const int ListMax = 200;

    public static void MapProposalEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/proposals").WithTags("Proposals");

        // Waiting ones by default, oldest first so none is buried. decided=true lists the rest, newest first.
        g.MapGet("/", async (bool? decided, RequestContext rc, ProposalService proposals, CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;
            return Results.Ok(await proposals.ListAsync(decided ?? false, ListMax, ct));
        }).Produces<IReadOnlyList<ProposalView>>();

        g.MapPost("/{id}/approve", async (string id, RequestContext rc, ProposalService proposals, CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;
            var approved = await proposals.ApproveAsync(id, ct);
            return approved.Refusal is { } refused ? refused.ToResult() : Results.Ok(approved.Value);
        }).Produces<ProposalView>();

        g.MapPost("/{id}/reject", async (string id, RequestContext rc, ProposalService proposals, CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;
            var rejected = await proposals.RejectAsync(id, ct);
            return rejected.Refusal is { } refused ? refused.ToResult() : Results.Ok(rejected.Value);
        }).Produces<ProposalView>();

        var changes = app.MapGroup("/api/config-requests").WithTags("Proposals");

        changes.MapGet("/", async (bool? decided, RequestContext rc, ConfigRequestService requests, CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;
            return Results.Ok(await requests.ListAsync(decided ?? false, ListMax, ct));
        }).Produces<IReadOnlyList<ConfigRequestView>>();

        // A POST like the source preview: it walks a folder. It saves and decides nothing.
        changes.MapPost("/{id}/preview", async (string id, RequestContext rc, ConfigRequestService requests,
            SourcePreviewer previewer, CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;
            var preview = await requests.PreviewAsync(id, previewer, ct);
            return preview.Refusal is { } refused ? refused.ToResult() : Results.Ok(preview.Value);
        }).Produces<SourcePreview>();

        changes.MapPost("/{id}/approve", async (string id, RequestContext rc, ConfigRequestService requests, CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;
            var approved = await requests.ApproveAsync(id, ct);
            return approved.Refusal is { } refused ? refused.ToResult() : Results.Ok(approved.Value);
        }).Produces<ConfigRequestView>();

        changes.MapPost("/{id}/reject", async (string id, RequestContext rc, ConfigRequestService requests, CancellationToken ct) =>
        {
            if (rc.RequireScope(Scopes.Admin) is { } denied) return denied;
            var rejected = await requests.RejectAsync(id, ct);
            return rejected.Refusal is { } refused ? refused.ToResult() : Results.Ok(rejected.Value);
        }).Produces<ConfigRequestView>();
    }
}
