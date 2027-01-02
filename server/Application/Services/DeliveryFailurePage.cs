using System.Linq.Expressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2746: the one rule for paging a lost delivery. A queued row that was tried and is still
/// Pending, or typed and never submitted, is silent only while an automatic retry of that same row is owed. Once none is owed it
/// pages exactly once: the alert id is the message id, so "already paged" reads alerts sent, never
/// incidents recorded. <see cref="SessionMessageQueueService.PageLostDeliveriesAsync"/> applies it
/// after every failed attempt and on every stranded-queue watchdog tick. A supervision compact
/// never pages; it is canceled instead.
/// </summary>
internal static class DeliveryFailurePage
{
    internal enum Reason
    {
        /// <summary>The row spent its last try (also through a crash on that try).</summary>
        Parked,

        /// <summary>The session ended with the row queued and no supervisor will revive it.</summary>
        SessionEnded,

        /// <summary>A human row on a session that is not always-on: the watchdog never re-types it (CARD-0003).</summary>
        NoRetry,

        /// <summary>A brief that names a file: only a new process of the session gets it again (CARD-1521, CARD-2844).</summary>
        NoSecondCopy,
    }

    /// <summary>
    /// Rows looked at once their last try started this long ago. Older rows were reported, or not,
    /// before this rule existed; the bound keeps the first pass after an upgrade from paging history.
    /// </summary>
    internal static readonly TimeSpan Window = TimeSpan.FromHours(24);

    /// <summary>
    /// Tried, still undelivered, and not a supervision compact: a Pending row, or a row typed and
    /// never submitted (Sent, no verdict) whose last try started before <paramref name="interruptedBefore"/>,
    /// the confirm deadline. Include pending supervision notices even before their first attempt
    /// so the queue can close a delegate's own notice at exit. Only attempted rows may page.
    /// </summary>
    internal static Expression<Func<SessionQueuedMessage, bool>> Missed(DateTime triedSince, DateTime interruptedBefore) =>
        m => m.Status == QueuedMessageStatus.Pending && m.SourceTaskSupervisionNoticeId != null
            || (m.Status == QueuedMessageStatus.Pending
                || (m.Status == QueuedMessageStatus.Sent && m.DeliveryVerdict == null
                    && m.LastDeliveryStartedAt <= interruptedBefore))
            && m.LastDeliveryStartedAt != null
            && m.LastDeliveryStartedAt >= triedSince
            && !(m.Origin == QueuedMessageOrigin.Supervision && m.SourceTaskSupervisionNoticeId == null);

    internal static bool SessionEnded(AgentSession? session) =>
        session is null
        || session.Status is SessionStatus.Stopping or SessionStatus.Stopped or SessionStatus.Failed;

    /// <summary>Null while an automatic retry of this row is still owed.</summary>
    internal static Reason? Owed(SessionQueuedMessage row, AgentSession? session, Agent? agent, int maxAttempts)
    {
        // An always-on agent that still owns the session is revived by the supervisor, and the
        // watchdog then retries the row. A stopped or failed agent is not revived.
        var revived = agent is { AlwaysOn: true, Status: not (AgentStatus.Stopped or AgentStatus.Failed) };
        if (SessionEnded(session) && !revived)
            return Reason.SessionEnded;
        // A typed, unsubmitted row on a live session is still owned by the interrupted-row
        // recovery, which late-confirms it, presses Enter, or returns it to Pending.
        if (row.Status == QueuedMessageStatus.Sent)
            return null;
        if (row.DeliveryAttempts >= maxAttempts)
            return Reason.Parked;
        if (agent is not { AlwaysOn: true } && !QueueAttention.IsMachineOrigin(row))
            return Reason.NoRetry;
        return null;
    }

    internal static AlertRaise Alert(
        SessionQueuedMessage row, Guid sessionId, Agent? agent, Reason reason, int maxAttempts, bool channelBound,
        bool isCompact = false, string? sendNowRefusal = null, IReadOnlyList<SessionQueuedMessage>? together = null)
    {
        if (reason == Reason.Parked && together is { Count: > 1 })
            return Forgotten(together, sessionId, agent, channelBound, sendNowRefusal);
        var who = Who(row, agent);
        var message = $"{Kind(row.Origin)} {DelegationReportFormatter.Short(row.Id)}";
        var session = DelegationReportFormatter.Short(sessionId);
        // CARD-2837. Several ways to park a row fill up its tries, so for these verdicts the count is none.
        var counted = row.DeliveryAttempts < maxAttempts || row.DeliveryVerdict is not (null or DeliveryVerdict.NoTranscriptRecord
            or DeliveryVerdict.NoSubmitOutput or DeliveryVerdict.Truncated or DeliveryVerdict.Mismatched or DeliveryVerdict.ForbiddenBody);
        var canSend = reason is not (Reason.SessionEnded or Reason.NoSecondCopy) && !isCompact
            && row.DeliveryVerdict is not (DeliveryVerdict.Truncated or DeliveryVerdict.Mismatched or DeliveryVerdict.ForbiddenBody);
        const string look = "Look at the session first: delete the message in the session queue if it is there, otherwise send it ";
        var advice = row.DeliveryVerdict switch
        {
            DeliveryVerdict.Mismatched => "Check the session before deleting it in the queue.",
            DeliveryVerdict.Truncated => "Delete it in the session queue and send what is missing as a new message.",
            DeliveryVerdict.ForbiddenBody => "Delete it in the session queue.",
            _ when isCompact => "Look at the session, then delete it in the session queue.",
            _ when sendNowRefusal is not null =>
                $"Send now was refused when this page was sent ({sendNowRefusal}). {look}once that is over.",
            _ when !counted => look + "now.",
            _ => "Send it now or delete it in the session queue.",
        };
        var title = reason switch
        {
            Reason.Parked => $"{who}: {message} on session {session} " + row.DeliveryVerdict switch
            {
                DeliveryVerdict.Mismatched => "arrived with extra or different text and is parked. ",
                DeliveryVerdict.Truncated => "arrived only in part and is parked. ",
                DeliveryVerdict.ForbiddenBody => "is parked, because the queue does not type it into this agent. ",
                _ when !counted => "was typed, but nothing confirms that it arrived. It is parked. ",
                _ => $"parked after {row.DeliveryAttempts} tries. ",
            } + advice,
            Reason.NoSecondCopy =>
                $"{who}: {message} on session {session} was sent, but nothing confirms that it arrived, and a running session "
                + "gets no second copy. Look at the session first. If the message is not there, " + (agent is { AlwaysOn: true }
                    ? "restart the session: the queue sends it again."
                    : "stop the session and start the task again."),
            Reason.NoRetry =>
                $"{who}: {message} on session {session} was not delivered and nothing retries it before "
                + "the next turn end. " + advice,
            _ =>
                $"{who}: {message} was not delivered before session {session} ended. It stays queued and "
                + "goes out only if that session resumes; delete it there and resend it where it is still needed.",
        };
        var detail =
            $"Origin {row.Origin}, " + (counted ? $"{row.DeliveryAttempts} of {maxAttempts} tries, " : string.Empty) + "last verdict "
            + $"{row.DeliveryVerdict?.ToString() ?? "none (the attempt was interrupted)"}. "
            + (canSend ? $"Send now: POST /api/sessions/{sessionId:D}/messages/{row.Id:D}/send-now. " : string.Empty)
            + $"Delete: DELETE /api/sessions/{sessionId:D}/messages/{row.Id:D}.";
        return new AlertRaise(
            channelBound ? AlertSeverity.Critical : AlertSeverity.Error,
            Source: "supervisor",
            Title: title,
            Detail: detail,
            DedupKey: $"supervisor:DeliveryLost:{row.Id:D}",
            AgentId: agent?.Id,
            SessionId: sessionId);
    }

    internal static string ForgottenKey(Guid sessionId, DateTime parkedAt) =>
        $"supervisor:DeliveriesLost:{sessionId:D}:{parkedAt.Ticks}";

    private static AlertRaise Forgotten(
        IReadOnlyList<SessionQueuedMessage> rows, Guid sessionId, Agent? agent, bool channelBound, string? sendNowRefusal) => new(
            channelBound ? AlertSeverity.Critical : AlertSeverity.Error,
            Source: "supervisor",
            Title: $"{Who(rows[0], agent)}: {rows.Count} messages on session {DelegationReportFormatter.Short(sessionId)} were typed, "
                + "but nothing confirms that they arrived. They are parked. "
                + (sendNowRefusal is null ? string.Empty : $"Send now was refused when this page was sent ({sendNowRefusal}). ")
                + "Look at the session first: in the session queue delete each one that is there, and send the others "
                + (sendNowRefusal is null ? "now." : "once that is over."),
            Detail: $"Send now: POST /api/sessions/{sessionId:D}/messages/<id>/send-now. "
                + $"Delete: DELETE /api/sessions/{sessionId:D}/messages/<id>. Messages: "
                + string.Join(", ", rows.Select(m => $"{m.Id:D} ({Kind(m.Origin)})")) + ".",
            DedupKey: ForgottenKey(sessionId, rows[0].DeliveryVerdictAt!.Value),
            AgentId: agent?.Id,
            SessionId: sessionId);

    internal static string HeldByDraftKey(Guid sessionId) => $"supervisor:HeldByDraft:{sessionId:D}";

    /// <summary>CARD-2832. Names the session and the age, never the message or the text in the terminal.</summary>
    internal static AlertRaise HeldByDraft(
        SessionQueuedMessage row, Guid sessionId, Agent? agent, DateTime now, bool channelBound) => new(
            channelBound ? AlertSeverity.Critical : AlertSeverity.Error,
            Source: "supervisor",
            Title: $"{Who(row, agent)}: a message on session {DelegationReportFormatter.Short(sessionId)} has waited for "
                + $"{(int)(now - row.CreatedAt).TotalMinutes} minutes. Somebody is using its terminal, and that holds it back, "
                + $"for the first time more than {SessionMessageQueueService.HeldByDraftPageAfter.TotalMinutes:0} minutes ago. "
                + "Submit or clear any text there. If the terminal does not react, restart the session.",
            Detail: $"{Kind(row.Origin)} {DelegationReportFormatter.Short(row.Id)}. The queue does not press Enter while "
                + "somebody types or presses keys there, and every key makes it wait longer. Messages behind this one wait too.",
            DedupKey: HeldByDraftKey(sessionId),
            AgentId: agent?.Id,
            SessionId: sessionId);

    private static string Who(SessionQueuedMessage row, Agent? agent) =>
        agent is { Name: { } name } && !string.IsNullOrWhiteSpace(name)
            ? name.Trim()
            : (row.SourceTaskId ?? row.ExecutionTaskId) is Guid taskId
                ? "task " + DelegationReportFormatter.Short(taskId)
                : "unclaimed";

    private static string Kind(QueuedMessageOrigin origin) => origin switch
    {
        QueuedMessageOrigin.Ui => "message",
        QueuedMessageOrigin.Channel => "chat message",
        QueuedMessageOrigin.System => "system note",
        QueuedMessageOrigin.Delegation => "task message",
        QueuedMessageOrigin.Check => "check-in",
        QueuedMessageOrigin.Supervision => "supervision note",
        QueuedMessageOrigin.Scheduled => "scheduled prompt",
        QueuedMessageOrigin.Mention => "mention",
        _ => "message",
    };
}
