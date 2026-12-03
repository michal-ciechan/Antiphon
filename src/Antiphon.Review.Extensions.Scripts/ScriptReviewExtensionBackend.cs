using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.Options;

namespace Antiphon.Review.Extensions.Scripts;

public sealed class ScriptReviewExtensionBackend(IOptionsMonitor<ScriptReviewExtensionSettings> options) : IReviewExtensionBackend
{
    private const int MaxBytes = 16 * 1024;

    public string Kind => "script";

    public async Task<ReviewExtensionResult> InvokeAsync(string name, ReviewExtensionRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var settings = options.CurrentValue;
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        if (!settings.Extensions.TryGetValue(name, out var script)
            || string.IsNullOrWhiteSpace(script.Executable) || !Path.IsPathFullyQualified(script.Executable)
            || !settings.ScriptAllowedExecutables.Contains(script.Executable, pathComparer)
            || !int.TryParse(script.TimeoutSeconds ?? "10", out var seconds) || seconds is < 1 or > 30)
            return new("invalid-configuration");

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

            return await RunAsync(start, input, seconds, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException)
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

    private static async Task<ReviewExtensionResult> RunAsync(ProcessStartInfo start, byte[] input, int seconds, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(seconds));
        using var process = Process.Start(start);
        if (process is null)
            return new("process-error");
        using var stop = budget.Token.Register(() => Stop(process));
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
            var stdout = ReadAsync(process.StandardOutput.BaseStream);
            var stderr = ReadAsync(process.StandardError.BaseStream);
            await Task.WhenAll(stdout, stderr, WriteInputAsync(process, input, budget.Token),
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
            Stop(process);
        }
    }

    private static async Task WriteInputAsync(Process process, byte[] input, CancellationToken ct)
    {
        try
        {
            await process.StandardInput.BaseStream.WriteAsync(input, ct);
        }
        finally
        {
            process.StandardInput.Close();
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
