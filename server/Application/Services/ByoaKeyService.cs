using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>Who a BYOA key acts as: the review viewer that made it (GitHub #113).</summary>
/// <param name="RepositoryKeys">The repositories the owner could reach; null means every repository.</param>
public sealed record ByoaKeyOwner(string Login, string Identity, string? DisplayName, string? Issuer, IReadOnlySet<string>? RepositoryKeys);

/// <summary>An authenticated key: everything the request pipeline needs without reading the row again.</summary>
public sealed record ByoaKeyIdentity(
    Guid Id,
    string Name,
    string Prefix,
    IReadOnlyList<string> Scopes,
    string OwnerLogin,
    string OwnerIdentity,
    string? OwnerDisplayName,
    string? OwnerIssuer,
    IReadOnlySet<string>? RepositoryKeys,
    int RateLimitPerMinute,
    DateTime? ExpiresAt);

/// <summary>The answer to a presented key: the identity, or a failure code and a message that never repeats the key.</summary>
public sealed record ByoaKeyAuthResult(ByoaKeyIdentity? Key, string? FailureCode, string? FailureMessage)
{
    public bool Succeeded => Key is not null;

    public static ByoaKeyAuthResult Fail(string code, string message) => new(null, code, message);
}

/// <summary>
/// One request to record against a key (GitHub #113 audit). <see cref="Agent"/> (GitHub #133) is the raw
/// <c>X-Antiphon-Agent</c> header; <see cref="ByoaKeyService.RecordRequestAsync"/> keeps it only when
/// <see cref="ByoaAuth.SanitizeAgent"/> accepts it.
/// </summary>
public sealed record ByoaKeyRequestRecord(
    Guid KeyId,
    string OwnerLogin,
    string Method,
    string Path,
    int StatusCode,
    string? Scope,
    string Outcome,
    Guid? ReviewRunId,
    DateTime At,
    long DurationMs,
    IReadOnlyList<string?>? Agent = null);

/// <summary>
/// GitHub #113: personal BYOA keys. A signed-in person makes keys for themselves (never with a key), lists and revokes
/// their own, and reads each key's request history. The key is returned once at creation; only its SHA-256 is stored and
/// neither is ever logged or returned again. Authentication finds the row by the key's prefix and compares hashes in
/// constant time; unknown, malformed, revoked, expired and wrong-issuer keys are refused.
/// </summary>
public sealed class ByoaKeyService
{
    public const string FailureInvalid = "byoa_key_invalid";
    public const string FailureRevoked = "byoa_key_revoked";
    public const string FailureExpired = "byoa_key_expired";
    public const string FailureIssuer = "byoa_key_issuer_mismatch";

    public const string OutcomeAllowed = "allowed";
    public const string OutcomeScopeDenied = "scope_denied";
    public const string OutcomeRateLimited = "rate_limited";

    private const int MaxHistory = 500;

    private readonly AppDbContext _db;
    private readonly TimeProvider _time;
    private readonly IOptionsMonitor<ByoaSettings> _settings;
    private readonly ILogger<ByoaKeyService> _logger;

    public ByoaKeyService(AppDbContext db, TimeProvider time, IOptionsMonitor<ByoaSettings> settings, ILogger<ByoaKeyService> logger)
    {
        _db = db;
        _time = time;
        _settings = settings;
        _logger = logger;
    }

    public async Task<ByoaKeyCreatedDto> CreateAsync(ByoaKeyOwner owner, CreateByoaKeyRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(owner.Login))
            throw new ForbiddenException("A BYOA key needs a signed-in person to act as.", "byoa_owner_required");

        var settings = _settings.CurrentValue.Keys;
        var now = UtcNow();
        var name = (request.Name ?? string.Empty).Trim();
        if (name.Length == 0 && request.OneOff)
            name = $"one-off copy {now:yyyy-MM-dd HH:mm}Z";
        if (name.Length is 0 or > ByoaKey.NameMaxLength)
            throw new ValidationException("name", $"A key needs a name of 1 to {ByoaKey.NameMaxLength} characters (which agent or machine is it for?).");

        var scopes = ByoaScopes.Normalize(request.Scopes);
        var expiresAt = ResolveExpiry(request, settings, now);
        var rate = request.RateLimitPerMinute ?? settings.DefaultRateLimitPerMinute;
        if (rate < 1 || rate > settings.MaxRateLimitPerMinute)
            throw new ValidationException("rateLimitPerMinute", $"The rate limit must be between 1 and {settings.MaxRateLimitPerMinute} requests per minute.");

        var active = await _db.ByoaKeys.AsNoTracking()
            .CountAsync(k => k.OwnerLogin == owner.Login && k.RevokedAt == null && (k.ExpiresAt == null || k.ExpiresAt > now), ct);
        if (active >= settings.MaxActiveKeysPerOwner)
            throw new ConflictException($"You already hold {active} active BYOA keys (the limit is {settings.MaxActiveKeysPerOwner}). Revoke one first.", "byoa_key_limit");

        var (secret, prefix, hash) = ByoaKeyFormat.Generate();
        var row = new ByoaKey
        {
            Id = Guid.NewGuid(),
            Name = name,
            Prefix = prefix,
            KeyHash = hash,
            ScopesJson = JsonSerializer.Serialize(scopes),
            OwnerLogin = Truncate(owner.Login, ByoaKey.LoginMaxLength),
            OwnerIdentity = Truncate(string.IsNullOrWhiteSpace(owner.Identity) ? owner.Login : owner.Identity, ByoaKey.LoginMaxLength),
            OwnerDisplayName = owner.DisplayName is null ? null : Truncate(owner.DisplayName, ByoaKey.LoginMaxLength),
            OwnerIssuer = owner.Issuer is null ? null : Truncate(owner.Issuer, ByoaKey.IssuerMaxLength),
            RepositoryKeysJson = owner.RepositoryKeys is null ? null : JsonSerializer.Serialize(owner.RepositoryKeys.Order(StringComparer.Ordinal)),
            RateLimitPerMinute = rate,
            OneOff = request.OneOff,
            CreatedAt = now,
            ExpiresAt = expiresAt,
        };
        _db.ByoaKeys.Add(row);
        await _db.SaveChangesAsync(ct);

        // Never the key or its hash: name, prefix, scopes and lifetime only.
        _logger.LogInformation("BYOA key '{Name}' ({Prefix}) made by {Owner} with scopes {Scopes}, expires {ExpiresAt}",
            row.Name, row.Prefix, row.OwnerLogin, string.Join(",", scopes), row.ExpiresAt?.ToString("O") ?? "never");

        return new ByoaKeyCreatedDto(ToDto(row, now), secret, ByoaKeyFormat.EnvironmentVariable, ByoaAuth.HeaderName);
    }

    public async Task<IReadOnlyList<ByoaKeyDto>> ListAsync(string ownerLogin, CancellationToken ct)
    {
        var now = UtcNow();
        var rows = await _db.ByoaKeys.AsNoTracking()
            .Where(k => k.OwnerLogin == ownerLogin)
            .OrderByDescending(k => k.CreatedAt)
            .ToListAsync(ct);
        return rows.Select(r => ToDto(r, now)).ToList();
    }

    public async Task<ByoaKeyDto> RevokeAsync(string ownerLogin, Guid id, CancellationToken ct)
    {
        var row = await _db.ByoaKeys.FirstOrDefaultAsync(k => k.Id == id && k.OwnerLogin == ownerLogin, ct)
                  ?? throw new NotFoundException("BYOA key", id);
        if (row.RevokedAt is null)
        {
            row.RevokedAt = UtcNow();
            await _db.SaveChangesAsync(ct);
            _logger.LogWarning("BYOA key '{Name}' ({Prefix}) revoked by {Owner}", row.Name, row.Prefix, ownerLogin);
        }

        return ToDto(row, UtcNow());
    }

    public async Task<IReadOnlyList<ByoaKeyRequestDto>> ListRequestsAsync(string ownerLogin, Guid id, int? limit, CancellationToken ct)
    {
        var key = await _db.ByoaKeys.AsNoTracking().FirstOrDefaultAsync(k => k.Id == id && k.OwnerLogin == ownerLogin, ct)
                  ?? throw new NotFoundException("BYOA key", id);
        var take = Math.Clamp(limit ?? 100, 1, MaxHistory);
        var rows = await _db.ByoaKeyRequests.AsNoTracking()
            .Where(r => r.KeyId == key.Id)
            .OrderByDescending(r => r.At)
            .Take(take)
            .ToListAsync(ct);
        return rows.Select(r => ToRequestDto(r, key)).ToList();
    }

    /// <summary>Requests made with any key against one review run, newest first (the run's Timeline "via BYOA" list).</summary>
    public async Task<IReadOnlyList<ByoaKeyRequestDto>> ListRunActivityAsync(Guid reviewRunId, int? limit, CancellationToken ct)
    {
        var take = Math.Clamp(limit ?? 100, 1, MaxHistory);
        var rows = await _db.ByoaKeyRequests.AsNoTracking()
            .Include(r => r.Key)
            .Where(r => r.ReviewRunId == reviewRunId)
            .OrderByDescending(r => r.At)
            .Take(take)
            .ToListAsync(ct);
        return rows.Select(r => ToRequestDto(r, r.Key)).ToList();
    }

    /// <summary>
    /// Checks a presented key. <paramref name="currentIssuer"/> is the sign-in issuer when GitHub sign-in is on; a key
    /// made under another issuer, or with no issuer, is then refused.
    /// </summary>
    public async Task<ByoaKeyAuthResult> AuthenticateAsync(string? presented, string? currentIssuer, CancellationToken ct)
    {
        var prefix = ByoaKeyFormat.PrefixOf(presented);
        if (prefix is null)
            return ByoaKeyAuthResult.Fail(FailureInvalid, "The request's key (X-Antiphon-Api-Key or Authorization: Bearer) is not a BYOA key.");

        var candidates = await _db.ByoaKeys.AsNoTracking().Where(k => k.Prefix == prefix).ToListAsync(ct);
        ByoaKey? match = null;
        foreach (var candidate in candidates)
        {
            // Every candidate is compared, in constant time, so the timing does not say which one matched.
            if (ByoaKeyFormat.Matches(presented!, candidate.KeyHash))
                match = candidate;
        }

        if (match is null)
            return ByoaKeyAuthResult.Fail(FailureInvalid, "The BYOA key is not known to this instance.");
        if (match.RevokedAt is not null)
            return ByoaKeyAuthResult.Fail(FailureRevoked, $"The BYOA key '{match.Name}' was revoked.");
        var now = UtcNow();
        if (match.ExpiresAt is { } expires && expires <= now)
            return ByoaKeyAuthResult.Fail(FailureExpired, $"The BYOA key '{match.Name}' expired at {expires:O}.");
        if (currentIssuer is not null && !string.Equals(match.OwnerIssuer, currentIssuer, StringComparison.Ordinal))
            return ByoaKeyAuthResult.Fail(FailureIssuer, $"The BYOA key '{match.Name}' was made under another sign-in; make a new one.");

        return new ByoaKeyAuthResult(ToIdentity(match), null, null);
    }

    /// <summary>Records one request against its key and bumps the key's last-used time and request count.</summary>
    public async Task RecordRequestAsync(ByoaKeyRequestRecord record, CancellationToken ct)
    {
        _db.ByoaKeyRequests.Add(new ByoaKeyRequest
        {
            Id = Guid.NewGuid(),
            KeyId = record.KeyId,
            OwnerLogin = Truncate(record.OwnerLogin, ByoaKey.LoginMaxLength),
            Method = Truncate(record.Method.ToUpperInvariant(), ByoaKeyRequest.MethodMaxLength),
            Path = Truncate(record.Path, ByoaKeyRequest.PathMaxLength),
            StatusCode = record.StatusCode,
            Scope = record.Scope is null ? null : Truncate(record.Scope, ByoaKeyRequest.ScopeMaxLength),
            Outcome = Truncate(record.Outcome, ByoaKeyRequest.OutcomeMaxLength),
            ReviewRunId = record.ReviewRunId,
            At = record.At,
            DurationMs = record.DurationMs,
            Agent = ByoaAuth.SanitizeAgent(record.Agent),
        });
        await _db.SaveChangesAsync(ct);
        await _db.ByoaKeys.Where(k => k.Id == record.KeyId)
            .ExecuteUpdateAsync(set => set
                .SetProperty(k => k.RequestCount, k => k.RequestCount + 1)
                .SetProperty(k => k.LastUsedAt, record.At), ct);
    }

    private static DateTime? ResolveExpiry(CreateByoaKeyRequest request, ByoaKeySettings settings, DateTime now)
    {
        if (request.ExpiresInMinutes is < 1)
            throw new ValidationException("expiresInMinutes", "A lifetime must be at least one minute.");
        if (request.NeverExpires && request.ExpiresInMinutes is not null)
            throw new ValidationException("expiresInMinutes", "Pick a lifetime or neverExpires, not both.");

        TimeSpan? lifetime = request.ExpiresInMinutes is { } minutes
            ? TimeSpan.FromMinutes(minutes)
            : request.NeverExpires ? null : settings.DefaultLifetime;

        if (request.OneOff)
        {
            var cap = TimeSpan.FromMinutes(settings.OneOffLifetimeMinutes);
            lifetime = lifetime is null || lifetime > cap ? cap : lifetime;
        }

        if (settings.MaxLifetime is { } max)
        {
            if (lifetime is null)
                throw new ValidationException("expiresInMinutes", $"This instance needs every key to expire within {max} (Byoa:Keys:MaxLifetime).");
            if (lifetime > max)
                throw new ValidationException("expiresInMinutes", $"The longest lifetime this instance allows is {max} (Byoa:Keys:MaxLifetime).");
        }

        return lifetime is null ? null : now + lifetime.Value;
    }

    private static ByoaKeyIdentity ToIdentity(ByoaKey row) => new(
        row.Id,
        row.Name,
        row.Prefix,
        ParseScopes(row.ScopesJson),
        row.OwnerLogin,
        row.OwnerIdentity,
        row.OwnerDisplayName,
        row.OwnerIssuer,
        row.RepositoryKeysJson is null
            ? null
            : (JsonSerializer.Deserialize<string[]>(row.RepositoryKeysJson) ?? []).ToHashSet(StringComparer.Ordinal),
        row.RateLimitPerMinute,
        row.ExpiresAt);

    /// <summary>Unreadable stored scopes are no scopes: the key then reaches only the any-key routes (fail closed).</summary>
    private static IReadOnlyList<string> ParseScopes(string json)
    {
        try
        {
            return (JsonSerializer.Deserialize<string[]>(json) ?? []).Where(ByoaScopes.IsKnown).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static ByoaKeyDto ToDto(ByoaKey row, DateTime now) => new(
        row.Id,
        row.Name,
        row.Prefix,
        ParseScopes(row.ScopesJson),
        row.OwnerLogin,
        row.OwnerDisplayName,
        row.RateLimitPerMinute,
        row.OneOff,
        row.CreatedAt,
        row.ExpiresAt,
        row.RevokedAt,
        row.LastUsedAt,
        row.RequestCount,
        row.RevokedAt is not null ? "revoked" : row.ExpiresAt is { } e && e <= now ? "expired" : "active");

    private static ByoaKeyRequestDto ToRequestDto(ByoaKeyRequest row, ByoaKey? key) => new(
        row.Id,
        row.KeyId,
        key?.Name ?? string.Empty,
        key?.Prefix ?? string.Empty,
        row.OwnerLogin,
        row.Method,
        row.Path,
        row.StatusCode,
        row.Scope,
        row.Outcome,
        row.ReviewRunId,
        row.At,
        row.DurationMs,
        row.Agent);

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;
}
