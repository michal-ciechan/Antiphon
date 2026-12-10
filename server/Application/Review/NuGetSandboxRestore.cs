using System.Diagnostics;
using System.Text;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #222: <c>dotnet restore</c> of one project in a private directory, with a timeout, a cleared package source list and
/// its own package cache. Remote feeds are added only when <see cref="DependencyRestoreRequest.AllowRemoteFeeds"/> is set, and
/// then only the sources the repository's nuget.config names (or nuget.org when it names none). Tests pass a local folder and
/// leave remote feeds off, so a test never contacts a real feed.
/// </summary>
public sealed class NuGetSandboxRestore : IDependencyGraphRestore
{
    /// <summary>The restore production reviews use when nothing else is registered.</summary>
    public static NuGetSandboxRestore Shared { get; } = new();

    /// <summary>Wall clock for one restore. The process tree is killed when it elapses.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(45);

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

            var start = new ProcessStartInfo("dotnet")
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
