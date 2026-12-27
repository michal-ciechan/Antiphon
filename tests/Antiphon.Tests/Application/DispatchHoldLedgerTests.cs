using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0672 V-8 (D-3): every hold sentence the dispatcher writes maps to one ledger class, and the
/// ledger sums stints between consecutive Held rows.
/// </summary>
[Category("Unit")]
public sealed class DispatchHoldLedgerTests
{
    private static readonly DateTime T0 = new(2026, 9, 25, 12, 0, 0, DateTimeKind.Utc);

    public static IEnumerable<Func<(string Detail, DispatchHoldClass Expected)>> HoldSentences()
    {
        yield return () => (DispatchHoldDetails.LeaseHeldByLand("abcd1234", "a land", "ef012345", T0), DispatchHoldClass.Lease);
        yield return () => (DispatchHoldDetails.LeaseHeldByOwner(Guid.NewGuid(), "land", T0), DispatchHoldClass.Lease);
        yield return () => (DispatchHoldDetails.LeaseHeldByOwner(Guid.NewGuid(), "land", T0,
            new LandingCurrentStep(LandingCurrentStep.Pushing, T0)), DispatchHoldClass.Lease);
        yield return () => (DispatchHoldDetails.LeaseFenced("unfinished repository child journal"), DispatchHoldClass.Lease);
        yield return () => (DispatchHoldDetails.LeaseOccupiedUnknown, DispatchHoldClass.Lease);
        yield return () => (DispatchHoldDetails.RemoteMirrorRequested("server2", T0), DispatchHoldClass.RemotePrep);
        yield return () => (DispatchHoldDetails.RemotePrepBackoff("server2", 2, T0), DispatchHoldClass.RemotePrep);
        yield return () => (DispatchHoldDetails.RunnerAtCapacity("server2", 2, 2), DispatchHoldClass.Runner);
        yield return () => (DispatchHoldDetails.RunnerUnavailable("server2", "not connected"), DispatchHoldClass.Runner);
        yield return () => (DispatchHoldDetails.ConcurrencyCap(6), DispatchHoldClass.Cap);
        yield return () => ("waiting for ClaudeCode capacity (any alias); capacity wait abcd1234 not yet granted.", DispatchHoldClass.Cap);
        yield return () => (DispatchHoldDetails.PinnedAgentParkedOn("pool-a", "abcd1234", AgentTaskStatus.Blocked), DispatchHoldClass.Agent);
        yield return () => (DispatchHoldDetails.StandingAgentBusy("interp", "abcd1234", AgentTaskStatus.Working), DispatchHoldClass.Agent);
        yield return () => ("abcd1234 is landing", DispatchHoldClass.Landing);
        yield return () => ("routing pin not before 2099-01-01T00:00:00Z; dispatch paused (wait).", DispatchHoldClass.Routing);
        yield return () => ("fable is held; dispatch paused for that model.", DispatchHoldClass.Routing);
        yield return () => ("Held: running task abcd1234 \"a writer\" is already writing in this shared checkout (Shared/Shared; no intersecting scope).", DispatchHoldClass.Scope);
        yield return () => (DispatchHoldDetails.SiblingInspectionPending, DispatchHoldClass.SiblingInspection);
        yield return () => (DispatchHoldDetails.SiblingInspectionCapacity, DispatchHoldClass.SiblingInspection);
        yield return () => (DispatchHoldDetails.SiblingIntegrationUnknown, DispatchHoldClass.SiblingInspection);
        yield return () => (DispatchHoldDetails.Escalation(DispatchHoldDetails.WarningPrefix, 400, T0, T0,
            DispatchHoldDetails.RunnerAtCapacity("server2", 1, 1), 2, 6, ["abcd1234"]), DispatchHoldClass.Runner);
        yield return () => ("something nobody writes", DispatchHoldClass.Other);
    }

    [Test]
    [MethodDataSource(nameof(HoldSentences))]
    public void C672_ClassOf_maps_every_hold_sentence(string detail, DispatchHoldClass expected)
    {
        DispatchHoldDetails.ClassOf(detail).ShouldBe(expected, detail);
    }

    [Test]
    public void A_task_title_quoted_in_a_scope_hold_does_not_reclass_it()
    {
        var detail = "Held: running task abcd1234 \"repository mutation lease is landing\" is already writing in this shared checkout (Shared/Shared).";
        DispatchHoldDetails.ClassOf(detail).ShouldBe(DispatchHoldClass.Scope);
    }

    [Test]
    public void FromRows_sums_stints_ignores_the_previous_stint_and_runs_the_open_one_to_now()
    {
        var lease = DispatchHoldDetails.LeaseOccupiedUnknown;
        var prep = DispatchHoldDetails.RemoteMirrorRequested("server2", T0);
        var runner = DispatchHoldDetails.RunnerAtCapacity("server2", 1, 1);
        var floor = T0.AddSeconds(-10);
        var rows = new[]
        {
            (T0.AddSeconds(-500), DispatchHoldDetails.ConcurrencyCap(6)), // before the floor: ignored
            (T0.AddSeconds(150), lease),
            (T0, lease),
            (T0.AddSeconds(120), prep),
            (T0.AddSeconds(300), runner),
        };

        var ledger = DispatchHoldLedger.FromRows(rows, floor, T0.AddSeconds(340));

        ledger.SecondsFor(DispatchHoldClass.Lease).ShouldBe(270);
        ledger.SecondsFor(DispatchHoldClass.RemotePrep).ShouldBe(30);
        ledger.SecondsFor(DispatchHoldClass.Runner).ShouldBe(40);
        ledger.SecondsFor(DispatchHoldClass.Cap).ShouldBe(0);
        ledger.OtherSeconds.ShouldBe(0);
        ledger.Dominant.ShouldBe(DispatchHoldClass.Lease);
        ledger.Describe().ShouldBe("leaseWait=270s; prepWait=30s; runnerWait=40s; capWait=0s; otherWait=0s; inspectionWait=0s; class=lease");
    }

    [Test]
    public void FromRows_other_sums_every_unnamed_class_and_names_the_dominant_one()
    {
        var rows = new[]
        {
            (T0, "abcd1234 is landing"),
            (T0.AddSeconds(100), DispatchHoldDetails.PinnedAgentParkedOn("pool-a", "abcd1234", AgentTaskStatus.Working)),
            (T0.AddSeconds(150), DispatchHoldDetails.ConcurrencyCap(6)),
        };

        var ledger = DispatchHoldLedger.FromRows(rows, DateTime.MinValue, T0.AddSeconds(170));

        ledger.OtherSeconds.ShouldBe(150);
        ledger.SecondsFor(DispatchHoldClass.Cap).ShouldBe(20);
        ledger.Dominant.ShouldBe(DispatchHoldClass.Landing);
        ledger.DominantName.ShouldBe("landing");
    }

    [Test]
    public void Lease_wins_a_tie_and_an_empty_ledger_names_none()
    {
        // This fixture's lease interval is the later one. Equal time follows that later class (CARD-1835).
        var tie = DispatchHoldLedger.FromRows(
            [(T0, DispatchHoldDetails.RunnerAtCapacity("server2", 1, 1)), (T0.AddSeconds(60), DispatchHoldDetails.LeaseOccupiedUnknown)],
            DateTime.MinValue, T0.AddSeconds(120));
        tie.SecondsFor(DispatchHoldClass.Runner).ShouldBe(60);
        tie.SecondsFor(DispatchHoldClass.Lease).ShouldBe(60);
        tie.Dominant.ShouldBe(DispatchHoldClass.Lease);

        var empty = DispatchHoldLedger.FromRows([], DateTime.MinValue, T0);
        empty.Dominant.ShouldBeNull();
        empty.Describe().ShouldEndWith("class=none");
    }

    /// <summary>
    /// CARD-1835 A-1. Equal totals name the class whose latest interval ends latest.
    /// A strict greater-than walk in enum order keeps Lease, and SiblingInspection loses every tie.
    /// </summary>
    [Test]
    public void C1835_equal_time_names_the_most_recent_class()
    {
        var inspectionLater = DispatchHoldLedger.FromRows(
            [
                (T0, DispatchHoldDetails.RunnerAtCapacity("server2", 1, 1)),
                (T0.AddSeconds(60), DispatchHoldDetails.SiblingInspectionPending),
            ],
            DateTime.MinValue,
            T0.AddSeconds(120));
        inspectionLater.SecondsFor(DispatchHoldClass.Runner).ShouldBe(60);
        inspectionLater.SecondsFor(DispatchHoldClass.SiblingInspection).ShouldBe(60);
        inspectionLater.Dominant.ShouldBe(DispatchHoldClass.SiblingInspection);

        var leaseLater = DispatchHoldLedger.FromRows(
            [
                (T0, DispatchHoldDetails.SiblingInspectionPending),
                (T0.AddSeconds(60), DispatchHoldDetails.LeaseOccupiedUnknown),
            ],
            DateTime.MinValue,
            T0.AddSeconds(120));
        leaseLater.SecondsFor(DispatchHoldClass.SiblingInspection).ShouldBe(60);
        leaseLater.SecondsFor(DispatchHoldClass.Lease).ShouldBe(60);
        leaseLater.Dominant.ShouldBe(DispatchHoldClass.Lease);

        var runnerLater = DispatchHoldLedger.FromRows(
            [
                (T0, DispatchHoldDetails.LeaseOccupiedUnknown),
                (T0.AddSeconds(60), DispatchHoldDetails.RunnerAtCapacity("server2", 1, 1)),
            ],
            DateTime.MinValue,
            T0.AddSeconds(120));
        runnerLater.SecondsFor(DispatchHoldClass.Lease).ShouldBe(60);
        runnerLater.SecondsFor(DispatchHoldClass.Runner).ShouldBe(60);
        runnerLater.Dominant.ShouldBe(DispatchHoldClass.Runner);
    }

    /// <summary>
    /// CARD-1835 A-2. A 60-character land title that itself contains <c>class=&lt;enum&gt;;</c>
    /// before <c>reason=</c> stays a lease. The reported class token is only the escalation header.
    /// </summary>
    [Test]
    public void C1835_title_class_token_does_not_reclassify_the_hold()
    {
        const string title = "class=siblinginspection; reason=quoted";
        var held = DispatchHoldDetails.LeaseHeldByLand("abcd1234", title, "ef012345", T0);
        held.ShouldContain("class=siblinginspection;");
        held.ShouldContain("reason=");
        DispatchHoldDetails.ClassOf(held).ShouldBe(DispatchHoldClass.Lease);

        var unknown = DispatchHoldDetails.LeaseUnknownAdmissionWriter("abcd1234", title, "ef012345");
        DispatchHoldDetails.ClassOf(unknown).ShouldBe(DispatchHoldClass.Lease);

        var ledger = DispatchHoldLedger.FromRows(
            [(T0, held)], DateTime.MinValue, T0.AddSeconds(120));
        var warning = DispatchHoldDetails.Escalation(
            DispatchHoldDetails.WarningPrefix, 120, T0, T0, held, 1, 6, ["abcd1234"], ledger);
        DispatchHoldDetails.ClassOf(warning).ShouldBe(DispatchHoldClass.Lease);
        var error = DispatchHoldDetails.Escalation(
            DispatchHoldDetails.ErrorPrefix, 120, T0, T0, held, 1, 6, ["abcd1234"], ledger);
        DispatchHoldDetails.ClassOf(error).ShouldBe(DispatchHoldClass.Lease);
    }

    /// <summary>
    /// CARD-1835 A-3. The operator HTTP guide names the pipeline queue reasons the review found missing.
    /// </summary>
    [Test]
    public void C1835_ops_http_lists_the_pipeline_queue_reasons()
    {
        var http = File.ReadAllText(Path.Combine(DelegateScriptRunner.RepoRoot, "docs", "ops-http.md"));
        http.ShouldContain("`siblingInspection`", Case.Sensitive);
        http.ShouldContain("`awaitingDispatch`", Case.Sensitive);
        http.ShouldContain("latest interval ends latest", Case.Sensitive);
    }

    /// <summary>
    /// CARD-1076 D-6. The parser is anchored on the owner sentence. A 32-hex run in any
    /// other hold, including a fenced journal that names a task, is not an owner.
    /// </summary>
    [Test]
    public void C1076_LeaseOwnerTaskId_parses_only_the_owner_sentence()
    {
        var owner = Guid.NewGuid();
        var when = new DateTimeOffset(2026, 10, 6, 12, 0, 0, TimeSpan.Zero);
        DispatchHoldDetails.LeaseOwnerTaskId(DispatchHoldDetails.LeaseHeldByOwner(owner, "land", when))
            .ShouldBe(owner);
        // CARD-0743: the step clause leaves the owner, and the reason inside an escalation, readable.
        var withStep = DispatchHoldDetails.LeaseHeldByOwner(owner, "land", when,
            new LandingCurrentStep(LandingCurrentStep.Rebasing, when.UtcDateTime));
        withStep.ShouldEndWith("; landing step: rebasing onto the target, since 2026-10-06T12:00:00.0000000Z.");
        DispatchHoldDetails.LeaseOwnerTaskId(withStep).ShouldBe(owner);
        DispatchHoldDetails.Reason(DispatchHoldDetails.Escalation(DispatchHoldDetails.WarningPrefix, 400, T0, T0,
            withStep, 2, 6, ["abcd1234"])).ShouldBe(withStep);
        DispatchHoldDetails.LeaseOwnerTaskId(
            DispatchHoldDetails.LeaseHeldByLand("abcd1234", "a land", "ef012345", when.UtcDateTime))
            .ShouldBeNull();
        DispatchHoldDetails.LeaseOwnerTaskId(DispatchHoldDetails.LeaseOccupiedUnknown).ShouldBeNull();
        DispatchHoldDetails.LeaseOwnerTaskId(
            DispatchHoldDetails.LeaseUnknownAdmissionWriter("abcd1234", "writer", "ef012345"))
            .ShouldBeNull();
        DispatchHoldDetails.LeaseOwnerTaskId(
            DispatchHoldDetails.LeaseFenced("journal of task " + Guid.NewGuid().ToString("N")))
            .ShouldBeNull();
    }

    public static IEnumerable<Func<(string Case, AgentTaskLandRequest? Request, AgentTaskLanding? Landing, string? Name, int Since)>> LandingSteps()
    {
        // Every time is seconds after the lease was acquired; a negative one belongs to an earlier hold.
        static DateTime At(int seconds) => T0.AddSeconds(seconds);
        static AgentTaskLandRequest Running(int attempt) =>
            new() { IsPending = true, State = LandRequestState.Running, LastAttemptAt = At(attempt) };
        static AgentTaskLanding Op(LandPhase phase, int created) =>
            new() { Phase = phase, CreatedAt = At(created), UpdatedAt = At(created) };

        yield return () => ("nothing saved", null, null, null, 0);
        yield return () => ("lease taken, attempt not admitted yet", Running(-5), null, null, 0);
        yield return () => ("fetching", Running(1), null, LandingCurrentStep.Fetching, 1);
        yield return () => ("fetching behind an older refused operation", Running(1), Op(LandPhase.Refused, -60), LandingCurrentStep.Fetching, 1);
        yield return () => ("target moved before the push: fetching again", Running(-90), Op(LandPhase.Refused, 7), LandingCurrentStep.Fetching, 7);
        yield return () => ("preparing", Running(1), Op(LandPhase.Inspected, 2), LandingCurrentStep.PreparingWorktree, 2);
        yield return () =>
        {
            var op = Op(LandPhase.Prepared, 2);
            (op.PreparedAt, op.VerificationStartedAt) = (At(4), At(6));
            return ("one start for the whole verification step", Running(1), op, LandingCurrentStep.Verifying, 4);
        };
        yield return () =>
        {
            var op = Op(LandPhase.Prepared, -300);
            (op.PreparedAt, op.VerificationStartedAt) = (At(-290), At(-280));
            return ("lease taken again after the verification window", Running(-310), op, null, 0);
        };
        yield return () =>
        {
            var op = Op(LandPhase.PushStarted, -60);
            op.PushStartedAt = At(-30);
            return ("push resumed after a restart", Running(1), op, null, 0);
        };
        yield return () =>
        {
            var op = Op(LandPhase.PushStarted, 1);
            op.PushStartedAt = At(3);
            var request = Running(1);
            (request.IsPending, request.State) = (false, LandRequestState.Completed);
            return ("request already refused", request, op, null, 0);
        };
        yield return () =>
        {
            var op = Op(LandPhase.CleanupStarted, 1);
            (op.CanonicalAdvanceStartedAt, op.CleanupStartedAt) = (At(5), At(6));
            var request = Running(1);
            (request.IsPending, request.State) = (false, LandRequestState.Completed);
            return ("clean-up lasts until the lease is released", request, op, LandingCurrentStep.CleaningUp, 6);
        };
        yield return () =>
        {
            var op = Op(LandPhase.Complete, -900);
            (op.CanonicalAdvanceStartedAt, op.CleanupStartedAt) = (At(-800), At(-700));
            return ("an old landing's clean-up", Running(1), op, null, 0);
        };
        yield return () => ("old protocol phase without a saved time", Running(1), Op(LandPhase.LocalTargetAdvanced, 2), null, 0);
    }

    /// <summary>CARD-0743: a step is named only from a time saved under the current lease; anything else is unknown.</summary>
    [Test]
    [MethodDataSource(nameof(LandingSteps))]
    public void C0743_Find_names_only_a_step_begun_under_the_current_lease(
        string @case, AgentTaskLandRequest? request, AgentTaskLanding? landing, string? name, int since) =>
        LandingCurrentStep.Find(request, landing, new DateTimeOffset(T0, TimeSpan.Zero))
            .ShouldBe(name is null ? null : new LandingCurrentStep(name, T0.AddSeconds(since)), @case);
}
