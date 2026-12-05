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

    public static ReviewTriggerOutcome Decide(bool enrolled, ReviewTrackedState tracked, ReviewTriggerFacts facts,
        ReviewTriggerEvent trigger, IEnumerable<ReviewTriggerRule> rules, bool? passesPaths = null)
    {
        var ordered = rules.Where(r => r.Origin.Scope != ReviewTriggerScope.Team && !r.Deleted)
            .OrderBy(r => r.Origin.Scope).ThenBy(r => r.Origin.Source == "database").ToArray();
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
                provenance[field] = rule.Origin;
                return candidate;
            }
        }

        ReviewTriggerOutcome Outcome(ReviewTriggerResult result, string reason, string? field = null)
        {
            var origin = field is null ? null : provenance[field];
            if (origin is not null)
                reason += $" ({origin.Scope.ToString().ToLowerInvariant()} {origin.DisplayName ?? origin.Key})";
            return new(result, reason, origin, effective, provenance, ordered);
        }

        var command = trigger is ReviewTriggerEvent.Review or ReviewTriggerEvent.Recheck;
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
        if (trigger is not (ReviewTriggerEvent.Opened or ReviewTriggerEvent.Reopened or ReviewTriggerEvent.ReadyForReview
            or ReviewTriggerEvent.Labeled or ReviewTriggerEvent.Unlabeled))
            return Outcome(ReviewTriggerResult.Ignore, "Event does not start a review");
        if (effective.Start == ReviewStartMode.Command)
            return Outcome(ReviewTriggerResult.Ignore, "Not reviewed: start requires a command", "start");
        if (facts.IsDraft && effective.IncludeDrafts != true)
            return Outcome(ReviewTriggerResult.Ignore, "Not reviewed: PR is a draft", "includeDrafts");
        if (effective.BaseBranches!.Count > 0 && !effective.BaseBranches.Contains(facts.BaseRef, StringComparer.OrdinalIgnoreCase))
            return Outcome(ReviewTriggerResult.Ignore, "Not reviewed: base branch is excluded", "baseBranches");
        if (facts.Labels.Intersect(effective.SkipLabels!, StringComparer.OrdinalIgnoreCase).Any())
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
        return Outcome(ReviewTriggerResult.StartRun, "PR qualifies for review", "start");
    }
}
