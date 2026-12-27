using LibGit2Sharp;
using Git = LibGit2Sharp;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class AgentTaskLandAdoptionTests
{
    private sealed record Publication(string Target, string Owner, string Merge, string Tree,
        string Other, string Unrelated, Guid HelperId, string HelperRef, string HelperPath);

    private static async Task<Publication> SeedPublicationAsync(LandingSafetyHarness h, bool helper, bool unrelated = false)
    {
        await h.InitializeAsync();
        var f = h.Fixture;
        var helperId = Guid.NewGuid();
        var helperRef = $"refs/heads/feat/card-task-{helperId:N}";
        var helperPath = Path.Combine(f.Root, "trees", "resolver");
        using var repo = new Git.Repository(f.Source);
        var seed = repo.Head.Tip;
        var author = new Git.Signature("fixture", "fixture@example.invalid", DateTimeOffset.UtcNow);
        Git.Commit Change(string text, params Git.Commit[] parents)
        {
            using var bytes = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text + "\n"));
            var definition = Git.TreeDefinition.From(seed.Tree);
            definition.Add("keep.txt", repo.ObjectDatabase.CreateBlob(bytes), Git.Mode.NonExecutableFile);
            return repo.ObjectDatabase.CreateCommit(author, author, text, repo.ObjectDatabase.CreateTree(definition), parents, false);
        }

        var t = Change("target", seed);
        var r = Change("owner", seed);
        var m = Change("resolved", t, r);
        var x = unrelated ? Change("sibling", seed) : r;
        var u = unrelated ? Change("unrelated", t, x) : m;
        repo.Reset(Git.ResetMode.Hard, r);
        var specs = new List<string> { "push", "origin", $"{t.Sha}:{f.TargetRef}", $"{(helper ? r : m).Sha}:{f.SourceRef}" };
        if (helper)
        {
            await f.RequiredAsync(f.Repository, "worktree", "add", "-b", helperRef[11..], helperPath, u.Sha);
            specs.Add(helperRef);
            if (unrelated) specs.Add($"{m.Sha}:refs/heads/fixture-merge");
        }
        await f.RequiredAsync(f.Repository, specs.ToArray());
        f.Git.Trace.Clear();
        return new(t.Sha, r.Sha, m.Sha, m.Tree.Sha, x.Sha, u.Sha, helperId, helperRef, helperPath);
    }

    private static string? Tip(string path, string reference)
    {
        using var repo = new Git.Repository(path);
        return repo.Refs[reference]?.ResolveToDirectReference().TargetIdentifier;
    }

    private static string DetachedHead(LandingSafetyHarness h)
    {
        using var repo = new Git.Repository(h.Verifier.Invocations.Single().Worktree);
        repo.Info.IsHeadDetached.ShouldBeTrue();
        return repo.Head.Tip.Sha;
    }

    private static void AssertPublication(LandingSafetyHarness h, Publication g, AgentTaskLanding op)
    {
        var f = h.Fixture;
        using var remote = new Git.Repository(f.Remote);
        var tip = remote.Branches["master"].Tip;
        tip.Sha.ShouldBe(g.Merge);
        tip.Tree.Sha.ShouldBe(g.Tree);
        ((Git.Blob)tip.Tree["keep.txt"].Target).GetContentText().ShouldBe("resolved\n");
        tip.Parents.Select(p => p.Sha).ShouldBe(new[] { g.Target, g.Owner });
        var push = f.Git.Trace.Single(a => GitSubcommand.Of(a) == "push" && a.Any(v => v.EndsWith(":" + f.TargetRef)));
        push.ShouldContain($"{g.Merge}:{f.TargetRef}");
        push.ShouldNotContain(v => v.StartsWith("--force") || v == "-f");
        Tip(f.Repository, f.TargetRef).ShouldBe(g.Merge);
        h.Verifier.Calls.ShouldBe(1);
        op.ApprovalKind.ShouldBe(LandApprovalKind.ReviewEvidence);
        op.ReviewedSourceSha.ShouldBe(g.Merge);
        op.TargetBeforeSha.ShouldBe(g.Target);
        op.LocalTargetBeforeSha.ShouldBe(f.SeedSha);
        op.SourcePinned.ShouldBeTrue();
        op.TargetPinned.ShouldBeTrue();
        op.PreparedPinned.ShouldBeTrue();
        op.PreparedAt.ShouldNotBeNull();
        op.RebaseStartedAt.ShouldBeNull();
        op.RebasedSourceSha.ShouldBe(g.Merge);
        op.VerifiedSourceSha.ShouldBe(g.Merge);
        op.ObservedRemoteTargetSha.ShouldBe(g.Merge);
        op.RemoteConfirmedAt.ShouldNotBeNull();
        new AgentTaskLandingState().HasPublication(op).ShouldBeTrue();
        op.Cleanup.ShouldBe(LandCleanupStatus.Complete, op.LastReason);
        Directory.Exists(f.Source).ShouldBeFalse();
    }

    [Test]
    public async Task C2605_PublishesReviewedResolutionIntact()
    {
        await using var h = new LandingSafetyHarness();
        var g = await SeedPublicationAsync(h, helper: false);
        Guid evidence;
        await using (var db = h.CreateContext())
            evidence = await AddReviewAsync(db, await db.AgentTasks.SingleAsync(), g.Merge);
        string? verified = null;
        h.Verifier.Barrier = () => { verified = DetachedHead(h); return Task.CompletedTask; };
        var request = await h.RequestAsync(expectedSourceSha: g.Merge, reviewEvidenceId: evidence);
        await h.RunQueuedAsync();

        Tip(h.Fixture.Remote, h.Fixture.TargetRef).ShouldBe(g.Merge);
        verified.ShouldBe(g.Merge);
        var op = (await h.OperationAsync()).ShouldNotBeNull();
        AssertPublication(h, g, op);
        op.ApprovalLandRequestId.ShouldBe(request.RequestId);
        op.ReviewEvidenceId.ShouldBe(evidence);
        op.SourceLocalSha.ShouldBe(g.Owner);
        op.ExpectedDeletionSha.ShouldBe(g.Owner);
        await using var check = h.CreateContext();
        var stages = await check.StageOutcomes.Where(s => s.SubjectTaskId == op.TaskId && s.Source == StageOutcomeSource.Server)
            .ToDictionaryAsync(s => s.Stage, s => s.Outcome);
        stages[OrchestrationStage.Rebase].ShouldBe(StageOutcomeKind.Skipped);
        stages[OrchestrationStage.Verify].ShouldBe(StageOutcomeKind.Clean);
        (await check.AgentTasks.AnyAsync(t => t.ParentTaskId == op.TaskId)).ShouldBeFalse();
        (await check.AgentTaskLandRequests.AnyAsync(r => r.IsPending)).ShouldBeFalse();
        (await check.AgentTaskEvents.AnyAsync(e => e.Type == AgentTaskEventType.Conflicted)).ShouldBeFalse();
        (await check.AgentTaskEvents.SingleAsync(e => e.LandRequestId == request.RequestId && e.IsLandTerminal))
            .Type.ShouldBe(AgentTaskEventType.Landed);
    }

    private sealed class DropRequest : LandDeliveryBoundary
    {
        public Guid? Dropped { get; private set; }
        public override bool DropWakeup(string boundary, Guid identity)
        {
            if (boundary != "land-request" || Dropped.HasValue) return false;
            Dropped = identity;
            return true;
        }
    }

    private static async Task<(Guid? Prior, Guid Evidence)> SeedHelperAsync(
        LandingSafetyHarness h, Publication g, string expected, bool prior)
    {
        var first = prior ? await h.RequestAsync(expectedSourceSha: g.Owner) : null;
        await using var db = h.CreateContext();
        var owner = await db.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId);
        var card = await AgentTaskLandApprovalRequestTests.SeedCardAsync(db);
        owner.CardId = card;
        owner.ProjectId = await db.Cards.Where(c => c.Id == card).Select(c => c.Board.ProjectId).SingleAsync();
        if (first is not null)
        {
            await AgentTaskLandApprovalRequestTests.SeedConflictAsync(db, owner, first.RequestId);
            await h.SweepAsync();
            h.Queue.PendingCount.ShouldBe(0);
        }
        else owner.Status = AgentTaskStatus.Blocked;
        var helper = new AgentTask
        {
            Id = g.HelperId, ParentTaskId = owner.Id, RootTaskId = owner.Id, CardId = card, ProjectId = owner.ProjectId,
            Title = "publish reviewed resolution", Goal = "resolve", Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Merge, Workspace = WorkspaceMode.Worktree, RepoPath = owner.RepoPath,
            WorkingDirectory = h.Fixture.Repository, WorktreePath = g.HelperPath, WorktreeBranch = g.HelperRef[11..],
            MergeTargetRef = "master", WorktreeBaseSha = g.Target, WorktreeBaseRequestedRef = g.Target,
            RequestedWorktreeBaseMode = RequestedWorktreeBaseMode.Target, Status = AgentTaskStatus.Failed,
            FailureReason = "merge_helper_unpublished", ReplyTo = AgentTaskReplyTo.None,
            CreatedAt = DateTime.UtcNow, CompletedAt = DateTime.UtcNow,
        };
        db.AgentTasks.Add(helper);
        return (first?.RequestId, await AddReviewAsync(db, helper, expected));
    }

    [Test]
    public async Task C2605_AdoptsFailedTargetHelper()
    {
        await using var h = new LandingSafetyHarness();
        var g = await SeedPublicationAsync(h, helper: true);
        var f = h.Fixture;
        var (prior, evidence) = await SeedHelperAsync(h, g, g.Merge, prior: true);
        var drop = new DropRequest();
        h.Boundary = drop;
        LandRequestResult? accepted = null;
        string? admission = null;
        try { accepted = await h.RequestAsync(expectedSourceSha: g.Merge, reviewEvidenceId: evidence, adoptFromTaskId: g.HelperId); }
        catch (ConflictException ex) { admission = ex.Code; }
        (accepted?.Status ?? admission).ShouldBe("queued");
        var id = accepted!.RequestId;
        drop.Dropped.ShouldBe(id);
        h.Queue.PendingCount.ShouldBe(0);
        await using (var db = h.CreateContext())
        {
            var old = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == prior);
            old.State.ShouldBe(LandRequestState.Superseded);
            old.IsPending.ShouldBeFalse();
            old.TerminalEventId.ShouldNotBeNull();
            (await db.AgentTaskLandRequests.SingleAsync(r => r.Id == id)).SupersedesRequestId.ShouldBe(prior);
        }

        await h.RestartServicesAsync();
        async Task SweepAsync()
        {
            await h.SweepAsync();
            h.Queue.Capture(DateTime.UtcNow).Waiting.Select(x => x.RequestId).ShouldBe(new Guid?[] { id });
        }
        await SweepAsync();
        var leases = h.Services.GetRequiredService<IRepositoryMutationLease>();
        await using (var held = await leases.TryAcquireAsync(f.Repository, default))
        {
            held.ShouldNotBeNull();
            await h.RunQueuedAsync();
            await using var db = h.CreateContext();
            var pending = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == id);
            pending.State.ShouldBe(LandRequestState.Held);
            pending.Attempt.ShouldBe(0);
            pending.RecoveryAdoptedAt.ShouldBeNull();
            Tip(f.Repository, f.SourceRef).ShouldBe(g.Owner);
            Tip(f.Remote, f.SourceRef).ShouldBe(g.Owner);
            Tip(f.Remote, f.TargetRef).ShouldBe(g.Target);
        }
        await SweepAsync();
        string? verified = null, ownerAtVerify = null;
        h.Verifier.Barrier = () =>
        {
            verified = DetachedHead(h);
            ownerAtVerify = Tip(f.Remote, f.SourceRef);
            return Task.CompletedTask;
        };
        await h.RunQueuedAsync();

        var ownerPush = f.Git.Trace.SingleOrDefault(a => GitSubcommand.Of(a) == "push" && a.Contains($"{g.Merge}:{f.SourceRef}"));
        ownerPush?.ShouldContain($"--force-with-lease={f.SourceRef}:{g.Owner}");
        await using var check = h.CreateContext();
        var request = await check.AgentTaskLandRequests.SingleAsync(r => r.Id == id);
        request.SourceRefusalReason.ShouldBeNull();
        var op = await check.AgentTaskLandings.SingleAsync(o => o.ApprovalLandRequestId == id);
        op.LastReason.ShouldBeNull();
        verified.ShouldBe(g.Merge);
        ownerAtVerify.ShouldBe(g.Merge);
        ownerPush.ShouldNotBeNull();
        f.Git.Trace.Count(a => GitSubcommand.Of(a) == "update-ref" && a.Contains(f.SourceRef)
            && a[^2] == g.Merge && a[^1] == g.Owner).ShouldBe(1);
        (await check.AgentTaskLandings.SingleAsync(o => o.ApprovalLandRequestId == prior)).Active.ShouldBeFalse();
        (await check.AgentTasks.SingleAsync(t => t.Id == f.TaskId)).Status.ShouldBe(AgentTaskStatus.Blocked);
        (await check.AgentTasks.SingleAsync(t => t.Id == g.HelperId)).Status.ShouldBe(AgentTaskStatus.Failed);
        request.RecoveryAdoptedAt.ShouldNotBeNull();
        request.RecoverySourceFingerprint.ShouldNotBeNullOrEmpty();
        request.RecoverySourceFingerprint.ShouldBe(op.RemoteFingerprint);
        request.RecoverySourceTaskId.ShouldBe(g.HelperId);
        request.RecoverySourceFullRef.ShouldBe(g.HelperRef);
        request.RecoveryStartBaseSha.ShouldBe(g.Target);
        request.ReviewEvidenceId.ShouldBe(evidence);
        op.RecoverySourceTaskId.ShouldBe(g.HelperId);
        op.RecoverySourceFullRef.ShouldBe(g.HelperRef);
        op.RecoveryStartBaseSha.ShouldBe(g.Target);
        op.ReviewEvidenceId.ShouldBe(evidence);
        op.RecoveryLocalBeforeSha.ShouldBe(g.Owner);
        op.RecoveryOwnerRemoteBeforeSha.ShouldBe(g.Owner);
        op.RecoveryOwnerRemoteAfterSha.ShouldBe(g.Merge);
        op.RecoveryRelationship.ShouldBe("Descendant");
        op.RecoveryPatchesContained.ShouldBe(true);
        var adoptions = await check.AgentTaskEvents.Where(e => e.Type == AgentTaskEventType.SourceAdopted).ToListAsync();
        adoptions.Count.ShouldBe(2);
        adoptions.Single(e => e.AgentTaskId == f.TaskId).LandRequestId.ShouldBe(id);
        adoptions.Single(e => e.AgentTaskId == g.HelperId).Detail.ShouldContain(id.ToString("N"));
        (await check.AgentTaskEvents.SingleAsync(e => e.LandRequestId == id && e.IsLandTerminal))
            .Type.ShouldBe(AgentTaskEventType.Landed);
        AssertPublication(h, g, op);
        Tip(f.Remote, g.HelperRef).ShouldBe(g.Merge);
        Tip(g.HelperPath, g.HelperRef).ShouldBe(g.Merge);

        await AssertInterruptedOwnerCreationAsync();
    }

    private static async Task AssertInterruptedOwnerCreationAsync()
    {
        await using var h = new LandingSafetyHarness();
        var g = await SeedPublicationAsync(h, helper: true);
        var f = h.Fixture;
        using (var bare = new Git.Repository(f.Remote)) bare.Refs.Remove(f.SourceRef);
        var (_, evidence) = await SeedHelperAsync(h, g, g.Merge, prior: false);
        var accepted = await h.RequestAsync(expectedSourceSha: g.Merge, reviewEvidenceId: evidence, adoptFromTaskId: g.HelperId);
        h.Fault.EventKind = AgentTaskEventType.SourceAdopted;
        h.Fault.TerminalCut = "before-save";
        await Should.ThrowAsync<LandingSafetyHarness.InjectedSaveFailure>(() => h.RunQueuedAsync());
        Tip(f.Remote, f.SourceRef).ShouldBe(g.Merge);
        Tip(f.Remote, f.TargetRef).ShouldBe(g.Target);
        await using (var db = h.CreateContext())
        {
            var pending = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == accepted.RequestId);
            pending.SourceResolutionState.ShouldBe(LandSourceResolutionState.AdvanceStarted);
            pending.RecoveryOwnerRemoteBeforeSha.ShouldBeNull();
            pending.RecoveryLocalBeforeSha.ShouldBe(g.Owner);
            pending.RecoveryAdoptedAt.ShouldBeNull();
        }

        await h.RestartServicesAsync();
        await h.SweepAsync();
        await h.RunQueuedAsync();
        f.Git.Trace.Single(a => GitSubcommand.Of(a) == "push" && a.Contains($"{g.Merge}:{f.SourceRef}"))
            .ShouldContain($"--force-with-lease={f.SourceRef}:");
        await using var check = h.CreateContext();
        var saved = await check.AgentTaskLandRequests.SingleAsync(r => r.Id == accepted.RequestId);
        saved.SourceRefusalReason.ShouldBeNull();
        saved.RecoveryAdoptedAt.ShouldNotBeNull();
        saved.RecoveryOwnerRemoteBeforeSha.ShouldBeNull();
        saved.RecoveryOwnerRemoteAfterSha.ShouldBe(g.Merge);
        saved.RecoveryRelationship.ShouldBe("NewOwnerRef");
        var op = await check.AgentTaskLandings.SingleAsync(o => o.ApprovalLandRequestId == accepted.RequestId);
        op.RecoveryOwnerRemoteBeforeSha.ShouldBeNull();
        op.RecoveryOwnerRemoteAfterSha.ShouldBe(g.Merge);
        op.RecoveryRelationship.ShouldBe("NewOwnerRef");
        AssertPublication(h, g, op);
    }

    [Test]
    public async Task C2605_RefusesUnrelatedHelperBeforeOwnerWrite()
    {
        await using var h = new LandingSafetyHarness();
        var g = await SeedPublicationAsync(h, helper: true, unrelated: true);
        var f = h.Fixture;
        foreach (var variant in new[] { "prior", "remote", "local", "unreadable", "canceled", "tip", "start", "reset", "fresh-reset", "appeared" })
        {
            if (variant != "prior") await h.ResetDatabaseAsync();
            var prior = variant is not ("remote" or "local" or "reset" or "fresh-reset" or "appeared");
            var local = variant is "remote" or "fresh-reset" or "appeared" ? f.SeedSha : g.Owner;
            var remote = variant switch
            {
                "prior" => f.SeedSha,
                "local" or "reset" => null,
                "appeared" => g.Other, // Even a related tip is a change from a recorded absence.
                _ => g.Owner,
            };
            var helper = variant == "start" ? g.Merge : g.Unrelated;
            var expected = variant == "tip" ? g.Other : helper;
            using (var bare = new Git.Repository(f.Remote))
            {
                if (remote is null) bare.Refs.Remove(f.SourceRef);
                else bare.Refs.Add(f.SourceRef, new Git.ObjectId(variant == "fresh-reset" ? local : remote), true);
                bare.Refs.Add(g.HelperRef, new Git.ObjectId(helper), true);
            }
            using (var source = new Git.Repository(f.Source))
                source.Reset(Git.ResetMode.Hard, source.Lookup<Git.Commit>(local));
            using (var child = new Git.Repository(g.HelperPath))
                child.Reset(Git.ResetMode.Hard, child.Lookup<Git.Commit>(helper));

            var (_, evidence) = await SeedHelperAsync(h, g, expected, prior);
            if (variant == "fresh-reset")
            {
                var first = await h.RequestAsync(expectedSourceSha: expected, reviewEvidenceId: evidence, adoptFromTaskId: g.HelperId);
                var cut = new LandHalfResetFixture.SaveCut { RequestId = first.RequestId };
                var boundary = new LandHalfResetFixture.RefMovedBoundary(cut, h);
                h.Boundary = boundary;
                var conflict = await Should.ThrowAsync<DbUpdateConcurrencyException>(() => h.RunQueuedAsync());
                boundary.Reached.ShouldBe(1);
                await h.FailAsync(conflict);
                h.Boundary = null;
                // The old checkout is still B, but the owner advanced B -> R between requests.
                using var bare = new Git.Repository(f.Remote);
                bare.Refs.Add(f.SourceRef, new Git.ObjectId(g.Owner), true);
            }
            var reason = variant switch
            {
                "appeared" => "adopt_source_remote_changed",
                "canceled" => "recovery_source_invalid",
                "tip" => "recovery_source_not_remote_tip",
                "unreadable" => "adopt_source_lineage_unreadable",
                _ => "adopt_source_lineage",
            };
            var offset = f.Git.Commands.Count;
            LandRequestResult accepted;
            try { accepted = await h.RequestAsync(expectedSourceSha: expected, reviewEvidenceId: evidence, adoptFromTaskId: g.HelperId); }
            catch (ConflictException ex) { ex.Code.ShouldBe(reason, variant); throw; }
            await using (var db = h.CreateContext())
            {
                var child = await db.AgentTasks.SingleAsync(t => t.Id == g.HelperId);
                if (variant == "canceled") child.Status = AgentTaskStatus.Canceled;
                if (variant == "start") child.WorktreeBaseRequestedRef = g.Other;
                if (variant is "reset" or "appeared")
                {
                    var row = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == accepted.RequestId);
                    row.SourceResolutionState = LandSourceResolutionState.AdvanceStarted;
                    row.SourceAdvanceChildOperation = "source-adopt-reset";
                    row.RecoveryLocalBeforeSha = local;
                    using var repo = new Git.Repository(f.Repository);
                    var prefix = $"refs/antiphon/land/{f.TaskId:N}/{accepted.RequestId:N}/adopt";
                    repo.Refs.Add(prefix + "/local-before", new Git.ObjectId(local));
                    repo.Refs.Add(prefix + "/source", new Git.ObjectId(expected));
                    repo.Refs.Add(f.SourceRef, new Git.ObjectId(expected), true);
                }
                await db.SaveChangesAsync();
            }

            var hits = 0;
            if (variant == "unreadable")
                f.Git.BeforeCommand = (_, a) =>
                {
                    if (GitSubcommand.Of(a) == "merge-base" && a.Contains("--is-ancestor") && a[^2] == g.Owner && a[^1] == expected)
                    {
                        hits++;
                        return Task.FromResult<LandingGitResult?>(new(128, "", "ancestry unavailable"));
                    }
                    return Task.FromResult<LandingGitResult?>(null);
                };
            try { await h.RunQueuedAsync(); }
            finally { f.Git.BeforeCommand = null; }
            var attempts = f.Git.Commands.Skip(offset).ToList();
            attempts.ShouldNotContain(c => GitSubcommand.Of(c.Arguments) == "update-ref" && c.Arguments.Contains(f.SourceRef), variant);
            attempts.ShouldNotContain(c => GitSubcommand.Of(c.Arguments) == "reset" && c.Directory == f.Source, variant);
            attempts.ShouldNotContain(c => GitSubcommand.Of(c.Arguments) == "push" || c.Arguments.Contains("remove"), variant);
            await using var check = h.CreateContext();
            var saved = await check.AgentTaskLandRequests.SingleAsync(r => r.Id == accepted.RequestId);
            if (variant == "fresh-reset") saved.SupersedesRequestId.ShouldBeNull();
            saved.SourceRefusalReason.ShouldBe(reason, variant);
            if (variant == "unreadable") hits.ShouldBe(1, variant);
            saved.RecoveryAdoptedAt.ShouldBeNull(variant);
            (await check.AgentTaskEvents.AnyAsync(e => e.Type == AgentTaskEventType.SourceAdopted)).ShouldBeFalse(variant);
            (await check.AgentTaskEvents.SingleAsync(e => e.LandRequestId == saved.Id && e.IsLandTerminal))
                .Type.ShouldBe(AgentTaskEventType.LandRefused, variant);
            (await check.AgentTaskLandings.CountAsync()).ShouldBe(prior ? 1 : 0, variant);
            h.Verifier.Calls.ShouldBe(0, variant);
            Tip(f.Remote, f.SourceRef).ShouldBe(remote, variant);
            Tip(f.Remote, f.TargetRef).ShouldBe(g.Target, variant);
            Tip(f.Remote, g.HelperRef).ShouldBe(helper, variant);
            using var checkout = new Git.Repository(f.Source);
            checkout.Head.Tip.Sha.ShouldBe(variant is "reset" or "fresh-reset" or "appeared" ? expected : local, variant);
            var old = (Git.Blob)checkout.Lookup<Git.Commit>(local).Tree["keep.txt"].Target;
            checkout.Index["keep.txt"].Id.ShouldBe(old.Id, variant);
            File.ReadAllText(Path.Combine(f.Source, "keep.txt")).ShouldBe(old.GetContentText(), variant);
        }
    }

    [Test]
    [Arguments(AgentTaskStatus.Failed)]
    [Arguments(AgentTaskStatus.Succeeded)]
    public async Task C753_ConflictedRecoveryPreservesOwnerStatusAndRefusesPlainResume(AgentTaskStatus status)
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var reviewed = await h.AddSourceAsync();
        await h.Fixture.RequiredAsync(h.Fixture.Source, "push", "origin", h.Fixture.SourceRef);
        await h.Fixture.PushIndependentAsync("conflicting-target", "feature.txt", "different feature\n");
        Guid evidence;
        await using (var db = h.CreateContext())
        {
            var owner = await db.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId);
            owner.Status = status;
            if (status == AgentTaskStatus.Failed)
                owner.FailureReason = "Runner sync diverged before reviewed recovery.";
            evidence = await AddReviewAsync(db, owner, reviewed);
        }

        var recovery = await h.RequestAsync(expectedSourceSha: reviewed, reviewEvidenceId: evidence,
            recoverReviewedSource: true);
        await h.RunQueuedAsync();

        await using (var db = h.CreateContext())
        {
            var owner = await db.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId);
            owner.Status.ShouldBe(status);
            if (status == AgentTaskStatus.Failed)
                owner.FailureReason.ShouldBe("Runner sync diverged before reviewed recovery.");
            (await db.AgentTaskLandRequests.SingleAsync(r => r.Id == recovery.RequestId)).State
                .ShouldBe(LandRequestState.NeedsResolution);
            var operation = await db.AgentTaskLandings.SingleAsync(o => o.TaskId == h.Fixture.TaskId && o.Active);
            operation.LastReason.ShouldBe("rebase_conflict");
            new AgentTaskLandingState().HasPublication(operation).ShouldBeFalse();
        }
        var refusal = await Should.ThrowAsync<ConflictException>(() =>
            h.RequestAsync(expectedSourceSha: reviewed));
        if (status == AgentTaskStatus.Succeeded)
            refusal.Code.ShouldBe("recovery_requires_explicit_request");
    }

    [Test]
    [Arguments(AgentTaskStatus.Queued)]
    [Arguments(AgentTaskStatus.Dispatched)]
    [Arguments(AgentTaskStatus.Working)]
    public async Task C753_RedispatchedRecoveryOwnerCannotAuthorizeWorktreeRemoval(AgentTaskStatus status)
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var reviewed = await h.AddSourceAsync();
        await h.Fixture.RequiredAsync(h.Fixture.Source, "push", "origin", h.Fixture.SourceRef);
        var sentinel = Path.Combine(h.Fixture.Source, ".antiphon", "report.md");
        Directory.CreateDirectory(Path.GetDirectoryName(sentinel)!);
        await File.WriteAllTextAsync(sentinel, "fixture report");
        Guid evidence;
        await using (var db = h.CreateContext())
        {
            var owner = await db.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId);
            owner.Status = AgentTaskStatus.Failed;
            evidence = await AddReviewAsync(db, owner, reviewed);
        }
        await h.RequestAsync(expectedSourceSha: reviewed, reviewEvidenceId: evidence,
            recoverReviewedSource: true);
        await h.RunQueuedAsync();
        var operation = (await h.OperationAsync()).ShouldNotBeNull();
        new AgentTaskLandingState().HasPublication(operation).ShouldBeTrue();
        operation.Cleanup.ShouldBe(LandCleanupStatus.Refused);

        await using (var db = h.CreateContext())
        {
            var owner = await db.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId);
            owner.Status = status;
            await db.SaveChangesAsync();
            LandApproval.RequestStatusEligible(owner, new AgentTaskLandRequest
            {
                CleanupOnly = true, RecoveryMode = LandRecoveryMode.OwnerReviewedSource,
                RecoveryOwnerStatus = AgentTaskStatus.Failed,
            }).ShouldBeFalse();
        }
        (await h.Services.GetRequiredService<IWorktreeRemovalEvidence>()
            .ReadAsync(operation.Id, CancellationToken.None)).ShouldBeNull();
    }

    [Test]
    public async Task C753_SupersededConflictedOperationGetsFreshReviewedPublication()
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var reviewed = await h.AddSourceAsync();
        await h.Fixture.RequiredAsync(h.Fixture.Source, "push", "origin", h.Fixture.SourceRef);
        var first = await h.RequestAsync(expectedSourceSha: reviewed);
        var oldOperationId = Guid.NewGuid();
        Guid evidence;
        await using (var db = h.CreateContext())
        {
            var owner = await db.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId);
            var old = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == first.RequestId);
            old.State = LandRequestState.NeedsResolution;
            old.LandingOperationId = oldOperationId;
            owner.Status = AgentTaskStatus.Blocked;
            owner.ActiveLandingId = oldOperationId;
            db.AgentTaskLandings.Add(new AgentTaskLanding
            {
                Id = oldOperationId, TaskId = owner.Id, SchemaVersion = 3,
                ApprovalLandRequestId = old.Id, Phase = LandPhase.Refused,
                LastReason = "rebase_conflict",
                Publication = LandPublicationOutcome.Unconfirmed,
                RepositoryPath = h.Fixture.Repository, WorktreePath = h.Fixture.Source,
                SourceFullRef = h.Fixture.SourceRef, OriginalSourceSha = reviewed,
                TargetFullRef = h.Fixture.TargetRef, DestinationFullRef = h.Fixture.TargetRef,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
            evidence = await AddReviewAsync(db, owner, reviewed);
        }

        var replacement = await h.RequestAsync(expectedSourceSha: reviewed,
            reviewEvidenceId: evidence, recoverReviewedSource: true);
        await h.RunQueuedAsync(); // the old queued wakeup is stale
        await h.RunQueuedAsync();

        var op = (await h.OperationAsync()).ShouldNotBeNull();
        op.Id.ShouldNotBe(oldOperationId);
        new AgentTaskLandingState().HasPublication(op).ShouldBeTrue();
        await using var check = h.CreateContext();
        (await check.AgentTaskLandings.SingleAsync(o => o.Id == oldOperationId)).Active.ShouldBeFalse();
        (await check.AgentTaskLandRequests.SingleAsync(r => r.Id == replacement.RequestId))
            .SupersedesRequestId.ShouldBe(first.RequestId);
    }

    [Test]
    public async Task C753_InterruptedLocalAdvanceResumesOnlyPinnedOldCheckout()
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var oldLocal = await h.AddSourceAsync();
        await h.Fixture.RequiredAsync(h.Fixture.Source, "push", "origin", h.Fixture.SourceRef);
        var replacement = Path.Combine(h.Fixture.Root, "trees", "resume-reviewed");
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "worktree", "add", "--detach", replacement,
            h.Fixture.SeedSha);
        await File.WriteAllTextAsync(Path.Combine(replacement, "resume.txt"), "replacement\n");
        await h.Fixture.RequiredAsync(replacement, "add", ".");
        await h.Fixture.RequiredAsync(replacement, "commit", "-m", "reviewed replacement");
        var reviewed = (await h.Fixture.RequiredAsync(replacement, "rev-parse", "HEAD")).Trim();
        await h.Fixture.RequiredAsync(replacement, "push", "--force-with-lease", "origin",
            $"HEAD:{h.Fixture.SourceRef}");
        Guid evidence;
        await using (var db = h.CreateContext())
        {
            var owner = await db.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId);
            owner.Status = AgentTaskStatus.Failed;
            evidence = await AddReviewAsync(db, owner, reviewed);
        }
        var accepted = await h.RequestAsync(expectedSourceSha: reviewed, reviewEvidenceId: evidence,
            recoverReviewedSource: true);
        await using (var db = h.CreateContext())
        {
            var request = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == accepted.RequestId);
            request.RecoveryLocalBeforeSha = oldLocal;
            request.RecoveryOwnerRemoteBeforeSha = reviewed;
            request.SourceResolutionState = LandSourceResolutionState.AdvanceStarted;
            request.SourceAdvanceChildOperation = "source-adopt-reset";
            await db.SaveChangesAsync();
        }
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "update-ref", "--no-deref",
            h.Fixture.SourceRef, reviewed, oldLocal);
        var pinPrefix = $"refs/antiphon/land/{h.Fixture.TaskId:N}/{accepted.RequestId:N}/adopt";
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "update-ref", $"{pinPrefix}/local-before", oldLocal);
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "update-ref", $"{pinPrefix}/source", reviewed);

        await h.RunQueuedAsync();

        var op = (await h.OperationAsync()).ShouldNotBeNull();
        new AgentTaskLandingState().HasPublication(op).ShouldBeTrue();
        op.RecoveryLocalBeforeSha.ShouldBe(oldLocal);
        op.OriginalSourceSha.ShouldBe(reviewed);
        op.Cleanup.ShouldBe(LandCleanupStatus.Complete, op.LastReason);
        Directory.Exists(h.Fixture.Source).ShouldBeFalse();
    }

    [Test]
    [Arguments("exact", null)]
    [Arguments("different-head", "detached_head")]
    [Arguments("both-behind", "detached_head")]
    [Arguments("different-branch-tip", "source_changed")]
    [Arguments("symbolic-branch", "source_branch_mismatch")]
    [Arguments("dirty", "source_dirty")]
    [Arguments("rebase", "active_sequencer")]
    [Arguments("other-checkout", "source_checked_out")]
    public async Task C635_ReviewedRecoveryRequiresCleanDetachedHeadAtUnclaimedOwnerTip(string scenario, string? refusal)
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var f = h.Fixture;
        var reviewed = await h.AddSourceAsync();
        await f.RequiredAsync(f.Source, "push", "origin", f.SourceRef);
        var head = scenario is "different-head" or "both-behind" ? f.SeedSha : reviewed;
        var branch = scenario is "different-branch-tip" or "both-behind" ? f.SeedSha : reviewed;
        using (var repo = new Git.Repository(f.Source))
        {
            Git.Commands.Checkout(repo, repo.Lookup<Git.Commit>(head));
            repo.Info.IsHeadDetached.ShouldBeTrue();
            if (branch != reviewed) repo.Refs.Add(f.SourceRef, new Git.ObjectId(branch), true);
            if (scenario == "rebase")
            {
                var state = Directory.CreateDirectory(Path.Combine(repo.Info.Path, "rebase-merge"));
                File.WriteAllText(Path.Combine(state.FullName, "head-name"), f.SourceRef + "\n");
            }
        }
        if (scenario == "other-checkout")
            await f.RequiredAsync(f.Repository, "worktree", "add", Path.Combine(f.Root, "holder"), f.SourceRef[11..]);
        if (scenario == "symbolic-branch")
            await f.RequiredAsync(f.Repository, "symbolic-ref", f.SourceRef, "refs/remotes/origin/" + f.SourceRef[11..]);
        var file = Path.Combine(f.Source, "keep.txt");
        if (scenario == "dirty") File.WriteAllText(file, "unpublished\n");
        var original = File.ReadAllBytes(file);
        Tip(f.Repository, f.SourceRef).ShouldBe(branch);
        Guid evidence;
        await using (var db = h.CreateContext())
        {
            var owner = await db.AgentTasks.SingleAsync();
            owner.Status = AgentTaskStatus.Failed;
            owner.FailureReason = "Checkpoint also failed at base";
            evidence = await AddReviewAsync(db, owner, reviewed);
        }

        var request = await h.RequestAsync(expectedSourceSha: reviewed, reviewEvidenceId: evidence,
            recoverReviewedSource: true);
        await h.RunQueuedAsync();

        await using var check = h.CreateContext();
        var saved = await check.AgentTaskLandRequests.SingleAsync(r => r.Id == request.RequestId);
        saved.SourceRefusalReason.ShouldBe(refusal);
        if (refusal is null)
        {
            var op = await check.AgentTaskLandings.SingleAsync();
            op.Publication.ShouldBe(LandPublicationOutcome.Landed);
            op.VerifiedSourceSha.ShouldBe(reviewed);
            op.ReviewEvidenceId.ShouldBe(evidence);
            op.Cleanup.ShouldBe(LandCleanupStatus.Refused);
            op.LastReason.ShouldBe("detached_head");
            Tip(f.Remote, f.TargetRef).ShouldBe(reviewed);
        }
        else
        {
            saved.RecoveryAdoptedAt.ShouldBeNull();
            (await check.AgentTaskLandings.AnyAsync()).ShouldBeFalse();
            Tip(f.Remote, f.TargetRef).ShouldBe(f.SeedSha);
        }
        (await check.AgentTasks.SingleAsync(t => t.Id == f.TaskId)).Status.ShouldBe(AgentTaskStatus.Failed);
        Tip(f.Remote, f.SourceRef).ShouldBe(reviewed);
        Tip(f.Repository, f.SourceRef).ShouldBe(branch);
        using var checkout = new Git.Repository(f.Source);
        checkout.Info.IsHeadDetached.ShouldBeTrue();
        checkout.Head.Tip.Sha.ShouldBe(head);
        File.ReadAllBytes(file).ShouldBe(original);
    }

    [Test]
    public async Task C753_DirtyOwnerCheckoutRefusesBeforeReviewedSourceMutation()
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var reviewed = await h.AddSourceAsync();
        await h.Fixture.RequiredAsync(h.Fixture.Source, "push", "origin", h.Fixture.SourceRef);
        Guid evidence;
        await using (var db = h.CreateContext())
        {
            var owner = await db.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId);
            owner.Status = AgentTaskStatus.Failed;
            evidence = await AddReviewAsync(db, owner, reviewed);
        }
        var request = await h.RequestAsync(expectedSourceSha: reviewed, reviewEvidenceId: evidence,
            recoverReviewedSource: true);
        await File.WriteAllTextAsync(Path.Combine(h.Fixture.Source, "untracked-recovery.txt"), "unreviewed\n");

        await h.RunQueuedAsync();

        await using var check = h.CreateContext();
        var row = await check.AgentTaskLandRequests.SingleAsync(r => r.Id == request.RequestId);
        row.SourceRefusalReason.ShouldBe("source_dirty");
        (await check.AgentTaskLandings.CountAsync()).ShouldBe(0);
        (await h.Fixture.RequiredAsync(h.Fixture.Remote, "rev-parse", h.Fixture.SourceRef)).Trim().ShouldBe(reviewed);
    }

    [Test]
    public async Task C753_MovedReviewedRemoteTipRefusesWithoutTargetPublication()
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var reviewed = await h.AddSourceAsync();
        await h.Fixture.RequiredAsync(h.Fixture.Source, "push", "origin", h.Fixture.SourceRef);
        Guid evidence;
        await using (var db = h.CreateContext())
        {
            var owner = await db.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId);
            owner.Status = AgentTaskStatus.Failed;
            evidence = await AddReviewAsync(db, owner, reviewed);
        }
        var request = await h.RequestAsync(expectedSourceSha: reviewed, reviewEvidenceId: evidence,
            recoverReviewedSource: true);
        var other = Path.Combine(h.Fixture.Root, "trees", "moved-source");
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "worktree", "add", "--detach", other, reviewed);
        await File.WriteAllTextAsync(Path.Combine(other, "later.txt"), "different source\n");
        await h.Fixture.RequiredAsync(other, "add", ".");
        await h.Fixture.RequiredAsync(other, "commit", "-m", "move reviewed tip");
        var moved = (await h.Fixture.RequiredAsync(other, "rev-parse", "HEAD")).Trim();
        await h.Fixture.RequiredAsync(other, "push", "origin", $"HEAD:{h.Fixture.SourceRef}");

        await h.RunQueuedAsync();

        await using var check = h.CreateContext();
        var row = await check.AgentTaskLandRequests.SingleAsync(r => r.Id == request.RequestId);
        row.SourceRefusalReason.ShouldBe("recovery_source_not_remote_tip");
        (await check.AgentTaskLandings.CountAsync()).ShouldBe(0);
        (await h.Fixture.RequiredAsync(h.Fixture.Remote, "rev-parse", h.Fixture.SourceRef)).Trim().ShouldBe(moved);
    }

    [Test]
    public async Task C753_ReviewedSelfRecoveryAlignsRewrittenOwnerSourceAndPublishes()
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var local = await h.AddSourceAsync();
        await h.Fixture.RequiredAsync(h.Fixture.Source, "push", "origin", h.Fixture.SourceRef);
        var repairPath = Path.Combine(h.Fixture.Root, "trees", "reviewed-self");
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "worktree", "add", "--detach", repairPath,
            h.Fixture.SeedSha);
        await File.WriteAllTextAsync(Path.Combine(repairPath, "recovery.txt"), "reviewed rewrite\n");
        await h.Fixture.RequiredAsync(repairPath, "add", ".");
        await h.Fixture.RequiredAsync(repairPath, "commit", "-m", "reviewed recovery");
        var reviewed = (await h.Fixture.RequiredAsync(repairPath, "rev-parse", "HEAD")).Trim();
        await h.Fixture.RequiredAsync(repairPath, "push", "--force-with-lease", "origin",
            $"HEAD:{h.Fixture.SourceRef}");
        (await h.Fixture.RequiredAsync(h.Fixture.Source, "rev-parse", "HEAD")).Trim().ShouldBe(local);
        Guid evidenceId;
        await using (var db = h.CreateContext())
        {
            var owner = await db.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId);
            owner.Status = AgentTaskStatus.Failed;
            owner.WorktreeBaseSha = h.Fixture.SeedSha;
            evidenceId = await AddReviewAsync(db, owner, reviewed);
        }

        var queued = await h.RequestAsync(expectedSourceSha: reviewed, reviewEvidenceId: evidenceId,
            recoverReviewedSource: true);
        await h.RunQueuedAsync();

        var op = (await h.OperationAsync()).ShouldNotBeNull();
        new AgentTaskLandingState().HasPublication(op).ShouldBeTrue();
        op.RecoveryMode.ShouldBe(LandRecoveryMode.OwnerReviewedSource);
        op.RecoveryLocalBeforeSha.ShouldBe(local);
        op.RecoveryOwnerRemoteBeforeSha.ShouldBe(reviewed);
        op.OriginalSourceSha.ShouldBe(reviewed);
        await using var observer = h.CreateContext();
        (await observer.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId)).Status.ShouldBe(AgentTaskStatus.Failed);
        (await observer.AgentTaskLandRequests.SingleAsync(r => r.Id == queued.RequestId))
            .RecoveryOwnerRemoteAfterSha.ShouldBe(reviewed);
    }

    [Test]
    public async Task C753_PublishedRecoveryCleanupRetryUsesPersistedOwnerAuthority()
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var reviewed = await h.AddSourceAsync();
        await h.Fixture.RequiredAsync(h.Fixture.Source, "push", "origin", h.Fixture.SourceRef);
        var sentinel = Path.Combine(h.Fixture.Source, ".antiphon", "report.md");
        Directory.CreateDirectory(Path.GetDirectoryName(sentinel)!);
        await File.WriteAllTextAsync(sentinel, "fixture report");
        Guid evidence;
        await using (var db = h.CreateContext())
        {
            var owner = await db.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId);
            owner.Status = AgentTaskStatus.Failed;
            evidence = await AddReviewAsync(db, owner, reviewed);
        }
        await h.RequestAsync(expectedSourceSha: reviewed, reviewEvidenceId: evidence,
            recoverReviewedSource: true);
        await h.RunQueuedAsync();
        var first = (await h.OperationAsync()).ShouldNotBeNull();
        new AgentTaskLandingState().HasPublication(first).ShouldBeTrue();
        first.Cleanup.ShouldBe(LandCleanupStatus.Refused);

        await using (var db = h.CreateContext())
        {
            var owner = await db.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId);
            owner.Status = AgentTaskStatus.Canceled;
            await db.SaveChangesAsync();
        }
        File.Delete(sentinel);
        await h.RequestCleanupRetryAsync(first.Id);
        await h.RunQueuedAsync();

        var after = (await h.OperationAsync()).ShouldNotBeNull();
        after.Id.ShouldBe(first.Id);
        after.Cleanup.ShouldBe(LandCleanupStatus.Complete, after.LastReason);
        Directory.Exists(h.Fixture.Source).ShouldBeFalse();
    }

    [Test]
    [Arguments("success")]
    [Arguments("local-cas")]
    [Arguments("remote-lease")]
    [Arguments("push-rejected")]
    public async Task C753_ReviewedRepairAdoptionObeysLocalCasAndRemoteLease(string scenario)
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var ownerBefore = await h.AddSourceAsync();
        await h.Fixture.RequiredAsync(h.Fixture.Source, "push", "origin", h.Fixture.SourceRef);
        var sourceId = Guid.NewGuid();
        var sourceRef = $"refs/heads/feat/card-task-{sourceId:N}";
        var sourcePath = Path.Combine(h.Fixture.Root, "trees", "reviewed-repair");
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "worktree", "add", "-b", sourceRef[11..],
            sourcePath, ownerBefore);
        await File.WriteAllTextAsync(Path.Combine(sourcePath, "repair.txt"), "reviewed repair\n");
        await h.Fixture.RequiredAsync(sourcePath, "add", ".");
        await h.Fixture.RequiredAsync(sourcePath, "commit", "-m", "repair owner source");
        var reviewed = (await h.Fixture.RequiredAsync(sourcePath, "rev-parse", "HEAD")).Trim();
        await h.Fixture.RequiredAsync(sourcePath, "push", "origin", sourceRef);
        Guid evidenceId;
        await using (var db = h.CreateContext())
        {
            var owner = await db.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId);
            owner.Status = AgentTaskStatus.Failed;
            var now = DateTime.UtcNow;
            var projectId = Guid.NewGuid();
            var boardId = Guid.NewGuid();
            var columnId = Guid.NewGuid();
            var cardId = Guid.NewGuid();
            db.Projects.Add(new Project
            {
                Id = projectId, Name = "reviewed recovery fixture",
                LocalRepositoryPath = h.Fixture.Repository, CreatedAt = now, UpdatedAt = now,
            });
            db.Boards.Add(new Board
            {
                Id = boardId, ProjectId = projectId, Name = "reviewed recovery", CreatedAt = now, UpdatedAt = now,
            });
            db.BoardColumns.Add(new BoardColumn
            {
                Id = columnId, BoardId = boardId, Name = "Ready", StateKey = "ready",
                CreatedAt = now, UpdatedAt = now,
            });
            db.Cards.Add(new Card
            {
                Id = cardId, BoardId = boardId, BoardColumnId = columnId,
                Identifier = "CARD-0753", Title = "reviewed recovery", CreatedAt = now, UpdatedAt = now,
            });
            owner.ProjectId = projectId;
            owner.CardId = cardId;
            db.AgentTasks.Add(new AgentTask
            {
                Id = sourceId, RootTaskId = sourceId, Title = "reviewed repair", Goal = "repair",
                Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
                WorkingDirectory = h.Fixture.Repository, RepoPath = h.Fixture.Repository,
                WorktreePath = sourcePath, WorktreeBranch = sourceRef[11..],
                WorktreeBaseSha = ownerBefore, Status = AgentTaskStatus.Failed,
                CardId = owner.CardId, ProjectId = owner.ProjectId,
                ReplyTo = AgentTaskReplyTo.None, CreatedAt = DateTime.UtcNow,
                CompletedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
            var source = await db.AgentTasks.SingleAsync(t => t.Id == sourceId);
            evidenceId = await AddReviewAsync(db, source, reviewed);
        }

        await h.RequestAsync(expectedSourceSha: reviewed, reviewEvidenceId: evidenceId,
            adoptFromTaskId: sourceId);
        var raced = false;
        h.Fixture.Git.BeforeCommand = async (_, args) =>
        {
            if (raced) return null;
            if (scenario == "local-cas" && args.Count > 4 && args[0] == "update-ref"
                && args.Contains(h.Fixture.SourceRef))
            {
                raced = true;
                await h.Fixture.RequiredAsync(h.Fixture.Repository, "update-ref", h.Fixture.SourceRef,
                    h.Fixture.SeedSha, ownerBefore);
            }
            if ((scenario is "remote-lease" or "push-rejected") && args.Count > 2 && args[0] == "push"
                && args.Any(a => a.StartsWith("--force-with-lease=" + h.Fixture.SourceRef + ":", StringComparison.Ordinal)))
            {
                raced = true;
                if (scenario == "remote-lease")
                    await h.Fixture.RequiredAsync(h.Fixture.Remote, "update-ref", h.Fixture.SourceRef,
                        h.Fixture.SeedSha, ownerBefore);
                else
                    return new Antiphon.Server.Application.Dtos.LandingGitResult(1, "", "injected push refusal");
            }
            return null;
        };
        await h.RunQueuedAsync();

        if (scenario != "success")
        {
            raced.ShouldBeTrue();
            await using var refused = h.CreateContext();
            var row = await refused.AgentTaskLandRequests.SingleAsync(r => r.TaskId == h.Fixture.TaskId);
            row.SourceRefusalReason.ShouldBe(scenario == "local-cas"
                ? "adopt_local_cas_rejected" : "adopt_source_push_rejected");
            (await refused.AgentTaskLandings.CountAsync()).ShouldBe(0);
            Directory.Exists(sourcePath).ShouldBeTrue();
            return;
        }

        var op = (await h.OperationAsync()).ShouldNotBeNull();
        new AgentTaskLandingState().HasPublication(op).ShouldBeTrue();
        op.RecoveryMode.ShouldBe(LandRecoveryMode.AdoptReviewedSource);
        op.RecoverySourceTaskId.ShouldBe(sourceId);
        op.RecoveryOwnerRemoteBeforeSha.ShouldBe(ownerBefore);
        op.RecoveryOwnerRemoteAfterSha.ShouldBe(reviewed);
        op.RecoveryPatchesContained.ShouldBe(true);
        op.RecoveryUncontainedPatches.ShouldBe("");
        op.Cleanup.ShouldBe(LandCleanupStatus.Complete, op.LastReason);
        Directory.Exists(h.Fixture.Source).ShouldBeFalse();
        (await h.Fixture.Git.RunAsync(h.Fixture.Repository,
            ["show-ref", "--verify", "--quiet", h.Fixture.SourceRef], CancellationToken.None))
            .Succeeded.ShouldBeFalse();
        Directory.Exists(sourcePath).ShouldBeTrue();
        (await h.Fixture.RequiredAsync(h.Fixture.Remote, "show-ref", "--verify", "--hash", sourceRef))
            .Trim().ShouldBe(reviewed);
        h.Fixture.Git.Trace.ShouldContain(a => a.Contains($"--force-with-lease={h.Fixture.SourceRef}:{ownerBefore}"));
    }

    [Test]
    [Arguments("source_resolver", "owner_recovery")]
    [Arguments("protocol_prepare", "owner_recovery")]
    [Arguments("protocol_resume", "owner_recovery")]
    [Arguments("source_resolver", "adoption")]
    [Arguments("protocol_prepare", "adoption")]
    [Arguments("protocol_resume", "adoption")]
    public async Task C788_RecoveryMismatchDetailSurvivesRestart(string boundary, string mode)
    {
        var row = $"{boundary}/{mode}";
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var ownerTip = await h.AddSourceAsync();
        await h.Fixture.RequiredAsync(h.Fixture.Source, "push", "origin", h.Fixture.SourceRef);
        var subjectId = h.Fixture.TaskId;
        var expected = ownerTip;
        if (mode == "adoption")
        {
            subjectId = Guid.NewGuid();
            var sourceRef = $"refs/heads/feat/card-task-{subjectId:N}";
            var sourcePath = Path.Combine(h.Fixture.Root, "trees", "reviewed-source");
            await h.Fixture.RequiredAsync(h.Fixture.Repository, "worktree", "add", "-b", sourceRef[11..],
                sourcePath, ownerTip);
            await File.WriteAllTextAsync(Path.Combine(sourcePath, "repair.txt"), "reviewed repair\n");
            await h.Fixture.RequiredAsync(sourcePath, "add", ".");
            await h.Fixture.RequiredAsync(sourcePath, "commit", "-m", "reviewed repair");
            expected = (await h.Fixture.RequiredAsync(sourcePath, "rev-parse", "HEAD")).Trim();
            await h.Fixture.RequiredAsync(sourcePath, "push", "origin", sourceRef);
            await using var db = h.CreateContext();
            var now = DateTime.UtcNow;
            var projectId = Guid.NewGuid();
            var boardId = Guid.NewGuid();
            var columnId = Guid.NewGuid();
            var cardId = Guid.NewGuid();
            db.Projects.Add(new Project { Id = projectId, Name = "C788 adoption",
                LocalRepositoryPath = h.Fixture.Repository, CreatedAt = now, UpdatedAt = now });
            db.Boards.Add(new Board { Id = boardId, ProjectId = projectId, Name = "C788 adoption",
                CreatedAt = now, UpdatedAt = now });
            db.BoardColumns.Add(new BoardColumn { Id = columnId, BoardId = boardId, Name = "Ready",
                StateKey = "ready", CreatedAt = now, UpdatedAt = now });
            db.Cards.Add(new Card { Id = cardId, BoardId = boardId, BoardColumnId = columnId,
                Identifier = "CARD-0788", Title = "reviewed source", CreatedAt = now, UpdatedAt = now });
            var owner = await db.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId);
            owner.Status = AgentTaskStatus.Failed;
            owner.ProjectId = projectId;
            owner.CardId = cardId;
            db.AgentTasks.Add(new AgentTask
            {
                Id = subjectId, RootTaskId = subjectId, Title = "C788 reviewed source", Goal = "repair",
                Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree,
                WorkingDirectory = h.Fixture.Repository, RepoPath = h.Fixture.Repository,
                WorktreePath = sourcePath, WorktreeBranch = sourceRef[11..], WorktreeBaseSha = ownerTip,
                Status = AgentTaskStatus.Failed, CardId = cardId, ProjectId = projectId,
                ReplyTo = AgentTaskReplyTo.None, CreatedAt = now, CompletedAt = now,
            });
            await db.SaveChangesAsync();
        }
        var evidenceId = Guid.Empty;
        await using (var db = h.CreateContext())
        {
            var owner = await db.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId);
            owner.Status = AgentTaskStatus.Failed;
            var subject = await db.AgentTasks.SingleAsync(t => t.Id == subjectId);
            evidenceId = await AddReviewAsync(db, subject, expected);
        }
        var accepted = await h.RequestAsync(expectedSourceSha: expected, reviewEvidenceId: evidenceId,
            recoverReviewedSource: mode == "owner_recovery",
            adoptFromTaskId: mode == "adoption" ? subjectId : null);
        accepted.Status.ShouldBe("queued", row + ": valid approval admitted");
        var wrongSubject = Guid.NewGuid();
        var reached = false;
        if (boundary == "source_resolver")
        {
            await using var db = h.CreateContext();
            await db.StageOutcomes.Where(o => o.Id == evidenceId)
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.SubjectTaskId, wrongSubject));
            reached = true;
        }
        else
        {
            h.Fault.AfterSaveAcknowledged = async context =>
            {
                if (reached) return;
                var hit = boundary == "protocol_prepare"
                    ? context.ChangeTracker.Entries<AgentTaskLandRequest>().Any(e =>
                        e.Entity.Id == accepted.RequestId
                        && e.Entity.SourceResolutionState == LandSourceResolutionState.Resolved)
                    : context.ChangeTracker.Entries<AgentTaskLanding>().Any(e =>
                        e.Entity.TaskId == h.Fixture.TaskId && e.Entity.Phase == LandPhase.RecoveryPinned);
                if (!hit) return;
                reached = true;
                await context.Set<StageOutcome>().Where(o => o.Id == evidenceId)
                    .ExecuteUpdateAsync(s => s.SetProperty(o => o.SubjectTaskId, wrongSubject));
            };
        }
        await h.RunQueuedAsync();
        reached.ShouldBeTrue(row + ": named recheck hook reached");
        await h.RestartServicesAsync();
        await using var verify = h.CreateContext();
        var saved = await verify.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == accepted.RequestId);
        if (boundary == "source_resolver")
            saved.SourceRefusalReason.ShouldBe("review_evidence_subject_mismatch", row + ": original code");
        else
            (await verify.AgentTaskLandings.AsNoTracking().SingleAsync(o => o.TaskId == h.Fixture.TaskId))
                .LastReason.ShouldBe("review_evidence_subject_mismatch", row + ": original code");
        var refusal = await verify.AgentTaskEvents.AsNoTracking().SingleAsync(e =>
            e.AgentTaskId == h.Fixture.TaskId && e.LandRequestId == accepted.RequestId
            && e.Type == AgentTaskEventType.LandRefused);
        refusal.Detail.ShouldContain(evidenceId.ToString("D"), Case.Sensitive, row + ": evidence ID retained");
        refusal.Detail.ShouldContain(wrongSubject.ToString("N")[..8], Case.Sensitive, row + ": actual subject retained");
        refusal.Detail.ShouldContain(subjectId.ToString("N")[..8], Case.Sensitive, row + ": required subject retained");
        refusal.Detail.ShouldContain(expected, Case.Sensitive, row + ": expected SHA retained");
        refusal.Detail.ShouldContain(mode == "adoption" ? "--from-task" : "--recover-reviewed-source",
            Case.Sensitive, row + ": corrective mode retained");
        (await verify.AgentTaskLandings.AsNoTracking().Where(o => o.TaskId == h.Fixture.TaskId).ToListAsync())
            .ShouldAllBe(o => !new AgentTaskLandingState().HasPublication(o), row + ": no publication");
    }

    internal static async Task<Guid> AddReviewAsync(
        Antiphon.Server.Infrastructure.Data.AppDbContext db, AgentTask subject, string sha)
    {
        var row = new StageOutcome
        {
            Id = Guid.NewGuid(), Stage = OrchestrationStage.Review, Outcome = StageOutcomeKind.Clean,
            Source = StageOutcomeSource.Delegate, SubjectTaskId = subject.Id, StageTaskId = Guid.NewGuid(),
            ReviewedSourceSha = sha, ReviewedSourceClean = true,
            ReviewedSourceRef = "refs/heads/" + subject.WorktreeBranch,
            ReviewedRepositoryPath = subject.RepoPath, CommissionedRound = VerificationRound.Final,
            OrdinaryScopeCompleted = VerificationScope.Full, RecordedAt = DateTime.UtcNow,
        };
        db.StageOutcomes.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }
}
