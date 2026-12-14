using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #222: <c>dotnet restore</c> of one project in a private directory, with a timeout, a cleared package source list and
/// its own package cache. Remote feeds are added only when <see cref="DependencyRestoreRequest.AllowRemoteFeeds"/> is set, and
/// then only the sources the repository's nuget.config names (or nuget.org when it names none). Tests pass a local folder and
/// leave remote feeds off, so a test never contacts a real feed.
/// GitHub #246: the restore needs a .NET SDK, and the server image ships only the runtime. The host is probed once
/// (<c>dotnet --list-sdks</c>); with no SDK every restore answers <see cref="DependencyRestoreResult.Unavailable"/> at once, so the
/// graph says so once and spends no restore on it.
/// </summary>
public sealed class NuGetSandboxRestore : IDependencyGraphRestore
{
    private static readonly ConcurrentDictionary<string, NuGetSandboxRestore> ByHost = new(StringComparer.Ordinal);

    private readonly object _probeGate = new();
    private Task<string?>? _probe;
    private long _probedAt;

    /// <summary>The restore production reviews use when nothing else is registered.</summary>
    public static NuGetSandboxRestore Shared { get; } = new();

    /// <summary>
    /// The shared restore for <paramref name="dotnetPath"/> (<c>Review:DependencyGraph:DotnetPath</c>), or <see cref="Shared"/> when it
    /// is empty, so each host's SDK probe runs once per server.
    /// </summary>
    public static NuGetSandboxRestore For(string? dotnetPath) =>
        string.IsNullOrWhiteSpace(dotnetPath) ? Shared : ByHost.GetOrAdd(dotnetPath.Trim(), path => new NuGetSandboxRestore { DotnetPath = path });

    /// <summary>Wall clock for one restore. The process tree is killed when it elapses.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>GitHub #246: the dotnet host the restore runs, an SDK's <c>dotnet</c>. Empty runs <c>dotnet</c> from PATH.</summary>
    public string? DotnetPath { get; init; }

    /// <summary>How long a host found to have no SDK is believed before it is probed again: an SDK can be mounted while the server runs.</summary>
    public TimeSpan NoSdkRecheck { get; init; } = TimeSpan.FromMinutes(10);

    private string Host => string.IsNullOrWhiteSpace(DotnetPath) ? "dotnet" : DotnetPath.Trim();

    public const string DefaultFeed = "https://api.nuget.org/v3/index.json";

    public async Task<DependencyRestoreResult> RestoreAsync(DependencyRestoreRequest request, CancellationToken ct)
    {
        var sources = new List<string>();
        if (!string.IsNullOrWhiteSpace(request.PackageSource))
            sources.Add(request.PackageSource);
        else
            sources.AddRange(ReviewDependencyGraph.NuGetSources(request.NuGetConfigText));
        if (!request.AllowRemoteFeeds)
            sources.RemoveAll(IsRemote);
        if (sources.Count == 0)
        {
            if (!request.AllowRemoteFeeds)
                return new(null, "no local package source (remote feeds are off)");
            sources.Add(DefaultFeed);
        }

        var relativeProject = request.ProjectPath.Replace('\\', '/').TrimStart('/');
        if (relativeProject.Length == 0 || relativeProject.Split('/').Contains(".."))
            return new(null, "project path escapes the sandbox");

        if (await SdkProblemAsync(ct) is { } noSdk)
            return new(null, noSdk) { Unavailable = true };

        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "antiphon-depgraph-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var projectPath = Path.Combine(root, request.ProjectPath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(projectPath)!);
            await File.WriteAllTextAsync(projectPath, request.ProjectText, ct);
            foreach (var (name, text) in request.CompanionFiles)
            {
                var relative = name.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
                var destination = Path.IsPathRooted(relative) ? null : Path.Combine(root, relative);
                if (destination is null || !destination.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    continue;
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                await File.WriteAllTextAsync(destination, text, ct);
            }

            var packages = Path.Combine(root, "packages");
            var configPath = Path.Combine(root, "nuget.sandbox.config");
            await File.WriteAllTextAsync(configPath, Config(sources, packages), ct);
            Directory.CreateDirectory(packages);

            var start = new ProcessStartInfo(Host)
            {
                WorkingDirectory = root,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("restore");
            start.ArgumentList.Add(projectPath);
            start.ArgumentList.Add("--configfile");
            start.ArgumentList.Add(configPath);
            start.ArgumentList.Add("--ignore-failed-sources");
            start.ArgumentList.Add("--force");
            start.ArgumentList.Add("--disable-parallel");
            start.ArgumentList.Add("--verbosity");
            start.ArgumentList.Add("minimal");
            start.ArgumentList.Add("-nodeReuse:false");
            start.ArgumentList.Add("-p:NuGetAudit=false");
            start.ArgumentList.Add("-p:RestoreIgnoreFailedSources=true");
            // The sandbox config clears inherited feeds, so the SDK cannot download the bundled targeting pack
            // (the installed pack is often a newer patch). Package graphs do not need that implicit reference.
            start.ArgumentList.Add("-p:DisableImplicitFrameworkReferences=true");
            start.Environment["NUGET_PACKAGES"] = packages;
            start.Environment["NUGET_HTTP_CACHE_PATH"] = Path.Combine(root, "http-cache");
            start.Environment["NUGET_CERT_REVOCATION_MODE"] = "offline";
            start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            start.Environment["DOTNET_NOLOGO"] = "1";
            start.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
            start.Environment["MSBUILDDISABLENODEREUSE"] = "1";

            using var process = Process.Start(start);
            if (process is null)
                return new(null, "dotnet restore did not start");
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Timeout);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Kill(process);
                return new(null, $"dotnet restore timed out after {Timeout.TotalSeconds:0}s");
            }
            catch (OperationCanceledException)
            {
                Kill(process);
                throw;
            }

            var error = (await stderr).Trim();
            var output = (await stdout).Trim();
            if (process.ExitCode != 0)
            {
                if (Unrunnable(error + "\n" + output, Host) is { } unrunnable)
                {
                    if (unrunnable.HostWide)
                        RememberNoSdk(unrunnable.Reason);
                    return new(null, unrunnable.Reason) { Unavailable = true };
                }

                var detail = error.Length == 0 ? output : error;
                if (detail.Length > 800)
                    detail = detail[^800..];
                return new(null, "dotnet restore exited " + process.ExitCode + (detail.Length == 0 ? "" : ": " + detail));
            }

            var assets = Path.Combine(Path.GetDirectoryName(projectPath)!, "obj", "project.assets.json");
            if (!File.Exists(assets))
                return new(null, "dotnet restore exited 0 but wrote no project.assets.json");
            return new(await File.ReadAllTextAsync(assets, ct), null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return new(null, "dotnet restore failed: " + ex.Message);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // The review keeps the failure text; a leftover sandbox directory is disposable.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// GitHub #246: why a failed restore's output means no restore can work for this change, or null for an ordinary failure.
    /// <c>HostWide</c> is true when the host has no SDK at all (remembered for every change); a <c>global.json</c> that asks for an
    /// SDK the host lacks holds for this repository only.
    /// </summary>
    internal static (string Reason, bool HostWide)? Unrunnable(string output, string host)
    {
        if (output.Contains("No .NET SDKs were found", StringComparison.Ordinal))
            return (NoSdk(host), true);
        if (!output.Contains("A compatible .NET SDK was not found", StringComparison.Ordinal))
            return null;
        var requested = Regex.Match(output, @"Requested SDK version:\s*(\S+)");
        return ("no .NET SDK on this host matches the repository's global.json"
            + (requested.Success ? $" (it asks for {requested.Groups[1].Value})" : ""), false);
    }

    /// <summary>The one line the dependency graph shows when the host has no SDK.</summary>
    internal static string NoSdk(string host) =>
        (host == "dotnet" ? "no .NET SDK on this host" : $"no .NET SDK under {host}")
        + " (set Review:DependencyGraph:DotnetPath to an SDK's dotnet, or build the image with RUNTIME_BASE=mcr.microsoft.com/dotnet/sdk:9.0)";

    /// <summary>Why no restore can run on this host, or null when it has an SDK. Probed once, a missing SDK re-probed after <see cref="NoSdkRecheck"/>.</summary>
    internal Task<string?> SdkProblemAsync(CancellationToken ct)
    {
        lock (_probeGate)
        {
            var expired = _probe is { IsCompletedSuccessfully: true, Result: not null }
                && Environment.TickCount64 - _probedAt > NoSdkRecheck.TotalMilliseconds;
            if (_probe is null || expired || _probe.IsFaulted || _probe.IsCanceled)
            {
                _probedAt = Environment.TickCount64;
                _probe = ProbeAsync();
            }

            return _probe.WaitAsync(ct);
        }
    }

    private void RememberNoSdk(string reason)
    {
        lock (_probeGate)
        {
            _probedAt = Environment.TickCount64;
            _probe = Task.FromResult<string?>(reason);
        }
    }

    private async Task<string?> ProbeAsync()
    {
        var start = new ProcessStartInfo(Host)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("--list-sdks");
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_NOLOGO"] = "1";
        try
        {
            using var process = Process.Start(start);
            if (process is null)
                return NoSdk(Host);
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                // A slow host is not a missing SDK: let the restore run, and read its own output.
                Kill(process);
                return null;
            }

            await stderr;
            return process.ExitCode == 0 && (await stdout).Trim().Length > 0 ? null : NoSdk(Host);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return NoSdk(Host);
        }
    }

    /// <summary>A nuget.config that clears every inherited source and adds only <paramref name="sources"/>.</summary>
    internal static string Config(IReadOnlyList<string> sources, string packagesFolder)
    {
        var text = new StringBuilder();
        text.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        text.AppendLine("<configuration>");
        text.AppendLine("  <packageSources>");
        text.AppendLine("    <clear />");
        for (var i = 0; i < sources.Count; i++)
            text.Append("    <add key=\"source-").Append(i).Append("\" value=\"").Append(SecurityElement(sources[i])).AppendLine("\" />");
        text.AppendLine("  </packageSources>");
        text.AppendLine("  <config>");
        text.Append("    <add key=\"globalPackagesFolder\" value=\"").Append(SecurityElement(packagesFolder)).AppendLine("\" />");
        text.AppendLine("  </config>");
        text.AppendLine("</configuration>");
        return text.ToString();
    }

    private static bool IsRemote(string source) =>
        source.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || source.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static string SecurityElement(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal);

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }
}
