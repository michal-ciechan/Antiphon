using System.Diagnostics;
using System.Text.Json;
using Antiphon.Tests.TestHelpers;
using static Antiphon.Tests.TestHelpers.IndexDriverFixture;

// Run the fixture payload before discovery, without booting another test host or database.
internal static class StartupHook
{
    public static void Initialize()
    {
        if (System.Reflection.Assembly.GetEntryAssembly() != typeof(StartupHook).Assembly ||
            Environment.GetEnvironmentVariable(RequestVariable) is not { } json) return;
        Environment.SetEnvironmentVariable("DOTNET_STARTUP_HOOKS", null);
        var step = JsonSerializer.Deserialize<Step>(json)!;
        if (step.Verb is not ("--list-sdks" or "build" or "run") ||
            !File.Exists(Path.Combine(step.Root, "fixture-owner.txt"))) Environment.Exit(2);

        var temp = Environment.GetEnvironmentVariable("TMPDIR");
        var owned = temp is not null && File.Exists(Path.Combine(temp, ".lease"))
            && File.ReadAllText(Path.Combine(temp, ".lease")).EndsWith(" " + step.Worker, StringComparison.Ordinal);
        if (owned) Directory.CreateDirectory(Path.Combine(temp!, "SDKtmp"));
        int? journalPid = null;
        if (Directory.Exists(Children(step.Root)))
            foreach (var file in Directory.GetFiles(Children(step.Root), "*.json"))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (doc.RootElement.GetProperty("Purpose").GetString() == "land-index-regen")
                    journalPid = doc.RootElement.GetProperty("ProcessId").GetInt32();
            }
        using var leaf = step.Verb == step.Block
            ? Process.Start(new ProcessStartInfo("pwsh")
            {
                UseShellExecute = false, ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep 180" },
            }) : null;
        var observation = new Observation(Environment.ProcessId, leaf?.Id, temp, owned, journalPid,
            Environment.GetEnvironmentVariable("UseSharedCompilation"),
            Environment.GetEnvironmentVariable("MSBUILDDISABLENODEREUSE"),
            Environment.GetEnvironmentVariable("DOTNET_CLI_USE_MSBUILD_SERVER"),
            Environment.GetEnvironmentVariable("DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"));
        File.WriteAllText(Path.Combine(step.Root, step.Verb + ".json"), JsonSerializer.Serialize(observation));
        if (leaf is not null)
        {
            var ready = Ready(step.Root);
            File.WriteAllText(ready + ".tmp", JsonSerializer.Serialize(new { cut = Cut, worker = step.Worker }));
            File.Move(ready + ".tmp", ready);
            leaf.WaitForExit();
        }
        Console.WriteLine(step.Verb == "run" ? "derived-impact-index unchanged" : "fixture SDK");
        Environment.Exit(0);
    }
}
