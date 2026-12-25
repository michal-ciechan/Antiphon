namespace Antiphon.Tests.Infrastructure;

public sealed class HostCleanupClock : TimeProvider
{
    public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.Parse("2026-10-01T12:00:00Z");
    public override DateTimeOffset GetUtcNow() => UtcNow;
}
