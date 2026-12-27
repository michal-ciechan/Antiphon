using Antiphon.Tests.TestHelpers;

// Fixture-owned workers and the Windows land-graph evaluator can opt in before Main.
internal static class StartupHook
{
    internal const string Variable = "DOTNET_STARTUP_HOOKS";
    internal const string EvaluatorGate = "ANTIPHON_TEST_EVALUATOR_GATE";

    public static void Initialize()
    {
        if (Environment.GetEnvironmentVariable(Variable) != typeof(StartupHook).Assembly.Location)
            return;

        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable(EvaluatorGate) is { } gate)
        {
            // The audit and SDK query inherit the hook too. Hold only the evaluator.
            if (Environment.GetCommandLineArgs().Contains("--canary-record"))
            {
                using var release = EventWaitHandle.OpenExisting(gate);
                release.WaitOne();
            }
            return;
        }

        if (Environment.GetEnvironmentVariable(WorktreeRetirementCrashWorker.Marker) is not null)
        {
            using (TestTrace.ChunkSpan("retirement worker direct startup"))
                Environment.SetEnvironmentVariable(Variable, null);

            WorktreeRetirementCrashWorker.RunBeforeDiscoveryAsync().GetAwaiter().GetResult();
            return;
        }

        if (TestWorkerModes.Requested() is { } worker && worker.Mode.Marker == RepositoryJournalCrashWorker.Marker)
        {
            Environment.SetEnvironmentVariable(Variable, null);
            TestWorkerModes.RunAndExitAsync(worker.Mode, worker.Payload).GetAwaiter().GetResult();
        }
    }
}
