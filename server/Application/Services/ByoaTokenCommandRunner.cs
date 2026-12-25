using System.Diagnostics;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// GitHub #208: runs <c>Byoa:Gateway:TokenCommand</c> with <c>/bin/sh -c</c> (<c>cmd.exe /c</c> on Windows). The token on
/// standard input and the token on standard output stay in memory; standard error is drained and dropped so a noisy
/// command cannot leak a token into a log.
/// </summary>
public sealed class ByoaTokenCommandRunner : IByoaTokenCommandRunner
{
    public async Task<ByoaTokenCommandResult> RunAsync(
        string command,
        IReadOnlyDictionary<string, string> environment,
        string? standardInput,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var info = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe") { ArgumentList = { "/d", "/s", "/c", command } }
            : new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", command } };
        info.RedirectStandardInput = true;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        foreach (var (name, value) in environment)
            info.Environment[name] = value;

        using var process = new Process { StartInfo = info };
        process.Start();
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(timeout);
        try
        {
            if (standardInput is not null)
                await process.StandardInput.WriteAsync(standardInput.AsMemory(), timer.Token);
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(timer.Token);
            var error = process.StandardError.ReadToEndAsync(timer.Token);
            await process.WaitForExitAsync(timer.Token);
            await error;
            return new ByoaTokenCommandResult(process.ExitCode, await output);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // It exited on its own in the meantime.
            }

            return new ByoaTokenCommandResult(-1, string.Empty, TimedOut: true);
        }
    }
}
