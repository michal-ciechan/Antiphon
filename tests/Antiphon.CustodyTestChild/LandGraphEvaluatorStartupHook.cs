// The .NET host calls this type by name before Main. Only the fixture's evaluator
// should wait. The audit and its SDK query also inherit DOTNET_STARTUP_HOOKS.
internal static class StartupHook
{
    public static void Initialize()
    {
        var args = Environment.GetCommandLineArgs();
        if (!args.Contains("--solution") || !args.Contains("--canary-record")) return;
        if (Environment.GetEnvironmentVariable("ANTIPHON_TEST_EVALUATOR_PIPE") is { } name)
        {
            using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", name);
            pipe.Connect(10_000);
            pipe.ReadByte();
        }
        if (Environment.GetEnvironmentVariable("ANTIPHON_TEST_HOLD_PASS2") == "1")
            Console.SetOut(new Pass2Writer(Console.Out));
        if (Environment.GetEnvironmentVariable("ANTIPHON_TEST_EVALUATOR_GATE") is not { } gate) return;
        if (OperatingSystem.IsWindows())
        {
            using var release = EventWaitHandle.OpenExisting(gate);
            release.WaitOne();
        }
        else
        {
            using var release = File.OpenRead(gate);
            release.ReadByte();
        }
    }

    // The parent keeps stdin open until it kills this evaluator. A lost parent releases the wait.
    private sealed class Pass2Writer(TextWriter output) : TextWriter
    {
        public override System.Text.Encoding Encoding => output.Encoding;
        public override void Flush() => output.Flush();
        public override void Write(char value) => output.Write(value);

        public override void WriteLine(string? value)
        {
            output.WriteLine(value);
            if (value != "phase=pass2") return;
            output.WriteLine("held=pass2");
            output.Flush();
            // The outer launcher cannot read this stdout until the gate exits.
            if (Environment.GetEnvironmentVariable("ANTIPHON_TEST_PASS2_PIPE") is { } name)
            {
                using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", name);
                pipe.Connect(10_000);
                var args = Environment.GetCommandLineArgs();
                using var writer = new StreamWriter(pipe) { AutoFlush = true };
                writer.WriteLine(args[Array.IndexOf(args, "--canary-record") + 1]);
                writer.WriteLine(Environment.ProcessId);
                pipe.ReadByte();
                return;
            }
            Console.ReadLine();
        }
    }
}
