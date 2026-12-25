using System.Text;
using Antiphon.Tests.Application;
using Npgsql;
using World = Antiphon.Tests.Application.PostLandMutationWorld;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// One post-land world per test process, copied for every test that asks for the default world.
/// Building a <see cref="World"/> runs a full land plus a provisioned mutation task (~110 git
/// processes, most of a PostLand test's time); copying it is a directory copy and a database clone.
/// <para>
/// The first default world is built normally, then frozen: its services are disposed, its pools
/// cleared and its database's backends ended, so its folder and database become read-only
/// templates for the rest of the process (the database dies with the test container; the folder is
/// deleted at process exit). A copy:
/// </para>
/// <list type="bullet">
/// <item>copies the folder to <c>%TEMP%/antiphon-c448-&lt;new id&gt;</c>. Every absolute path the
/// world stored (git config, gitfiles, worktrees/*/gitdir, lock reasons, task files) contains the
/// template's 32-hex id once, so replacing that same-length token rewrites every spelling (either
/// slash, JSON-escaped). Objects, packs and the index are not touched (no absolute paths; checksums);</item>
/// <item>clones the template database (<c>CREATE DATABASE … TEMPLATE … STRATEGY FILE_COPY</c>) and
/// replaces the token in every text/json column in one server-side statement;</item>
/// <item>attaches a harness to both (<see cref="LandingSafetyHarness.Attach"/>) and restores the
/// world's identities, the fake runner's store id and the verifier's record.</item>
/// </list>
/// Anything unexpected while building the snapshot (a reparse point in the tree, a failure) turns it
/// off for the process and worlds are built as before. <c>ANTIPHON_TEST_WORLD_SNAPSHOT=off</c> too.
/// </summary>
internal static partial class PostLandWorldSnapshot
{
    public sealed record WorldState(Guid HostTaskId, string SeedSha, Guid TaskId, Guid Operation, Guid Original,
        Guid Companion, Guid OtherCompanion, Guid? VerificationStoreId, int VerifierCalls,
        (string Worktree, string? Filter)[] VerifierInvocations);

    private sealed record Template(string Root, string Token, string Database, string ConnectionString, WorldState State);

    private const string RootPrefix = "antiphon-c448-";
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static Template? _template;
    private static bool _broken;

    public static async Task<World> CopyAsync(Func<Task<World>> build)
    {
        var template = await TemplateAsync(build).ConfigureAwait(false);
        return template is null ? await build().ConfigureAwait(false) : await CopyFromAsync(template).ConfigureAwait(false);
    }

    private static async Task<Template?> TemplateAsync(Func<Task<World>> build)
    {
        if (_template is not null || _broken) return _template;
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_template is not null || _broken) return _template;
            using var span = TestTrace.Span("world-snapshot build");
            var world = await build().ConfigureAwait(false);
            try
            {
                var root = Path.GetFullPath(world.Host.Fixture.Root);
                var token = Path.GetFileName(root)[RootPrefix.Length..];
                if (token.Length != 32 || !token.All(Uri.IsHexDigit) || HasReparsePoint(root))
                    throw new InvalidOperationException("world root is not a plain antiphon-c448-<id> tree");
                var state = world.Capture();
                var schema = world.Host.Schema;
                // Freeze: no service, pooled connection or backend may hold the template open.
                await world.Host.Services.DisposeAsync().ConfigureAwait(false);
                NpgsqlConnection.ClearPool(new NpgsqlConnection(schema.ConnectionString));
                var database = new NpgsqlConnectionStringBuilder(schema.ConnectionString).Database!;
                await using (var maintenance = new NpgsqlConnection(TestDbFixture.MaintenanceConnectionString))
                {
                    await maintenance.OpenAsync().ConfigureAwait(false);
                    await TestDbFixtureLifecycle.TerminateBackendsAsync(maintenance, database).ConfigureAwait(false);
                }
                AppDomain.CurrentDomain.ProcessExit += (_, _) => DeleteTree(root);
                _template = new(root, token, database, schema.ConnectionString, state);
                span?.SetTag("antiphon.world.root", Path.GetFileName(root));
                return _template;
            }
            catch
            {
                await world.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch (Exception ex)
        {
            _broken = true;
            Console.Error.WriteLine($"world-snapshot disabled: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task<World> CopyFromAsync(Template template)
    {
        using var span = TestTrace.Span("world-snapshot copy");
        var token = Guid.NewGuid().ToString("N");
        var root = Path.Combine(Path.GetDirectoryName(template.Root)!, RootPrefix + token);
        string Rewrite(string text) => text.Replace(template.Token, token, StringComparison.OrdinalIgnoreCase);
        try
        {
            using (TestTrace.Span("world-snapshot files"))
                CopyTree(template.Root, root, Encoding.ASCII.GetBytes(template.Token), Encoding.ASCII.GetBytes(token));
            IsolatedTestSchema schema;
            using (TestTrace.Span("world-snapshot database"))
                schema = await CloneDatabaseAsync(template, token).ConfigureAwait(false);
            return World.FromSnapshot(root, template.State, schema, Rewrite);
        }
        catch
        {
            DeleteTree(root);
            throw;
        }
    }

    private static Task<IsolatedTestSchema> CloneDatabaseAsync(Template template, string token) =>
        CloneDatabaseAsync(template.Database, template.ConnectionString, template.Token, token);
}
