namespace Antiphon.TestSupport;

/// <summary>
/// Where a program that a test starts, or an assembly it loads, was built. Each helper stays in its own project's output;
/// nothing copies it beside the test assembly. A test project names a helper by a build-only reference
/// (<c>ReferenceOutputAssembly="false"</c>) and imports tests/Shared/TestHelpers.targets, which writes one line per helper,
/// <c>project file|assembly</c>, to <see cref="RecordName"/> in the test project's output. The paths come from MSBuild, so
/// they are right for every framework, assembly name and output layout. Several test projects read one helper folder at
/// once: a test never writes into it.
/// </summary>
public static class TestHelperOutput
{
    public const string RecordName = "test-helpers.txt";

    private static readonly Lazy<IReadOnlyDictionary<string, (string Project, string Assembly)>> Own = new(() => Read(AppContext.BaseDirectory));

    /// <summary>
    /// The helper's assembly, or <paramref name="file"/> in the same folder. The assembly must be built; the file is not
    /// checked, so a caller may ask for one that exists on one platform only.
    /// </summary>
    public static string PathOf(string project, string? file = null) => PathOf(Own.Value, AppContext.BaseDirectory, project, file);

    /// <summary>The helper's native executable on this platform. It must be built.</summary>
    public static string AppHost(string project)
    {
        var assembly = PathOf(project);
        var path = Path.ChangeExtension(assembly, OperatingSystem.IsWindows() ? ".exe" : null);
        return File.Exists(path) ? path
            : throw new FileNotFoundException($"{project} has no native executable at {path}. Build it without UseAppHost=false.", path);
    }

    /// <summary><see cref="PathOf(string, string?)"/> for the test assembly in another folder.</summary>
    public static string PathIn(string baseDirectory, string project, string? file = null) =>
        PathOf(Read(baseDirectory), baseDirectory, project, file);

    private static string PathOf(IReadOnlyDictionary<string, (string Project, string Assembly)> record, string baseDirectory, string project, string? file)
    {
        if (!record.TryGetValue(project, out var helper))
            throw new InvalidOperationException($"{project} is not a helper of the test project built in {baseDirectory}: add a "
                + "ProjectReference to it with ReferenceOutputAssembly=\"false\" Private=\"false\" and import tests/Shared/TestHelpers.targets.");
        if (!File.Exists(helper.Assembly))
            throw new FileNotFoundException($"{project} is not built: {helper.Assembly} is missing. Build {helper.Project}, or the test "
                + "project that references it.", helper.Assembly);
        return file is null ? helper.Assembly : Path.Combine(Path.GetDirectoryName(helper.Assembly)!, file);
    }

    private static Dictionary<string, (string Project, string Assembly)> Read(string baseDirectory)
    {
        var path = Path.Combine(baseDirectory, RecordName);
        if (!File.Exists(path))
            throw new FileNotFoundException($"{path} is missing. Build the test project; it imports tests/Shared/TestHelpers.targets, "
                + "which writes the file.", path);
        var record = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadAllLines(path))
        {
            var split = line.IndexOf('|');
            if (split <= 0) continue;
            var project = line[..split].Replace('\\', '/');
            record[Path.GetFileNameWithoutExtension(project)] = (project, line[(split + 1)..]);
        }
        return record;
    }
}
