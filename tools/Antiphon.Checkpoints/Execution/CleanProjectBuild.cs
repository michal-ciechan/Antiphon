namespace Antiphon.Checkpoints;

// Set up once for the owned checkout. Restore is a separate driver launch;
// only the post-restore scan and trace can admit the following no-restore build.
internal sealed class CleanProjectBuild
{
    private readonly Func<CancellationToken, HashSet<string>> _scanAfterRestore;
    private readonly CleanProjectPath _paths;
    private readonly BuildConfinement.OutputLayout _layout;
    private readonly string _root;
    private readonly HashSet<string> _projects;
    private CleanProjectImportTrace? _trace;

    public CleanProjectBuild(string root, string entry, CleanProjectPath paths, BuildConfinement.OutputLayout layout,
        CleanSdkEnvironment sdk, IReadOnlyList<string> properties, HashSet<string> projects,
        Func<CancellationToken, HashSet<string>> scanAfterRestore)
    {
        _root = root;
        Entry = entry;
        _paths = paths;
        _layout = layout;
        Sdk = sdk;
        Properties = properties;
        _projects = projects;
        _scanAfterRestore = scanAfterRestore;
    }

    public CleanSdkEnvironment Sdk { get; }
    public string Entry { get; }
    public IReadOnlyList<string> Properties { get; }

    public void BeforeRestore(TextWriter log, CancellationToken cancellationToken)
    {
        Sdk.Initialize();
        using var deadline = Deadline(cancellationToken);
        log.WriteLine("CLEAN SOURCE import-preflight projects=" + _projects.Count);
        _trace = new CleanProjectImportTrace(_root, _paths, _layout, Properties, Sdk, deadline.Token);
        _trace.Check(_projects, deadline.Token);
        log.WriteLine("CLEAN SOURCE import-trace phase=pre-restore projects=" + _projects.Count);
    }

    public CleanExternalInputs AfterRestore(TextWriter log, CancellationToken cancellationToken)
    {
        using var deadline = Deadline(cancellationToken);
        log.WriteLine("CLEAN SOURCE import-preflight phase=post-restore");
        var projects = _scanAfterRestore(deadline.Token);
        if (!_projects.SetEquals(projects))
            throw new IOException("restore changed the selected project graph");
        _trace!.Check(projects, deadline.Token);
        var inputs = _trace.Binding();
        if (!inputs.MatchesDisk(deadline.Token))
            throw new IOException("clean SDK external inputs changed or could not be bound");
        log.WriteLine("CLEAN SOURCE import-trace phase=post-restore projects=" + projects.Count + " externalFiles=" + inputs.Files.Count);
        return inputs;
    }

    public List<string> RestoreArguments(int maxCpuCount)
    {
        var arguments = new List<string> { "restore", Entry, "--nologo", "-noAutoResponse", "-nodeReuse:false",
            "--property:OutputPath=" + _layout.Owned };
        arguments.AddRange(Properties);
        if (maxCpuCount > 0) arguments.Add("-maxcpucount:" + maxCpuCount);
        return arguments;
    }

    public bool AdmitsProject(string project) => _projects.Contains(project) && _paths.Resolve(project) == project;

    private static CancellationTokenSource Deadline(CancellationToken caller)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        return deadline;
    }
}
