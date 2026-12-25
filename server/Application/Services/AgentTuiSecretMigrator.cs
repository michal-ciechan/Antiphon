using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// One-way in-process conversion from profile-bound TUI secrets to global API keys. Ciphertexts
/// cannot be copied because the two protectors deliberately have different purpose chains.
/// Scheduled for removal in the next major release (CARD-0114): operators run the last release
/// of the current major first. See docs/release-gates.md, "Removed in the next major".
/// </summary>
public sealed class AgentTuiSecretMigrator
{
    private readonly IAgentTuiSecretMigrationStore _store;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IAgentTuiSecretProtector _secretProtector;
    private readonly IApiKeyProtector _apiKeyProtector;
    private readonly ILogger<AgentTuiSecretMigrator> _logger;

    public AgentTuiSecretMigrator(
        IAgentTuiSecretMigrationStore store,
        IUnitOfWork unitOfWork,
        IAgentTuiSecretProtector secretProtector,
        IApiKeyProtector apiKeyProtector,
        ILogger<AgentTuiSecretMigrator> logger)
    {
        _store = store;
        _unitOfWork = unitOfWork;
        _secretProtector = secretProtector;
        _apiKeyProtector = apiKeyProtector;
        _logger = logger;
    }

    public async Task<AgentTuiSecretMigrationResult> MigrateAsync(CancellationToken cancellationToken)
    {
        var profileIds = await _store.ListManagedProfileIdsAsync(cancellationToken);

        var converted = 0;
        var refused = 0;
        foreach (var profileId in profileIds)
        {
            var outcome = await MigrateProfileAsync(profileId, cancellationToken);
            if (outcome.Converted)
                converted++;
            else if (outcome.Refusal is not null)
            {
                refused++;
                _logger.LogWarning("Agent TUI secret migration refused profile {ProfileId}: {Reason}", profileId, outcome.Refusal);
            }
        }

        _logger.LogInformation("Agent TUI secret migration finished: {Converted} profile(s) converted, {Refused} refused.", converted, refused);
        return new AgentTuiSecretMigrationResult(converted, refused);
    }

    private async Task<ProfileMigrationOutcome> MigrateProfileAsync(Guid profileId, CancellationToken cancellationToken)
    {
        await using var transaction = await _unitOfWork.BeginAsync(
            cancellationToken, IsolationLevel.Serializable, joinExisting: false);
        try
        {
            var profile = await _store.LoadProfileAsync(profileId, cancellationToken);
            var revision = profile.ActiveRevision;
            if (revision?.AuthenticationMode != AgentTuiAuthenticationMode.ManagedEnvironment)
            {
                await transaction.CommitAsync(cancellationToken);
                return new ProfileMigrationOutcome(false, null);
            }

            var environment = ReadJson<Dictionary<string, string>>(revision.NonSecretEnvironmentJson);
            if (environment is null || environment.Any(entry =>
                    !AgentEnvironmentVariableNames.IsValid(entry.Key) || entry.Value is null
                    || entry.Value.Length > ApiKeyNaming.MaxValueLength))
                return await RefuseAsync(transaction, "invalid-environment", cancellationToken);
            if (environment.Values.Any(ApiKeyPlaceholder.ContainsMarker))
                return await RefuseAsync(transaction, "environment-key-marker", cancellationToken);

            var declaredNames = ReadJson<string[]>(revision.SecretEnvironmentNamesJson);
            if (declaredNames is null || !declaredNames.All(AgentEnvironmentVariableNames.IsValid)
                || declaredNames.Distinct(StringComparer.OrdinalIgnoreCase).Count() != declaredNames.Length)
                return await RefuseAsync(transaction, "invalid-secret-declarations", cancellationToken);

            // A case-insensitive launch target cannot disambiguate names that differ only by case.
            if (profile.Secrets.GroupBy(secret => secret.Name, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
                return await RefuseAsync(transaction, "stored-secret-ambiguous", cancellationToken);
            if (profile.Secrets.Any(secret => environment.ContainsKey(secret.Name)))
                return await RefuseAsync(transaction, "environment-secret-overlap", cancellationToken);
            if (environment.Keys.Concat(profile.Secrets.Select(secret => secret.Name))
                .Distinct(StringComparer.Ordinal).GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
                .Any(group => group.Count() > 1))
                return await RefuseAsync(transaction, "environment-name-ambiguous", cancellationToken);

            var arguments = ReadArguments(revision.ArgumentsJson);
            var discoveryArguments = ReadArguments(revision.DiscoveryArgumentsJson);
            var versionArguments = ReadArguments(revision.VersionArgumentsJson);
            if (arguments is null || discoveryArguments is null || versionArguments is null)
                return await RefuseAsync(transaction, "invalid-arguments", cancellationToken);
            if (arguments.Concat(discoveryArguments).Concat(versionArguments).Any(ApiKeyPlaceholder.ContainsMarker))
                return await RefuseAsync(transaction, "argument-key-marker", cancellationToken);

            var secretsByName = profile.Secrets.ToDictionary(secret => secret.Name, AgentEnvironmentVariableNames.ForCurrentPlatform());
            var keys = new List<(AgentTuiSecret Secret, ApiKey Key)>(declaredNames.Length);
            var now = DateTime.UtcNow;
            foreach (var declaredName in declaredNames)
            {
                if (!secretsByName.TryGetValue(declaredName, out var secret))
                    return await RefuseAsync(transaction, "stored-secret-missing", cancellationToken);
                if (arguments.Any(argument => DollarEnvArg.TryReadName(argument, out var name)
                    && string.Equals(name, secret.Name, StringComparison.OrdinalIgnoreCase)))
                    return await RefuseAsync(transaction, "credential-in-arguments", cancellationToken);

                var keyName = $"tui-migrated-{secret.Id:N}";
                if (await _store.GlobalKeyExistsAsync(keyName, cancellationToken))
                    return await RefuseAsync(transaction, "global-key-name-collision", cancellationToken);

                string value;
                try
                {
                    value = _secretProtector.Unprotect(profile.Id, secret.Name, secret.Ciphertext);
                }
                catch (CryptographicException)
                {
                    return await RefuseAsync(transaction, "secret-unreadable", cancellationToken);
                }
                if (string.IsNullOrEmpty(value) || value.Length > ApiKeyNaming.MaxValueLength)
                    return await RefuseAsync(transaction, "secret-empty-or-oversized", cancellationToken);
                if (ApiKeyPlaceholder.ContainsMarker(value))
                    return await RefuseAsync(transaction, "secret-key-marker", cancellationToken);

                var key = new ApiKey
                {
                    Id = Guid.NewGuid(),
                    Name = keyName,
                    ProtectionVersion = "v1",
                    CreatedAt = now,
                    UpdatedAt = now,
                };
                try
                {
                    key.Ciphertext = _apiKeyProtector.Protect(key.Id, value);
                }
                catch (CryptographicException)
                {
                    return await RefuseAsync(transaction, "secret-protection-failed", cancellationToken);
                }
                keys.Add((secret, key));
            }

            if (keys.Count != profile.Secrets.Count)
                return await RefuseAsync(transaction, "stored-secret-extra", cancellationToken);

            foreach (var (secret, key) in keys)
            {
                _store.AddKey(key);
                environment[secret.Name] = ApiKeyPlaceholder.GlobalReference(key.Name);
            }

            var migratedRevision = new AgentTuiProfileRevision
            {
                Id = Guid.NewGuid(),
                ProfileId = profile.Id,
                RevisionNumber = revision.RevisionNumber + 1,
                Executable = revision.Executable,
                ArgumentsJson = revision.ArgumentsJson,
                DiscoveryArgumentsJson = revision.DiscoveryArgumentsJson,
                VersionArgumentsJson = revision.VersionArgumentsJson,
                WorkingDirectory = revision.WorkingDirectory,
                AuthenticationMode = AgentTuiAuthenticationMode.WrapperManaged,
                NonSecretEnvironmentJson = JsonSerializer.Serialize(environment),
                SecretEnvironmentNamesJson = "[]",
                ModelArgumentName = revision.ModelArgumentName,
                Guidance = revision.Guidance,
                CreatedAt = now,
            };
            _store.AddRevision(migratedRevision);
            profile.ActiveRevisionId = migratedRevision.Id;
            profile.UpdatedAt = now;
            _store.RemoveSecrets(keys.Select(entry => entry.Secret));
            await _unitOfWork.SaveAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new ProfileMigrationOutcome(true, null);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
        finally
        {
            _unitOfWork.Discard();
        }
    }

    private static T? ReadJson<T>(string json) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(json); }
        catch (JsonException) { return null; }
    }

    private static string[]? ReadArguments(string json)
    {
        var arguments = ReadJson<string[]>(json);
        return arguments is not null && arguments.All(argument => argument is not null) ? arguments : null;
    }

    private static async Task<ProfileMigrationOutcome> RefuseAsync(
        ITransactionScope transaction,
        string reason,
        CancellationToken cancellationToken)
    {
        await transaction.RollbackAsync(cancellationToken);
        return new ProfileMigrationOutcome(false, reason);
    }

    private sealed record ProfileMigrationOutcome(bool Converted, string? Refusal);
}

public sealed record AgentTuiSecretMigrationResult(int ProfilesConverted, int ProfilesRefused);
