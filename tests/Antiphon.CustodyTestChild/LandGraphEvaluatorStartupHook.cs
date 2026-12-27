// The .NET host calls this type by name before Main. Only the fixture's evaluator
// should wait. The audit and its SDK query also inherit DOTNET_STARTUP_HOOKS.
internal static class StartupHook
{
    public static void Initialize()
    {
        if (OperatingSystem.IsWindows()
            && Environment.GetEnvironmentVariable("ANTIPHON_TEST_EVALUATOR_GATE") is { } gate
            && Environment.GetCommandLineArgs().Contains("--canary-record"))
        {
            using var release = EventWaitHandle.OpenExisting(gate);
            release.WaitOne();
        }
    }
}
