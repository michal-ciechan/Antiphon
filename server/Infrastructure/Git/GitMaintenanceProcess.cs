using System.Diagnostics;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Infrastructure.Git;

/// <summary>
/// CARD-2711. One git child for the nightly maintenance. It is set to below-normal priority right after
/// it starts; the children it spawns afterwards (pack-objects, multi-pack-index) inherit that on Windows
/// and Linux. The environment turns automatic gc and maintenance off for the whole tree. At the limit
/// the tree is killed. Output is drained and never logged.
/// </summary>
public sealed class GitMaintenanceProcess(ILogger<GitMaintenanceProcess> logger) : IGitMaintenanceProcess
{
    public async Task<GitMaintenanceProcessResult> RunAsync(string repository, IReadOnlyList<string> arguments,
        TimeSpan limit, CancellationToken ct)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = repository, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        ServerGitProcess.DisableAutoMaintenance(start);

        using var process = Process.Start(start) ?? throw new IOException("git_start_failed");
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
        {
            logger.LogWarning("Repository git maintenance could not lower priority repo={Repository} reason={Reason}",
                repository, ex.GetType().Name);
        }

        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(limit);
        try
        {
            await process.WaitForExitAsync(budget.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* already exited */ }
            await process.WaitForExitAsync(CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            return new GitMaintenanceProcessResult(-1, TimedOut: true);
        }
        await Task.WhenAll(output, error);
        return new GitMaintenanceProcessResult(process.ExitCode, TimedOut: false);
    }
}
