using Antiphon.Server.Application.Interfaces;
using System.Diagnostics;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// I/O adapter for <see cref="OrchestratorWorkspaceLayout"/>. Gathers the small fact
/// record Classify consumes; never shells out to Claude/Codex/Grok.
/// </summary>
public sealed class OrchestratorWorkspaceFactGatherer(TimeProvider? timeProvider = null) : IOrchestratorWorkspaceProbe
{
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(10);
    private readonly GitRepositoryProbeCache _repositoryProbes = new(timeProvider ?? TimeProvider.System);

    public async Task<OrchestratorWorkspaceState> ClassifyFromDiskAsync(
        string directory, OrchestratorWorkspaceCli cli, CancellationToken ct = default)
    {
        var facts = await GatherAsync(directory, cli, ct);
        var home = ReadHomeFromProfile(directory);
        return OrchestratorWorkspaceLayout.Classify(facts, cli, home);
    }

    public async Task<OrchestratorWorkspaceDirectoryFacts> GatherAsync(
        string directory, OrchestratorWorkspaceCli cli, CancellationToken cancellationToken = default)
    {
        var full = Path.GetFullPath(directory);
        OrchestratorWorkspaceMarker? marker = null;
        var markerPath = Path.Combine(full, OrchestratorWorkspaceLayout.MarkerFileName);
        if (File.Exists(markerPath)
            && OrchestratorWorkspaceLayout.TryParseMarker(File.ReadAllText(markerPath), out var parsed))
            marker = parsed;

        string? resolvedCheckout = null;
        var checkoutExists = false;
        if (marker is not null)
        {
            resolvedCheckout = OrchestratorWorkspaceMarkerPaths.ResolveCheckout(full, marker.Checkout);
            checkoutExists = resolvedCheckout is not null && Directory.Exists(resolvedCheckout);
        }

        var directoryToplevel = await GetGitToplevelAsync(full, cancellationToken);
        var checkoutToplevel = checkoutExists
            ? await GetGitToplevelAsync(resolvedCheckout!, cancellationToken)
            : null;

        var contextName = OrchestratorWorkspaceLayout.ContextFileName(cli);
        var contextPath = Path.Combine(full, contextName);
        var contextExists = File.Exists(contextPath);
        var namesCheckout = false;
        if (contextExists && checkoutExists)
        {
            namesCheckout = OrchestratorWorkspaceLayout.ContextFileNamesCheckoutAgents(
                cli, File.ReadAllText(contextPath), full, resolvedCheckout!);
        }

        var artifactRoot = directoryToplevel ?? full;
        var artifacts = OrchestratorWorkspaceLayout.HasInstructionArtifacts(artifactRoot);

        return new OrchestratorWorkspaceDirectoryFacts(
            full,
            marker,
            resolvedCheckout,
            checkoutExists,
            directoryToplevel,
            checkoutToplevel,
            contextExists,
            namesCheckout,
            artifacts);
    }

    public OrchestratorWorkspaceHomeState ReadHome(
        string directory, string? claudeJson, string? codexToml, string? grokToml) =>
        new(
            OrchestratorWorkspaceLayout.ReadClaudeExternalIncludes(claudeJson, directory),
            OrchestratorWorkspaceLayout.ReadCodexTrusted(codexToml, directory),
            OrchestratorWorkspaceLayout.ReadGrokTrusted(grokToml, directory));

    public OrchestratorWorkspaceHomeState ReadHomeFromProfile(string directory)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return ReadHome(
            directory,
            TryReadFile(Path.Combine(home, ".claude.json")),
            TryReadFile(Path.Combine(home, ".codex", "config.toml")),
            TryReadFile(Path.Combine(home, ".grok", "trusted_folders.toml")));
    }


    private static string? TryReadFile(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task<string?> GetGitToplevelAsync(string directory, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Directory.Exists(directory))
            return null;
        var observed = await _repositoryProbes.ObserveAsync(directory, ct);
        if (_repositoryProbes.IsKnownAbsent(observed))
            return null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = directory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("rev-parse");
            psi.ArgumentList.Add("--show-toplevel");
            ServerGitProcess.DisableAutoMaintenance(psi);
            psi.Environment["LC_ALL"] = "C";
            using var process = Process.Start(psi);
            if (process is null)
                return null;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(GitTimeout);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            var stdout = await process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token);
            var stderr = await stderrTask;
            if (GitRepositoryProbeCache.IsAbsent(process.ExitCode, stderr))
                _repositoryProbes.Record(observed);
            var top = stdout.Trim();
            return process.ExitCode == 0 && top.Length > 0 ? Path.GetFullPath(top) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   || (ex is OperationCanceledException && !ct.IsCancellationRequested)
                                   || ex is AggregateException)
        {
            return null;
        }
    }
}
