using System.Globalization;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #157: a profile's spend cap (the spend itself is <see cref="ReviewCredentialSpendQuery"/>).</summary>
public static class ReviewCredentialSpend
{
    /// <summary>The refusal for a profile at <paramref name="spent"/> against <paramref name="cap"/>, or null under the cap.</summary>
    public static string? CapReached(string profile, decimal spent, decimal? cap, int? days) =>
        cap is { } limit && spent >= limit
            ? string.Create(CultureInfo.InvariantCulture,
                $"Credential profile '{profile}' reached its spend cap: ${spent:0.00} of ${limit:0.00}{(days is { } d ? $" in the last {d} days" : "")}. "
                + $"No new model call is made under it (raise {ReviewCredentialSettings.SectionName}:Profiles:{profile}:SpendCapUsd, or set FallbackToDefault).")
            : null;
}

/// <summary>What one step runs under: the scope (null: <c>Default</c> with nothing configured) and a warning for the node, if any.</summary>
public readonly record struct ReviewCredentialStep(ReviewCredentialScope? Scope, string? Warning);

/// <summary>
/// GitHub #157: the credential scope for one workflow step of a run. It reads the run's profile (<see cref="ReviewRun.CredentialProfile"/>),
/// checks the profile's spend cap (past it: a refusal, or <c>Default</c> when <c>FallbackToDefault</c>), resolves stored keys
/// named by <c>SecretRef</c>, and builds the gateway metadata header. Key values never reach a log; only the profile name does.
/// <para>GitHub #158: the profiles are read as the configuration currently stands (a profile added while the server runs is
/// used by the next step), and a key named by <c>ApiKeyFile</c> or <c>ApiKeyConfigKey</c> is not read here but when each call
/// or CLI launch starts (<see cref="ReviewCredentialKeys"/>).</para>
/// </summary>
public sealed class ReviewCredentialResolver(
    IOptionsMonitor<ReviewCredentialSettings> settings,
    ReviewCredentialKeys liveKeys,
    TimeProvider time,
    ILogger<ReviewCredentialResolver> logger,
    IApiKeyEnvironmentReader? keys = null,
    IApiKeyProtector? protector = null)
{
    public async Task<ReviewCredentialStep> ForStepAsync(AppDbContext db, ReviewRun run, CancellationToken ct)
    {
        var options = settings.CurrentValue;
        var name = options.Canonical(run.CredentialProfile);
        var profile = options.Find(name);
        if (profile is null)
        {
            // GitHub #158: Default with nothing configured still reads each provider's own ApiKeyConfigKey per call.
            return name is null
                ? new(new ReviewCredentialScope(ReviewCredentialSettings.DefaultProfile, providerKeys: liveKeys.ReadProviderKey), null)
                : new(new ReviewCredentialScope(name, refusal: $"Credential profile '{name}' is no longer configured "
                    + $"({ReviewCredentialSettings.SectionName}:Profiles); this run makes no model call until it is restored."), null);
        }

        var label = name ?? ReviewCredentialSettings.DefaultProfile;
        string? refusal = null;
        if (profile.SpendCapUsd is { } cap)
        {
            var spent = await ReviewCredentialSpendQuery.SpentAsync(db, name, profile.SpendCapDays, time.GetUtcNow().UtcDateTime, ct);
            if (ReviewCredentialSpend.CapReached(label, spent, cap, profile.SpendCapDays) is { } reached)
            {
                if (profile.FallbackToDefault && name is not null)
                {
                    logger.LogWarning("Review run {RunId}: credential profile {Profile} reached its spend cap; this step runs on Default",
                        run.Id, label);
                    var fallback = await ForStepAsync(db, CloneForDefault(run), ct);
                    return fallback with { Warning = $"Credential profile '{label}' reached its spend cap; this step ran on Default." };
                }

                logger.LogWarning("Review run {RunId}: credential profile {Profile} reached its spend cap; no new model call is made",
                    run.Id, label);
                refusal = reached;
            }
        }

        var all = await CredentialAsync(profile, null, label, ReviewCredentialKeys.ProfileSlot, ct);
        var providers = new Dictionary<string, ReviewCredential>(StringComparer.OrdinalIgnoreCase);
        foreach (var (provider, endpoint) in profile.Providers)
        {
            var credential = await CredentialAsync(profile, endpoint, label, ReviewCredentialKeys.ProviderSlot(provider), ct);
            refusal ??= credential.Refusal;
            providers[provider] = credential.Credential;
        }
        refusal ??= all.Refusal;

        string? metadata = null;
        if (!string.IsNullOrWhiteSpace(profile.MetadataHeader))
        {
            var experiment = ReviewEvals.ParseTrigger(run.Iterations.MinBy(i => i.Iteration)?.Trigger)?.EvalId;
            metadata = JsonSerializer.Serialize(new Dictionary<string, string?>
            {
                ["run_id"] = run.Id.ToString("D"),
                ["profile"] = label,
                ["experiment_id"] = experiment,
            });
        }

        var scope = new ReviewCredentialScope(label, all.Credential, providers, refusal, profile.MetadataHeader, metadata, liveKeys.ReadProviderKey);
        return new(scope, null);
    }

    private static ReviewRun CloneForDefault(ReviewRun run) => new()
    {
        Id = run.Id,
        Iterations = run.Iterations,
        CredentialProfile = null,
    };

    private async Task<(ReviewCredential Credential, string? Refusal)> CredentialAsync(ReviewCredentialProfileSettings profile,
        ReviewCredentialEndpointSettings? endpoint, string label, string slot, CancellationToken ct)
    {
        var (ownKey, ownProblem) = await SecretAsync(profile, label, ReviewCredentialKeys.ProfileSlot, ct);
        var (endpointKey, endpointProblem) = endpoint is null ? (null, null) : await SecretAsync(endpoint, label, slot, ct);
        var credential = profile.Merge(endpoint, ownKey, endpointKey);
        // GitHub #158: a key in a file or in configuration is read when each call or launch starts, not now.
        var owner = profile.KeyOwner(endpoint);
        if (owner.NamesLiveKey)
        {
            var ownerSlot = ReferenceEquals(owner, profile) ? ReviewCredentialKeys.ProfileSlot : slot;
            credential = credential with { ApiKey = null, KeySource = () => liveKeys.Read(label, ownerSlot, owner) };
        }
        return (credential, ownProblem ?? endpointProblem);
    }

    /// <summary>The stored key a <c>SecretRef</c> names (global scope), or why it cannot be read. No value is logged.</summary>
    private async Task<(string? Key, string? Problem)> SecretAsync(ReviewCredentialEndpointSettings endpoint, string label, string slot,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(endpoint.SecretRef) || endpoint.NamesLiveKey)
            return (null, null);
        var secret = endpoint.SecretRef.Trim();
        var source = "stored:" + secret;
        if (keys is null || protector is null)
            return (null, $"Credential profile '{label}' names stored key '{secret}', but stored keys cannot be read on this server.");
        var stored = (await keys.KeysAsync(null, [secret], ct)).FirstOrDefault(k => k.ProjectId is null && k.Name == secret);
        if (stored is null)
        {
            liveKeys.Observe(label, slot, source, null, $"stored key '{secret}' does not exist");
            return (null, $"Credential profile '{label}' names stored key '{secret}', which does not exist (Settings, API keys, global scope).");
        }
        try
        {
            var value = protector.Unprotect(stored.Id, stored.Ciphertext);
            // GitHub #158: its fingerprint (never the value) is listed and logged when it changes.
            liveKeys.Observe(label, slot, source, value);
            return (value, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Credential profile {Profile}: stored key {KeyName} could not be read ({ErrorType})", label, secret, ex.GetType().Name);
            liveKeys.Observe(label, slot, source, null, $"stored key '{secret}' could not be read");
            return (null, $"Credential profile '{label}' names stored key '{secret}', which could not be read.");
        }
    }
}
