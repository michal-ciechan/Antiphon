using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Git;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// Settings, rows and recording seams for the deletion of a published source branch (CARD-0824 S2), shared by the real-land
/// cases, the unit cases and the delivery to a runner.
/// </summary>
internal static class PublishedBranchDeletionKit
{
    internal static readonly DateTime Start = new(2026, 11, 3, 9, 0, 0, DateTimeKind.Utc);

    internal static LandingSettings Enabled(DateTime? cutoff) => new()
    {
        DeleteSourceBranchAfterPublication = true,
        SourceBranchDeleteDelayMinutes = 1440,
        SourceBranchDeletionAfterUtc = cutoff is { } c ? new DateTimeOffset(c, TimeSpan.Zero) : null,
        MaxSourceBranchDeletionsPerRun = 25,
    };

    internal static string Sha(char c) => new(c, 40);

    internal static AgentTask Task_(Guid id, string branch, AgentTaskStatus status) => new()
    {
        Id = id, RootTaskId = id, Title = "C0824 S2 fixture", Goal = "fixture",
        Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
        WorkingDirectory = "/c0824/repo", RepoPath = "/c0824/repo", WorktreePath = "/c0824/trees/" + id.ToString("N")[..8],
        WorktreeBranch = branch, MergeTargetRef = "master", Status = status, ReplyTo = AgentTaskReplyTo.None,
        CreatedAt = Start.AddDays(-30), CompletedAt = status is AgentTaskStatus.Succeeded ? Start.AddDays(-29) : null,
    };

    /// <summary>A synthetic schema-3 row that passes <see cref="AgentTaskLandingState.HasPublication"/>.</summary>
    internal static class PublishedLandingRow
    {
        public static AgentTaskLanding Build(Guid taskId, string branch, DateTime confirmed)
        {
            var id = Guid.NewGuid();
            var source = Sha('a');
            var rebased = Sha('b');
            var op = new AgentTaskLanding
            {
                Id = id, TaskId = taskId, SchemaVersion = 3, Active = true, Phase = LandPhase.Complete,
                Publication = LandPublicationOutcome.Landed, Cleanup = LandCleanupStatus.Complete,
                CreatedAt = confirmed.AddMinutes(-5), UpdatedAt = confirmed,
                RepositoryPath = "/c0824/repo", CommonDirectory = "/c0824/repo/.git", WorktreePath = "/c0824/trees/source",
                GitDirectory = "/c0824/repo/.git/worktrees/source", SourceFullRef = "refs/heads/" + branch,
                OriginalSourceSha = source, ReviewedSourceSha = source, SourceLocalSha = source,
                SourceRemoteSha = source, SourceRemoteFingerprint = new string('F', 64),
                RebasedSourceSha = rebased, VerifiedSourceSha = rebased, VerificationPassed = true, VerifiedAt = confirmed.AddMinutes(-2),
                SourcePinned = true, TargetPinned = true, PreparedPinned = true,
                TargetFullRef = "refs/heads/master", DestinationFullRef = "refs/heads/master", TargetBeforeSha = Sha('c'),
                LocalTargetBeforeSha = Sha('c'), LandWorktreePath = "/c0824/land/" + id.ToString("N"),
                RemoteFingerprint = new string('F', 64), ObservedRemoteTargetSha = rebased, RemoteConfirmedAt = confirmed,
                ConfirmationMethod = "push-endpoint-read-fetch-ancestry",
                RecoveryRefPrefix = $"refs/antiphon/land/{taskId:N}/{id:N}", ApprovalLandRequestId = Guid.NewGuid(),
            };
            new AgentTaskLandingState().HasPublication(op).ShouldBeTrue("synthetic row must be a confirmed publication");
            return op;
        }
    }

    internal sealed class MutableMonitor(LandingSettings value) : IOptionsMonitor<LandingSettings>
    {
        public LandingSettings Value { get; set; } = value;
        public LandingSettings CurrentValue => Value;
        public LandingSettings Get(string? name) => Value;
        public IDisposable? OnChange(Action<LandingSettings, string?> listener) => null;
    }

    internal sealed class FreeLease : IRepositoryMutationLease
    {
        public Task<RepositoryLease?> TryAcquireAsync(string repository, RepositoryLeaseOwnerTag owner, CancellationToken ct) =>
            Task.FromResult<RepositoryLease?>(new Held());
        public bool Owns(RepositoryLease lease, string repository) => lease is Held;
        private sealed class Held : RepositoryLease
        {
            public override string CommonDirectory => "/c0824/repo/.git";
            public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>The V-41/V-42 runner seam: records calls (with the git command index at the call) and answers as told.</summary>
    internal sealed class RecordingRunnerBranchRefs(Func<int>? commandIndex = null) : IRunnerBranchRefs
    {
        public bool Supports { get; set; } = true;
        public RunnerBranchRefsResult Answer { get; set; } = new(RunnerBranchRefsOutcome.Deleted, null, [], []);
        /// <summary>A per-runner answer; null falls back to <see cref="Answer"/>.</summary>
        public Func<string, RunnerBranchRefsResult?>? AnswerFor { get; set; }
        /// <summary>Runs inside the runner step, before the answer (the window A-2 rechecks after).</summary>
        public Func<Task>? BeforeAnswer { get; set; }
        public Exception? Throw { get; set; }
        public int Calls { get; private set; }
        public int? CommandIndexAtCall { get; private set; }
        public List<(string RunnerId, string Branch, string Sha)> Requests { get; } = [];

        public Task<bool> SupportsAsync(string runnerId, CancellationToken ct) => Task.FromResult(Supports);

        public async Task<RunnerBranchRefsResult> DeleteAsync(string runnerId, string branch, string expectedSha, CancellationToken ct)
        {
            Calls++;
            CommandIndexAtCall ??= commandIndex?.Invoke();
            Requests.Add((runnerId, branch, expectedSha));
            if (BeforeAnswer is { } before) await before();
            if (Throw is not null) throw Throw;
            return AnswerFor?.Invoke(runnerId) ?? Answer;
        }
    }

    /// <summary>
    /// V-47's git: every recheck answers the expected SHA until the ref is deleted (or the <see cref="Moved"/> SHA), and
    /// every target contains it unless <see cref="ContainmentReason"/> makes the read fail.
    /// </summary>
    internal sealed class RecordingLandingGit : LandingGit
    {
        public HashSet<string> Deleted { get; } = [];
        public List<string> Touched { get; } = [];
        public Action? OnDelete { get; set; }
        /// <summary>Source refs whose origin tip has moved to the given SHA.</summary>
        public Dictionary<string, string> Moved { get; } = [];
        /// <summary>Non-null: the containment read fails with this reason (unknown, not "not contained").</summary>
        public string? ContainmentReason { get; set; }
        public int ContainmentReads { get; private set; }

        public override Task<LandingSourceRecheck> RecheckSourceRemoteAsync(string repository, string sourceFullRef,
            string expectedSha, string expectedFingerprint, CancellationToken ct)
        {
            Touched.Add(sourceFullRef);
            if (Moved.TryGetValue(sourceFullRef, out var moved))
                return Task.FromResult(new LandingSourceRecheck(moved, expectedFingerprint, null));
            return Task.FromResult(Deleted.Contains(sourceFullRef)
                ? new LandingSourceRecheck(null, expectedFingerprint, "source_remote_missing")
                : new LandingSourceRecheck(expectedSha, expectedFingerprint, null));
        }

        public override Task<LandingRemoteObservation> ConfirmTargetContainsAsync(string repository, string targetFullRef,
            string sha, string expectedFingerprint, CancellationToken ct)
        {
            ContainmentReads++;
            return Task.FromResult(ContainmentReason is { } reason
                ? new LandingRemoteObservation(null, false, reason)
                : new LandingRemoteObservation(Sha('d'), true, null));
        }

        public override Task<LandingGitResult> DeleteSourceBranchAsync(string repository, string sourceFullRef,
            string expectedRemoteSha, string expectedFingerprint, CancellationToken ct)
        {
            Touched.Add(sourceFullRef);
            Deleted.Add(sourceFullRef);
            OnDelete?.Invoke();
            return Task.FromResult(new LandingGitResult(0, "", ""));
        }

        public override Task<LandingGitResult> DeleteTrackingRefAsync(string repository, string sourceFullRef,
            string expectedSha, CancellationToken ct) => Task.FromResult(new LandingGitResult(0, "", ""));
    }
}
