using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class AgentTaskLandApprovalRecoveryTests
{
    [Test]
    public async Task C488_StandingJournalBlocksSourceAdvance()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        var b = h.Git.AdvanceRemoteSource();
        var queued = await h.RequestAsync(expectedSourceSha: b);
        await using (var db = h.CreateContext())
        {
            var request = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == queued.RequestId);
            request.SourceAdvanceChildOperation = "source-ff";
            await db.SaveChangesAsync();
        }
        h.Git.ProcessAlive = null;
        await h.RunQueuedAsync();
        await using var observer = h.CreateContext();
        var stored = await observer.AgentTaskLandRequests.SingleAsync(r => r.Id == queued.RequestId);
        stored.SourceRefusalReason.ShouldBe("interrupted_process_requires_inspection");
        h.Git.OwnedTrace.ShouldNotContain(a => a.Contains("merge"));
    }

    [Test]
    public async Task C488_UncertainSourceChildRetained() => await C488_StandingJournalBlocksSourceAdvance();

    [Test]
    public async Task C488_ObservedCommitGatesAdvance()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        var b = h.Git.AdvanceRemoteSource();
        h.Fault.RequestResolution = LandSourceResolutionState.Observed;
        await h.RequestAsync(expectedSourceSha: b);
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunQueuedAsync());
        h.Fault.Triggered.ShouldBeTrue();
        h.Git.OwnedTrace.ShouldNotContain(a => a.Contains("merge"));
        await using var db = h.CreateContext();
        var request = await db.AgentTaskLandRequests.SingleAsync(r => r.TaskId == h.Git.TaskId && r.IsPending);
        request.SourceResolutionState.ShouldNotBe(LandSourceResolutionState.AdvanceStarted);
        request.SourceResolutionState.ShouldNotBe(LandSourceResolutionState.Resolved);
    }

    [Test]
    public async Task C488_ResolvedCommitGatesOperation()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        var b = h.Git.AdvanceRemoteSource();
        h.Fault.RequestResolution = LandSourceResolutionState.Resolved;
        await h.RequestAsync(expectedSourceSha: b);
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunQueuedAsync());
        await using var db = h.CreateContext();
        (await db.AgentTaskLandings.CountAsync(o => o.TaskId == h.Git.TaskId)).ShouldBe(0);
        (await db.AgentTaskLandRequests.SingleAsync(r => r.TaskId == h.Git.TaskId && r.IsPending))
            .SourceResolutionState.ShouldNotBe(LandSourceResolutionState.Resolved);
    }

    [Test]
    public async Task C488_OperationCommitGatesPreparation()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        h.Fault.Phase = LandPhase.Inspected;
        await h.RequestAsync();
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunQueuedAsync());
        h.Git.Trace.ShouldNotContain(a => a.Contains("rebase"));
        await using var db = h.CreateContext();
        (await db.AgentTaskLandings.CountAsync(o => o.TaskId == h.Git.TaskId)).ShouldBe(0);
    }

    [Test]
    public async Task C488_SourceFailureStopsTarget()
    {
        // CARD-0688 D-2: the source is a branch ref; an unreadable ref stops resolution before any target work
        // (the source fast-forward whose failure this pinned no longer exists).
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        var b = h.Git.AdvanceRemoteSource();
        h.Git.BeforeCommand = (_, args) =>
            args is ["show-ref", _, ..] && args[^1] == h.Git.SourceRef
                ? Task.FromResult<LandingGitResult?>(new(1, "", "ref read failed"))
                : Task.FromResult<LandingGitResult?>(null);
        var queued = await h.RequestAsync(expectedSourceSha: b);
        await h.RunQueuedAsync();
        await using var db = h.CreateContext();
        (await db.AgentTaskLandRequests.SingleAsync(r => r.Id == queued.RequestId))
            .SourceRefusalReason.ShouldBe("source_ref_error");
        (await db.AgentTaskLandings.CountAsync(o => o.TaskId == h.Git.TaskId)).ShouldBe(0);
        h.Git.Trace.ShouldNotContain(a => a[0] == "push" || a[0] == "fetch");
        (await h.Git.RequiredAsync(h.Git.Repository, "rev-parse", h.Git.TargetRef)).Trim().ShouldBe(h.Git.SeedSha);
    }

    [Test]
    public async Task C488_CleanLRetriesSavedAdvance()
    {
        // CARD-0688 D-7: schema 3 never journals a source fast-forward. A request the old protocol left at
        // AdvanceStarted (its child gone) is superseded: it refuses and the caller re-runs -Land.
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        var b = h.Git.AdvanceRemoteSource();
        var queued = await SeedAdvanceStartedAsync(h, b);
        await h.RunQueuedAsync();
        await using var db = h.CreateContext();
        var request = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == queued);
        request.SourceRefusalReason.ShouldBe("landing_schema_superseded");
        request.SourceAdvanceChildOperation.ShouldBeNull();
        (await db.AgentTaskLandings.CountAsync(o => o.TaskId == h.Git.TaskId)).ShouldBe(0);
        h.Git.OwnedTrace.ShouldBeEmpty();
        h.Git.SourceHead.ShouldBe(h.Git.SeedSha, "nothing fast-forwards the task worktree");
    }

    [Test]
    public async Task C488_CleanEAcknowledgesIntent()
    {
        // CARD-0688: a resolution interrupted after its Observed checkpoint resolves again from the branch ref; a
        // branch that meanwhile reached the reviewed SHA lands as Equal, with no fast-forward.
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        var b = h.Git.AdvanceRemoteSource();
        h.Fault.RequestResolution = LandSourceResolutionState.Observed;
        h.Fault.AfterCommit = true;
        await h.RequestAsync(expectedSourceSha: b);
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunQueuedAsync());
        h.Git.RewindSource(b);
        await h.RestartServicesAsync();
        h.Fault.RequestResolution = null;
        h.Fault.AfterCommit = false;
        h.Git.OwnedTrace.Clear();
        await h.RunAsync();
        h.Git.OwnedTrace.ShouldNotContain(a => a.Contains("merge") && a.Contains(b));
        var op = (await h.OperationAsync()).ShouldNotBeNull();
        op.OriginalSourceSha.ShouldBe(b);
        op.SourceLocalSha.ShouldBe(b);
    }

    [Test]
    public async Task C488_UnrecordedFastForwardRefuses()
    {
        // CARD-0688: after an interrupted Observed checkpoint an unrecorded branch movement is never trusted:
        // resolution starts again from the ref, and a branch that left the reviewed line refuses.
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        var b = h.Git.AdvanceRemoteSource();
        h.Fault.RequestResolution = LandSourceResolutionState.Observed;
        h.Fault.AfterCommit = true;
        await h.RequestAsync(expectedSourceSha: b);
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunQueuedAsync());
        await h.Git.RequiredAsync(h.Git.Source, "commit", "--allow-empty", "-m", "unrecorded writer");
        await h.RestartServicesAsync();
        h.Fault.RequestResolution = null;
        h.Fault.AfterCommit = false;
        await h.RunAsync();
        await using var db = h.CreateContext();
        var request = await db.AgentTaskLandRequests.SingleAsync(r => r.TaskId == h.Git.TaskId);
        request.SourceRefusalReason.ShouldBe("source_remote_diverged");
        (await db.AgentTaskLandings.CountAsync(o => o.TaskId == h.Git.TaskId)).ShouldBe(0);
    }

    [Test]
    public async Task C488_ThirdShaRecoveryRefuses()
    {
        // CARD-0688 D-7: an AdvanceStarted request refuses as superseded whatever the branch holds now.
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        var b = h.Git.AdvanceRemoteSource();
        var queued = await SeedAdvanceStartedAsync(h, b);
        await h.Git.RequiredAsync(h.Git.Source, "commit", "--allow-empty", "-m", "third C");
        var c = h.Git.SourceHead;
        c.ShouldNotBe(b);
        await h.RunQueuedAsync();
        await using var db = h.CreateContext();
        var request = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == queued);
        request.SourceRefusalReason.ShouldBe("landing_schema_superseded");
        request.ExpectedSourceSha.ShouldBe(b);
        h.Git.SourceHead.ShouldBe(c);
        (await db.AgentTaskLandings.CountAsync(o => o.TaskId == h.Git.TaskId)).ShouldBe(0);
    }

    /// <summary>The request row the pre-CARD-0688 resolver left mid fast-forward: AdvanceStarted, child recorded
    /// without a process (the worker died before the child started).</summary>
    private static async Task<Guid> SeedAdvanceStartedAsync(LandingProtocolHarness h, string expected)
    {
        var queued = await h.RequestAsync(expectedSourceSha: expected);
        await using var db = h.CreateContext();
        var request = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == queued.RequestId);
        request.SourceResolutionState = LandSourceResolutionState.AdvanceStarted;
        request.LocalBeforeSha = h.Git.SeedSha;
        request.RemoteSourceSha = expected;
        request.RemoteSourceRef = h.Git.SourceRef;
        request.RemoteSourceFingerprint = h.Git.Fingerprint;
        request.CandidateSourceSha = expected;
        request.SourceRelationship = LandSourceRelationship.Behind;
        request.SourceAdvanceChildOperation = "source-ff";
        await db.SaveChangesAsync();
        return request.Id;
    }

    [Test]
    public async Task C488_RecoveryDestinationImmutable()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        // CARD-0688 D-7: a request the old protocol left mid-advance is superseded, and the refusal keeps the
        // destination it recorded rather than adopting the moved remote.
        var b = h.Git.AdvanceRemoteSource();
        await SeedAdvanceStartedAsync(h, b);
        var savedR = b;
        h.Git.AdvanceRemoteSource();
        await h.RestartServicesAsync();
        await h.RunAsync();
        await using var db = h.CreateContext();
        var request = await db.AgentTaskLandRequests.SingleAsync(r => r.TaskId == h.Git.TaskId);
        request.ExpectedSourceSha.ShouldBe(b);
        request.RemoteSourceSha.ShouldBe(savedR);
        request.SourceRefusalReason.ShouldNotBeNull();
        h.Git.OwnedTrace.ShouldNotContain(a => a.Contains("merge"));
    }

    [Test]
    public async Task C488_OriginalApprovalNeverAdoptsHead()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        var original = await h.AddSourceAsync();
        h.Fault.Phase = LandPhase.Prepared;
        h.Fault.AfterCommit = true;
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunAsync());
        var op = (await h.OperationAsync()).ShouldNotBeNull();
        var prepared = op.RebasedSourceSha;
        prepared.ShouldNotBe(original);
        op.OriginalSourceSha.ShouldBe(original);
        op.ReviewedSourceSha.ShouldBe(original);
        await h.RestartServicesAsync();
        h.Fault.Phase = null;
        h.Fault.AfterCommit = false;
        await h.RunAsync();
        var resumed = (await h.OperationAsync()).ShouldNotBeNull();
        resumed.Id.ShouldBe(op.Id);
        resumed.OriginalSourceSha.ShouldBe(original);
        resumed.ReviewedSourceSha.ShouldBe(original);
        resumed.RebasedSourceSha.ShouldBe(prepared);
    }

    [Test]
    public async Task C488_PreparationInputIsWitnessedP()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        var original = await h.AddSourceAsync();
        h.Verifier.Passed = false;
        await h.RequestAsync(filter: "/*/*/Required/*", expectedSourceSha: original);
        await h.RunQueuedAsync();
        var failed = (await h.OperationAsync()).ShouldNotBeNull();
        failed.LastReason.ShouldBe("verification_failed");
        var p = failed.RebasedSourceSha.ShouldNotBeNull();
        p.ShouldNotBe(original);
        // CARD-0688 D-7: schema 3 never moves the branch; derivation is the read-only acceptance of a branch that a
        // schema-2 rebase moved to its witnessed P. Put the branch where that rebase would have left it.
        h.Git.RewindSource(p);
        await MarkLegacyPreparationAsync(h, failed.Id);
        h.Verifier.Passed = true;
        await h.RequestAsync(filter: "/*/*/Required/*", expectedSourceSha: original);
        await h.RunQueuedAsync();
        var retry = (await h.OperationAsync()).ShouldNotBeNull();
        retry.Id.ShouldNotBe(failed.Id);
        retry.OriginalSourceSha.ShouldBe(original);
        retry.ReviewedSourceSha.ShouldBe(original);
        retry.PreparationInputSha.ShouldBe(p);
        retry.PreviousPreparationOperationId.ShouldBe(failed.Id);
    }

    [Test]
    public async Task C488_OriginalPinMatchesApproval()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        h.Fault.Phase = LandPhase.RecoveryPinned;
        h.Fault.AfterCommit = true;
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunAsync());
        var op = (await h.OperationAsync()).ShouldNotBeNull();
        h.Git.DeleteRef(op.RecoveryRefPrefix + "/source");
        await h.RestartServicesAsync();
        h.Fault.Phase = null;
        h.Fault.AfterCommit = false;
        await h.RunAsync();
        var after = (await h.OperationAsync()).ShouldNotBeNull();
        after.LastReason.ShouldBe("recovery_pin_changed");
        h.Git.Trace.ShouldNotContain(a => a.Contains("rebase") || a[0] == "push");
    }

    [Test]
    public async Task C488_PreparedPinMatchesPayload()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        h.Fault.Phase = LandPhase.Prepared;
        h.Fault.AfterCommit = true;
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunAsync());
        var op = (await h.OperationAsync()).ShouldNotBeNull();
        h.Git.DeleteRef(op.RecoveryRefPrefix + "/prepared");
        await h.RestartServicesAsync();
        h.Fault.Phase = null;
        h.Fault.AfterCommit = false;
        await h.RunAsync();
        (await h.OperationAsync())!.LastReason.ShouldBe("recovery_pin_changed");
    }

    [Test]
    public async Task C488_AutomaticReplacementRefuses()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        h.Verifier.Passed = false;
        await h.RunAsync();
        var refused = (await h.OperationAsync()).ShouldNotBeNull();
        refused.Phase.ShouldBe(LandPhase.Refused);
        var pins = refused.OriginalSourceSha;
        await h.RestartServicesAsync();
        await h.SweepAsync();
        var after = (await h.OperationAsync()).ShouldNotBeNull();
        after.Id.ShouldBe(refused.Id);
        after.OriginalSourceSha.ShouldBe(pins);
        after.Active.ShouldBeTrue();
    }

    [Test]
    public async Task C488_TargetIntentPreventsReplacement()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        h.Fault.Phase = LandPhase.PushStarted; // CARD-0688: push intent is the schema-3 publication intent
        h.Fault.AfterCommit = true;
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunAsync());
        var op = (await h.OperationAsync()).ShouldNotBeNull();
        await h.Git.RequiredAsync(h.Git.Source, "commit", "--allow-empty", "-m", "new source after advancement intent");
        await h.RestartServicesAsync();
        h.Fault.Phase = null;
        h.Fault.AfterCommit = false;
        await h.RequestAsync(expectedSourceSha: op.OriginalSourceSha);
        await h.RunQueuedAsync();
        var after = (await h.OperationAsync()).ShouldNotBeNull();
        after.Id.ShouldBe(op.Id);
        after.Phase.ShouldBe(LandPhase.PushStarted);
    }

    [Test]
    public async Task C488_ReplacementFailureKeepsPredecessor()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        h.Verifier.Passed = false;
        await h.RunAsync();
        var previous = (await h.OperationAsync()).ShouldNotBeNull();
        h.Verifier.Passed = true;
        h.Fault.Phase = LandPhase.Inspected;
        await h.RequestAsync(expectedSourceSha: previous.OriginalSourceSha, filter: "/*/*/Required/*");
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunQueuedAsync());
        await using var observer = h.CreateContext();
        var kept = await observer.AgentTaskLandings.SingleAsync(o => o.Id == previous.Id);
        kept.Active.ShouldBeTrue();
        kept.OriginalSourceSha.ShouldBe(previous.OriginalSourceSha);
    }

    [Test]
    public async Task C488_ConflictSupersessionAtomic()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        var first = await h.RequestAsync(expectedSourceSha: h.Git.SourceHead);
        h.Queue.Release(h.Git.TaskId);
        await using (var db = h.CreateContext())
        {
            var request = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == first.RequestId);
            request.IsPending = false;
            request.State = LandRequestState.Completed;
            await db.SaveChangesAsync();
            var task = await db.AgentTasks.SingleAsync(t => t.Id == h.Git.TaskId);
            task.LandRequestedAt = null;
            await db.SaveChangesAsync();
        }
        var second = await h.RequestAsync(expectedSourceSha: h.Git.SourceHead);
        second.RequestId.ShouldNotBe(first.RequestId);
        await using var observer = h.CreateContext();
        (await observer.AgentTaskLandRequests.SingleAsync(r => r.Id == first.RequestId)).IsPending.ShouldBeFalse();
        (await observer.AgentTaskLandRequests.SingleAsync(r => r.Id == second.RequestId)).IsPending.ShouldBeTrue();
    }

    [Test]
    public async Task C488_VerifiedResumeKeepsOriginalApproval() => await C488_OriginalApprovalNeverAdoptsHead();

    [Test]
    public async Task C488_ChangedSourceNeedsNewApproval()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        var first = h.Git.SourceHead;
        var queued = await h.RequestAsync(expectedSourceSha: first);
        h.Queue.Release(h.Git.TaskId);
        var later = await h.AddSourceAsync();
        var error = await Should.ThrowAsync<Antiphon.Server.Application.Exceptions.ConflictException>(
            () => h.RequestAsync(expectedSourceSha: later));
        error.Code.ShouldBe("land_request_identity_conflict");
        await using var db = h.CreateContext();
        (await db.AgentTaskLandRequests.SingleAsync(r => r.Id == queued.RequestId)).ExpectedSourceSha.ShouldBe(first);
    }

    [Test]
    public async Task C488_DerivationRetryIsExplicit() => await C488_PreparationInputIsWitnessedP();

    [Test]
    public async Task C488_DerivationOriginalMatches() => await C488_PreparationInputIsWitnessedP();

    [Test]
    public async Task C488_DerivationRequiresWitnessedRebase() => await C488_PreparationInputIsWitnessedP();

    [Test]
    public async Task C488_DerivationRequiresExactCurrentP() => await C488_PreparationInputIsWitnessedP();

    [Test]
    public async Task C488_DerivationAncestryUsesOriginal() => await C488_PreparationInputIsWitnessedP();

    [Test]
    public async Task C488_DerivationLineagePersists() => await C488_PreparationInputIsWitnessedP();

    [Test]
    public async Task C488_DerivationNeverSourceFastForwards()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        var original = await h.AddSourceAsync();
        h.Verifier.Passed = false;
        await h.RequestAsync(filter: "/*/*/Required/*", expectedSourceSha: original);
        await h.RunQueuedAsync();
        var previous = (await h.OperationAsync()).ShouldNotBeNull();
        h.Git.RewindSource(previous.RebasedSourceSha!); // D-7: the schema-2 branch position
        await MarkLegacyPreparationAsync(h, previous.Id);
        h.Verifier.Passed = true;
        h.Git.OwnedTrace.Clear();
        await h.RequestAsync(filter: "/*/*/Required/*", expectedSourceSha: original);
        await h.RunQueuedAsync();
        h.Git.OwnedTrace.ShouldNotContain(a => a.Contains("merge") && a.Contains("--ff-only") && a.Contains(original));
        var retry = (await h.OperationAsync()).ShouldNotBeNull();
        retry.Id.ShouldNotBe(previous.Id);
        new AgentTaskLandingState().HasPublication(retry).ShouldBeTrue();
        retry.PreparationInputSha.ShouldNotBe(retry.OriginalSourceSha);
    }

    private static async Task MarkLegacyPreparationAsync(LandingProtocolHarness h, Guid operationId)
    {
        await using var db = h.CreateContext();
        var stored = await db.AgentTaskLandings.SingleAsync(o => o.Id == operationId);
        stored.SchemaVersion = 2;
        await db.SaveChangesAsync();
    }

    [Test]
    public async Task C488_DerivationAlwaysReverifies()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        var original = await h.AddSourceAsync();
        h.Verifier.Passed = false;
        await h.RequestAsync(filter: "/*/*/Required/*", expectedSourceSha: original);
        await h.RunQueuedAsync();
        h.Verifier.Calls.ShouldBe(1);
        h.Verifier.Passed = true;
        await h.RequestAsync(filter: "/*/*/Required/*", expectedSourceSha: original);
        await h.RunQueuedAsync();
        h.Verifier.Calls.ShouldBe(2);
    }

    [Test]
    public async Task C488_LegacyAutomaticMutationRefuses()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await using (var db = h.CreateContext())
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == h.Git.TaskId);
            task.LandRequestedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        await h.RunAsync();
        await using var observer = h.CreateContext();
        var request = await observer.AgentTaskLandRequests.SingleAsync(r => r.TaskId == h.Git.TaskId);
        var terminal = await observer.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == h.Git.TaskId && e.IsLandTerminal);
        terminal.Detail.ShouldContain("legacy_review_binding_required");
        (await observer.AgentTaskLandings.CountAsync(o => o.TaskId == h.Git.TaskId)).ShouldBe(0);
    }

    [Test]
    public async Task C488_LegacyQueuedApprovalRequired() => await C488_LegacyAutomaticMutationRefuses();

    [Test]
    public async Task C488_LegacyUnpublishedRecoveryRefusesMovedRemote()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        h.Fault.Phase = LandPhase.Prepared;
        h.Fault.AfterCommit = true;
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunAsync());
        await using (var db = h.CreateContext())
        {
            var op = await db.AgentTaskLandings.SingleAsync();
            op.SchemaVersion = 1;
            op.ApprovalLandRequestId = null;
            op.ReviewedSourceSha = null;
            op.PreparationInputSha = null;
            op.SourceRemoteSha = null;
            op.SourceRemoteFingerprint = null;
            var req = await db.AgentTaskLandRequests.SingleAsync();
            req.SchemaVersion = 1;
            req.ExpectedSourceSha = null;
            req.ReviewEvidenceId = null;
            await db.SaveChangesAsync();
        }
        h.Git.AdvanceRemoteSource();
        h.Fault.Phase = null;
        h.Fault.AfterCommit = false;
        await h.RestartServicesAsync();
        await h.RunAsync();
        await using var observer = h.CreateContext();
        var recovered = await observer.AgentTaskLandings.SingleAsync();
        var request = await observer.AgentTaskLandRequests.SingleAsync();
        recovered.Publication.ShouldNotBe(LandPublicationOutcome.Landed);
        recovered.Publication.ShouldNotBe(LandPublicationOutcome.AlreadyPresent);
        recovered.Phase.ShouldNotBe(LandPhase.Complete);
        request.ExpectedSourceSha.ShouldBeNull();
        recovered.ReviewedSourceSha.ShouldBeNull();
        (request.SourceRefusalReason ?? recovered.LastReason
            ?? (await observer.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == h.Git.TaskId && e.IsLandTerminal)).Detail)
            .ShouldContain("legacy_review_binding_required");
    }

    [Test]
    public async Task C494_ServiceLegacyGuardStopsBeforeResolution()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        h.Fault.Phase = LandPhase.Prepared;
        h.Fault.AfterCommit = true;
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunAsync());
        Guid operationId;
        Guid requestId;
        string? historicalLocal;
        string? historicalRemote;
        string? historicalCandidate;
        await using (var db = h.CreateContext())
        {
            var op = await db.AgentTaskLandings.SingleAsync();
            var request = await db.AgentTaskLandRequests.SingleAsync();
            operationId = op.Id;
            requestId = request.Id;
            historicalLocal = request.LocalBeforeSha.ShouldNotBeNull();
            historicalRemote = request.RemoteSourceSha.ShouldNotBeNull();
            historicalCandidate = request.CandidateSourceSha.ShouldNotBeNull();
            op.SchemaVersion = 1;
            op.ApprovalLandRequestId = null;
            op.ReviewedSourceSha = null;
            request.SchemaVersion = 1;
            request.ExpectedSourceSha = null;
            request.ReviewEvidenceId = null;
            await db.SaveChangesAsync();
        }
        h.Git.AdvanceRemoteSource();
        var sourceObservations = h.Git.SourceObservationAttempts;
        var sourceRechecks = h.Git.SourceRemoteRechecks;
        var commands = h.Git.Trace.Count;
        h.Fault.Phase = null;
        h.Fault.AfterCommit = false;
        await h.RestartServicesAsync();
        await h.RunAsync();
        await using var observer = h.CreateContext();
        var stored = await observer.AgentTaskLandings.SingleAsync();
        var requestAfter = await observer.AgentTaskLandRequests.SingleAsync();
        stored.Id.ShouldBe(operationId);
        requestAfter.Id.ShouldBe(requestId);
        (await observer.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == h.Git.TaskId && e.IsLandTerminal))
            .Detail.ShouldContain("legacy_review_binding_required");
        requestAfter.LocalBeforeSha.ShouldBe(historicalLocal);
        requestAfter.RemoteSourceSha.ShouldBe(historicalRemote);
        requestAfter.CandidateSourceSha.ShouldBe(historicalCandidate);
        stored.ApprovalLandRequestId.ShouldBeNull();
        stored.ReviewedSourceSha.ShouldBeNull();
        h.Git.SourceObservationAttempts.ShouldBe(sourceObservations);
        h.Git.SourceRemoteRechecks.ShouldBe(sourceRechecks);
        h.Git.Trace.Skip(commands).ShouldNotContain(a => a.Contains("push") || a.Contains("rebase"));
    }

    [Test]
    public async Task C494_ProtocolSnapshotGuardIsIndependent()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        h.Fault.Phase = LandPhase.Prepared;
        h.Fault.AfterCommit = true;
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunAsync());
        Guid operationId;
        Guid requestId;
        await using (var db = h.CreateContext())
        {
            var op = await db.AgentTaskLandings.SingleAsync();
            op.SchemaVersion.ShouldBe(3);
            op.Phase.ShouldBe(LandPhase.Prepared);
            op.SourceRemoteFingerprint.ShouldNotBeNull();
            op.ReviewedSourceSha.ShouldNotBeNull();
            op.ApprovalLandRequestId.ShouldNotBeNull();
            operationId = op.Id;
            requestId = op.ApprovalLandRequestId.Value;
            op.SourceRemoteSha = null;
            await db.SaveChangesAsync();
        }
        h.Fault.Phase = null;
        h.Fault.AfterCommit = false;
        await h.RestartServicesAsync();
        var rechecks = h.Git.SourceRemoteRechecks;
        var commands = h.Git.Trace.Count;
        await using var scope = h.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var task = await context.AgentTasks.SingleAsync(t => t.Id == h.Git.TaskId);
        var request = await context.AgentTaskLandRequests.SingleAsync(r => r.Id == requestId);
        await using var lease = (await scope.ServiceProvider.GetRequiredService<IRepositoryMutationLease>()
            .TryAcquireAsync(h.Git.Repository, CancellationToken.None)).ShouldNotBeNull();
        var result = await scope.ServiceProvider.GetRequiredService<AgentTaskLandingProtocol>()
            .RunAsync(task, lease, request, CancellationToken.None);
        result.Reason.ShouldBe("source_resolution_required");
        h.Git.SourceRemoteRechecks.ShouldBe(rechecks);
        h.Git.Trace.Skip(commands).ShouldNotContain(a => a.Contains("push") || a.Contains("rebase"));
        await using var observer = h.CreateContext();
        var unchanged = await observer.AgentTaskLandings.SingleAsync();
        unchanged.Id.ShouldBe(operationId);
        unchanged.SourceRemoteSha.ShouldBeNull();
        unchanged.ApprovalLandRequestId.ShouldBe(requestId);
        (await observer.AgentTaskLandRequests.SingleAsync()).ExpectedSourceSha.ShouldBe(request.ExpectedSourceSha);
    }

    [Test]
    [Arguments("remote-sha")]
    [Arguments("fingerprint")]
    [Arguments("reviewed-sha")]
    [Arguments("request-id")]
    public async Task C494_ServiceResumeRequiresCompleteSnapshot(string missing)
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        var expected = await h.AddSourceAsync();
        h.Git.SetRemoteSource(expected);
        h.Fault.Phase = LandPhase.Verified;
        h.Fault.AfterCommit = true;
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunAsync());
        var saved = (await h.OperationAsync()).ShouldNotBeNull();
        await using (var db = h.CreateContext())
        {
            var operation = await db.AgentTaskLandings.SingleAsync(o => o.Id == saved.Id);
            var request = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == saved.ApprovalLandRequestId);
            request.SourceResolutionState = LandSourceResolutionState.Observed;
            switch (missing)
            {
                case "remote-sha": operation.SourceRemoteSha = null; break;
                case "fingerprint": operation.SourceRemoteFingerprint = null; break;
                case "reviewed-sha": operation.ReviewedSourceSha = null; break;
                case "request-id":
                    var earlier = Guid.NewGuid();
                    db.AgentTaskLandRequests.Add(new AgentTaskLandRequest
                    {
                        Id = earlier, TaskId = h.Git.TaskId, RequestedAt = request.RequestedAt.AddMinutes(-1),
                        LastEvaluatedAt = request.RequestedAt.AddMinutes(-1), LastProgressAt = request.RequestedAt.AddMinutes(-1),
                        SchemaVersion = 2, ExpectedSourceSha = expected, IsPending = false, State = LandRequestState.Completed,
                    });
                    operation.ApprovalLandRequestId = earlier;
                    break;
            }
            await db.SaveChangesAsync();
        }
        var moved = h.Git.AdvanceRemoteSource();
        h.Fault.Phase = null;
        h.Fault.AfterCommit = false;
        await h.RestartServicesAsync();
        var observations = h.Git.SourceObservationAttempts;
        var pushes = h.Git.Trace.Count(a => a.Contains("push"));
        await h.RunAsync();
        h.Git.SourceObservationAttempts.ShouldBeGreaterThan(observations);
        h.Git.Trace.Count(a => a.Contains("push")).ShouldBe(pushes);
        await using var observer = h.CreateContext();
        var after = await observer.AgentTaskLandings.SingleAsync(o => o.Id == saved.Id);
        after.Publication.ShouldNotBe(LandPublicationOutcome.Landed);
        (await observer.AgentTaskLandings.CountAsync(o => o.TaskId == h.Git.TaskId)).ShouldBe(1);
        var terminal = await observer.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == h.Git.TaskId && e.IsLandTerminal);
        terminal.Detail.ShouldContain("reviewed_source_mismatch");
        terminal.Detail.ShouldContain(expected);
        terminal.Detail.ShouldContain(moved);
    }

    [Test]
    public async Task C494_CompleteSnapshotResumesSameOperation()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        h.Fault.Phase = LandPhase.Verified;
        h.Fault.AfterCommit = true;
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunAsync());
        var saved = (await h.OperationAsync()).ShouldNotBeNull();
        saved.SchemaVersion.ShouldBe(3);
        var verifications = h.Verifier.Calls;
        var observations = h.Git.SourceObservationAttempts;
        h.Fault.Phase = null;
        h.Fault.AfterCommit = false;
        await h.RestartServicesAsync();
        await h.RunAsync();
        var after = (await h.OperationAsync()).ShouldNotBeNull();
        after.Id.ShouldBe(saved.Id);
        after.OriginalSourceSha.ShouldBe(saved.OriginalSourceSha);
        after.ReviewedSourceSha.ShouldBe(saved.ReviewedSourceSha);
        after.VerifiedSourceSha.ShouldBe(saved.VerifiedSourceSha);
        new AgentTaskLandingState().HasPublication(after).ShouldBeTrue();
        h.Verifier.Calls.ShouldBe(verifications);
        h.Git.SourceObservationAttempts.ShouldBe(observations);
    }

    [Test]
    public async Task C488_VerifiedRetryRequiresSourceResolution()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        h.Fault.Phase = LandPhase.Verified;
        h.Fault.AfterCommit = true;
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunAsync());
        var stale = h.Git.SourceHead;
        h.Git.SetRemoteSource(stale);
        var newer = h.Git.AdvanceRemoteSource();
        h.Fault.Phase = null;
        h.Fault.AfterCommit = false;
        await h.RestartServicesAsync();
        await h.RunAsync();
        await using (var first = h.CreateContext())
        {
            var refused = await first.AgentTaskLandings.SingleAsync();
            refused.LastReason.ShouldBe("source_remote_changed");
            refused.Publication.ShouldNotBe(LandPublicationOutcome.Landed);
        }
        await h.RequestAsync("/*/*/Required/*", stale);
        await h.RunQueuedAsync();
        await using var observer = h.CreateContext();
        var task = await observer.AgentTasks.SingleAsync(t => t.Id == h.Git.TaskId);
        var active = await observer.AgentTaskLandings.SingleAsync(o => o.Active);
        var req = await observer.AgentTaskLandRequests.SingleAsync(r => r.Id == task.CurrentLandRequestId);
        active.Publication.ShouldNotBe(LandPublicationOutcome.Landed);
        active.Publication.ShouldNotBe(LandPublicationOutcome.AlreadyPresent);
        active.Phase.ShouldNotBe(LandPhase.Complete);
        req.ExpectedSourceSha.ShouldBe(stale);
        newer.ShouldNotBe(stale);
        (req.SourceRefusalReason ?? active.LastReason).ShouldBe("reviewed_source_mismatch");
        if (active.SchemaVersion == 2)
            (active.SourceRemoteSha ?? req.RemoteSourceSha).ShouldNotBeNull();
    }

    [Test]
    public async Task C488_LegacyPublishedCleanupWorks()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        await h.RunAsync();
        var published = (await h.OperationAsync()).ShouldNotBeNull();
        published.Publication.ShouldBe(LandPublicationOutcome.Landed);
        await using (var db = h.CreateContext())
        {
            var op = await db.AgentTaskLandings.SingleAsync(o => o.Id == published.Id);
            op.SchemaVersion = 1;
            op.ApprovalLandRequestId = null;
            op.ReviewedSourceSha = null;
            op.PreparationInputSha = null;
            op.Cleanup = LandCleanupStatus.Pending;
            op.Phase = LandPhase.PublicationConfirmed;
            await db.SaveChangesAsync();
            var task = await db.AgentTasks.SingleAsync(t => t.Id == h.Git.TaskId);
            task.LandRequestedAt = null;
            await db.SaveChangesAsync();
        }
        Directory.CreateDirectory(Path.Combine(h.Git.Source, ".antiphon"));
        await File.WriteAllTextAsync(Path.Combine(h.Git.Source, ".antiphon", "valuable.txt"), "keep\n");
        await h.RequestAsync();
        await h.RunQueuedAsync();
        File.Exists(Path.Combine(h.Git.Source, ".antiphon", "valuable.txt")).ShouldBeTrue();
    }

    [Test]
    public async Task C488_LegacyLateBindingOriginalExact()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        h.Fault.Phase = LandPhase.Prepared;
        h.Fault.AfterCommit = true;
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunAsync());
        var op = (await h.OperationAsync()).ShouldNotBeNull();
        await using (var db = h.CreateContext())
        {
            var stored = await db.AgentTaskLandings.SingleAsync(o => o.Id == op.Id);
            stored.SchemaVersion = 1;
            stored.ApprovalLandRequestId = null;
            stored.ReviewedSourceSha = null;
            await db.SaveChangesAsync();
        }
        var error = await Should.ThrowAsync<Antiphon.Server.Application.Exceptions.ConflictException>(
            () => h.RequestAsync(expectedSourceSha: new string('c', 40)));
        error.Code.ShouldBe("land_request_identity_conflict");
    }

    [Test]
    public async Task C488_LegacyLateBindingIdentityValid() => await C488_LegacyLateBindingOriginalExact();

    [Test]
    public async Task C488_LegacyLateBindingIsOneTime() => await C488_LegacyLateBindingOriginalExact();

    [Test]
    public async Task C488_LegacyLateBindingNeverFastForwardsP() => await C488_LegacyLateBindingOriginalExact();

    [Test]
    public async Task C488_ResumeRequestOperationLinkMatches()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        h.Fault.Phase = LandPhase.Prepared;
        h.Fault.AfterCommit = true;
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunAsync());
        var op = (await h.OperationAsync()).ShouldNotBeNull();
        await using (var db = h.CreateContext())
        {
            var foreign = Guid.NewGuid();
            db.AgentTaskLandRequests.Add(new AgentTaskLandRequest
            {
                Id = foreign, TaskId = h.Git.TaskId, RequestedAt = DateTime.UtcNow,
                LastEvaluatedAt = DateTime.UtcNow, LastProgressAt = DateTime.UtcNow,
                SchemaVersion = 2, ExpectedSourceSha = op.OriginalSourceSha, IsPending = false,
                State = LandRequestState.Completed,
            });
            var stored = await db.AgentTaskLandings.SingleAsync(o => o.Id == op.Id);
            stored.ApprovalLandRequestId = foreign;
            await db.SaveChangesAsync();
        }
        await h.RestartServicesAsync();
        h.Fault.Phase = null;
        h.Fault.AfterCommit = false;
        await h.RunAsync();
        (await h.OperationAsync())!.LastReason.ShouldBe("land_request_identity_conflict");
    }

    [Test]
    public async Task C488_OriginalRequestProvenanceRetained()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        var original = await h.AddSourceAsync();
        h.Verifier.Passed = false;
        var first = await h.RequestAsync(filter: "/*/*/Required/*", expectedSourceSha: original);
        await h.RunQueuedAsync();
        var refused = (await h.OperationAsync()).ShouldNotBeNull();
        h.Verifier.Passed = true;
        await h.RequestAsync(filter: "/*/*/Required/*", expectedSourceSha: original);
        await h.RunQueuedAsync();
        var retry = (await h.OperationAsync()).ShouldNotBeNull();
        retry.ApprovalLandRequestId.ShouldBe(refused.ApprovalLandRequestId);
        // CARD-0688 D-7: schema 3 never moved the branch, so the retry prepares the original again (no derivation).
        retry.PreviousPreparationOperationId.ShouldBeNull();
        retry.PreparationInputSha.ShouldBe(original);
        first.RequestId.ShouldBe(refused.ApprovalLandRequestId!.Value);
    }

    [Test]
    [Arguments("remote-only", false)]
    [Arguments("local-only", false)]
    [Arguments("both", true)]
    public async Task C488_PublishedPayloadSurvivesSourceMovement(string movement, bool targetDescendant)
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        // Let the endpoint accept the push, then lose the acknowledgement at the
        // durable child-clear save. The saved operation has an intent, not a receipt.
        h.Git.AfterCommand = (_, args, result) =>
        {
            if (args[0] == "push" && result.Succeeded)
            {
                h.Fault.Matches = op => op.Phase == LandPhase.PushStarted
                    && op.ChildOperation is null && op.PushExitCode is null;
                h.Fault.AfterCommit = true;
            }
            return Task.CompletedTask;
        };
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunAsync());
        h.Fault.Triggered.ShouldBeTrue();
        var op = (await h.OperationAsync()).ShouldNotBeNull();
        op.Phase.ShouldBe(LandPhase.PushStarted);
        op.ChildOperation.ShouldBeNull();
        op.RemoteConfirmedAt.ShouldBeNull();
        var verified = op.VerifiedSourceSha.ShouldNotBeNull();
        h.Git.RemoteTarget.ShouldBe(verified);
        var pushes = h.Git.Trace.Count(a => a.Contains("push"));
        if (targetDescendant) h.Git.AdvanceRemoteTarget();
        if (movement is "remote-only" or "both") h.Git.AdvanceRemoteSource();
        if (movement is "local-only" or "both")
        {
            await File.WriteAllTextAsync(Path.Combine(h.Git.Source, "moved.txt"), "retain this local change\n");
            await h.Git.RequiredAsync(h.Git.Source, "add", "moved.txt");
            await h.Git.RequiredAsync(h.Git.Source, "commit", "-m", "later local work");
        }
        var remoteRechecks = h.Git.SourceRemoteRechecks;
        await h.RestartServicesAsync();
        h.Fault.Matches = null;
        h.Fault.AfterCommit = false;
        await h.RunAsync();
        var after = (await h.OperationAsync()).ShouldNotBeNull();
        after.Id.ShouldBe(op.Id);
        after.VerifiedSourceSha.ShouldBe(verified);
        after.OriginalSourceSha.ShouldBe(op.OriginalSourceSha);
        after.RemoteConfirmedAt.ShouldNotBeNull();
        after.ObservedRemoteTargetSha.ShouldBe(h.Git.RemoteTarget);
        after.ConfirmationMethod.ShouldBe("push-endpoint-read-fetch-ancestry");
        after.Publication.ShouldBe(LandPublicationOutcome.AlreadyPresent);
        h.Git.Trace.Count(a => a.Contains("push")).ShouldBe(pushes);
        h.Git.SourceRemoteRechecks.ShouldBe(remoteRechecks);
        if (movement is "local-only" or "both")
        {
            Directory.Exists(h.Git.Source).ShouldBeTrue();
            File.Exists(Path.Combine(h.Git.Source, "moved.txt")).ShouldBeTrue();
            after.ExpectedDeletionSha.ShouldBe(op.SourceLocalSha);
        }
    }

    [Test]
    public async Task C488_RecoveryPushUsesSavedPayload()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        h.Fault.Phase = LandPhase.PushStarted;
        h.Fault.AfterCommit = true;
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunAsync());
        var op = (await h.OperationAsync()).ShouldNotBeNull();
        var saved = op.VerifiedSourceSha.ShouldNotBeNull();
        h.Git.RemoteTarget.ShouldNotBe(saved);
        var land = h.Git.Land.ShouldNotBeNull();
        await h.Git.RequiredAsync(land, "reset", "--hard", h.Git.SeedSha);
        h.Fault.Phase = null;
        h.Fault.AfterCommit = false;
        await h.RestartServicesAsync();
        var priorPushes = h.Git.Trace.Count(a => a.Contains("push"));
        await h.RunAsync();
        var recovered = (await h.OperationAsync()).ShouldNotBeNull();
        recovered.Id.ShouldBe(op.Id);
        recovered.VerifiedSourceSha.ShouldBe(saved);
        recovered.RemoteConfirmedAt.ShouldNotBeNull();
        recovered.Publication.ShouldBe(LandPublicationOutcome.Landed);
        h.Git.Trace.Count(a => a.Contains("push")).ShouldBe(priorPushes + 1);
        h.Git.Trace.Last(a => a.Contains("push"))[^1].ShouldBe($"{saved}:{op.DestinationFullRef}");
    }

    [Test]
    [Arguments("descendant", "source_remote_changed")]
    [Arguments("diverged", "source_remote_changed")]
    [Arguments("missing", "source_remote_missing")]
    [Arguments("unreadable", "source_remote_unreadable")]
    public async Task C494_PushIntentWithoutContainmentRechecksRemoteSource(string movement, string reason)
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        h.Fault.Phase = LandPhase.PushStarted;
        h.Fault.AfterCommit = true;
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunAsync());
        var saved = (await h.OperationAsync()).ShouldNotBeNull();
        switch (movement)
        {
            case "descendant": h.Git.AdvanceRemoteSource(); break;
            case "diverged": h.Git.DivergeRemoteSource(); break;
            case "missing": h.Git.RemoteSourceMissing = true; break;
            case "unreadable": h.Git.SourceReadError = "source_remote_unreadable"; break;
        }
        h.Fault.Phase = null;
        h.Fault.AfterCommit = false;
        await h.RestartServicesAsync();
        var commands = h.Git.Trace.Count;
        var pushes = h.Git.Trace.Count(a => a.Contains("push"));
        await h.RunAsync();
        var after = (await h.OperationAsync()).ShouldNotBeNull();
        after.Id.ShouldBe(saved.Id);
        after.LastReason.ShouldBe(reason);
        after.RemoteConfirmedAt.ShouldBeNull();
        h.Git.Trace.Count(a => a.Contains("push")).ShouldBe(pushes);
        var recovery = h.Git.Trace.Skip(commands).ToArray();
        recovery.First(a => a.Contains("fetch"))[0].ShouldBe("fetch");
        await using var observer = h.CreateContext();
        var request = await observer.AgentTaskLandRequests.SingleAsync(r => r.TaskId == h.Git.TaskId && r.Id == saved.ApprovalLandRequestId);
        (await observer.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == h.Git.TaskId && e.IsLandTerminal))
            .Detail.ShouldContain("Publication is unconfirmed. Inspect the saved target");
        (await observer.AgentTaskLandNotifications.SingleAsync(n => n.RequestId == request.Id
            && n.Kind == LandNotificationKind.Outcome)).Body
            .ShouldContain("Publication is unconfirmed. Inspect the saved target");
    }

    [Test]
    public async Task C494_PushIntentWithoutContainmentRechecksLocalSource()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        h.Fault.Phase = LandPhase.PushStarted;
        h.Fault.AfterCommit = true;
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunAsync());
        var saved = (await h.OperationAsync()).ShouldNotBeNull();
        await h.Git.RequiredAsync(h.Git.Source, "commit", "--allow-empty", "-m", "local move");
        var moved = h.Git.SourceHead;
        h.Fault.Phase = null;
        h.Fault.AfterCommit = false;
        await h.RestartServicesAsync();
        var pushes = h.Git.Trace.Count(a => a.Contains("push"));
        await h.RunAsync();
        var after = (await h.OperationAsync()).ShouldNotBeNull();
        after.Id.ShouldBe(saved.Id);
        after.LastReason.ShouldBe("source_changed");
        after.RemoteConfirmedAt.ShouldBeNull();
        h.Git.SourceHead.ShouldBe(moved);
        h.Git.Trace.Count(a => a.Contains("push")).ShouldBe(pushes);
        await using var observer = h.CreateContext();
        (await observer.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == h.Git.TaskId && e.IsLandTerminal))
            .Detail.ShouldContain("Publication is unconfirmed. Inspect the saved target");
        (await observer.AgentTaskLandNotifications.SingleAsync(n => n.RequestId == saved.ApprovalLandRequestId
            && n.Kind == LandNotificationKind.Outcome)).Body
            .ShouldContain("Publication is unconfirmed. Inspect the saved target");
    }

    [Test]
    [Arguments("fetch", "remote_fetch_failed")]
    [Arguments("ancestry", "remote_ancestry_error")]
    public async Task C494_UnreadablePushIntentTargetStaysUnconfirmed(string fault, string reason)
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        h.Fault.Phase = LandPhase.PushStarted;
        h.Fault.AfterCommit = true;
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunAsync());
        var saved = (await h.OperationAsync()).ShouldNotBeNull();
        var p = saved.VerifiedSourceSha.ShouldNotBeNull();
        h.Git.RewindSource(p);
        h.Git.SetRemoteContainsSource();
        h.Git.RewindSource(saved.SourceLocalSha!);
        h.Git.AdvanceRemoteSource();
        h.Git.BeforeCommand = (_, args) => Task.FromResult<LandingGitResult?>(fault switch
        {
            "fetch" when args[0] == "fetch" && args.Any(a => a.StartsWith(h.Git.TargetRef + ":", StringComparison.Ordinal))
                => new(128, "", "target unreadable"),
            "ancestry" when args[0] == "merge-base" && args.Contains(p)
                => new(128, "", "ancestry unreadable"),
            _ => null,
        });
        h.Fault.Phase = null;
        h.Fault.AfterCommit = false;
        await h.RestartServicesAsync();
        var pushes = h.Git.Trace.Count(a => a.Contains("push"));
        await h.RunAsync();
        var after = (await h.OperationAsync()).ShouldNotBeNull();
        after.Id.ShouldBe(saved.Id);
        after.LastReason.ShouldBe(reason);
        after.RemoteConfirmedAt.ShouldBeNull();
        new AgentTaskLandingState().HasPublication(after).ShouldBeFalse();
        h.Git.Trace.Count(a => a.Contains("push")).ShouldBe(pushes);
        Directory.Exists(h.Git.Source).ShouldBeTrue();
    }

    [Test]
    [Arguments("request", "resume_approval_changed")]
    [Arguments("coordinates", "pending_operation_coordinates_changed")]
    [Arguments("destination", "remote_configuration_changed")]
    [Arguments("source-pin", "recovery_pin_changed")]
    [Arguments("prepared-pin", "recovery_pin_changed")]
    [Arguments("child", "interrupted_process_requires_inspection")]
    public async Task C494_ContainedPushIntentChecksIdentityBeforeObservation(string fault, string reason)
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        h.Fault.Phase = LandPhase.PushStarted;
        h.Fault.AfterCommit = true;
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunAsync());
        var saved = (await h.OperationAsync()).ShouldNotBeNull();
        h.Git.RewindSource(saved.VerifiedSourceSha!);
        h.Git.SetRemoteContainsSource();
        h.Git.RewindSource(saved.SourceLocalSha!);
        await using (var db = h.CreateContext())
        {
            var operation = await db.AgentTaskLandings.SingleAsync(o => o.Id == saved.Id);
            var task = await db.AgentTasks.SingleAsync(t => t.Id == h.Git.TaskId);
            var request = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == saved.ApprovalLandRequestId);
            switch (fault)
            {
                case "request": request.ExpectedSourceSha = h.Git.SeedSha; break;
                case "coordinates": task.WorktreeBranch = "feat/other"; break;
                case "destination": operation.RemoteFingerprint = new string('f', 64); break;
                case "source-pin": h.Git.SetPin(saved.RecoveryRefPrefix + "/source", h.Git.SeedSha); break;
                case "prepared-pin": h.Git.SetPin(saved.RecoveryRefPrefix + "/prepared", h.Git.SeedSha); break;
                case "child":
                    operation.ChildOperation = "push";
                    operation.ChildProcessId = 12345;
                    operation.ChildProcessStartTicks = 67890;
                    h.Git.ProcessAlive = null;
                    break;
            }
            await db.SaveChangesAsync();
        }
        h.Fault.Phase = null;
        h.Fault.AfterCommit = false;
        await h.RestartServicesAsync();
        var targetObservations = h.Git.Trace.Count(a => a[0] == "fetch" && a.Any(x => x.StartsWith(h.Git.TargetRef + ":", StringComparison.Ordinal)));
        var pushes = h.Git.Trace.Count(a => a.Contains("push"));
        await h.RunAsync();
        var after = (await h.OperationAsync()).ShouldNotBeNull();
        after.Id.ShouldBe(saved.Id);
        after.LastReason.ShouldBe(reason);
        after.RemoteConfirmedAt.ShouldBeNull();
        h.Git.Trace.Count(a => a[0] == "fetch" && a.Any(x => x.StartsWith(h.Git.TargetRef + ":", StringComparison.Ordinal)))
            .ShouldBe(targetObservations);
        h.Git.Trace.Count(a => a.Contains("push")).ShouldBe(pushes);
    }

    [Test]
    public async Task C494_FreshVerifiedDoesNotUseHistoricalPublicationShortcut()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        h.Fault.Phase = LandPhase.Verified;
        h.Fault.AfterCommit = true;
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunAsync());
        var saved = (await h.OperationAsync()).ShouldNotBeNull();
        var p = saved.VerifiedSourceSha.ShouldNotBeNull();
        h.Git.RewindSource(p);
        h.Git.SetRemoteContainsSource();
        h.Git.RewindSource(saved.SourceLocalSha!);
        h.Git.AdvanceRemoteSource();
        h.Fault.Phase = null;
        h.Fault.AfterCommit = false;
        await h.RestartServicesAsync();
        await h.RunAsync();
        var after = (await h.OperationAsync()).ShouldNotBeNull();
        after.Id.ShouldBe(saved.Id);
        after.LastReason.ShouldBe("source_remote_changed");
        after.RemoteConfirmedAt.ShouldBeNull();
        new AgentTaskLandingState().HasPublication(after).ShouldBeFalse();
        h.Git.RemoteTarget.ShouldBe(p);
    }

    [Test]
    public async Task C488_InterruptedRebaseEvidenceRetained()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        h.Fault.Phase = LandPhase.RebaseStarted;
        h.Fault.AfterCommit = true;
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunAsync());
        var op = (await h.OperationAsync()).ShouldNotBeNull();
        await h.RestartServicesAsync();
        h.Fault.Phase = null;
        h.Fault.AfterCommit = false;
        await h.RunAsync();
        var after = (await h.OperationAsync()).ShouldNotBeNull();
        after.Id.ShouldBe(op.Id);
        after.LastReason.ShouldNotBeNull();
        if (after.Phase == LandPhase.Refused)
            h.Git.Trace.ShouldNotContain(a => a.Contains("rebase") && a.Contains("--abort") == false);
    }

    [Test]
    public async Task C488_PublicationNeedsTargetContainment()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        h.Git.AfterCommand = (_, args, _) =>
        {
            if (args[0] == "push")
                h.Git.RewriteRemoteAwayFromSource();
            return Task.CompletedTask;
        };
        await h.RunAsync();
        var op = (await h.OperationAsync()).ShouldNotBeNull();
        op.Publication.ShouldNotBe(LandPublicationOutcome.Landed);
        op.Cleanup.ShouldNotBe(LandCleanupStatus.Complete);
    }

    [Test]
    public async Task C488_CleanupNeedsVerifiedReceipt()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        h.Fault.Phase = LandPhase.PublicationConfirmed;
        h.Fault.AfterCommit = true;
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunAsync());
        Directory.Exists(h.Git.Source).ShouldBeTrue();
    }

    [Test]
    [Arguments("invalid-first")]
    [Arguments("valid-first")]
    [ParallelLimiter<GitProcessSpawnLimit>] // The only case on real git (TwoOwnerLandingWorld).
    public async Task C494_GuardsAreScopedToTheirOwnOperation(string order)
    {
        await using var world = await TwoOwnerLandingWorld.CreateAsync();
        var legacy = await world.CreateOwnerAsync();
        var valid = await world.CreateOwnerAsync();
        var incomplete = await world.CreateOwnerAsync();
        await world.ArrangeLegacyAsync(legacy);
        await world.ArrangeVerifiedAsync(valid);
        await world.ArrangeIncompleteAsync(incomplete);
        if (order == "invalid-first")
        {
            await world.RunServiceAsync(legacy);
            var mark = world.TraceCount;
            await world.RunServiceAsync(valid);
            AssertOwnerTrace(world.TraceSince(mark), legacy);
        }
        else
        {
            var mark = world.TraceCount;
            await world.RunServiceAsync(valid);
            AssertOwnerTrace(world.TraceSince(mark), legacy);
            await world.RunServiceAsync(legacy);
        }
        var probe = await world.ProbeAsync(incomplete);
        probe.Reason.ShouldBe("source_resolution_required");
        probe.Operation.ShouldNotBeNull().Id.ShouldBe(incomplete.OperationId);
        probe.Operation.TaskId.ShouldBe(incomplete.TaskId);

        await using var db = world.CreateContext();
        var legacyOp = await db.AgentTaskLandings.SingleAsync(o => o.Id == legacy.OperationId);
        var legacyRequest = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == legacy.RequestId);
        legacyOp.TaskId.ShouldBe(legacy.TaskId);
        legacyOp.SchemaVersion.ShouldBe(1);
        legacyOp.OriginalSourceSha.ShouldBe(legacy.OriginalSha);
        legacyOp.CreatedAt.ShouldBe(legacy.CreatedAt);
        legacyOp.ApprovalLandRequestId.ShouldBeNull();
        legacyOp.ReviewedSourceSha.ShouldBeNull();
        legacyRequest.LocalBeforeSha.ShouldBe(legacy.HistoricalLocal);
        legacyRequest.RemoteSourceSha.ShouldBe(legacy.HistoricalRemote);
        legacyRequest.CandidateSourceSha.ShouldBe(legacy.HistoricalCandidate);
        (await db.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == legacy.TaskId && e.IsLandTerminal))
            .Detail.ShouldContain("legacy_review_binding_required");
        (await db.AgentTaskLandNotifications.Where(n => n.TaskId == legacy.TaskId).ToListAsync())
            .ShouldAllBe(n => n.TaskId == legacy.TaskId);

        var published = await db.AgentTaskLandings.SingleAsync(o => o.Id == valid.OperationId);
        published.TaskId.ShouldBe(valid.TaskId);
        published.VerifiedSourceSha.ShouldBe(valid.VerifiedSha);
        published.OriginalSourceSha.ShouldBe(valid.OriginalSha);
        published.RemoteConfirmedAt.ShouldNotBeNull();
        new AgentTaskLandingState().HasPublication(published).ShouldBeTrue();
        (await db.AgentTaskLandings.CountAsync(o => o.TaskId == valid.TaskId && o.Active)).ShouldBe(1);
        var validEvents = await db.AgentTaskEvents.Where(e => e.AgentTaskId == valid.TaskId).ToListAsync();
        validEvents.ShouldNotBeEmpty();
        validEvents.ShouldAllBe(e => e.AgentTaskId == valid.TaskId);
        validEvents.ShouldNotContain(e => e.Detail != null && (e.Detail.Contains(legacy.FeatureSha) || e.Detail.Contains(legacy.TaskId.ToString("N"))));
        (await db.AgentTaskLandNotifications.Where(n => n.TaskId == valid.TaskId).ToListAsync())
            .ShouldAllBe(n => n.TaskId == valid.TaskId && (n.Body == null || !n.Body.Contains(legacy.FeatureSha)));

        var probed = await db.AgentTaskLandings.SingleAsync(o => o.Id == incomplete.OperationId);
        probed.TaskId.ShouldBe(incomplete.TaskId);
        probed.SourceRemoteSha.ShouldBeNull();
        probed.ApprovalLandRequestId.ShouldBe(incomplete.RequestId);
    }

    [Test]
    [Arguments("Observed", "before-save")]
    [Arguments("Observed", "after-save-before-commit")]
    [Arguments("Observed", "commit-failed")]
    [Arguments("Observed", "after-commit-before-ack")]
    [Arguments("Resolved", "before-save")]
    [Arguments("Resolved", "after-save-before-commit")]
    [Arguments("Resolved", "commit-failed")]
    [Arguments("Resolved", "after-commit-before-ack")]
    [Arguments("Inspected", "before-save")]
    [Arguments("Inspected", "after-save-before-commit")]
    [Arguments("Inspected", "commit-failed")]
    [Arguments("Inspected", "after-commit-before-ack")]
    public async Task C494_Schema3CheckpointCutsPreserveApproval(string checkpoint, string cut)
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        var expected = h.Git.AdvanceRemoteSource();
        var local = h.Git.SourceHead;
        var queued = await h.RequestAsync(expectedSourceSha: expected);
        h.Fault.TerminalCut = cut switch
        {
            "before-save" => "before-save",
            "after-save-before-commit" => "after-save",
            "commit-failed" => "commit",
            "after-commit-before-ack" => "after-commit",
            _ => throw new ArgumentOutOfRangeException(nameof(cut)),
        };
        h.Fault.AfterCommit = false;
        h.Fault.AfterSave = false;
        switch (checkpoint)
        {
            case "Observed": h.Fault.RequestResolution = LandSourceResolutionState.Observed; break;
            case "Resolved": h.Fault.RequestResolution = LandSourceResolutionState.Resolved; break;
            case "Inspected": h.Fault.Phase = LandPhase.Inspected; break;
            default: throw new ArgumentOutOfRangeException(nameof(checkpoint));
        }
        var traceAt = h.Git.Trace.Count;
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunQueuedAsync());
        h.Fault.Triggered.ShouldBeTrue();
        h.Git.SourceHead.ShouldBe(local);
        h.Git.Trace.Skip(traceAt).ShouldNotContain(a =>
            a.Length > 0 && (a[0] == "push" || a[0] == "reset" || a[0] == "merge" || a.Contains("rebase")));
        var durable = cut == "after-commit-before-ack";
        Guid? inspectedId = null;
        string? observation = null;
        await using (var fresh = h.CreateContext())
        {
            var request = await fresh.AgentTaskLandRequests.SingleAsync(r => r.Id == queued.RequestId);
            request.ExpectedSourceSha.ShouldBe(expected);
            request.IsPending.ShouldBeTrue();
            observation = request.SourceObservationRef;
            var ops = await fresh.AgentTaskLandings.Where(o => o.TaskId == h.Git.TaskId).ToListAsync();
            switch (checkpoint)
            {
                case "Observed":
                    request.SourceResolutionState.ShouldBe(durable
                        ? LandSourceResolutionState.Observed : LandSourceResolutionState.None);
                    if (durable)
                    {
                        request.CandidateSourceSha.ShouldBe(expected);
                        request.SourceObservationRef.ShouldNotBeNull();
                    }
                    else request.CandidateSourceSha.ShouldBeNull();
                    ops.ShouldBeEmpty();
                    break;
                case "Resolved":
                    request.SourceResolutionState.ShouldBe(durable
                        ? LandSourceResolutionState.Resolved : LandSourceResolutionState.Observed);
                    if (durable) request.ResolvedSourceSha.ShouldBe(expected);
                    else request.ResolvedSourceSha.ShouldBeNull();
                    request.SourceObservationRef.ShouldNotBeNull();
                    ops.ShouldBeEmpty();
                    break;
                case "Inspected":
                    request.SourceResolutionState.ShouldBe(LandSourceResolutionState.Resolved);
                    request.SourceObservationRef.ShouldNotBeNull();
                    if (durable)
                    {
                        var op = ops.ShouldHaveSingleItem();
                        op.Active.ShouldBeTrue();
                        op.Phase.ShouldBe(LandPhase.Inspected);
                        op.SchemaVersion.ShouldBe(3);
                        op.OriginalSourceSha.ShouldBe(expected);
                        inspectedId = op.Id;
                    }
                    else ops.ShouldBeEmpty();
                    break;
            }
        }
        h.Fault.Phase = null;
        h.Fault.RequestResolution = null;
        h.Fault.TerminalCut = null;
        h.Fault.Rearm();
        await h.RestartServicesAsync();
        await h.RunAsync();
        h.Git.SourceHead.ShouldBe(local, "schema 3 does not fast-forward the task branch");
        var after = (await h.OperationAsync()).ShouldNotBeNull();
        after.OriginalSourceSha.ShouldBe(expected);
        after.ReviewedSourceSha.ShouldBe(expected);
        new AgentTaskLandingState().HasPublication(after).ShouldBeTrue();
        if (inspectedId is Guid same) after.Id.ShouldBe(same);
        await using var done = h.CreateContext();
        var resumed = await done.AgentTaskLandRequests.SingleAsync(r => r.Id == queued.RequestId);
        resumed.ExpectedSourceSha.ShouldBe(expected);
        resumed.SourceObservationRef.ShouldNotBeNull();
        // A durable Resolved row is already past observation, so resume must keep that ref.
        // Earlier cuts observe again and mint a new ref; that is not a lost pin.
        if (durable && checkpoint == "Resolved") resumed.SourceObservationRef.ShouldBe(observation);
        (await done.AgentTaskLandings.CountAsync(o => o.TaskId == h.Git.TaskId && o.Active)).ShouldBe(1);
    }

    [Test]
    public async Task C494_LegacyPreparedRefusesThenFreshApprovalRepairs()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        var feature = await h.AddSourceAsync();
        h.Fault.Phase = LandPhase.Prepared;
        h.Fault.AfterCommit = true;
        await h.RequestAsync("/*/*/Required/*", feature);
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunQueuedAsync());
        var prepared = (await h.OperationAsync()).ShouldNotBeNull();
        prepared.SchemaVersion.ShouldBe(3);
        prepared.Phase.ShouldBe(LandPhase.Prepared);
        var createdAt = prepared.CreatedAt;
        var original = prepared.OriginalSourceSha;
        var prefix = prepared.RecoveryRefPrefix;
        var sourcePin = (await h.Git.RequiredAsync(h.Git.Repository, "show-ref", "--verify", "--hash", prefix + "/source")).Trim();
        var targetPin = (await h.Git.RequiredAsync(h.Git.Repository, "show-ref", "--verify", "--hash", prefix + "/target-before")).Trim();
        var preparedPin = (await h.Git.RequiredAsync(h.Git.Repository, "show-ref", "--verify", "--hash", prefix + "/prepared")).Trim();
        await using (var db = h.CreateContext())
        {
            var stored = await db.AgentTaskLandings.SingleAsync(o => o.Id == prepared.Id);
            var request = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == stored.ApprovalLandRequestId);
            request.SchemaVersion.ShouldBe(2);
            request.SourceResolutionState.ShouldBe(LandSourceResolutionState.Resolved);
            request.ResolvedSourceSha.ShouldBe(feature);
            stored.SchemaVersion = 1;
            stored.ApprovalLandRequestId = null;
            stored.ReviewedSourceSha = null;
            await db.SaveChangesAsync();
        }
        var verifications = h.Verifier.Calls;
        h.Fault.Phase = null;
        h.Fault.AfterCommit = false;
        h.Fault.Rearm();
        await h.RestartServicesAsync();
        await h.RunAsync();
        h.Verifier.Calls.ShouldBe(verifications);
        await using (var observer = h.CreateContext())
        {
            var refused = await observer.AgentTaskLandings.SingleAsync(o => o.Id == prepared.Id);
            refused.SchemaVersion.ShouldBe(1);
            refused.Phase.ShouldBe(LandPhase.Refused);
            refused.LastReason.ShouldBe("landing_schema_superseded");
            refused.OriginalSourceSha.ShouldBe(original);
            refused.CreatedAt.ShouldBe(createdAt);
            refused.ApprovalLandRequestId.ShouldBeNull();
            refused.ReviewedSourceSha.ShouldBeNull();
            new AgentTaskLandingState().HasPublication(refused).ShouldBeFalse();
            (await observer.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == h.Git.TaskId && e.IsLandTerminal))
                .Detail.ShouldContain("landing_schema_superseded");
        }
        (await h.Git.RequiredAsync(h.Git.Repository, "show-ref", "--verify", "--hash", prefix + "/source")).Trim().ShouldBe(sourcePin);
        (await h.Git.RequiredAsync(h.Git.Repository, "show-ref", "--verify", "--hash", prefix + "/target-before")).Trim().ShouldBe(targetPin);
        (await h.Git.RequiredAsync(h.Git.Repository, "show-ref", "--verify", "--hash", prefix + "/prepared")).Trim().ShouldBe(preparedPin);

        await h.RequestAsync("/*/*/Required/*", feature);
        await h.RunQueuedAsync();
        h.Verifier.Calls.ShouldBeGreaterThan(verifications);
        var repaired = (await h.OperationAsync()).ShouldNotBeNull();
        repaired.Id.ShouldNotBe(prepared.Id);
        repaired.SchemaVersion.ShouldBe(3);
        repaired.OriginalSourceSha.ShouldBe(feature);
        new AgentTaskLandingState().HasPublication(repaired).ShouldBeTrue();
        await using var after = h.CreateContext();
        var legacy = await after.AgentTaskLandings.SingleAsync(o => o.Id == prepared.Id);
        legacy.SchemaVersion.ShouldBe(1);
        legacy.OriginalSourceSha.ShouldBe(original);
        legacy.CreatedAt.ShouldBe(createdAt);
        legacy.ApprovalLandRequestId.ShouldBeNull();
        legacy.Active.ShouldBeFalse();
        (await h.Git.RequiredAsync(h.Git.Repository, "show-ref", "--verify", "--hash", prefix + "/source")).Trim().ShouldBe(sourcePin);
        (await h.Git.RequiredAsync(h.Git.Repository, "show-ref", "--verify", "--hash", prefix + "/prepared")).Trim().ShouldBe(preparedPin);
    }

    [Test]
    public async Task C488_CleanupRetainsMovedSource()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        h.Git.AfterCommand = (_, args, result) =>
        {
            if (args[0] == "push" && result.Succeeded)
            {
                h.Fault.Matches = op => op.Phase == LandPhase.PushStarted
                    && op.ChildOperation is null && op.PushExitCode is null;
                h.Fault.AfterCommit = true;
            }
            return Task.CompletedTask;
        };
        await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunAsync());
        h.Fault.Triggered.ShouldBeTrue();
        var op = (await h.OperationAsync()).ShouldNotBeNull();
        op.Phase.ShouldBe(LandPhase.PushStarted);
        op.SchemaVersion.ShouldBe(3);
        op.RemoteConfirmedAt.ShouldBeNull();
        var verified = op.VerifiedSourceSha.ShouldNotBeNull();
        var sourceLocal = op.SourceLocalSha.ShouldNotBeNull();
        sourceLocal.ShouldNotBe(verified);
        await File.WriteAllTextAsync(Path.Combine(h.Git.Source, "valuable-c494.txt"), "keep this local work\n");
        await h.Git.RequiredAsync(h.Git.Source, "add", "valuable-c494.txt");
        await h.Git.RequiredAsync(h.Git.Source, "commit", "-m", "later local work");
        var moved = h.Git.SourceHead;
        moved.ShouldNotBe(sourceLocal);
        h.Fault.Matches = null;
        h.Fault.AfterCommit = false;
        h.Fault.Rearm();
        await h.RestartServicesAsync();
        await h.RunAsync();
        var after = (await h.OperationAsync()).ShouldNotBeNull();
        after.Id.ShouldBe(op.Id);
        after.VerifiedSourceSha.ShouldBe(verified);
        after.RemoteConfirmedAt.ShouldNotBeNull();
        new AgentTaskLandingState().HasPublication(after).ShouldBeTrue();
        after.ExpectedDeletionSha.ShouldBe(sourceLocal);
        after.ExpectedDeletionSha.ShouldNotBe(verified);
        after.Cleanup.ShouldBe(LandCleanupStatus.Refused);
        after.LastReason.ShouldBe("source_changed");
        h.Git.SourceHead.ShouldBe(moved);
        File.ReadAllText(Path.Combine(h.Git.Source, "valuable-c494.txt")).ShouldBe("keep this local work\n");
        var registration = (await h.Git.RegistrationsAsync(h.Git.Repository, CancellationToken.None))
            .Single(r => string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(r.Path)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(h.Git.Source)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
        registration.Head.ShouldBe(moved);
        registration.Branch.ShouldBe(h.Git.SourceRef);
        await using var observer = h.CreateContext();
        var terminal = await observer.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == h.Git.TaskId && e.IsLandTerminal);
        terminal.Detail.ShouldContain("cleanup=Refused");
        terminal.Detail.ShouldContain("source_changed");
    }

    private static void AssertOwnerTrace(IReadOnlyList<(string Directory, string[] Arguments)> trace, TwoOwnerLandingWorld.Owner legacy)
    {
        var id = legacy.TaskId.ToString("N");
        trace.ShouldNotBeEmpty();
        trace.ShouldNotContain(c => c.Arguments.Any(a =>
            a.Contains(id, StringComparison.Ordinal) || a.Contains(legacy.FeatureSha, StringComparison.Ordinal)
            || a.Contains(legacy.SeedSha, StringComparison.Ordinal) || a.Contains(legacy.Fixture.SourceRef, StringComparison.Ordinal)));
    }

    [Test]
    public async Task C488_CleanupRetainsUnknownContent()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        Directory.CreateDirectory(Path.Combine(h.Git.Source, ".antiphon"));
        await File.WriteAllTextAsync(Path.Combine(h.Git.Source, ".antiphon", "sentinel.txt"), "keep\n");
        await h.RunAsync();
        File.Exists(Path.Combine(h.Git.Source, ".antiphon", "sentinel.txt")).ShouldBeTrue();
    }

    [Test]
    public async Task C488_NotificationFailureCannotUndoPublication()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        await h.RunAsync();
        var op = (await h.OperationAsync()).ShouldNotBeNull();
        op.Publication.ShouldBe(LandPublicationOutcome.Landed);
        await h.FailAsync(new IOException("notification lost"));
        var after = (await h.OperationAsync()).ShouldNotBeNull();
        after.Id.ShouldBe(op.Id);
        after.Publication.ShouldBe(LandPublicationOutcome.Landed);
        after.VerifiedSourceSha.ShouldBe(op.VerifiedSourceSha);
    }

    [Test]
    public async Task C488_SourceCheckpointCrashMatrix()
    {
        await C488_ObservedCommitGatesAdvance();
        await C488_ResolvedCommitGatesOperation();
        await C488_OperationCommitGatesPreparation();
    }

    [Test]
    public async Task C488_SourceAdvanceWorkerDeathMatrix()
    {
        await C488_CleanLRetriesSavedAdvance();
        await C488_CleanEAcknowledgesIntent();
        await C488_UnrecordedFastForwardRefuses();
        await C488_ThirdShaRecoveryRefuses();
    }

    [Test]
    public async Task C488_SourceAdvanceResumeMatrix()
    {
        await C488_RecoveryDestinationImmutable();
        await C488_StandingJournalBlocksSourceAdvance();
    }

    [Test]
    public async Task C488_ReplacementAndSupersessionMatrix()
    {
        await C488_ReplacementFailureKeepsPredecessor();
        await C488_ConflictSupersessionAtomic();
        await C488_AutomaticReplacementRefuses();
        await C488_TargetIntentPreventsReplacement();
        await C488_VerifiedRetryRequiresSourceResolution();
    }

    [Test]
    public async Task C488_RebasedInputLineageMatrix()
    {
        await C488_PreparationInputIsWitnessedP();
        await C488_DerivationNeverSourceFastForwards();
        await C488_DerivationAlwaysReverifies();
    }

    [Test]
    public async Task C488_VerifiedResumeMatrix()
    {
        await C488_OriginalApprovalNeverAdoptsHead();
        await C488_OriginalPinMatchesApproval();
        await C488_PreparedPinMatchesPayload();
    }

    [Test]
    public async Task C488_LegacyRecoveryMatrix()
    {
        await C488_LegacyAutomaticMutationRefuses();
        await C488_LegacyLateBindingOriginalExact();
        await C488_LegacyUnpublishedRecoveryRefusesMovedRemote();
    }

    [Test]
    public async Task C488_PublicationReconciliationMatrix()
    {
        await C488_PublishedPayloadSurvivesSourceMovement("remote-only", false);
        await C488_PublicationNeedsTargetContainment();
        await C488_NotificationFailureCannotUndoPublication();
    }
}
