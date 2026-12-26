namespace Antiphon.Server.Infrastructure.Data;

// Red contract for the current startup behavior. No release is recorded or checked.
internal sealed record DatabaseRelease(string? Running, string? Minimum)
{
    internal static DatabaseRelease FromBuild(string informational) => new(null, null);

    internal void EnsureCompatible(string? stored) { }
}
