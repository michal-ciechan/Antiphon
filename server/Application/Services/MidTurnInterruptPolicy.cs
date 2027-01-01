using System.Globalization;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0491. Pure admission for one caller-requested conditional Ctrl+C.
/// A missing fact refuses. The row is judged before working state: a boundary
/// catch-up both ends the turn and flushes the pending refinement, and that
/// shape is named <c>already-sent</c>.
/// </summary>
public sealed record MidTurnInterruptFacts
{
    public required bool Enabled { get; init; }
    public required bool Requested { get; init; }
    public required AgentTaskStatus? Status { get; init; }
    public required Guid? TaskSessionId { get; init; }
    public Guid? StandingSessionId { get; init; }
    public required Guid? RowSessionId { get; init; }
    public required AgentKind Kind { get; init; }
    public required SessionStatus SessionStatus { get; init; }
    public required bool RunnerFound { get; init; }
    public required bool RunnerExited { get; init; }
    public required DateTime? SessionStartedAt { get; init; }
    public required DateTime? RunnerAcceptedStartedAt { get; init; }
    public required bool Working { get; init; }
    public required QueuedMessageStatus RowStatus { get; init; }
    public required int DeliveryAttempts { get; init; }
    public required bool RulesReadRunning { get; init; }
    public required bool QuestionOpen { get; init; }
    public required bool ModalBlocked { get; init; }
    /// <summary>A Ctrl+C was sent for this task, and the transcript has no end of a turn after it.</summary>
    public required bool InterruptUnanswered { get; init; }
    public required GrokComposerState Composer { get; init; }
    /// <summary>
    /// The same screen shows the running turn. <see cref="Working"/> alone can be old: the end of a turn is missing when
    /// the transcript was not read.
    /// </summary>
    public required bool TurnShown { get; init; }
    public required bool ConditionalCapability { get; init; }
}

public readonly record struct MidTurnInterruptDecision(string? Reason)
{
    public bool Admitted => Reason is null;

    public static MidTurnInterruptDecision Admit => new(null);

    public static MidTurnInterruptDecision Refuse(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("A refusal names its reason.", nameof(reason));
        return new(reason);
    }
}

public static class MidTurnInterruptPolicy
{
    public const string ConversationKeyPrefix = "refine:";
    public const string ComposerUnreadable = "composer-unreadable";
    public const string TurnNotShown = "turn-not-shown";
    public const string TranscriptUnread = "transcript-unread";

    public static string ConversationKey(Guid taskId, Guid requestId) =>
        $"{ConversationKeyPrefix}{taskId:N}:{requestId:N}";

    public static bool IsRefinementKey(string? conversationKey) =>
        conversationKey is not null
        && conversationKey.StartsWith(ConversationKeyPrefix, StringComparison.Ordinal);

    /// <summary>
    /// Live read of the queue row. Pending until the verdict is a transcript confirm
    /// (<see cref="DeliveryVerdict.LateConfirmed"/> or a transcript-stamped
    /// <see cref="DeliveryVerdict.Delivered"/>). The request-time event stamp is separate.
    /// </summary>
    public static string ReadRefinementDelivered(DeliveryVerdict? verdict) =>
        verdict is DeliveryVerdict.LateConfirmed or DeliveryVerdict.Delivered
            ? "delivered"
            : "pending";

    public static MidTurnInterruptDecision Decide(MidTurnInterruptFacts facts)
    {
        if (!facts.Enabled)
            return MidTurnInterruptDecision.Refuse("disabled");
        if (!facts.Requested)
            return MidTurnInterruptDecision.Refuse("not-requested");
        if (facts.StandingSessionId is null && facts.Status is not (AgentTaskStatus.Dispatched or AgentTaskStatus.Working))
            return MidTurnInterruptDecision.Refuse("task-status");
        var ownerSession = facts.StandingSessionId ?? facts.TaskSessionId;
        if (ownerSession is null)
            return MidTurnInterruptDecision.Refuse("no-session");
        if (facts.RowSessionId != ownerSession)
            return MidTurnInterruptDecision.Refuse("row-session-mismatch");
        if (facts.Kind != AgentKind.Grok)
            return MidTurnInterruptDecision.Refuse("kind-not-grok");
        if (facts.SessionStatus != SessionStatus.Running)
            return MidTurnInterruptDecision.Refuse("session-not-running");
        if (!facts.RunnerFound)
            return MidTurnInterruptDecision.Refuse("runner-missing");
        if (facts.RunnerExited)
            return MidTurnInterruptDecision.Refuse("runner-exited");
        if (facts.SessionStartedAt is null || facts.RunnerAcceptedStartedAt is null)
            return MidTurnInterruptDecision.Refuse("generation-unproven");
        if (!SessionGeneration.Equal(facts.SessionStartedAt, facts.RunnerAcceptedStartedAt))
            return MidTurnInterruptDecision.Refuse("generation-mismatch");
        if (facts.RowStatus == QueuedMessageStatus.Sent)
            return MidTurnInterruptDecision.Refuse("already-sent");
        if (facts.RowStatus == QueuedMessageStatus.Canceled)
            return MidTurnInterruptDecision.Refuse("row-not-pending");
        if (facts.RowStatus != QueuedMessageStatus.Pending || facts.DeliveryAttempts != 0)
            return MidTurnInterruptDecision.Refuse("row-attempted");
        if (!facts.Working)
            return MidTurnInterruptDecision.Refuse("not-working");
        if (facts.RulesReadRunning)
            return MidTurnInterruptDecision.Refuse("rules-read-running");
        if (facts.QuestionOpen)
            return MidTurnInterruptDecision.Refuse("question-open");
        if (facts.ModalBlocked)
            return MidTurnInterruptDecision.Refuse("modal-blocked");
        // Two of them can end Grok.
        if (facts.InterruptUnanswered)
            return MidTurnInterruptDecision.Refuse("interrupt-unanswered");
        if (facts.Composer == GrokComposerState.Draft)
            return MidTurnInterruptDecision.Refuse("composer-not-empty");
        if (facts.Composer != GrokComposerState.Empty)
            return MidTurnInterruptDecision.Refuse(ComposerUnreadable);
        if (!facts.TurnShown)
            return MidTurnInterruptDecision.Refuse(TurnNotShown);
        if (!facts.ConditionalCapability)
            return MidTurnInterruptDecision.Refuse("conditional-input-unsupported");
        return MidTurnInterruptDecision.Admit;
    }
}

/// <summary>Leading record on a Refined event or the stamp on a standing refinement row.</summary>
internal static class MidTurnInterruptStamp
{
    public const string Prefix = "[card-0491 ";

    /// <summary>Stored before the key is written, and left there when its result stays unknown.</summary>
    public const string KeyUnknown = $"not-confirmed:{ConditionalInputOutcomes.Unknown}";

    /// <param name="afterSequence">
    /// CARD-2824: the last transcript record before the key. Only a turn end after it can be the answer to the key.
    /// </param>
    public static string Format(
        string interruptWritten, string? refinementDelivered, Guid requestId, long? afterSequence = null,
        long? promptSequence = null)
    {
        var delivered = string.IsNullOrEmpty(refinementDelivered) ? "-" : refinementDelivered;
        var after = afterSequence is null ? "" : $" after={afterSequence}";
        var prompt = promptSequence is null ? "" : $" prompt={promptSequence}";
        return $"{Prefix}interruptWritten={interruptWritten} refinementDelivered={delivered} requestId={requestId:N}{after}{prompt}]";
    }

    /// <summary>
    /// The record that the key of this stamp follows, when the key left or may have left. After every other outcome it
    /// certainly did not. A stamp of an older server has no such record.
    /// </summary>
    public static long? KeyAfter(string detail) =>
        TryRead(detail, out _, out var written, out _, out var after, out _)
        && written is ConditionalInputOutcomes.Written or KeyUnknown ? after : null;

    public static bool TryRead(
        string? detail, out Guid requestId, out string interruptWritten, out string? refinementDelivered) =>
        TryRead(detail, out requestId, out interruptWritten, out refinementDelivered, out _, out _);

    public static bool TryRead(
        string? detail, out Guid requestId, out string interruptWritten, out string? refinementDelivered,
        out long? after, out long? prompt)
    {
        requestId = default;
        interruptWritten = "";
        refinementDelivered = null;
        after = null;
        prompt = null;
        if (string.IsNullOrEmpty(detail) || !detail.StartsWith(Prefix, StringComparison.Ordinal))
            return false;
        var end = detail.IndexOf(']');
        if (end < 0)
            return false;

        string? written = null;
        string? delivered = null;
        string? id = null;
        foreach (var part in detail[Prefix.Length..end].Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0)
                continue;
            var value = part[(eq + 1)..];
            switch (part[..eq])
            {
                case "interruptWritten":
                    written = value;
                    break;
                case "refinementDelivered":
                    delivered = value;
                    break;
                case "requestId":
                    id = value;
                    break;
                case "after" when long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var sequence):
                    after = sequence;
                    break;
                case "prompt" when long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number):
                    prompt = number;
                    break;
            }
        }

        if (written is null || id is null || !Guid.TryParseExact(id, "N", out requestId))
            return false;
        interruptWritten = written;
        refinementDelivered = delivered is null or "-" ? null : delivered;
        return true;
    }
}
