using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

/// <summary>The slot route marks a live Blocked or Queued owner owned and carries its park (CARD-1124).</summary>
[Category("Unit")]
[Category("RepositoryInvariant")]
public sealed class BlockedTaskParkProjectionTests
{
    [Test]
    public void C1065_OccupancyTracksProcessesNotBlockedStatus()
    {
        var runtime = Read("docs/session-runtime-invariants.md");
        Require(runtime, "A Blocked session keeps its runner seat until parking releases it.", "c1065-seat-kept");
        Require(runtime, "OccupiesCapacity is true for any non-empty runner status other than Exited or Failed.", "c1065-occupies");
        Require(runtime, "OpenTaskId is the owner task: the latest Queued, Dispatched, Working or Blocked task bound to the session, so a live Blocked or Queued owner reads orphan=false (CARD-1124).", "c1065-orphan-owner");
        runtime.ShouldNotContain("remains orphan=true", Case.Sensitive, "c1124-no-stale-orphan");
        Require(runtime, "The slot DTO carries park: null, or the owner's current-attempt park id, state, reason code, release id and sync state. It is display-only and never release authority.", "c1124-slot-park");
        Require(runtime, "An unavailable runner inventory records inventoryState unavailable and does not zero desktop in-flight sessions.", "c1065-unavailable-inventory");
        Require(runtime, "Task detail exposes parkSync when the sync state is not NotRequired.", "c1065-parksync-detail");
        Require(runtime, "Attention SessionDisagreement keyed runner-seat-release:{releaseId} carries the park id, sync state, source SHA and reason, and omits report and answer text.", "c1065-attention-row");

        var ops = Read("docs/ops-http.md");
        Require(ops, "a live Blocked child is not an orphan", "c1124-ops-orphan-owner");
        Require(ops, "seat evidence carries `park=`", "c1124-ops-seat-park");
        Require(ops, "BlockedTaskParking:Enabled", "c1065-ops-enabled");
        Require(ops, "runner-seat-release:", "c1065-ops-attention-key");
        Require(ops, "parkSync", "c1065-ops-parksync");

        var api = Read("docs/antiphon-api.md");
        Require(api, "parkSync", "c1065-api-parksync");
        Require(api, "also counted live Blocked owners", "c1124-api-orphan-slots");
        Require(api, "BlockedTaskParking:Enabled", "c1065-api-enabled");
        Require(api, "runner-seat-release:", "c1065-api-attention-key");

        var lifecycle = Read("docs/agent-card-lifecycle.md");
        Require(lifecycle, "A Blocked session keeps its runner seat until parking releases it.", "c1065-lifecycle-seat");
        Require(lifecycle, "outside MaxOpenTasks and the role gate", "c1065-lifecycle-gate");
        Require(lifecycle, "SeatIdle", "c1065-lifecycle-seat-idle");
        Require(lifecycle, "SeatIdle for a live Blocked seat", "c1124-lifecycle-blocked-not-orphan");
        Require(lifecycle, "SlotOrphan", "c1065-lifecycle-slot-orphan");
        Require(lifecycle, "runner-seat-release:", "c1065-lifecycle-attention-key");

        Require(Read("server/Application/Core/SeatDesktopRow.cs"),
            "<see cref=\"OpenTaskId\"/> is the owner task", "c1065-join-open-task");
        Require(Read("server/Application/Services/RunnerSlotService.cs"),
            "OccupiesCapacity", "c1065-slot-occupies");
    }

    [Test]
    public void C1065_DefaultOffRetainsRecoveryOfAcceptedAnswers()
    {
        var runtime = Read("docs/session-runtime-invariants.md");
        Require(runtime, "BlockedTaskParking:Enabled defaults to false.", "c1065-enabled-default");
        Require(runtime, "ReclaimExisting defaults to false.", "c1065-reclaim-default");
        Require(runtime, "TerminalRunnerSeatRelease:AutomaticEnabled defaults to false.", "c1065-automatic-default");
        Require(runtime, "New publication and Blocked release require Enabled plus automatic release.", "c1065-new-park-gate");
        Require(runtime, "Legacy discovery additionally requires ReclaimExisting.", "c1065-legacy-gate");
        Require(runtime, "Disabling does not delete a publication receipt, does not abandon an accepted answer, and does not stop release reconciliation or sync-debt recovery.", "c1065-disable-keeps-recovery");
        Require(runtime, "Parking never stops a Working session.", "c1065-working-veto");
        Require(runtime, "park_resume_refused is written once per refusal reason for the current park episode; a tick that refuses again for the same reason adds no event, a changed reason is written again, and a new park episode writes that reason again (CARD-1097).", "c1065-resume-warn");
        Require(runtime, "Resume reads the desktop checkout, not runner operation 37.", "c1065-resume-desktop");
        Require(runtime, "git worktree prune prunes the whole repository.", "c1065-prune-repo");
        Require(runtime, "A missing mirror is recreated with worktree add only when the branch tip equals the parked SHA, and HEAD is never reset.", "c1065-worktree-add");
        Require(runtime, "The inspection lease ends before the dispatch claim.", "c1065-inspection-lease");
        Require(runtime, "The 422 follow_up_remote_pool_unsupported fires before the Blocked branch and names that task and Reply only when the Blocked task's current attempt has a confirmed published park whose seat release matches Reply admission, including the settlement revision (CARD-1103).", "c1065-remote-422");
        runtime.ShouldNotContain("does not hear Reply", Case.Sensitive, "c1103-no-silent-422");
        Require(runtime, "HasConfirmedPublishedParkAsync is scoped to the task's current attempt and accepts Parked or ResumePending only (CARD-1103).", "c1065-park-identity");
        Require(runtime, "Follow-up Create guidance no longer calls HasConfirmedPublishedParkAsync; that detector, which does not compare release identity, remains the CARD-1144 stale-answer veto and the task-detail confirmed-park input (CARD-1154).", "c1154-veto-detector");
        Require(runtime, "Continue requires question classification plus standing authority, then the accepted-answer path.", "c1065-continue");
        Require(runtime, "Only an explicit Reply after confirmed prerequisite publication continues a parked prerequisite.", "c1065-prerequisite");
        Require(runtime, "Report prose and a card moving to Done start nothing.", "c1065-no-inference");
        Require(runtime, "An old session TurnEnd cannot settle the new attempt.", "c1065-stale-turn");
        Require(runtime, "The caller UserPrompt receipt is proven inline at completionSingleWriteBytes 86400, and for a local parent with Cwd set and no RunnerCwd at the production PtySingleChunkBytes 1024, where the transcript line is the pointer, the inbox file under that cwd is present, and the retained spill carries review-evidence and reviewed-sha (CARD-1104). A remote parent with RunnerCwd is not covered by that parked-receipt arm.", "c1065-v27-inline");
        Require(runtime, "ReclaimScheduledAsync runs from the dispatcher pool-release sweep and from RunnerSlotReconcileJob and calls ReclaimLegacyAsync(32, 3).", "c1065-reclaim-callers");
        Require(runtime, "The reclaim cursor is the singleton BlockedTaskParkReclaimCursors row Id 1 and advances after every visit, including failure.", "c1065-reclaim-cursor");
        Require(runtime, "The park bound is this release path (CARD-1083).", "c1065-park-bound");
        Require(runtime, "A short tail wraps. ReclaimScheduledAsync shares one overlap gate and, unless ReclaimIntervalSeconds is 0, runs at most once per ReclaimIntervalSeconds. One run visits each eligible Blocked row at most once and stops at the smaller of the eligible count and page size times the pass budget.", "c1065-reclaim-page");
        Require(runtime, "The reconcile job's released total counts confirmed releases only and does not include visit counts.", "c1065-reclaim-count");
        Require(runtime, "A sweep's Released counts only confirmations produced by this run; a row Parked before the run is visited and counted in Visited and Registered but not in Released, and a run stops at the first row it has already visited (CARD-1129).", "c1129-released-this-run");
        Require(runtime, ConfirmCommitSentence, "c1147-confirm-commit");
        foreach (var (owner, text) in new[] { ("runtime", runtime), ("loop", Read("docs/orchestration-loop.md")) })
        {
            Require(text, MarkReadSentence, "c1144-read-revision:" + owner);
            Require(text, NoOldSessionSentence, "c1144-no-old-session:" + owner);
            Require(text, SharedQuerySentence, "c1146-shared-query:" + owner);
            Require(text, StaleReleaseSentence, "c1103-stale-release:" + owner);
            Require(text, LocalGuidanceSentence, "c1154-local-guidance:" + owner);
            Require(text, PrecedenceSentence, "c1154-evidence-order:" + owner);
            Require(text, OneReadSentence, "c1154-one-read:" + owner);
            Require(text, "When no candidate park gives the Reply or mismatch advice, a live Blocked session ", "c1154-mixed-candidates:" + owner);
            text.ShouldNotContain(StaleLocalGuidanceSentence, Case.Sensitive, "c1154-local-guidance:" + owner);
            text.ShouldNotContain(StaleLocalReplySentence, Case.Sensitive, "c1154-local-guidance:" + owner);
            text.ShouldNotContain(StaleMismatchSentence, Case.Sensitive, "c1154-mismatch-confirmed-at:" + owner);
            // CARD-1154 repair 2 (Review c9686076 D3): the classifier ranks all candidate parks, so a
            // per-park fallback or mismatch promise is false when another candidate is admitted.
            foreach (var perPark in PerParkGuidanceWording)
                text.ShouldNotContain(perPark, Case.Sensitive, "c1154-mixed-candidates:" + owner);
        }
        Require(Read("docs/antiphon-api.md"), "ReclaimIntervalSeconds", "c1108-api-interval");
        Require(Read("docs/ops-http.md"), "ReclaimIntervalSeconds", "c1108-ops-interval");
        Require(runtime, "A Held episode is not prepared again until its NextAttemptAt, stamped at now plus ReclaimHeldBackoffSeconds (default 600; 0 disables; a negative value is treated as 0), except park_workspace_reserved which stays immediate.", "c1108-held-backoff");
        Require(runtime, "A refusal routed through HoldAsync on a Held row re-stamps NextAttemptAt from the same backoff and records the refusal reason (CARD-1135).", "c1135-held-restamp");
        runtime.ShouldNotContain("so a Held row is never prepared on consecutive sweeps while its backoff runs", Case.Sensitive, "c1135-held-restamp");
        Require(runtime, "When PrepareAsync or CaptureSourceIdentityAsync loads a due Held park but cannot load its episode, it records park_episode_changed and the same configured Held backoff without changing the park state, revision, publication receipt or release ledger (CARD-1143).", "c1143-unloadable-held");
        Require(runtime, "With a positive Held backoff, a repeated or concurrent unloadable-episode refusal does not move an already future NextAttemptAt; zero or negative backoff still disables the delay.", "c1143-no-repeat");
        Require(runtime, "Disabled or busy entry, intent-CAS and receipt refusals keep their existing behavior; proof verification stays read-only on an unloadable episode.", "c1143-refusal-scope");
        const string knownLimits = "Known limits stay on CARD-1097 item 2 (resume reads the desktop checkout, not the runner mirror) and CARD-1104 for a remote parent with RunnerCwd.";
        var knownLimitsLine = runtime.Replace("\r\n", "\n").Split('\n')
            .Single(line => line.StartsWith("Known limits stay on ", StringComparison.Ordinal));
        knownLimitsLine.ShouldBe(knownLimits, "c1141-known-limits");
        runtime.ShouldNotContain("visited on later sweeps without a re-stamp", Case.Sensitive, "c1143-residual-closed");
        foreach (var closed in new[] { "CARD-1103", "CARD-1129", "CARD-1135", "CARD-1143", "CARD-1144", "CARD-1154" })
            knownLimitsLine.ShouldNotContain(closed, Case.Sensitive, "c1141-known-limits");
        Require(Read("docs/antiphon-api.md"), "`ReclaimHeldBackoffSeconds` defaults to 600; 0 disables the Held backoff and a negative value is treated as 0.", "c1108-api-backoff");
        Require(Read("docs/ops-http.md"), "ReclaimHeldBackoffSeconds defaults to 600", "c1108-ops-backoff");
        Require(runtime, "FreshLegacyWindow uses StableFor only as a duration and requires the server-clock interval since park.CreatedAt to reach 120 seconds; the runner's FirstObservedAt is ignored. An old CompletedAt is not the idle window.", "c1065-fresh-window");
        Require(runtime, "With Enabled and ReclaimExisting set, physical release still requires AutomaticEnabled.", "c1065-automatic-still-required");

        var loop = Read("docs/orchestration-loop.md");
        Require(loop, "the published seat was released", "c1065-published-seat");
        Require(loop, "A Blocked session keeps its runner seat until parking releases it.", "c1065-loop-seat");
        Require(loop, "Blocked is outside MaxOpenTasks and still occupies a runner seat.", "c1065-max-open");
        Require(loop, "orphan=true is not a count of free seats", "c1065-loop-orphan");
        loop.ShouldNotContain("count orphan=true", Case.Sensitive, "c1124-loop-no-count");
        Require(loop, "The 422 follow_up_remote_pool_unsupported fires before the Blocked branch and names that task and Reply only when the Blocked task's current attempt has a confirmed published park whose seat release matches Reply admission, including the settlement revision (CARD-1103).", "c1065-loop-422");
        Require(loop, StaleReleaseSentence, "c1103-loop-stale-release");
        loop.ShouldNotContain("does not hear Reply", Case.Sensitive, "c1103-loop-no-silent-422");
        Require(loop, "including Blocked", "c1065-including-blocked");

        var agents = Read("AGENTS.md");
        Require(agents, "the park bound in [docs/session-runtime-invariants.md](docs/session-runtime-invariants.md) is dormant (CARD-1083)", "c1065-park-rule");
        Require(agents, "BlockedTaskParking:Enabled defaults to false", "c1065-agents-default");
        Require(agents, "Parking never stops a Working session.", "c1065-agents-working");

        var basics = Read("server/Bundles/delegate-basics.md");
        Require(basics, "Commit and push all assigned work before reporting blocked.", "c1065-push-before-blocked");
        Require(basics, "unless this task is SourceLanding, ReadOnly, or CommitOnSettle Never", "c1065-push-exclusion");
        Require(basics, "A parked session may be released and resumed from that pushed branch.", "c1065-resume-branch");
        Require(basics, "Parking will not autosave (CARD-1083).", "c1065-card-1083");

        foreach (var relative in new[] { ".claude/skills/antiphon-orchestrator/SKILL.md" })
        {
            var text = Read(relative);
            Require(text, "A live Blocked child keeps its runner seat; an accepted Reply resumes work and does not itself free the seat.", "c1065-blocked-child:" + relative);
            Require(text, "do not leave one overnight", "c1065-overnight:" + relative);
            Require(text, "GET /api/session-runners/{id}/slots", "c1065-slots:" + relative);
            Require(text, "orphan=true is not a count of free seats", "c1065-orphan-count:" + relative);
            text.ShouldNotContain("count orphan=true", Case.Sensitive, "c1124-skill-no-count");
            Require(text, "(CARD-1083)", "c1065-card-1083:" + relative);
        }

        Require(Read("server/Bundles/stage-plan.md"),
            "only when the plan adds or changes a session that waits for input: what releases a session that waits for input, and after how long? With parking disabled, no automatic release deadline exists (CARD-1083).",
            "c1065-release-question");

        Require(Read("server/Application/Settings/BlockedTaskParkingOptions.cs"),
            "public bool Enabled { get; set; } = false;", "c1065-options-enabled");
        Require(Read("server/Application/Settings/BlockedTaskParkingOptions.cs"),
            "public int ReclaimIntervalSeconds { get; set; } = 120;", "c1108-options-interval");
        Require(Read("server/Application/Settings/BlockedTaskParkingOptions.cs"),
            "public int ReclaimHeldBackoffSeconds { get; set; } = 600;", "c1108-options-backoff");
        Require(Read("server/Application/Services/TerminalRunnerSeatReleaseService.cs"),
            "if (!options.Value.AutomaticEnabled) return false;", "c1065-automatic-return");

        var follow = Read("server/Application/Services/AgentTaskService.cs");
        var remote = follow.IndexOf("RefuseRemotePoolFollowUp(followAgent, retainedRunnerId, priorId, parkReply, blockedOnAgent.Id);", StringComparison.Ordinal);
        var live = follow.IndexOf("if (sessionLive)", StringComparison.Ordinal);
        remote.ShouldBeGreaterThanOrEqualTo(0, "c1065-remote-refuse");
        live.ShouldBeGreaterThan(remote, "c1065-remote-before-blocked");

        // Each CARD-1144/1146/1147 sentence names a code fact; these anchors go red when it drifts.
        var markRead = Between(follow, "public async Task<AgentTaskSummaryDto> MarkReadAsync(", "public async Task<AgentTaskSummaryDto> CancelAsync(");
        Require(markRead, "task.ReadAt = UtcNow();", "c1144-read-revision:source");
        markRead.ShouldNotContain("ConcurrencyToken", Case.Sensitive, "c1144-read-revision:source");
        var accept = Between(follow, "internal async Task<bool> TryAcceptReleasedSeatAnswerAsync(", "if (release is null) return false;");
        var veto = accept.IndexOf("\"park_release_identity_mismatch\");", StringComparison.Ordinal);
        veto.ShouldBeGreaterThan(accept.IndexOf("\"runner_seat_release_pending\");", StringComparison.Ordinal), "c1144-no-old-session:source");
        veto.ShouldBeLessThan(accept.LastIndexOf("return false;", StringComparison.Ordinal), "c1144-no-old-session:source");
        // CARD-1729 Phase 9: the classifier stays in the service; its one read is AgentTaskStore.ListParkReplyFactsAsync.
        var guidance = Between(follow, "internal async Task<RemotePoolParkReply> RemotePoolParkReplyAsync(", "private Task<bool> HasConfirmedPublishedParkAsync(");
        Require(guidance, "await _store.ListParkReplyFactsAsync(task, ct);", "c1146-shared-query:guidance");
        CountOf(guidance, "await ").ShouldBe(1, "c1146-shared-query:one-read");
        var taskStore = Read("server/Infrastructure/Data/AgentTaskStore.cs").Replace("\r\n", "\n");
        var parkFacts = Between(taskStore, "public async Task<List<ParkReplyFact>> ListParkReplyFactsAsync(", "public Task<bool> HasConfirmedPublishedParkAsync(");
        Require(parkFacts, "RunnerSeatReleaseQueries.Confirmed(RunnerSeatReleaseQueries.ForAttempt(db, task))", "c1146-shared-query:guidance");
        CountOf(parkFacts, "await ").ShouldBe(1, "c1146-shared-query:one-read");
        // The owner precedence sentence names ConfirmedAt because the mismatch arm requires it,
        // and ranks any admitted candidate park above a mismatched one.
        Require(parkFacts, "&& r.ConfirmedAt != null),", "c1154-mismatch-confirmed-at:source");
        var anyAdmitted = guidance.IndexOf("if (facts.Any(f => f.Admitted)) return RemotePoolParkReply.Admitted;", StringComparison.Ordinal);
        var anyConfirmed = guidance.IndexOf("if (facts.Any(f => f.Confirmed)) return RemotePoolParkReply.ReleaseMismatch;", StringComparison.Ordinal);
        anyAdmitted.ShouldBeGreaterThanOrEqualTo(0, "c1154-mixed-candidates:source");
        anyConfirmed.ShouldBeGreaterThan(anyAdmitted, "c1154-mixed-candidates:source");
        var releaseQueries = Read("server/Infrastructure/Data/RunnerSeatReleaseQueries.cs").Replace("\r\n", "\n");
        Require(releaseQueries, "ForAttempt(db, task).SingleOrDefaultAsync(ct);", "c1146-shared-query:identity");
        Require(releaseQueries, "Confirmed(ForAttempt(db, task)).SingleOrDefaultAsync(ct);", "c1146-shared-query:continuation");
        CountOf(follow, "_store.FindConfirmedAttemptReleaseAsync(").ShouldBeGreaterThanOrEqualTo(1, "c1146-shared-query:continuation");
        Require(taskStore, "RunnerSeatReleaseQueries.FindConfirmedAttemptReleaseAsync(db, task, ct);", "c1146-shared-query:continuation");
        // CARD-1154: the follow-up Create consumer classifies once, unconditionally, and evaluates
        // admitted and mismatched confirmed parks before the live-session advice.
        var create = Between(follow, "if (blockedOnAgent is not null)", "// The agent is already running, as whatever program");
        Require(create, "var parkReply = await RemotePoolParkReplyAsync(blockedOnAgent, ct);", "c1154-local-guidance:source");
        CountOf(create, "RemotePoolParkReplyAsync(").ShouldBe(1, "c1154-one-read:source");
        create.ShouldNotContain("HasConfirmedPublishedParkAsync", Case.Sensitive, "c1154-one-read:source");
        var refuseAt = create.IndexOf("RefuseRemotePoolFollowUp(followAgent, retainedRunnerId, priorId, parkReply, blockedOnAgent.Id);", StringComparison.Ordinal);
        var admittedAt = create.IndexOf("if (parkReply == RemotePoolParkReply.Admitted)", StringComparison.Ordinal);
        var mismatchAt = create.IndexOf("if (parkReply == RemotePoolParkReply.ReleaseMismatch)", StringComparison.Ordinal);
        var liveAt = create.IndexOf("if (sessionLive)", StringComparison.Ordinal);
        refuseAt.ShouldBeGreaterThanOrEqualTo(0, "c1154-evidence-order:source");
        admittedAt.ShouldBeGreaterThan(refuseAt, "c1154-evidence-order:source");
        mismatchAt.ShouldBeGreaterThan(admittedAt, "c1154-evidence-order:source");
        liveAt.ShouldBeGreaterThan(mismatchAt, "c1154-evidence-order:source");
        Require(create[admittedAt..mismatchAt], "The published seat was released. Reply to continue that task (scripts/antiphon delegate reply {blockedShort}", "c1154-local-guidance:source");
        var mismatchArm = create[mismatchAt..liveAt];
        Require(mismatchArm, "does not match answer admission, so that parked answer cannot be continued.", "c1154-evidence-order:source");
        mismatchArm.ShouldNotContain("delegate reply", Case.Sensitive, "c1154-evidence-order:source");
        mismatchArm.ShouldNotContain("cancel", Case.Insensitive, "c1154-evidence-order:source");
        // CARD-1154 repair 3 (Review f83b877d D4): the classifier's own summary states the
        // all-candidate precedence; a per-park "must not recommend Reply" is false beside an
        // admitted candidate.
        var summary = string.Join(" ", Between(follow, "/// One read per blocked follow-up create,", "internal async Task<RemotePoolParkReply> RemotePoolParkReplyAsync(")
            .Split('\n').Select(line => line.Trim().TrimStart('/').Trim()).Where(line => line.Length > 0));
        Require(summary, ClassifierSummarySentence, "c1154-classifier-summary:source");
        foreach (var perPark in PerParkSourceWording)
            follow.ShouldNotContain(perPark, Case.Sensitive, "c1154-classifier-summary:source");
        Read("server/Infrastructure/Data/RunnerSeatReleaseQueries.cs")
            .ShouldNotContain("the remote-pool Reply guidance compose", Case.Sensitive, "c1154-classifier-summary:queries");
        // The weak detector stays the CARD-1144 stale-answer veto; strengthening it would remove that veto.
        Between(taskStore, "public Task<bool> HasConfirmedPublishedParkAsync(", "public async Task<List<ParkReceiptFact>> ListAttemptParkReceiptsAsync(")
            .ShouldNotContain("RunnerSeatReleaseQueries", Case.Sensitive, "c1154-veto-detector:source");
        var seat = Read("server/Application/Services/TerminalRunnerSeatReleaseService.cs").Replace("\r\n", "\n");
        var commit = seat.IndexOf("await tx.CommitAsync(ct);\n        if (changed == 1 && release.TaskId is Guid confirmedTask)\n            legacyConfirmations?.Add(confirmedTask);", StringComparison.Ordinal);
        commit.ShouldBeGreaterThanOrEqualTo(0, "c1147-confirm-commit:source");
        CountOf(seat, "legacyConfirmations?.Add(").ShouldBe(1, "c1147-confirm-commit:source");
        Require(seat, "if (confirmedThisRun.Contains(taskId) && IsConfirmed(release))", "c1147-confirm-commit:source");
    }

    private const string MarkReadSentence = "Mark-read records the first ReadAt without changing the task's ConcurrencyToken, the settlement revision a seat release records; a matching confirmed-park Reply after a read still queues one new attempt (CARD-1144).";
    private const string NoOldSessionSentence = "Reply to a confirmed published park whose release identity no longer matches, with no accepted answer pending, returns 409 park_release_identity_mismatch before any old-session input is queued (CARD-1144).";
    private const string SharedQuerySentence = "The remote-pool 422 guidance and confirmed-park Reply continuation use the same EF queries, RunnerSeatReleaseQueries.ForAttempt for release identity and RunnerSeatReleaseQueries.Confirmed for the confirmed receipt; that guidance remains one database read (CARD-1146).";
    private const string StaleReleaseSentence = "When no candidate park of the task is admitted, a confirmed published park whose seat release does not match that admission does not name Reply; that parked answer cannot be continued (CARD-1103).";
    private const string LocalGuidanceSentence = "Local 409 follow_up_agent_blocked guidance gives the published-seat Reply advice (the seat was released; reply and do not cancel) only when the shared admission query that Reply uses admits the linked release of a candidate park of the Blocked task, a current-attempt published park in Parked or ResumePending (CARD-1154).";
    // RemotePoolParkReplyAsync: any admitted candidate wins; the mismatch arm also requires ConfirmedAt.
    private const string PrecedenceSentence = "Across all candidate parks of that task, any admitted park gives the published-seat Reply advice; otherwise, if some candidate has a linked release in state Confirmed with a non-null ConfirmedAt that fails admission, the 409 gives the mismatch text, which says that parked answer cannot be continued and names neither Reply nor cancel; otherwise the ordinary live/dead advice applies (CARD-1154).";
    private const string StaleLocalReplySentence = "it recommends Reply for a current-attempt published park only when that query admits its linked release";
    private const string StaleMismatchSentence = "Confirmed but not admitted";
    // Earlier per-park wording, each false for an admitted candidate beside a mismatched one.
    private static readonly string[] PerParkGuidanceWording =
    [
        "and otherwise falls back to the mismatch or live/dead advice",
        "a confirmed park with mismatched release identity names neither Reply nor cancellation",
        "The mismatch 409, which says that parked answer cannot be continued, applies only when",
        "gives no confirmed park classification, so the live/dead advice applies",
        "When no confirmed park classification takes precedence",
        "A current-attempt published park whose linked release",
        "A confirmed published park whose seat release does not match that admission does not name Reply; the parked answer cannot be continued (CARD-1103).",
    ];
    private const string ClassifierSummarySentence = "Across all candidates, any admitted candidate returns Admitted, the Reply advice; otherwise a candidate whose linked release is Confirmed with a non-null ConfirmedAt but fails admission returns ReleaseMismatch, the mismatch text that names neither Reply nor cancel; otherwise None, the ordinary live/dead advice or the plain remote-pool 422.";
    // Earlier per-park source comments, each false for an admitted candidate beside a mismatched one.
    private static readonly string[] PerParkSourceWording =
    [
        "must not recommend Reply",
        "correlated to the current-attempt park's linked release",
        "Reply is named only when that park",
    ];
    private const string OneReadSentence = "Confirmed-park guidance performs one database read per blocked follow-up, independent of the number of candidate parks; the existing session-liveness read is separate (CARD-1154).";
    private const string StaleLocalGuidanceSentence = "does not check that release identity, so it can name Reply";
    private const string ConfirmCommitSentence = "A failed or rolled-back confirmation contributes nothing to that sweep's Released count, even if a separate recovery confirms the same release before the sweep reads it (CARD-1147).";

    private static string Between(string text, string start, string end)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal);
        from.ShouldBeGreaterThanOrEqualTo(0, start);
        var to = text.IndexOf(end, from, StringComparison.Ordinal);
        to.ShouldBeGreaterThan(from, end);
        return text[from..to];
    }

    private static int CountOf(string text, string phrase)
    {
        var count = 0;
        for (var at = text.IndexOf(phrase, StringComparison.Ordinal); at >= 0; at = text.IndexOf(phrase, at + phrase.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    private static void Require(string text, string phrase, string label) =>
        text.ShouldContain(phrase, Case.Sensitive, label);

    private static string Read(string relative)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Antiphon.sln")))
            directory = directory.Parent;
        if (directory is null)
            throw new DirectoryNotFoundException("Antiphon.sln was not found.");
        return File.ReadAllText(Path.Combine(directory.FullName, relative));
    }
}
