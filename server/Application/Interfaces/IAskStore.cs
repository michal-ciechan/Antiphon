using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>GitHub #183: an open review gate with no ask yet, with what the ask's title, body and recipients need.</summary>
public sealed record AskGateCandidate(
    Guid GateId,
    Guid RunId,
    ReviewGateKind Kind,
    string? NodeId,
    IReadOnlyList<string> Reasons,
    string? AssigneeLogin,
    string? TeamKey,
    DateTime OpenedAt,
    string? StartedBy,
    string Repo,
    int? PrNumber,
    string Title,
    string AuthorLogin,
    string? Url,
    IReadOnlyList<string> OwnerUsers,
    IReadOnlyList<string> OwnerTeams);

/// <summary>GitHub #183: an open gate ask whose gate was decided (or superseded) without the ask.</summary>
public sealed record AskGateSettled(Guid AskId, ReviewGateDecision? Decision, string? DecidedBy);

/// <summary>
/// GitHub #183 phase 3: a posted, open finding with no ask yet, with what its ask needs. <see cref="RoundHasAsk"/>: another finding of
/// the same run and round already has one (that round was sent and throttled, so this one stays in its digest line).
/// </summary>
public sealed record AskFindingCandidate(
    Guid FindingId,
    Guid RunId,
    int Round,
    string Key,
    string? CheckId,
    ReviewSeverity Severity,
    string Title,
    string Body,
    string FilePath,
    int? LineStart,
    string? ThreadUrl,
    string Repo,
    int? PrNumber,
    string PrTitle,
    string AuthorLogin,
    DateTime CreatedAt,
    bool RoundHasAsk);

/// <summary>
/// GitHub #183 phase 3: an open finding ask whose finding was settled another way (a PR thread reply, the fix check, a dismissal), or
/// whose review was closed or merged. <see cref="LastActor"/> made the finding's latest response.
/// </summary>
public sealed record AskFindingSettled(Guid AskId, ReviewFindingStatus Status, ReviewRunStatus RunStatus, string? LastActor);

/// <summary>
/// GitHub #183: where asks, their recipients and threads are kept. State changes go through tracked saves (never bulk updates),
/// so the save interceptors raise the <c>ask.*</c> outbox events and the #185 ask triggers.
/// </summary>
public interface IAskStore
{
    /// <summary>The ask with its recipients and thread; tracked when it is about to change.</summary>
    Task<Ask?> FindAsync(Guid id, bool tracked, CancellationToken ct);

    Task<Ask?> FindByDedupeKeyAsync(string dedupeKey, CancellationToken ct);

    /// <summary>Adds the ask; false (nothing written) when an ask with its dedupe key exists.</summary>
    Task<bool> TryAddAsync(Ask ask, CancellationToken ct);

    /// <summary>Saves the tracked ask; false when another writer changed it first (its version moved). The tracker is cleared.</summary>
    Task<bool> TrySaveAsync(CancellationToken ct);

    /// <summary>Appends an audit line (a refusal) without changing the ask's version.</summary>
    Task AppendAsync(Guid askId, AskThreadEntry entry, CancellationToken ct);

    /// <summary>The asks <paramref name="login"/> is a recipient of, newest first, without their threads.</summary>
    Task<IReadOnlyList<Ask>> ListForRecipientAsync(string login, IReadOnlyCollection<AskState>? states, int limit, CancellationToken ct);

    Task<IReadOnlyList<AskGateCandidate>> ListOpenGatesWithoutAskAsync(int limit, CancellationToken ct);

    Task<IReadOnlyList<AskGateSettled>> ListSettledGateAsksAsync(int limit, CancellationToken ct);

    /// <summary>Open asks past their expiry, their deferral or their next escalation step (<see cref="Ask.NextDueAt"/>).</summary>
    Task<IReadOnlyList<Guid>> ListDueAsync(DateTime now, int limit, CancellationToken ct);

    /// <summary>Asks with a prompt still waiting for its agent.</summary>
    Task<IReadOnlyList<Guid>> ListWithPendingPromptsAsync(int limit, CancellationToken ct);

    /// <summary>
    /// GitHub #183 phase 3: posted, open findings Antiphon raised (not imported from other reviewers) at or above
    /// <paramref name="minSeverity"/>, created since <paramref name="since"/>, on real (not dry) runs that are not closed or merged,
    /// with no ask yet. Newest first.
    /// </summary>
    Task<IReadOnlyList<AskFindingCandidate>> ListFindingsWithoutAskAsync(ReviewSeverity minSeverity, DateTime since, int limit, CancellationToken ct);

    Task<IReadOnlyList<AskFindingSettled>> ListSettledFindingAsksAsync(int limit, CancellationToken ct);

    /// <summary>GitHub #183 phase 3: the person's preferences; null when they never set any (the defaults).</summary>
    Task<AskPreference?> FindPreferenceAsync(string login, CancellationToken ct);

    Task SavePreferenceAsync(AskPreference preference, CancellationToken ct);

    /// <summary>GitHub #183 phase 4: the stored preferences of these logins (keyed lower-case); a login with none is absent.</summary>
    Task<IReadOnlyList<AskPreference>> ListPreferencesAsync(IReadOnlyCollection<string> logins, CancellationToken ct);

    /// <summary>Of these logins, the ones that opted out of finding asks.</summary>
    Task<IReadOnlyList<string>> ListFindingOptOutsAsync(IReadOnlyCollection<string> logins, CancellationToken ct);
}
