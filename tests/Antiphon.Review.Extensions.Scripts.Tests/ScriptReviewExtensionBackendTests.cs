using System.Runtime.CompilerServices;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using TUnit.Core.Exceptions;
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
    [Arguments("job-limits", "windows-job")]
    [Arguments("sandbox", "windows-job-low-integrity")]
    public Task Windows_containment_limits_child_count_and_keeps_only_the_script_pipes(string isolation, string active)
    {
        if (!OperatingSystem.IsWindows())
            throw new SkipTestException("Requires native Windows job containment.");
        return AssertProcessAsync("try-child", "ok", true, isolation, active);
    }

    [Test]
    public Task Linux_sandbox_without_bubblewrap_refuses_to_launch()
    {
        if (!OperatingSystem.IsLinux())
            throw new SkipTestException("Requires the Linux bubblewrap selection path.");
        return AssertProcessAsync("echo", "isolation-unavailable", true, "sandbox", null);
    }

    /// <summary>
    /// CARD-2424 V-8: a command node's child. Refusals start nothing (the marker stays absent); on Linux a fixture wrapper stands
    /// in for bubblewrap and records the launcher argv (the worktree read-only at /work/checkout and the working directory,
    /// --unshare-all, nothing above the worktree bound); on Windows the child runs in the low-integrity job in the worktree. On
    /// both: no parent GH_TOKEN, empty stdin, an argument with a space and ';' as one element, acceptExit, the 16 KiB stdout cap
    /// and the deadline.
    /// </summary>
    [Test]
    [Timeout(20_000)] // Provisional CARD-1563 exception: 5 child starts at up to 0.75 s plus a 1 s deadline; matches the sibling 20_000.
    public async Task Command_checkout_is_read_only_and_has_no_credential_environment(CancellationToken ct)
    {
        var root = Directory.CreateTempSubdirectory("antiphon-c2424-").FullName;
        var worktree = Path.Combine(root, "wt");
        Directory.CreateDirectory(worktree);
        await File.WriteAllTextAsync(Path.Combine(worktree, "nonce.txt"), "nonce", ct);
        var marker = Path.Combine(root, "started");
        if (OperatingSystem.IsWindows())
            marker = Path.Combine(LowIntegrityWritableDirectory(root), "started");
        var previousToken = Environment.GetEnvironmentVariable("GH_TOKEN");
        Environment.SetEnvironmentVariable("GH_TOKEN", "canary");
        try
        {
            var host = Environment.ProcessPath!;
            string[] prefix = Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                ? [typeof(ScriptReviewExtensionBackendTests).Assembly.Location]
                : [];
            string? wrapper = null;
            if (!OperatingSystem.IsWindows())
            {
                // Written, closed and chmodded before the first start (ETXTBSY). It execs the fixture, so it is one process.
                wrapper = Path.Combine(root, "bwrap");
                await File.WriteAllTextAsync(wrapper, "#!/bin/sh\nexec " + string.Join(" ", prefix.Prepend(host).Select(Quote))
                    + " " + Quote(ScriptFixture.Prefix + "wrapper") + " \"$@\"\n", ct);
                File.SetUnixFileMode(wrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            string[] Arguments(params string[] fixture) =>
                [.. prefix, ScriptFixture.Prefix + "command-child", "--fixture-marker=" + marker, .. fixture];

            ScriptReviewExtensionSettings Settings(bool allowed = true, string? bubblewrap = "", params string[] extraEnvironment) => new()
            {
                ScriptAllowedExecutables = allowed ? [host] : [],
                ScriptBubblewrapExecutable = bubblewrap == "" ? wrapper : bubblewrap,
                ScriptEnvironmentAllowlist = ["SystemRoot", "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_ARM64", .. extraEnvironment],
            };

            Task<ReviewCommandResult> RunAsync(ScriptReviewExtensionSettings settings, string[] arguments, string isolation = "sandbox",
                int seconds = 5, int[]? accept = null) =>
                new ScriptReviewExtensionBackend(new SettingsMonitor(settings)).RunCommandAsync(
                    new(host, arguments, worktree, isolation, seconds, accept ?? [0]), ct);

            // Refusals: nothing starts.
            var plain = Arguments();
            var refusals = new List<(string Name, Func<Task<ReviewCommandResult>> Run, string Expected)>
            {
                ("allowlist names GH_TOKEN", () => RunAsync(Settings(extraEnvironment: ["GH_TOKEN"]), plain), "invalid-configuration"),
                ("isolation none with a checkout", () => RunAsync(Settings(), plain, isolation: "none"), "isolation-unavailable"),
                ("executable not allowlisted", () => RunAsync(Settings(allowed: false), plain), "invalid-configuration"),
            };
            if (OperatingSystem.IsLinux())
                refusals.Add(("sandbox without bubblewrap", () => RunAsync(Settings(bubblewrap: null), plain), "isolation-unavailable"));
            foreach (var (name, run, expected) in refusals)
            {
                var refused = await run();
                refused.Status.ShouldBe(expected, name);
                refused.Stdout.ShouldBeNull(name);
                File.Exists(marker).ShouldBeFalse($"{name}: no child started");
            }

            // The contract run.
            var result = await RunAsync(Settings(), Arguments("{checkout}", "a b;echo x", "{scratch}"));
            result.Status.ShouldBe("ok", result.Stdout);
            File.Exists(marker).ShouldBeTrue("the child started");
            using (var record = JsonDocument.Parse(result.Stdout!))
            {
                var observed = record.RootElement;
                observed.GetProperty("ghToken").GetBoolean().ShouldBeFalse("the parent's GH_TOKEN does not reach the child");
                observed.GetProperty("stdinLength").GetInt32().ShouldBe(0, "stdin is empty");
                var argv = observed.GetProperty("argv").EnumerateArray().Select(item => item.GetString()!).ToList();
                if (OperatingSystem.IsLinux())
                {
                    result.Isolation.ShouldBe("linux-bubblewrap");
                    argv.ShouldContain("--unshare-all");
                    argv.ShouldNotContain("--bind");
                    Contains(argv, "--ro-bind", worktree, "/work/checkout").ShouldBeTrue(string.Join(" ", argv));
                    Contains(argv, "--chdir", "/work/checkout").ShouldBeTrue(string.Join(" ", argv));
                    // Nothing above the worktree is bound: in the launcher argv (before "--"; after it come the child's own
                    // arguments, where {scratch} is /tmp) the worktree's parent and every further ancestor appear only as the
                    // target of a fresh filesystem (--tmpfs /tmp, --proc, --dev), never as a bind source or destination.
                    var ancestors = Ancestors(worktree);
                    var separator = argv.IndexOf("--");
                    separator.ShouldBeGreaterThan(0, "the launcher argv ends at --");
                    for (var i = 0; i < separator; i++)
                    {
                        if (ancestors.Contains(argv[i].Length > 1 ? argv[i].TrimEnd('/') : argv[i]))
                            (i > 0 && argv[i - 1] is "--tmpfs" or "--proc" or "--dev").ShouldBeTrue($"argv[{i}] {argv[i]} is above the worktree");
                    }
                    var child = argv.Skip(separator + 1).ToList();
                    child[0].ShouldBe(host);
                    child.ShouldContain("/work/checkout");
                    child.ShouldContain("a b;echo x");
                    child.ShouldContain("/tmp");
                    child.ShouldNotContain("{checkout}");
                }
                else if (OperatingSystem.IsWindows())
                {
                    result.Isolation.ShouldBe("windows-job-low-integrity");
                    observed.GetProperty("nonceReadable").GetBoolean().ShouldBeTrue();
                    Path.GetFullPath(observed.GetProperty("workingDirectory").GetString()!).TrimEnd('\\')
                        .ShouldBe(Path.GetFullPath(worktree).TrimEnd('\\'), StringCompareShould.IgnoreCase);
                    argv.ShouldContain(worktree);
                    argv.ShouldContain("a b;echo x");
                    argv.ShouldNotContain("{checkout}");
                }
            }

            // acceptExit: exit 1 discards a SARIF-looking stdout unless 1 is accepted.
            var rejected = await RunAsync(Settings(), Arguments("--fixture-exit=1"));
            rejected.Status.ShouldBe("process-error");
            rejected.Stdout.ShouldBeNull();
            rejected.ExitCode.ShouldBe(1);
            var accepted = await RunAsync(Settings(), Arguments("--fixture-exit=1"), accept: [0, 1]);
            accepted.Status.ShouldBe("ok");
            accepted.Stdout.ShouldBe(ScriptFixture.SarifBody);

            // 17 KiB of stdout is over the cap, and a 1-second deadline stops a 10-second child.
            var overflow = await RunAsync(Settings(), Arguments("--fixture-overflow"));
            overflow.Status.ShouldBe("response-too-large");
            overflow.Stdout.ShouldBeNull();
            var delay = await RunAsync(Settings(), Arguments("--fixture-delay"), seconds: 1);
            delay.Status.ShouldBe("timeout");
            delay.Stdout.ShouldBeNull();
        }
        finally
        {
            Environment.SetEnvironmentVariable("GH_TOKEN", previousToken);
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// The Windows sandbox child runs with a low-integrity token, which cannot write into the medium-integrity temp root, so the
    /// start marker lives in its own subdirectory labelled low (inside the root, deleted with it). Only that subdirectory is
    /// labelled: the worktree stays medium, so the child still cannot write to the checkout. The label is checked here, so a
    /// refused run's absent marker means nothing started, not that the child could not write it.
    /// </summary>
    private static string LowIntegrityWritableDirectory(string root)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, "marker")).FullName;
        var saved = Path.Combine(root, "marker.acl");
        Icacls(Path.GetFullPath(directory), "/setintegritylevel", "low");
        Icacls(Path.GetFullPath(directory), "/save", Path.GetFullPath(saved));
        // /save writes the SDDL (UTF-16), which names the label by its SDDL alias rather than a localized display name.
        var sddl = File.ReadAllText(saved, System.Text.Encoding.Unicode);
        sddl.ShouldContain(";LW)", Case.Sensitive, $"the marker directory carries a low mandatory label: {sddl}");
        sddl.ShouldContain("(ML;", Case.Sensitive, $"the marker directory carries a low mandatory label: {sddl}");
        return directory;

        static void Icacls(params string[] arguments)
        {
            var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "icacls.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);
            using var process = System.Diagnostics.Process.Start(start)!;
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            process.ExitCode.ShouldBe(0, output + error.Result);
        }
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static bool Contains(IReadOnlyList<string> argv, params string[] sequence) =>
        Enumerable.Range(0, Math.Max(0, argv.Count - sequence.Length + 1)).Any(start => sequence.Select((item, offset) => argv[start + offset] == item).All(match => match));

    private static HashSet<string> Ancestors(string path)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        for (var parent = Path.GetDirectoryName(Path.GetFullPath(path)); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
            set.Add(parent.Length > 1 ? parent.TrimEnd('/') : parent);
        return set;
    }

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

public sealed class ProcessSpawnLimit : IParallelLimit
{
    public int Limit => 1;
}

internal static class ScriptFixture
{
    internal const string Prefix = "--antiphon-review-script-fixture=";

    /// <summary>What <c>--fixture-exit=N</c> prints before it exits N: a SARIF-looking body that acceptExit must discard.</summary>
    internal const string SarifBody = """{"version":"2.1.0","runs":[]}""";

#pragma warning disable CA2255 // Enter the child fixture before test discovery or test host startup.
    [ModuleInitializer]
    internal static void Run()
    {
        var argv = Environment.GetCommandLineArgs();
        // CARD-2424: the command modes are chosen by an argument anywhere on the line, before the JSON-stdin modes below.
        // wrapper stands in for bubblewrap (it receives the launcher argv); command-child is the command node child.
        var wrapperAt = Array.IndexOf(argv, Prefix + "wrapper");
        var childAt = Array.IndexOf(argv, Prefix + "command-child");
        if (wrapperAt > 0 || childAt > 0)
            RunCommand(argv[((wrapperAt > 0 ? wrapperAt : childAt) + 1)..]);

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

    /// <summary>
    /// Records what the command child sees: its arguments (for the wrapper, the launcher argv), whether GH_TOKEN is set, how many
    /// bytes arrived on stdin, whether nonce.txt in the working directory is readable, and the working directory. Stdin is counted,
    /// never parsed. --fixture-exit=N, --fixture-overflow and --fixture-delay replace the record.
    /// </summary>
    private static void RunCommand(string[] rest)
    {
        if (rest.FirstOrDefault(argument => argument.StartsWith("--fixture-marker=", StringComparison.Ordinal)) is { } marker)
            File.WriteAllText(marker["--fixture-marker=".Length..], "started");
        var stdinLength = 0;
        using (var stdin = Console.OpenStandardInput())
        {
            var buffer = new byte[4096];
            int read;
            while ((read = stdin.Read(buffer, 0, buffer.Length)) > 0)
                stdinLength += read;
        }

        if (rest.FirstOrDefault(argument => argument.StartsWith("--fixture-exit=", StringComparison.Ordinal)) is { } exit)
        {
            Console.Write(SarifBody);
            Console.Out.Flush();
            Environment.Exit(int.Parse(exit["--fixture-exit=".Length..], System.Globalization.CultureInfo.InvariantCulture));
        }
        if (rest.Contains("--fixture-overflow"))
        {
            Console.Write(new string('x', 17 * 1024));
            Console.Out.Flush();
            Environment.Exit(0);
        }
        if (rest.Contains("--fixture-delay"))
        {
            Thread.Sleep(TimeSpan.FromSeconds(10));
            Environment.Exit(0);
        }

        bool nonceReadable;
        try
        {
            nonceReadable = File.ReadAllText("nonce.txt") == "nonce";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            nonceReadable = false;
        }
        Console.Write(JsonSerializer.Serialize(new
        {
            argv = rest,
            ghToken = Environment.GetEnvironmentVariable("GH_TOKEN") is not null,
            stdinLength,
            nonceReadable,
            workingDirectory = Environment.CurrentDirectory,
        }));
        Console.Out.Flush();
        Environment.Exit(0);
    }
}
