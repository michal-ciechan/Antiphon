namespace Antiphon.Server.Domain.Entities;

/// <summary>
/// GitHub #97: one code-host login a viewer saved for their own identity. The key is the identity and the host,
/// stored trimmed and lowercased, so <c>First.Last</c> updates the <c>first.last</c> row. <see cref="Login"/> keeps
/// the casing that was typed.
/// </summary>
public sealed class ReviewViewerIdentity
{
    public string Identity { get; set; } = "";

    public string Host { get; set; } = "";

    public string Login { get; set; } = "";

    public DateTimeOffset UpdatedAt { get; set; }
}
