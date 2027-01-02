using Antiphon.Server.Infrastructure.Data;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// Database a delivery pump reads. Overlapping pumps claim every channel, so each call gets its own clone.
/// </summary>
internal sealed class OutboundPumpDatabase : IAsyncDisposable
{
    private readonly IsolatedTestSchema _schema;

    private OutboundPumpDatabase(IsolatedTestSchema schema, AppDbContext db)
    {
        _schema = schema;
        Db = db;
    }

    public AppDbContext Db { get; }

    public static async Task<OutboundPumpDatabase> OpenAsync()
    {
        var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        try
        {
            return new OutboundPumpDatabase(schema,
                new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)));
        }
        catch
        {
            await schema.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Db.DisposeAsync();
        await _schema.DisposeAsync();
    }
}
