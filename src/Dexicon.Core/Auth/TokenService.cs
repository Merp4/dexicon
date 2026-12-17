using System.Security.Cryptography;
using System.Text;
using Dexicon.Core.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Dexicon.Core.Auth;

public static class Scopes
{
    public const string Search = "search";
    public const string Ingest = "ingest";

    /// <summary>
    /// Create corpora, and add and change their sources and filters, over MCP. Not remove
    /// or delete anything, and not keys, the password or models, which stay the admin's.
    /// See docs/decisions.md D-36.
    /// </summary>
    public const string Configure = "configure";

    /// <summary>
    /// The tools <see cref="Configure"/> gives, with each change waiting for the administrator: nothing is
    /// created or changed until it is approved. <c>list_folders</c> answers at once. A key holds this or
    /// <see cref="Configure"/>, not both. See docs/decisions.md D-56.
    /// </summary>
    public const string ConfigureWithApproval = "configure-with-approval";

    /// <summary>
    /// Ask for a removal: a source, a chunk set, a document or a corpus. Nothing is removed until
    /// the administrator approves it, so this is weaker than any scope that can change the index.
    /// Independent of <see cref="Configure"/>: a key can hold either, both or neither. See
    /// docs/decisions.md D-39.
    /// </summary>
    public const string Propose = "propose";

    /// <summary>
    /// Detach an uploaded document from a corpus over the API, or (with <see cref="Ingest"/>) replace it by
    /// sending different content under its name, without a person deciding. The old document is deleted
    /// when no other corpus holds it.
    /// Sources, chunk sets and corpora stay the administrator's, and an agent reaches them through
    /// <see cref="Propose"/>. Independent of <see cref="Ingest"/>: adding and attaching documents
    /// does not carry it, and detaching does not need <see cref="Ingest"/>. See docs/decisions.md D-40 and D-43.
    /// </summary>
    public const string Destroy = "destroy";

    public const string Admin = "admin";

    public static readonly string[] All = [Search, Ingest, Configure, ConfigureWithApproval, Propose, Destroy, Admin];

    /// <summary>
    /// What a key may be issued with. <see cref="Admin"/> is absent deliberately: it comes
    /// from the password alone, so no credential sitting in an agent's configuration can
    /// delete a corpus or mint another key. See docs/decisions.md D-28 and D-36.
    /// </summary>
    public static readonly string[] Issuable = [Search, Ingest, Configure, ConfigureWithApproval, Propose, Destroy];

    /// <summary>
    /// What a key adopted from <c>DEXICON__BOOTSTRAP__TOKEN</c> holds, as docs/12 says. Not
    /// <see cref="Issuable"/>: <see cref="Configure"/> reaches every mounted folder (D-36), so
    /// it is granted on the Access page and never by a value sitting in <c>.env</c>, and
    /// <see cref="Propose"/> and <see cref="Destroy"/> are granted the same way, per key.
    /// </summary>
    public static readonly string[] Bootstrap = [Search, Ingest];
}

/// <summary>An authenticated caller. Carries no secret.</summary>
public sealed record Principal(string TokenId, string TokenName, IReadOnlySet<string> Scopes)
{
    /// <summary>The key's name, or "admin" for a password session. Used in scope errors.</summary>
    public string Name => TokenName;

    public bool Has(string scope) => Scopes.Contains(scope) || Scopes.Contains(Auth.Scopes.Admin);
}

public sealed record IssuedToken(string Id, string Secret)
{
    /// <summary>The full value the caller presents. Shown once and never stored.</summary>
    public string Presented => $"{TokenService.Prefix}{Id}_{Secret}";
}

/// <summary>
/// The only credential. Format <c>dex_&lt;id&gt;_&lt;secret&gt;</c>:
/// the prefix makes it greppable by secret scanners, the id lets the UI list and
/// revoke a token without storing its secret, and the secret is verified against a
/// PBKDF2 hash in constant time.
/// </summary>
public sealed class TokenService(CatalogDbContext db, TimeProvider clock)
{
    public const string Prefix = "dex_";
    private const int Iterations = 600_000;
    private const int SaltBytes = 32;
    private const int HashBytes = 32;
    private const int SecretBytes = 32;

    /// <summary>
    /// Issue a key. A key never carries <c>admin</c>: it is stripped here, as a backstop. The caller,
    /// <c>POST /api/tokens</c>, refuses a request that names it before it reaches this method.
    /// </summary>
    /// <param name="corpusIds">
    /// The corpora the key may reach, saved with it in one save. Null means every corpus
    /// (<see cref="ApiToken.AllCorpora"/>). A list, including an empty one, restricts the key to
    /// those corpora, and an empty list reaches none. The caller checks that they exist.
    /// </param>
    public async Task<(ApiToken Row, IssuedToken Issued)> CreateAsync(
        string name, IEnumerable<string> scopes, DateTime? expiresUtc,
        IReadOnlyCollection<string>? corpusIds = null, CancellationToken ct = default)
    {
        var built = Build(name, scopes, expiresUtc, corpusIds);
        await SaveAsync(built.Row, ct);
        return built;
    }

    /// <summary>Saves a key made by <see cref="Build"/>, with its corpora, in one save.</summary>
    public async Task SaveAsync(ApiToken row, CancellationToken ct = default)
    {
        db.Tokens.Add(row);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// A key and its secret, not yet saved. Hashing the secret is the cost of issuing a key, 600,000
    /// iterations, so a caller that has to hold a lock from checking the corpora to saving the key does
    /// the hashing here, before it takes the lock.
    /// </summary>
    public (ApiToken Row, IssuedToken Issued) Build(
        string name, IEnumerable<string> scopes, DateTime? expiresUtc, IReadOnlyCollection<string>? corpusIds = null)
    {
        var id = Ulid.NewUlid().ToString();
        var secret = Base64Url(RandomNumberGenerator.GetBytes(SecretBytes));
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);

        var row = new ApiToken
        {
            Id = id,
            Name = name,
            TokenHash = Hash(secret, salt),
            TokenSalt = salt,
            Scopes = KeyScopes(scopes),
            CreatedUtc = clock.GetUtcNow().UtcDateTime,
            ExpiresUtc = expiresUtc,
            AllCorpora = corpusIds is null,
        };

        foreach (var corpusId in (corpusIds ?? []).Distinct(StringComparer.Ordinal))
            row.Corpora.Add(new TokenCorpus { TokenId = id, CorpusId = corpusId });

        return (row, new IssuedToken(id, secret));
    }

    /// <summary>
    /// Verify a presented key. Returns null for every failure mode (unknown id, wrong
    /// secret, revoked, expired) because telling a caller which of those it was is free
    /// reconnaissance.
    /// </summary>
    public async Task<Principal?> VerifyAsync(string? presented, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(presented)) return null;
        if (!presented.StartsWith(Prefix, StringComparison.Ordinal)) return null;

        var rest = presented[Prefix.Length..];
        var sep = rest.IndexOf('_', StringComparison.Ordinal);
        if (sep <= 0 || sep == rest.Length - 1) return null;

        var id = rest[..sep];
        var secret = rest[(sep + 1)..];

        // AsNoTracking is load-bearing, not an optimisation. RevokeAsync and TouchAsync
        // use ExecuteUpdateAsync, which writes straight to the database and does NOT
        // update the change tracker. A tracked read therefore returns the stale entity,
        // with RevokedUtc still null, so a revoked token kept authenticating for the
        // lifetime of the DbContext. Caught by TokenRevokedAndExpiredStopVerifying.
        var row = await db.Tokens.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct);
        if (row is null) return null;
        if (!row.IsActive(clock.GetUtcNow().UtcDateTime)) return null;

        var candidate = Hash(secret, row.TokenSalt);
        if (!CryptographicOperations.FixedTimeEquals(candidate, row.TokenHash)) return null;

        return new Principal(row.Id, row.Name,
            row.Scopes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                      .Where(sc => !string.Equals(sc, Scopes.Admin, StringComparison.Ordinal))
                      .ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>
    /// Store a token whose secret the operator chose, rather than one we generated.
    /// Used only for <c>DEXICON__BOOTSTRAP__TOKEN</c>: scripted setup, and recovery
    /// when the one-time printed value is lost.
    ///
    /// The value must still be a well-formed <c>dex_&lt;id&gt;_&lt;secret&gt;</c>, so the
    /// same parser serves both paths and an operator cannot accidentally create a token
    /// the verifier will never recognise.
    ///
    /// A new key reaches every corpus. Re-adopting an id leaves its reach as it was.
    /// </summary>
    public async Task<ApiToken> AdoptAsync(string name, IEnumerable<string> scopes,
        string presented, CancellationToken ct = default)
    {
        if (!presented.StartsWith(Prefix, StringComparison.Ordinal))
            throw new ArgumentException($"A bootstrap token must start with '{Prefix}'.", nameof(presented));

        var rest = presented[Prefix.Length..];
        var sep = rest.IndexOf('_', StringComparison.Ordinal);
        if (sep <= 0 || sep == rest.Length - 1)
            throw new ArgumentException($"Expected the form {Prefix}<id>_<secret>.", nameof(presented));

        var id = rest[..sep];
        var secret = rest[(sep + 1)..];
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);

        var existing = await db.Tokens.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (existing is not null)
        {
            // Re-adopting the same id rotates its hash and un-revokes it, which is
            // exactly what "I lost access, put this value back" should do.
            existing.TokenHash = Hash(secret, salt);
            existing.TokenSalt = salt;
            existing.RevokedUtc = null;
            existing.ExpiresUtc = null;
            await db.SaveChangesAsync(ct);
            return existing;
        }

        var row = new ApiToken
        {
            Id = id,
            Name = name,
            TokenHash = Hash(secret, salt),
            TokenSalt = salt,
            Scopes = KeyScopes(scopes),
            CreatedUtc = clock.GetUtcNow().UtcDateTime,
            AllCorpora = true,
        };

        db.Tokens.Add(row);
        await db.SaveChangesAsync(ct);
        return row;
    }

    public async Task TouchAsync(string tokenId, CancellationToken ct = default)
    {
        await db.Tokens.Where(t => t.Id == tokenId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.LastUsedUtc, clock.GetUtcNow().UtcDateTime), ct);
    }

    public async Task<bool> RevokeAsync(string tokenId, CancellationToken ct = default)
    {
        var n = await db.Tokens.Where(t => t.Id == tokenId && t.RevokedUtc == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedUtc, clock.GetUtcNow().UtcDateTime), ct);
        return n > 0;
    }

    /// <summary>
    /// Replace a key's scopes, normalised as at issue, so an agent can be given or denied
    /// <c>ingest</c> or <c>configure</c> without being issued a new key and reconfigured.
    /// Returns false for a key that does not exist or is revoked. The caller evicts cached
    /// principals, since the scopes travel with one for up to its TTL.
    /// </summary>
    public async Task<bool> SetScopesAsync(string tokenId, IEnumerable<string> scopes, CancellationToken ct = default)
    {
        var normalised = KeyScopes(scopes);
        var n = await db.Tokens.Where(t => t.Id == tokenId && t.RevokedUtc == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Scopes, normalised), ct);
        return n > 0;
    }

    /// <summary>Whether a password has been set. False on a catalogue that predates one.</summary>
    public Task<bool> HasPasswordAsync(CancellationToken ct = default) =>
        db.AdminCredentials.AnyAsync(a => a.Id == AdminCredential.SingletonId, ct);

    /// <summary>
    /// Set or replace the administrator's password, hashed exactly as a key's secret is.
    /// </summary>
    public async Task SetPasswordAsync(string password, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(password))
            throw new ArgumentException("The admin password cannot be blank.", nameof(password));

        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var row = await db.AdminCredentials.FirstOrDefaultAsync(a => a.Id == AdminCredential.SingletonId, ct);

        if (row is null)
        {
            db.AdminCredentials.Add(new AdminCredential
            {
                Id = AdminCredential.SingletonId,
                PasswordHash = Hash(password, salt),
                PasswordSalt = salt,
                UpdatedUtc = clock.GetUtcNow().UtcDateTime,
            });
        }
        else
        {
            row.PasswordHash = Hash(password, salt);
            row.PasswordSalt = salt;
            row.UpdatedUtc = clock.GetUtcNow().UtcDateTime;
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Verify the administrator's password in constant time.
    ///
    /// The PBKDF2 cost is the point as much as the hashing is: at 600k iterations each
    /// attempt costs real work, which is half of what stands between a chosen password and
    /// a guessing loop. The other half is the throttle on the endpoint that calls this.
    /// </summary>
    public async Task<bool> VerifyPasswordAsync(string? password, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(password)) return false;

        var row = await db.AdminCredentials.AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == AdminCredential.SingletonId, ct);
        if (row is null) return false;

        var candidate = Hash(password, row.PasswordSalt);
        return CryptographicOperations.FixedTimeEquals(candidate, row.PasswordHash);
    }

    /// <summary>Normalise requested scopes to those a key may hold.</summary>
    private static string KeyScopes(IEnumerable<string> scopes) =>
        string.Join(',', scopes
            .Select(s => s.Trim().ToLowerInvariant())
            .Where(s => Scopes.Issuable.Contains(s, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal));

    private static byte[] Hash(string secret, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(secret), salt, Iterations, HashAlgorithmName.SHA256, HashBytes);

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
