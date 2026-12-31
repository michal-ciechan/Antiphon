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

    // GitHub #271: ownerPosition first matches the file's primary (first-listed) owner only; any (the default) anywhere in the list.
    private static bool Owns(ReviewTriggerRule rule, ReviewTriggerFileOwners? owners) => rule.Origin.Scope switch
    {
        ReviewTriggerScope.Team => ReviewOwnerPositions.IsFirst(rule.Settings.OwnerPosition)
            ? string.Equals(owners?.Primary, "@" + rule.Origin.Key, StringComparison.OrdinalIgnoreCase)
            : owners?.Teams.Contains("@" + rule.Origin.Key, StringComparer.OrdinalIgnoreCase) == true,
        ReviewTriggerScope.User => ReviewOwnerPositions.IsFirst(rule.Settings.OwnerPosition)
            ? string.Equals(owners?.Primary, rule.Origin.Key, StringComparison.OrdinalIgnoreCase)
            : owners?.Users.Contains(rule.Origin.Key, StringComparer.OrdinalIgnoreCase) == true,
        _ => false,
    };

    public static ReviewTriggerOutcome Decide(bool enrolled, ReviewTrackedState tracked, ReviewTriggerFacts facts,
        ReviewTriggerEvent trigger, IEnumerable<ReviewTriggerRule> rules, bool? passesPaths = null, IReadOnlyList<ReviewTriggerOverride>? overrides = null) =>
        Decide(enrolled, tracked, facts, trigger, rules, passesPaths, overrides, ReviewTriggerPaths.CompileRule);

    internal static ReviewTriggerOutcome Decide(bool enrolled, ReviewTrackedState tracked, ReviewTriggerFacts facts,
        ReviewTriggerEvent trigger, IEnumerable<ReviewTriggerRule> rules, bool? passesPaths,
        IReadOnlyList<ReviewTriggerOverride>? overrides, Func<ReviewTriggerRule, ReviewTriggerPaths.Compiled[]> compile)
    {
        var ordered = rules.Where(r => !r.Deleted && (enrolled || tracked != ReviewTrackedState.None || r.Origin.Source != "repo-file"))
            .OrderBy(r => r.Origin.Scope)
            .ThenBy(r => r.IsLayerTeam).ThenBy(r => r.Origin.Key, StringComparer.Ordinal)
            .ThenBy(r => r.Origin.Source switch { "repo-file" => 2, "database" => 1, _ => 0 })
            .Select(rule => (rule.Origin.Scope == ReviewTriggerScope.User && rule.Settings.AppliesTo?.Contains("owners") == true
                    && !rule.Origin.Key.Equals(facts.AuthorLogin, StringComparison.OrdinalIgnoreCase))
                || (rule.Origin.Scope == ReviewTriggerScope.Team && !rule.IsLayerTeam && rule.Settings.AppliesTo is ["owners"])
                ? rule with { OwnerOnly = true } : rule).ToArray();
        var locks = new Dictionary<string, ReviewRuleOrigin>();
        var conflicts = new HashSet<ReviewTriggerConflict>();
        var blocked = new HashSet<ReviewTriggerBlockedField>();
        var provenance = new Dictionary<string, ReviewRuleOrigin>();
        var effective = new ReviewTriggerRuleSettings();
        var regular = ordered.Where(rule => !rule.OwnerOnly && rule.Origin.Scope != ReviewTriggerScope.User).ToArray();
        var author = ordered.Where(rule => !rule.OwnerOnly && rule.Origin.Scope == ReviewTriggerScope.User).ToArray();
        var candidates = ordered.Where(rule => rule.Settings.AppliesTo?.Contains("owners") == true).ToArray();
        var needsFiles = ReviewTriggerPaths.RequiresFilePolicy(ordered, enrolled, tracked);
        var needsOwners = ReviewTriggerPaths.NeedsOwners(ordered, enrolled, tracked);
        var needsFacts = needsFiles && (facts.ChangedPaths is null
            || facts.ChangedPaths.Count > 0 && needsOwners && facts.FileOwners is null);
        // Behavior enums are ordered from most to least active. Debounce is ordered by seconds.
        var decidingFiles = new Dictionary<string, string>();
        List<ReviewTriggerFileDecision>? table = null;
        string? firstFile = null;
        var appliedOwnerRules = new HashSet<ReviewTriggerRule>();

        var defaultRule = new ReviewTriggerRule(Guid.Empty, DefaultsOrigin, Defaults);
        Apply(defaultRule);
        foreach (var rule in regular)
            Apply(rule);

        var policyPaths = needsFiles ? facts.FilePolicyPaths ?? facts.ChangedPaths?.Take(ReviewTriggerPaths.PathLimit).ToArray() : null;
        if (!needsFacts && policyPaths is { } paths)
        {
            var combined = effective;
            var combinedLocks = new Dictionary<string, ReviewRuleOrigin>(locks);
            var combinedProvenance = new Dictionary<string, ReviewRuleOrigin>(provenance);
            var compiled = ordered.Where(rule => rule.Settings.Paths is { Count: > 0 })
                .ToDictionary(rule => rule, compile);
            var instance = regular.Where(rule => rule.Origin.Scope == ReviewTriggerScope.Instance).ToArray();
            var org = regular.Where(rule => rule.Origin.Scope == ReviewTriggerScope.Org).ToArray();
            var authorTeams = regular.Where(rule => rule.Origin.Scope == ReviewTriggerScope.Team && !rule.IsLayerTeam).ToArray();
            var layerTeams = regular.Where(rule => rule.Origin.Scope == ReviewTriggerScope.Team && rule.IsLayerTeam).ToArray();
            var repo = regular.Where(rule => rule.Origin.Scope == ReviewTriggerScope.Repo).ToArray();
            table = [];
            foreach (var file in paths)
            {
                effective = new();
                locks.Clear();
                provenance.Clear();
                Apply(defaultRule);
                var owners = facts.FileOwners?.GetValueOrDefault(file);
                var ownerRules = candidates.Where(rule => Owns(rule, owners)).ToArray();
                appliedOwnerRules.UnionWith(ownerRules);
                ReviewTriggerPaths.Compiled? matched = null;
                ReviewRuleOrigin? pathOrigin = null;

                ApplyRules(instance);
                ApplyRules(org);
                ApplyRules(ownerRules.Where(rule => rule.Origin.Scope == ReviewTriggerScope.Team).ToArray(), behaviorOnly: true);
                ApplyRules(authorTeams);
                ApplyRules(layerTeams);
                ApplyRules(repo);
                foreach (var rule in ownerRules.Where(rule => rule.Origin.Scope == ReviewTriggerScope.User))
                    Apply(rule, behaviorOnly: true);

                if (table.Count < ReviewTriggerPaths.ExplainLimit)
                    table.Add(new(file, owners, matched?.Index, pathOrigin, effective.Start, effective.Updates,
                        matched?.Teams is null ? null : matched.FirstOwner ? ReviewOwnerPositions.First : ReviewOwnerPositions.Any,
                        ownerRules.Length == 0 ? null : ownerRules.Select(rule => new ReviewTriggerOwnerMatch(rule.Origin,
                            ReviewOwnerPositions.IsFirst(rule.Settings.OwnerPosition) ? ReviewOwnerPositions.First : ReviewOwnerPositions.Any)).ToArray()));

                combined = combined with
                {
                    Start = Choose("start", effective.Start, combined.Start),
                    Updates = Choose("updates", effective.Updates, combined.Updates),
                    BaseMoved = Choose("baseMoved", effective.BaseMoved, combined.BaseMoved),
                    UpdateDebounceSeconds = Choose("updateDebounceSeconds", effective.UpdateDebounceSeconds, combined.UpdateDebounceSeconds),
                };
                firstFile ??= file;

                void ApplyRules(ReviewTriggerRule[] group, bool behaviorOnly = false)
                {
                    foreach (var rule in group)
                        Apply(rule, behaviorOnly);
                    for (var i = group.Length - 1; i >= 0; i--)
                    {
                        var rule = group[i];
                        if (!compiled.TryGetValue(rule, out var entries)
                            || entries.LastOrDefault(entry => entry.Matches(file, owners)) is not { } entry)
                            continue;
                        Apply(rule with { Settings = entry.Settings }, pathRule: true);
                        matched = entry;
                        pathOrigin = rule.Origin;
                        return;
                    }
                }

                T Choose<T>(string field, T current, T previous)
                {
                    if (locks.TryGetValue(field, out var locked))
                        combinedLocks.TryAdd(field, locked);
                    if (firstFile is not null && Comparer<T>.Default.Compare(current, previous) >= 0)
                        return previous;
                    decidingFiles[field] = file;
                    combinedProvenance[field] = provenance[field];
                    return current;
                }
            }
            effective = combined;
            locks = combinedLocks;
            provenance = combinedProvenance;
        }

        foreach (var rule in author)
            Apply(rule, prAuthor: true);

        void Apply(ReviewTriggerRule rule, bool behaviorOnly = false, bool pathRule = false, bool prAuthor = false)
        {
            var s = rule.Settings;
            var alias = behaviorOnly || string.IsNullOrWhiteSpace(s.RequireLabel) ? null : s.RequireLabel.Trim();
            effective = new ReviewTriggerRuleSettings
            {
                Start = Pick(alias is null ? s.Start : ReviewStartMode.Label, effective.Start, "start"),
                Updates = Pick(s.Updates, effective.Updates, "updates"),
                UpdateDebounceSeconds = Pick(s.UpdateDebounceSeconds, effective.UpdateDebounceSeconds, "updateDebounceSeconds"),
                UpdateDebounceMaxSeconds = Pick(s.UpdateDebounceMaxSeconds, effective.UpdateDebounceMaxSeconds, "updateDebounceMaxSeconds"),
                IncludeDrafts = Pick(s.IncludeDrafts, effective.IncludeDrafts, "includeDrafts"),
                BaseBranches = Pick(s.BaseBranches, effective.BaseBranches, "baseBranches"),
                SkipLabels = Pick(s.SkipLabels, effective.SkipLabels, "skipLabels"),
                SkipAuthors = Pick(s.SkipAuthors, effective.SkipAuthors, "skipAuthors"),
                OnlyAuthors = Pick(s.OnlyAuthors, effective.OnlyAuthors, "onlyAuthors"),
                OptInLabel = Pick(alias ?? s.OptInLabel, effective.OptInLabel, "optInLabel"),
                IncludePaths = Pick(s.IncludePaths, effective.IncludePaths, "includePaths"),
                ExcludePaths = Pick(s.ExcludePaths, effective.ExcludePaths, "excludePaths"),
                PathMatch = Pick(s.PathMatch, effective.PathMatch, "pathMatch"),
                BaseMoved = Pick(s.BaseMoved, effective.BaseMoved, "baseMoved"),
                AllowSkipLabel = Pick(s.AllowSkipLabel, effective.AllowSkipLabel, "allowSkipLabel"),
                CommandsOnUnenrolledRepos = Pick(rule.Origin.Scope == ReviewTriggerScope.Instance ? s.CommandsOnUnenrolledRepos : null,
                    effective.CommandsOnUnenrolledRepos, "commandsOnUnenrolledRepos"),
                MaxChangedFiles = Pick(s.MaxChangedFiles, effective.MaxChangedFiles, "maxChangedFiles"),
                MaxChangedLines = Pick(s.MaxChangedLines, effective.MaxChangedLines, "maxChangedLines"),
                SizeAction = Pick(s.SizeAction, effective.SizeAction, "sizeAction"),
                ReRequest = Pick(s.ReRequest, effective.ReRequest, "reRequest"),
                ReviewRequestTeams = Pick(rule.Origin.Scope == ReviewTriggerScope.Instance ? s.ReviewRequestTeams : null,
                    effective.ReviewRequestTeams, "reviewRequestTeams"),
                ReviewRequestTeamsMembership = Pick(rule.Origin.Scope == ReviewTriggerScope.Instance ? s.ReviewRequestTeamsMembership : null,
                    effective.ReviewRequestTeamsMembership, "reviewRequestTeamsMembership"),
                ReviewRequests = Pick(s.ReviewRequests, effective.ReviewRequests, "reviewRequests"),
                ReviewRequestSource = Pick(s.ReviewRequestSource, effective.ReviewRequestSource, "reviewRequestSource"),
            };

            T Pick<T>(T candidate, T previous, string field)
            {
                if (candidate is null || (behaviorOnly && field is not ("start" or "updates" or "baseMoved" or "updateDebounceSeconds")))
                    return previous;
                var locked = locks.GetValueOrDefault(field);
                if (provenance.GetValueOrDefault(field) is { Scope: ReviewTriggerScope.Team } prior
                    && rule.Origin.Scope == ReviewTriggerScope.Team && prior.Key != rule.Origin.Key
                    && !SameValue(candidate, previous))
                    conflicts.Add(new(field, prior.Key, rule.Origin.Key, rule.Origin.Key));
                if (locked is not null && (pathRule || locked.Scope != rule.Origin.Scope || rule.Origin.Source == "repo-file") &&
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
                if (prAuthor)
                    decidingFiles.Remove(field);
                return candidate;
            }
        }

        var active = overrides?.Where(item => item.RemovedAt is null).ToArray() ?? [];
        var skipped = active.LastOrDefault(item => item.Pr is not null && item.Fields.Contains("allowSkipLabel"));
        var paused = ReviewPause.Of(active);
        if (paused is not null)
        {
            effective = effective with { Updates = ReviewUpdateMode.Off };
            decidingFiles.Remove("updates");
        }
        var needsSkipReason = effective.AllowSkipLabel == false && locks.ContainsKey("allowSkipLabel")
            && facts.Labels.Contains(ReviewPollingRepo.DefaultSkipLabel, StringComparer.OrdinalIgnoreCase) && skipped is null;
        if (needsSkipReason)
            blocked.Add(new("allowSkipLabel", locks["allowSkipLabel"], null));

        ReviewTriggerOutcome Outcome(ReviewTriggerResult result, string reason, string? field = null)
        {
            var origin = field is null ? null : provenance[field];
            if (origin is not null)
                reason += $" ({origin.Scope.ToString().ToLowerInvariant()} {origin.DisplayName ?? origin.Key})";
            var cutShort = needsFiles && (facts.FilesCutShort || (facts.ChangedFileCount ?? facts.ChangedPaths?.Count) > ReviewTriggerPaths.PathLimit);
            if (cutShort)
                reason += "; changed-file list cut short";
            return new(result, reason, origin, effective, provenance, ordered.Where(rule => !rule.OwnerOnly || appliedOwnerRules.Contains(rule)).ToArray(), Locks: locks,
                Conflicts: conflicts.ToArray(), Blocked: blocked.ToArray(), Overrides: overrides, NeedsSkipReason: needsSkipReason,
                Files: table, ChangedFileCount: needsFiles ? facts.ChangedFileCount ?? facts.ChangedPaths?.Count : null,
                FilesCutShort: cutShort, DecidingFiles: table is null ? null : decidingFiles,
                DecidingFile: (field is null ? null : decidingFiles.GetValueOrDefault(field)) ?? firstFile,
                NeedsFilePolicyFacts: needsFacts, EvaluatedPathCount: needsFiles ? policyPaths?.Count : null);
        }

        if (needsFacts)
            return Outcome(ReviewTriggerResult.Ignore, "File policy requires changed paths and applicable code owners");

        var command = trigger is ReviewTriggerEvent.Review or ReviewTriggerEvent.Recheck;
        if (skipped is not null && trigger != ReviewTriggerEvent.Closed)
            return Outcome(command ? ReviewTriggerResult.Refuse : tracked == ReviewTrackedState.None ? ReviewTriggerResult.Ignore : ReviewTriggerResult.UpdateRun,
                $"Review skipped: {skipped.Reason}") with { DecidingRule = skipped.Rule };
        if (tracked != ReviewTrackedState.None)
        {
            if (command || (tracked == ReviewTrackedState.ClosedWithPr && trigger == ReviewTriggerEvent.Reopened))
                return Outcome(ReviewTriggerResult.NewRound, "Tracked review requested");
            // CARD-2540 (GitHub #297): a paused PR names the pause (who and why), not the update mode it forces, so the "behind"
            // notice says why no round starts.
            if (paused is not null && trigger is ReviewTriggerEvent.Synchronize or ReviewTriggerEvent.BaseMoved)
                return Outcome(ReviewTriggerResult.UpdateRun, ReviewPause.Describe(paused)) with { DecidingRule = paused.Rule };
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
        // GitHub #272: author filters, from the payload's author login. A more specific rule's list replaces a broader one.
        if (ReviewTriggerAuthors.FirstMatch(facts.AuthorLogin, effective.SkipAuthors) is not null)
            return Outcome(ReviewTriggerResult.Ignore, "Not reviewed: author is excluded", "skipAuthors");
        if (effective.OnlyAuthors is { Count: > 0 } only && ReviewTriggerAuthors.FirstMatch(facts.AuthorLogin, only) is null)
            return Outcome(ReviewTriggerResult.Ignore, "Not reviewed: author is not included", "onlyAuthors");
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
            if (passesPaths == false || (facts.ChangedPaths is { } changedPaths && !ReviewPoller.MatchesPaths(pathFilter, changedPaths)))
                return Outcome(ReviewTriggerResult.Ignore, "Not reviewed: changed paths do not match", "includePaths") with { PathFiltered = true };
            if (passesPaths is null && facts.ChangedPaths is null)
                return Outcome(ReviewTriggerResult.Ignore, "Not reviewed: changed paths are required to decide", "includePaths") with { NeedsChangedPaths = true };
        }
        // GitHub #273: the size guard, from the changed-file list the trigger reads. Automatic starts only.
        if (effective.MaxChangedFiles is not null || effective.MaxChangedLines is not null)
        {
            var sizeField = effective.MaxChangedFiles is not null ? "maxChangedFiles" : "maxChangedLines";
            if ((facts.ChangedFileCount ?? facts.ChangedPaths?.Count) is not { } fileCount)
                return Outcome(ReviewTriggerResult.Ignore, "Not reviewed: the PR's size is required to decide", sizeField) with { NeedsFilePolicyFacts = true };
            var (field, size) = fileCount > effective.MaxChangedFiles
                ? ("maxChangedFiles", $"{fileCount} changed files, over {effective.MaxChangedFiles}")
                : facts.ChangedLineCount > effective.MaxChangedLines
                    ? ("maxChangedLines", $"{facts.ChangedLineCount} changed lines, over {effective.MaxChangedLines}")
                    : ((string?)null, (string?)null);
            if (field is not null)
            {
                if (effective.SizeAction != ReviewSizeActions.Label)
                    return Outcome(ReviewTriggerResult.Ignore, $"Not reviewed: PR is too large ({size}); a review command starts it", field);
                if (!facts.Labels.Contains(effective.OptInLabel!, StringComparer.OrdinalIgnoreCase))
                    return Outcome(ReviewTriggerResult.Ignore, $"Not reviewed: PR is too large ({size}) and has no {effective.OptInLabel} label", field);
            }
        }
        return needsSkipReason
            ? Outcome(ReviewTriggerResult.StartRun, "PR qualifies for review; the skip label requires a reason", "allowSkipLabel")
            : Outcome(ReviewTriggerResult.StartRun, "PR qualifies for review", "start");
    }
}
