using System.Text.Json.Serialization;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// CARD-2418 (D-7, D-10): section <c>Review:Oci</c>, the OCI registries a shipped source's image revision label may be read from.
/// Only an <c>https</c> registry whose host is in <see cref="AllowHosts"/> is requested; a token is sent only to its own host.
/// </summary>
public sealed class ReviewOciSettings
{
    public const string SectionName = "Review:Oci";

    /// <summary>Registry host names (<c>ghcr.io</c>), matched ordinally and case-insensitively. Empty (the default): no registry is read.</summary>
    public List<string> AllowHosts { get; set; } = [];

    /// <summary>Per registry host, its pull token (<c>Review:Oci:Registries:{host}:Token</c>). A host with none is read anonymously.</summary>
    public Dictionary<string, ReviewOciRegistry> Registries { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>CARD-2418 (D-10): one registry's credential.</summary>
public sealed class ReviewOciRegistry
{
    /// <summary>A pull token sent as a bearer token to this host only. Never serialised, logged, or placed in a pack or a failure.</summary>
    [JsonIgnore]
    public string? Token { get; set; }
}
