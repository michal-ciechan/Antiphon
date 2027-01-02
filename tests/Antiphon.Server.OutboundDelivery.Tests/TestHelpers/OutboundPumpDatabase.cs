using Antiphon.Server.Infrastructure.Data;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// Database a delivery pump reads. Overlapping pumps claim every channel, so each caller needs its own
/// database. OpenAsync still returns the shared default database.
/// </summary>
internal sealed class OutboundPumpDatabase : IAsyncDisposable
{
    private OutboundPumpDatabase(AppDbContext db) => Db = db;

    public AppDbContext Db { get; }

    public static Task<OutboundPumpDatabase> OpenAsync() =>
        Task.FromResult(new OutboundPumpDatabase(new AppDbContext(TestDbFixture.CreateDbContextOptions())));

    public ValueTask DisposeAsync() => Db.DisposeAsync();
}
