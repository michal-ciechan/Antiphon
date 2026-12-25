using System.Collections.Concurrent;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Antiphon.Tests.Application;

/// <summary>
/// The scratch topology of the settlement sync (a bare origin, the desktop repository with its task worktree and a runner clone)
/// with the Git trace, the mirror publisher and the lease signal that go with it. The settlement tests and the fixtures of the
/// ref-only dispatch, the runner settlement and the task parking build on it.
/// </summary>
internal static class RunnerSyncKit
{
    /// <summary>
    /// One scratch topology: bare origin, desktop repository with the task worktree at B, and a
    /// separate runner clone. Every Git child goes through <see cref="LandingGit"/>'s bounded path.
    /// </summary>
    internal sealed class SyncWorld : IAsyncDisposable
    {
        // Setup Git is bounded (timeout, kill, drained output) but not journaled: LandingGit's child
        // journal reads StartTime of an already-reaped fast child on Linux (a pre-existing race).

        public string Root { get; }
        public string Origin => Path.Combine(Root, "origin.git");
        public string Desktop => Path.Combine(Root, "desktop");
        public string Worktree => Path.Combine(Root, "wt");
        public string Runner => Path.Combine(Root, "runner");
        public Guid TaskId { get; }
        private bool _cardBranch;
        public string Branch => (_cardBranch ? "feat/card-1213-code-" : "feat/card-task-") + TaskId.ToString("N")[..8];
        public string FullRef => "refs/heads/" + Branch;
        public string Baseline { get; private set; } = "";
        public RepositoryMutationLease Leases { get; } = new(new LandingGit());
        public RecordingGit Git { get; }
        public AgentTask Task { get; private set; } = new();
        private ProgressBaselineSnapshot _snapshot = null!;
        private bool _runnerCloned;

        private SyncWorld(string? root = null, Guid? taskId = null)
        {
            Root = root ?? Path.Combine(Path.GetTempPath(), "c657-" + Guid.NewGuid().ToString("N")[..12]);
            TaskId = taskId ?? Guid.NewGuid();
            Git = new RecordingGit(Leases);
        }

        internal SyncWorld AttachPreparedTree(string root, Func<string?, string?> rewrite)
        {
            var world = new SyncWorld(root, TaskId)
            {
                _cardBranch = _cardBranch,
                _runnerCloned = _runnerCloned,
                Baseline = Baseline,
                Task = Clone(Task),
            };
            world.Task.RepoPath = rewrite(Task.RepoPath);
            world.Task.WorkingDirectory = rewrite(Task.WorkingDirectory)
                ?? throw new InvalidOperationException("Prepared settlement tree has no working directory.");
            world.Task.WorktreePath = rewrite(Task.WorktreePath);
            world.Task.ProgressBaselineJson = rewrite(Task.ProgressBaselineJson);
            world._snapshot = TaskProgressJson.TryReadBaseline(world.Task.ProgressBaselineJson)
                ?? throw new InvalidOperationException("Prepared settlement tree has no progress baseline.");
            return world;
        }

        public static async Task<SyncWorld> CreateAsync(
            bool pushBranch = true, bool extraMasterCommit = false, bool withSubmodule = false, bool cardBranch = false,
            IReadOnlyDictionary<string, string>? initialFiles = null, string? immutableSeedOrigin = null)
        {
            var world = new SyncWorld { _cardBranch = cardBranch };
            Directory.CreateDirectory(world.Root);
            var plain = immutableSeedOrigin is null && !extraMasterCommit && !withSubmodule;
            var cloned = plain && GitTreeTemplate.Enabled && await world.CloneBaseAsync(initialFiles);
            if (cloned)
            {
                // The base tree (origin, desktop, base commit, the task worktree) came from the template.
            }
            else if (immutableSeedOrigin is not null)
            {
                if (extraMasterCommit || withSubmodule || initialFiles is { Count: > 0 })
                    throw new InvalidOperationException("Immutable seed clones require the unmodified base fixture.");
                // A push into the world's origin starts no gc there (receive-pack's own; it inherits no -c): the clone
                // writes receive.autogc=false into its own config, no extra git process.
                await world.RunAsync(world.Root, "clone", "--bare", "-c", "receive.autogc=false", immutableSeedOrigin, world.Origin);
                await world.RunAsync(world.Root, "clone", world.Origin, world.Desktop);
                await world.ConfigureAsync(world.Desktop);
            }
            else
            {
                await world.RunAsync(world.Root, "init", "--bare", "-b", "master", world.Origin);
                // A push into the world's origin starts no gc there (receive-pack's own; it inherits no -c), written
                // straight into the new repository's config rather than with another git process.
                await File.AppendAllTextAsync(Path.Combine(world.Origin, "config"), "[receive]\n\tautogc = false\n");
                Directory.CreateDirectory(world.Desktop);
                await world.RunAsync(world.Desktop, "init", "-b", "master");
                await world.ConfigureAsync(world.Desktop);
                File.WriteAllText(Path.Combine(world.Desktop, "README.md"), "base\n");
                await world.RunAsync(world.Desktop, "add", "README.md");
                foreach (var file in initialFiles ?? new Dictionary<string, string>())
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(world.Desktop, file.Key))!);
                    await File.WriteAllTextAsync(Path.Combine(world.Desktop, file.Key), file.Value);
                    await world.RunAsync(world.Desktop, "add", "--", file.Key);
                }
                await world.RunAsync(world.Desktop, "commit", "-m", "base");
                if (extraMasterCommit)
                {
                    File.WriteAllText(Path.Combine(world.Desktop, "second.txt"), "second\n");
                    await world.RunAsync(world.Desktop, "add", "second.txt");
                    await world.RunAsync(world.Desktop, "commit", "-m", "second");
                }
                if (withSubmodule)
                {
                    // Part of baseline B; left uninitialized (clean) in the task worktree until a case uses it.
                    var sub = Path.Combine(world.Root, "sub");
                    Directory.CreateDirectory(sub);
                    await world.RunAsync(sub, "init", "-b", "master");
                    await world.ConfigureAsync(sub);
                    File.WriteAllText(Path.Combine(sub, "lib.txt"), "lib\n");
                    await world.RunAsync(sub, "add", "lib.txt");
                    await world.RunAsync(sub, "commit", "-m", "lib");
                    await world.RunAsync(world.Desktop, "-c", "protocol.file.allow=always",
                        "submodule", "add", sub.Replace('\\', '/'), "sub");
                    await world.RunAsync(world.Desktop, "commit", "-m", "submodule");
                }
                await world.RunAsync(world.Desktop, "remote", "add", "origin", world.Origin);
                await world.RunAsync(world.Desktop, "push", "origin", "master");
            }
            if (!cloned) await world.RunAsync(world.Desktop, "worktree", "add", "-b", world.Branch, world.Worktree, "master");

            // The dispatcher's own capture, before remote preparation pushes the branch.
            var progress = new TaskProgressGit(world.Leases);
            var repo = await progress.CanonicalDirectoryAsync(world.Desktop, CancellationToken.None);
            var common = await progress.CommonDirectoryAsync(repo, CancellationToken.None);
            var worktree = await progress.CanonicalDirectoryAsync(world.Worktree, CancellationToken.None);
            var head = await progress.RevParseCommitAsync(worktree, "HEAD", CancellationToken.None);
            world.Baseline = head.Sha!;
            var remote = await progress.ObserveExactRefAsync(repo, world.FullRef, null, world.TaskId, CancellationToken.None);
            remote.EndpointFingerprint.ShouldNotBeNull();
            world._snapshot = new ProgressBaselineSnapshot(1, DateTime.UtcNow, DateTime.UtcNow,
                new ProgressSourceBaseline(repo, common, world.TaskId, worktree, world.FullRef, world.Baseline,
                    new ProgressRemoteBaseline(remote.State, remote.Sha, remote.EndpointFingerprint, remote.Reason)),
                null);
            world.Task = new AgentTask
            {
                Id = world.TaskId,
                Workspace = WorkspaceMode.Worktree,
                Role = AgentTaskRole.Code,
                RunnerId = "server2",
                RepoPath = repo,
                WorkingDirectory = repo,
                WorktreePath = worktree,
                WorktreeBranch = world.Branch,
                WorktreeBaseSha = world.Baseline,
                RemoteWorktreePath = "/work/worktrees/task-" + world.TaskId.ToString("N")[..8],
                ProgressBaselineJson = TaskProgressJson.SerializeBaseline(world._snapshot),
            };

            if (pushBranch)
            {
                // The same remote branch as "git push origin <branch>", pushed in process (LibGit2Sharp's local transport)
                // instead of git, sh and receive-pack; as DesktopLegacyWorld pushes its setup branches.
                using var desktop = new LibGit2Sharp.Repository(world.Desktop);
                desktop.Network.Push(desktop.Network.Remotes["origin"], world.FullRef + ":" + world.FullRef, new LibGit2Sharp.PushOptions
                {
                    OnPushStatusError = e => throw new InvalidOperationException("setup push refused: " + e.Reference + ": " + e.Message),
                });
            }
            world.Git.Clear();
            return world;
        }

        public RemoteWorkspaceService Service(
            TimeProvider? clock = null, IWorkspaceReservationJournal? reservations = null, Action? leaseBusy = null,
            IRunnerMirrorPublisher? publisher = null, TaskWorkspaceContextResolver? workspaceContexts = null) =>
            new(new UnusedDirectory(), Git, NullLogger<RemoteWorkspaceService>.Instance, Git, Leases, reservations,
                mirrorPublisher: publisher, workspaceContexts: workspaceContexts)
            {
                Clock = clock ?? TimeProvider.System,
                LeaseBusyObserved = leaseBusy,
            };

        public AgentTask TaskWith(Action<AgentTask> shape)
        {
            var copy = Clone(Task);
            shape(copy);
            return copy;
        }

        public AgentTask TaskWithBaseline(Func<ProgressBaselineSnapshot, ProgressBaselineSnapshot> shape) =>
            TaskWith(t => t.ProgressBaselineJson = TaskProgressJson.SerializeBaseline(shape(_snapshot)));

        /// <summary>Commit and push on the runner clone only. Returns the pushed commit.</summary>
        public async Task<string> RunnerPushAsync(string file, string content)
        {
            await EnsureRunnerAsync();
            File.WriteAllText(Path.Combine(Runner, file), content);
            // Setup, not the code under test: libgit2 stages, commits and pushes (to a local bare origin with no hooks)
            // instead of five git processes plus receive-pack.
            using var repo = new LibGit2Sharp.Repository(Runner);
            LibGit2Sharp.Commands.Stage(repo, file);
            var commit = repo.Commit("runner " + file, RunnerIdentity, RunnerIdentity, new LibGit2Sharp.CommitOptions());
            repo.Network.Push(repo.Network.Remotes["origin"], "HEAD:refs/heads/" + Branch,
                new LibGit2Sharp.PushOptions { OnPushStatusError = e => throw new InvalidOperationException("runner push refused: " + e.Message) });
            return commit.Sha;
        }

        private static LibGit2Sharp.Signature RunnerIdentity =>
            new("CARD-0657 test", "c657@example.invalid", DateTimeOffset.Now);

        /// <summary>Another task's branch on the same origin, descending from B.</summary>
        public async Task<string> PublishForeignBranchAsync(string branch, string file)
        {
            await EnsureRunnerAsync();
            await RunAsync(Runner, "checkout", "-b", branch, "origin/master");
            File.WriteAllText(Path.Combine(Runner, file), "foreign");
            await RunAsync(Runner, "add", file);
            await RunAsync(Runner, "commit", "-m", "foreign " + file);
            await RunAsync(Runner, "push", "origin", "HEAD:refs/heads/" + branch);
            var sha = await RunAsync(Runner, "rev-parse", "HEAD");
            await RunAsync(Runner, "checkout", Branch);
            return sha;
        }

        public async Task<string> DesktopCommitAsync(string file, string content)
        {
            File.WriteAllText(Path.Combine(Worktree, file), content);
            await RunAsync(Worktree, "add", file);
            await RunAsync(Worktree, "commit", "-m", "desktop " + file);
            return await RunAsync(Worktree, "rev-parse", "HEAD");
        }

        public async Task<string> InitForeignRepositoryAsync()
        {
            var foreign = Path.Combine(Root, "foreign");
            Directory.CreateDirectory(foreign);
            await RunAsync(foreign, "init", "-b", "master");
            return await RunAsync(foreign, "rev-parse", "--path-format=absolute", "--git-common-dir");
        }

        /// <summary>A second bare repository carrying the same branch plus a commit.</summary>
        public async Task<string> CloneOriginElsewhereAsync()
        {
            var elsewhere = Path.Combine(Root, "elsewhere-" + Guid.NewGuid().ToString("N")[..6] + ".git");
            await RunAsync(Root, "clone", "--bare", "-c", "receive.autogc=false", Origin, elsewhere);
            return elsewhere;
        }

        public async Task<string> HeadAsync() => await RunAsync(Worktree, "rev-parse", "HEAD");

        public async Task<string?> SymbolicHeadAsync()
        {
            var result = await ExecAsync(Worktree, ["symbolic-ref", "-q", "HEAD"]);
            return result.Succeeded ? result.Output.Trim() : null;
        }

        public async Task<string> RevParseAsync(string revision) => await RunAsync(Desktop, "rev-parse", revision);

        public async Task<bool> HasObjectAsync(string sha) =>
            (await ExecAsync(Desktop, ["cat-file", "-e", sha + "^{commit}"])).Succeeded;

        public async Task<string> StatusAsync() =>
            await RunAsync(Worktree, "status", "--porcelain=v1", "--untracked-files=all", "--ignore-submodules=none");

        /// <summary>Every worktree file's bytes, keyed by relative path (the .git link excluded).</summary>
        public string SnapshotWorktree() => string.Join("\n",
            Directory.EnumerateFiles(Worktree, "*", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(Worktree, p))
                .Where(p => p != ".git")
                .OrderBy(p => p, StringComparer.Ordinal)
                .Select(p => p + "=" + Convert.ToHexString(File.ReadAllBytes(Path.Combine(Worktree, p)))));

        public async Task<string> RunAsync(string directory, params string[] arguments)
        {
            var result = await ExecAsync(directory, arguments);
            result.ExitCode.ShouldBe(0, "git " + string.Join(' ', arguments));
            return result.Output.Trim();
        }

        public async Task<int> TryRunAsync(string directory, params string[] arguments) =>
            (await ExecAsync(directory, arguments)).ExitCode;

        private static async Task<LandingGitResult> ExecAsync(string directory, IReadOnlyList<string> arguments)
        {
            // A read the land answers in process (rev-parse, for-each-ref, cat-file -e, ...) is answered the same way
            // here: libgit2 instead of a git process, falling back to git for any shape it does not answer.
            if (Antiphon.GitInProcess.InProcessGitReads.TryAnswer(directory, arguments) is { } answered)
                return answered;
            var start = new System.Diagnostics.ProcessStartInfo("git")
            {
                WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            start.Environment["GIT_TERMINAL_PROMPT"] = "0";
            // A world's own commit, merge or fetch is setup, not the code under test: no auto-maintenance child after
            // it (as ScratchGitRepo.GitInAsync). Only this command line carries it, and the hooks and child gits it
            // starts (GIT_CONFIG_PARAMETERS); no world hook reads it.
            var verb = 0;
            while (verb + 1 < arguments.Count && arguments[verb] is "-c" or "-C") verb += 2;
            if (verb < arguments.Count && arguments[verb] is "commit" or "merge" or "cherry-pick" or "revert" or "am" or "rebase" or "fetch" or "pull")
            {
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add("maintenance.auto=false");
            }
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = System.Diagnostics.Process.Start(start)
                ?? throw new IOException("git_start_failed");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                await process.WaitForExitAsync(budget.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
                await System.Threading.Tasks.Task.WhenAll(output, error);
                throw new TimeoutException("git " + string.Join(' ', arguments));
            }
            await System.Threading.Tasks.Task.WhenAll(output, error);
            return new LandingGitResult(process.ExitCode, await output, process.ExitCode == 0 ? "" : await error);
        }

        /// <summary>
        /// The plain base tree (origin.git, desktop with the base commit pushed to master, and the task worktree "wt" on
        /// the owned branch) cloned from a per-process GitTreeTemplate whose token is the task id's first 8 hex digits
        /// (the branch carries it), instead of ~13 git processes per world. False (and the root emptied) when the
        /// template is refused, so the caller builds it with git.
        /// </summary>
        private async Task<bool> CloneBaseAsync(IReadOnlyDictionary<string, string>? initialFiles)
        {
            try
            {
                var prefix = _cardBranch ? "feat/card-1213-code-" : "feat/card-task-";
                // One template per distinct set of initial files (committed in the base commit), keyed by their hash.
                var files = initialFiles is { Count: > 0 } ? initialFiles : null;
                var key = "c657-sync-world" + (_cardBranch ? "-card" : "") + (files is null ? "" : "-files-" + FilesKey(files));
                var template = await GitTreeTemplate.BuildOnceAsync(key, ["task"],
                    async (root, tokens) => { await BuildBaseAsync(root, prefix + tokens["task"], files); return new Dictionary<string, string>(); },
                    tokenLength: 8);
                template.CloneTo(Root, new Dictionary<string, string> { ["task"] = TaskId.ToString("N")[..8] });
                return true;
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or NotSupportedException or UnauthorizedAccessException
                or LibGit2Sharp.LibGit2SharpException or System.Text.Json.JsonException)
            {
                Console.Error.WriteLine($"sync world template not used: {ex.GetType().Name}: {ex.Message}");
                foreach (var entry in Directory.EnumerateFileSystemEntries(Root))
                {
                    if (Directory.Exists(entry)) GitTreeTemplate.DeleteTree(entry);
                    else File.Delete(entry);
                }
                return false;
            }
        }

        private static string FilesKey(IReadOnlyDictionary<string, string> files) => Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('\0',
                files.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => f.Key + '\0' + f.Value)))))[..16];

        private static async System.Threading.Tasks.Task BuildBaseAsync(string root, string branch, IReadOnlyDictionary<string, string>? files)
        {
            static async System.Threading.Tasks.Task Run(string directory, params string[] arguments)
            {
                var result = await ExecAsync(directory, arguments);
                result.ExitCode.ShouldBe(0, "git " + string.Join(' ', arguments));
            }
            var origin = Path.Combine(root, "origin.git");
            var desktop = Path.Combine(root, "desktop");
            await Run(root, "init", "--bare", "-b", "master", origin);
            await File.AppendAllTextAsync(Path.Combine(origin, "config"), "[receive]\n\tautogc = false\n");
            Directory.CreateDirectory(desktop);
            await Run(desktop, "init", "-b", "master");
            await Run(desktop, "config", "user.email", "c657@example.invalid");
            await Run(desktop, "config", "user.name", "CARD-0657 test");
            await Run(desktop, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(desktop, "README.md"), "base\n");
            await Run(desktop, "add", "README.md");
            foreach (var file in files ?? new Dictionary<string, string>())
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(desktop, file.Key))!);
                await File.WriteAllTextAsync(Path.Combine(desktop, file.Key), file.Value);
                await Run(desktop, "add", "--", file.Key);
            }
            await Run(desktop, "commit", "-m", "base");
            await Run(desktop, "remote", "add", "origin", origin);
            await Run(desktop, "push", "origin", "master");
            await Run(desktop, "worktree", "add", "-b", branch, Path.Combine(root, "wt"), "master");
        }

        private async Task ConfigureAsync(string repository)
        {
            await RunAsync(repository, "config", "user.email", "c657@example.invalid");
            await RunAsync(repository, "config", "user.name", "CARD-0657 test");
            await RunAsync(repository, "config", "commit.gpgsign", "false");
        }

        public async Task EnsureRunnerAsync()
        {
            if (_runnerCloned) return;
            // libgit2 clones the local bare origin and writes the identity: one in-process step instead of four git
            // processes plus upload-pack.
            LibGit2Sharp.Repository.Clone(Origin, Runner, new LibGit2Sharp.CloneOptions { BranchName = Branch });
            using (var repo = new LibGit2Sharp.Repository(Runner))
            {
                repo.Config.Set("user.email", "c657@example.invalid", LibGit2Sharp.ConfigurationLevel.Local);
                repo.Config.Set("user.name", "CARD-0657 test", LibGit2Sharp.ConfigurationLevel.Local);
                repo.Config.Set("commit.gpgsign", false, LibGit2Sharp.ConfigurationLevel.Local);
            }
            await System.Threading.Tasks.Task.CompletedTask;
            _runnerCloned = true;
        }

        private static AgentTask Clone(AgentTask task) => new()
        {
            Id = task.Id, Workspace = task.Workspace, Role = task.Role, RunnerId = task.RunnerId,
            RepoPath = task.RepoPath, WorkingDirectory = task.WorkingDirectory, WorktreePath = task.WorktreePath,
            WorktreeBranch = task.WorktreeBranch, WorktreeBaseSha = task.WorktreeBaseSha,
            RemoteWorktreePath = task.RemoteWorktreePath, ProgressBaselineJson = task.ProgressBaselineJson,
            SourceLandingOperationId = task.SourceLandingOperationId,
        };

        public ValueTask DisposeAsync()
        {
            DeleteTree(Root);
            return ValueTask.CompletedTask;
        }

        public static void DeleteTree(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// The production Git I/O with a command trace and three controlled faults: a block that only
    /// ends on cancellation, and one failed command right after a successful merge.
    /// </summary>
    internal sealed class RecordingGit(IRepositoryMutationLease? leases) : TaskProgressGit(leases)
    {
        private readonly ConcurrentQueue<string> _commands = new();
        private readonly ConcurrentQueue<string> _directories = new();
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _inFlight;
        private int _blocked;
        private bool _merged;

        public IReadOnlyList<string> Commands => _commands.ToArray();
        public IReadOnlyList<string> WorkingDirectories => _directories.ToArray();
        public Func<string, IReadOnlyList<string>, CancellationToken, Task>? BeforeCommandAsync { get; set; }
        public Func<IReadOnlyList<string>, LandingGitResult?>? FailCommand { get; set; }
        public int InFlight => Volatile.Read(ref _inFlight);
        public int Blocked => Volatile.Read(ref _blocked);
        public Func<IReadOnlyList<string>, bool>? BlockOn { get; set; }
        public Action? OnBlocked { get; set; }
        public bool FailFirstAfterMerge { get; set; }

        /// <summary>Completes when the sync has reached, and is held in, the blocked command.</summary>
        public System.Threading.Tasks.Task Entered => _entered.Task;

        /// <summary>Lets the held command run for real.</summary>
        public void OpenGate() => _gate.TrySetResult();

        public void Clear()
        {
            while (_commands.TryDequeue(out _)) { }
            while (_directories.TryDequeue(out _)) { }
            _merged = false;
        }

        public override async Task<LandingGitResult> RunAsync(string repository, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            _commands.Enqueue(string.Join(' ', arguments));
            _directories.Enqueue(repository);
            Interlocked.Increment(ref _inFlight);
            try
            {
                if (BeforeCommandAsync is not null) await BeforeCommandAsync(repository, arguments, ct);
                if (FailCommand?.Invoke(arguments) is { } failed) return failed;
                if (BlockOn?.Invoke(arguments) == true)
                {
                    Interlocked.Increment(ref _blocked);
                    _entered.TrySetResult();
                    OnBlocked?.Invoke();
                    // Held until the gate opens or the token ends. Bounded so a sync that ignores its
                    // own deadline fails this test instead of hanging it.
                    var bound = System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(10), ct);
                    if (await System.Threading.Tasks.Task.WhenAny(_gate.Task, bound) == bound)
                    {
                        await bound;
                        return new LandingGitResult(1, "", "blocked_without_cancellation");
                    }
                }

                if (FailFirstAfterMerge && _merged)
                {
                    _merged = false;
                    FailFirstAfterMerge = false;
                    return new LandingGitResult(128, "", "git_exit_128");
                }

                var result = await base.RunAsync(repository, arguments, ct);
                if (result.Succeeded && arguments.Contains("merge") && arguments.Contains("--ff-only"))
                    _merged = true;
                return result;
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }
    }

    internal sealed class LocalMirrorPublisher(SyncWorld world) : IRunnerMirrorPublisher
    {
        public int Calls { get; private set; }
        public Func<System.Threading.Tasks.Task>? BeforePush { get; init; }

        public async Task<PhoneHomeWorkspacePublishResponse?> PublishAsync(
            AgentTask task, string baselineSha, string? remoteSha, CancellationToken ct)
        {
            Calls++;
            await world.EnsureRunnerAsync();
            var tip = await world.RunAsync(world.Runner, "rev-parse", "HEAD");
            var baseAncestor = await world.TryRunAsync(world.Runner, "merge-base", "--is-ancestor", baselineSha, tip);
            var status = await world.RunAsync(world.Runner, "status", "--porcelain");
            if (baseAncestor != 0)
                return new(tip, "diverged", false, status.Length > 0, false, null);
            if (tip == (remoteSha ?? baselineSha))
                return new(tip, "equal", true, status.Length > 0, false, null);
            var forward = await world.TryRunAsync(world.Runner, "merge-base", "--is-ancestor", remoteSha ?? baselineSha, tip);
            if (forward != 0)
                return new(tip, "diverged", true, status.Length > 0, false, null);
            if (BeforePush is not null)
                await BeforePush();
            var push = await world.TryRunAsync(world.Runner, "push", "origin", world.FullRef + ":" + world.FullRef);
            return new(tip, "descends", true, status.Length > 0, push == 0,
                push == 0 ? null : "push_rejected");
        }
    }

    /// <summary>Counts the sync's lease-busy waits; <see cref="First"/> completes on the first.</summary>
    internal sealed class LeaseBusySignal
    {
        private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _count;

        public System.Threading.Tasks.Task First => _first.Task;
        public int Count => Volatile.Read(ref _count);

        /// <summary>Completes on the first busy lease observed after this call.</summary>
        public System.Threading.Tasks.Task Next() => Volatile.Read(ref _next).Task;

        public void Observe()
        {
            Interlocked.Increment(ref _count);
            _first.TrySetResult();
            Interlocked.Exchange(ref _next, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        }
    }

    internal sealed class UnusedDirectory : ISessionRunnerDirectory
    {
        public ISessionRunnerClient Local => throw new NotSupportedException();
        public IReadOnlyList<string> KnownRunnerIds => [];
        public Guid? GetLiveStoreId(string? runnerId) => null;
        public ISessionRunnerClient Resolve(string? runnerId) => throw new NotSupportedException("the sync path resolves no runner");
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>
    /// Liveness guard only: how long the test lets a sync run after its slice is spent before
    /// calling it stuck. A sync that ignores the slice waits on the controlled clock forever.
    /// </summary>
    internal static readonly TimeSpan SliceReturnGuard = TimeSpan.FromSeconds(30);
}
