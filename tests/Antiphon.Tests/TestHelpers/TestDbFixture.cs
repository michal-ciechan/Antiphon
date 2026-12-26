using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TUnit.Core;
using Antiphon.Server.Infrastructure.Data;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// Shared PostgreSQL testcontainer fixture. One container per test session, started lazily
/// on the first default-store consumer (CARD-0476 S1). Shared-store tests use
/// <see cref="TransactionalTestBase"/> against <c>antiphon_test</c>. Isolated consumers get a
/// cloned database via <see cref="CreateIsolatedSchemaAsync"/>.
/// </summary>
public class TestDbFixture
{
	internal const string TemplateDatabaseName = "antiphon_tmpl";
	internal const string SharedDatabaseName = "antiphon_test";
	internal const string ProbeMarker = "ANTIPHON_C476_PROBE";

	internal static TestDbFixtureLifecycle Lifecycle { get; } = new();

	public static string ConnectionString => Lifecycle.ConnectionString;

	internal static string MaintenanceConnectionString => Lifecycle.MaintenanceConnectionString;

	public static async Task InitializeAsync(AssemblyHookContext context, Action? warmAdditionalModel = null)
	{
		// CARD-0646: one awaited startup before tests, only when this selection reaches the store.
		if (SharedStoreWarmup.ProbeDefersWarmup(Environment.GetEnvironmentVariable(ProbeMarker)))
			return;
		if (!SharedStoreWarmup.SelectionNeedsSharedStore(context.AllTests, context.TestSessionContext.TestFilter))
			return;
		using var span = TestTrace.ChunkSpan("TestDbFixture initialize", "antiphon.fixture", "db-assembly");
		// Image/cache hits can prepare PostgreSQL without constructing an EF context. Build
		// the fixture model and any assembly-specific model while PostgreSQL starts, before
		// timed test bodies. These setup spans overlap and can sum past wall time.
		var fixtureModel = Task.Run(() =>
		{
			using var timing = TestTiming.BeginFixturePhase("db-runtime", TestPhaseKind.FixtureSetup, "runtime-model");
			using var db = new AppDbContext(TestDbFixtureLifecycle.BuildOptions("Host=runtime-model-warmup"));
			_ = db.Model;
			_ = db.Database.ProviderName;
		});
		var models = warmAdditionalModel is null
			? fixtureModel
			: Task.WhenAll(fixtureModel, Task.Run(warmAdditionalModel));
		Exception? startFailure = null;
		try { await Lifecycle.EnsureReadyAsync().ConfigureAwait(false); }
		catch (Exception ex) { startFailure = ex; }
		// A failed start still waits for the builds, so none outlives the hook, and stays the failure reported.
		try { await models.ConfigureAwait(false); }
		catch (Exception) when (startFailure is not null) { }
		if (startFailure is not null)
			System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(startFailure);
	}

	public static async Task DisposeAsync()
	{
		using var span = TestTrace.ChunkSpan("TestDbFixture dispose", "antiphon.fixture", "db-assembly");
		await Lifecycle.DisposeAsync();
		WriteProbeEvidence();
	}

	public static DbContextOptions<AppDbContext> CreateDbContextOptions(string? connectionString = null)
	{
		if (connectionString is not null)
			return TestDbFixtureLifecycle.BuildOptions(connectionString);
		return Lifecycle.CreateDbContextOptions();
	}

	public static DbContextOptions<AppDbContext> CreateDbContextOptions(
		string connectionString, params IInterceptor[] interceptors) =>
		TestDbFixtureLifecycle.BuildOptions(connectionString, interceptors);

	/// <summary>
	/// Returns a connection string to an empty, fully-migrated store. Isolation is a cloned
	/// database (<c>Database=test_…</c>), not a <c>SearchPath=</c> schema on the shared database.
	/// </summary>
	public static Task<IsolatedTestSchema> CreateIsolatedSchemaAsync() =>
		Lifecycle.CreateIsolatedSchemaAsync();

	internal static Task DropClonedDatabaseAsync(string databaseName) =>
		Lifecycle.DropClonedDatabaseAsync(databaseName);

	public AppDbContext CreateDbContext() => Lifecycle.CreateDbContext();

	private static void WriteProbeEvidence()
	{
		var raw = Environment.GetEnvironmentVariable(ProbeMarker);
		if (string.IsNullOrEmpty(raw))
			return;

		string? root = null;
		try
		{
			using var doc = JsonDocument.Parse(raw);
			if (doc.RootElement.TryGetProperty("root", out var rootEl))
				root = rootEl.GetString();
		}
		catch (JsonException)
		{
			return;
		}

		if (string.IsNullOrWhiteSpace(root))
			return;

		Directory.CreateDirectory(root);
		var payload = new Dictionary<string, object?>
		{
			["state"] = Lifecycle.State,
			["create"] = Lifecycle.Create,
			["start"] = Lifecycle.Start,
			["migrate"] = Lifecycle.Migrate,
			["protect"] = Lifecycle.Protect,
			["restore"] = Lifecycle.Restore,
			["schemaSource"] = Lifecycle.SchemaSource,
			["disposeOwned"] = Lifecycle.DisposeOwned,
			["teardownDispose"] = Lifecycle.TeardownDispose,
			["containerId"] = Lifecycle.ContainerId,
			["runnerBaseUrl"] = Environment.GetEnvironmentVariable(ProductionRunnerGuard.BaseUrlEnvVar),
			["ptyBackend"] = Environment.GetEnvironmentVariable(Antiphon.Agents.Pty.PtyBackendPolicy.EnvVar),
			["mvid"] = typeof(TestDbFixture).Assembly.ManifestModule.ModuleVersionId.ToString("D", CultureInfo.InvariantCulture)
		};
		File.WriteAllText(
			Path.Combine(root, "lifecycle.json"),
			JsonSerializer.Serialize(payload));
	}
}

/// <summary>
/// A migrated, disposable PostgreSQL database scoped to one consumer (a clone of the assembly
/// template). The type name is the historical contract; isolation is per-database, not per-schema.
/// </summary>
public sealed class IsolatedTestSchema : IAsyncDisposable
{
	private readonly string _databaseName;
	private readonly TestDbFixtureLifecycle _lifecycle;

	internal IsolatedTestSchema(string databaseName, string connectionString)
		: this(databaseName, connectionString, TestDbFixture.Lifecycle)
	{
	}

	internal IsolatedTestSchema(string databaseName, string connectionString, TestDbFixtureLifecycle lifecycle)
	{
		_databaseName = databaseName;
		ConnectionString = connectionString;
		_lifecycle = lifecycle;
	}

	public string ConnectionString { get; }

	public AppDbContext CreateDbContext() => new(TestDbFixture.CreateDbContextOptions(ConnectionString));

	public async ValueTask DisposeAsync()
	{
		await _lifecycle.DropClonedDatabaseAsync(_databaseName);
	}
}

/// <summary>
/// Base class for tests that need database access with transaction rollback isolation.
/// Each test runs inside a transaction that is rolled back on dispose.
/// </summary>
/// <remarks>
/// Both hooks are idempotent per test instance. This type compiles into
/// Antiphon.Tests.Support.Persistence (CARD-1729), and TUnit reflection discovery registers its
/// hooks once from that assembly and again for a subclass in Antiphon.Tests, so each hook can run
/// twice: a second setup would leak an open transaction, and a second teardown read the disposed
/// context (all of WorkflowEngineTests red in After(Test), rc e4e44164 group 89).
/// </remarks>
public abstract class TransactionalTestBase
{
	private readonly TestDbFixture _fixture;
	private bool _setUp;
	private bool _tornDown;
	protected AppDbContext DbContext { get; private set; } = null!;

	protected TransactionalTestBase(TestDbFixture fixture)
	{
		_fixture = fixture;
	}

	[Before(Test)]
	public async Task SetupAsync()
	{
		if (_setUp)
			return;
		_setUp = true;
		DbContext = _fixture.CreateDbContext();
		await DbContext.Database.BeginTransactionAsync();
	}

	[After(Test)]
	public async Task TeardownAsync()
	{
		if (!_setUp || _tornDown)
			return;
		_tornDown = true;
		if (DbContext.Database.CurrentTransaction is not null)
		{
			await DbContext.Database.RollbackTransactionAsync();
		}
		await DbContext.DisposeAsync();
	}
}
