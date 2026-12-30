using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// A database of its own for the running case, a clone that is made when the case first asks for it. For classes whose static
/// helpers open the store and whose subject reads the whole of it, such as a dispatcher tick. The class opens it in a
/// Before(Test) hook and disposes it in an After(Test) hook.
/// </summary>
internal sealed class CaseDatabase : IAsyncDisposable
{
    private const string Key = nameof(CaseDatabase);

    private readonly Lazy<IsolatedTestSchema> _schema = new(() => TestDbFixture.CreateIsolatedSchemaAsync().GetAwaiter().GetResult());

    public static CaseDatabase Open()
    {
        var database = new CaseDatabase();
        TestContext.Current!.StateBag[Key] = database;
        return database;
    }

    public static string ConnectionString =>
        (TestContext.Current?.StateBag.Items.GetValueOrDefault(Key) as CaseDatabase
            ?? throw new InvalidOperationException("The class of this test does not open a CaseDatabase."))._schema.Value.ConnectionString;

    public async ValueTask DisposeAsync()
    {
        if (_schema.IsValueCreated)
            await _schema.Value.DisposeAsync();
    }
}
