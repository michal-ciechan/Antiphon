using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Imports the configured agent definitions as TUI profiles on first start. Since CARD-0114 a definition's secret
/// environment becomes global API keys referenced by <c>{{key:NAME}}</c> placeholders on a wrapper-managed revision,
/// so the import no longer writes profile-bound <see cref="AgentTuiSecret"/> rows (the shape AgentTuiSecretMigrator
/// converts). One key serves every definition that declares the same name and value; an existing global key of
/// that name is reused when its value matches and refuses the import otherwise.
/// </summary>
public sealed class AgentTuiProfileImporter
{
    private const string ApiKeyProtectionVersion = "v1";
    private const int MaximumImportAttempts = 3;
    private readonly AppDbContext _db;
    private readonly IOptions<AgentRegistrySettings> _settings;
    private readonly IApiKeyProtector _apiKeyProtector;
    private readonly AgentTuiRunnerCatalog _runnerCatalog;
    private readonly TimeProvider _timeProvider;

    public AgentTuiProfileImporter(
        AppDbContext db,
        IOptions<AgentRegistrySettings> settings,
        IApiKeyProtector apiKeyProtector,
        AgentTuiRunnerCatalog runnerCatalog,
        TimeProvider timeProvider)
    {
        _db = db;
        _settings = settings;
        _apiKeyProtector = apiKeyProtector;
        _runnerCatalog = runnerCatalog;
        _timeProvider = timeProvider;
    }

    public async Task<AgentTuiImportResultDto> ImportAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= MaximumImportAttempts; attempt++)
        {
            try
            {
                return await ImportAttemptAsync(cancellationToken);
            }
            catch (Exception exception) when (IsImportConcurrencyFailure(exception))
            {
                _db.ChangeTracker.Clear();
                if (attempt == MaximumImportAttempts)
                {
                    throw new ConflictException(
                        "Agent TUI profile import conflicted with another database update.",
                        exception);
                }
            }
            catch (DbUpdateException exception)
            {
                throw new ConflictException(
                    "Agent TUI profile import conflicted with another database update.",
                    exception);
            }
        }

        throw new InvalidOperationException("Agent TUI profile import retry loop exited unexpectedly.");
    }

    private async Task<AgentTuiImportResultDto> ImportAttemptAsync(CancellationToken cancellationToken)
    {
        ValidateDefinitionNames();
        var profilesExist = await _db.AgentTuiProfiles.AnyAsync(cancellationToken);
        var plans = profilesExist ? [] : BuildImportPlans();
        await using var transaction = await BeginTransactionAsync(cancellationToken);

        try
        {
            var profilesCreated = 0;
            if (!await _db.AgentTuiProfiles.AnyAsync(cancellationToken))
                profilesCreated = await PersistPlansAsync(plans, cancellationToken);

            var installationDefault = await _db.AgentTuiProfiles
                .SingleOrDefaultAsync(profile => profile.IsDefault, cancellationToken);
            var agentsAssigned = installationDefault is null
                ? 0
                : await BackfillAgentsAsync(installationDefault, cancellationToken);

            await CommitAsync(transaction, cancellationToken);
            return new AgentTuiImportResultDto(profilesCreated, agentsAssigned);
        }
        catch
        {
            await RollbackAsync(transaction, cancellationToken);
            throw;
        }
    }

    private ImportPlan[] BuildImportPlans()
    {
        var settings = _settings.Value;
        var orderedDefinitions = settings.Definitions
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToArray();
        if (orderedDefinitions.Length == 0)
            return [];

        var defaultName = orderedDefinitions.Any(pair =>
            string.Equals(pair.Key, settings.DefaultDefinition, StringComparison.OrdinalIgnoreCase))
            ? orderedDefinitions.Single(pair =>
                string.Equals(pair.Key, settings.DefaultDefinition, StringComparison.OrdinalIgnoreCase)).Key
            : orderedDefinitions[0].Key;

        return orderedDefinitions.Select((pair, index) =>
        {
            if (!Enum.TryParse<AgentKind>(pair.Value.Kind, ignoreCase: true, out var kind)
                || !Enum.IsDefined(kind))
            {
                throw new ValidationException(
                    nameof(pair.Value.Kind),
                    $"Agent definition '{pair.Key}' has an unsupported runner kind.");
            }
            if (string.IsNullOrWhiteSpace(pair.Value.Exe) || pair.Value.Exe.Length > 2000)
            {
                throw new ValidationException(
                    nameof(pair.Value.Exe),
                    $"Agent definition '{pair.Key}' requires a bounded executable.");
            }
            if (pair.Value.ArgsTemplate is null
                || pair.Value.ArgsTemplate.Any(argument => argument is null || argument.Length > 2000))
            {
                throw new ValidationException(
                    nameof(pair.Value.ArgsTemplate),
                    $"Agent definition '{pair.Key}' requires bounded arguments.");
            }

            var profileId = Guid.NewGuid();
            var classification = AgentEnvironmentVariableNames.Classify(
                pair.Value,
                $"Agents:Definitions:{pair.Key}");
            if (classification.Failures.Count > 0)
            {
                throw new ValidationException(
                    nameof(pair.Value.Env),
                    string.Join(" ", classification.Failures));
            }

            var secretEnvironment = classification.Secrets
                .OrderBy(entry => entry.Key, StringComparer.Ordinal)
                .Select(entry => ValidateSecret(pair.Key, entry.Key, entry.Value))
                .ToArray();
            var nonSecretEnvironment = classification.Ordinary
                .OrderBy(entry => entry.Key, StringComparer.Ordinal)
                .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
            foreach (var secret in secretEnvironment)
                nonSecretEnvironment[secret.Name] = KeyPlaceholder(secret.Name);

            return new ImportPlan(
                profileId,
                pair.Key,
                kind,
                string.Equals(pair.Key, defaultName, StringComparison.Ordinal),
                pair.Value.Exe,
                pair.Value.ArgsTemplate.ToArray(),
                nonSecretEnvironment,
                secretEnvironment,
                index);
        }).ToArray();
    }

    private void ValidateDefinitionNames()
    {
        foreach (var definitionName in _settings.Value.Definitions.Keys)
        {
            if (string.IsNullOrWhiteSpace(definitionName))
            {
                throw new ValidationException(
                    nameof(AgentRegistrySettings.Definitions),
                    "Agent definition names must not be empty.");
            }
            if (definitionName.Length > AgentRegistrySettings.MaximumDefinitionNameLength)
            {
                throw new ValidationException(
                    nameof(AgentRegistrySettings.Definitions),
                    $"Agent definition names must not exceed {AgentRegistrySettings.MaximumDefinitionNameLength} characters.");
            }
        }
    }

    private async Task<int> PersistPlansAsync(
        IReadOnlyList<ImportPlan> plans,
        CancellationToken cancellationToken)
    {
        if (plans.Count == 0)
            return 0;

        var baseTime = UtcNow();
        await PersistApiKeysAsync(plans, baseTime, cancellationToken);
        foreach (var plan in plans)
        {
            var now = baseTime.AddTicks(plan.Order);
            _db.AgentTuiProfiles.Add(new AgentTuiProfile
            {
                Id = plan.ProfileId,
                DisplayName = plan.DefinitionName,
                Kind = plan.Kind,
                IsEnabled = true,
                IsDefault = plan.IsDefault,
                Source = AgentTuiProfileSource.ImportedFile,
                SourceDefinitionName = plan.DefinitionName,
                CreatedAt = now,
                UpdatedAt = now
            });
        }
        await _db.SaveChangesAsync(cancellationToken);

        foreach (var plan in plans)
        {
            var now = baseTime.AddTicks(plan.Order);
            var runner = _runnerCatalog.Get(plan.Kind, plan.Arguments);
            var revision = new AgentTuiProfileRevision
            {
                Id = Guid.NewGuid(),
                ProfileId = plan.ProfileId,
                RevisionNumber = 1,
                Executable = plan.Executable,
                ArgumentsJson = JsonSerializer.Serialize(plan.Arguments),
                DiscoveryArgumentsJson = plan.Kind == AgentKind.Grok
                    ? JsonSerializer.Serialize(new[] { "models" })
                    : "[]",
                VersionArgumentsJson = plan.Kind == AgentKind.Grok
                    ? JsonSerializer.Serialize(new[] { "--version" })
                    : "[]",
                AuthenticationMode = AgentTuiAuthenticationMode.WrapperManaged,
                NonSecretEnvironmentJson = JsonSerializer.Serialize(plan.NonSecretEnvironment),
                SecretEnvironmentNamesJson = "[]",
                ModelArgumentName = runner.DefaultModelArgumentName,
                Guidance = runner.Guidance,
                CreatedAt = now
            };
            _db.AgentTuiProfileRevisions.Add(revision);

            var profile = _db.AgentTuiProfiles.Local.Single(candidate => candidate.Id == plan.ProfileId);
            profile.ActiveRevisionId = revision.Id;
            profile.ActiveRevision = revision;
        }
        await _db.SaveChangesAsync(cancellationToken);
        return plans.Count;
    }

    // One-time conversion of agents created before TUI profiles. Removed in the next major: operators run the last
    // release of the current major first. See docs/release-gates.md, "Removed in the next major".
    private async Task<int> BackfillAgentsAsync(
        AgentTuiProfile installationDefault,
        CancellationToken cancellationToken)
    {
        var agents = await _db.Agents
            .Where(agent => agent.TuiProfileId == null && !agent.IsPoolDelegate)
            .ToListAsync(cancellationToken);
        foreach (var agent in agents)
        {
            agent.TuiProfileId = installationDefault.Id;
            AgentProfileKind.Sync(agent, installationDefault);
            agent.ModelId ??= _runnerCatalog.MapLegacyModel(
                installationDefault.Kind,
                agent.ModelLevel);
            agent.UpdatedAt = UtcNow();
        }

        if (agents.Count > 0)
            await _db.SaveChangesAsync(cancellationToken);
        return agents.Count;
    }

    private static bool IsImportConcurrencyFailure(Exception exception)
    {
        var current = exception;
        while (current is not null)
        {
            if (current is PostgresException postgres)
            {
                return postgres.SqlState is PostgresErrorCodes.UniqueViolation
                    or PostgresErrorCodes.SerializationFailure
                    or PostgresErrorCodes.DeadlockDetected;
            }

            current = current.InnerException;
        }

        return false;
    }

    private async Task<IDbContextTransaction?> BeginTransactionAsync(CancellationToken cancellationToken)
    {
        if (_db.Database.CurrentTransaction is not null)
            return null;
        return await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
    }

    private static async Task CommitAsync(
        IDbContextTransaction? transaction,
        CancellationToken cancellationToken)
    {
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);
    }

    private static async Task RollbackAsync(
        IDbContextTransaction? transaction,
        CancellationToken cancellationToken)
    {
        if (transaction is null)
            return;
        try
        {
            await transaction.RollbackAsync(cancellationToken);
        }
        catch (InvalidOperationException)
        {
            // PostgreSQL may already have completed a transaction rejected for concurrency.
        }
    }

    private DateTime UtcNow() => _timeProvider.GetUtcNow().UtcDateTime;

    private sealed record ImportPlan(
        Guid ProfileId,
        string DefinitionName,
        AgentKind Kind,
        bool IsDefault,
        string Executable,
        IReadOnlyList<string> Arguments,
        IReadOnlyDictionary<string, string> NonSecretEnvironment,
        IReadOnlyList<ImportSecret> Secrets,
        int Order);

    private sealed record ImportSecret(string DefinitionName, string Name, string Value);

    private static string KeyPlaceholder(string name) => ApiKeyPlaceholder.Marker + name + "}}";

    private static ImportSecret ValidateSecret(string definitionName, string name, string value)
    {
        var field = $"Agents:Definitions:{definitionName}:Env:{name}";
        if (!ApiKeyNaming.IsValid(name))
        {
            throw new ValidationException(nameof(AgentDefinition.Env),
                $"{field} cannot become an API key: names use {ApiKeyNaming.CharacterClass} and at most {ApiKeyNaming.MaxNameLength} characters.");
        }
        if (string.IsNullOrEmpty(value) || value.Length > ApiKeyNaming.MaxValueLength)
        {
            throw new ValidationException(nameof(AgentDefinition.Env),
                $"{field} needs a value of 1 to {ApiKeyNaming.MaxValueLength} characters to become an API key.");
        }
        if (ApiKeyPlaceholder.ContainsMarker(value))
        {
            throw new ValidationException(nameof(AgentDefinition.Env),
                $"{field} is declared secret but already holds an API key placeholder; declare it non-secret instead.");
        }
        return new ImportSecret(definitionName, name, value);
    }

    // One global key per secret name. Definitions that share a name must share its value, and an existing global
    // key of that name is reused only when it already holds the same value. Values never appear in errors.
    private async Task PersistApiKeysAsync(
        IReadOnlyList<ImportPlan> plans,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var byName = new SortedDictionary<string, ImportSecret>(StringComparer.Ordinal);
        foreach (var secret in plans.SelectMany(plan => plan.Secrets))
        {
            if (!byName.TryGetValue(secret.Name, out var first))
            {
                byName.Add(secret.Name, secret);
                continue;
            }
            if (!string.Equals(first.Value, secret.Value, StringComparison.Ordinal))
            {
                throw new ValidationException(nameof(AgentDefinition.Env),
                    $"Agent definitions '{first.DefinitionName}' and '{secret.DefinitionName}' declare different values for the secret '{secret.Name}'; API keys are global, so rename one of them.");
            }
        }
        if (byName.Count == 0)
            return;

        var names = byName.Keys.ToArray();
        var existing = await _db.ApiKeys
            .Where(key => key.ProjectId == null && names.Contains(key.Name))
            .ToDictionaryAsync(key => key.Name, StringComparer.Ordinal, cancellationToken);
        foreach (var (name, secret) in byName)
        {
            if (existing.TryGetValue(name, out var key))
            {
                string current;
                try { current = _apiKeyProtector.Unprotect(key.Id, key.Ciphertext); }
                catch (CryptographicException)
                {
                    throw new ValidationException(nameof(AgentDefinition.Env),
                        $"The global API key '{name}' cannot be read, so agent definition '{secret.DefinitionName}' cannot reuse it.");
                }
                if (!string.Equals(current, secret.Value, StringComparison.Ordinal))
                {
                    throw new ValidationException(nameof(AgentDefinition.Env),
                        $"Agent definition '{secret.DefinitionName}' declares the secret '{name}', which differs from the existing global API key of that name.");
                }
                continue;
            }

            var created = new ApiKey
            {
                Id = Guid.NewGuid(),
                Name = name,
                ProjectId = null,
                ProtectionVersion = ApiKeyProtectionVersion,
                CreatedAt = now,
                UpdatedAt = now,
            };
            created.Ciphertext = _apiKeyProtector.Protect(created.Id, secret.Value);
            _db.ApiKeys.Add(created);
        }
    }
}
