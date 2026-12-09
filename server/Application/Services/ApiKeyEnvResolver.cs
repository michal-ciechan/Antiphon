using System.Security.Cryptography;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Substitutes <c>{{key:NAME}}</c> and <c>{{key:global:NAME}}</c> in a launch environment for stored key values
/// (CARD-0106 S2).
///
/// <para>It runs over the FULLY-MERGED environment, at the two places <c>Env</c> is finalized, so a
/// placeholder works identically whichever layer contributed the value — the agent's own launch
/// env, a profile revision's non-secret env, or an <c>appsettings</c> definition. That is also what
/// makes the <c>AgentTuiSecret</c> convergence (plan section 7) a small card later: a profile env
/// value can already say <c>ANTHROPIC_API_KEY={{key:anthropic-default}}</c>.</para>
///
/// <para><b>Ordinary references prefer project keys.</b> A project key exists to specialize what the
/// installation-wide default would do, and the narrower scope winning is the rule every other
/// override in this codebase follows. Task dispatch supplies its recorded project scope first,
/// falling back only to a pinned agent's board; an unscoped pool delegate resolves GLOBAL keys
/// only. A global-qualified reference always resolves in global scope. Deriving a project from a working directory was rejected as unreliable (worktrees are
/// sibling directories; a prefix match would silently mis-scope a secret).</para>
///
/// <para>Every failure arm names the KEY NAME and the scopes searched. None of them carries a value,
/// and this class logs key names only — never a value, never a substituted environment value.</para>
/// </summary>
public sealed class ApiKeyEnvResolver
{
    private readonly IApiKeyEnvironmentReader _rows;
    private readonly IApiKeyProtector _protector;
    private readonly ILogger<ApiKeyEnvResolver> _logger;

    public ApiKeyEnvResolver(
        IApiKeyEnvironmentReader rows,
        IApiKeyProtector protector,
        ILogger<ApiKeyEnvResolver> logger)
    {
        _rows = rows;
        _protector = protector;
        _logger = logger;
    }

    /// <summary>
    /// The project whose keys an agent resolves against, or null for global-only.
    /// <c>Agent.BoardId → Board.ProjectId</c> is the only mapping used: it is the one an operator
    /// actually set, unlike anything inferred from a path.
    /// </summary>
    public async Task<Guid?> ResolveProjectIdAsync(Guid? boardId, CancellationToken ct)
    {
        if (boardId is not { } id)
            return null;

        return await _rows.ProjectIdForBoardAsync(id, ct);
    }

    /// <summary>
    /// The project's default launch environment, or empty when <paramref name="projectId"/> is
    /// null or the row is missing/unreadable. Unreadable JSON is empty rather than a launch
    /// failure — same stance as <see cref="AgentLaunchEnv.Parse"/>.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> GetProjectDefaultEnvAsync(
        Guid? projectId, CancellationToken ct)
    {
        if (projectId is not { } id)
            return AgentLaunchEnv.Empty;

        var json = await _rows.ProjectDefaultLaunchEnvJsonAsync(id, ct);

        return AgentLaunchEnv.Parse(json);
    }

    /// <summary>
    /// CARD-0167 S3: the project's per-kind provider endpoints (plan merge rank 3b), or empty when
    /// <paramref name="projectId"/> is null or the row is missing/unreadable. Same stance as
    /// <see cref="GetProjectDefaultEnvAsync"/>, and read from the same hoisted project identity.
    /// The column carries a URL and a key NAME per kind, never a value.
    /// </summary>
    public async Task<IReadOnlyDictionary<AgentKind, ProviderEndpoint>> GetProjectProviderEndpointsAsync(
        Guid? projectId, CancellationToken ct)
    {
        if (projectId is not { } id)
            return ProviderEndpoint.NoEndpoints;

        var json = await _rows.ProjectProviderEndpointsJsonAsync(id, ct);

        return ProviderEndpoint.ParseMap(json);
    }

    /// <summary>
    /// Resolves a spec's environment for this agent, deriving the project from the agent's board.
    /// The spec's ARGUMENTS are checked too and refused if they carry a placeholder — this is the
    /// enforcement half of "env values only", ahead of the launch-time tripwire so the message names
    /// the agent rather than a session id.
    /// </summary>
    public async Task<AgentLaunchSpec> ResolveSpecAsync(
        AgentLaunchSpec spec,
        Agent? agent,
        string subject,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var projectId = await ResolveProjectIdAsync(agent?.BoardId, ct);
        return await ResolveSpecAsync(spec, projectId, subject, ct);
    }

    /// <summary>Resolves a spec's environment against an explicit scope.</summary>
    public async Task<AgentLaunchSpec> ResolveSpecAsync(
        AgentLaunchSpec spec,
        Guid? projectId,
        string subject,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);
        for (var i = 0; i < spec.Args.Count; i++)
            ApiKeyPlaceholder.EnsureAbsent(spec.Args[i], $"{subject}, launch argument {i}");

        var env = await ResolveAsync(spec.Env, projectId, subject, ct);
        return ReferenceEquals(env, spec.Env) ? spec : spec with { Env = env };
    }

    /// <summary>
    /// Replace each reference with the stored value for its name and scope rule.
    /// Returns the input untouched when nothing references
    /// a key, which is every launch in the installation until somebody writes one.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> ResolveAsync(
        IReadOnlyDictionary<string, string> env,
        Guid? projectId,
        string subject,
        CancellationToken ct) =>
        (await ResolveWithSecretValuesAsync(env, projectId, subject, ct)).Environment;

    /// <summary>
    /// Resolves an environment and returns the plaintexts substituted while doing so. The latter is
    /// deliberately only for a process probe's redaction list; it must never be persisted, logged,
    /// or returned from an API.
    /// </summary>
    public async Task<ApiKeyEnvironmentResolution> ResolveWithSecretValuesAsync(
        IReadOnlyDictionary<string, string> env,
        Guid? projectId,
        string subject,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(env);

        var referenced = new HashSet<ApiKeyPlaceholder.Reference>();
        foreach (var (name, value) in env)
        {
            if (!ApiKeyPlaceholder.ContainsMarker(value))
                continue;

            // A marker that is not a well-formed token is a typo, and it is caught HERE rather than
            // left for the tripwire: at this point we can still name the variable the operator
            // typed it into.
            if (ApiKeyPlaceholder.HasMalformedToken(value))
            {
                throw new ConflictException(
                    $"Environment variable '{name}' in {subject} contains a malformed API key "
                    + $"placeholder. Use {ApiKeyPlaceholder.Syntax}, where NAME may contain only "
                    + "letters, digits, '_', '.' and '-'.",
                    "api_key_placeholder_malformed");
            }

            referenced.UnionWith(ApiKeyPlaceholder.References(value));
        }

        if (referenced.Count == 0)
            return new ApiKeyEnvironmentResolution(env, []);

        var names = referenced.Select(reference => reference.Name).Distinct(StringComparer.Ordinal).ToArray();
        var candidateProject = referenced.Any(reference => !reference.GlobalOnly) ? projectId : null;
        var candidates = await _rows.KeysAsync(candidateProject, names, ct);

        var values = new Dictionary<ApiKeyPlaceholder.Reference, string>();
        foreach (var reference in referenced)
        {
            var keyName = reference.Name;
            var referenceProject = reference.GlobalOnly ? null : projectId;
            var match = candidates.FirstOrDefault(
                            k => referenceProject is not null && k.ProjectId == referenceProject
                                 && string.Equals(k.Name, keyName, StringComparison.Ordinal))
                        ?? candidates.FirstOrDefault(
                            k => k.ProjectId == null
                                 && string.Equals(k.Name, keyName, StringComparison.Ordinal));

            if (match is null)
            {
                throw new ConflictException(
                    $"API key '{keyName}' referenced by {subject} was not found "
                    + $"(searched {DescribeSearchedScopes(referenceProject)}). Add it under "
                    + "Settings -> API Keys, or fix the placeholder.",
                    "api_key_not_found");
            }

            string plaintext;
            try
            {
                plaintext = _protector.Unprotect(match.Id, match.Ciphertext);
            }
            catch (CryptographicException)
            {
                // Same split ResolveCoreAsync already makes for a managed profile secret: a
                // protection failure is a 503 the operator can act on, not a 409 about their config.
                throw new ServiceUnavailableException(
                    $"API key protection is unavailable; '{keyName}' could not be read for {subject}.",
                    "api_key_protection_unavailable");
            }

            if (string.IsNullOrEmpty(plaintext) || plaintext.Length > ApiKeyNaming.MaxValueLength)
            {
                // Re-checked AFTER decrypt, not only at write time: a row could predate the ceiling
                // or have been written by a future path that skipped validation.
                throw new ConflictException(
                    $"API key '{keyName}' could not be read safely for {subject}.",
                    "api_key_protection_unavailable");
            }

            values[reference] = plaintext;
        }

        var resolved = new Dictionary<string, string>(env, StringComparer.Ordinal);
        foreach (var (name, value) in env)
        {
            if (!ApiKeyPlaceholder.ContainsMarker(value))
                continue;

            var substituted = ApiKeyPlaceholder.Token.Replace(
                value,
                match => values[ApiKeyPlaceholder.Parse(match)]);
            if (substituted.Length > ApiKeyNaming.MaxValueLength)
            {
                // A resolved value that cannot be exported. The LENGTH is safe to name; the value is
                // not, and neither is the substring that pushed it over.
                throw new ConflictException(
                    $"Environment variable '{name}' in {subject} is {substituted.Length} characters "
                    + $"once its API keys are resolved; the maximum an environment value may carry "
                    + $"is {ApiKeyNaming.MaxValueLength}.",
                    "api_key_value_too_long");
            }

            resolved[name] = substituted;
        }

        // Key NAMES and the subject. Never a value, never a resolved environment value — this line
        // is the one that would otherwise end up in a log file next to the secret it describes.
        _logger.LogInformation(
            "Resolved API key(s) {KeyNames} for {Subject} ({Scope})",
            string.Join(", ", names),
            subject,
            ApiKeyService.DescribeScope(projectId));

        return new ApiKeyEnvironmentResolution(resolved, values.Values.Distinct(StringComparer.Ordinal).ToArray());
    }

    private static string DescribeSearchedScopes(Guid? projectId) =>
        projectId is { } id ? $"project {id:D}, then the global scope" : "the global scope";
}

/// <summary>Resolved environment plus plaintexts that must be redacted from child-process output.</summary>
public sealed record ApiKeyEnvironmentResolution(
    IReadOnlyDictionary<string, string> Environment,
    IReadOnlyList<string> SecretValues);
