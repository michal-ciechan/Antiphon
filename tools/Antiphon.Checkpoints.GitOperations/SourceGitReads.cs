using System.Text;
using System.Text.RegularExpressions;

namespace Antiphon.Checkpoints;

/// <summary>
/// SourceSnapshot's git reader (moved here from SourceSnapshot.cs with the git seam): the head reading (libgit2's
/// WorkTreeHeadState, or five hardened git children). SourceSnapshot keeps the identity: the fingerprint and the
/// observation built from these readings.
/// </summary>
internal static class SourceGitReads
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly Regex FullOid = new("^(?:[0-9a-f]{40}|[0-9a-f]{64})$", RegexOptions.Compiled);

    /// <summary>
    /// The two passes of a head capture, both through the same reader. An in-process pass is closed in itself: it
    /// declines when HEAD, the index file or the index flags moved between its first read and its last, so it stands for
    /// both. All a second one could add is an edit made to a tracked file after the first looked at it, which is an edit
    /// after the capture: the next capture shows it. A checkout read through git (five children, each at its own moment,
    /// nothing checked at the end) is read twice and compared.
    /// </summary>
    public static (HeadReading, HeadReading) ReadHeadTwice(string repository)
    {
        var declines = new List<string>();
        var first = ReadHead(repository, inProcess: true, declines: declines);
        return (first, declines.Count == 0 ? first : ReadHeadWithGit(repository));
    }

    /// <summary>
    /// One head-mode reading: the toplevel, HEAD, the index flags (<c>ls-files -v</c>), whether HEAD differs from the
    /// work tree (<c>diff --quiet</c>) and the tracked status. With <paramref name="inProcess"/> libgit2 reads them
    /// (<see cref="Antiphon.GitInProcess.WorkTreeHeadState"/>, as git's child would print them); a checkout it declines,
    /// or a process where libgit2 cannot be used, is read through git (<see cref="ReadHeadWithGit"/>), and the reason is
    /// added to <paramref name="declines"/>. Both readings produce the same observation. <paramref name="gitReads"/>
    /// (tests) collects the git commands that ran.
    /// </summary>
    public static HeadReading ReadHead(string repository, bool inProcess, ICollection<string>? gitReads = null,
        ICollection<string>? declines = null)
    {
        if (inProcess && HeadInProcess.Observe(repository, declines) is { } local) return local;
        return ReadHeadWithGit(repository, gitReads);
    }

    /// <summary>The git reading of <see cref="ReadHead"/>: five hardened git children, one driver lookup.</summary>
    public static HeadReading ReadHeadWithGit(string repository, ICollection<string>? gitReads = null)
    {
        using var drivers = CheckpointProcessRunner.DriverSettingsScope();
        byte[] Git(string directory, string[] args)
        {
            gitReads?.Add(string.Join(' ', args));
            return RunGit(directory, args);
        }
        var topLevel = StrictUtf8.GetString(Git(repository, ["rev-parse", "--show-toplevel"]));
        if (!topLevel.EndsWith('\n') || !Path.IsPathFullyQualified(topLevel[..^1]))
            throw new SourceReadException("root_invalid");
        var root = Path.GetFullPath(topLevel[..^1]);
        var commit = StrictUtf8.GetString(Git(root, ["rev-parse", "--verify", "HEAD^{commit}"])).Trim();
        if (!FullOid.IsMatch(commit)) throw new SourceReadException("head_invalid");
        if (Antiphon.SourceProof.GitIndexFlags.Error(Git(root, ["ls-files", "-v", "-z"]), 0) is { } indexError)
            return HeadReading.Hidden(root, commit, indexError);

        string[] diffArgs = ["diff", "--quiet", "--no-ext-diff", "--no-textconv", "--ignore-submodules=untracked", commit, "--"];
        gitReads?.Add(string.Join(' ', diffArgs));
        var diff = RunGitCommand(root, diffArgs);
        if (diff.Exit is not (0 or 1)) throw new SourceReadException("git_exit");
        var status = Git(root, ["status", "--porcelain=v1", "-z", "--untracked-files=no",
            "--ignore-submodules=untracked", "--no-renames"]);
        return new HeadReading(root, commit, null, diff.Exit, status);
    }

    private static byte[] RunGit(string repository, IReadOnlyList<string> args)
    {
        var result = RunGitCommand(repository, args);
        if (result.Exit != 0) throw new SourceReadException("git_exit");
        return result.Stdout;
    }

    private static CheckpointProcessRunner.BytesResult RunGitCommand(string repository, IReadOnlyList<string> args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = repository };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        CheckpointProcessRunner.BytesResult result;
        try { result = CheckpointProcessRunner.RunBytes(start, 30_000, git: true, CheckpointGitExecutable.Current); }
        catch (System.ComponentModel.Win32Exception) { throw new SourceReadException("git_start"); }
        if (result.TimedOut) throw new SourceReadException("git_timeout");
        return result;
    }

    /// <summary>
    /// The head reading in process (<see cref="Antiphon.GitInProcess.WorkTreeHeadState"/>), asked as the hardened git
    /// child (<see cref="CheckpointProcessRunner"/>'s HardenGit) would read the checkout: its environment and its
    /// command-level <c>-c</c> pairs. The filter and textconv drivers that child also switches off are moot: any
    /// <c>filter=</c> attribute declines. Null: read through git (libgit2 unusable here, or the checkout declined).
    /// <para>
    /// <c>git diff --quiet HEAD --</c> is not asked: git's tracked status lists HEAD against the index and the index
    /// against the work tree for every path in either, so an empty one means HEAD and the work tree agree for every
    /// tracked path, which is diff's exit 0. The ways the two could differ are all declined or refused before: an
    /// intent-to-add or skip-worktree entry (a version 3 index), an assume-unchanged entry (indexed_path_hidden), a
    /// gitlink. A non-empty status is at least one dirty path whatever diff says.
    /// </para>
    /// </summary>
    internal static class HeadInProcess
    {
        private static readonly string NullDevice = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";

        /// <summary>The hardened git child's command-level config (CheckpointProcessRunner.HardenGit).</summary>
        private static readonly string[] ChildConfig =
        [
            "-c", "core.fsmonitor=false", "-c", "core.hooksPath=" + NullDevice, "-c", "diff.external=",
            "-c", "core.attributesFile=" + NullDevice, "-c", "gc.auto=0", "-c", "maintenance.auto=false",
        ];

        /// <summary>Tests only: changes the child environment the reading is judged against (a redirect variable).</summary>
        internal static readonly AsyncLocal<Action<Dictionary<string, string?>>?> EnvironmentProbe = new();

        /// <summary>Tests only: <see cref="Antiphon.GitInProcess.WorkTreeHeadState.Probe"/> for this flow.</summary>
        internal static void SetReadProbe(Action<string>? probe) => Antiphon.GitInProcess.WorkTreeHeadState.Probe.Value = probe;

        /// <summary>Tests only: read as if <c>ANTIPHON_GIT_INPROCESS=off</c> for this flow.</summary>
        internal static void SetSwitchedOff(bool off) => Antiphon.GitInProcess.WorkTreeHeadState.SwitchedOff.Value = off;

        /// <summary>
        /// The in-process reading, or null (with the reason added to <paramref name="declines"/>) to read through
        /// git. Anything unexpected on this path declines too: the refusal codes stay git's to give, except the index
        /// flags' own, which read the same bytes either way.
        /// </summary>
        public static HeadReading? Observe(string repository, ICollection<string>? declines)
        {
            if (!ToolLibGit2.Available)
            {
                declines?.Add("libgit2-unavailable");
                return null;
            }
            try
            {
                var environment = ChildEnvironment();
                EnvironmentProbe.Value?.Invoke(environment);
                var local = Antiphon.GitInProcess.WorkTreeHeadState.Read(repository, ChildConfig, environment);
                if (!Path.IsPathFullyQualified(local.TopLevel)) throw new Antiphon.GitInProcess.WorkTreeIdentityDeclinedException("root");
                if (!FullOid.IsMatch(local.Commit)) throw new Antiphon.GitInProcess.WorkTreeIdentityDeclinedException("head-format");
                var root = Path.GetFullPath(local.TopLevel);
                if (Antiphon.SourceProof.GitIndexFlags.Error(StrictUtf8.GetBytes(local.IndexFlags), 0) is { } indexError)
                    return HeadReading.Hidden(root, local.Commit, indexError);
                if (local.TrackedStatus is not { } tracked)
                    throw new Antiphon.GitInProcess.WorkTreeIdentityDeclinedException("no-status");
                // An empty tracked status is diff's exit 0 (see above); a non-empty one outcounts diff's exit.
                return new HeadReading(root, local.Commit, null, 0, StrictUtf8.GetBytes(tracked));
            }
            catch (Antiphon.GitInProcess.WorkTreeIdentityDeclinedException ex)
            {
                declines?.Add(ex.Reason);
                return null;
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException or StackOverflowException))
            {
                declines?.Add("error " + ex.GetType().Name);
                return null;
            }
        }

        /// <summary>The hardened git child's environment: this process's, with HardenGit's removals and settings.</summary>
        private static Dictionary<string, string?> ChildEnvironment()
        {
            var environment = new Dictionary<string, string?>(OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (System.Collections.DictionaryEntry pair in Environment.GetEnvironmentVariables())
                if (pair.Key is string key) environment[key] = pair.Value as string;
            foreach (var name in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_CONFIG", "GIT_CONFIG_PARAMETERS", "GIT_CONFIG_COUNT" })
                environment.Remove(name);
            environment["GIT_OPTIONAL_LOCKS"] = "0";
            environment["GIT_NO_REPLACE_OBJECTS"] = "1";
            environment["GIT_CONFIG_NOSYSTEM"] = "1";
            environment["GIT_CONFIG_GLOBAL"] = NullDevice;
            return environment;
        }
    }
}
