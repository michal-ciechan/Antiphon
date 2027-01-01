using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class AgentTaskLandBoundaryControlledTests
{
    [Test]
    [Arguments("advance")]
    [Arguments("switch")]
    [Arguments("dirty")]
    [Arguments("staged")]
    public async Task C448_V11_TargetMutationAfterFastForwardCannotBeAcknowledged(string change)
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        var fired = false;
        string? retainedHead = null;
        var afterBoundary = 0;
        h.Fixture.Git.AfterCommand = async (_, args, result) =>
        {
            if (fired || !result.Succeeded || !args.Contains("--ff-only")) return;
            fired = true;
            if (change == "advance")
                await h.Fixture.RequiredAsync(h.Fixture.Repository, "commit", "--allow-empty", "-m", "new target writer");
            else if (change == "switch")
                await h.Fixture.RequiredAsync(h.Fixture.Repository, "checkout", "-b", "new-target-owner");
            else
            {
                await File.WriteAllTextAsync(Path.Combine(h.Fixture.Repository, "keep.txt"), "new target bytes\n");
                if (change == "staged") await h.Fixture.RequiredAsync(h.Fixture.Repository, "add", "keep.txt");
            }
            retainedHead = (await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", "HEAD")).Trim();
            afterBoundary = h.Fixture.Git.Trace.Count;
        };
        h.Fixture.Git.Trace.Clear();
        await h.RunAsync();
        fired.ShouldBeTrue("the mutation must follow the real checked-out target fast-forward");
        var op = (await h.OperationAsync()).ShouldNotBeNull();
        // CARD-0688 D-4: the checked-out target is fast-forwarded after publication, so the post-FF fence decides
        // only whether the canonical advance is acknowledged. A target that moved past the landed commit is not
        // (canonical_advance_failed); a switch or edits after a completed fast-forward are the operator's own.
        op.RemoteConfirmedAt.ShouldNotBeNull();
        if (change == "advance")
        {
            op.CanonicalAdvanceReason.ShouldBe("canonical_advance_failed");
            op.LocalTargetAfterSha.ShouldBeNull("the post-FF fence must reject the new target before acknowledging local advance");
        }
        else
        {
            op.CanonicalAdvanceReason.ShouldBeNull();
            op.LocalTargetAfterSha.ShouldBe(op.VerifiedSourceSha);
        }
        h.Fixture.Git.Trace.Skip(afterBoundary).ShouldNotContain(a => a[0] == "push" || a.Contains("--ff-only"));
        (await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", "HEAD")).Trim().ShouldBe(retainedHead);
        if (change is "dirty" or "staged")
            (await File.ReadAllTextAsync(Path.Combine(h.Fixture.Repository, "keep.txt"))).ShouldBe("new target bytes\n");
        if (change == "staged") (await h.Fixture.RequiredAsync(h.Fixture.Repository, "diff", "--cached")).ShouldContain("new target bytes");
        Directory.Exists(h.Fixture.Source).ShouldBeFalse("publication came first, so guarded cleanup completed");
        await h.Fixture.AssertRemoteSourceAsync();
    }

    [Test]
    [Arguments("source", false)]
    [Arguments("source", true)]
    [Arguments("target-before", false)]
    [Arguments("target-before", true)]
    [Arguments("prepared", false)]
    [Arguments("prepared", true)]
    public async Task C448_V32_EachRecoveryPinFailureStopsDependentMutation(string name, bool collision)
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        var source = await h.AddSourceAsync();
        var wrongSha = name == "target-before" ? source : h.Fixture.SeedSha;
        var fired = false;
        string? pin = null;
        h.Fixture.Git.BeforeCommand = async (repo, args) =>
        {
            if (fired || args[0] != "update-ref" || args.Count != 4 || !args[1].EndsWith("/" + name, StringComparison.Ordinal)) return null;
            fired = true;
            pin = args[1];
            if (!collision) return new Antiphon.Server.Application.Dtos.LandingGitResult(128, "", "fixture pin failed");
            await h.Fixture.RequiredAsync(repo, "update-ref", pin, wrongSha); // Race after the absence read; expected-old-zero must fail.
            return null;
        };
        h.Fixture.Git.Trace.Clear();
        await h.RunAsync();
        fired.ShouldBeTrue();
        var op = (await h.OperationAsync()).ShouldNotBeNull();
        op.LastReason.ShouldBe("recovery_pin_failed");
        op.RemoteConfirmedAt.ShouldBeNull();
        h.Verifier.Calls.ShouldBe(0);
        h.Fixture.Git.Trace.ShouldNotContain(a => a[0] == "push" || a.Contains("remove") || a.Contains("--ff-only"));
        if (name != "prepared") h.Fixture.Git.Trace.ShouldNotContain(a => a.Contains("rebase"));
        h.Fixture.Git.BeforeCommand = null;
        if (collision) (await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", pin!)).Trim().ShouldBe(wrongSha);
        if (name != "source") (await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", op.RecoveryRefPrefix + "/source")).Trim().ShouldBe(source);
        Directory.Exists(h.Fixture.Source).ShouldBeTrue();
        await h.Fixture.AssertRemoteSourceAsync();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C448_V11_TargetAdvanceUsesTheCapturedCheckoutAndOldSha(bool checkedOut)
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        var source = await h.AddSourceAsync();
        if (!checkedOut) await h.Fixture.RequiredAsync(h.Fixture.Repository, "checkout", "-b", "other-main-branch");
        string? rival = null;
        var fired = false;
        h.Fixture.Git.BeforeCommand = async (_, args) =>
        {
            if (!checkedOut && !fired && args[0] == "update-ref" && args.Contains(h.Fixture.TargetRef))
            {
                fired = true;
                rival = h.Git.SeedCommit(h.Git.SeedSha, h.Git.SeedSha);
                await h.Fixture.RequiredAsync(h.Fixture.Repository, "update-ref", h.Fixture.TargetRef, rival, h.Fixture.SeedSha);
            }
            return null;
        };
        h.Fixture.Git.Trace.Clear();
        await h.RunAsync();
        h.Fixture.Git.BeforeCommand = null;
        if (checkedOut)
        {
            (await h.OperationAsync())!.Cleanup.ShouldBe(LandCleanupStatus.Complete);
            (await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", "HEAD")).Trim().ShouldBe(source);
            (await h.Fixture.RequiredAsync(h.Fixture.Repository, "status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignore-submodules=none")).ShouldBe("");
            (await File.ReadAllTextAsync(Path.Combine(h.Fixture.Repository, "feature.txt"))).ShouldBe("valuable feature\n");
        }
        else
        {
            // CARD-0688 D-4: update-ref after publication still CASes the old local SHA, so a rival written in
            // between is never overwritten; the land stays published with a canonical residue.
            fired.ShouldBeTrue();
            (await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", h.Fixture.TargetRef)).Trim().ShouldBe(rival);
            var op = (await h.OperationAsync())!;
            op.RemoteConfirmedAt.ShouldNotBeNull();
            op.CanonicalAdvanceReason.ShouldBe("canonical_advance_failed");
            h.Fixture.Git.Trace.Count(a => a[0] == "update-ref" && a.Contains("--no-deref") && a.Contains(h.Fixture.TargetRef))
                .ShouldBe(1, "the land's own CAS update-ref runs once and fails; the other is the fixture's rival write");
        }
        await h.Fixture.AssertRemoteSourceAsync();
    }

    [Test]
    [Arguments("MERGE_HEAD")]
    [Arguments("CHERRY_PICK_HEAD")]
    [Arguments("REVERT_HEAD")]
    [Arguments("rebase-merge")]
    [Arguments("rebase-apply")]
    [Arguments("sequencer")]
    public async Task C448_V11_TargetSequencerBlocksPreparation(string state)
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        var marker = Path.Combine(h.Fixture.Repository, ".git", state);
        if (state.Contains("HEAD", StringComparison.Ordinal)) await File.WriteAllTextAsync(marker, h.Fixture.SeedSha + "\n");
        else Directory.CreateDirectory(marker);
        h.Fixture.Git.Trace.Clear();
        await h.RunAsync();
        // CARD-0688 D-4 / I-11: a sequencer in the main checkout no longer blocks preparation (the rebase runs in the
        // land worktree); after publication it is a canonical residue and nothing touches that checkout.
        var op = (await h.OperationAsync())!;
        op.RemoteConfirmedAt.ShouldNotBeNull();
        op.CanonicalAdvanceReason.ShouldBe("canonical_active_sequencer");
        h.Fixture.Git.Trace.ShouldNotContain(a => a.Contains("merge") && a.Contains("--ff-only")
            || a[0] == "update-ref" && a.Contains(h.Fixture.TargetRef));
        (await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", h.Fixture.TargetRef)).Trim().ShouldBe(h.Fixture.SeedSha);
        Path.Exists(marker).ShouldBeTrue();
        Directory.Exists(h.Fixture.Source).ShouldBeFalse("publication came first, so guarded cleanup completed");
        await h.Fixture.AssertRemoteSourceAsync();
    }

    [Test]
    [Arguments("source")]
    [Arguments("target-before")]
    [Arguments("prepared")]
    public async Task C448_V26_RecoveryPinsRemainPrerequisitesAfterVerification(string pin)
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        await using (var db = h.CreateContext())
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId);
            task.LandVerifyFilter = "/*/*/Fixture/*";
            await db.SaveChangesAsync();
        }
        h.Verifier.Barrier = async () =>
        {
            var op = (await h.OperationAsync())!;
            await h.Fixture.RequiredAsync(h.Fixture.Repository, "update-ref", "-d", op.RecoveryRefPrefix + "/" + pin);
        };
        h.Fixture.Git.Trace.Clear();
        await h.RunAsync();
        (await h.OperationAsync())!.LastReason.ShouldBe("recovery_pin_changed");
        h.Fixture.Git.Trace.ShouldNotContain(a => a.Contains("--ff-only") || a[0] == "push" || a.Contains("remove"));
        Directory.Exists(h.Fixture.Source).ShouldBeTrue();
        await h.Fixture.AssertRemoteSourceAsync();
    }

    private const string Selected = "/*/*/Selected/*";

    private static async Task<(string Tip, string Target, string Reviewed)> SeedGraphAsync(
        LandingProtocolHarness h, string shape = "pair")
    {
        await h.InitializeAsync();
        var git = h.Git;
        var target = git.AdvanceRemoteTarget();
        await File.WriteAllTextAsync(Path.Combine(git.Source, "Change.cs"), "// reviewed\n");
        await git.RequiredAsync(git.Source, "add", "Change.cs");
        await git.RequiredAsync(git.Source, "commit", "-m", "change");
        var r = git.SourceHead;
        var tip = shape switch
        {
            "second" => git.SeedCommit(r, r, target),
            "stale" => git.SeedCommit(r, git.DivergeRemoteSource(), r),
            "octopus" => git.SeedCommit(r, target, r, git.DivergeRemoteSource()),
            "linear" => r,
            "above" => git.SeedCommit(r, git.SeedCommit(r, target, r)),
            "nested" => git.SeedCommit(r, target, git.SeedCommit(r, r, git.DivergeRemoteSource())),
            _ => git.SeedCommit(r, target, r),
        };
        git.RewindSource(tip);
        git.SetRemoteSource(tip);
        return (tip, target, r);
    }

    private static bool ParentRead(IReadOnlyList<string> a) =>
        GitSubcommand.Of(a) == "rev-list" && a.Contains("--parents");

    private static int Pushes(ControlledLandingGit git) => git.Trace.Count(a =>
        GitSubcommand.Of(a) == "push" && a.Any(s => s.EndsWith(":" + git.TargetRef, StringComparison.Ordinal)));

    [Test]
    public async Task C2605_SelectsOnlyCurrentFirstParentPair()
    {
        foreach (var shape in new[] { "pair", "second", "stale", "octopus", "linear", "above", "nested", "contained", "withdrawn" })
        {
            await using var h = new LandingProtocolHarness();
            var (tip, _, _) = await SeedGraphAsync(h, shape);
            var git = h.Git;
            var contained = shape is "contained" or "withdrawn";
            var observed = false;
            if (contained)
            {
                h.LandSettings.LandTargetRaceRetries = 0;
                git.SetRemoteContainsSource();
                git.OnSecondRemoteObservation = () =>
                {
                    observed = true;
                    if (shape == "withdrawn") git.RewriteRemoteAwayFromSource();
                    return Task.CompletedTask;
                };
            }
            string? verified = null;
            h.Verifier.Barrier = () => { verified = git.LandHead; return Task.CompletedTask; };
            await h.RequestAsync(Selected, tip);
            await h.RunQueuedAsync(Selected);
            var op = (await h.OperationAsync()).ShouldNotBeNull(shape);
            op.ApprovalKind.ShouldBe(LandApprovalKind.ExplicitCaller, shape);
            op.ReviewEvidenceId.ShouldBeNull(shape);
            if (contained)
            {
                observed.ShouldBeTrue(shape);
                git.Trace.Count(ParentRead).ShouldBe(0, shape);
                h.Verifier.Calls.ShouldBe(0, shape);
                Pushes(git).ShouldBe(0, shape);
                new AgentTaskLandingState().HasPublication(op).ShouldBe(shape == "contained", shape);
                if (shape == "withdrawn") op.LastReason.ShouldBe("remote_changed_before_push", shape);
                else
                {
                    op.Publication.ShouldBe(LandPublicationOutcome.AlreadyPresent, shape);
                    op.VerificationSkipReason.ShouldBe("exact_remote_containment", shape);
                }
                continue;
            }

            bool direct = shape is "pair" or "nested";
            if (direct) git.RemoteTarget.ShouldBe(tip, shape);
            else git.RemoteTarget.ShouldNotBe(tip, shape);
            op.RebaseStartedAt.HasValue.ShouldBe(!direct, shape);
            git.Trace.Count(ParentRead).ShouldBe(1, shape);
            git.Trace.Count(a => GitSubcommand.Of(a) == "rebase").ShouldBe(direct ? 0 : 1, shape);
            h.Verifier.Invocations.Single().Filter.ShouldBe(Selected, shape);
            verified.ShouldBe(git.RemoteTarget, shape);
            op.RebasedSourceSha.ShouldBe(verified, shape);
            op.VerifiedSourceSha.ShouldBe(verified, shape);
            op.Publication.ShouldBe(LandPublicationOutcome.Landed, shape);
            Pushes(git).ShouldBe(1, shape);
        }
    }

    [Test]
    public Task C2605_RefusesFailedParentRead() => AssertBadReadAsync("exit");

    [Test]
    public async Task C2605_RefusesInvalidParentRecord()
    {
        foreach (var input in new[] { "extra", "blank", "abbreviated", "nonhex", "mixed", "echo", "junk" })
            await AssertBadReadAsync(input);
    }

    private static async Task AssertBadReadAsync(string input)
    {
        await using var h = new LandingProtocolHarness();
        var (tip, target, r) = await SeedGraphAsync(h);
        var line = $"{tip} {target} {r}\n";
        var output = input switch
        {
            "exit" => line,
            "extra" => line + $"{r} {h.Git.SeedSha}\n",
            "blank" => "\n",
            "abbreviated" => $"{tip} {target} {r[..8]}",
            "nonhex" => $"{tip} {target} {new string('z', 40)}",
            "mixed" => $"{tip} {target} {new string('a', 64)}",
            "echo" => $"{h.Git.SeedSha} {target} {r}",
            "junk" => $"{tip} {target} {r} junk",
            _ => throw new ArgumentOutOfRangeException(nameof(input)),
        };
        var hits = 0;
        h.Git.BeforeCommand = (_, a) =>
        {
            if (!ParentRead(a) || a[^1] != tip) return Task.FromResult<LandingGitResult?>(null);
            hits++;
            return Task.FromResult<LandingGitResult?>(new(input == "exit" ? 128 : 0, output, ""));
        };
        var request = await h.RequestAsync(Selected, tip);
        await h.RunQueuedAsync(Selected);
        var op = (await h.OperationAsync()).ShouldNotBeNull(input);
        op.LastReason.ShouldBe("merge_scan_failed", input);
        hits.ShouldBe(1, input);
        h.Verifier.Calls.ShouldBe(0, input);
        await AssertUnpublishedAsync(h, op, request.RequestId, target, input);
    }

    private static async Task AssertUnpublishedAsync(LandingProtocolHarness h, AgentTaskLanding op,
        Guid requestId, string target, string name)
    {
        op.Phase.ShouldBe(LandPhase.Refused, name);
        op.Publication.ShouldBe(LandPublicationOutcome.Refused, name);
        op.RebaseStartedAt.ShouldBeNull(name);
        op.PushStartedAt.ShouldBeNull(name);
        op.RemoteConfirmedAt.ShouldBeNull(name);
        op.CleanupStartedAt.ShouldBeNull(name);
        h.Git.Trace.ShouldNotContain(a => GitSubcommand.Of(a) == "rebase", name);
        Pushes(h.Git).ShouldBe(0, name);
        h.Git.RemoteTarget.ShouldBe(target, name);
        h.Git.RemoteSource.ShouldBe(op.OriginalSourceSha, name);
        Directory.Exists(h.Git.Source).ShouldBeTrue(name);
        await using var db = h.CreateContext();
        (await db.AgentTasks.AnyAsync(t => t.ParentTaskId == h.Git.TaskId)).ShouldBeFalse(name);
        (await db.AgentTaskEvents.AnyAsync(e => e.Type == AgentTaskEventType.Conflicted)).ShouldBeFalse(name);
        (await db.AgentTaskLandRequests.SingleAsync(r => r.Id == requestId)).IsPending.ShouldBeFalse(name);
        (await db.AgentTaskEvents.SingleAsync(e => e.LandRequestId == requestId && e.IsLandTerminal))
            .Type.ShouldBe(AgentTaskEventType.LandRefused, name);
    }

    [Test]
    public async Task C2605_RejectsUnverifiedMerge()
    {
        await using var h = new LandingProtocolHarness();
        var (tip, target, _) = await SeedGraphAsync(h);
        string? verified = null;
        h.Verifier.Passed = false;
        h.Verifier.Barrier = () => { verified = h.Git.LandHead; return Task.CompletedTask; };
        var request = await h.RequestAsync(Selected, tip);
        await h.RunQueuedAsync(Selected);
        verified.ShouldBe(tip);
        h.Verifier.Invocations.Single().Filter.ShouldBe(Selected);
        var op = (await h.OperationAsync()).ShouldNotBeNull();
        op.LastReason.ShouldBe("verification_failed");
        op.VerificationPassed.ShouldBeFalse();
        op.VerifiedSourceSha.ShouldBeNull();
        await AssertUnpublishedAsync(h, op, request.RequestId, target, "verification");
        await using var db = h.CreateContext();
        var stages = await db.StageOutcomes.Where(s => s.SubjectTaskId == h.Git.TaskId && s.Source == StageOutcomeSource.Server)
            .ToDictionaryAsync(s => s.Stage, s => s.Outcome);
        stages[OrchestrationStage.Rebase].ShouldBe(StageOutcomeKind.Skipped);
        stages[OrchestrationStage.Verify].ShouldBe(StageOutcomeKind.Found);
    }

    [Test]
    public async Task C2605_ResumesPreparedMergeWithCurrentApproval()
    {
        foreach (var cut in new[] { "prepared", "superseded", "lost ack" })
        {
            await using var h = new LandingProtocolHarness();
            var (tip, target, _) = await SeedGraphAsync(h);
            Guid evidence;
            await using (var db = h.CreateContext())
                evidence = await LandApprovalSeeds.AddReviewAsync(db, await db.AgentTasks.SingleAsync(), tip);
            var request = await h.RequestAsync(Selected, tip, evidence);
            var lostAck = cut == "lost ack";
            if (lostAck) h.Fault.Matches = op => op.Phase == LandPhase.PushStarted && op.PushExitCode.HasValue;
            else
            {
                h.Fault.Phase = LandPhase.Prepared;
                h.Fault.AfterCommit = true;
            }
            string? verified = null;
            bool window = false;
            h.Verifier.Barrier = async () =>
            {
                verified = h.Git.LandHead;
                var leases = h.Services.GetRequiredService<IRepositoryMutationLease>();
                await using var probe = await leases.TryAcquirePreflightAsync(h.Git.Repository,
                    RepositoryPreflight.Fetch(Guid.NewGuid(), tip), new(null, RepositoryLeasePurposes.StartRefFetch), default);
                window = probe is not null;
                if (cut != "superseded") return;
                await using var db = h.CreateContext();
                db.StageOutcomes.Add(new StageOutcome
                {
                    Id = Guid.NewGuid(), Stage = OrchestrationStage.Review, Outcome = StageOutcomeKind.Found,
                    Source = StageOutcomeSource.Orchestrator, SubjectTaskId = h.Git.TaskId, StageTaskId = Guid.NewGuid(),
                    SupersedesId = evidence, RecordedAt = DateTime.UtcNow,
                });
                await db.SaveChangesAsync();
            };
            await Should.ThrowAsync<LandingProtocolHarness.InjectedSaveFailure>(() => h.RunQueuedAsync(Selected), cut);
            h.Fault.Triggered.ShouldBeTrue(cut);
            var saved = (await h.OperationAsync()).ShouldNotBeNull(cut);
            saved.Phase.ShouldBe(lostAck ? LandPhase.PushStarted : LandPhase.Prepared, cut);
            saved.RebasedSourceSha.ShouldBe(tip, cut);
            saved.PreparedAt.ShouldNotBeNull(cut);
            saved.PushExitCode.ShouldBeNull(cut);
            saved.CleanupStartedAt.ShouldBeNull(cut);
            saved.RemoteConfirmedAt.ShouldBeNull(cut);
            h.Git.Refs[saved.RecoveryRefPrefix + "/prepared"].ShouldBe(tip, cut);
            h.Verifier.Calls.ShouldBe(lostAck ? 1 : 0, cut);
            h.Git.RemoteTarget.ShouldBe(lostAck ? tip : target, cut);
            h.Fault.Phase = null;
            h.Fault.Matches = null;
            await h.RestartServicesAsync();
            await h.SweepAsync();
            h.Queue.Capture(DateTime.UtcNow).Waiting.Single().RequestId.ShouldBe(request.RequestId, cut);
            await h.RunQueuedAsync(Selected);
            var resumed = (await h.OperationAsync()).ShouldNotBeNull(cut);
            h.Git.Trace.Count(ParentRead).ShouldBe(1, cut);
            resumed.Id.ShouldBe(saved.Id, cut);
            resumed.ApprovalLandRequestId.ShouldBe(request.RequestId, cut);
            resumed.PreparedAt.ShouldBe(saved.PreparedAt, cut);
            resumed.RebaseStartedAt.ShouldBeNull(cut);
            h.Verifier.Invocations.Single().Filter.ShouldBe(Selected, cut);
            window.ShouldBeTrue(cut);
            verified.ShouldBe(tip, cut);
            if (cut == "superseded")
            {
                resumed.LastReason.ShouldBe("review_evidence_superseded", cut);
                await AssertUnpublishedAsync(h, resumed, request.RequestId, target, cut);
                continue;
            }
            new AgentTaskLandingState().HasPublication(resumed).ShouldBeTrue(cut);
            resumed.Publication.ShouldBe(lostAck ? LandPublicationOutcome.AlreadyPresent : LandPublicationOutcome.Landed, cut);
            resumed.ObservedRemoteTargetSha.ShouldBe(tip, cut);
            Pushes(h.Git).ShouldBe(1, cut);
            resumed.Cleanup.ShouldBe(LandCleanupStatus.Complete, cut);
        }
    }

    [Test]
    public async Task C2605_RefusesDirectTargetRaceWithoutRetry()
    {
        foreach (var race in new[] { "direct", "linear", "peer" })
        {
            await using var h = new LandingProtocolHarness();
            h.LandSettings.LandTargetRaceRetries = 2;
            var (tip, _, _) = await SeedGraphAsync(h, race);
            var seen = new List<string?>();
            string? moved = null;
            h.Verifier.Barrier = () =>
            {
                seen.Add(h.Git.LandHead);
                if (race == "peer") h.Git.SetRemoteContainsSource();
                else moved ??= h.Git.AdvanceRemoteTarget();
                return Task.CompletedTask;
            };
            var request = await h.RequestAsync(Selected, tip);
            await h.RunQueuedAsync(Selected);
            await using var db = h.CreateContext();
            var ops = await db.AgentTaskLandings.Where(o => o.TaskId == h.Git.TaskId).ToListAsync();
            ops.Count.ShouldBe(race == "linear" ? 2 : 1, race);
            var warnings = await db.AgentTaskEvents.Where(e => e.AgentTaskId == h.Git.TaskId && e.Type == AgentTaskEventType.Warning)
                .Select(e => e.Detail).ToListAsync();
            warnings.Count(w => w?.Contains("retry 1 of 2") == true).ShouldBe(race == "linear" ? 1 : 0, race);
            if (race == "linear")
            {
                ops.Single(o => !o.Active).LastReason.ShouldBe("remote_changed_before_push", race);
                ops.Single(o => o.Active).Publication.ShouldBe(LandPublicationOutcome.Landed, race);
                seen.Count.ShouldBe(2, race);
                Pushes(h.Git).ShouldBe(1, race);
                continue;
            }

            seen.Single().ShouldBe(tip, race);
            h.Git.Trace.Count(ParentRead).ShouldBe(1, race);
            var op = ops.Single();
            if (race == "peer")
            {
                op.Publication.ShouldBe(LandPublicationOutcome.AlreadyPresent, race);
                h.Git.RemoteTarget.ShouldBe(tip, race);
                Pushes(h.Git).ShouldBe(0, race);
                continue;
            }
            op.LastReason.ShouldBe("remote_changed_before_push", race);
            await AssertUnpublishedAsync(h, op, request.RequestId, moved.ShouldNotBeNull(), race);
            var state = new AgentTaskLandingState();
            state.CanReplaceRefused(op, explicitRequest: false, leaseHeld: true).ShouldBeFalse();
            state.CanReplaceRefused(op, explicitRequest: true, leaseHeld: true).ShouldBeTrue();
        }
    }

    [Test]
    public async Task C2129_TimeoutReleasesHolderAndJoinsWorker()
    {
        await CheckAsync(failCleanup: false);
        await CheckAsync(failCleanup: true);

        static async Task CheckAsync(bool failCleanup)
        {
            var timeout = new TimeoutException("observation");
            var rollbackError = new InvalidOperationException("rollback");
            var workerError = new InvalidOperationException("worker");
            var worker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releases = 0;
            Task ReleaseAsync()
            {
                releases++;
                return failCleanup ? Task.FromException(rollbackError) : Task.CompletedTask;
            }

            Task cleanup;
            int releasesBeforeWorker;
            bool completedBeforeWorker;
            try
            {
                // Observation and rollback settle inline. Only the join can suspend the helper.
                cleanup = ObserveAndJoinAsync(worker.Task, Task.FromException(timeout), ReleaseAsync);
                releasesBeforeWorker = releases;
                completedBeforeWorker = cleanup.IsCompleted;
            }
            finally
            {
                if (failCleanup) worker.SetException(workerError);
                else worker.SetResult();
            }

            Exception? failure = null;
            try { await cleanup; }
            catch (Exception ex) { failure = ex; }
            await worker.Task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            releasesBeforeWorker.ShouldBe(1);
            releases.ShouldBe(1);
            completedBeforeWorker.ShouldBeFalse();
            if (!failCleanup)
            {
                failure.ShouldBeSameAs(timeout);
                return;
            }

            var errors = failure.ShouldBeOfType<AggregateException>().InnerExceptions;
            errors.Count.ShouldBe(3);
            errors[0].ShouldBeSameAs(timeout);
            errors[1].ShouldBeSameAs(rollbackError);
            errors[2].ShouldBeSameAs(workerError);
        }
    }

    private static async Task ObserveAndJoinAsync(Task worker, Task observation, Func<Task> release)
    {
        List<Exception> failures = [];
        try { await observation; }
        catch (Exception ex) { failures.Add(ex); }
        finally
        {
            try { await release(); }
            catch (Exception ex) { failures.Add(ex); }
            try { await worker; }
            // An early exit can already have surfaced this error during observation.
            catch (Exception ex) { if (!failures.Contains(ex)) failures.Add(ex); }
        }

        if (failures.Count == 1) ExceptionDispatchInfo.Throw(failures[0]);
        if (failures.Count > 1) throw new AggregateException(failures);
    }

    [Test]
    public async Task ContendedMergeHelperKeepsTheSameLandRequestPending()
    {
        var waiter = new WorkspaceAdmissionWaitProbe();
        await using var h = new LandingProtocolHarness { WorkspaceFence = true };
        h.Interceptors.Add(waiter);
        h.ConfigureServices = services =>
            services.AddSingleton(Options.Create(new WorkspaceAdmissionSettings { LockTimeoutMilliseconds = 100 }));
        await h.InitializeAsync();
        await h.AddSourceAsync();
        var requestId = (await h.RequestAsync()).RequestId;
        var parentId = h.Git.TaskId;
        waiter.Reset();
        var context = TestContext.Current!;
        var clock = new Stopwatch();
        long? conflictMs = null, entryMs = null, blockedMs = null, rollbackMs = null, releasedMs = null, finishedMs = null;
        h.Git.BeforeCommand = (_, args) => Task.FromResult<LandingGitResult?>(args switch
        {
            ["diff", "--name-only", "--diff-filter=U", "-z"] => new(0, "conflict.cs\0", ""),
            _ when args.Contains("rebase") && !args.Contains("--abort") => Conflict(),
            _ => null,
        });

        await using var db = h.CreateContext();
        await using var holder = new Npgsql.NpgsqlConnection(h.Schema.ConnectionString);
        clock.Start();
        await holder.OpenAsync(context.Execution.CancellationToken);
        var openMs = clock.ElapsedMilliseconds;
        await using var transaction = await WorkspaceAdmissionWaitProbe.HoldAsync(holder);
        context.Output.WriteLine($"C2129 request={requestId} parent={parentId} holder={holder.ProcessID} " +
            $"openMs={openMs} holdMs={clock.ElapsedMilliseconds - openMs}");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.Execution.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var phase = "command entry";
        var outcome = "unknown";
        clock.Restart();
        var land = RunAsWorkerAsync();
        try
        {
            await ObserveAndJoinAsync(land, ObserveAsync(), ReleaseAsync);
            var readMs = clock.ElapsedMilliseconds;
            var ct = context.Execution.CancellationToken;
            var resolved = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == requestId, ct);
            resolved.State.ShouldBe(LandRequestState.NeedsResolution);
            var child = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.ParentTaskId == parentId, ct);
            child.Role.ShouldBe(AgentTaskRole.Merge);
            var refused = await db.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == parentId
                && e.Type == AgentTaskEventType.LandRefused, ct);
            context.Output.WriteLine($"C2129 joined request={resolved.Id} state={resolved.State} " +
                $"child={child.Id} role={child.Role} refused={refused} readMs={clock.ElapsedMilliseconds - readMs}");
            refused.ShouldBeFalse();
        }
        finally
        {
            context.Output.WriteLine($"C2129 elapsedMs={clock.ElapsedMilliseconds} lastObservation={phase} " +
                $"worker={outcome} startMs=0 conflictMs={Ms(conflictMs)} startToEntryMs={Ms(entryMs)} " +
                $"conflictToEntryMs={Ms(entryMs - conflictMs)} blockedMs={Ms(blockedMs)} " +
                $"rollbackStartMs={Ms(rollbackMs)} rollbackReturnMs={Ms(releasedMs)} workerFinishMs={Ms(finishedMs)}");
        }

        static string Ms(long? value) => value?.ToString() ?? "unknown";

        LandingGitResult Conflict()
        {
            conflictMs = clock.ElapsedMilliseconds;
            return new(1, "", "content conflict");
        }

        async Task ObserveAsync()
        {
            var ct = deadline.Token;
            await BeforeWorkerExitAsync(waiter.Entered.Task.WaitAsync(ct));
            entryMs = clock.ElapsedMilliseconds;
            conflictMs.ShouldNotBeNull();
            phase = "PostgreSQL block";
            await BeforeWorkerExitAsync(waiter.WaitForPostgresAsync(holder, transaction, ct));
            blockedMs = clock.ElapsedMilliseconds;
            context.Output.WriteLine($"C2129 holder={holder.ProcessID} blocks backend={waiter.BackendPid}");

            phase = "interactive limit";
            var stayedPending = await WorkspaceAdmissionWaitProbe.StillWaitingAsync(land).WaitAsync(ct);
            if (!stayedPending) await land;
            stayedPending.ShouldBeTrue();
            phase = "held reads";
            var readMs = clock.ElapsedMilliseconds;
            var held = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == requestId, ct);
            var hasChild = await db.AgentTasks.AnyAsync(t => t.ParentTaskId == parentId, ct);
            context.Output.WriteLine($"C2129 held request={held.Id} pending={held.IsPending} state={held.State} " +
                $"hasChild={hasChild} readMs={clock.ElapsedMilliseconds - readMs}");
            held.IsPending.ShouldBeTrue();
            held.State.ShouldNotBe(LandRequestState.NeedsResolution);
            hasChild.ShouldBeFalse();
            phase = "held state confirmed";
        }

        async Task BeforeWorkerExitAsync(Task signal)
        {
            if (await Task.WhenAny(signal, land) == signal)
            {
                await signal;
                return;
            }

            // Drain any active blocker query before rollback reuses the holder connection.
            deadline.Cancel();
            try { await signal; }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            await land;
            throw new InvalidOperationException($"Land worker completed before {phase}.");
        }

        async Task ReleaseAsync()
        {
            rollbackMs = clock.ElapsedMilliseconds;
            await transaction.RollbackAsync(CancellationToken.None);
            releasedMs = clock.ElapsedMilliseconds;
        }

        async Task RunAsWorkerAsync()
        {
            try { outcome = (await h.RunAsync(deadline.Token)).ToString(); }
            catch (Exception ex)
            {
                outcome = ex.GetType().Name;
                try { await h.FailAsync(ex); }
                catch (Exception handling) { throw new AggregateException(ex, handling); }
                throw;
            }
            finally { finishedMs = clock.ElapsedMilliseconds; }
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C448_V10_A_source_that_moves_while_its_remote_is_observed_refuses_before_an_operation(bool contained)
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        if (!contained) await h.AddSourceAsync();
        string? moved = null;
        h.Git.AfterCommand = async (_, args, result) =>
        {
            // CARD-0688 D-2: the first fetch is the resolver's observation of the source, before the target's.
            if (moved is not null || args[0] != "fetch" || !result.Succeeded) return;
            args.ShouldContain(a => a.StartsWith(h.Git.SourceRef + ":", StringComparison.Ordinal));
            moved = "";
            await h.Git.RequiredAsync(h.Git.Source, "commit", "--allow-empty", "-m", "new writer");
            moved = h.Git.SourceHead;
        };

        await h.RunAsync();

        moved.ShouldNotBeNullOrEmpty("the observation of the source must be reached");
        (await h.OperationAsync()).ShouldBeNull("the moved branch refuses before an operation, pin or rebase exists");
        await using var db = h.CreateContext();
        (await db.AgentTaskLandRequests.SingleAsync(r => r.TaskId == h.Git.TaskId)).SourceRefusalReason.ShouldBe("source_changed");
        h.Git.Trace.ShouldNotContain(a => a[0] == "push" || a.Contains("remove") || a.Contains("rebase"));
        h.Git.SourceHead.ShouldBe(moved);
        Directory.Exists(h.Git.Source).ShouldBeTrue();
        await h.Git.AssertRemoteSourceAsync();
    }

    [Test]
    [Arguments("remote", "advance", false)]
    [Arguments("remote", "dirty", false)]
    [Arguments("remote", "staged", false)]
    [Arguments("remote", "untracked", false)]
    [Arguments("remote", "switch", false)]
    [Arguments("remote", "metadata", false)]
    [Arguments("remote", "metadata-path", false)]
    [Arguments("remote", "metadata-target", false)]
    [Arguments("remote", "metadata-repository", false)]
    [Arguments("remote", "advance", true)]
    [Arguments("remote", "dirty", true)]
    [Arguments("remote", "staged", true)]
    [Arguments("remote", "untracked", true)]
    [Arguments("remote", "switch", true)]
    [Arguments("remote", "metadata", true)]
    [Arguments("remote", "metadata-path", true)]
    [Arguments("remote", "metadata-target", true)]
    [Arguments("remote", "metadata-repository", true)]
    [Arguments("BeforeRebaseIntent", "advance", false)]
    [Arguments("BeforeRebaseIntent", "dirty", false)]
    [Arguments("BeforeRebaseIntent", "staged", false)]
    [Arguments("BeforeRebaseIntent", "untracked", false)]
    [Arguments("BeforeRebaseIntent", "switch", false)]
    [Arguments("BeforeRebaseIntent", "metadata", false)]
    [Arguments("BeforeRebaseIntent", "metadata-path", false)]
    [Arguments("BeforeRebaseIntent", "metadata-target", false)]
    [Arguments("BeforeRebaseIntent", "metadata-repository", false)]
    [Arguments("RebaseStarted", "advance", false)]
    [Arguments("RebaseStarted", "dirty", false)]
    [Arguments("RebaseStarted", "staged", false)]
    [Arguments("RebaseStarted", "untracked", false)]
    [Arguments("RebaseStarted", "switch", false)]
    [Arguments("RebaseStarted", "metadata", false)]
    [Arguments("RebaseStarted", "metadata-path", false)]
    [Arguments("RebaseStarted", "metadata-target", false)]
    [Arguments("RebaseStarted", "metadata-repository", false)]
    [Arguments("Prepared", "advance", false)]
    [Arguments("Prepared", "dirty", false)]
    [Arguments("Prepared", "staged", false)]
    [Arguments("Prepared", "untracked", false)]
    [Arguments("Prepared", "switch", false)]
    [Arguments("Prepared", "metadata", false)]
    [Arguments("Prepared", "metadata-path", false)]
    [Arguments("Prepared", "metadata-target", false)]
    [Arguments("Prepared", "metadata-repository", false)]
    [Arguments("Verified", "advance", false)]
    [Arguments("Verified", "dirty", false)]
    [Arguments("Verified", "staged", false)]
    [Arguments("Verified", "untracked", false)]
    [Arguments("Verified", "switch", false)]
    [Arguments("Verified", "metadata", false)]
    [Arguments("Verified", "metadata-path", false)]
    [Arguments("Verified", "metadata-target", false)]
    [Arguments("Verified", "metadata-repository", false)]
    [Arguments("TargetAdvanceStarted", "advance", false)]
    [Arguments("TargetAdvanceStarted", "dirty", false)]
    [Arguments("TargetAdvanceStarted", "staged", false)]
    [Arguments("TargetAdvanceStarted", "untracked", false)]
    [Arguments("TargetAdvanceStarted", "switch", false)]
    [Arguments("TargetAdvanceStarted", "metadata", false)]
    [Arguments("TargetAdvanceStarted", "metadata-path", false)]
    [Arguments("TargetAdvanceStarted", "metadata-target", false)]
    [Arguments("TargetAdvanceStarted", "metadata-repository", false)]
    [Arguments("LocalTargetAdvanced", "advance", false)]
    [Arguments("LocalTargetAdvanced", "dirty", false)]
    [Arguments("LocalTargetAdvanced", "staged", false)]
    [Arguments("LocalTargetAdvanced", "untracked", false)]
    [Arguments("LocalTargetAdvanced", "switch", false)]
    [Arguments("LocalTargetAdvanced", "metadata", false)]
    [Arguments("LocalTargetAdvanced", "metadata-path", false)]
    [Arguments("LocalTargetAdvanced", "metadata-target", false)]
    [Arguments("LocalTargetAdvanced", "metadata-repository", false)]
    [Arguments("BeforePushIntent", "advance", false)]
    [Arguments("BeforePushIntent", "dirty", false)]
    [Arguments("BeforePushIntent", "staged", false)]
    [Arguments("BeforePushIntent", "untracked", false)]
    [Arguments("BeforePushIntent", "switch", false)]
    [Arguments("BeforePushIntent", "metadata", false)]
    [Arguments("BeforePushIntent", "metadata-path", false)]
    [Arguments("BeforePushIntent", "metadata-target", false)]
    [Arguments("BeforePushIntent", "metadata-repository", false)]
    [Arguments("PushStarted", "advance", false)]
    [Arguments("PushStarted", "dirty", false)]
    [Arguments("PushStarted", "staged", false)]
    [Arguments("PushStarted", "untracked", false)]
    [Arguments("PushStarted", "switch", false)]
    [Arguments("PushStarted", "metadata", false)]
    [Arguments("PushStarted", "metadata-path", false)]
    [Arguments("PushStarted", "metadata-target", false)]
    [Arguments("PushStarted", "metadata-repository", false)]
    public async Task C448_V10_EachAcknowledgedBoundaryRechecksSource(string boundary, string change, bool contained)
    {
        // The commit callback and the cleanup journal open a second connection while the first is in use.
        // Allow a 30s host stall on top of Npgsql's 15s login budget. SQL still times out after 30s.
        await using var h = new LandingProtocolHarness { ConnectionTimeoutSeconds = 45 };
        await h.InitializeAsync();
        if (!contained) await h.AddSourceAsync();
        if (boundary == "Prepared")
        {
            await using var db = h.CreateContext();
            var task = await db.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId);
            task.LandVerifyFilter = "/*/*/Required/*";
            await db.SaveChangesAsync();
        }
        var observedFetches = 0;
        var afterBoundary = 0;
        var fired = false;
        string? retainedSha = null;
        async Task MutateAsync()
        {
            if (fired) return;
            fired = true;
            if (change == "advance")
                await h.Fixture.RequiredAsync(h.Fixture.Source, "commit", "--allow-empty", "-m", "new writer");
            else if (change == "switch")
                await h.Fixture.RequiredAsync(h.Fixture.Source, "checkout", "-b", "another-source-writer");
            else if (change is "dirty" or "staged" or "untracked")
            {
                await File.WriteAllTextAsync(Path.Combine(h.Fixture.Source, change == "untracked" ? "new.txt" : "keep.txt"), "new writer bytes\n");
                if (change == "staged") await h.Fixture.RequiredAsync(h.Fixture.Source, "add", "keep.txt");
            }
            else
            {
                await using var db = h.CreateContext();
                var task = await db.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId);
                if (change == "metadata-path") task.WorktreePath = Path.Combine(h.Fixture.Root, "different-recorded-source");
                else if (change == "metadata-target") task.MergeTargetRef = "different-recorded-target";
                else if (change == "metadata-repository") task.RepoPath = h.Fixture.Remote;
                else task.WorktreeBranch = "different-recorded-source";
                await db.SaveChangesAsync();
            }
            retainedSha = (await h.Fixture.RequiredAsync(h.Fixture.Source, "rev-parse", "HEAD")).Trim();
            afterBoundary = h.Fixture.Git.Trace.Count;
        }
        // CARD-0688 D-4: schema 3 has no target-advance phases before publication, so the two legacy boundaries
        // collapse onto Verified, the last acknowledged boundary before the push.
        var acknowledged = boundary is "TargetAdvanceStarted" or "LocalTargetAdvanced" ? "Verified" : boundary;
        h.Fault.AfterAcknowledged = async phase => { if (phase.ToString() == acknowledged) await MutateAsync(); };
        h.Fixture.Git.AfterCommand = async (_, args, result) =>
        {
            if (args[0] == "fetch" && result.Succeeded && args.Any(a => a.StartsWith(h.Fixture.TargetRef, StringComparison.Ordinal)))
            {
                observedFetches++;
                if (boundary == "remote" || boundary == "BeforePushIntent" && observedFetches == 2) await MutateAsync();
            }
            // Before rebase intent: the containment check against the observed target, after the recovery pins.
            if (boundary == "BeforeRebaseIntent" && args is ["merge-base", "--is-ancestor", _, var target]
                && target == h.Fixture.SeedSha
                && h.Fixture.Git.Trace.Any(a => a[0] == "update-ref" && a[1].EndsWith("/target-before", StringComparison.Ordinal)))
                await MutateAsync();
        };
        h.Fixture.Git.Trace.Clear();
        await h.RunAsync();
        fired.ShouldBeTrue("the named boundary must be reached before claiming refusal coverage");
        var op = (await h.OperationAsync()).ShouldNotBeNull();
        Directory.Exists(h.Fixture.Source).ShouldBeTrue();
        (await h.Fixture.RequiredAsync(h.Fixture.Source, "rev-parse", "HEAD")).Trim().ShouldBe(retainedSha);
        if (change is "dirty" or "staged" or "untracked")
            (await File.ReadAllTextAsync(Path.Combine(h.Fixture.Source, change == "untracked" ? "new.txt" : "keep.txt"))).ShouldBe("new writer bytes\n");
        if (change == "staged") (await h.Fixture.RequiredAsync(h.Fixture.Source, "diff", "--cached")).ShouldContain("new writer bytes");
        if (change is "dirty" or "staged" or "untracked" or "switch")
        {
            // CARD-0688 D-2 / I-4 / I-5: the task worktree's tree and checked-out branch are not landing
            // preconditions any more (the land publishes from the branch ref); guarded cleanup keeps them as residue.
            op.RemoteConfirmedAt.ShouldNotBeNull();
            op.Cleanup.ShouldBe(LandCleanupStatus.Refused);
            op.LastReason.ShouldBe(change == "switch" ? "source_branch_mismatch" : "source_dirty");
            h.Fixture.Git.Trace.ShouldNotContain(a => a.Contains("remove"));
            await h.Fixture.AssertRemoteSourceAsync();
            return;
        }
        op.RemoteConfirmedAt.ShouldBeNull("changed source cannot receive an AlreadyPresent/publication receipt");
        // CARD-0688 D-4: the first target observation now happens while the operation is created, so a task-coordinate
        // change there is caught by the protocol's entry identity check rather than the per-checkpoint recheck.
        op.LastReason.ShouldBe(change == "advance" ? "source_changed"
            : boundary != "remote" ? "task_coordinates_changed"
            : change == "metadata-repository" ? "repository_lease_required" : "pending_operation_coordinates_changed");
        h.Fixture.Git.Trace.ShouldNotContain(a => a[0] == "push" || a.Contains("remove"));
        if (boundary is "remote" or "BeforeRebaseIntent" or "RebaseStarted")
            h.Fixture.Git.Trace.ShouldNotContain(a => a.Contains("rebase"), "source fence must precede the rebase request");
        if (boundary == "remote") op.SourcePinned.ShouldBeFalse("changed source cannot be pinned after the creation observation");
        if (boundary == "BeforeRebaseIntent") op.RebaseStartedAt.ShouldBeNull("the source fence must precede rebase intent");
        if (boundary == "Prepared") h.Verifier.Calls.ShouldBe(0, "source changes must refuse before running verification");
        if (boundary is "Verified" or "TargetAdvanceStarted" or "LocalTargetAdvanced")
            op.Phase.ShouldBe(LandPhase.Verified, "source changes must refuse before push intent");
        if (boundary is "Verified" or "LocalTargetAdvanced")
            h.Fixture.Git.Trace.Skip(afterBoundary).ShouldNotContain(a => a[0] == "fetch" && a.Any(x => x.StartsWith(h.Fixture.TargetRef, StringComparison.Ordinal)), "source changes must refuse before a new publication observation");
        if (boundary == "BeforePushIntent") op.PushStartedAt.ShouldBeNull("source changes must refuse before push intent");
        h.Fixture.Git.Trace.ShouldNotContain(a => a.Contains("--ff-only") || a[0] == "update-ref" && a.Contains(h.Fixture.TargetRef),
            "source changes must refuse before advancing the target");
        await h.Fixture.AssertRemoteSourceAsync();
    }

    [Test]
    [Arguments("source-ref")]
    [Arguments("source-path")]
    [Arguments("target")]
    [Arguments("repository")]
    public async Task C448_V10_VerificationCannotFreezeOldTaskCoordinates(string change)
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        await using (var db = h.CreateContext())
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId);
            task.LandVerifyFilter = "/*/*/Fixture/*";
            await db.SaveChangesAsync();
        }
        h.Verifier.Barrier = async () =>
        {
            await using var db = h.CreateContext();
            var task = await db.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId);
            switch (change)
            {
                case "source-ref": task.WorktreeBranch = "other"; break;
                case "source-path": task.WorktreePath = h.Fixture.Repository; break;
                case "target": task.MergeTargetRef = "other"; break;
                case "repository": task.RepoPath = h.Fixture.Remote; break;
            }
            await db.SaveChangesAsync();
        };
        h.Fixture.Git.Trace.Clear();
        await h.RunAsync();
        h.Verifier.Calls.ShouldBe(1);
        h.Fixture.Git.Trace.ShouldNotContain(a => a.Contains("--ff-only") || a[0] == "push" || a.Contains("remove"));
        (await h.OperationAsync())!.LastReason.ShouldBe("task_coordinates_changed");
        Directory.Exists(h.Fixture.Source).ShouldBeTrue();
        await h.Fixture.AssertRemoteSourceAsync();
    }
}

