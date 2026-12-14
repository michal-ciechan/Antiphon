using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.Options;

namespace Antiphon.Review.Extensions.Scripts;

public sealed class ScriptReviewExtensionBackend(IOptionsMonitor<ScriptReviewExtensionSettings> options)
    : IReviewExtensionBackend, IReviewCommandProcess
{
    private const int MaxBytes = 16 * 1024;

    /// <summary>Where the read-only checkout is bound, and the working directory, under Linux bubblewrap.</summary>
    internal const string SandboxCheckout = "/work/checkout";

    /// <summary>The private /tmp under Linux bubblewrap, which <c>{scratch}</c> names there.</summary>
    internal const string SandboxScratch = "/tmp";

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

    /// <summary>
    /// D-9: credential-shaped names a command node's environment allowlist may not carry. Exact names, then prefixes, then
    /// substrings, all ignoring case. Extension calls do not apply this list.
    /// </summary>
    private static readonly string[] DeniedNames = ["GH_TOKEN", "GITHUB_TOKEN", "GITHUB_PAT", "GIT_ASKPASS", "GIT_CONFIG_COUNT", "GIT_CONFIG_PARAMETERS"];
    private static readonly string[] DeniedPrefixes = ["GIT_CONFIG_KEY_", "GIT_CONFIG_VALUE_"];
    private static readonly string[] DeniedParts = ["TOKEN", "SECRET", "PASSWORD", "CREDENTIAL", "AUTHORIZATION"];

    internal static bool IsDeniedCommandVariable(string name) =>
        DeniedNames.Contains(name, StringComparer.OrdinalIgnoreCase)
        || DeniedPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        || DeniedParts.Any(part => name.Contains(part, StringComparison.OrdinalIgnoreCase));

    public string Kind => "script";

    /// <summary>
    /// CARD-2424 (D-4 to D-10): a workflow command node's child. The executable must be absolute and allowlisted; the environment
    /// is cleared and filled from the allowlist, which may not name a credential-shaped variable; isolation <c>none</c> is refused
    /// and a mode that cannot start never falls back; stdin is empty; the arguments are a list (no shell), with <c>{checkout}</c>
    /// and <c>{scratch}</c> expanded to the paths the child sees. Under Linux bubblewrap the checkout is bound read-only at
    /// <c>/work/checkout</c> and is the working directory, the network is unshared, and nothing above the checkout is bound. Stdout
    /// and stderr are capped at 16 KiB (stderr discarded), the deadline kills the tree, and an exit outside
    /// <see cref="ReviewCommandProcessRequest.AcceptExit"/> discards stdout. <see cref="InvokeAsync"/> is unchanged.
    /// </summary>
    public async Task<ReviewCommandResult> RunCommandAsync(ReviewCommandProcessRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        var settings = options.CurrentValue;
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        if (string.IsNullOrWhiteSpace(request.Executable) || !Path.IsPathFullyQualified(request.Executable)
            || !settings.ScriptAllowedExecutables.Contains(request.Executable, pathComparer)
            || request.TimeoutSeconds is < 1 or > 30
            || request.AcceptExit is not { Count: >= 1 and <= 4 } || request.AcceptExit.Any(code => code is < 0 or > 255)
            || settings.ScriptEnvironmentAllowlist.Any(IsDeniedCommandVariable)
            || string.IsNullOrWhiteSpace(request.Checkout) || !Path.IsPathFullyQualified(request.Checkout)
            || !Directory.Exists(request.Checkout))
            return new("invalid-configuration");

        var checkout = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.Checkout));
        var isolation = request.Isolation switch
        {
            "job-limits" when OperatingSystem.IsWindows() => "windows-job",
            "sandbox" when OperatingSystem.IsWindows() => "windows-job-low-integrity",
            "sandbox" when OperatingSystem.IsLinux() && settings.ScriptBubblewrapExecutable is { } wrapper
                && Path.IsPathFullyQualified(wrapper) && File.Exists(wrapper) && Path.GetPathRoot(checkout) != checkout
                => "linux-bubblewrap",
            // none with a checkout, job-limits off Windows, sandbox without bubblewrap: no fallback.
            _ => null,
        };
        if (isolation is null)
            return new("isolation-unavailable");

        DirectoryInfo? scratch = null;
        try
        {
            scratch = Directory.CreateTempSubdirectory("antiphon-command-");
            var sandboxed = isolation == "linux-bubblewrap";
            var arguments = request.Arguments.Select(argument => argument
                .Replace("{checkout}", sandboxed ? SandboxCheckout : checkout, StringComparison.Ordinal)
                .Replace("{scratch}", sandboxed ? SandboxScratch : scratch.FullName, StringComparison.Ordinal)).ToList();
            var start = new ProcessStartInfo(request.Executable)
            {
                WorkingDirectory = checkout,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);
            start.Environment.Clear();
            foreach (var key in settings.ScriptEnvironmentAllowlist)
            {
                if (Environment.GetEnvironmentVariable(key) is { } value)
                    start.Environment[key] = value;
            }

            Run run;
            if (OperatingSystem.IsWindows())
            {
                using var child = WindowsScriptProcess.Start(start, request.TimeoutSeconds, request.Isolation == "sandbox");
                run = await RunProcessAsync(child.Process, child.Input, child.Output, child.Error, child.Stop, [], request.TimeoutSeconds, ct);
            }
            else
            {
                start.FileName = settings.ScriptBubblewrapExecutable!;
                start.ArgumentList.Clear();
                foreach (var argument in new[] { "--unshare-all", "--disable-userns", "--die-with-parent",
                    "--new-session", "--proc", "/proc", "--dev", "/dev", "--tmpfs", SandboxScratch,
                    "--ro-bind", request.Executable, request.Executable,
                    "--ro-bind", checkout, SandboxCheckout, "--chdir", SandboxCheckout, "--", request.Executable })
                    start.ArgumentList.Add(argument);
                foreach (var argument in arguments)
                    start.ArgumentList.Add(argument);
                using var process = Process.Start(start);
                if (process is null)
                    return new("process-error", Isolation: isolation);
                run = await RunProcessAsync(process, process.StandardInput.BaseStream, process.StandardOutput.BaseStream,
                    process.StandardError.BaseStream, () => Stop(process), [], request.TimeoutSeconds, ct);
            }

            if (run.Status != "ok")
                return new(run.Status, ExitCode: run.ExitCode, Isolation: isolation);
            if (!request.AcceptExit.Contains(run.ExitCode!.Value))
                return new("process-error", ExitCode: run.ExitCode, Isolation: isolation);
            return new("ok", StrictUtf8.GetString(run.Stdout), run.ExitCode, isolation);
        }
        catch (DecoderFallbackException)
        {
            return new("invalid-output", Isolation: isolation);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException or InvalidOperationException)
        {
            ct.ThrowIfCancellationRequested();
            return new("process-error", Isolation: isolation);
        }
        finally
        {
            try
            {
                // Only the scratch directory we created; a child may have written files into it.
                scratch?.Delete(recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    public async Task<ReviewExtensionResult> InvokeAsync(string name, ReviewExtensionRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var settings = options.CurrentValue;
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        if (!settings.Extensions.TryGetValue(name, out var script)
            || string.IsNullOrWhiteSpace(script.Executable) || !Path.IsPathFullyQualified(script.Executable)
            || !settings.ScriptAllowedExecutables.Contains(script.Executable, pathComparer)
            || script.Isolation is not ("none" or "job-limits" or "sandbox")
            || !int.TryParse(script.TimeoutSeconds ?? "10", out var seconds) || seconds is < 1 or > 30)
            return new("invalid-configuration");

        var isolation = script.Isolation switch
        {
            "none" => "none",
            "job-limits" when OperatingSystem.IsWindows() => "windows-job",
            "sandbox" when OperatingSystem.IsWindows() => "windows-job-low-integrity",
            "sandbox" when OperatingSystem.IsLinux() && settings.ScriptBubblewrapExecutable is { } wrapper
                && Path.IsPathFullyQualified(wrapper) && File.Exists(wrapper)
                && script.SandboxReadOnlyPaths.All(path => Path.IsPathFullyQualified(path) && Path.GetPathRoot(path) != path)
                => "linux-bubblewrap",
            _ => null,
        };
        if (isolation is null)
            return new("isolation-unavailable");

        var input = JsonSerializer.SerializeToUtf8Bytes(request, JsonSerializerOptions.Web);
        if (input.Length > MaxBytes)
            return new("request-too-large");

        DirectoryInfo? directory = null;
        try
        {
            directory = Directory.CreateTempSubdirectory("antiphon-review-");
            var start = new ProcessStartInfo(script.Executable)
            {
                WorkingDirectory = directory.FullName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var argument in script.Arguments)
                start.ArgumentList.Add(argument);
            start.Environment.Clear();
            foreach (var key in settings.ScriptEnvironmentAllowlist)
            {
                if (Environment.GetEnvironmentVariable(key) is { } value)
                    start.Environment[key] = value;
            }

            if (OperatingSystem.IsWindows() && isolation != "none")
            {
                using var child = WindowsScriptProcess.Start(start, seconds, script.Isolation == "sandbox");
                return ToExtensionResult(await RunProcessAsync(child.Process, child.Input, child.Output, child.Error, child.Stop, input,
                    seconds, ct)) with { Isolation = isolation };
            }

            if (isolation == "linux-bubblewrap")
            {
                start.FileName = settings.ScriptBubblewrapExecutable!;
                start.ArgumentList.Clear();
                foreach (var argument in new[] { "--unshare-all", "--disable-userns", "--die-with-parent",
                    "--new-session", "--proc", "/proc", "--dev", "/dev", "--tmpfs", "/tmp",
                    "--dir", "/work", "--chdir", "/work" })
                    start.ArgumentList.Add(argument);
                foreach (var path in script.SandboxReadOnlyPaths.Append(script.Executable).Distinct(StringComparer.Ordinal))
                {
                    start.ArgumentList.Add("--ro-bind");
                    start.ArgumentList.Add(path);
                    start.ArgumentList.Add(path);
                }
                start.ArgumentList.Add("--");
                start.ArgumentList.Add(script.Executable);
                foreach (var argument in script.Arguments)
                    start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start);
            if (process is null)
                return new("process-error");
            return ToExtensionResult(await RunProcessAsync(process, process.StandardInput.BaseStream, process.StandardOutput.BaseStream,
                process.StandardError.BaseStream, () => Stop(process), input, seconds, ct)) with { Isolation = isolation };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException or InvalidOperationException)
        {
            ct.ThrowIfCancellationRequested();
            return new("process-error");
        }
        finally
        {
            try
            {
                // A script may write its own files. Only remove the empty directory we created.
                directory?.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>A finished child: <c>ok</c> with its exit code and stdout, or <c>response-too-large</c>, <c>timeout</c> or <c>process-error</c>.</summary>
    private sealed record Run(string Status, int? ExitCode = null, byte[]? StdoutBytes = null)
    {
        public byte[] Stdout => StdoutBytes ?? [];
    }

    /// <summary>The extension contract on top of the shared run: exit 0 only, stdout is one JSON value.</summary>
    private static ReviewExtensionResult ToExtensionResult(Run run)
    {
        if (run.Status != "ok")
            return new(run.Status);
        if (run.ExitCode != 0)
            return new("process-error");
        try
        {
            return new("ok", JsonSerializer.Deserialize<JsonElement>(run.Stdout, new JsonSerializerOptions { MaxDepth = 32 }));
        }
        catch (JsonException)
        {
            return new("invalid-output");
        }
    }

    /// <summary>
    /// The start, cap and kill path both calls share: stdin written then closed, stdout and stderr each read to at most 16 KiB
    /// (one byte more is <c>response-too-large</c>), the deadline and the cap kill the process tree, and stdout is kept only for a
    /// process that exited on its own.
    /// </summary>
    private static async Task<Run> RunProcessAsync(Process process, Stream stdin, Stream stdoutStream,
        Stream stderrStream, Action terminate, byte[] input, int seconds, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(seconds));
        using var stop = budget.Token.Register(terminate);
        var oversized = 0;

        async Task<ArraySegment<byte>> ReadAsync(Stream stream)
        {
            var buffer = new byte[MaxBytes + 1];
            var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, budget.Token);
            if (length > MaxBytes)
            {
                Interlocked.Exchange(ref oversized, 1);
                budget.Cancel();
            }
            return new(buffer, 0, length);
        }

        try
        {
            var stdout = ReadAsync(stdoutStream);
            var stderr = ReadAsync(stderrStream);
            await Task.WhenAll(stdout, stderr, WriteInputAsync(stdin, input, budget.Token),
                process.WaitForExitAsync(budget.Token));
            ct.ThrowIfCancellationRequested();
            if (oversized != 0)
                return new("response-too-large");
            if (budget.IsCancellationRequested)
                return new("timeout");
            return new("ok", process.ExitCode, (await stdout).ToArray());
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            if (oversized != 0)
                return new("response-too-large");
            if (budget.IsCancellationRequested)
                return new("timeout");
            return new("process-error");
        }
        finally
        {
            terminate();
        }
    }

    private static async Task WriteInputAsync(Stream stdin, byte[] input, CancellationToken ct)
    {
        try
        {
            await stdin.WriteAsync(input, ct);
        }
        finally
        {
            stdin.Close();
        }
    }

    private static void Stop(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
        }
    }
}
