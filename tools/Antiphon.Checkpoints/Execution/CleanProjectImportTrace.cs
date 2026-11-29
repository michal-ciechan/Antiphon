using System.Xml.Linq;

namespace Antiphon.Checkpoints;

internal sealed class CleanProjectImportTrace
{
    private readonly string _root;
    private readonly CleanProjectPath _paths;
    private readonly BuildConfinement.OutputLayout _layout;
    private readonly IReadOnlyList<string> _properties;
    private readonly string _dotnet;
    private readonly CleanProjectPath[] _toolchainPaths;

    public CleanProjectImportTrace(string root, CleanProjectPath paths, BuildConfinement.OutputLayout layout,
        IReadOnlyList<string> properties)
    {
        _root = root;
        _paths = paths;
        _layout = layout;
        _properties = properties;
        _dotnet = FindDotnet(root);
        var installation = Path.GetDirectoryName(_dotnet)!;
        var packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        if (string.IsNullOrEmpty(packages))
            packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        // SDK definitions and the configured NuGet package cache are toolchain
        // inputs. A path into the checkout must stay there even if it links to one.
        _toolchainPaths = new[] { Path.Combine(installation, "sdk"), Path.Combine(installation, "sdk-manifests"),
                Path.GetFullPath(packages, root) }
            .Where(Directory.Exists).Select(directory => new CleanProjectPath(directory)).ToArray();
    }

    public void Check(string project, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(_dotnet) { WorkingDirectory = _root };
        foreach (var argument in new[] { "msbuild", project, "-preprocess", "-nologo", "-nodeReuse:false",
            "--property:OutputPath=" + _layout.Owned })
            start.ArgumentList.Add(argument);
        foreach (var argument in _properties)
            start.ArgumentList.Add(argument);
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
        new Antiphon.Build.BuildDriverEnvironment().Apply(start);
        var result = CheckpointProcessRunner.Run(start, 120_000, git: false, cancellationToken);
        if (result.TimedOut || result.Exit != 0)
            throw new IOException(project + ": import preprocessing " + (result.TimedOut ? "timed out" : "exited " + result.Exit));

        var document = SecureXml.Parse(result.Stdout);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (document.Root?.Name.LocalName != "Project"
            || !document.Nodes().OfType<XComment>().Any(comment => string.Equals(MarkerPath(comment, import: false), project, comparison)))
            throw new IOException(project + ": missing MSBuild import trace");

        foreach (var comment in document.DescendantNodes().OfType<XComment>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (MarkerPath(comment, import: true) is not { } path) continue;
            var full = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            var authority = _paths.Contains(full) ? _paths : _toolchainPaths.FirstOrDefault(candidate => candidate.Contains(full));
            if (authority is null)
                throw new OutsideCleanProject(project + " -> " + path);
            var resolved = authority.Resolve(full);
            if (!File.Exists(resolved))
                throw new IOException(project + ": unverifiable import " + path);
        }
    }

    private static string? MarkerPath(XComment comment, bool import)
    {
        // MSBuild preprocess inlines imports between comments delimited by 140
        // equal signs. An opening import marker ends with the resolved file path.
        var lines = comment.Value.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 3 || lines[0].Length != 140 || lines[0].Any(character => character != '=')
            || lines[^1] != lines[0])
            return null;
        if (import ? !lines[1].StartsWith("  <Import Project=", StringComparison.Ordinal) : lines.Length != 3)
            return null;
        return lines[^2];
    }

    private static string FindDotnet(string root)
    {
        var name = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var candidate = Path.GetFullPath(Path.Combine(directory, name), root);
            if (File.Exists(candidate)) return CleanProjectPath.NativePath(candidate);
        }
        throw new IOException("could not find the .NET SDK host on PATH");
    }
}
