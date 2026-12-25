using System.Linq.Expressions;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0650 S4 repair 3. The operator's way out of an expectation-watchdog composer hold, and the
/// audit trail both ends of it leave. A hold is the right default while an unconfirmed watchdog
/// prompt may still stand in the composer, but where the composer cannot be read the only release
/// evidence is a transcript record, and a submitted prompt whose record never arrives would hold
/// forever. The release is a human judgment ("I looked; the composer is clear"), so it takes a
/// reason, is recorded where the nudge itself is audited, and never types anything.
/// </summary>
public static class ExpectationHoldAudit
{
    public const string ReleasedMarkerPrefix = "[expectation-hold-released:";

    /// <summary>Attempt states considered by the composer gate, operator release and audit deletion guard.</summary>
    public static Expression<Func<ExpectationNudge, bool>> HoldingAttempt => n =>
        n.AttemptState == ExpectationAttemptState.Attempting
        || n.AttemptState == ExpectationAttemptState.Uncertain
        || n.AttemptState == ExpectationAttemptState.Unconfirmed;

    /// <summary>
    /// Shared candidate filter for the composer gate, operator release and audit deletion.
    /// A missing destination or an earlier generation has no current composer hold.
    /// The gate additionally considers transcript and screen evidence after this filter.
    /// </summary>
    public static List<ExpectationNudge> HoldingInCurrentGenerations(
        IEnumerable<ExpectationNudge> attempts, IReadOnlyDictionary<Guid, DateTime> generations) =>
        attempts.AsQueryable().Where(HoldingAttempt).AsEnumerable()
            .Where(n => n.DestinationSessionId is { } sessionId
                && generations.TryGetValue(sessionId, out var generation)
                && SessionGeneration.Equal(n.DestinationGeneration, generation))
            .ToList();

    public static string ReleaseRoute(Guid sessionId) => $"/api/sessions/{sessionId:D}/expectation-hold/release";

    /// <summary>The safe next action for a held session: named in the Check note, the audit card and every refusal.</summary>
    public static string ReleaseHint(Guid sessionId) =>
        "If the composer is clear (the prompt was submitted or removed), an operator can release the hold with "
        + $"POST {ReleaseRoute(sessionId)} with the operator token (X-Antiphon-Operator-Token) and a JSON body "
        + "{\"reason\": \"...\"}. The release is audited and types nothing.";

    public static string HoldNote(Guid nudgeId, Guid sessionId, ExpectationAttemptState state) =>
        $"[expectation-nudge:{nudgeId:D}] The prompt to session {sessionId:D} is {state} with no transcript record, "
        + "so ordinary input to that session is held while it may still stand in the composer. "
        + ReleaseHint(sessionId);

    public static string ReleasedNote(
        Guid nudgeId, Guid sessionId, DateTime generation, ExpectationAttemptState previous, string releasedBy, string reason) =>
        $"{ReleasedMarkerPrefix}{nudgeId:D}] Operator released the composer hold on session {sessionId:D} "
        + $"(generation {generation:O}, was {previous}). Released by {releasedBy}. Nothing was typed; the prompt is "
        + $"still unconfirmed and any operator page stays due. Reason: {reason}";

    /// <summary>The audit comment's author for a release: who released it, within the column's 200 characters.</summary>
    public static string ReleaseAuthor(string releasedBy)
    {
        var author = "operator:" + releasedBy;
        return author.Length <= 200 ? author : author[..200];
    }
}
