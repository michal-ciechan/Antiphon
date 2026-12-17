using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Antiphon.Checkpoints;
using Shouldly;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// Group-110 (operator decision 2026-12-14): the scripted stand-in for every <c>dotnet build</c> and
/// <c>dotnet run</c> child of the checkpoint tool, for tests whose subject is the tool's own logic. It sits below
/// <see cref="ProcessDriver"/> (pass it to <c>new ProcessDriver(factory)</c>, or use <see cref="Driver"/>), so the
/// tool still runs BuildConfinement Prepare and Settle, the scheduler's ledger checks and the output custody,
/// while no process starts. A child's script runs when the driver waits for it: after the launch and after the
/// driver attached its readers, inside the confinement window, as a real build's effects would.
/// <para>
/// A build writes to the confined start info's rewritten absolute <c>--property:OutputPath=</c> (see
/// <see cref="ScriptedChild.OutputRoot"/>), never the row's requested relative path. The default build writes
/// <see cref="ScriptedBuildLayout"/>'s file set, which <c>CheckpointScriptedBuildFidelityTests</c> compares with a
/// real build of the same fixture, and prints MSBuild's summary including <c>Build succeeded.</c>. Every file the
/// script writes through the child is older than the moment the handle reports its exit
/// (<see cref="CheckpointFixtures.AfterFileClock"/>), so the driver's exit time binds the outputs as a real exit would.
/// </para>
/// <para>
/// A script returns the child's exit code. Mutations a real MSBuild target once performed (a tracked-file edit,
/// a write outside the confinement, a symbolic link, a write into obj/, an index change through the fixture's
/// isolated git CLI) are plain C# in the script. <see cref="ScriptedChild.HoldUntilKilled"/> keeps a child running
/// until the driver kills it or cancels its wait.
/// </para>
/// </summary>
internal sealed class ScriptedBuildProcessFactory : IProcessHandleFactory
{
    private readonly object _gate = new();
    private readonly List<ScriptedChild> _children = [];

    /// <summary>The script for a <c>dotnet build</c> child. Default: <see cref="ScriptedChild.StandardBuild"/>.</summary>
    public Func<ScriptedChild, int> Build { get; init; } = child => child.StandardBuild();

    /// <summary>
    /// The script for a test run child (its arguments carry <c>--treenode-filter</c>). Default: what
    /// <c>dotnet run --no-build</c> of a library does (no TRX, exit 1; <see cref="ScriptedChild.NotRunnable"/>).
    /// </summary>
    public Func<ScriptedChild, int> Run { get; init; } = child => child.NotRunnable();

    /// <summary>The script for any other child. Default: exit 0.</summary>
    public Func<ScriptedChild, int> Other { get; init; } = _ => 0;

    /// <summary>Every child the driver created, in creation order.</summary>
    public IReadOnlyList<ScriptedChild> Children
    {
        get { lock (_gate) return _children.ToArray(); }
    }

    public IReadOnlyList<ScriptedChild> Builds => Children.Where(child => child.IsBuild).ToArray();

    public IReadOnlyList<ScriptedChild> Runs => Children.Where(child => child.IsRun).ToArray();

    /// <summary>A run script that writes a TRX with one Passed result per name (<c>Namespace.Class.method</c>).</summary>
    public static Func<ScriptedChild, int> Passing(params string[] names) => child => child.PassingRun(names);

    /// <summary>A driver on this factory with a scripted graph evaluator (no references unless given).</summary>
    public ProcessDriver Driver(IProjectGraphEvaluator? evaluator = null) =>
        new(this) { GraphEvaluator = evaluator ?? new ScriptedGraphEvaluator() };

    /// <summary>A row runtime with the fixture's isolated git environment around <see cref="Driver"/>.</summary>
    public CheckpointApp.Runtime ToolRuntime(CheckpointFixtureGitEnvironment git, TextWriter output, IProjectGraphEvaluator? evaluator = null) =>
        new() { Output = output, Driver = git.ScriptedDriver(Driver(evaluator)) };

    public IProcessHandle Create(ProcessStartInfo startInfo)
    {
        var child = new ScriptedChild(startInfo);
        lock (_gate)
            _children.Add(child);
        return new Handle(this, child);
    }

    /// <summary>
    /// Runs the git CLI in <paramref name="root"/> with the fixture's isolated environment, as the build targets'
    /// <c>git --git-dir=.git --work-tree=. ...</c> Exec did: the real index format, not an in-process emulation.
    /// </summary>
    public static void FixtureGitCli(CheckpointFixtureGitEnvironment git, string root, params string[] args)
    {
        var start = git.Command(CheckpointFixtureProcess.GitExecutable, root);
        start.ArgumentList.Add("--git-dir=.git");
        start.ArgumentList.Add("--work-tree=.");
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        var output = CheckpointFixtureProcess.Run(start, 30_000);
        output.Exit.ShouldBe(0, "fixture git " + string.Join(' ', args) + ": " + output.Stdout + output.Stderr);
    }

    private Func<ScriptedChild, int> ScriptFor(ScriptedChild child) =>
        child.IsBuild ? Build : child.IsRun ? Run : Other;

    private sealed class Handle(ScriptedBuildProcessFactory owner, ScriptedChild child) : IProcessHandle
    {
        private readonly TaskCompletionSource _killed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Action<string?>? _stdout;
        private Action<string?>? _stderr;
        private bool _ran;
        private volatile bool _exited;
        private volatile bool _killedFlag;
        private int _exitCode;

        public bool Start()
        {
            child.Started = true;
            return true;
        }

        public void BeginRead(Action<string?> stdout, Action<string?> stderr)
        {
            _stdout = stdout;
            _stderr = stderr;
        }

        public async Task WaitForExitAsync(CancellationToken cancellationToken)
        {
            // A kill wins: a child killed before its script ran never runs it, and a kill during the script keeps -1.
            if (!_ran && !_killedFlag)
            {
                _ran = true;
                var exit = owner.ScriptFor(child)(child);
                if (!_killedFlag)
                    _exitCode = exit;
                foreach (var (error, line) in child.Lines)
                    (error ? _stderr : _stdout)?.Invoke(line);
            }

            if (child.Held && !_exited)
                await _killed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (child.Written.Count > 0)
                CheckpointFixtures.AfterFileClock(child.Written.Where(File.Exists).ToArray());
            child.ExitCode = _exitCode;
            _exited = true;
        }

        public bool HasExited => _exited;

        public int ExitCode => _exitCode;

        public void Kill(bool entireProcessTree)
        {
            child.Killed = true;
            child.KilledEntireTree = entireProcessTree;
            if (!_exited)
            {
                _killedFlag = true;
                _exitCode = -1;
            }
            _killed.TrySetResult();
        }

        public void Dispose()
        {
        }
    }
}

/// <summary>One child the scripted factory was asked to start, and what its script did.</summary>
internal sealed class ScriptedChild
{
    private const string PropertyPrefix = "--property:";

    internal ScriptedChild(ProcessStartInfo startInfo)
    {
        StartInfo = startInfo;
        Arguments = startInfo.ArgumentList.ToArray();
        WorkingDirectory = startInfo.WorkingDirectory;
        Request = new DriverRequest(startInfo.FileName, Arguments, WorkingDirectory);
    }

    public ProcessStartInfo StartInfo { get; }

    public IReadOnlyList<string> Arguments { get; }

    public string WorkingDirectory { get; }

    /// <summary>The start info as a request, for <see cref="CheckpointFixtures"/>' argument readers (TrxFile, IsRun).</summary>
    public DriverRequest Request { get; }

    public bool IsBuild => CheckpointFixtures.IsBuild(Request);

    public bool IsRun => CheckpointFixtures.IsRun(Request);

    public bool Started { get; internal set; }

    public bool Killed { get; internal set; }

    public bool KilledEntireTree { get; internal set; }

    public int? ExitCode { get; internal set; }

    internal bool Held { get; private set; }

    internal List<string> Written { get; } = [];

    internal List<(bool Error, string Line)> Lines { get; } = [];

    /// <summary>The last <c>--property:name=value</c> value, or null.</summary>
    public string? Property(string name)
    {
        string? value = null;
        foreach (var argument in Arguments)
        {
            if (!argument.StartsWith(PropertyPrefix, StringComparison.OrdinalIgnoreCase))
                continue;
            var pair = argument[PropertyPrefix.Length..];
            var equals = pair.IndexOf('=');
            if (equals > 0 && pair[..equals].Equals(name, StringComparison.OrdinalIgnoreCase))
                value = pair[(equals + 1)..];
        }
        return value;
    }

    /// <summary>The build's project file, full path.</summary>
    public string Project
    {
        get
        {
            Arguments.Count.ShouldBeGreaterThan(1, "a build child names its project");
            var project = Arguments[1];
            return Path.GetFullPath(Path.IsPathRooted(project) ? project : Path.Combine(WorkingDirectory, project));
        }
    }

    public string ProjectName => Path.GetFileNameWithoutExtension(Project);

    /// <summary>
    /// The rewritten absolute output folder the confined start info carries. A test that sees the row's relative
    /// value here is not on the confined path (the confinement did not run).
    /// </summary>
    public string OutputRoot
    {
        get
        {
            var value = Property("OutputPath").ShouldNotBeNull("the build carries an OutputPath");
            Path.IsPathRooted(value).ShouldBeTrue("the confined build carries the rewritten absolute OutputPath, not " + value);
            return Path.GetFullPath(value);
        }
    }

    /// <summary>The rewritten ArtifactsPath (obj and restore outputs under UseArtifactsOutput).</summary>
    public string ArtifactsRoot =>
        Path.GetFullPath(Property("ArtifactsPath").ShouldNotBeNull("the confined build carries an ArtifactsPath"));

    public void Out(string line) => Lines.Add((false, line));

    public void Err(string line) => Lines.Add((true, line));

    /// <summary>Writes a file (full path, or relative to the child's working directory) and records it for the exit clock.</summary>
    public string Write(string path, string content) => WriteBytes(path, Encoding.UTF8.GetBytes(content));

    public string WriteBytes(string path, byte[] bytes)
    {
        var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(WorkingDirectory, path));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, bytes);
        Written.Add(full);
        return full;
    }

    /// <summary>Writes a file relative to <see cref="OutputRoot"/>.</summary>
    public string WriteOutput(string relative, string content) =>
        Write(Path.Combine(OutputRoot, relative.Replace('/', Path.DirectorySeparatorChar)), content);

    /// <summary>The child does not exit until the driver kills it or cancels its wait.</summary>
    public void HoldUntilKilled() => Held = true;

    /// <summary>
    /// What a real SDK library build of <see cref="Project"/> leaves under the rewritten output folder
    /// (<see cref="ScriptedBuildLayout.Library"/>), plus MSBuild's summary lines. Exit 0.
    /// </summary>
    public int StandardBuild()
    {
        // Bin files at the rewritten OutputPath; restore and obj files under the rewritten ArtifactsPath the tool passed.
        foreach (var (relative, content) in ScriptedBuildLayout.Library(ProjectName))
        {
            if (relative.StartsWith(ScriptedBuildLayout.ArtifactsPrefix, StringComparison.Ordinal))
                Write(Path.Combine(ArtifactsRoot, relative[ScriptedBuildLayout.ArtifactsPrefix.Length..].Replace('/', Path.DirectorySeparatorChar)), content);
            else
                WriteOutput(relative, content);
        }
        Out("  " + ProjectName + " -> " + Path.Combine(OutputRoot, ProjectName + ".dll"));
        return Succeeded();
    }

    /// <summary>MSBuild's success summary, for a build whose targets wrote nothing to the output folder (a classic project). Exit 0.</summary>
    public int Succeeded()
    {
        Out("");
        Out("Build succeeded.");
        Out("    0 Warning(s)");
        Out("    0 Error(s)");
        Out("");
        Out("Time Elapsed 00:00:01.00");
        return 0;
    }

    /// <summary>A failed build: the error line and MSBuild's failure summary. Exit 1.</summary>
    public int Failed(string error)
    {
        Out(Project + " : error : " + error);
        Out("");
        Out("Build FAILED.");
        return 1;
    }

    /// <summary>What <c>dotnet run --no-build</c> of a library prints: no TRX. Exit 1.</summary>
    public int NotRunnable()
    {
        Out("Unable to proceed with project '" + WorkingDirectory + "'.");
        Out("Ensure you have a runnable project type.");
        Out("The current OutputType is 'Library'.");
        return 1;
    }

    /// <summary>A run that writes a TRX with one Passed result per name at the run's requested TRX path. Exit 0.</summary>
    public int PassingRun(params string[] names)
    {
        var trx = CheckpointFixtures.TrxFile(Request);
        CheckpointFixtures.WriteResults(trx, names.Select(name => (name, "Passed")).ToArray());
        Written.Add(Path.GetFullPath(trx));
        return 0;
    }
}

/// <summary>
/// The file set a real <c>dotnet build</c> of a one-project SDK library (net9.0, implicit usings off, no package
/// references), started by the checkpoint tool (RunAnalyzers=false, hence BuildWithSkipAnalyzers), leaves under the
/// tool's rewritten output folder: the bin files at the OutputPath root and the restore and obj files
/// under <c>artifacts/obj/&lt;project&gt;/</c> (ArtifactsPath plus UseArtifactsOutput). Paths use '/'. The bytes are
/// placeholders; the tool's custody reads names and hashes, never the content. Kept equal to a real build by
/// <c>CheckpointScriptedBuildFidelityTests</c>.
/// </summary>
internal static class ScriptedBuildLayout
{
    /// <summary>Layout paths under the ArtifactsPath (the tool sets it to the output folder's artifacts/ child).</summary>
    public const string ArtifactsPrefix = "artifacts/";

    public static IReadOnlyList<(string Relative, string Content)> Library(string project)
    {
        string Obj(string relative) => "artifacts/obj/" + project + "/" + relative;
        string[] files =
        [
            project + ".deps.json",
            project + ".dll",
            project + ".pdb",
            Obj(project + ".csproj.nuget.dgspec.json"),
            Obj(project + ".csproj.nuget.g.props"),
            Obj(project + ".csproj.nuget.g.targets"),
            Obj("project.assets.json"),
            Obj("project.nuget.cache"),
            Obj("debug/.NETCoreApp,Version=v9.0.AssemblyAttributes.cs"),
            Obj("debug/" + project + ".AssemblyInfo.cs"),
            Obj("debug/" + project + ".AssemblyInfoInputs.cache"),
            Obj("debug/" + project + ".GeneratedMSBuildEditorConfig.editorconfig"),
            Obj("debug/" + project + ".assets.cache"),
            Obj("debug/" + project + ".csproj.BuildWithSkipAnalyzers"),
            Obj("debug/" + project + ".csproj.CoreCompileInputs.cache"),
            Obj("debug/" + project + ".csproj.FileListAbsolute.txt"),
            Obj("debug/" + project + ".dll"),
            Obj("debug/" + project + ".pdb"),
            Obj("debug/ref/" + project + ".dll"),
            Obj("debug/refint/" + project + ".dll"),
        ];
        return files.Select(relative => (relative, "scripted build output " + relative + "\n")).ToArray();
    }
}

/// <summary>
/// The scripted <see cref="IProjectGraphEvaluator"/>: each project's direct ProjectReference items as the test
/// declares them (full paths), no references for an undeclared project. Records every request.
/// <c>CheckpointScriptedBuildFidelityTests</c> compares its declared answers with the real msbuild evaluator.
/// </summary>
internal sealed class ScriptedGraphEvaluator : IProjectGraphEvaluator
{
    private readonly Dictionary<string, Func<ProjectGraphEvaluationRequest, ProjectGraphEvaluation>> _answers =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public ConcurrentQueue<ProjectGraphEvaluationRequest> Requests { get; } = new();

    /// <summary>Declares <paramref name="project"/>'s direct references (full paths).</summary>
    public ScriptedGraphEvaluator References(string project, params string[] references) =>
        Answer(project, _ => new ProjectGraphEvaluation(references.Select(Path.GetFullPath).ToArray(), null));

    /// <summary>Declares an evaluation failure, which the walk refuses as graph-unevaluated with this detail.</summary>
    public ScriptedGraphEvaluator Fails(string project, string error) =>
        Answer(project, _ => new ProjectGraphEvaluation([], error));

    public ScriptedGraphEvaluator Answer(string project, Func<ProjectGraphEvaluationRequest, ProjectGraphEvaluation> answer)
    {
        _answers[Path.GetFullPath(project)] = answer;
        return this;
    }

    public ProjectGraphEvaluation Evaluate(ProjectGraphEvaluationRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Requests.Enqueue(request);
        return _answers.TryGetValue(Path.GetFullPath(request.Project), out var answer)
            ? answer(request)
            : new ProjectGraphEvaluation([], null);
    }
}
