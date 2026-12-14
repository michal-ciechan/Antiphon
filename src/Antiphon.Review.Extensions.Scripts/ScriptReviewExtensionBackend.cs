using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.Options;

namespace Antiphon.Review.Extensions.Scripts;

public sealed class ScriptReviewExtensionBackend(IOptionsMonitor<ScriptReviewExtensionSettings> options)
    : IReviewExtensionBackend, IReviewCommandProcess
{
    private const int MaxBytes = 16 * 1024;

    public string Kind => "script";

    /// <summary>
    /// CARD-2424 (D-4 to D-10): a workflow command node's child, against a read-only checkout, with empty stdin and the command
    /// credential denylist. S2 stub: refused as <c>invalid-configuration</c> with no process; <see cref="InvokeAsync"/> is unchanged.
    /// </summary>
    public Task<ReviewCommandResult> RunCommandAsync(ReviewCommandProcessRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(new ReviewCommandResult("invalid-configuration"));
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
                return (await RunAsync(child.Process, child.Input, child.Output, child.Error, child.Stop, input, seconds, ct))
                    with { Isolation = isolation };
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
            return (await RunAsync(process, process.StandardInput.BaseStream, process.StandardOutput.BaseStream,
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

    private static async Task<ReviewExtensionResult> RunAsync(Process process, Stream stdin, Stream stdoutStream,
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
            if (process.ExitCode != 0)
                return new("process-error");
            var output = await stdout;
            return new("ok", JsonSerializer.Deserialize<JsonElement>(output.AsSpan(), new JsonSerializerOptions { MaxDepth = 32 }));
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or JsonException)
        {
            ct.ThrowIfCancellationRequested();
            if (oversized != 0)
                return new("response-too-large");
            if (budget.IsCancellationRequested)
                return new("timeout");
            return new(ex is JsonException ? "invalid-output" : "process-error");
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
