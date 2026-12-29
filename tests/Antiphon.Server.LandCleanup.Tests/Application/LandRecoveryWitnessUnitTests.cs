using Antiphon.GitApi;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="LandRecoveryWitnessFinder"/> over an in-memory <see cref="ILandRecoveryWitnessStore"/> and a scripted
/// git (CARD-1729 Phase 9): which earlier requests witness an interrupted adoption, the process and pin checks, and
/// the ambiguity rule. Phase9LandRecoveryWitnessStoreTests covers the candidate query on PostgreSQL.
/// </summary>
[Category("Unit")]
public sealed class LandRecoveryWitnessUnitTests
{
    private static readonly string Repository = Path.Combine(Path.GetTempPath(), "c1729-witness", "repo");
    private static readonly string Worktree = Path.Combine(Path.GetTempPath(), "c1729-witness", "tree");
    private static readonly string Common = Path.Combine(Repository, ".git");
    private const string Expected = "1111111111111111111111111111111111111111";
    private const string LocalBefore = "2222222222222222222222222222222222222222";
    private const string Fingerprint = "fp-1";
    private const string SourceRef = "refs/heads/feat/witness";

    [Test]
    public async Task No_candidate_is_no_witness_and_the_store_is_asked_for_the_same_task_and_sha()
    {
        var world = new World();

        (await world.FindAsync()).ShouldBeNull();

        world.Store.Asked.ShouldBe([(world.Current.TaskId, world.Current.Id, Expected)]);
    }

    [Test]
    public async Task A_matching_interrupted_adoption_with_both_pins_is_the_witness()
    {
        var world = new World();
        var old = world.Candidate();

        (await world.FindAsync()).ShouldBe(new LandRecoveryWitness(old.Id, LocalBefore));
    }

    [Test]
    [Arguments("fingerprint")]
    [Arguments("adopted")]
    [Arguments("operation")]
    [Arguments("worktree")]
    [Arguments("common")]
    [Arguments("pin")]
    public async Task A_candidate_that_differs_in_any_proof_is_skipped(string difference)
    {
        var world = new World();
        var old = world.Candidate();
        switch (difference)
        {
            case "fingerprint": old.RecoverySourceFingerprint = "fp-other"; break;
            case "adopted": old.RecoveryAdoptedAt = DateTime.UtcNow; break;
            case "operation": old.SourceAdvanceChildOperation = "source-fast-forward"; break;
            case "worktree": old.WorktreePathSnapshot = Worktree + "-other"; break;
            case "common": world.Git.Common = Common + "-other"; break;
            case "pin": world.Git.Pins.Remove($"refs/antiphon/land/{old.TaskId:N}/{old.Id:N}/adopt/source"); break;
        }

        (await world.FindAsync()).ShouldBeNull();
    }

    [Test]
    [Arguments(true, null)]
    [Arguments(false, true)]
    [Arguments(false, null)]
    public async Task A_half_recorded_or_possibly_live_child_requires_inspection(bool halfRecorded, bool? alive)
    {
        var world = new World();
        var old = world.Candidate();
        old.SourceAdvanceChildProcessId = 42;
        old.SourceAdvanceChildStartTicks = halfRecorded ? null : 99;
        world.Git.Alive = alive;

        (await world.FindAsync()).ShouldBe(new LandRecoveryWitness(old.Id, LocalBefore, "interrupted_process_requires_inspection"));
    }

    [Test]
    public async Task A_dead_child_still_needs_both_pins()
    {
        var world = new World();
        var old = world.Candidate();
        old.SourceAdvanceChildProcessId = 42;
        old.SourceAdvanceChildStartTicks = 99;
        world.Git.Alive = false;

        (await world.FindAsync()).ShouldBe(new LandRecoveryWitness(old.Id, LocalBefore));
    }

    [Test]
    public async Task Two_witnesses_agree_on_the_lowest_id_or_disagree_as_ambiguous()
    {
        var world = new World();
        var a = world.Candidate();
        var b = world.Candidate();
        (await world.FindAsync()).ShouldBe(new LandRecoveryWitness(a.Id.CompareTo(b.Id) < 0 ? a.Id : b.Id, LocalBefore));

        const string other = "3333333333333333333333333333333333333333";
        b.RecoveryLocalBeforeSha = other;
        world.Git.Pins[$"refs/antiphon/land/{b.TaskId:N}/{b.Id:N}/adopt/local-before"] = other;
        (await world.FindAsync()).ShouldBe(new LandRecoveryWitness(Guid.Empty, "", "adopt_recovery_ambiguous"));
    }

    private sealed class World
    {
        public FakeStore Store { get; } = new();
        public ScriptedGit Git { get; } = new();
        public AgentTaskLandRequest Current { get; } = new()
        {
            Id = Guid.NewGuid(), TaskId = Guid.NewGuid(), RecoveryMode = LandRecoveryMode.AdoptReviewedSource,
            RecoverySourceTaskId = Guid.NewGuid(), RecoverySourceFullRef = "refs/heads/feat/reviewed",
        };

        public AgentTaskLandRequest Candidate()
        {
            var old = new AgentTaskLandRequest
            {
                Id = Guid.NewGuid(), TaskId = Current.TaskId, ExpectedSourceSha = Expected, RecoveryMode = Current.RecoveryMode,
                RecoverySourceTaskId = Current.RecoverySourceTaskId, RecoverySourceFullRef = Current.RecoverySourceFullRef,
                RecoverySourceFingerprint = Fingerprint, SourceFullRefSnapshot = SourceRef, WorktreePathSnapshot = Worktree,
                RepositoryPathSnapshot = Repository, SourceResolutionState = LandSourceResolutionState.AdvanceStarted,
                SourceAdvanceChildOperation = "source-adopt-reset", RecoveryLocalBeforeSha = LocalBefore,
            };
            var prefix = $"refs/antiphon/land/{old.TaskId:N}/{old.Id:N}/adopt";
            Git.Pins[$"{prefix}/local-before"] = LocalBefore;
            Git.Pins[$"{prefix}/source"] = Expected;
            Store.Rows.Add(old);
            return old;
        }

        public Task<LandRecoveryWitness?> FindAsync() => LandRecoveryWitnessFinder.FindAsync(Store, Git, Current,
            new LandSourceCoordinates(Current.TaskId, Repository, Worktree, SourceRef, "refs/heads/master"), Common,
            Expected, Fingerprint, default);
    }

    private sealed class FakeStore : ILandRecoveryWitnessStore
    {
        public List<AgentTaskLandRequest> Rows { get; } = [];
        public List<(Guid TaskId, Guid CurrentId, string Expected)> Asked { get; } = [];

        public Task<List<AgentTaskLandRequest>> ListOtherRequestsAsync(Guid taskId, Guid currentId, string expectedSourceSha,
            CancellationToken ct)
        {
            Asked.Add((taskId, currentId, expectedSourceSha));
            return Task.FromResult(Rows.Where(r => r.TaskId == taskId && r.Id != currentId && r.ExpectedSourceSha == expectedSourceSha).ToList());
        }
    }

    private sealed class ScriptedGit : ILandingGit
    {
        public string Common { get; set; } = LandRecoveryWitnessUnitTests.Common;
        public bool? Alive { get; set; }
        public Dictionary<string, string> Pins { get; } = new(StringComparer.Ordinal);

        public Task<LandingGitResult> RunAsync(string repository, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            arguments.Take(3).ShouldBe(["show-ref", "--verify", "--hash"]);
            repository.ShouldBe(Repository);
            return Task.FromResult(Pins.TryGetValue(arguments[3], out var sha)
                ? new LandingGitResult(0, sha + "\n", "")
                : new LandingGitResult(128, "", "missing"));
        }

        public Task<bool?> IsProcessAliveAsync(int processId, long startTicks, CancellationToken ct) => Task.FromResult(Alive);

        public Task<string> CommonDirectoryAsync(string repository, CancellationToken ct) => Task.FromResult(Common);

        public Task<LandingGitResult> RunOwnedAsync(string repository, IReadOnlyList<string> arguments, Func<int, long, CancellationToken, Task> started, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<string> CanonicalDirectoryAsync(string path, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> HasActiveSequencerAsync(string repository, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<LandingRegistration>> RegistrationsAsync(string repository, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandSourceInspection> InspectAsync(LandSourceCoordinates coordinates, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandingDestination> DestinationAsync(string repository, string targetFullRef, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandingRemoteObservation> ObserveAsync(string repository, LandingDestination destination, string sourceSha, string observationRef, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandingSourceObservation> ObserveSourceAsync(string repository, string sourceFullRef, string observationPrefix, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandingGitResult> PinAsync(string repository, string recoveryRef, string sha, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandingGitResult> PushAsync(string repository, LandingDestination destination, string sha, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandingGitResult> PushOwnedAsync(string repository, LandingDestination destination, string sha, Func<int, long, CancellationToken, Task> started, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<LandingIndexLockObservation> InspectIndexLockAsync(string checkout, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
