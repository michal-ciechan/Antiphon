using System.Runtime.CompilerServices;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using TUnit.Core.Interfaces;

namespace Antiphon.Review.Extensions.Scripts.Tests;

[Category("Unit")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class ScriptReviewExtensionBackendTests
{
    private static readonly ReviewExtensionRequest Request = new(
        new Dictionary<string, JsonElement> { ["service"] = JsonSerializer.SerializeToElement("billing") },
        new("repo", 2, "base", "head", 1));

    [Test]
    [Arguments("echo", "ok", true)]
    [Arguments("invalid", "invalid-output", true)]
    [Arguments("overflow", "response-too-large", true)]
    [Arguments("delay", "timeout", true)]
    [Arguments("echo", "invalid-configuration", false)]
    public Task Enforces_the_child_process_contract(string mode, string expected, bool allowed) =>
        AssertProcessAsync(mode, expected, allowed, "none", allowed ? "none" : null);

    [Test]
    [ScriptPlatform(windows: true)]
    [Arguments("job-limits", "windows-job")]
    [Arguments("sandbox", "windows-job-low-integrity")]
    public Task Windows_containment_limits_child_count_and_keeps_only_the_script_pipes(string isolation, string active) =>
        AssertProcessAsync("try-child", "ok", true, isolation, active);

    [Test]
    [ScriptPlatform(windows: false)]
    public Task Linux_sandbox_without_bubblewrap_refuses_to_launch() =>
        AssertProcessAsync("echo", "isolation-unavailable", true, "sandbox", null);

    private static async Task AssertProcessAsync(string mode, string expected, bool allowed, string isolation, string? active)
    {
        var host = Environment.ProcessPath!;
        string[] arguments = Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? [typeof(ScriptReviewExtensionBackendTests).Assembly.Location, ScriptFixture.Prefix + mode]
            : [ScriptFixture.Prefix + mode];
        var settings = new ScriptReviewExtensionSettings
        {
            ScriptAllowedExecutables = allowed ? [host] : [],
            ScriptEnvironmentAllowlist = ["SystemRoot", "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_ARM64"],
            Extensions = { ["risk"] = new()
            {
                Executable = host,
                Isolation = isolation,
                Arguments = arguments,
                TimeoutSeconds = mode == "delay" ? "1" : "10",
            } },
        };
        var result = await new ScriptReviewExtensionBackend(new SettingsMonitor(settings))
            .InvokeAsync("risk", Request, CancellationToken.None);
        result.Status.ShouldBe(expected);
        result.Isolation.ShouldBe(active);
        if (expected != "ok")
        {
            result.Value.ShouldBeNull();
            return;
        }

        var output = result.Value!.Value;
        if (mode == "try-child")
            output.GetProperty("blockedChild").GetBoolean().ShouldBeTrue();
        output.GetProperty("argument").GetString().ShouldBe("billing");
        output.GetProperty("repository").GetString().ShouldBe("repo");
        output.GetProperty("hasPath").GetBoolean().ShouldBeFalse();
        var workingDirectory = output.GetProperty("workingDirectory").GetString()!;
        Path.GetFileName(workingDirectory).ShouldStartWith("antiphon-review-");
        Directory.Exists(workingDirectory).ShouldBeFalse();
    }

    private sealed class SettingsMonitor(ScriptReviewExtensionSettings value) : IOptionsMonitor<ScriptReviewExtensionSettings>
    {
        public ScriptReviewExtensionSettings CurrentValue => value;
        public ScriptReviewExtensionSettings Get(string? name) => value;
        public IDisposable? OnChange(Action<ScriptReviewExtensionSettings, string?> listener) => null;
    }
}

public sealed class ScriptPlatformAttribute(bool windows) : SkipAttribute("Requires the matching native script isolation platform.")
{
    public override Task<bool> ShouldSkip(TestRegisteredContext context) =>
        Task.FromResult(windows ? !OperatingSystem.IsWindows() : !OperatingSystem.IsLinux());
}

public sealed class ProcessSpawnLimit : IParallelLimit
{
    public int Limit => 1;
}

internal static class ScriptFixture
{
    internal const string Prefix = "--antiphon-review-script-fixture=";

#pragma warning disable CA2255 // Enter the child fixture before test discovery or test host startup.
    [ModuleInitializer]
    internal static void Run()
    {
        var argv = Environment.GetCommandLineArgs();
        if (argv.Length != 2 || !argv[1].StartsWith(Prefix, StringComparison.Ordinal))
            return;

        using var input = JsonDocument.Parse(Console.OpenStandardInput());
        switch (argv[1][Prefix.Length..])
        {
            case "try-child":
            case "echo":
                var blockedChild = false;
                if (argv[1] == Prefix + "try-child")
                {
                    try
                    {
                        var child = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
                        {
                            UseShellExecute = false,
                            CreateNoWindow = true,
                        };
                        if (Path.GetFileNameWithoutExtension(child.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                            child.ArgumentList.Add(typeof(ScriptFixture).Assembly.Location);
                        child.ArgumentList.Add(Prefix + "echo");
                        using var process = System.Diagnostics.Process.Start(child);
                        if (process is { HasExited: false })
                            process.Kill();
                    }
                    catch (System.ComponentModel.Win32Exception)
                    {
                        blockedChild = true;
                    }
                }
                Console.Write(JsonSerializer.Serialize(new
                {
                    blockedChild,
                    argument = input.RootElement.GetProperty("arguments").GetProperty("service").GetString(),
                    repository = input.RootElement.GetProperty("context").GetProperty("repositoryKey").GetString(),
                    hasPath = Environment.GetEnvironmentVariable("PATH") is not null,
                    workingDirectory = Environment.CurrentDirectory,
                }));
                break;
            case "invalid":
                Console.Write("invalid json");
                break;
            case "overflow":
                Console.Error.Write(new string('x', 17 * 1024));
                break;
            case "delay":
                Thread.Sleep(TimeSpan.FromSeconds(10));
                break;
        }
        Environment.Exit(0);
    }
#pragma warning restore CA2255
}
