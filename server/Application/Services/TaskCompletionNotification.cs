using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0544 D-9. Composes the durable caller-completion obligation for a reported
/// settlement on the CARD-0481 <see cref="AgentTaskLandNotification"/> outbox. Not a transport and
/// not a worker: the reply settlement adds the row to its own transaction, and the existing
/// <see cref="AgentTaskLandNotificationService"/> / hosted scanner deliver and confirm it.
///
/// <para>Two JSON documents ride the row. <see cref="Snapshot"/> is immutable per settlement: the
/// exact raw result and its SHA-256, the normalized digest, the commissioned profile, the frozen
/// note header and raw fallback body, and the distillation deadline decided at settlement. Recovery
/// renders only from it — never from the current task Result, card policy, HEAD or a later
/// outcome. <see cref="Delivery"/> is written with the first typed attempt and freezes the exact
/// wire text (and spill identity) that receipt must find in the caller transcript.</para>
/// </summary>
public static class TaskCompletionNotification
{
    public const int SnapshotVersion = 1;
    public const string KeyPrefix = "task:";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // CARD-2865: the profile controls the header. Every session settlement owes a note.
    public static bool Applies(AgentTask task) =>
        task.ReplyTo == AgentTaskReplyTo.Session && task.ParentSessionId is not null
        && task.Status is AgentTaskStatus.Blocked or AgentTaskStatus.Failed or AgentTaskStatus.Succeeded or AgentTaskStatus.Canceled;

    public sealed record Snapshot(
        int Version,
        Guid TaskId,
        Guid RootTaskId,
        Guid SourceEventId,
        Guid? StageOutcomeId,
        Guid ParentSessionId,
        AgentTaskStatus Status,
        string RawResult,
        string RawSha256,
        string NoteDigest,
        int? ProfileVersion,
        VerificationRound? Round,
        VerificationScope? CompletedScope,
        Guid? SubjectTaskId,
        Guid? BaselineOutcomeId,
        VerificationSelectionReference? Selection,
        bool PendingFinalReview,
        string? NextStage,
        string? Handoff,
        string NoteHeader,
        string RawBody,
        string? ReportFilePath,
        string? DeliverablePath,
        string? DeliverableRef,
        string? RepoPath,
        string WorkingDirectory,
        string? WorktreePath,
        bool DistillRequested,
        OutputDistillerMode DistillMode,
        DateTime? DistillRequestedAt,
        DateTime? DistillDeadlineAt);

    /// <summary>What the queue actually typed on the first committed attempt, frozen for replay and receipt.</summary>
    public sealed record Delivery(
        int Version,
        string RenderingKind,
        string LogicalNote,
        string WireText,
        string WireSha256,
        IReadOnlyList<Guid> MemberQueueIds,
        string? SpillPath,
        string? SpillSha256,
        DateTime CommittedAt);

    /// <summary>
    /// CARD-0544 D-9 on the unified <see cref="LandNotificationKind.TaskCompletion"/> kind: a row
    /// carrying a snapshot is this obligation (renderable, frozen wire receipt). A snapshot-less
    /// TaskCompletion is CARD-0527's legacy commit-outcome note and keeps the immutable-Body rule.
    /// Keep the EF query seams (<c>Kind == TaskCompletion &amp;&amp; CompletionSnapshotJson != null</c>) in step.
    /// </summary>
    public static bool HasSnapshot(AgentTaskLandNotification notification) =>
        notification.Kind == LandNotificationKind.TaskCompletion && notification.CompletionSnapshotJson is not null;

    internal static AgentTaskLandNotification Create(
        AgentTask task, AgentTaskEvent settlementEvent, string report, DelegationReportFormatter.Note note,
        DelegationSettings settings, DateTimeOffset now, bool inspectStoppedMirror, StageOutcome? outcome = null,
        PipelineHandoff.Result handoff = default, string? digest = null)
    {
        var admission = VerificationAdmission.TryRead(task.VerificationAdmissionJson);
        var distill = OutputDistillationService.ShouldRequest(task, settings);
        var snapshot = new Snapshot(
            SnapshotVersion, task.Id, task.RootTaskId, settlementEvent.Id, outcome?.Id,
            task.ParentSessionId!.Value, task.Status, report, Sha256(report),
            digest ?? DelegationNoteDigest.Compute(report), task.VerificationProfileVersion, task.VerificationRound,
            outcome?.OrdinaryScopeCompleted, task.VerificationSubjectTaskId, task.VerificationBaselineOutcomeId,
            admission?.Selection, task.VerificationRound == VerificationRound.Interim,
            handoff.Kind is { } kind ? PipelineHandoff.Token(kind) : null, handoff.Handoff,
            note.Header, note.Body, task.ResultFilePath, task.DeliverablePath, task.DeliverableRef,
            task.RepoPath, task.WorkingDirectory, task.WorktreePath,
            distill, settings.OutputDistillerMode, distill ? now.UtcDateTime : null,
            distill ? now.UtcDateTime.AddSeconds(Math.Max(1, settings.OutputDistillerWaitSeconds)) : null);
        var completion = Create(task, settlementEvent, snapshot, settlementEvent.At);
        // Reserve the first rendering for CARD-0837. Only a lost producer needs the save margin.
        if (inspectStoppedMirror)
            completion.NextAttemptAt = now.UtcDateTime + AgentTaskReplyService.StoppedMirrorBudget * 2;
        return completion;
    }

    internal static void FinishInspection(AgentTaskLandNotification completion, string? warning, DateTime now)
    {
        // The settlement snapshot and digest stay fixed. Only enrich the outgoing rendering.
        if (warning is not null)
        {
            var header = TryReadSnapshot(completion.CompletionSnapshotJson)!.NoteHeader;
            completion.Body = completion.Body.Insert(header.Length, "\n\n" + warning);
        }
        completion.NextAttemptAt = now;
    }

    public static AgentTaskLandNotification Create(AgentTask task, AgentTaskEvent settlementEvent, Snapshot snapshot, DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        TaskId = task.Id,
        SourceEventId = settlementEvent.Id,
        Kind = LandNotificationKind.TaskCompletion,
        ReplyTo = task.ReplyTo,
        ParentSessionId = task.ParentSessionId,
        Body = snapshot.RawBody,
        ContentDigest = snapshot.NoteDigest,
        CreatedAt = now,
        NextAttemptAt = now,
        State = LandNotificationState.Queued,
        CompletionSnapshotJson = JsonSerializer.Serialize(snapshot, Json),
    };

    // Keep multiline recovery guidance in the header when the report fit inline.
    internal static string FailureHeader(string body, string reason)
    {
        var suffix = "\n\n" + reason.ReplaceLineEndings("\n");
        return body.EndsWith(suffix, StringComparison.Ordinal) ? body[..^suffix.Length] : body.Split('\n')[0];
    }

    public static string ConversationKey(Guid rootTaskId) => $"{KeyPrefix}{rootTaskId:N}";

    public static string Sha256(string text) =>
        Convert.ToHexString(SHA256.HashData(new UTF8Encoding(false).GetBytes(text))).ToLowerInvariant();

    public static Snapshot? TryReadSnapshot(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var snapshot = JsonSerializer.Deserialize<Snapshot>(json, Json);
            return snapshot is { Version: SnapshotVersion } && Sha256(snapshot.RawResult) == snapshot.RawSha256
                ? snapshot : null;
        }
        catch (JsonException) { return null; }
    }

    public static string SerializeDelivery(Delivery delivery) => JsonSerializer.Serialize(delivery, Json);

    public static Delivery? TryReadDelivery(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var delivery = JsonSerializer.Deserialize<Delivery>(json, Json);
            return delivery is { Version: SnapshotVersion } && Sha256(delivery.WireText) == delivery.WireSha256
                ? delivery : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// The verification header bit every rendering keeps: commissioned round, completed scope
    /// (Review only) and whether a Final Review is still owed.
    /// </summary>
    public static string? HeaderBit(AgentTask task, VerificationScope? completedScope)
    {
        if (task.VerificationProfileVersion is null || task.VerificationRound is not { } round)
            return null;
        var bits = $"verification={round}";
        if (task.Role == AgentTaskRole.Review)
            bits += $"; scope={(completedScope?.ToString() ?? "Unknown")}";
        bits += round == VerificationRound.Interim ? "; final-review=pending" : "; final-review=none";
        return bits;
    }

    /// <summary>A rendering is authorized only while it still carries the snapshot's exact header.</summary>
    public static bool RenderingKeepsHeader(Snapshot snapshot, string logicalNote) =>
        logicalNote.ReplaceLineEndings("\n").StartsWith(snapshot.NoteHeader, StringComparison.Ordinal);
}
