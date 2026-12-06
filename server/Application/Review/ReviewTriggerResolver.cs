using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

public static class ReviewTriggerResolver
{
    private static readonly ReviewRuleOrigin DefaultsOrigin = new(ReviewTriggerScope.Instance, "default", "default");
    private static readonly ReviewTriggerRuleSettings Defaults = new()
    {
        Start = ReviewStartMode.Auto, Updates = ReviewUpdateMode.Auto, UpdateDebounceSeconds = 120,
        IncludeDrafts = false, BaseBranches = [], SkipLabels = [ReviewPollingRepo.DefaultSkipLabel],
        OptInLabel = "antiphon:review", IncludePaths = [], ExcludePaths = [], PathMatch = "any",
        BaseMoved = ReviewBaseMovedMode.Auto, AllowSkipLabel = true, CommandsOnUnenrolledRepos = true,
    };

    private static bool SameValue<T>(T first, T second) =>
        first is IReadOnlyList<string> a && second is IReadOnlyList<string> b
            ? a.SequenceEqual(b, StringComparer.OrdinalIgnoreCase)
            : EqualityComparer<T>.Default.Equals(first, second);

    public static ReviewTriggerOutcome Decide(bool enrolled, ReviewTrackedState tracked, ReviewTriggerFacts facts,
        ReviewTriggerEvent trigger, IEnumerable<ReviewTriggerRule> rules, bool? passesPaths = null, IReadOnlyList<ReviewTriggerOverride>? overrides = null)
    {
        var ordered = rules.Where(r => !r.Deleted && (enrolled || tracked != ReviewTrackedState.None || r.Origin.Source != "repo-file"))
            .OrderBy(r => r.Origin.Scope)
            .ThenBy(r => r.IsLayerTeam).ThenBy(r => r.Origin.Key, StringComparer.Ordinal)
            .ThenBy(r => r.Origin.Source switch { "repo-file" => 2, "database" => 1, _ => 0 }).ToArray();
        var locks = new Dictionary<string, ReviewRuleOrigin>();
        var conflicts = new List<ReviewTriggerConflict>();
        var blocked = new List<ReviewTriggerBlockedField>();
        var provenance = new Dictionary<string, ReviewRuleOrigin>();
        var effective = new ReviewTriggerRuleSettings();
        foreach (var rule in ordered.Prepend(new ReviewTriggerRule(Guid.Empty, DefaultsOrigin, Defaults)))
        {
            var s = rule.Settings;
            var alias = string.IsNullOrWhiteSpace(s.RequireLabel) ? null : s.RequireLabel.Trim();
            effective = new ReviewTriggerRuleSettings
            {
                Start = Pick(alias is null ? s.Start : ReviewStartMode.Label, effective.Start, "start"),
                Updates = Pick(s.Updates, effective.Updates, "updates"),
                UpdateDebounceSeconds = Pick(s.UpdateDebounceSeconds, effective.UpdateDebounceSeconds, "updateDebounceSeconds"),
                IncludeDrafts = Pick(s.IncludeDrafts, effective.IncludeDrafts, "includeDrafts"),
                BaseBranches = Pick(s.BaseBranches, effective.BaseBranches, "baseBranches"),
                SkipLabels = Pick(s.SkipLabels, effective.SkipLabels, "skipLabels"),
                OptInLabel = Pick(alias ?? s.OptInLabel, effective.OptInLabel, "optInLabel"),
                IncludePaths = Pick(s.IncludePaths, effective.IncludePaths, "includePaths"),
                ExcludePaths = Pick(s.ExcludePaths, effective.ExcludePaths, "excludePaths"),
                PathMatch = Pick(s.PathMatch, effective.PathMatch, "pathMatch"),
                BaseMoved = Pick(s.BaseMoved, effective.BaseMoved, "baseMoved"),
                AllowSkipLabel = Pick(s.AllowSkipLabel, effective.AllowSkipLabel, "allowSkipLabel"),
                CommandsOnUnenrolledRepos = Pick(rule.Origin.Scope == ReviewTriggerScope.Instance ? s.CommandsOnUnenrolledRepos : null,
                    effective.CommandsOnUnenrolledRepos, "commandsOnUnenrolledRepos"),
            };

            T Pick<T>(T candidate, T previous, string field)
            {
                if (candidate is null)
                    return previous;
                var locked = locks.GetValueOrDefault(field);
                if (provenance.GetValueOrDefault(field) is { Scope: ReviewTriggerScope.Team } prior
                    && rule.Origin.Scope == ReviewTriggerScope.Team && prior.Key != rule.Origin.Key
                    && !SameValue(candidate, previous))
                    conflicts.Add(new(field, prior.Key, rule.Origin.Key, rule.Origin.Key));
                if (locked is not null && (locked.Scope != rule.Origin.Scope || rule.Origin.Source == "repo-file") &&
                    (rule.Origin.Scope != ReviewTriggerScope.User || string.IsNullOrWhiteSpace(rule.Settings.Reason)))
                {
                    blocked.Add(new(field, locked, rule.Origin));
                    return previous;
                }
                if (locked?.Scope == rule.Origin.Scope)
                    locks.Remove(field);
                if (rule.Origin.Scope < ReviewTriggerScope.User && rule.Origin.Source != "repo-file" && rule.Settings.LockedFields?.Contains(field) == true)
                    locks[field] = rule.Origin;
                provenance[field] = rule.Origin;
                return candidate;
            }
        }

        var active = overrides?.Where(item => item.RemovedAt is null).ToArray() ?? [];
        var skipped = active.LastOrDefault(item => item.Pr is not null && item.Fields.Contains("allowSkipLabel"));
        var paused = active.LastOrDefault(item => item.Pr is not null && item.Fields.Contains("updates"));
        if (paused is not null)
            effective = effective with { Updates = ReviewUpdateMode.Off };
        var needsSkipReason = effective.AllowSkipLabel == false && locks.ContainsKey("allowSkipLabel")
            && facts.Labels.Contains(ReviewPollingRepo.DefaultSkipLabel, StringComparer.OrdinalIgnoreCase) && skipped is null;
        if (needsSkipReason)
            blocked.Add(new("allowSkipLabel", locks["allowSkipLabel"], null));

        ReviewTriggerOutcome Outcome(ReviewTriggerResult result, string reason, string? field = null)
        {
            var origin = field is null ? null : provenance[field];
            if (origin is not null)
                reason += $" ({origin.Scope.ToString().ToLowerInvariant()} {origin.DisplayName ?? origin.Key})";
            return new(result, reason, origin, effective, provenance, ordered, Locks: locks,
                Conflicts: conflicts, Blocked: blocked, Overrides: overrides, NeedsSkipReason: needsSkipReason);
        }

        var command = trigger is ReviewTriggerEvent.Review or ReviewTriggerEvent.Recheck;
        if (skipped is not null && trigger != ReviewTriggerEvent.Closed)
            return Outcome(command ? ReviewTriggerResult.Refuse : tracked == ReviewTrackedState.None ? ReviewTriggerResult.Ignore : ReviewTriggerResult.UpdateRun,
                $"Review skipped: {skipped.Reason}") with { DecidingRule = skipped.Rule };
        if (tracked != ReviewTrackedState.None)
        {
            if (command || (tracked == ReviewTrackedState.ClosedWithPr && trigger == ReviewTriggerEvent.Reopened))
                return Outcome(ReviewTriggerResult.NewRound, "Tracked review requested");
            if (trigger == ReviewTriggerEvent.Synchronize)
                return effective.Updates == ReviewUpdateMode.Auto
                    ? Outcome(ReviewTriggerResult.NewRound, "New commits start a round", "updates")
                    : Outcome(ReviewTriggerResult.UpdateRun, "New commits update the tracked run", "updates");
            if (trigger == ReviewTriggerEvent.BaseMoved)
                return effective.Updates == ReviewUpdateMode.Auto && effective.BaseMoved == ReviewBaseMovedMode.Auto
                    ? Outcome(ReviewTriggerResult.NewRound, "Base branch moved", "baseMoved")
                    : Outcome(ReviewTriggerResult.UpdateRun, "Base branch movement updates the tracked run",
                        effective.BaseMoved == ReviewBaseMovedMode.Off ? "baseMoved" : "updates");
            return Outcome(ReviewTriggerResult.UpdateRun, "PR is tracked");
        }

        if (!enrolled && (!command || effective.CommandsOnUnenrolledRepos != true))
            return Outcome(ReviewTriggerResult.Ignore, "Repository is unenrolled", command ? "commandsOnUnenrolledRepos" : null);
        if (effective.Start == ReviewStartMode.Off)
            return Outcome(command ? ReviewTriggerResult.Refuse : ReviewTriggerResult.Ignore, "Not reviewed: start is off", "start");
        if (command)
            return Outcome(ReviewTriggerResult.StartRun, "Review requested by command", enrolled ? "start" : "commandsOnUnenrolledRepos");
        if (!ReviewWebhookEvents.CanStart(trigger))
            return Outcome(ReviewTriggerResult.Ignore, "Event does not start a review");
        if (effective.Start == ReviewStartMode.Command)
            return Outcome(ReviewTriggerResult.Ignore, "Not reviewed: start requires a command", "start");
        if (facts.IsDraft && effective.IncludeDrafts != true)
            return Outcome(ReviewTriggerResult.Ignore, "Not reviewed: PR is a draft", "includeDrafts");
        if (effective.BaseBranches!.Count > 0 && !effective.BaseBranches.Contains(facts.BaseRef, StringComparer.OrdinalIgnoreCase))
            return Outcome(ReviewTriggerResult.Ignore, "Not reviewed: base branch is excluded", "baseBranches");
        if (facts.Labels.Intersect(effective.SkipLabels!, StringComparer.OrdinalIgnoreCase).Any(label =>
            effective.AllowSkipLabel != false || !label.Equals(ReviewPollingRepo.DefaultSkipLabel, StringComparison.OrdinalIgnoreCase)))
            return Outcome(ReviewTriggerResult.Ignore, "Not reviewed: PR has a skip label", "skipLabels");
        if (effective.Start == ReviewStartMode.Label && !facts.Labels.Contains(effective.OptInLabel!, StringComparer.OrdinalIgnoreCase))
            return Outcome(ReviewTriggerResult.Ignore, $"Not reviewed: start is label and PR has no {effective.OptInLabel} label",
                provenance["optInLabel"] == DefaultsOrigin ? "start" : "optInLabel");

        var pathFilter = new ReviewPollingRepo
        {
            IncludePaths = effective.IncludePaths!.ToList(), ExcludePaths = effective.ExcludePaths!.ToList(), PathMatch = effective.PathMatch!,
        };
        if (pathFilter.HasPathFilter)
        {
            if (passesPaths == false || (facts.ChangedPaths is { } paths && !ReviewPoller.MatchesPaths(pathFilter, paths)))
                return Outcome(ReviewTriggerResult.Ignore, "Not reviewed: changed paths do not match", "includePaths");
            if (passesPaths is null && facts.ChangedPaths is null)
                return Outcome(ReviewTriggerResult.Ignore, "Not reviewed: changed paths are required to decide", "includePaths") with { NeedsChangedPaths = true };
        }
        return needsSkipReason
            ? Outcome(ReviewTriggerResult.StartRun, "PR qualifies for review; the skip label requires a reason", "allowSkipLabel")
            : Outcome(ReviewTriggerResult.StartRun, "PR qualifies for review", "start");
    }
}
