using System.Diagnostics;
using System.Security.Cryptography;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #159: user-managed LLM credentials (<c>/api/credentials</c>). The signed-in user (or a team they are in) adds a key, which is
/// sealed with its own data key and stored (<see cref="ReviewStoredCredentialVault"/>); the value is write-only, never returned,
/// logged or put in an event: only its fingerprint is. Owners list, rotate, re-scope, test and revoke their credentials;
/// instance administrators see every credential's metadata (never a value) and may revoke any. Each create, rotate, scope change,
/// test, revoke and re-wrap is audited (<see cref="ReviewStoredCredentialEvent"/>); each run's use is audited when its first step
/// reads the credential (<see cref="ReviewCredentialResolver"/>). A BYOA key may do none of this.
/// </summary>
public sealed class ReviewStoredCredentialService(
    IReviewStoredCredentialStore store,
    ReviewStoredCredentialVault vault,
    ReviewViewer viewer,
    ReviewReadScope reads,
    IOptionsMonitor<ReviewCredentialSettings> settings,
    ReviewCredentialKeys liveKeys,
    ReviewCredentialTestLimiter limiter,
    TimeProvider time,
    ILogger<ReviewStoredCredentialService> logger,
    IEnumerable<ICompletionModel>? models = null,
    IOptions<ReviewCompletionSettings>? completions = null)
{
    public const int MaxValueLength = 8192;
    public const int MaxListEntries = 50;
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(60);
    private const string TestInstructions = "This is a connectivity test. Reply with the single word OK.";

    private bool IsAdmin => ReviewService.IsCredentialAdmin(reads, viewer);

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    private ReviewCredentialStoreSettings Options => settings.CurrentValue.Store;

    public async Task<IReadOnlyList<ReviewStoredCredentialDto>> ListAsync(CancellationToken ct)
    {
        RefuseByoa();
        var admin = IsAdmin;
        var visible = (await store.ListAsync(ct)).Where(c => admin || ReviewStoredCredentialRules.Manages(c, viewer)).ToList();
        var usage = await store.UsageAsync(visible.Select(c => c.ProfileName).ToList(), ct);
        var result = new List<ReviewStoredCredentialDto>();
        foreach (var credential in visible)
            result.Add(await ToDtoAsync(credential, usage, admin, ct));
        return result;
    }

    public async Task<ReviewStoredCredentialDto> GetAsync(Guid id, CancellationToken ct)
    {
        RefuseByoa();
        var credential = await VisibleAsync(id, tracked: false, ct);
        return await ToDtoAsync(credential, ct);
    }

    public async Task<IReadOnlyList<ReviewStoredCredentialEventDto>> EventsAsync(Guid id, int? limit, CancellationToken ct)
    {
        RefuseByoa();
        await VisibleAsync(id, tracked: false, ct);
        return (await store.EventsAsync(id, limit ?? 100, ct))
            .Select(e => new ReviewStoredCredentialEventDto(e.Id, e.Action, e.Actor, e.RunId, e.Detail, e.CreatedAt)).ToList();
    }

    public async Task<ReviewStoredCredentialDto> CreateAsync(CreateStoredCredentialRequest request, CancellationToken ct)
    {
        RefuseByoa();
        RequireEnabled();
        var name = RequiredText("name", request.Name, 100);
        var value = ValidValue(request.Value);
        var team = Trimmed(request.OwnerTeam);
        if (team is not null && !viewer.Teams.Contains(team, StringComparer.OrdinalIgnoreCase) && !IsAdmin)
            throw new ForbiddenException($"You are not in team '{team}', so you cannot add a credential for it.", "llm_credential_team_required");
        var credential = new ReviewStoredCredential
        {
            Id = Guid.NewGuid(),
            Name = name,
            OwnerKind = team is null ? ReviewStoredCredential.UserOwner : ReviewStoredCredential.TeamOwner,
            Owner = team ?? viewer.Login,
            Provider = Trimmed(request.Provider) is { } provider ? Bounded("provider", provider, 64) : "custom",
            CreatedBy = viewer.Login,
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        ApplyScope(credential, request.BaseUrl, request.AllowedRepos, request.AllowedProviders, request.AllowedBaseUrls, request.ExpiresAt,
            clearExpiry: false, request.SpendCapUsd, request.SpendCapDays, clearCap: false, request.OwnerRunsOnly);

        var owned = (await store.ListAsync(ct)).Count(c => c.RevokedAt is null && c.OwnerKind == credential.OwnerKind
            && string.Equals(c.Owner, credential.Owner, StringComparison.OrdinalIgnoreCase));
        if (owned >= Options.MaxPerOwner)
            throw new ConflictException($"{credential.OwnerKind} '{credential.Owner}' already holds {owned} active credentials "
                + $"(Review:Credentials:Store:MaxPerOwner is {Options.MaxPerOwner}); revoke one first.", "llm_credential_limit");

        Protect(credential, value);
        store.Add(credential);
        Audit(credential, ReviewStoredCredentialActions.Created, $"fingerprint {Fingerprint(credential)}; master key {credential.KeyWrapper}");
        await store.SaveAsync(ct);
        logger.LogInformation("Stored credential {Profile} ({Name}) created by {Login} for {OwnerKind} {Owner}: {Fingerprint}",
            credential.ProfileName, credential.Name, viewer.Login, credential.OwnerKind, credential.Owner, Fingerprint(credential));
        return await ToDtoAsync(credential, ct);
    }

    /// <summary>Rotates the value (a new data key, a new fingerprint) and/or changes the scope; the next call under it uses the change.</summary>
    public async Task<ReviewStoredCredentialDto> UpdateAsync(Guid id, UpdateStoredCredentialRequest request, CancellationToken ct)
    {
        RefuseByoa();
        RequireEnabled();
        var credential = await VisibleAsync(id, tracked: true, ct);
        RequireManage(credential);
        if (credential.RevokedAt is not null)
            throw new ConflictException($"{ReviewStoredCredentialRules.Label(credential)} is revoked; add a new credential instead.", "llm_credential_revoked");

        var changed = new List<string>();
        if (request.Name is not null)
        {
            credential.Name = RequiredText("name", request.Name, 100);
            changed.Add("name");
        }
        var before = (credential.BaseUrl, Join(credential.AllowedRepos), Join(credential.AllowedProviders), Join(credential.AllowedBaseUrls),
            credential.ExpiresAt, credential.SpendCapUsd, credential.SpendCapDays, credential.OwnerRunsOnly);
        ApplyScope(credential, request.BaseUrl ?? credential.BaseUrl, request.AllowedRepos ?? credential.AllowedRepos,
            request.AllowedProviders ?? credential.AllowedProviders, request.AllowedBaseUrls ?? credential.AllowedBaseUrls,
            request.ExpiresAt, request.ClearExpiresAt == true, request.SpendCapUsd, request.SpendCapDays, request.ClearSpendCap == true,
            request.OwnerRunsOnly, keepExpiry: true);
        var after = (credential.BaseUrl, Join(credential.AllowedRepos), Join(credential.AllowedProviders), Join(credential.AllowedBaseUrls),
            credential.ExpiresAt, credential.SpendCapUsd, credential.SpendCapDays, credential.OwnerRunsOnly);
        if (before != after)
            changed.Add("scope");

        string? rotated = null;
        if (request.Value is not null)
        {
            var value = ValidValue(request.Value);
            var previous = Fingerprint(credential);
            Protect(credential, value);
            credential.RotatedAt = Now;
            rotated = value;
            Audit(credential, ReviewStoredCredentialActions.Rotated, $"{previous} -> {Fingerprint(credential)}; master key {credential.KeyWrapper}");
        }
        if (changed.Count > 0)
            Audit(credential, ReviewStoredCredentialActions.Updated, "changed " + string.Join(", ", changed));
        if (rotated is null && changed.Count == 0)
            return await ToDtoAsync(credential, ct);

        credential.UpdatedAt = Now;
        await store.SaveAsync(ct);
        // GitHub #158 style: the next call in this server reads the new value or scope; a call already sent keeps its key.
        liveKeys.UpdateStored(credential.Id, credential.Name, credential.ExpiresAt, credential.AllowedProviders.ToList(), credential.AllowedBaseUrls.ToList(),
            rotated);
        if (rotated is not null)
            logger.LogInformation("Stored credential {Profile} rotated by {Login}: now {Fingerprint}", credential.ProfileName, viewer.Login, Fingerprint(credential));
        if (changed.Count > 0)
            logger.LogInformation("Stored credential {Profile} changed by {Login}: {Changed}", credential.ProfileName, viewer.Login, string.Join(", ", changed));
        return await ToDtoAsync(credential, ct);
    }

    /// <summary>Revokes it: the ciphertext and wrapped data key are erased, and the next call under it (in this server: at once) fails.</summary>
    public async Task<ReviewStoredCredentialDto> RevokeAsync(Guid id, CancellationToken ct)
    {
        RefuseByoa();
        var credential = await VisibleAsync(id, tracked: true, ct);
        if (!ReviewStoredCredentialRules.Manages(credential, viewer) && !IsAdmin)
            throw new ForbiddenException($"Only its owner or an instance administrator may revoke {ReviewStoredCredentialRules.Label(credential)}.",
                "llm_credential_owner_required");
        if (credential.RevokedAt is not null)
            return await ToDtoAsync(credential, ct);

        credential.RevokedAt = Now;
        credential.RevokedBy = viewer.Login;
        credential.UpdatedAt = Now;
        credential.Ciphertext = [];
        credential.WrappedDataKey = "";
        Audit(credential, ReviewStoredCredentialActions.Revoked, $"fingerprint {Fingerprint(credential)}; value erased");
        await store.SaveAsync(ct);
        liveKeys.RevokeStored(credential.Id, ReviewStoredCredentialRules.StateProblem(credential, Now)!);
        logger.LogInformation("Stored credential {Profile} ({Name}) revoked by {Login}", credential.ProfileName, credential.Name, viewer.Login);
        return await ToDtoAsync(credential, ct);
    }

    /// <summary>
    /// One cheap completion ("reply OK") through the existing HTTP provider path under the credential, at most
    /// <c>Review:Credentials:Store:TestCallsPerHour</c> per credential. The answer says whether it worked and why not; never the value.
    /// </summary>
    public async Task<ReviewStoredCredentialTestDto> TestAsync(Guid id, TestStoredCredentialRequest? request, CancellationToken ct)
    {
        RefuseByoa();
        var credential = await VisibleAsync(id, tracked: true, ct);
        RequireManage(credential);
        if (ReviewStoredCredentialRules.StateProblem(credential, Now) is { } state)
            throw new ConflictException(state, "llm_credential_unusable");

        var (providerId, provider) = TestProvider(credential, request?.Provider);
        var model = (models ?? []).FirstOrDefault(m => m.Serves(provider.Dialect))
            ?? throw new ValidationException("provider", $"No model on this server serves dialect '{provider.Dialect}'.");
        var (allowed, retryAfter, remaining) = limiter.TryAcquire(credential.Id, Options.TestCallsPerHour);
        if (!allowed)
            throw new TooManyRequestsException($"{ReviewStoredCredentialRules.Label(credential)} was tested {Options.TestCallsPerHour} times in the last hour.",
                "llm_credential_test_rate_limited", retryAfter);

        var value = Open(credential);
        liveKeys.PutStored(ReviewCredentialResolver.Loaded(credential, value));
        var scope = ReviewCredentialResolver.StoredScope(credential, liveKeys);
        var started = Stopwatch.GetTimestamp();
        ReviewStoredCredentialTestDto result;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TestTimeout);
        try
        {
            CompletionResult answer;
            using (ReviewCredentialScope.Enter(scope))
                answer = await model.CompleteAsync(new CompletionRequest(TestInstructions, [], "text"), new CompletionOptions(providerId, Timeout: TestTimeout),
                    timeout.Token);
            result = new(true, providerId, answer.ServedBy.ResolvedModel, Elapsed(started), null, null,
                $"The provider answered ({answer.Usage.InputTokens} input, {answer.Usage.OutputTokens} output tokens).", remaining);
        }
        catch (CompletionProviderException ex)
        {
            result = new(false, providerId, provider.Model, Elapsed(started), ex.Kind.ToString(), ex.StatusCode,
                Redact(ex.PublicDiagnostic ?? ex.Message, value), remaining);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            result = new(false, providerId, provider.Model, Elapsed(started), "Timeout", null, $"No answer within {TestTimeout.TotalSeconds:0} seconds.", remaining);
        }
        catch (HttpRequestException ex)
        {
            result = new(false, providerId, provider.Model, Elapsed(started), "Unavailable", (int?)ex.StatusCode, Redact(ex.Message, value), remaining);
        }

        credential.LastTestedAt = Now;
        Audit(credential, ReviewStoredCredentialActions.Tested, result.Ok
            ? $"ok via {providerId} in {result.LatencyMs} ms"
            : $"failed via {providerId}: {result.FailureKind}{(result.StatusCode is { } code ? $" ({code})" : "")}");
        await store.SaveAsync(ct);
        logger.LogInformation("Stored credential {Profile} tested by {Login} via {Provider}: {Outcome}", credential.ProfileName, viewer.Login, providerId,
            result.Ok ? "ok" : result.FailureKind);
        return result;
    }

    /// <summary>
    /// Master-key rotation: every active credential's data key is unwrapped (with whichever master key wrapped it) and wrapped again
    /// under the current one (<c>Review:Credentials:Store:KeyWrapper</c>). The ciphertext and the secrets are unchanged; no owner
    /// re-enters anything. Instance administrators only.
    /// </summary>
    public async Task<ReviewStoredCredentialRewrapDto> RewrapAsync(CancellationToken ct)
    {
        ReviewService.RequireCredentialAdmin(reads, viewer);
        var current = vault.CurrentWrapper;
        var rewrapped = 0;
        var skipped = 0;
        var problems = new List<string>();
        foreach (var listed in await store.ListAsync(ct))
        {
            if (listed.RevokedAt is not null)
            {
                skipped++;
                continue;
            }
            var credential = await store.FindAsync(listed.Id, tracked: true, ct);
            if (credential is null)
                continue;
            var from = credential.KeyWrapper;
            try
            {
                vault.Rewrap(credential);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                problems.Add($"{ReviewStoredCredentialRules.Label(credential)}: its data key could not be unwrapped with master key '{from}' ({ex.Message})");
                continue;
            }
            credential.UpdatedAt = Now;
            Audit(credential, ReviewStoredCredentialActions.Rewrapped, $"data key re-wrapped: {from} -> {credential.KeyWrapper}");
            rewrapped++;
        }
        await store.SaveAsync(ct);
        logger.LogInformation("Stored credentials re-wrapped by {Login} under master key {KeyWrapper}: {Rewrapped} re-wrapped, {Failed} failed",
            viewer.Login, current, rewrapped, problems.Count);
        return new(current, rewrapped, skipped, problems);
    }

    // ---- helpers ----

    private void RefuseByoa()
    {
        if (viewer.ByoaKeyId is not null)
            throw new ForbiddenException("LLM credentials cannot be read or changed with a BYOA key; sign in.", "llm_credential_byoa_refused");
    }

    private void RequireEnabled()
    {
        if (!Options.Enabled)
            throw new ForbiddenException("The LLM credential store is off (Review:Credentials:Store:Enabled).", "llm_credential_store_disabled");
    }

    private void RequireManage(ReviewStoredCredential credential)
    {
        if (!ReviewStoredCredentialRules.Manages(credential, viewer))
            throw new ForbiddenException($"Only its owner ({credential.OwnerKind} '{credential.Owner}') may change or test "
                + $"{ReviewStoredCredentialRules.Label(credential)}.", "llm_credential_owner_required");
    }

    private async Task<ReviewStoredCredential> VisibleAsync(Guid id, bool tracked, CancellationToken ct)
    {
        var credential = await store.FindAsync(id, tracked, ct);
        // Someone else's credential is not found for anyone but an administrator, so its existence does not leak.
        if (credential is null || (!IsAdmin && !ReviewStoredCredentialRules.Manages(credential, viewer)))
            throw new NotFoundException("LLM credential", id);
        return credential;
    }

    private void Protect(ReviewStoredCredential credential, string value)
    {
        try
        {
            vault.Seal(credential, value);
        }
        catch (CryptographicException ex)
        {
            // The exception names the master key, never the value.
            throw new ServiceUnavailableException($"LLM credential protection is unavailable; '{credential.Name}' was not stored ({ex.Message}).",
                "llm_credential_protection_unavailable", ex);
        }
    }

    private string Open(ReviewStoredCredential credential)
    {
        try
        {
            return vault.Open(credential);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            throw new ServiceUnavailableException($"{ReviewStoredCredentialRules.Label(credential)} could not be decrypted with master key "
                + $"'{credential.KeyWrapper}' ({ex.Message}).", "llm_credential_protection_unavailable", ex);
        }
    }

    private (string Id, ReviewCompletionProvider Provider) TestProvider(ReviewStoredCredential credential, string? requested)
    {
        var configured = (completions?.Value.Providers ?? new Dictionary<string, ReviewCompletionProvider>(StringComparer.OrdinalIgnoreCase))
            .Where(p => p.Value.Dialect is ReviewCompletionDialects.OpenAiChat or ReviewCompletionDialects.AnthropicMessages)
            .Where(p => credential.AllowedProviders.Count == 0 || credential.AllowedProviders.Contains(p.Key, StringComparer.OrdinalIgnoreCase))
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
        var id = Trimmed(requested)
            ?? credential.AllowedProviders.FirstOrDefault(configured.ContainsKey)
            ?? (Trimmed(Options.TestProvider) is { } preferred && configured.ContainsKey(preferred) ? preferred : null)
            ?? configured.Keys.Order(StringComparer.Ordinal).FirstOrDefault();
        if (id is null || !configured.TryGetValue(id, out var provider))
            throw new ValidationException("provider", id is null
                ? "No HTTP completion provider (openai-chat or anthropic-messages) this credential may use is configured (Review:Completions:Providers)."
                : $"Completion provider '{id}' is not an HTTP provider this credential may use (configured and allowed: {string.Join(", ", configured.Keys)}).");
        return (id, provider);
    }

    private void ApplyScope(ReviewStoredCredential credential, string? baseUrl, List<string>? repos, List<string>? providers, List<string>? baseUrls,
        DateTimeOffset? expiresAt, bool clearExpiry, decimal? cap, int? capDays, bool clearCap, bool? ownerRunsOnly, bool keepExpiry = false)
    {
        credential.BaseUrl = Trimmed(baseUrl) is { } url ? Url("baseUrl", url) : null;
        credential.AllowedRepos = Entries("allowedRepos", repos);
        credential.AllowedProviders = Entries("allowedProviders", providers);
        credential.AllowedBaseUrls = Entries("allowedBaseUrls", baseUrls).Select(u => Url("allowedBaseUrls", u)).ToList();
        if (credential.BaseUrl is { } own && !ReviewCredentialScope.BaseUrlAllowed(own, credential.AllowedBaseUrls))
            throw new ValidationException("baseUrl", $"The base URL {own} is not one of the allowed base URLs.");

        if (clearExpiry)
            credential.ExpiresAt = null;
        else if (expiresAt is { } expires)
        {
            if (expires.UtcDateTime <= Now)
                throw new ValidationException("expiresAt", "The expiry must be in the future.");
            credential.ExpiresAt = expires.UtcDateTime;
        }
        else if (!keepExpiry)
            credential.ExpiresAt = null;

        if (clearCap)
            (credential.SpendCapUsd, credential.SpendCapDays) = (null, null);
        if (cap is { } limit)
        {
            if (limit < 0)
                throw new ValidationException("spendCapUsd", "The spend cap must be 0 or more.");
            credential.SpendCapUsd = limit;
        }
        if (capDays is { } days)
        {
            if (days < 1)
                throw new ValidationException("spendCapDays", "The spend cap window must be 1 day or more (leave it out for all time).");
            credential.SpendCapDays = days;
        }

        if (ownerRunsOnly is { } only)
            credential.OwnerRunsOnly = only;
        if (credential.OwnerRunsOnly && credential.OwnerKind != ReviewStoredCredential.UserOwner)
            throw new ValidationException("ownerRunsOnly", "Only a user's own credential can be kept to the runs its owner starts.");
    }

    private async Task<ReviewStoredCredentialDto> ToDtoAsync(ReviewStoredCredential credential, CancellationToken ct) =>
        await ToDtoAsync(credential, await store.UsageAsync([credential.ProfileName], ct), IsAdmin, ct);

    private async Task<ReviewStoredCredentialDto> ToDtoAsync(ReviewStoredCredential credential,
        IReadOnlyDictionary<string, ReviewStoredCredentialUsage> usage, bool admin, CancellationToken ct)
    {
        usage.TryGetValue(credential.ProfileName, out var used);
        decimal? window = credential.SpendCapUsd is null ? null
            : credential.SpendCapDays is null ? used?.CostUsd ?? 0m
            : await store.SpentAsync(credential.ProfileName, credential.SpendCapDays, Now, ct);
        var manages = ReviewStoredCredentialRules.Manages(credential, viewer);
        return new ReviewStoredCredentialDto(credential.Id, credential.ProfileName, credential.Name, credential.OwnerKind, credential.Owner,
            credential.Provider, credential.BaseUrl, credential.AllowedRepos, credential.AllowedProviders, credential.AllowedBaseUrls,
            credential.ExpiresAt, credential.SpendCapUsd, credential.SpendCapDays, credential.OwnerRunsOnly, Fingerprint(credential),
            credential.Last4, credential.Sha256Prefix, credential.KeyWrapper, ReviewStoredCredentialRules.Status(credential, Now),
            credential.CreatedAt, credential.CreatedBy, credential.RotatedAt, credential.LastUsedAt, credential.LastTestedAt,
            credential.RevokedAt, credential.RevokedBy, used?.CostUsd ?? 0m, window, used?.Executions ?? 0,
            manages && credential.RevokedAt is null, (manages || admin) && credential.RevokedAt is null);
    }

    private void Audit(ReviewStoredCredential credential, string action, string detail) =>
        store.AddEvent(new ReviewStoredCredentialEvent
        {
            Id = Guid.NewGuid(),
            CredentialId = credential.Id,
            Action = action,
            Actor = viewer.Login,
            Detail = detail.Length > 1000 ? detail[..1000] : detail,
            CreatedAt = Now,
        });

    private static string Fingerprint(ReviewStoredCredential credential) =>
        new ReviewKeyFingerprint(credential.Last4, credential.Sha256Prefix).ToString();

    private static string ValidValue(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw new ValidationException("value", "The credential needs a value.");
        if (trimmed.Length > MaxValueLength)
            throw new ValidationException("value", $"The value is {trimmed.Length} characters; the most a credential holds is {MaxValueLength}.");
        if (trimmed.Any(char.IsControl))
            throw new ValidationException("value", "The value holds a line break or another control character.");
        return trimmed;
    }

    private static string RequiredText(string field, string? text, int max) =>
        Trimmed(text) is { } value ? Bounded(field, value, max) : throw new ValidationException(field, $"A {field} is required.");

    private static string Bounded(string field, string text, int max) =>
        text.Length <= max ? text : throw new ValidationException(field, $"The {field} is longer than {max} characters.");

    private static List<string> Entries(string field, List<string>? entries)
    {
        var list = (entries ?? []).Select(Trimmed).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count > MaxListEntries)
            throw new ValidationException(field, $"At most {MaxListEntries} entries.");
        foreach (var entry in list)
            Bounded(field, entry, 500);
        return list;
    }

    private static string Url(string field, string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? Bounded(field, text.TrimEnd('/'), 500)
            : throw new ValidationException(field, $"'{text}' is not an absolute http(s) URL.");

    private static string Join(List<string> list) => string.Join("\n", list);

    private static string Redact(string message, string value) =>
        string.IsNullOrEmpty(value) ? message : message.Replace(value, "[redacted]", StringComparison.Ordinal);

    private static long Elapsed(long started) => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
