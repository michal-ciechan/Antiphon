using System.Diagnostics;
using System.Text;
using Antiphon.Server.Application.Screens;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.AfterMerge;

/// <summary>GitHub #239: one deploy (or rollback) an Antiphon deployer runs: the command, where, and what it deploys.</summary>
public sealed record DeployJob(Guid DeploymentId, string Repo, string Environment, string Command, string WorkingDirectory, string Sha, string? Release,
    bool Rollback, TimeSpan Timeout);

/// <summary>GitHub #239: how a deploy command ended: <see cref="Error"/> null when it exited 0.</summary>
public sealed record DeployRunResult(string? Error, string? LogTail)
{
    public bool Ok => Error is null;
}

/// <summary>GitHub #239 (D9): runs an Antiphon deployer's command. Tests use a fake: nothing real is ever deployed by a test.</summary>
public interface IDeployRunner
{
    Task<DeployRunResult> RunAsync(DeployJob job, CancellationToken ct);
}

/// <summary>
/// GitHub #239: runs the command as a process (no shell) in the project's checkout, with <c>ANTIPHON_DEPLOY_SHA</c>,
/// <c>ANTIPHON_DEPLOY_RELEASE</c>, <c>ANTIPHON_DEPLOY_ENVIRONMENT</c>, <c>ANTIPHON_DEPLOY_REPO</c>, <c>ANTIPHON_DEPLOY_ID</c> and
/// <c>ANTIPHON_DEPLOY_ROLLBACK</c> (<c>1</c> for a rollback) in its environment. The timeout kills the process tree.
/// </summary>
public sealed class ProcessDeployRunner(ILogger<ProcessDeployRunner> logger) : IDeployRunner
{
    public const int TailLines = 60;

    public async Task<DeployRunResult> RunAsync(DeployJob job, CancellationToken ct)
    {
        if (!Directory.Exists(job.WorkingDirectory))
            return new DeployRunResult($"The checkout {job.WorkingDirectory} does not exist.", null);
        var parts = ProcessScreensRunner.SplitCommand(job.Command);
        if (parts.Count == 0)
            return new DeployRunResult("The environment's command is empty.", null);
        var start = new ProcessStartInfo(parts[0])
        {
            WorkingDirectory = job.WorkingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in parts.Skip(1))
            start.ArgumentList.Add(arg);
        start.Environment["ANTIPHON_DEPLOY_SHA"] = job.Sha;
        start.Environment["ANTIPHON_DEPLOY_RELEASE"] = job.Release ?? job.Sha;
        start.Environment["ANTIPHON_DEPLOY_ENVIRONMENT"] = job.Environment;
        start.Environment["ANTIPHON_DEPLOY_REPO"] = job.Repo;
        start.Environment["ANTIPHON_DEPLOY_ID"] = job.DeploymentId.ToString("D");
        start.Environment["ANTIPHON_DEPLOY_ROLLBACK"] = job.Rollback ? "1" : "0";

        var tail = new Queue<string>();
        var gate = new object();
        void Line(string? line)
        {
            if (line is null)
                return;
            lock (gate)
            {
                tail.Enqueue(line);
                while (tail.Count > TailLines)
                    tail.Dequeue();
            }
        }

        string Tail()
        {
            lock (gate)
                return string.Join('\n', tail);
        }

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("the process did not start");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new DeployRunResult($"Could not start '{parts[0]}' in {job.WorkingDirectory}: {ex.Message}", null);
        }

        using (process)
        {
            process.StandardInput.Close();
            process.OutputDataReceived += (_, e) => Line(e.Data);
            process.ErrorDataReceived += (_, e) => Line(e.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(job.Timeout);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // Already gone.
                }

                if (ct.IsCancellationRequested)
                    throw;
                return new DeployRunResult($"The command did not finish within {job.Timeout.TotalMinutes:0} minutes and was stopped.", Tail());
            }

            process.WaitForExit();
            logger.LogInformation("Deploy command for {Repo} {Environment} at {Sha} exited {Code}", job.Repo, job.Environment, job.Sha, process.ExitCode);
            return process.ExitCode == 0 ? new DeployRunResult(null, Tail()) : new DeployRunResult($"The command exited with code {process.ExitCode}.", Tail());
        }
    }
}

/// <summary>GitHub #239: one health probe: the status (null when no answer) and why it failed (null when healthy).</summary>
public sealed record HealthProbeResult(int? Status, string? Error)
{
    public bool Healthy => Error is null;
}

/// <summary>GitHub #239 (D10): probes a watched deployment's health URL. Tests use a fake.</summary>
public interface IHealthProbe
{
    Task<HealthProbeResult> ProbeAsync(string url, int expectStatus, string? expectText, CancellationToken ct);
}

/// <summary>GitHub #239: a GET with a 10 s timeout; healthy when the status matches and the body contains the expected text.</summary>
public sealed class HttpHealthProbe(IHttpClientFactory clients) : IHealthProbe
{
    public const string ClientName = "after-merge-health";

    public async Task<HealthProbeResult> ProbeAsync(string url, int expectStatus, string? expectText, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var response = await clients.CreateClient(ClientName).GetAsync(url, timeout.Token);
            var status = (int)response.StatusCode;
            if (status != expectStatus)
                return new HealthProbeResult(status, $"answered {status}, expected {expectStatus}");
            if (expectText is { Length: > 0 })
            {
                var body = await response.Content.ReadAsStringAsync(timeout.Token);
                if (!body.Contains(expectText, StringComparison.Ordinal))
                    return new HealthProbeResult(status, $"the answer did not contain \"{expectText}\"");
            }

            return new HealthProbeResult(status, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new HealthProbeResult(null, "no answer within 10 s");
        }
        catch (HttpRequestException ex)
        {
            return new HealthProbeResult(null, ex.Message.Length > 300 ? ex.Message[..300] : ex.Message);
        }
    }
}

/// <summary>GitHub #239: the HMAC check for GitHub's <c>X-Hub-Signature-256</c> header.</summary>
public static class GitHubSignature
{
    public static bool Valid(string? secret, string? header, byte[] body)
    {
        if (string.IsNullOrEmpty(secret) || header is null || !header.StartsWith("sha256=", StringComparison.Ordinal))
            return false;
        using var hmac = new System.Security.Cryptography.HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var expected = "sha256=" + Convert.ToHexString(hmac.ComputeHash(body)).ToLowerInvariant();
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(header.Trim()));
    }
}
