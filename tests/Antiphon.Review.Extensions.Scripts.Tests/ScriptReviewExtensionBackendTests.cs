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
    public async Task Enforces_the_child_process_contract(string mode, string expected, bool allowed)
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
                Arguments = arguments,
                TimeoutSeconds = mode == "delay" ? "1" : "10",
            } },
        };
        var result = await new ScriptReviewExtensionBackend(new SettingsMonitor(settings))
            .InvokeAsync("risk", Request, CancellationToken.None);
        result.Status.ShouldBe(expected);
        if (expected != "ok")
        {
            result.Value.ShouldBeNull();
            return;
        }

        var output = result.Value!.Value;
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
            case "echo":
                Console.Write(JsonSerializer.Serialize(new
                {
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
