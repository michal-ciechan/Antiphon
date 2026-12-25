using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Review;

/// <summary>One dispute settled by <see cref="ReviewDisputes.SettleAsync"/>: the finding, what happened (<c>conceded</c>, <c>held</c>,
/// <c>escalated</c>) and why.</summary>
public sealed record ReviewDisputeOutcome(string Key, string Outcome, string Detail);

/// <summary>
/// GitHub #228: settles disputed findings (design section 6, "Dispute: adjudicator: concede, hold, or escalate to a gate"). A finding
/// is disputed when a person's reply reads as false positive or by design (thread sync, #64/#190) or a person responds Dispute; it
/// stays open and blocking until settled. An explicit, proven scope objection dismisses a non-blocker without a model call.
/// For other disputes <see cref="SettleAsync"/> asks the adjudicator through <see cref="ReviewDisputeSettings.Chain"/>:
/// <list type="bullet">
/// <item>concede: the finding is dismissed (FalsePositive, ByDesign, AcceptedRisk or OutOfScope) by a bot event that finding sync replies on and
/// resolves the thread with, and a <see cref="SignalKind"/> learn signal records the concession;</item>
/// <item>hold: the finding is open again, with a reply that says why and how a person may still accept it;</item>
/// <item>escalate: the finding stays disputed and is listed on the run's <c>DisputedFindings</c> gate, where a person upholds the
/// dispute, keeps the finding, or closes the item (<c>ReviewService.DecideAsync</c>).</item>
/// </list>
/// An answer below <see cref="ReviewDisputeSettings.Threshold"/>, no answer, a blocker or a bypass-category finding the adjudicator
/// would concede (a person clears a blocker, design 11.6; bypass categories are never conceded alone, design section 6) and a dispute
/// after <see cref="ReviewDisputeSettings.MaxHolds"/> holds all escalate. Every settlement
/// event carries a hidden <see cref="Marker"/>, so a dispute is settled once; a later dispute on the same finding is a new one.
/// </summary>
public static partial class ReviewDisputes
{
    /// <summary>The learn signal kind of a conceded dispute; it supersedes the reply's own <c>reply-intent</c> signal.</summary>
    public const string SignalKind = "dispute-conceded";

    /// <summary>The learn signal classifier of the adjudicator's concession.</summary>
    public const string Classifier = "adjudicator";

    public const string Conceded = "conceded";
    public const string Held = "held";
    public const string Escalated = "escalated";

    /// <summary>The PR author's accepted-risk reply settled it (<c>AuthorAcceptsRisk: accept</c>).</summary>
    public const string AuthorAccepted = "author-accepted";

    /// <summary>The PR author's accepted-risk reply is held for a person (<c>AuthorAcceptsRisk: hold</c>).</summary>
    public const string AuthorHeld = "author-held";

    /// <summary>A person upheld the dispute on the gate.</summary>
    public const string Upheld = "upheld";

    /// <summary>A person kept the finding on the gate.</summary>
    public const string Kept = "kept";

    /// <summary>A person closed the gate item with no change.</summary>
    public const string Closed = "closed";

    private const string MarkerPrefix = "<!-- antiphon:dispute:";

    /// <summary>The hidden tag a settlement event carries (an HTML comment: invisible on the code host).</summary>
    public static string Marker(string outcome) => $"{MarkerPrefix}{outcome} -->";

    private const int FindingsPerCall = 8;
    private const int BodyChars = 1500;
    private const int ThreadChars = 3000;

    public static readonly IReadOnlyList<DecisionOption> Verdicts =
    [
        new("concede", "The reply is right: the finding is wrong, the code is meant to be this way, the flagged location is outside the PR, or the risk is knowingly accepted and the reply's reason covers every case the finding names."),
        new("hold", "The reply does not answer the finding: the defect it describes can still happen."),
        new("escalate", "A person should decide: the reply rests on facts the state cannot check (deployments, consumers or data outside this pull request), and being wrong would be costly."),
    ];

    public static readonly IReadOnlyList<DecisionOption> Categories =
    [
        new("false_positive", "The finding is wrong: the problem it describes is not there."),
        new("by_design", "The code is meant to be this way."),
        new("accepted_risk", "The problem can happen, but the risk is knowingly accepted for a stated reason."),
        new("out_of_scope", "The reply disputes the scope and the PR diff says outside. The defect may still exist."),
    ];

    public static readonly IReadOnlyList<DecisionOption> HoldReasons =
    [
        new("defect_present", "The flagged code still does what the finding says, and the reply does not show otherwise."),
        new("risk_not_contained", "The reply's reason does not cover every case the finding names."),
        new("needs_owner", "Accepting this risk is not the author's call alone."),
        new("other", "None of these."),
    ];

    public static string VerdictName(int index) => $"dispute_{index + 1}_verdict";
    public static string CategoryName(int index) => $"dispute_{index + 1}_category";
    public static string HoldName(int index) => $"dispute_{index + 1}_hold";

    /// <summary>The finding's latest Dispute event: the reply or response that disputed it.</summary>
    public static ReviewFindingEvent? LatestDispute(ReviewFinding finding) =>
        finding.Events.Where(e => e.Action == ReviewFindingAction.Dispute).MaxBy(e => e.CreatedAt);

    // The store has no tie-breaker. A scope claim must hold for every dispute at the latest timestamp.
    private static bool LatestDisputesClaimOutside(ReviewFinding finding) =>
        LatestDispute(finding) is { } latest && finding.Events
            .Where(e => e.Action == ReviewFindingAction.Dispute && e.CreatedAt == latest.CreatedAt)
            .All(e => e.IntentSource == ReviewReplyIntents.ScopeClassifier || ReviewReplyIntents.ClaimsOutside(e.Text, finding.Key));

    // A dispute can arrive during the host reads. Its settlement must cover it on the next IsPending check.
    internal static DateTime SettlementTime(ReviewFinding finding, DateTime now) =>
        LatestDispute(finding) is { } latest && latest.CreatedAt > now ? latest.CreatedAt : now;

    /// <summary>True for a disputed finding with no settlement since its latest dispute.</summary>
    public static bool IsPending(ReviewFinding finding)
    {
        if (finding.Status != ReviewFindingStatus.Disputed)
            return false;
        var since = LatestDispute(finding)?.CreatedAt ?? DateTime.MinValue;
        return !finding.Events.Any(e => e.CreatedAt >= since && IsSettlement(e));
    }

    /// <summary>True for an event that settled a dispute (it carries a <see cref="Marker"/>).</summary>
    public static bool IsSettlement(ReviewFindingEvent evt) => evt.Text?.Contains(MarkerPrefix, StringComparison.Ordinal) == true;

    /// <summary>The holds the finding has had.</summary>
    public static int Holds(ReviewFinding finding) =>
        finding.Events.Count(e => e.Text?.Contains(Marker(Held), StringComparison.Ordinal) == true);

    /// <summary>
    /// The reason a concession records: the adjudicator's answer when given, else the dispute's own reading (false positive, else by
    /// design).
    /// </summary>
    public static ReviewReasonCategory CategoryOf(ReviewFinding finding, string? answered = null) => answered?.Trim().ToLowerInvariant() switch
    {
        "false_positive" => ReviewReasonCategory.FalsePositive,
        "by_design" => ReviewReasonCategory.ByDesign,
        "accepted_risk" => ReviewReasonCategory.AcceptedRisk,
        "out_of_scope" => ReviewReasonCategory.OutOfScope,
        _ => LatestDispute(finding)?.Intent == ReviewReplyIntent.FalsePositive ? ReviewReasonCategory.FalsePositive : ReviewReasonCategory.ByDesign,
    };

    /// <summary>
    /// GitHub #372: whether the PR's author may settle the dispute on <paramref name="finding"/> on the review page; null when it is not disputed.
    /// A Minor or Nit that the merge does not wait for, yes; with <c>AuthorAcceptsRisk: accept</c> any non-blocker, as their reply on the code host
    /// does; with <c>hold</c> none.
    /// </summary>
    public static bool? AuthorMaySettle(ReviewFinding finding, ReviewDisputeSettings settings) => finding.Status != ReviewFindingStatus.Disputed ? null
        : settings.AuthorMode() switch
        {
            ReviewDisputeSettings.Hold => false,
            ReviewDisputeSettings.Accept => finding.Severity != ReviewSeverity.Blocker,
            _ => finding.Severity is ReviewSeverity.Minor or ReviewSeverity.Nit && !finding.BypassesRoundBar,
        };

    /// <summary>True when <paramref name="login"/> is the PR's author (or the account that opened it).</summary>
    public static bool IsAuthor(ReviewRun run, string? login) =>
        !string.IsNullOrWhiteSpace(login) && run.Subject is { } subject
        && (string.Equals(subject.AuthorLogin, login, StringComparison.OrdinalIgnoreCase)
            || string.Equals(subject.OpenedByLogin, login, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// GitHub #228 item 2: <c>Review:Policy:Disputes:AuthorAcceptsRisk</c> for a reply thread sync has just recorded as a Dispute.
    /// It applies to the PR author's own reply read as by design or accepted risk, on a non-blocker: <c>accept</c> settles it like a
    /// resolved thread (Accepted), <c>hold</c> keeps it disputed for a person, <c>adjudicate</c> leaves it to
    /// <see cref="SettleAsync"/>. A blocker keeps the NotABlocker rule and always goes to the adjudicator. Returns true when it
    /// settled or held the finding.
    /// </summary>
    public static bool ApplyAuthorPolicy(ReviewRun run, ReviewFinding finding, ReviewFindingEvent dispute, ReviewDisputeSettings? settings, DateTime now,
        Action<ReviewFindingEvent> addEvent) =>
        IsAuthor(run, dispute.ActorLogin) && ApplyAuthorPolicyIfVerified(finding, dispute, settings, now, addEvent);

    internal static bool ApplyAuthorPolicyIfVerified(ReviewFinding finding, ReviewFindingEvent dispute,
        ReviewDisputeSettings? settings, DateTime now, Action<ReviewFindingEvent> addEvent)
    {
        if (dispute.FindingId != finding.Id || settings is null
            || dispute.Intent != ReviewReplyIntent.ByDesign || finding.Severity == ReviewSeverity.Blocker
            || finding.Status != ReviewFindingStatus.Disputed)
            return false;
        switch (settings.AuthorMode())
        {
            case ReviewDisputeSettings.Accept:
                finding.Status = ReviewFindingStatus.Accepted;
                finding.UpdatedAt = now;
                Add(finding, ReviewFindingAction.Reply,
                    $"Accepted as the author's call: {dispute.ActorLogin} says this is by design or an accepted risk, and this repository's "
                    + "policy (`Review:Policy:Disputes:AuthorAcceptsRisk: accept`) settles that like a resolved thread.",
                    AuthorAccepted, reply: true, now, addEvent);
                return true;
            case ReviewDisputeSettings.Hold:
                Add(finding, ReviewFindingAction.Reply,
                    "Kept as disputed: this repository's policy (`Review:Policy:Disputes:AuthorAcceptsRisk: hold`) leaves an accepted risk to a "
                    + $"person. {HowToAccept(finding)}",
                    AuthorHeld, reply: true, now, addEvent);
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Settles every pending dispute among <paramref name="findings"/> (see the class summary). <paramref name="gate"/> is the run's
    /// open <c>DisputedFindings</c> gate, or null; a first escalation opens one through <paramref name="addGate"/>. Events go to the
    /// finding's events and <paramref name="addEvent"/>; a concession's learn signal to <paramref name="addSignal"/>.
    /// </summary>
    public static async Task<IReadOnlyList<ReviewDisputeOutcome>> SettleAsync(ReviewRun run, IReadOnlyList<ReviewFinding> findings,
        ReviewDisputeSettings settings, DecisionChain? decisions, DateTime now, ReviewGate? gate, Action<ReviewGate> addGate,
        Action<ReviewFindingEvent> addEvent, Action<ReviewLearnSignal> addSignal, string? runLink, CancellationToken ct,
        IReadOnlyCollection<string>? bypassCategories = null,
        Func<ReviewFinding, CancellationToken, Task<bool?>>? inDiffAsync = null,
        Func<CancellationToken, Task<IReadOnlyDictionary<string, ReviewVerification>>>? loadVerificationAsync = null)
    {
        var outcomes = new List<ReviewDisputeOutcome>();
        if (!settings.Enabled)
            return outcomes;
        var pending = findings.Where(IsPending).OrderBy(f => f.CreatedAt).ToList();
        if (pending.Count == 0)
            return outcomes;

        var ask = new List<ReviewFinding>();
        var membership = new Dictionary<Guid, bool?>();
        foreach (var finding in pending)
        {
            var claim = LatestDisputesClaimOutside(finding);
            var holds = Holds(finding);
            var exhausted = holds >= Math.Max(0, settings.MaxHolds);
            if ((claim || !exhausted && decisions is not null) && inDiffAsync is not null && !ReviewThreadSync.IsExternal(finding))
                membership[finding.Id] = await inDiffAsync(finding, ct);

            if (claim && membership.GetValueOrDefault(finding.Id) is false)
            {
                if (finding.Severity == ReviewSeverity.Blocker)
                    Escalate(finding, "the flagged location is outside the PR, but a blocker is cleared by a person (design 11.6)");
                else
                    Concede(finding, ReviewReasonCategory.OutOfScope, "verified against the reviewed PR diff", null);
            }
            else if (exhausted)
                Escalate(finding, $"it was disputed again after {holds} hold{(holds == 1 ? "" : "s")}");
            else if (decisions is null)
                Escalate(finding, "no dispute adjudicator is configured");
            else
                ask.Add(finding);
        }

        var verification = ask.Count > 0 && loadVerificationAsync is not null ? await loadVerificationAsync(ct) : null;
        for (var start = 0; start < ask.Count; start += FindingsPerCall)
        {
            var batch = ask.Skip(start).Take(FindingsPerCall).ToList();
            DecisionChainResult? decided = null;
            string? failure = null;
            try
            {
                var state = State(run, batch, membership, verification);
                decided = await decisions!.DecideAsync(settings.Chain, new DecisionRequest(state, Questions(batch)), ct);
            }
            catch (DecisionChainException ex)
            {
                failure = ex.Message;
            }

            for (var i = 0; i < batch.Count; i++)
            {
                var finding = batch[i];
                if (decided is null)
                {
                    Escalate(finding, $"the adjudicator could not answer ({Clip(failure ?? "no answer", 200)})");
                    continue;
                }

                var value = decided.Answers.TryGetValue(VerdictName(i), out var verdict) && !verdict.Refused
                    ? verdict.Value?.Trim().ToLowerInvariant() : null;
                if (verdict is null || value is not ("concede" or "hold" or "escalate"))
                {
                    Escalate(finding, "the adjudicator gave no answer");
                    continue;
                }

                var p = verdict.Confidence ?? 0;
                var by = $"Antiphon's dispute adjudicator, p={p:0.00}";
                if (value == "escalate")
                {
                    Escalate(finding, $"the adjudicator asks a person to decide ({by})");
                    continue;
                }

                if (p < settings.Threshold)
                {
                    Escalate(finding, $"the adjudicator leaned to {(value == "concede" ? "conceding" : "holding")} at p={p:0.00}, below the {settings.Threshold:0.00} bar");
                    continue;
                }

                if (value == "concede")
                {
                    var category = CategoryOf(finding, Answer(decided, CategoryName(i)));
                    if (category == ReviewReasonCategory.OutOfScope && membership.GetValueOrDefault(finding.Id) is not false)
                    {
                        Escalate(finding, "the PR diff does not establish that the flagged location is outside this change");
                        continue;
                    }
                    if (finding.Severity == ReviewSeverity.Blocker)
                    {
                        Escalate(finding, $"the adjudicator would concede it ({CategoryText(category)}), but a blocker is cleared by a person (design 11.6)");
                        continue;
                    }

                    // Design section 6: a bypass category (security, data loss by default) is never conceded by the adjudicator alone.
                    if (finding.Flags.FirstOrDefault(f => bypassCategories?.Contains(f, StringComparer.OrdinalIgnoreCase) == true) is { } bypass)
                    {
                        Escalate(finding, $"the adjudicator would concede it ({CategoryText(category)}), but a {bypass} finding is not conceded without a person");
                        continue;
                    }

                    Concede(finding, category, by, verdict);
                    continue;
                }

                Hold(finding, Answer(decided, HoldName(i)), by);
            }
        }

        return outcomes;

        void Concede(ReviewFinding finding, ReviewReasonCategory category, string by, DecisionAnswer? verdict)
        {
            var dispute = LatestDispute(finding);
            var at = SettlementTime(finding, now);
            finding.Status = ReviewFindingStatus.Dismissed;
            finding.UpdatedAt = at;
            var text = category == ReviewReasonCategory.OutOfScope
                ? $"Conceded: {ReviewDisputeScope.Location(finding)} is outside this PR's change ({by}). The defect may still exist."
                : $"Conceded: the dispute stands ({CategoryText(category)}), so this finding is dismissed ({by}).";
            var evt = Add(finding, ReviewFindingAction.Dismiss, text, Conceded, reply: true, at, addEvent);
            evt.ReasonCategory = category;
            evt.Scope = ReviewDismissScope.Instance;
            addSignal(new ReviewLearnSignal
            {
                Id = Guid.NewGuid(),
                Kind = SignalKind,
                RunId = run.Id,
                FindingId = finding.Id,
                // The dispute's own event: the concession supersedes the reply's classification signal instead of counting twice.
                FindingEventId = dispute?.Id ?? evt.Id,
                FindingKey = finding.Key,
                Repo = run.Subject?.Repo ?? "",
                PrNumber = run.Subject?.PrNumber,
                CheckId = finding.CheckId,
                Outcome = category switch
                {
                    ReviewReasonCategory.FalsePositive => ReviewReplyIntent.FalsePositive,
                    ReviewReasonCategory.OutOfScope => ReviewReplyIntent.Other,
                    _ => ReviewReplyIntent.ByDesign,
                },
                Confidence = verdict?.Confidence,
                SourceUrl = finding.ExternalThreadUrl,
                SourceCommentId = dispute?.ImportedCommentId,
                ActorLogin = dispute?.ActorLogin ?? ReviewWalk.BotLogin,
                Classifier = verdict is null ? "pr-diff" : Classifier,
                Chain = verdict is null ? null : settings.Chain,
                Provider = verdict?.ServedBy?.Provider,
                Model = verdict?.ServedBy?.ResolvedModel,
                CreatedAt = at,
            });
            outcomes.Add(new(finding.Key, Conceded, CategoryText(category)));
        }

        void Hold(ReviewFinding finding, string? reason, string by)
        {
            finding.Status = ReviewFindingStatus.Open;
            finding.UpdatedAt = now;
            var why = HoldText(reason);
            Add(finding, ReviewFindingAction.Reply, $"Kept open: {why} ({by}). {HowToAccept(finding)}", Held, reply: true, now, addEvent);
            outcomes.Add(new(finding.Key, Held, why));
        }

        void Escalate(ReviewFinding finding, string why)
        {
            gate ??= OpenGate(run, now, addGate);
            ListOnGate(gate, finding, why);
            var link = runLink is null ? "" : $" ({runLink})";
            Add(finding, ReviewFindingAction.Reply,
                $"Escalated: {why}, so a person settles this dispute on the review's disputed findings gate{link}.",
                Escalated, reply: true, SettlementTime(finding, now), addEvent);
            outcomes.Add(new(finding.Key, Escalated, why));
        }
    }

    /// <summary>All listed keys for validation and reconciliation, or just those still awaiting a decision.</summary>
    public static IReadOnlyList<string> GateFindingKeys(ReviewGate gate, bool unsettledOnly = false) =>
        ReviewGateReasons.Read(gate.ReasonDetailsJson, gate.Reasons)
            .Where(r => r.Kind == ReviewGateReasons.DisputedFinding && r.FindingKey is not null && (!unsettledOnly || r.Settled is null))
            .Select(r => r.FindingKey!).Distinct().ToList();

    // Keep references before the checker changes these tracked rows. Only exits from Disputed settle an escalation.
    internal static ReviewFinding[] DisputedInputs(IEnumerable<ReviewFinding> findings) =>
        findings.Where(f => f.Status == ReviewFindingStatus.Disputed).ToArray();

    internal static Task ReconcileCheckedAsync(ReviewWalk walk, ReviewFinding[] disputed, CancellationToken ct) =>
        ReconcileCheckedAsync(walk.Run, disputed, () => walk.Services.GetRequiredService<IReviewServiceStore>(), ct);

    internal static async Task ReconcileCheckedAsync(ReviewRun run, ReviewFinding[] disputed, Func<IReviewServiceStore> store, CancellationToken ct)
    {
        var exits = disputed.Where(f => f.Status != ReviewFindingStatus.Disputed).ToDictionary(f => f.Key, StringComparer.Ordinal);
        if (exits.Count == 0)
            return;

        // A gate added by this sync isn't visible to a database query until the caller saves.
        var gate = run.Gates.FirstOrDefault(g => g.Kind == ReviewGateKind.DisputedFindings && g.Status != ReviewQueueItemStatus.Done)
            ?? await store().OpenDisputedFindingsGateTrackedAsync(run.Id, ct);
        if (gate is not null)
            Reconcile(gate, exits.Values.Max(f => f.UpdatedAt), Closure.OnChange, key => exits.TryGetValue(key, out var finding)
                ? new Settlement(finding.Status.ToString().ToLowerInvariant(), ReviewWalk.BotLogin, finding.UpdatedAt)
                : null);
    }

    /// <summary>The reason a DisputedFindings gate closes with when nothing listed on it is left to decide.</summary>
    public const string SupersededReason = "superseded: every disputed finding on it was settled";

    /// <summary>
    /// GitHub #336: brings an open DisputedFindings gate up to date with its findings. Each listed finding that is no longer
    /// <c>Disputed</c> (dismissed, accepted or reopened from its page, its thread resolved, fixed, a command, the author policy) is
    /// marked settled on the gate: the status it moved to, who moved it and when. Once every listed finding is settled the gate closes
    /// as superseded. <paramref name="findings"/> must hold every finding the gate lists: one it does not hold is read as removed.
    /// Returns true when the gate changed. A finding escalated again is listed afresh, unsettled (<see cref="ListOnGate"/>).
    /// <paramref name="close"/> false only marks (the gate is being decided).
    /// </summary>
    public static bool Reconcile(ReviewGate gate, IReadOnlyList<ReviewFinding> findings, DateTime now, bool close = true)
    {
        var byKey = findings.ToDictionary(f => f.Key, StringComparer.Ordinal);
        return Reconcile(gate, now, close ? Closure.WhenSettled : Closure.None, key =>
        {
            if (!byKey.TryGetValue(key, out var finding))
                return new Settlement("removed", null, now);
            if (finding.Status == ReviewFindingStatus.Disputed)
                return null;
            var settler = Settler(finding);
            return new Settlement(finding.Status.ToString().ToLowerInvariant(), settler?.ActorLogin, settler?.CreatedAt ?? now);
        });
    }

    private sealed record Settlement(string Status, string? By, DateTime At);
    private enum Closure { None, OnChange, WhenSettled }

    private static bool Reconcile(ReviewGate gate, DateTime now, Closure closure, Func<string, Settlement?> settlement)
    {
        if (gate.Kind != ReviewGateKind.DisputedFindings || gate.Status == ReviewQueueItemStatus.Done)
            return false;
        var details = ReviewGateReasons.Read(gate.ReasonDetailsJson, gate.Reasons).ToList();
        var changed = false;
        for (var i = 0; i < details.Count; i++)
        {
            var reason = details[i];
            if (reason.Kind != ReviewGateReasons.DisputedFinding || reason.FindingKey is not { } key || reason.Settled is not null)
                continue;
            if (settlement(key) is not { } result)
                continue;
            details[i] = reason with { Settled = result.Status, SettledBy = result.By, SettledAt = result.At };
            changed = true;
        }

        // A filtered check has no authority over a gate when none of its waiting reasons changed.
        if (!changed && closure == Closure.OnChange)
            return false;
        var listed = details.Where(r => r.Kind == ReviewGateReasons.DisputedFinding && r.FindingKey is not null).ToList();
        if (closure != Closure.None && listed.Count > 0 && listed.All(r => r.Settled is not null))
        {
            gate.Status = ReviewQueueItemStatus.Done;
            gate.DecidedAt = now;
            gate.Reasons = [.. gate.Reasons, SupersededReason];
            details.Add(new ReviewGateReason(ReviewGateReasons.Text, SupersededReason));
            changed = true;
        }

        if (changed)
            gate.ReasonDetailsJson = ReviewGateReasons.Serialize(details);
        return changed;
    }

    /// <summary>
    /// GitHub #336: records the decision a person took on the gate for one listed finding (<see cref="Upheld"/>, <see cref="Kept"/> or
    /// <see cref="Closed"/>) on its reason. The caller saves.
    /// </summary>
    public static void MarkDecided(ReviewGate gate, string key, string outcome, string by, DateTime now)
    {
        var details = ReviewGateReasons.Read(gate.ReasonDetailsJson, gate.Reasons)
            .Select(r => r.Kind == ReviewGateReasons.DisputedFinding && r.FindingKey == key && r.Settled is null
                ? r with { Settled = outcome, SettledBy = by, SettledAt = now }
                : r)
            .ToList();
        gate.ReasonDetailsJson = ReviewGateReasons.Serialize(details);
    }

    /// <summary>
    /// The event that moved a finding out of <c>Disputed</c>: the latest since its latest dispute that changes a status (a response,
    /// a thread resolved or reopened, a settlement), else the latest since the dispute; null when there is none.
    /// </summary>
    internal static ReviewFindingEvent? Settler(ReviewFinding finding)
    {
        var dispute = LatestDispute(finding);
        var since = dispute?.CreatedAt ?? DateTime.MinValue;
        var after = finding.Events.Where(e => e != dispute && e.CreatedAt >= since).OrderBy(e => e.CreatedAt).ToList();
        return after.LastOrDefault(e => e.Action is ReviewFindingAction.Dismiss or ReviewFindingAction.NotABlocker or ReviewFindingAction.Fixed
                   or ReviewFindingAction.WillFix or ReviewFindingAction.Defer
                   || ReviewThreadSync.IsStateEvent(e) || IsSettlement(e))
            ?? after.LastOrDefault();
    }

    /// <summary>What a person can still do to accept the finding: worded for a blocker or a non-blocker.</summary>
    public static string HowToAccept(ReviewFinding finding) => finding.Severity == ReviewSeverity.Blocker
        ? $"A blocker stays open until a round verifies a fix, or a reviewer clears it (`/antiphon accept {finding.Key} <reason>` from a collaborator, or NotABlocker in Antiphon)."
        : $"If the risk is accepted, resolve this thread, comment `/antiphon accept {finding.Key} <reason>`, or dismiss the finding in Antiphon.";

    public static string CategoryText(ReviewReasonCategory category) => category switch
    {
        ReviewReasonCategory.FalsePositive => "the finding is wrong",
        ReviewReasonCategory.AcceptedRisk => "the risk is knowingly accepted",
        ReviewReasonCategory.OutOfScope => "the flagged code is outside this PR's change",
        _ => "the code is meant to be this way",
    };

    public static string HoldText(string? reason) => reason?.Trim().ToLowerInvariant() switch
    {
        "risk_not_contained" => "the reply's reason does not cover every case this finding names",
        "needs_owner" => "accepting this risk is not the author's call alone",
        "defect_present" => "the flagged code still does what this finding says, and the reply does not show otherwise",
        _ => "the reply does not settle this finding",
    };

    private static ReviewGate OpenGate(ReviewRun run, DateTime now, Action<ReviewGate> addGate)
    {
        var gate = new ReviewGate
        {
            Id = Guid.NewGuid(),
            RunId = run.Id,
            Kind = ReviewGateKind.DisputedFindings,
            Iteration = run.Iterations.Select(i => i.Iteration).DefaultIfEmpty(1).Max(),
            Status = ReviewQueueItemStatus.Unassigned,
            TeamKey = run.Subject.OwnerTeams.FirstOrDefault(),
            OpenedAt = now,
            Reasons = [],
        };
        addGate(gate);
        return gate;
    }

    private static void ListOnGate(ReviewGate gate, ReviewFinding finding, string why)
    {
        var dispute = LatestDispute(finding);
        var said = dispute?.Text is { } text ? FirstLine(StripMarkers(text)) : null;
        var reason = Clip($"{finding.Key} ({finding.Severity.ToString().ToLowerInvariant()}{(finding.CheckId is { } id ? $", {id}" : "")}): disputed by "
            + $"{dispute?.ActorLogin ?? "a person"}{(said is null ? "" : $": \"{Clip(said, 200)}\"")}; {why}", 1000);
        var details = ReviewGateReasons.Read(gate.ReasonDetailsJson, gate.Reasons).Where(r => r.FindingKey != finding.Key).ToList();
        details.Add(new ReviewGateReason(ReviewGateReasons.DisputedFinding, reason, finding.CheckId, finding.Title, finding.Severity.ToString(), finding.Key));
        gate.Reasons = details.Select(r => r.Text).ToList();
        gate.ReasonDetailsJson = ReviewGateReasons.Serialize(details);
    }

    /// <summary>A settlement event, always added (a repeat hold is a new settlement, not a duplicate reply).</summary>
    private static ReviewFindingEvent Add(ReviewFinding finding, ReviewFindingAction action, string text, string outcome, bool reply, DateTime now,
        Action<ReviewFindingEvent> addEvent)
    {
        var evt = new ReviewFindingEvent
        {
            Id = Guid.NewGuid(),
            FindingId = finding.Id,
            Action = action,
            ActorLogin = ReviewWalk.BotLogin,
            ActorDisplayName = "Antiphon",
            Text = $"{text}\n\n{Marker(outcome)}",
            SyncState = reply && finding.ExternalCommentId is not null ? ReviewSyncState.Pending : ReviewSyncState.NotApplicable,
            CreatedAt = now,
        };
        finding.Events.Add(evt);
        if (evt.SyncState == ReviewSyncState.Pending)
            finding.SyncState = ReviewSyncState.Pending;
        addEvent(evt);
        return evt;
    }

    private static string? Answer(DecisionChainResult decided, string name) =>
        decided.Answers.TryGetValue(name, out var answer) && !answer.Refused ? answer.Value : null;

    private static string State(ReviewRun run, IReadOnlyList<ReviewFinding> findings, IReadOnlyDictionary<Guid, bool?> membership,
        IReadOnlyDictionary<string, ReviewVerification>? verification)
    {
        var text = new StringBuilder();
        text.Append($"Pull request {run.Subject.Repo}#{run.Subject.PrNumber}: {run.Subject.Title}. Its author is {run.Subject.AuthorLogin}.\n");
        text.Append("Each finding below was raised by Antiphon's code review, and a person disputed it. Settle each dispute from the finding, ")
            .Append("its flagged code and the thread. The author knows the system better than the reviewer did, but an author's claim about ")
            .Append("code or deployments outside this pull request is a claim, not evidence.\n");
        for (var i = 0; i < findings.Count; i++)
        {
            var f = findings[i];
            text.Append($"\n## Finding {i + 1}: {f.Key} ({f.Severity.ToString().ToLowerInvariant()}{(f.CheckId is { } id ? $", check {id}" : "")})\n");
            var scope = membership.GetValueOrDefault(f.Id) switch { true => "inside", false => "outside", null => "unknown" };
            var assessment = verification?.GetValueOrDefault(f.Key);
            var worth = (assessment?.Worth ?? f.VerifierWorth)?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
            var reason = string.IsNullOrWhiteSpace(assessment?.WorthReason) ? "unknown" : Clip(assessment.WorthReason, 300);
            text.Append($"At {ReviewDisputeScope.Location(f)}\nPR diff: {scope}\nWorth: {worth}\nWorth reason: {reason}\n");
            text.Append($"Title: {f.Title}\n");
            text.Append($"Body: {Clip(f.Body, BodyChars)}\n");
            if (!string.IsNullOrWhiteSpace(f.Anchor))
                text.Append($"Flagged code: `{Clip(f.Anchor.Trim(), 300)}`\n");
            text.Append("Thread:\n");
            var thread = new StringBuilder();
            var dispute = LatestDispute(f);
            foreach (var e in f.Events.Where(e => !string.IsNullOrWhiteSpace(e.Text)).OrderBy(e => e.CreatedAt))
            {
                var who = e.ActorLogin == ReviewWalk.BotLogin ? "Antiphon" : e.ActorLogin;
                var tag = e.Action != ReviewFindingAction.Dispute ? ""
                    : e.CreatedAt == dispute?.CreatedAt ? " (the dispute)" : " (an earlier dispute)";
                // GitHub #386: "fixed in abc1234" alone does not say that the commit only exempts the file.
                var note = e.Action == ReviewFindingAction.Dispute && e.IntentPick == ReviewReplyIntent.Fixed && e.IntentNote is { } n ? $" [checked: {n}]" : "";
                thread.Append($"- {who}{tag}: {Clip(StripMarkers(e.Text!), 1200)}{note}\n");
            }
            text.Append(Clip(thread.ToString(), ThreadChars)).Append('\n');
        }

        return text.ToString();
    }

    private static List<DecisionQuestion> Questions(IReadOnlyList<ReviewFinding> findings)
    {
        var questions = new List<DecisionQuestion>();
        for (var i = 0; i < findings.Count; i++)
        {
            var n = i + 1;
            questions.Add(new DecisionQuestion(VerdictName(i), DecisionQuestionKind.Choice,
                $"Settle the dispute on finding {n}: concede, hold, or escalate to a person.", Verdicts));
            questions.Add(new DecisionQuestion(CategoryName(i), DecisionQuestionKind.Choice,
                $"If the dispute on finding {n} is conceded, which reason holds?", Categories));
            questions.Add(new DecisionQuestion(HoldName(i), DecisionQuestionKind.Choice,
                $"If finding {n} is held, why?", HoldReasons));
        }

        return questions;
    }

    [GeneratedRegex(@"<!--.*?-->|\(code host comment [^)]*\)", RegexOptions.Singleline)]
    private static partial Regex Hidden();

    private static string StripMarkers(string text) => Hidden().Replace(text, "").Trim();

    private static string FirstLine(string text)
    {
        var line = text.Trim().Split('\n', 2)[0].Trim();
        return line.Length == 0 ? text.Trim() : line;
    }

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max] + "...";
}
