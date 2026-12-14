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

    public Guid Id { get; set; }

    /// <summary><c>server</c> today; runner scopes come with the runner push (#264 slice 3).</summary>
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
