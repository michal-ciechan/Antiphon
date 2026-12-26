using System.Diagnostics;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Infrastructure.Git;

namespace Antiphon.Tests.TestHelpers;

/// <summary>The park source repositories' git: isolated from the machine's config, with every command recorded.</summary>
internal sealed class ParkGit : TaskProgressGit
{
    public ParkGit() { }
    internal ParkGit(IRepositoryMutationLease leases) : base(leases) { }
    public List<string[]> Commands { get; } = [];
    public Func<IReadOnlyList<string>, Task>? Before { get; set; }
    /// <summary>Marks each git command as real work for a fixture's <see cref="JumpingClock"/>.</summary>
    public JumpingClock? Clock { get; set; }
    protected override void ConfigureProcess(ProcessStartInfo start) => Isolate(start);

    /// <summary>
    /// A park source repository's status config, pinned locally (for PublicationWorld and RunnerSeatReleaseFixture
    /// alike). The runner's git children get <see cref="IsolatedEnvironment"/> (RunnerWorkspaceService
    /// .GitEnvironmentForTest), but its in-process status answer is judged against this test process's environment,
    /// which reads Git for Windows' system core.autocrlf=true while libgit2 here is isolated from it. Pinned, every
    /// reader sees the same status config and the runner's clean-status reads are answered in process as in
    /// production. Worktrees share it; a template sets it once.
    /// </summary>
    public static async Task PinStatusConfigAsync(string root, string repository, Func<string, string[], Task> git)
    {
        var empty = System.IO.Path.Combine(root, "status-config-empty").Replace('\\', '/');
        if (!File.Exists(empty)) await File.WriteAllTextAsync(empty, "");
        await git(repository, ["config", "core.autocrlf", "false"]);
        await git(repository, ["config", "core.excludesFile", empty]);
        await git(repository, ["config", "core.attributesFile", empty]);
    }
    public static void Isolate(ProcessStartInfo start)
    {
        foreach (var (key, value) in IsolatedEnvironment) start.Environment[key] = value;
    }
    /// <summary>
    /// The variables <see cref="Isolate"/> sets, for a runner workspace's environment seam
    /// (<c>RunnerWorkspaceService.GitEnvironmentForTest</c>), which keeps the real process starter.
    /// </summary>
    public static IReadOnlyDictionary<string, string> IsolatedEnvironment { get; } = new Dictionary<string, string>
    {
        ["GIT_CONFIG_NOSYSTEM"] = "1",
        ["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null",
        // git's default excludes and attributes files live beside the XDG config whatever GIT_CONFIG_GLOBAL
        // says: an empty XDG home keeps a developer's ~/.config/git/ignore out of the park's dirty check,
        // and matches what libgit2 reads in this process (LibGit2ConfigIsolation).
        ["XDG_CONFIG_HOME"] = LibGit2ConfigIsolation.EmptyDirectory,
        ["GIT_TERMINAL_PROMPT"] = "0",
    };
    public override async Task<LandingGitResult> RunAsync(string repository, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        Commands.Add(arguments.ToArray());
        if (Before is not null) await Before(arguments);
        using var _ = Clock?.BeginRealWork();
        return await base.RunAsync(repository, arguments, ct);
    }
}
