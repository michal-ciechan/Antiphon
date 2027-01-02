using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>What task retention does with a field that names a task (CARD-2896 S1).</summary>
public enum TaskReferenceDecision
{
    /// <summary>The row belongs to the named task's own tree and goes with it (a cascade or an explicit delete).</summary>
    GoesWithTree,

    /// <summary>The owner task's tree must go before or with the named tree. The named tree is kept while the owner exists.</summary>
    KeepsTarget,

    /// <summary>A row keeps the named tree while <see cref="TaskReference.OpenWhen"/> holds, or while it exists when that is null.</summary>
    HoldsWhileOpen,

    /// <summary>Readers cope with a missing task. The id stays as history, attribution or a cursor.</summary>
    ToleratesMissing,
}

/// <summary>Where the task id sits in the row.</summary>
public enum TaskReferenceForm
{
    /// <summary>A uuid column.</summary>
    Column,

    /// <summary>A full task id at <see cref="TaskReference.JsonPath"/> inside a JSON text column.</summary>
    Json,

    /// <summary>A full id or an eight-character short id at <see cref="TaskReference.JsonPath"/>.</summary>
    JsonIdOrShortId,

    /// <summary>The subject inside a stored Review report, found by <c>ReviewEvidence.TryParseStoredBody</c>.</summary>
    StoredReviewReport,

    /// <summary>Read by an existing reader named in <see cref="TaskReference.Reader"/>, not by the generated query.</summary>
    ExistingReader,
}

/// <summary>
/// One field that names a task. <see cref="OwnerColumn"/> is the column holding the owner task's id for
/// <see cref="TaskReferenceDecision.KeepsTarget"/>. <see cref="OpenWhen"/> is a predicate over the row (alias <c>r</c>).
/// <see cref="ClosedRowsGoWithTree"/> says that rows outside <see cref="OpenWhen"/> are deleted with the tree.
/// </summary>
public sealed record TaskReference(string Table, string Column, TaskReferenceDecision Decision, string Reason)
{
    public TaskReferenceForm Form { get; init; } = TaskReferenceForm.Column;
    public string[]? JsonPath { get; init; }
    public string? OwnerColumn { get; init; }
    public Func<TaskReferenceSqlScope, string>? OpenWhen { get; init; }
    public bool ClosedRowsGoWithTree { get; init; }
    public string? Reader { get; init; }

    public string Name => JsonPath is null ? $"{Table}.{Column}" : $"{Table}.{Column}:{string.Join('.', JsonPath)}";

    /// <summary>Whether the generated reference query reads this entry.</summary>
    public bool Generated => Decision is TaskReferenceDecision.KeepsTarget or TaskReferenceDecision.HoldsWhileOpen
        && Form is TaskReferenceForm.Column or TaskReferenceForm.Json or TaskReferenceForm.JsonIdOrShortId;
}

/// <summary>
/// A decision that depends on an old task merely existing, without any row naming it (CARD-2896 correction C).
/// <see cref="HeldWhen"/> is a predicate over <c>AgentTasks</c> (alias <c>t</c>): a task that matches keeps its tree.
/// <see cref="CodeSite"/> names the type and member that make the decision, so a rename turns the guard red.
/// No test notices a new query of this kind: whoever adds one must add its entry to <see cref="TaskReferenceInventory.ExistenceDependencies"/>.
/// </summary>
public sealed record TaskExistenceDependency(string Name, string Reason, string CodeSite, Func<TaskReferenceSqlScope, string> HeldWhen);

/// <summary>
/// CARD-2896 S1. Every field that names a task, with a retention decision each, and the decisions that depend on a task
/// existing. <c>TaskReferenceInventoryGuardTests</c> turns red when a uuid column named <c>*TaskId</c>, a foreign key to
/// <c>AgentTasks</c> or a JSON column is missing here. In doubt, keep: an undecided field is listed as
/// <see cref="TaskReferenceDecision.KeepsTarget"/> or <see cref="TaskReferenceDecision.HoldsWhileOpen"/>.
/// The 2026-12-30 inventory (docs/investigations, feat/card-task-9a9f1a69) and review 93a332e2 seed it.
/// </summary>
public static partial class TaskReferenceInventory
{
    private const string Id = "Id";
    private const string TaskId = "TaskId";
    private static TaskReference Keeps(string table, string column, string reason, string owner = TaskId) =>
        new(table, column, TaskReferenceDecision.KeepsTarget, reason) { OwnerColumn = owner };
    private static TaskReference Holds(string table, string column, string reason) =>
        new(table, column, TaskReferenceDecision.HoldsWhileOpen, reason);
    private static TaskReference Goes(string table, string column, string reason) =>
        new(table, column, TaskReferenceDecision.GoesWithTree, reason);
    private static TaskReference Tolerates(string table, string column, string reason) =>
        new(table, column, TaskReferenceDecision.ToleratesMissing, reason);

    private static readonly LandNotificationState[] FinishedNotes =
        [LandNotificationState.Confirmed, LandNotificationState.LegacyUnverified, LandNotificationState.NotRequired, LandNotificationState.Canceled];

    public static IReadOnlyList<TaskReference> References { get; } =
    [
        // AgentTasks: the tree itself and edges to other trees.
        Goes("AgentTasks", "ParentTaskId", "Same tree; Restrict foreign key, deleted children first."),
        Goes("AgentTasks", "RootTaskId", "Names the tree being deleted."),
        Keeps("AgentTasks", "FollowUpOfTaskId", "Review subject authority, landing admission, reply and retry resolve the prior attempt.", Id),
        Keeps("AgentTasks", "ReviewSubjectTaskId", "Review authority and evidence recovery resolve the subject (review 93a332e2 finding 1).", Id),
        Keeps("AgentTasks", "VerificationSubjectTaskId", "Verification baseline and stage outcome resolve the subject.", Id),
        Keeps("AgentTasks", "RepairSourceTaskId", "Repair owner, landing evidence and workspace retirement resolve the source.", Id),
        Keeps("AgentTasks", "WorktreeBaseTaskId", "Continued checkout and source validation resolve the base task.", Id),
        Keeps("AgentTasks", "RequestedWorktreeBaseTaskId", "Explicit source validation resolves the requested base.", Id),
        Keeps("AgentTasks", "WorktreeBasePreviewJson", "Continued checkout cannot obtain a missing preview source.", Id)
            with { Form = TaskReferenceForm.Json, JsonPath = ["decision", "SourceTaskId"] },
        Keeps("AgentTasks", "VerificationAdmissionJson", "The admission loads its subject as authority.", Id)
            with { Form = TaskReferenceForm.Json, JsonPath = ["subjectTaskId"] },
        Keeps("AgentTasks", "Result", "An unbound same-card Final Review recovers the subject named in its stored report; the heading match is case-insensitive like the parser (review 93a332e2 finding 2).", Id)
            with { Form = TaskReferenceForm.StoredReviewReport },
        Tolerates("AgentTasks", "CheckFactsSnapshotJson", "Captured Check facts render from the snapshot; ids are correlation data."),
        Tolerates("AgentTasks", "ProgressBaselineJson", "Owner ids and SHAs are compared as stored; nothing resolves them."),
        Tolerates("AgentTasks", "CompletionProgressEvidenceJson", "Owner ids and SHAs are compared as stored; nothing resolves them."),

        Tolerates("Agents", "PoolReservedForRootTaskId", "A stale warm-pool reservation is reconciled."),
        Goes("AgentTaskAdmissionAlerts", TaskId, "Deleted explicitly with the tree."),
        Goes("AgentTaskAdmissionRetries", TaskId, "Deleted explicitly with the tree."),
        Goes("AgentTaskDecisionQuestions", "AgentTaskId", "Cascade."),
        Holds("AgentTaskDispatchWarningIntents", TaskId, "Restrict foreign key; the intent owns a note still to materialize."),
        Goes("AgentTaskEvents", "AgentTaskId", "Cascade."),
        Holds("AgentTaskLandNotifications", TaskId, "An outstanding, legacy, lost or non-report note holds the tree; finished reports go with it and their queue rows.")
            with
            {
                ClosedRowsGoWithTree = true,
                OpenWhen = q => $"""
                    (r."IsLegacy" OR {q.NotIn("State", FinishedNotes)}
                        OR {q.NotIn("Kind", LandNotificationKind.TaskCompletion, LandNotificationKind.DeliveryFailure)}
                        OR ({q.In("State", LandNotificationState.Canceled)} AND EXISTS (SELECT 1 FROM "SessionQueuedMessages" m
                            WHERE m."Id" = r."QueueMessageId" AND {q.For("SessionQueuedMessages", "m").In("DeliveryVerdict", DeliveryVerdict.SpillBodyMissing)})))
                    """,
            },
        Keeps("AgentTaskLandNotifications", "CompletionSnapshotJson", "The frozen report's subject is a retained-task edge.")
            with { Form = TaskReferenceForm.Json, JsonPath = ["subjectTaskId"] },
        Tolerates("AgentTaskLandNotifications", "CompletionSnapshotJson", "The note's own task, frozen in its report; the note goes with that tree.")
            with { Form = TaskReferenceForm.Json, JsonPath = ["taskId"] },
        Tolerates("AgentTaskLandNotifications", "CompletionSnapshotJson", "The note's own root, frozen in its report; the note goes with that tree.")
            with { Form = TaskReferenceForm.Json, JsonPath = ["rootTaskId"] },
        Holds("AgentTaskLandRequests", TaskId, "Restrict foreign key; land request history is kept with its task."),
        Keeps("AgentTaskLandRequests", "HoldingTaskId", "A pending request shows its live holder.") with { OpenWhen = _ => """r."IsPending" """ },
        Keeps("AgentTaskLandRequests", "RecoverySourceTaskId", "Adoption resolves the recovery source owner."),
        Holds("AgentTaskLandings", TaskId, "Restrict foreign key; landing evidence is kept with its task."),
        Keeps("AgentTaskLandings", "RecoverySourceTaskId", "Recovery witness and ref protection resolve the source."),
        Tolerates("AgentTaskLoadWindows", TaskId, "Load KPIs use captured task coordinates."),
        Holds("AgentTaskParks", TaskId, "A park not yet resumed can still resume or settle against its owner.")
            with { OpenWhen = q => q.NotIn("State", AgentTaskParkState.Resumed) },
        Holds("AgentTaskSyncDebts", TaskId, "Open settlement sync debt is recovered against its task over all attempts (review 93a332e2 finding 3).")
            with
            {
                ClosedRowsGoWithTree = true,
                OpenWhen = q => q.In("State", AgentTaskSyncDebtState.Pending, AgentTaskSyncDebtState.Ready, AgentTaskSyncDebtState.Held),
            },
        Tolerates("BlockedTaskParkReclaimCursors", "AfterTaskId", "A lexicographic cursor works without its row."),
        Tolerates("CapacityRecoveryWaits", TaskId, "A wait for a missing owner is handled as obsolete."),
        Holds("CardCompletionAcceptances", "ImplementationTaskId", "An acceptance revalidates its implementation until its card is done or canceled.")
            with
            {
                OpenWhen = q => $"""
                    EXISTS (SELECT 1 FROM "Cards" c WHERE c."Id" = r."CardId"
                        AND {q.For("Cards", "c").NotIn("Status", CardStatus.Done, CardStatus.Canceled)})
                    """,
            },
        Tolerates("CardCompletionReceipts", "ImplementationTaskId", "A receipt carries its own immutable proof."),
        Holds("CardWorktreeCleanupTargets", TaskId, "Restrict foreign key; cleanup still names the worktree owner."),
        Tolerates("ChangeFixes", "AgentTaskId", "Change history keeps the id; drill-down can be empty."),
        Tolerates("ChangeLinks", "AgentTaskId", "Change history keeps the id; drill-down can be empty."),
        new TaskReference("ChannelOutboundDeliveries", "SourceTaskId", TaskReferenceDecision.HoldsWhileOpen,
            "An unsettled delivery replays from its source.") { Form = TaskReferenceForm.ExistingReader, Reader = OutboundReader },
        new TaskReference("ChannelOutboundDeliveries", "ConversionTaskId", TaskReferenceDecision.HoldsWhileOpen,
            "An unsettled delivery replays through its converter.") { Form = TaskReferenceForm.ExistingReader, Reader = OutboundReader },
        new TaskReference("ChannelOutboundDeliveries", "CaptureJson", TaskReferenceDecision.HoldsWhileOpen,
            "Batch and implied members of an unsettled delivery.") { Form = TaskReferenceForm.ExistingReader, Reader = OutboundReader },
        Holds("CheckCompactionRecoveries", "OwningCheckTaskId", "An unresolved recovery rebinds its Check generation.")
            with { OpenWhen = q => q.In("State", CheckCompactionRecoveryStates.Unresolved) },
        Holds("CheckCompactionRecoveries", "UsefulCheckTaskId", "An unresolved recovery rebinds its useful Check.")
            with { OpenWhen = q => q.In("State", CheckCompactionRecoveryStates.Unresolved) },
        Tolerates("ComplexityChains", "SourceTaskId", "Source attribution only."),
        Tolerates("Diagnoses", "DiagnoseTaskId", "Set null on delete; the archive records the change."),
        Goes("Diagnoses", TaskId, "Cascade."),
        Tolerates("DispatchConcurrencyRevisions", "CallerTaskId", "Writer attribution."),
        Tolerates("DispatchConcurrencySettings", "LastCallerTaskId", "Writer attribution."),
        Tolerates("GitHubReviewPickups", TaskId, "Pickup status and external identity survive."),
        Tolerates("HostCleanupCandidates", TaskId, "Without live ownership a candidate is historical and cannot stop a process."),
        Tolerates("HostCleanupHolds", TaskId, "Without live ownership a hold is historical."),
        Holds("LegacyCheckNotePublications", "CheckedTaskId", "A captured or unconfirmed produced publication still needs its Check subject.")
            with { OpenWhen = LegacyCheckInFlight },
        Holds("LegacyCheckNotePublications", "InterpretationTaskId", "A captured or unconfirmed produced publication still needs its interpreter.")
            with { OpenWhen = LegacyCheckInFlight },
        Tolerates("ModelAvailabilityHolds", "SourceTaskId", "Source attribution only."),
        Tolerates("OutputDistillations", "DistillTaskId", "Set null on delete; the archive records the change."),
        Goes("OutputDistillations", TaskId, "Cascade."),
        Keeps("PipelineHandoffActions", "ChildTaskId", "The handoff resolves its child.", "PredecessorTaskId"),
        Holds("PipelineHandoffActions", "PredecessorTaskId", "The handoff receipt owns the settlement event, note and queue identity."),
        Tolerates("PlanComments", TaskId, "The comment stays readable without its worker link."),
        Keeps("ReviewEvidenceCorrections", "ReviewTaskId", "An active correction binds its subject to the Review that must be revalidated.", "SubjectTaskId")
            with
            {
                OpenWhen = _ => """
                    r."SuccessorOutcomeId" IS NOT NULL
                        AND NOT EXISTS (SELECT 1 FROM "StageOutcomes" s WHERE s."SupersedesId" = r."SuccessorOutcomeId")
                    """,
            },
        Tolerates("ReviewEvidenceCorrections", "SubjectTaskId", "Owner side of the ReviewTaskId edge; may go first."),
        Tolerates("RoutingPins", "SourceTaskId", "Source attribution only."),
        Tolerates("RunnerRoutingRevisions", "CallerTaskId", "Writer attribution."),
        Tolerates("RunnerRoutingSettings", "LastCallerTaskId", "Writer attribution."),
        Tolerates("RunnerSeatReleases", TaskId, "Historical release."),
        Tolerates("Schedules", "CreatorTaskId", "Creator attribution."),
        ScheduleInput("followUpOnTask", TaskReferenceForm.JsonIdOrShortId),
        ScheduleInput("worktreeBaseTask", TaskReferenceForm.JsonIdOrShortId),
        ScheduleInput("repairSourceTaskId", TaskReferenceForm.Json),
        ScheduleInput("verificationSubjectTaskId", TaskReferenceForm.Json),
        ScheduleInput("reviewSubjectTaskId", TaskReferenceForm.Json),
        Tolerates("Schedules", "PendingEventJson", "Event fields are matched and rendered as stored."),
        Tolerates("Schedules", "TriggerSubject", "Event filters match persisted identities."),
        Tolerates("ScheduleFires", "CreatedTaskId", "A missing prior created task is no longer open."),
        Tolerates("ScheduleFires", "EventJson", "Captured event fields render as stored."),
        Holds("SessionQueuedMessages", "ExecutionTaskId", "A pending message still delivers with its task context.")
            with { OpenWhen = q => q.In("Status", QueuedMessageStatus.Pending) },
        Holds("SessionQueuedMessages", "SourceTaskId", "A pending message still delivers from its source task.")
            with { OpenWhen = q => q.In("Status", QueuedMessageStatus.Pending) },
        Tolerates("SessionRunnerStates", "UpdatedByTaskId", "Writer attribution."),
        Holds("SessionRuntimeActions", "AcceptedTaskId", "An unprocessed action needs its exact transition input."),
        Tolerates("SpecialistAttempts", TaskId, "Historical attempt."),
        Holds("SpecialistRequests", "CheckedTaskId", "An open request publishes against its Check subject.")
            with { OpenWhen = q => q.In("Status", SpecialistRequestStatus.Pending, SpecialistRequestStatus.Running) },
        Keeps("StageOutcomes", "SubjectTaskId", "An active outcome binds its stage task to the subject.", "StageTaskId") with { OpenWhen = ActiveOutcome },
        Keeps("StageOutcomes", "ResolutionTaskId", "In doubt, keep: an active outcome may resolve through this task.", "StageTaskId") with { OpenWhen = ActiveOutcome },
        Tolerates("StageOutcomes", "StageTaskId", "Owner side of the outcome edges; may go first."),
        Tolerates("StandingSpecialistHealths", "LastAttemptTaskId", "Historical qualification."),
        Keeps("TaskRefWorkspaceBindings", "SelectedBaseTaskId", "The binding's selected base owner is resolved for continuation."),
        Goes("TaskRefWorkspaceBindings", TaskId, "Cascade."),
        Holds("TaskSupervisionNotices", TaskId, "An unresolved notice preserves its worker.") with { OpenWhen = UnresolvedSupervision },
        Holds("TaskWorktreeMirrorBindings", TaskId, "Restrict foreign key."),
        Holds("TaskWorktreeRetirements", TaskId, "An active retirement in flight keeps its task; finished ones go with it.")
            with { OpenWhen = RetirementInFlight, ClosedRowsGoWithTree = true },
        Holds("TaskWorktreeRetirements", "CallerTaskId", "An active retirement in flight keeps its caller task.") with { OpenWhen = RetirementInFlight },
        Holds("VerificationExecutions", TaskId, "Restrict foreign key; custody evidence."),
        Tolerates("WorkspaceUseReservations", TaskId, "A stale reservation is reconciled and cannot authorize use."),
        Holds("WorktreeCleanupAttempts", TaskId, "Restrict foreign key."),
        Tolerates("WorktreeHealthFindings", TaskId, "Set null on delete; the archive records the change."),
        Tolerates("WorktreeResidueRunCandidates", TaskId, "Diagnostic custody id; a new run checks current ownership."),

        // JSON and text columns whose task ids are history only.
        Tolerates("AgentTaskDispatchWarningIntents", "Body", "Rendered text."),
        Tolerates("AgentTaskLandNotifications", "Body", "Rendered text; live lookups use typed columns."),
        Tolerates("AgentTaskLandNotifications", "CompletionDeliveryJson", "Member queue ids of the note's own queue rows."),
        Tolerates("AgentTaskLoadWindows", "DetailsJson", "Captured task coordinates."),
        Tolerates("AgentTaskParks", "WorkspaceSnapshotJson", "Duplicates the park's owner."),
        Tolerates("AgentTaskSyncDebts", "WorkspaceSnapshotJson", "Duplicates the debt's owner."),
        Tolerates("CapacityRecoveryWaits", "AuthorizationSnapshot", "Captured authorization."),
        Tolerates("CheckCompactionRecoveries", "EvidenceJson", "Captured evidence."),
        Tolerates("ExpectationNudges", "CheckEventIdsJson", "Audit evidence."),
        Tolerates("ExpectationNudges", "EvidenceSnapshot", "Audit evidence."),
        Tolerates("HostLoadSamples", "PayloadJson", "Captured task coordinates."),
        Tolerates("LegacyCheckNotePublications", "FactsSnapshotJson", "Renders from the saved data."),
        Tolerates("LegacyCheckNotePublications", "RenderContextJson", "Renders from the saved data."),
        Tolerates("LegacyCheckNotePublications", "InterpretationSnapshotJson", "Renders from the saved data."),
        Tolerates("SpecialistRequests", "FactsSnapshotJson", "Renders from the snapshot."),
        Tolerates("StandingSpecialistCandidateStates", "QualificationEvidenceJson", "Historical qualification."),
        Tolerates("TaskWorktreeRetirements", "HandoffDispositionJson", "A consumer id is reconciliation evidence."),
        Tolerates("VerificationExecutions", "BindingJson", "Custody coordinates."),
        Tolerates("WorktreeCleanupAttempts", "CaptureJson", "Diagnostic custody id."),
        // CARD-2896 S1 review: these carry a task id inside their serialized type; nothing resolves it.
        Tolerates("AgentTasks", "InternalDecisionPolicyJson", "GrantedBy.TaskId records who granted the policy; it is shown, never resolved."),
        Tolerates("AgentTasks", "SpecialistInputPolicyJson", "The policy's TaskId is copied provenance; the task row itself owns the policy."),
        Tolerates("SessionQueuedMessages", "SpecialistInputPolicyJson", "A copy of the task's specialist input policy, provenance only."),
        Tolerates("CardCompletionAcceptances", "CompanionObligationJson", "ImplementationTaskId is the acceptance record's history; completion reads the card's live tasks."),
        Tolerates("DispatchConcurrencyRevisions", "SnapshotJson", "callerTaskId in a settings revision is audit history."),
        Tolerates("ReviewNodeExecutions", "OutputJson", "A reviewer handle can be a delegate task id; it is shown as recorded."),
        Tolerates("ReviewOutboxEvents", "Data", "A transcript event's taskId is delivered as recorded."),
        Goes("TaskRetentionMarks", "RootTaskId", "The retention mark of the tree itself (CARD-2896 S2); it goes with the tree."),
        Tolerates("TaskRetentionArchives", "RootTaskId", "The copy of a deleted tree (CARD-2896 S3) names it; only a restore reads it."),
        Tolerates("WorkerTaskEnds", TaskId, "Worker history records the task's deletion and outlives its archive."),
    ];

    /// <summary>string.Trim in SQL: every leading and trailing whitespace character, tabs and line breaks included.</summary>
    private static string Trimmed(string expression) =>
        $"""regexp_replace({expression}, '^[[:space:]]+|[[:space:]]+$', '', 'g')""";

    /// <summary>WorkspaceReservationKey.NormalizeRef in SQL: trimmed, and a bare branch becomes refs/heads/....</summary>
    private static string NormalizedRef(string alias) =>
        $"""(CASE WHEN {Trimmed($"{alias}.\"WorktreeBranch\"")} LIKE 'refs/%' THEN {Trimmed($"{alias}.\"WorktreeBranch\"")} ELSE 'refs/heads/' || {Trimmed($"{alias}.\"WorktreeBranch\"")} END)""";

    /// <summary>
    /// WorkspaceReservationKey.NormalizePath and PathsEqual in SQL, widened: trimmed, case and slash direction ignored, repeated
    /// separators collapsed, "." segments dropped, up to <see cref="ParentSegmentPasses"/> nested ".." segments resolved, no
    /// trailing separator. A wider match only keeps more; a path left with a ".." segment is held by the third identity part.
    /// </summary>
    private static string NormalizedPath(string alias)
    {
        var path = $"""regexp_replace(lower({Trimmed($"{alias}.\"WorktreePath\"")}), '[/\\]+', '/', 'g')""";
        path = $"""regexp_replace({path}, '/\.(?=/|$)', '', 'g')""";
        for (var pass = 0; pass < ParentSegmentPasses; pass++)
            path = $"""regexp_replace({path}, '/(?!\.\.(?:/|$))[^/]+/\.\.(?=/|$)', '', 'g')""";
        return $"""rtrim({path}, '/')""";
    }

    private const int ParentSegmentPasses = 4;

    private static string KeepsParentSegment(string alias) => $"""{NormalizedPath(alias)} ~ '(^|/)\.\.(/|$)'""";

    private static string OpenOrRecent(TaskReferenceSqlScope q) =>
        $"""({q.For("AgentTasks", "o").NotIn("Status", AgentTaskStatus.Succeeded, AgentTaskStatus.Failed, AgentTaskStatus.Canceled)} OR COALESCE(o."CompletedAt", o."CreatedAt") >= {q.Cutoff})""";

    /// <summary>The dead-session failure prefix the dispatcher writes (AgentTaskLiveness, internal to the server); a guard test keeps them equal.</summary>
    public const string DeadSessionFailurePrefix = "Session died before the task settled:";

    public const string OutboundReader = "Antiphon.Server.Application.Services.DataRetentionService.LoadOutboundTaskIdsAsync";

    public static IReadOnlyList<TaskExistenceDependency> ExistenceDependencies { get; } =
    [
        new("unlanded_sibling",
            "Card completion refuses while a succeeded Code task of the card has no published landing. Deleting it would let the card complete (review 93a332e2 finding 4). Kept until the card is done: a canceled card can be reopened, and its sibling was never checked by a completion.",
            "Antiphon.Server.Infrastructure.Data.PublishedCardCompletionStore.ListSucceededSiblingCodeTaskIdsAsync",
            q => $"""
                {q.In("Role", AgentTaskRole.Code)} AND {q.In("Status", AgentTaskStatus.Succeeded)}
                    AND EXISTS (SELECT 1 FROM "Cards" c WHERE c."Id" = t."CardId"
                        AND {q.For("Cards", "c").NotIn("Status", CardStatus.Done)})
                """),
        new("open_card_history",
            "Review rounds, started-card selection, the keep-six shortfall and the ready list count the stage tasks of an open card. Deleting them allows an extra Review round or offers the card again. Kept while the card is open.",
            "Antiphon.Server.Infrastructure.Data.ReviewRoundReader.CompletedReviewIdsAsync",
            q => $"""
                EXISTS (SELECT 1 FROM "Cards" c WHERE c."Id" = t."CardId" AND c."ArchivedAt" IS NULL
                    AND {q.For("Cards", "c").NotIn("Status", CardStatus.Done, CardStatus.Canceled)})
                """),
        new("published_branch_dependent",
            "A published branch is kept while another task on it is bound to a card that is not done.",
            "Antiphon.Server.Infrastructure.Data.PublishedBranchDeletionDependentsStore.FindCardNotDoneAsync",
            q => $"""
                t."WorktreeBranch" IS NOT NULL AND EXISTS (SELECT 1 FROM "Cards" c WHERE c."Id" = t."CardId"
                    AND {q.For("Cards", "c").NotIn("Status", CardStatus.Done)})
                """),
        new("launch_failure_repeat",
            "An identical repeat of a launch-failed task is refused with no time limit. Deleting the failed task admits the repeat.",
            "Antiphon.Server.Infrastructure.Data.AgentTaskStore.ListLaunchFailureMatchesAsync",
            q => $"""
                {q.In("Status", AgentTaskStatus.Failed)} AND {q.In("FailureCode", AgentTaskFailureCode.StoppedBeforeFirstPrompt,
                    AgentTaskFailureCode.AuthenticationRequired, AgentTaskFailureCode.CompletedWithoutProgress)}
                """),
        new("seat_latest_owner",
            "Pool and runner seat release, the failed-owner hold and reuse compaction read the newest task of a live session or an existing agent. Newest by each order those readers use: CreatedAt, DispatchedAt ?? CreatedAt (then CreatedAt, Id), and CompletedAt; ties are all kept.",
            "Antiphon.Server.Infrastructure.Data.AgentTaskDispatcherStore.ListPoolReleaseTasksAsync",
            q => $"""
                t."Id" IN (
                    SELECT r.id FROM (
                        SELECT x."Id" AS id,
                            rank() OVER (PARTITION BY x."AgentSessionId" ORDER BY x."CreatedAt" DESC) AS by_created,
                            rank() OVER (PARTITION BY x."AgentSessionId" ORDER BY COALESCE(x."DispatchedAt", x."CreatedAt") DESC, x."CreatedAt" DESC, x."Id" DESC) AS by_dispatched,
                            rank() OVER (PARTITION BY x."AgentSessionId" ORDER BY x."CompletedAt" DESC NULLS LAST) AS by_completed
                        FROM "AgentTasks" x JOIN "AgentSessions" s ON s."Id" = x."AgentSessionId"
                        WHERE {q.For("AgentSessions", "s").In("Status", SessionStatus.Created, SessionStatus.Starting, SessionStatus.Running, SessionStatus.Stopping)}{SeatScope(q, "AgentSessionId", " AND")}
                    ) r WHERE r.by_created = 1 OR r.by_dispatched = 1 OR r.by_completed = 1
                    UNION
                    SELECT r.id FROM (
                        SELECT x."Id" AS id,
                            rank() OVER (PARTITION BY x."AgentId" ORDER BY x."CreatedAt" DESC) AS by_created,
                            rank() OVER (PARTITION BY x."AgentId" ORDER BY COALESCE(x."DispatchedAt", x."CreatedAt") DESC, x."CreatedAt" DESC, x."Id" DESC) AS by_dispatched,
                            rank() OVER (PARTITION BY x."AgentId" ORDER BY x."CompletedAt" DESC NULLS LAST) AS by_completed
                        FROM "AgentTasks" x JOIN "Agents" a ON a."Id" = x."AgentId"{SeatScope(q, "AgentId", " WHERE")}
                    ) r WHERE r.by_created = 1 OR r.by_dispatched = 1 OR r.by_completed = 1)
                """),
        new("pending_land_columns",
            "A pending land request is rebuilt from the task's own columns.",
            "Antiphon.Server.Infrastructure.Data.AgentTaskLandStore.ListStaleLandTasksAsync",
            _ => """(t."LandRequestedAt" IS NOT NULL OR t."LandStartedAt" IS NOT NULL)"""),
        new("completion_note_owed",
            "A completion note still owed to the caller is recovered from the task.",
            "Antiphon.Server.Infrastructure.Orchestration.CompletionNoteWorkHostedService.RecoverMissingAsync",
            q => $"""
                t."CompletionNoteQueuedAt" IS NULL AND t."SourceLandingOperationId" IS NOT NULL AND t."ParentSessionId" IS NOT NULL
                    AND {q.In("ReplyTo", AgentTaskReplyTo.Session)} AND t."Result" IS NOT NULL
                """),
        new("workspace_slot_owed",
            "A runner workspace slot release is still owed.",
            "Antiphon.Server.Infrastructure.Data.WorkspaceSlotReleaseStore.Owed",
            _ => """(t."RemoteWorkspaceSlotId" IS NOT NULL AND t."RemoteWorkspaceSlotReleasedAt" IS NULL)"""),
        new("failure_reminder",
            "Failure reminders are due from a failed task with a next check, and the dead-session pass reads every failed caller task whose note is not queued and whose failure is a dead session (its own filter).",
            "Antiphon.Server.Infrastructure.Data.AgentTaskDispatcherStore.ListDeadSessionCandidatesAsync",
            q => $"""
                {q.In("Status", AgentTaskStatus.Failed)} AND (t."NextCheckAt" IS NOT NULL
                    OR ({q.In("ReplyTo", AgentTaskReplyTo.Session)} AND t."ParentSessionId" IS NOT NULL AND t."CompletionNoteQueuedAt" IS NULL
                        AND t."FailureReason" LIKE '{DeadSessionFailurePrefix.Replace("'", "''")}%'))
                """),
        new("owed_report",
            "A report still owed to the caller session (superset of the owed-report reader).",
            "Antiphon.Server.Infrastructure.Data.CallerWakeStore.OwedReports",
            q => $"""
                {q.In("ReplyTo", AgentTaskReplyTo.Session)} AND t."ParentSessionId" IS NOT NULL AND COALESCE(t."Result", '') <> ''
                    AND (t."ReceivedReportCompletedAt" IS DISTINCT FROM t."CompletedAt" OR t."ReceivedReportSessionId" IS DISTINCT FROM t."ParentSessionId")
                """),
        new("worktree_not_retired",
            "Task-driven cleanup finds worktrees and branches through their task until a retirement completes. A runner folder (RemoteWorktreePath) is kept for as long as the row names it: the desktop retirement leaves it on purpose (TaskWorktreeRetirementService), the runner mirror still lists it, and without the row the runner reports identity_unknown and never removes it.",

            "Antiphon.Server.Infrastructure.Data.DesktopLegacyReleaseStore.ListCandidatesAsync",
            q => $"""
                t."RemoteWorktreePath" IS NOT NULL
                    OR (t."WorktreePath" IS NOT NULL AND NOT EXISTS (SELECT 1 FROM "TaskWorktreeRetirements" w
                        WHERE w."TaskId" = t."Id" AND w."TaskAttempt" = t."Attempt"
                            AND {q.For("TaskWorktreeRetirements", "w").In("State", WorktreeRetirementState.Complete)}))
                """),
        new("worktree_identity_ambiguity",
            "Cleanup refuses when a second task names the same worktree path or branch, compared after normalizing (a bare branch is refs/heads/..., both are trimmed of whitespace, and paths ignore case, slash direction, repeated separators, '.' and '..' segments and a trailing separator). Kept while such a task elsewhere is open or recent. Branch and path are matched by separate joins so the planner can hash them.",
            "Antiphon.Server.Application.Services.CardWorktreeCleanupExecutor.EligibilityAsync",
            q => $"""
                t."Id" IN (
                    SELECT a."Id" FROM "AgentTasks" a JOIN "AgentTasks" o ON {NormalizedRef("o")} = {NormalizedRef("a")} AND o."RootTaskId" <> a."RootTaskId"
                    WHERE {Trimmed("a.\"WorktreeBranch\"")} <> '' AND {OpenOrRecent(q)}{q.OnlyTargets("a.\"Id\"")}
                    UNION
                    SELECT a."Id" FROM "AgentTasks" a JOIN "AgentTasks" o ON {NormalizedPath("o")} = {NormalizedPath("a")} AND o."RootTaskId" <> a."RootTaskId"
                    WHERE {Trimmed("a.\"WorktreePath\"")} <> '' AND {OpenOrRecent(q)}{q.OnlyTargets("a.\"Id\"")}
                    UNION
                    SELECT a."Id" FROM "AgentTasks" a
                    WHERE {Trimmed("a.\"WorktreePath\"")} <> ''{q.OnlyTargets("a.\"Id\"")}
                        AND ({KeepsParentSegment("a")} OR EXISTS (SELECT 1 FROM "AgentTasks" o
                            WHERE {Trimmed("o.\"WorktreePath\"")} <> '' AND {OpenOrRecent(q)} AND {KeepsParentSegment("o")})))
                """),
    ];

    /// <summary>JSON and text columns that never carry a task id. A new JSON column must be decided here or above.</summary>
    public static IReadOnlySet<string> NoTaskIdColumns { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "AgentSessions.ExitStopIntentJson", "AgentSessions.GrokRulesReceiptJson",
        "AgentSessions.SpecialistLaunchEvidenceJson", "AgentTaskDecisionQuestions.CanonicalPayloadJson",
        "AgentTaskLandRequests.RepositoryPathSnapshot", "AgentTaskLandRequests.SourceFullRefSnapshot",
        "AgentTaskLandRequests.TargetFullRefSnapshot", "AgentTaskLandRequests.WorktreePathSnapshot",
        "AgentTasks.CommitUpstreamBaselineJson", "AgentTasks.InheritedLaunchEnvJson",
        "AgentTasks.InternalDecisionAuditBaselineJson",
        "AgentTasks.LaunchEnvOverrideJson",
        "AgentTasks.VerificationCleanupSealJson", "AgentTasks.VerificationCreationJson",
        "AgentTuiProfileRevisions.ArgumentsJson", "AgentTuiProfileRevisions.DiscoveryArgumentsJson",
        "AgentTuiProfileRevisions.NonSecretEnvironmentJson", "AgentTuiProfileRevisions.SecretEnvironmentNamesJson",
        "AgentTuiProfileRevisions.VersionArgumentsJson", "AgentTuiValidationRuns.CapabilitiesJson",
        "AgentTuiValidationRuns.ResultsJson", "Agents.LaunchEnvJson", "Agents.PoolProviderProjectionJson",
        "Agents.ProviderEndpointJson", "Asks.ActionsJson", "Asks.DataJson", "ByoaKeys.RepositoryKeysJson",
        "ByoaKeys.ScopesJson", "CardCompletionAcceptances.AcceptanceItemsJson",
        "CardCompletionAcceptances.DeploymentItemsJson",
        "CardCompletionAcceptances.EmptyObligationsDecisionJson", "CardGrillAnswers.AnswerJson",
        "CardGrillEvents.LineJson", "CardGrillSessions.FiredCheckpointsJson", "CardGrillSessions.PeopleJson",
        "CardGrillSessions.ReopenedJson", "CardGrillSessions.StateJson", "CardRevisions.LabelsJson",
        "CardWorkflowStages.AllowedNextJson", "Cards.LabelsJson", "ChangeFlows.DefinitionJson", "ChangeFlows.FactsJson",
        "ChangeFlows.StripJson", "ChannelInbounds.EnvelopeJson", "ComplexityChains.CandidatesJson",
        "DelegationCapabilities.RootsJson",
        "DispatchConcurrencySettings.OverridesJson", "DispatchConcurrencySettings.SeedJson", "Environments.ChecksJson",
        "Environments.HealthJson", "Environments.PromoteJson", "ExpectationNudges.EpisodeIdsJson",
        "ExternalIssueRefs.RawPayloadJson", "HealthWatches.EvidenceJson", "HostLoadHourlyRollups.HistogramJson",
        "HostLoadHourlyRollups.StatisticsJson", "HostLoadIngestCursors.GapsJson", "HostLoadSamples.CountersJson",
        "HostLoadTaskMetricBuckets.HistogramJson", "OrchestratorInstructionsStates.PreviousSnapshotJson",
        "OrchestratorInstructionsStates.SnapshotJson", "PipelineDefinitionRevisions.StagesJson",
        "Projects.DefaultLaunchEnvJson", "Projects.ProviderEndpointsJson", "Promotions.ChecksJson",
        "ReviewAgentAnswers.CapJson", "ReviewAgentAnswers.UsageJson", "ReviewDecks.HunksJson",
        "ReviewDecks.ProblemsJson", "ReviewDecks.SlideVersionsJson", "ReviewDecks.StoryJson", "ReviewDecks.UpdateJson",
        "ReviewEvalImports.BundleJson", "ReviewEvalImports.CaseSnapshotsJson", "ReviewEvalReplyRuns.CaseSnapshot",
        "ReviewEvalReplyRuns.ResultJson", "ReviewEvalReplyRuns.SettingsJson", "ReviewEvalVariants.DefinitionJson",
        "ReviewEvidenceCorrections.RequiredRowsJson", "ReviewEvidenceCorrections.ValidationResultJson",
        "ReviewFindingEvents.IntentJudgementJson", "ReviewFindings.HostAnchorJson", "ReviewFindings.ReactionsJson",
        "ReviewGates.EarlierApprovalJson", "ReviewGates.HostApprovalJson", "ReviewGates.ReasonDetailsJson",
        "ReviewLearnProposals.EvalJson", "ReviewLearnProposals.ProvenanceJson", "ReviewLearnSignals.JudgementJson",
        "ReviewPolicyLayerRevisions.PolicyJson", "ReviewPolicyLayers.PolicyJson",
        "ReviewPromptChangeRequests.PreviewJson", "ReviewRuns.ChecksJson", "ReviewRuns.EvalCaseSnapshot",
        "ReviewRuns.TemplateSnapshotJson", "ReviewSubjects.AuthorResolutionJson", "ReviewWorkflowRevisions.GraphJson",
        "RoutingPins.CandidatesJson", "RunAttempts.PhaseDurationsJson", "RunnerRoutingRevisions.SnapshotJson",
        "ScheduleFires.CommandRunJson", "Schedules.CommandRequestJson", "Schedules.ReviewRunRequestJson",
        "ScreenShots.FindingsJson", "ScreenShots.ScenarioJson", "SessionQueuedMessages.RulesReceiptJson",
        "StandingSpecialistRoutings.CandidatesJson",
        "VerificationExecutions.HostIdentityJson", "WorktreeCleanupAttempts.FirstGitFailureJson",
        "WorktreeCleanupAttempts.LastGitOutcomeJson",
        // CARD-2896 S1 review: JSON and array columns chosen by column type, not by name.
        "TaskRetentionArchives.Manifest",
        "ChangeFixes.FailedChecks", "ReviewContextLookups.Files", "ReviewFindings.Flags",
        "ReviewGates.Reasons", "ReviewLearnProposals.EvalCases", "ReviewLearnProposals.Repos",
        "ReviewLearnProposals.SourceThreads", "ReviewRuns.Categories", "ReviewRuns.DryRunWrites",
        "ReviewSourcePinEvents.ChangedPaths", "ReviewSourcePinEvents.FlaggedOutputs", "ReviewStoredCredentials.AllowedBaseUrls",
        "ReviewStoredCredentials.AllowedProviders", "ReviewStoredCredentials.AllowedRepos", "ReviewSubjects.Labels",
        "ReviewSubjects.OwnerTeams", "ReviewSubjects.OwnerUsers",
        "AuditRecords.FullContent", "ReviewNodeExecutions.Warnings", "ReviewRuns.ConfigBundles",
        "ReviewRuns.EffectivePolicy", "ReviewRuns.RunOverrides", "SessionRuntimeActions.LateConfirmedChannelMessageIds",
        "review_repository.metadata", "review_repository.repo_file", "review_trigger_coverage_note.details",
        "review_trigger_decision.details", "review_trigger_override.fields", "review_trigger_override_decision.decision",
        "review_trigger_rule.locked_fields", "review_trigger_rule.settings", "review_trigger_rule_revision.settings",
        "ChangeFixes.FindingIds", "ReviewLearnProposals.PromotedFrom", "ReviewLearnProposals.SignalIds",
    };

    private static TaskReference ScheduleInput(string key, TaskReferenceForm form) =>
        new("Schedules", "DelegateRequestJson", TaskReferenceDecision.HoldsWhileOpen,
            "A Delegate schedule names this task for every future fire until the schedule is deleted, disabled and claimed ones included (review 93a332e2 finding 5).")
        {
            Form = form,
            JsonPath = [key],
        };

    private static string LegacyCheckInFlight(TaskReferenceSqlScope q) => $"""
        ({q.In("State", LegacyCheckNoteState.Captured)}
            OR ({q.In("State", LegacyCheckNoteState.Produced)} AND NOT EXISTS (SELECT 1 FROM "AgentTaskLandNotifications" n
                WHERE n."Id" = r."NotificationId" AND n."ConfirmedAt" IS NOT NULL)))
        """;

    private static string ActiveOutcome(TaskReferenceSqlScope q) =>
        """NOT EXISTS (SELECT 1 FROM "StageOutcomes" s WHERE s."SupersedesId" = r."Id")""";

    /// <summary>CARD-2896 S3. Scoped: only the sessions or agents of the targets are ranked.</summary>
    private static string SeatScope(TaskReferenceSqlScope q, string column, string keyword) => !q.Scoped ? ""
        : $"""{keyword} x."{column}" IN (SELECT m."{column}" FROM "AgentTasks" m WHERE m."Id" = ANY({TaskReferenceSqlScope.TargetsParameter}))""";

    private static string RetirementInFlight(TaskReferenceSqlScope q) =>
        $"""(r."Active" AND {q.NotIn("State", WorktreeRetirementState.Complete, WorktreeRetirementState.Revoked)})""";

    private static string UnresolvedSupervision(TaskReferenceSqlScope q) => $"""
        ({q.In("State", TaskSupervisionNoticeState.Pending)}
            OR ({q.In("Purpose", TaskSupervisionNoticePurpose.LateFailedParent)} AND {q.In("State", TaskSupervisionNoticeState.Superseded)})
            OR ({q.In("Purpose", TaskSupervisionNoticePurpose.FailureDelegate)} AND r."ReportForwardedAt" IS NULL
                AND r."ReportWatchClosedAt" IS NULL AND r."SessionStartedAt" IS NOT NULL
                AND {q.NotIn("State", TaskSupervisionNoticeState.Superseded)} AND r."ReasonCode" IS DISTINCT FROM 'report_attribution_superseded'))
        """;

    /// <summary>
    /// CARD-2896 S2. Changes whenever an entry, decision, form, path or existence dependency changes, so a mark checked against an
    /// older list is checked again. Open conditions are code; a change to one alone does not move the version.
    /// </summary>
    public static string Version { get; } = ComputeVersion();

    private static string ComputeVersion()
    {
        var text = new System.Text.StringBuilder();
        foreach (var reference in References.OrderBy(r => r.Name, StringComparer.Ordinal))
            text.Append(reference.Name).Append('|').Append(reference.Decision).Append('|').Append(reference.Form).Append('|')
                .Append(reference.OwnerColumn).Append('|').Append(reference.ClosedRowsGoWithTree).Append('\n');
        foreach (var dependency in ExistenceDependencies.OrderBy(d => d.Name, StringComparer.Ordinal))
            text.Append(dependency.Name).Append('\n');
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString())))[..16]
            .ToLowerInvariant();
    }
}
