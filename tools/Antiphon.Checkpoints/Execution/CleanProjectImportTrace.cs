using System.Diagnostics;
using System.Xml.Linq;
using Antiphon.HostCleanup.Checkpoints;

namespace Antiphon.Checkpoints;

internal sealed class CleanProjectImportTrace
{
    private readonly string _root;
    private readonly CleanProjectPath _paths;
    private readonly BuildConfinement.OutputLayout _layout;
    private readonly IReadOnlyList<string> _properties;
    private readonly CleanSdkEnvironment _sdk;
    private readonly CleanProjectPath _sdkPaths;
    private readonly CleanProjectPath _packagePaths;
    private readonly string _version;
    private readonly string _directory;
    private readonly FilesystemIdentity _identity;
    private readonly Dictionary<string, CleanExternalInput> _external = new(OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public CleanProjectImportTrace(string root, CleanProjectPath paths, BuildConfinement.OutputLayout layout,
        IReadOnlyList<string> properties, CleanSdkEnvironment sdk, CancellationToken cancellationToken)
    {
        _root = root;
        _paths = paths;
        _layout = layout;
        _properties = properties;
        _sdk = sdk;
        _version = Invoke(["--version"], cancellationToken).Trim();
        if (!CleanExternalInputs.ValidVersion(_version))
            throw new IOException("could not establish the .NET SDK version");
        var sdkRoot = new CleanProjectPath(Path.Combine(sdk.Installation, "sdk"));
        _directory = CleanProjectPath.NativePath(sdkRoot.Resolve(Path.Combine(sdk.Installation, "sdk", _version)));
        _identity = FilesystemIdentityReader.Read(CheckpointCleanupDefaults.Context.Io, _directory);
        if (!_identity.IsBound)
            throw new IOException("could not bind .NET SDK directory");
        _sdkPaths = new CleanProjectPath(_directory);
        _packagePaths = new CleanProjectPath(sdk.PackageRoot);
    }

    public void Check(IEnumerable<string> projects, CancellationToken cancellationToken)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var seen = new HashSet<string>(_external.Comparer);
        foreach (var project in projects.Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var arguments = new List<string> { "msbuild", project, "-preprocess", "-nologo", "-nodeReuse:false",
                "-noAutoResponse", "--property:OutputPath=" + _layout.Owned };
            arguments.AddRange(_properties);
            var document = SecureXml.Parse(Invoke(arguments, cancellationToken));
            if (document.Root?.Name.LocalName != "Project"
                || !document.Nodes().OfType<XComment>().Any(comment => string.Equals(MarkerPath(comment, import: false), project, comparison)))
                throw new IOException(project + ": missing MSBuild import trace");

            foreach (var comment in document.DescendantNodes().OfType<XComment>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (MarkerPath(comment, import: true) is not { } path) continue;
                var full = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
                var authority = _paths.Contains(full) ? _paths : _sdkPaths.Contains(full) ? _sdkPaths
                    : _packagePaths.Contains(full) ? _packagePaths : null;
                if (authority is null)
                    throw new OutsideCleanProject(project + " -> " + path);
                var resolved = authority.Resolve(full);
                if (!File.Exists(resolved))
                    throw new IOException(project + ": unverifiable import " + path);
                if (authority == _paths) continue;
                var real = CleanProjectPath.NativePath(resolved);
                if (!seen.Add(real)) continue;
                var input = CleanExternalInputs.Capture(real, cancellationToken);
                if (_external.TryGetValue(real, out var previous) && previous != input)
                    throw new IOException("external MSBuild input changed: " + real);
                _external[real] = input;
                if (_external.Count > 5000)
                    throw new IOException("external MSBuild import cap exceeded");
            }
        }
    }

    public CleanExternalInputs Binding() => new(_version, _directory, _identity, _sdk.PackageRoot,
        _external.Values.OrderBy(input => input.Path, StringComparer.Ordinal).ToArray());

    private string Invoke(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(_sdk.Dotnet) { WorkingDirectory = _root };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        _sdk.Apply(start);
        var result = CheckpointProcessRunner.Run(start, 120_000, git: false, cancellationToken);
        if (result.TimedOut || result.Exit != 0)
            throw new IOException("SDK " + arguments[0] + (result.TimedOut ? " timed out" : " exited " + result.Exit));
        return result.Stdout;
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
}
