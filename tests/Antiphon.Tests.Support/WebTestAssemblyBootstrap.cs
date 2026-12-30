using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// Web test assemblies link ProductionRunnerGuardAssemblyHook at order 0, then call this
/// from their order 1 assembly hook. TUnit discovers assembly hooks in the consumer only.
/// </summary>
public static class WebTestAssemblyBootstrap
{
    public static async Task InitializeAsync(AssemblyHookContext context,
        Func<Task>? beforeDatabase = null, Action? warmAdditionalModel = null)
    {
        PtyBackendEnvGuard.ClearInheritedPtyBackend();
        if (beforeDatabase is not null)
            await beforeDatabase();
        await TestDbFixture.InitializeAsync(context, warmAdditionalModel);
    }

    /// <summary>Pass as warmAdditionalModel in assemblies that use the bridge queue.</summary>
    public static void WarmBridgeModel()
    {
        using var timing = TestTiming.BeginFixturePhase("harness-runtime", TestPhaseKind.FixtureSetup, "harness-model");
        BridgeQueueHarness.WarmModel();
    }

    // A class teardown (harness dispose, clone drop) is seconds; past this the fixture goes anyway and names the classes.
    private static readonly TimeSpan ClassTeardownBound = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Waits for the After(Class) work that is still running, then disposes what <paramref name="beforeDatabase"/> shares
    /// over the whole run, and then the database.
    /// </summary>
    public static Task DisposeAsync(Func<Task>? beforeDatabase = null) =>
        DisposeAfterClassTeardownsAsync(ClassTeardownTracker.Default, async () =>
        {
            try
            {
                if (beforeDatabase is not null)
                    await beforeDatabase();
            }
            finally { await TestDbFixture.DisposeAsync(); }
        }, ClassTeardownBound);

    /// <summary>For an After(Assembly) hook of its own that disposes something an After(Class) uses.</summary>
    public static Task WaitForClassTeardownsAsync() => WaitForClassTeardownsAsync(ClassTeardownTracker.Default, ClassTeardownBound);

    /// <summary>
    /// TUnit can start After(Assembly) while another class's After(Class) still runs; wait for those before the shared
    /// store goes, so their clone drops do not hit a disposed fixture.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> DisposeAfterClassTeardownsAsync(
        ClassTeardownTracker tracker, Func<Task> dispose, TimeSpan bound)
    {
        var open = await WaitForClassTeardownsAsync(tracker, bound).ConfigureAwait(false);
        await dispose().ConfigureAwait(false);
        return open;
    }

    private static async Task<IReadOnlyList<string>> WaitForClassTeardownsAsync(ClassTeardownTracker tracker, TimeSpan bound)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var open = await tracker.WaitForIdleAsync(bound).ConfigureAwait(false);
        if (open.Count > 0)
            Console.Error.WriteLine(
                $"ANTIPHON_FIXTURE_TEARDOWN class teardowns still open after {timer.ElapsedMilliseconds} ms; disposing anyway: {string.Join(", ", open)}");
        else if (timer.ElapsedMilliseconds >= 100)
            Console.Error.WriteLine(
                $"ANTIPHON_FIXTURE_TEARDOWN waited {timer.ElapsedMilliseconds} ms for open class teardowns");
        return open;
    }
}
