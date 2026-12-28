using Antiphon.Tests.TestHelpers;

// The .NET host calls StartupHook.Initialize before it enters Microsoft.Testing.Platform.
// Only fixture-owned crash workers install this hook.
internal static class StartupHook
{
    internal const string Variable = "DOTNET_STARTUP_HOOKS";

    public static void Initialize()
    {
        if (Environment.GetEnvironmentVariable(Variable) != typeof(StartupHook).Assembly.Location)
            return;

        if (Environment.GetEnvironmentVariable(WorktreeRetirementCrashWorker.Marker) is not null)
        {
            using (TestTrace.ChunkSpan("retirement worker direct startup"))
                Environment.SetEnvironmentVariable(Variable, null);

            WorktreeRetirementCrashWorker.RunBeforeDiscoveryAsync().GetAwaiter().GetResult();
            return;
        }

        if (Environment.GetEnvironmentVariable(RepositoryJournalCrashWorker.Marker) is { } payload)
        {
            Environment.SetEnvironmentVariable(Variable, null);
            OwnedWorkerExit.RunAndExitAsync(RepositoryJournalCrashWorker.Marker, RepositoryJournalCrashWorker.RunAsync, payload).GetAwaiter().GetResult();
        }
    }
}
