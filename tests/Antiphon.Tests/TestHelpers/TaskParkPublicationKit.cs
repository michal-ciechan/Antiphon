using Antiphon.Server.Composition;
using System.Diagnostics;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Antiphon.Tests.Application;

/// <summary>
/// A parked task with a repository, an origin and a worktree of its own, ready to publish, and the runner that answers for it.
/// The parking tests build on it, and so do the ref-only continuation and the branch delivery.
/// </summary>
internal static class TaskParkPublicationKit
{
    internal sealed class PublicationWorld : IAsyncDisposable
    {
        public BlockedTaskParkFixture Fixture { get; private set; } = null!;
        public string Root { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "c1065-publication-" + Guid.NewGuid().ToString("N"));
        public string Repository => System.IO.Path.Combine(Root, "repo");
        public string Origin => System.IO.Path.Combine(Root, "origin.git");
        public string LocalPath => System.IO.Path.Combine(Root, "worktrees", "task-" + Fixture.TaskId.ToString("N")[..8]);
        public string Path { get; private set; } = "";
        public string Baseline { get; private set; } = "";
        private bool _cardBranch;
        public string Branch => (_cardBranch ? "feat/card-1213-code-" : "feat/card-task-") + Fixture.TaskId.ToString("N")[..8];
        public string FullRef => "refs/heads/" + Branch;
        public Guid ParkId { get; private set; }
        public ProgressSourceBaseline Source { get; private set; } = null!;
        public ParkGit Git { get; } = new();
        public RepositoryMutationLease Leases { get; private set; } = null!;
        public ParkDirectory Directory { get; private set; } = null!;
        internal ISessionRunnerDirectory? RemoteDirectoryOverride { get; set; }
        public Func<TaskParkPublicationEvidence, Task>? BeforeReceiptSave { get; set; }
        public IWorkspaceReservationJournal Reservations { get; private set; } = null!;
        public WorkspaceReservationKey Key => WorkspaceReservationKey.For(LocalPath, FullRef, Repository);

        public static async Task<PublicationWorld> CreateAsync(WorkspaceMode mode = WorkspaceMode.Worktree, bool remote = false,
            bool sourceLanding = false, bool cardBranch = false, bool refOnly = false)
        {
            var w = new PublicationWorld { _cardBranch = cardBranch };
            try
            {
                System.IO.Directory.CreateDirectory(w.Root);
                w.Fixture = await BlockedTaskParkFixture.CreateAsync(sourceLanding: sourceLanding);
                w.Fixture.Options.Enabled = true;
                w.Leases = new(w.Git);
                w.Reservations = new WorkspaceReservationJournal(w.Fixture.Services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
                w.Baseline = await w.SourceTreeAsync(remote);
                w.Path = w.LocalPath;
                var common = await w.Git.CommonDirectoryAsync(w.Repository, default);
                w.Source = new(w.Repository, common, w.Fixture.TaskId, w.LocalPath, w.FullRef, w.Baseline,
                    new(ProgressRemoteState.Missing, EndpointFingerprint: BlockedTaskParkingService.Digest(w.Origin)));
                RunnerWorkspaceParkService? runtime = null;
                if (remote)
                {
                    var repo = System.IO.Path.Combine(w.Root, "runner-repo");
                    var allowed = System.IO.Path.Combine(w.Root, "remote");
                    w.Path = System.IO.Path.Combine(allowed, "worktrees", "task-" + w.Fixture.TaskId.ToString("N")[..8]);
                    // The real starter keeps the runner's in-process reads on (a lambda turns them off).
                    runtime = new(new RunnerWorkspaceService(repo, allowed, w.Origin, Process.Start)
                    {
                        GitEnvironmentForTest = ParkGit.IsolatedEnvironment,
                    });
                }
                await using (var db = w.Fixture.Db())
                {
                    var task = await db.AgentTasks.SingleAsync(t => t.Id == w.Fixture.TaskId);
                    task.Workspace = mode;
                    task.Role = AgentTaskRole.Code;
                    task.WorktreePath = w.LocalPath;
                    task.WorkingDirectory = w.Repository;
                    task.RepoPath = w.Repository;
                    task.WorktreeBaseSha = w.Baseline;
                    task.WorktreeBranch = w.Branch;
                    task.RemoteWorktreePath = remote ? w.Path : null;
                    task.ProgressBaselineJson = TaskProgressJson.SerializeBaseline(new(1, DateTime.UtcNow, DateTime.UtcNow, w.Source, null));
                    var session = await db.AgentSessions.SingleAsync(s => s.Id == w.Fixture.SessionId);
                    session.Cwd = w.Path;
                    session.RunnerCwd = w.Path;
                    w.Directory = new(new ParkClient(runtime), remote
                        ? new SessionRunnerOwner(task.RunnerId!, session.RunnerStoreId!.Value, w.Path) : null);
                    await db.SaveChangesAsync();
                    if (refOnly) await RefOnlyWorkspaceTestSetup.RecordAsync(db, task, w.Git, w.Root);
                }
                if (refOnly) await w.GitTextAsync(w.Repository, "worktree", "remove", w.LocalPath);
                w.ParkId = (await w.Fixture.RegisterAsync()).ShouldNotBeNull();
                w.Git.Commands.Clear();
                return w;
            }
            catch { await w.DisposeAsync(); throw; }
        }

        internal TaskParkPublicationService Service(AppDbContext db) => new(
            new TaskParkPublicationPersistence(db, TimeProvider.System, Options.Create(Fixture.Options)),
            new EfUnitOfWork(db), new EfRowLocks(db), new(Git, Leases), RemoteDirectoryOverride ?? Directory,
            Reservations, TimeProvider.System, Options.Create(Fixture.Options))
            { BeforeReceiptSaveAsync = BeforeReceiptSave is null ? null : (proof, _) => BeforeReceiptSave(proof) };
        public async Task RestartAsync()
        {
            await Fixture.RestartAsync();
            Reservations = new WorkspaceReservationJournal(Fixture.Services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
        }
        public async Task<TaskParkPublicationResult> PrepareAsync()
        { await using var db = Fixture.Db(); return await Service(db).PrepareAsync(ParkId, default); }
        public async Task<TaskParkPublicationResult> VerifyAsync()
        { await using var db = Fixture.Db(); return await Service(db).VerifyAsync(ParkId, default); }
        public async Task<bool> AcceptAsync(TaskParkPublicationEvidence proof)
        { await using var db = Fixture.Db(); return await Service(db).AcceptAsync(ParkId, proof, default); }
        public async Task<AgentTaskPark> RowAsync()
        { await using var db = Fixture.Db(); return await db.AgentTaskParks.SingleAsync(p => p.Id == ParkId); }
        public async Task EpisodeAsync()
        { await Fixture.NextEpisodeAsync(true); ParkId = (await Fixture.RegisterAsync()).ShouldNotBeNull(); }
        public async Task ChangeTaskAsync(Action<AgentTask> change)
        { await using var db = Fixture.Db(); change(await db.AgentTasks.SingleAsync(t => t.Id == Fixture.TaskId)); await db.SaveChangesAsync(); }
        private static readonly LibGit2Sharp.Identity FixtureIdentity = new("CARD-1065 test", "test@example.invalid");
        /// <summary>A truthful WIP commit in <see cref="Path"/>, made in process (LibGit2Sharp) with the
        /// fixture identity ConfigureAsync gives git: the same commit as git add plus git commit, without three git processes (as
        /// DesktopLegacyWorld.CommitAsync). The code under test still reads and pushes it with git.</summary>
        public async Task<string> CommitAsync(string file)
        {
            await File.WriteAllTextAsync(System.IO.Path.Combine(Path, file), file);
            using var repo = new LibGit2Sharp.Repository(Path);
            LibGit2Sharp.Commands.Stage(repo, file);
            var signature = new LibGit2Sharp.Signature(FixtureIdentity, DateTimeOffset.Now);
            return repo.Commit("truthful WIP " + file, signature, signature, new LibGit2Sharp.CommitOptions()).Sha;
        }
        public Task<string> PushAsync() => GitTextAsync(Path, "push", "origin", "HEAD:" + FullRef);
        public async Task<string> RemoteShaAsync() => (await GitTextAsync(Path, "ls-remote", "--refs", Origin, FullRef)).Split('\t')[0];
        public async Task<string> GitTextAsync(string path, params string[] args)
        {
            var result = await Git.RunAsync(path, args, default);
            result.ExitCode.ShouldBe(0, result.Diagnostic);
            return result.Output.Trim();
        }
        /// <summary>The origin, desktop repository and owned worktree (plus, for <paramref name="remote"/>, the runner
        /// clone and its worktree) under <see cref="Root"/>. Cloned from a per-process GitTreeTemplate whose token is
        /// the task id's first 8 hex digits (the branch and worktree names carry it) instead of 15-22 git processes
        /// per world; built with git when templates are off or the template is refused. Returns the baseline.</summary>
        private async Task<string> SourceTreeAsync(bool remote)
        {
            var token = Fixture.TaskId.ToString("N")[..8];
            if (GitTreeTemplate.Enabled)
            {
                try
                {
                    var template = await GitTreeTemplate.BuildOnceAsync("c1065-publication-source"
                        + (remote ? "-remote" : "") + (_cardBranch ? "-card" : ""), ["task"],
                        async (templateRoot, tokens) => new() { ["sha"] = await BuildSourceTreeAsync(templateRoot, tokens["task"], remote) },
                        tokenLength: 8);
                    var clone = template.CloneTo(Root, new Dictionary<string, string> { ["task"] = token });
                    return clone.Map(template.Values["sha"]);
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or NotSupportedException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"publication source template not used: {ex.GetType().Name}: {ex.Message}");
                    foreach (var entry in System.IO.Directory.EnumerateFileSystemEntries(Root))
                    {
                        if (System.IO.Directory.Exists(entry)) GitTreeTemplate.DeleteTree(entry);
                        else File.Delete(entry);
                    }
                }
            }
            return await BuildSourceTreeAsync(Root, token, remote);
        }

        private async Task<string> BuildSourceTreeAsync(string root, string token, bool remote)
        {
            var origin = System.IO.Path.Combine(root, "origin.git");
            var repository = System.IO.Path.Combine(root, "repo");
            var branch = (_cardBranch ? "feat/card-1213-code-" : "feat/card-task-") + token;
            await GitTextAsync(root, "init", "--bare", "-b", "master", origin);
            await GitTextAsync(root, "init", "-b", "master", repository);
            await ConfigureAsync(repository);
            await ParkGit.PinStatusConfigAsync(root, repository, GitTextAsync);
            await File.WriteAllTextAsync(System.IO.Path.Combine(repository, "base.txt"), "base source");
            await GitTextAsync(repository, "add", "base.txt");
            await GitTextAsync(repository, "commit", "-m", "base");
            await GitTextAsync(repository, "remote", "add", "origin", origin);
            await GitTextAsync(repository, "push", "origin", "master");
            var baseline = await GitTextAsync(repository, "rev-parse", "HEAD");
            await GitTextAsync(repository, "worktree", "add", "-b", branch,
                System.IO.Path.Combine(root, "worktrees", "task-" + token), baseline);
            if (remote)
            {
                var runnerRepo = System.IO.Path.Combine(root, "runner-repo");
                await GitTextAsync(root, "clone", origin, runnerRepo);
                await ConfigureAsync(runnerRepo);
                await ParkGit.PinStatusConfigAsync(root, runnerRepo, GitTextAsync);
                await GitTextAsync(runnerRepo, "worktree", "add", "-b", branch,
                    System.IO.Path.Combine(root, "remote", "worktrees", "task-" + token), baseline);
            }
            return baseline;
        }

        private async Task ConfigureAsync(string path)
        {
            await GitTextAsync(path, "config", "user.name", "CARD-1065 test");
            await GitTextAsync(path, "config", "user.email", "test@example.invalid");
            await GitTextAsync(path, "config", "commit.gpgsign", "false");
        }
        public async ValueTask DisposeAsync()
        {
            if (Fixture is not null) await Fixture.DisposeAsync();
            RunnerSyncKit.SyncWorld.DeleteTree(Root);
        }
    }

    internal sealed class ParkDirectory(ParkClient client, SessionRunnerOwner? owner) : ISessionRunnerDirectory
    {
        public SessionRunnerOwner? Owner { get; set; } = owner;
        public bool IdentityCapability { get; set; } = true;
        public List<string?> Resolved { get; } = [];
        public ParkClient Client => client;
        public ISessionRunnerClient Local => client;
        public IReadOnlyList<string> KnownRunnerIds => owner is null ? [] : [owner.RunnerId];
        public ISessionRunnerClient Resolve(string? runnerId) { Resolved.Add(runnerId); return client; }
        public Guid? GetLiveStoreId(string? runnerId) => owner?.RunnerStoreId;
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => Task.FromResult(owner);
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) => Task.FromResult<SessionRunnerBinding>(
            Owner is null ? SessionRunnerBinding.Local.Instance : new SessionRunnerBinding.Remote(Owner));
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerDescriptor?> DescribeAsync(string? runnerId, CancellationToken ct) => Task.FromResult<RunnerDescriptor?>(new(
            runnerId!, "fixture", null, null, true, true, false, null,
            new("fixture", "fixture", "fixture", false, Features: IdentityCapability
                ? [RunnerCapabilityFeatures.WorkspaceParkV1, RunnerCapabilityFeatures.TerminalSeatReleaseV1, RunnerCapabilityFeatures.WorkspaceRepositoryIdentityV1]
                : [RunnerCapabilityFeatures.WorkspaceParkV1, RunnerCapabilityFeatures.TerminalSeatReleaseV1])));
    }

    internal sealed class ParkClient(RunnerWorkspaceParkService? runtime) : ISessionRunnerClient
    {
        public int Calls { get; private set; }
        public Func<WorkspaceParkCommand, WorkspaceParkResult>? Replace { get; set; }
        public List<WorkspaceRepositoryIdentityRequest> IdentityCalls { get; } = [];
        public Func<WorkspaceRepositoryIdentityResult, Task<WorkspaceRepositoryIdentityResult>>? AfterIdentity { get; set; }
        public Func<WorkspaceParkCommand, Task>? BeforePublication { get; set; }
        public async Task<WorkspaceRepositoryIdentityResult> ReadWorkspaceRepositoryIdentityAsync(WorkspaceRepositoryIdentityRequest request, CancellationToken ct)
        {
            IdentityCalls.Add(request);
            var result = await runtime!.ReadIdentityAsync(request, request.Path, ct);
            return AfterIdentity is null ? result : await AfterIdentity(result);
        }
        public IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct) => throw new NotSupportedException();
        public async Task<WorkspaceParkResult> ParkWorkspaceAsync(WorkspaceParkCommand request, CancellationToken ct)
        {
            Calls++;
            if (BeforePublication is not null) await BeforePublication(request);
            if (Replace is not null) return Replace(request);
            return request.Prepare is { } prepare ? await runtime!.PrepareAsync(prepare, ct) : await runtime!.VerifyAsync(request.Verify!, ct);
        }
        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) => throw new NotSupportedException();
        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException("S4 must never stop a seat");

        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
    }
}
