using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Dexicon.Api;
using Dexicon.Core.Auth;
using Microsoft.Extensions.Caching.Memory;

namespace Dexicon.Infrastructure;

/// <summary>The authenticated caller for this request.</summary>
public sealed partial class RequestContext
{
    public Principal? Principal { get; set; }

    /// <summary>The address the caller reached the server at (<see cref="AddressOf"/>), or null when unknown.</summary>
    public string? Address { get; set; }

    public Principal RequirePrincipal() => Principal
        ?? throw new InvalidOperationException("Request reached a handler with no principal.");

    /// <summary>
    /// The scheme, host and port of a request, such as <c>http://nas.local:9000</c>, or null when neither header
    /// holds one. <c>Origin</c> comes first: a browser sends the address the person sees, which is https behind a
    /// proxy that forwards plain http. Both headers are the caller's text and the result goes into a shell command,
    /// so only the characters an address needs are accepted.
    /// </summary>
    internal static string? AddressOf(HttpRequest request)
    {
        var origin = request.Headers.Origin.ToString();
        if (AddressPattern().IsMatch(origin)) return origin;

        // A script sends no Origin. Behind a proxy that ends TLS the request arrives as http, and a command with http
        // in it would send the key in clear. The header can only raise the scheme to https.
        // With several proxies the header is a list, and the first entry is the one the caller reached.
        var https = request.Headers["X-Forwarded-Proto"].ToString().Split(',')[0].Trim()
            .Equals("https", StringComparison.OrdinalIgnoreCase);
        var host = $"{(https ? "https" : request.Scheme)}://{request.Host.Value}";
        return AddressPattern().IsMatch(host) ? host : null;
    }

    [GeneratedRegex(@"\Ahttps?://([A-Za-z0-9._-]{1,253}|\[[0-9A-Fa-f:.]{2,45}\])(:[0-9]{1,5})?\z")]
    private static partial Regex AddressPattern();
}

/// <summary>
/// Bearer in, principal out. Runs ahead of everything except the health probes, the SPA's
/// static files and the login endpoint.
///
/// Two kinds of bearer reach here. A <c>dexs_</c> value is an admin session, verified in
/// memory and carrying the <c>admin</c> scope. A <c>dex_</c> value is an agent's key,
/// verified against the catalogue and carrying one or more of <c>search</c>,
/// <c>ingest</c>, <c>configure</c>, <c>configure-with-approval</c>, <c>propose</c> and <c>destroy</c> (D-36,
/// D-39, D-40, D-56).
/// Which corpora a key may reach is not decided here: it is read per request by
/// <see cref="Dexicon.Core.Auth.ScopeResolver"/>, so that a change in the UI is not held
/// behind this cache's TTL. See docs/decisions.md D-28.
/// </summary>
public sealed class DexiconAuthMiddleware(
    RequestDelegate next, IMemoryCache cache, IPrincipalEvictor evictor, ILogger<DexiconAuthMiddleware> log)
{
    private static readonly TimeSpan PrincipalTtl = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Container and load-balancer probes only. NOT bare "/healthz": that one reports
    /// endpoints, model names and job state, so it authenticates like everything else.
    /// Prefix-matching the whole "/healthz" family would have made the detailed
    /// endpoint permanently unreachable, because it would skip the middleware, arrive with no
    /// principal, and then fail its own scope check.
    /// </summary>
    private static readonly string[] AnonymousExact =
    [
        "/healthz/live", "/healthz/ready", "/favicon.ico", "/index.html", "/robots.txt",
        // Signing in cannot require being signed in. The handler is throttled instead, and
        // signing out only ever revokes a session whose value the caller already holds.
        "/api/session",
    ];

    private static readonly string[] AnonymousPrefixes = ["/assets/"];

    /// <summary>
    /// Whether a path is served without a token. Public because the OpenAPI document has
    /// to describe the same rule: keeping a second list over there is how a document ends
    /// up documenting a version of the rule that no longer exists.
    /// </summary>
    public static bool IsAnonymous(string path) =>
        path == "/"
        || AnonymousExact.Contains(path, StringComparer.OrdinalIgnoreCase)
        || AnonymousPrefixes.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>The credential in the request's <c>Authorization: Bearer</c> header, or null.</summary>
    internal static string? BearerOf(HttpRequest request)
    {
        var header = request.Headers.Authorization.FirstOrDefault();
        return header is not null && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? header["Bearer ".Length..].Trim()
            : null;
    }

    public async Task InvokeAsync(
        HttpContext ctx, TokenService tokens, AdminSessions sessions, RequestContext request)
    {
        var path = ctx.Request.Path.Value ?? "/";

        if (IsAnonymous(path))
        {
            await next(ctx);
            return;
        }

        var presented = BearerOf(ctx.Request);

        if (string.IsNullOrEmpty(presented))
        {
            await Problem(ctx, StatusCodes.Status401Unauthorized, "Missing credentials",
                "Provide a key: Authorization: Bearer dex_…, or sign in at / for the UI.");
            return;
        }

        // An admin session is held in memory, so it costs a dictionary lookup and is not
        // worth caching. Checked first because the prefixes are disjoint and a session
        // value must never reach the key verifier, where it would be a database round trip
        // that can only fail.
        var principal = sessions.Verify(presented);

        if (principal is null)
        {
            // PBKDF2 at 600k iterations on every MCP call would dominate the cost of a
            // search, so verified principals are cached briefly. Revocation punches
            // through by moving the generation rather than waiting for the TTL.
            //
            // Filed under the generation this request began in. A revocation or a scope
            // change can land while this reads the row and hashes, and the principal it read
            // would then be written after the eviction. Under the old
            // generation it is never read again: every request that begins after the eviction
            // looks under the new one. A check before the write instead left the same gap
            // between the check and the write.
            var cacheKey = PrincipalCacheKey(presented, evictor.Generation);
            if (!cache.TryGetValue(cacheKey, out principal) || principal is null)
            {
                principal = await tokens.VerifyAsync(presented, ctx.RequestAborted);
                if (principal is not null) cache.Set(cacheKey, principal, PrincipalTtl);
            }
        }

        if (principal is null)
        {
            // Which caller, not which credential. A rejection said only the path, so a
            // browser tab left open on an expired session and a credential being guessed
            // wrote the identical line, and a log full of them answered neither
            // question: not how many callers, not whether it was always the same one.
            log.LogWarning(
                "Rejected request to {Path} from {Remote} ({Agent}), credential {Digest}: "
                + "invalid, revoked or expired",
                OneLine(path),
                ctx.Connection.RemoteIpAddress?.ToString() ?? "an unknown address",
                Agent(ctx.Request.Headers.UserAgent.FirstOrDefault()),
                CallerDigest(presented));
            await Problem(ctx, StatusCodes.Status401Unauthorized, "Invalid credentials",
                "The credential was not recognised, or it has been revoked or has expired.");
            return;
        }

        request.Principal = principal;
        request.Address = RequestContext.AddressOf(ctx.Request);

        ctx.Response.OnStarting(() =>
        {
            // Audit line. The credential's id and name, never its value.
            //
            // The method goes through OneLine like everything else the caller supplies.
            // Kestrel will not accept a method with a control character in it, so this
            // one cannot fire today; applying the rule to every caller-supplied field on
            // the line is still cheaper to read than a per-field argument about which
            // parser already validated what, and it survives the server being swapped.
            log.LogInformation("{Method} {Path} -> {Status} (caller {TokenId} '{TokenName}')",
                OneLine(ctx.Request.Method), OneLine(path), ctx.Response.StatusCode,
                OneLine(principal.TokenId), OneLine(principal.TokenName));
            return Task.CompletedTask;
        });

        await next(ctx);

        // Sessions have no row to touch, and writing one per admin request would be a
        // database write on every page of the UI.
        if (!presented.StartsWith(AdminSessions.Prefix, StringComparison.Ordinal))
            _ = tokens.TouchAsync(principal.TokenId, CancellationToken.None);
    }

    /// <summary>
    /// The key a verified principal is cached under, for the TTL above.
    ///
    /// SHA-256 over the whole presented token, NOT <c>string.GetHashCode</c>. The key used
    /// to be a 32-bit non-cryptographic hash plus the token's length, and a collision in
    /// that space does not return a stale value; it returns another caller's
    /// authenticated principal, with verification skipped. .NET randomises string hashing
    /// per process, so the collisions could not be found offline; that is a reason it was
    /// hard to exploit and not a reason it was sound.
    ///
    /// A digest of a sixty-character string costs nothing against the 600k-iteration
    /// PBKDF2 this cache exists to avoid, and the token itself never becomes the key,
    /// because cache keys turn up in dumps and diagnostics and a credential should not.
    /// </summary>
    internal static string PrincipalCacheKey(string presented) =>
        "principal::" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(presented)));

    /// <summary>The key for a principal verified in <paramref name="generation"/> of the cache.</summary>
    internal static string PrincipalCacheKey(string presented, long generation) =>
        $"{PrincipalCacheKey(presented)}::{generation}";

    /// <summary>
    /// A short one-way mark for a credential that was rejected, so repeats can be
    /// counted without the credential being written down.
    ///
    /// Eight hex characters, which is 32 bits and deliberately narrow. The question it
    /// answers is "one caller retrying, or many", and at that width collisions are
    /// common enough that the mark is worth nothing to anyone reading the logs who
    /// wanted to confirm a guess. The full digest would answer the same question and be
    /// a confirmation oracle for any credential someone could think of.
    /// </summary>
    internal static string CallerDigest(string presented) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(presented)))[..8];

    /// <summary>
    /// The caller's own description of itself, which is the field that separates a stale
    /// browser tab from a script, and is worth more than either of the other two.
    ///
    /// Capped, because it is whatever the caller sent and a rejected request is the one
    /// path an unauthenticated caller can reach: uncapped, a kilobyte of user agent per
    /// poll is theirs to write into the audit trail. Cut before <see cref="OneLine"/>,
    /// so the cost of the pass is bounded by the cap and not by what was sent.
    /// </summary>
    internal static string Agent(string? header) =>
        string.IsNullOrWhiteSpace(header) ? "no user agent"
        : header.Length <= AgentMax ? OneLine(header)
        : OneLine(header[..AgentMax]) + "…";

    private const int AgentMax = 120;

    /// <summary>
    /// One log line, whatever the caller sent.
    ///
    /// A request path arrives URL-decoded, so <c>%0A</c> in it is a real newline by the
    /// time it reaches here, and a newline inside an entry lets the caller append a line
    /// that reads as the server's own. The same goes for the user-agent header, for a
    /// key's name, and for its id, which is generated for a key created through the API
    /// but is whatever <c>DEXICON__BOOTSTRAP__TOKEN</c> carried for one adopted from the
    /// environment.
    ///
    /// The console sink renders message properties with <c>{Message:j}</c>, which quotes
    /// and escapes a string, so that output is already safe — see
    /// <c>LogOutput.ConsoleTemplate</c>. That is the sink's formatting and not this
    /// code's decision, and it covers one sink: a second one configured later, or that
    /// format specifier dropped, silently restores the hole. The value is held here
    /// instead, where the caller's text is known to be the caller's.
    ///
    /// Replaced rather than removed, and with U+FFFD, so a path that was odd still reads
    /// as odd rather than as a path somebody sent.
    ///
    /// The line breaks go through <see cref="string.Replace(string, string)"/> by
    /// name, and a CRLF is one line break with one marker. Written as one pass over code
    /// points it reads better and does the same thing, but CodeQL's <c>cs/log-forging</c>
    /// recognises the Replace form as the barrier and nothing else, so folding these lines
    /// into the pass below reopens the alert without changing the behaviour.
    ///
    /// <see cref="LogText.Neutralise"/> then takes the rest, which the Replace calls do not
    /// cover: the other control characters (an escape sequence reaching a terminal that
    /// tails the log is the same trick by another route, and <c>\u001B[2J</c> clears its
    /// screen), the C1 controls, and the format characters that hide text or reverse its
    /// direction. Each code point is one marker, a tab included.
    /// </summary>
    internal static string OneLine(string value)
    {
        // U+2028 and U+2029 end a line for many readers; they are replaced here by name so that the
        // barrier above covers every line break, and again by the pass below as separators.
        var held = value.Replace("\r\n", ReplacementText, StringComparison.Ordinal)
                        .Replace("\r", ReplacementText, StringComparison.Ordinal)
                        .Replace("\n", ReplacementText, StringComparison.Ordinal)
                        .Replace("\u2028", ReplacementText, StringComparison.Ordinal)
                        .Replace("\u2029", ReplacementText, StringComparison.Ordinal);

        return LogText.Neutralise(held, includeC0: true);
    }

    private const string ReplacementText = "�";

    private static Task Problem(HttpContext ctx, int status, string title, string detail)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/problem+json";
        return ctx.Response.WriteAsJsonAsync(new { type = "about:blank", title, status, detail });
    }
}

public static class AuthExtensions
{
    public static IApplicationBuilder UseDexiconAuth(this IApplicationBuilder app) =>
        app.UseMiddleware<DexiconAuthMiddleware>();

    /// <summary>Guard an endpoint on a scope. Returns null when allowed.</summary>
    public static IResult? RequireScope(this RequestContext ctx, string scope)
    {
        var principal = ctx.Principal;
        if (principal is null)
            return Results.Problem(title: "Not authenticated", statusCode: StatusCodes.Status401Unauthorized);

        // Administration is the password's and no key can be given it. Any other scope can be added to
        // the key on the Access page, which is what the caller needs to be told.
        return principal.Has(scope)
            ? null
            : Results.Problem(
                title: "Insufficient scope",
                detail: $"This key has [{string.Join(", ", principal.Scopes)}] and needs '{scope}'. " +
                        (scope == Scopes.Admin
                            ? "Only the admin password allows this, so sign in to the web UI."
                            : "Whoever runs Dexicon can grant it on the Access page."),
                statusCode: StatusCodes.Status403Forbidden);
    }
}
