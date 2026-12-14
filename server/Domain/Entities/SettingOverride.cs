namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// GitHub #264: a database override of one configuration key. The server loads the live rows of the
/// <see cref="ServerScope"/> as its last configuration source, so an override beats appsettings and environment
/// variables. A cleared override stays as a row with <see cref="Deleted"/> set, so its history keeps one thread.
/// </summary>
public sealed class SettingOverride
{
    /// <summary>The scope the server itself reads.</summary>
    public const string ServerScope = "server";

    /// <summary>GitHub #264: every runner's overrides; a runner's own scope (<see cref="RunnerScope"/>) beats it key by key.</summary>
    public const string AllRunnersScope = "runner:*";

    public const string RunnerScopePrefix = "runner:";

    /// <summary>One runner's overrides, by its runner id.</summary>
    public static string RunnerScope(string runnerId) => RunnerScopePrefix + runnerId;

    /// <summary><see cref="ServerScope"/>, <see cref="AllRunnersScope"/> or one runner's scope (an id of at most 100 characters, no spaces).</summary>
    public static bool IsValidScope(string scope) =>
        scope == ServerScope
        || (scope.StartsWith(RunnerScopePrefix, StringComparison.Ordinal) && scope.Length > RunnerScopePrefix.Length
            && scope.Length <= RunnerScopePrefix.Length + 100 && !scope.Any(char.IsWhiteSpace)
            && (scope == AllRunnersScope || !scope[RunnerScopePrefix.Length..].Contains('*')));

    public Guid Id { get; set; }

    /// <summary><c>server</c>, <c>runner:*</c> (every runner) or <c>runner:&lt;id&gt;</c> (one runner).</summary>
    public string Scope { get; set; } = ServerScope;

    /// <summary>The configuration key, spelled as configuration spells it (<c>Section:Key</c>).</summary>
    public string Key { get; set; } = "";

    public string Value { get; set; } = "";

    public int Revision { get; set; }

    public bool Deleted { get; set; }

    public string UpdatedBy { get; set; } = "";

    public DateTime UpdatedAt { get; set; }

    public string? Reason { get; set; }
}

/// <summary>GitHub #264: one change of a <see cref="SettingOverride"/>: who set or cleared which value, when and why.</summary>
public sealed class SettingOverrideRevision
{
    public Guid OverrideId { get; set; }

    public int Revision { get; set; }

    public string Value { get; set; } = "";

    public bool Deleted { get; set; }

    public string UpdatedBy { get; set; } = "";

    public DateTime UpdatedAt { get; set; }

    public string? Reason { get; set; }
}
