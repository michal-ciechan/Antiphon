using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #117: startup refusal of an approval rationale template, facts path pattern, change-ticket pattern or
/// <c>RequireFacts</c> entry that cannot be used, and (GitHub #114) an unknown <c>ShowCost</c> or <c>CostLayout</c> or an
/// unusable <c>CostCurrencySymbol</c>, at the instance level and in every <c>Review:Policy:Repos</c> entry.
/// Registered with <c>ValidateOnStart</c>; each problem names its configuration key.
/// </summary>
public sealed class ReviewPolicySettingsValidator : IValidateOptions<ReviewPolicySettings>
{
    public ValidateOptionsResult Validate(string? name, ReviewPolicySettings options)
    {
        var problems = Problems(options);
        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }

    /// <summary>
    /// GitHub #295: the whole-diff and shard budgets are not negative and leave a quarter of the reviewer context window for the rest of the
    /// pack, the files a reviewer opens and its answer.
    /// </summary>
    private static void DiffTokens(List<string> problems, string prefix, int? fullDiff, int? shard, int contextTokens)
    {
        var most = Math.Max(0, contextTokens) / 4 * 3;
        foreach (var (key, value) in new[] { ("FullDiffTokens", fullDiff), ("PackShardTokenBudget", shard) })
        {
            if (value < 0)
                problems.Add($"{prefix}:{key} must be 0 or more.");
            else if (value > most)
                problems.Add($"{prefix}:{key} must be at most {most} tokens, three quarters of ReviewerContextTokens ({contextTokens}), so the pack leaves room in the reviewer's context window.");
        }
    }

    /// <summary>
    /// GitHub #327: the pack diff budget is above 0; each pack tier has a distinct <c>MinChangedTokens</c> of 0 or more, a diff budget above 0
    /// and whole-diff and shard budgets that leave a quarter of the reviewer context window.
    /// </summary>
    private static void PackTiers(List<string> problems, string prefix, int? packDiff, IReadOnlyList<ReviewPackTier>? tiers, int contextTokens)
    {
        if (packDiff is < 1)
            problems.Add($"{prefix}:PackDiffTokenBudget must be above 0.");
        for (var i = 0; i < (tiers?.Count ?? 0); i++)
        {
            var tier = tiers![i];
            if (tier.MinChangedTokens < 0)
                problems.Add($"{prefix}:PackTiers:{i}:MinChangedTokens must be 0 or more.");
            else if (tiers.Take(i).Any(t => t.MinChangedTokens == tier.MinChangedTokens))
                problems.Add($"{prefix}:PackTiers:{i}:MinChangedTokens {tier.MinChangedTokens} is set by an earlier tier.");
            if (tier.PackDiffTokenBudget is < 1)
                problems.Add($"{prefix}:PackTiers:{i}:PackDiffTokenBudget must be above 0.");
            DiffTokens(problems, $"{prefix}:PackTiers:{i}", tier.FullDiffTokens, tier.PackShardTokenBudget, contextTokens);
        }
    }

    public static IReadOnlyList<string> Problems(ReviewPolicySettings options)
    {
        var problems = new List<string>();
        var root = ReviewPolicySettings.SectionName;
        Check(problems, root, options.SimpleChange, options.Facts, options.NoHuman);
        VerifyThresholds(problems, root, options.FactsDropBelow, options.WorthSummaryBelow, options.WorthAdviceBelow);
        if (options.FixVerify is { } fixVerify && (double.IsNaN(fixVerify.Threshold) || fixVerify.Threshold is < 0 or > 1))
            problems.Add($"{root}:FixVerify:Threshold must be between 0 and 1.");
        ReplyMinConfidence(problems, root, options.FixVerify?.ReplyMinConfidence);
        EvidenceChars(problems, root, options.FixVerify?.EvidenceChars, options.FixVerify?.EscalationEvidenceChars);
        if (options.ReplyIntent is { } replyIntent && (double.IsNaN(replyIntent.StandingThreshold) || replyIntent.StandingThreshold is < 0 or > 1))
            problems.Add($"{root}:ReplyIntent:StandingThreshold must be between 0 and 1.");
        if (options.ReplyIntent?.FixedMinConfidence is { } fixedBar && (double.IsNaN(fixedBar) || fixedBar is < 0 or > 1))
            problems.Add($"{root}:ReplyIntent:FixedMinConfidence must be between 0 and 1.");
        if (options.ReplyIntent is { } classifier)
            problems.AddRange(ReviewReplyIntents.TextProblems(classifier).Select(p => $"{root}:ReplyIntent:{p}"));
        problems.AddRange(ReviewReactions.Problems($"{root}:Reactions", options.Reactions));
        CostDisplay(problems, root, options.ShowCost, options.CostCurrencySymbol, options.CostLayout, options.CostTurnsWarnAt);
        SummaryShape(problems, root, options.SummaryShape, options.SummaryLayout);
        problems.AddRange(ReviewChecksWait.Problems(root, options.WaitForChecks, options.ChecksTimeoutMinutes, options.RequiredChecks, options.IgnoreChecks));
        problems.AddRange(ReviewChecksWait.WatchProblems(root, options.WatchOnFailure));
        problems.AddRange(ReviewHostApproval.Problems(root, options.AcceptHostApproval));
        problems.AddRange(ReviewEarlierApproval.Problems(root, options.SmallPushLines));
        problems.AddRange(ReviewOutOfDiff.Problems(root, options.OutOfDiffFindings, options.OutOfDiffBlockAtLeast));
        problems.AddRange(ReviewGateApprovalReview.Problems(root, options.GateApprovePostsReview));
        problems.AddRange(QueueFilterProblems($"{root}:QueueFilters", options.QueueFilters));
        problems.AddRange(QueueSectionProblems($"{root}:QueueSections", options.QueueSections));
        problems.AddRange(Chasers.ReviewChasers.Problems($"{root}:Chasers", options.Chasers));
        problems.AddRange(Stats.ReviewStats.Problems($"{root}:StatsDigests", options.StatsDigests));
        RationaleDetail(problems, root, options.Approval);
        RoutedGrouping(problems, root, options.RoutedGrouping);
        BaseMovedScope(problems, root, options.BaseMovedScope);
        if (options.ReviewerContextTokens <= 0)
            problems.Add($"{root}:ReviewerContextTokens must be above 0.");
        if (options.RegexMaxFiles < 1)
            problems.Add($"{root}:RegexMaxFiles must be 1 or more.");
        DiffTokens(problems, root, options.FullDiffTokens, options.PackShardTokenBudget, options.ReviewerContextTokens);
        PackTiers(problems, root, options.PackDiffTokenBudget, options.PackTiers, options.ReviewerContextTokens);
        // CARD-2154: the reply audience is one of the known values; an empty or unknown one refuses startup.
        if (!ReviewOthersReplyAudience.Values.Contains(options.OthersReplyAudience ?? "", StringComparer.Ordinal))
            problems.Add($"{root}:OthersReplyAudience '{options.OthersReplyAudience}' is not {string.Join(", ", ReviewOthersReplyAudience.Values)}.");
        // GitHub #155: each round row's PlacementScore must be one of the known scores.
        for (var i = 0; i < (options.Post?.Count ?? 0); i++)
        {
            if (ReviewPlacementScore.Parse(options.Post![i].PlacementScore) is null)
                problems.Add($"{root}:Post:{i}:PlacementScore '{options.Post[i].PlacementScore}' is not {string.Join(", ", ReviewPlacementScore.All)}.");
            FactsBlock(problems, $"{root}:Post:{i}", options.Post[i]);
        }
        Size(problems, root, options.LargeSizes, options.SizeExclude, options.SizeCountDeletedFiles);
        CarryForward(problems, root, options.Rounds);
        DeckGeneration(problems, root, options.Deck);
        // GitHub #142: an unknown FileConventions severity or rule name stops startup with its key.
        problems.AddRange(options.FileConventions?.Problems($"{root}:FileConventions") ?? []);
        // GitHub #362: an unknown ownership severity or a blank excluded author stops startup with its key.
        problems.AddRange(options.Ownership?.Problems($"{root}:Ownership") ?? []);
        // GitHub #160: each guard names a path and sets a usable bound.
        for (var i = 0; i < (options.Guards?.Count ?? 0); i++)
        {
            var guard = options.Guards![i];
            if (string.IsNullOrWhiteSpace(guard.Path))
                problems.Add($"{root}:Guards:{i}:Path is required (a policy path such as post[*].minConfidence).");
            if (guard.Min is { } min && guard.Max is { } max && min > max)
                problems.Add($"{root}:Guards:{i} has Min {min} above Max {max}.");
            if (guard.RaiseOnly && guard.LowerOnly)
                problems.Add($"{root}:Guards:{i} cannot be both RaiseOnly and LowerOnly.");
            if (!guard.Locked && guard.Min is null && guard.Max is null && !guard.RaiseOnly && !guard.LowerOnly
                && guard.MinSeverity is null && guard.MaxSeverity is null)
                problems.Add($"{root}:Guards:{i} ({guard.Path}) sets no bound; set Locked, Min, Max, MinSeverity, MaxSeverity, RaiseOnly or LowerOnly.");
            // GitHub #196: a severity bound names a severity, and the minimum is not above the maximum.
            foreach (var (field, value) in new[] { ("MinSeverity", guard.MinSeverity), ("MaxSeverity", guard.MaxSeverity) })
            {
                if (value is not null && !ReviewRiskTiers.Severities.Contains(value))
                    problems.Add($"{root}:Guards:{i}:{field} '{value}' is not {string.Join(", ", ReviewRiskTiers.Severities)}.");
            }
            if (guard.MinSeverity is { } low && guard.MaxSeverity is { } high
                && ReviewRiskTiers.SeverityRank(low) > ReviewRiskTiers.SeverityRank(high))
                problems.Add($"{root}:Guards:{i} has MinSeverity {low} above MaxSeverity {high}.");
        }
        // GitHub #196: risk tiers name known tiers, ranks and usable globs.
        problems.AddRange(ReviewRiskTiers.Problems($"{root}:RiskTiers", options.RiskTiers));
        foreach (var (repo, entry) in options.Repos)
        {
            problems.AddRange(ReviewRiskTiers.Problems($"{root}:Repos:{repo}:RiskTiers", entry.RiskTiers));
            Check(problems, $"{root}:Repos:{repo}", entry.SimpleChange, entry.Facts, entry.NoHuman);
            VerifyThresholds(problems, $"{root}:Repos:{repo}", entry.FactsDropBelow, entry.WorthSummaryBelow, entry.WorthAdviceBelow);
            CostDisplay(problems, $"{root}:Repos:{repo}", entry.ShowCost, entry.CostCurrencySymbol, entry.CostLayout, entry.CostTurnsWarnAt);
            SummaryShape(problems, $"{root}:Repos:{repo}", entry.SummaryShape, entry.SummaryLayout);
            problems.AddRange(ReviewChecksWait.Problems($"{root}:Repos:{repo}", entry.WaitForChecks, entry.ChecksTimeoutMinutes, entry.RequiredChecks,
                entry.IgnoreChecks));
            problems.AddRange(ReviewChecksWait.WatchProblems($"{root}:Repos:{repo}", entry.WatchOnFailure));
            problems.AddRange(ReviewHostApproval.Problems($"{root}:Repos:{repo}", entry.AcceptHostApproval));
            problems.AddRange(ReviewEarlierApproval.Problems($"{root}:Repos:{repo}", entry.SmallPushLines));
            problems.AddRange(ReviewOutOfDiff.Problems($"{root}:Repos:{repo}", entry.OutOfDiffFindings, entry.OutOfDiffBlockAtLeast));
            problems.AddRange(ReviewGateApprovalReview.Problems($"{root}:Repos:{repo}", entry.GateApprovePostsReview));
            RationaleDetail(problems, $"{root}:Repos:{repo}", entry.Approval);
            RoutedGrouping(problems, $"{root}:Repos:{repo}", entry.RoutedGrouping);
            BaseMovedScope(problems, $"{root}:Repos:{repo}", entry.BaseMovedScope);
            DiffTokens(problems, $"{root}:Repos:{repo}", entry.FullDiffTokens, entry.PackShardTokenBudget, options.ReviewerContextTokens);
            PackTiers(problems, $"{root}:Repos:{repo}", entry.PackDiffTokenBudget, entry.PackTiers, options.ReviewerContextTokens);
            Size(problems, $"{root}:Repos:{repo}", entry.LargeSizes, entry.SizeExclude, entry.SizeCountDeletedFiles);
            problems.AddRange(entry.Ownership?.Problems($"{root}:Repos:{repo}:Ownership") ?? []);
            CarryForward(problems, $"{root}:Repos:{repo}", entry.Rounds);
            DeckGeneration(problems, $"{root}:Repos:{repo}", entry.Deck);
            ReplyMinConfidence(problems, $"{root}:Repos:{repo}", entry.FixVerify?.ReplyMinConfidence);
            EvidenceChars(problems, $"{root}:Repos:{repo}", entry.FixVerify?.EvidenceChars, entry.FixVerify?.EscalationEvidenceChars);
            problems.AddRange(entry.FileConventions?.Problems($"{root}:Repos:{repo}:FileConventions") ?? []);
        }
        return problems;
    }

    /// <summary>
    /// GitHub #200: what startup warns about but does not refuse. <c>Post</c> rows (the instance's, merged into the defaults under
    /// <c>MergeLists</c>, and each risk tier's over them) that compare different <c>PlacementScore</c> values: a finding placed on
    /// one score in its round is compared with another in a later round, so it can change bars between rounds.
    /// </summary>
    public static IReadOnlyList<string> Warnings(ReviewPolicySettings options)
    {
        var warnings = new List<string>();
        var root = ReviewPolicySettings.SectionName;
        var rows = options.MergeLists ? MergeRows(new ReviewPolicySettings().EffectivePost, options.Post ?? []) : options.EffectivePost;
        MixedPlacementScores(warnings, $"{root}:Post", rows, options.EffectiveCarryForward);
        foreach (var tier in options.RiskTiers?.Tiers ?? [])
        {
            if (tier.Policy?.Post is { Count: > 0 } tierRows)
                MixedPlacementScores(warnings, $"{root}:RiskTiers:Tiers ({tier.Name}):Post", MergeRows(rows, tierRows), options.EffectiveCarryForward);
        }
        return warnings;
    }

    private static IReadOnlyList<ReviewRoundBarSettings> MergeRows(IEnumerable<ReviewRoundBarSettings> under, IEnumerable<ReviewRoundBarSettings> over) =>
        under.Where(row => over.All(o => o.Round != row.Round)).Concat(over).OrderBy(row => row.Round).ToList();

    private static void MixedPlacementScores(List<string> warnings, string key, IReadOnlyList<ReviewRoundBarSettings> rows, string carryForward)
    {
        var scores = rows.GroupBy(row => row.PlacementScore, StringComparer.Ordinal).ToList();
        if (scores.Count < 2)
            return;
        var detail = string.Join("; ", scores.Select(g => $"{(g.Count() == 1 ? "round" : "rounds")} {string.Join(", ", g.Select(r => r.Round))}: {g.Key}"));
        warnings.Add($"{key} rows use different PlacementScore values ({detail}), so a finding placed on one score can be compared with "
            + "another in a later round. " + (carryForward == ReviewCarryForward.RaisedRound
                ? "Rounds:CarryForward raisedRound holds each open finding to the row and score of the round that raised it."
                : "With Rounds:CarryForward currentRound an open finding can drop below a later row's bar without being fixed."));
    }

    /// <summary>GitHub #326: FixVerify:EvidenceChars and EscalationEvidenceChars are positive; null (a repo that leaves them unset) passes.</summary>
    private static void EvidenceChars(List<string> problems, string prefix, int? evidence, int? escalation)
    {
        if (evidence is <= 0)
            problems.Add($"{prefix}:FixVerify:EvidenceChars must be positive.");
        if (escalation is <= 0)
            problems.Add($"{prefix}:FixVerify:EscalationEvidenceChars must be positive.");
    }

    /// <summary>GitHub #66: FixVerify:ReplyMinConfidence is between 0 and 1; null (a repo that leaves it unset) passes.</summary>
    private static void ReplyMinConfidence(List<string> problems, string prefix, double? value)
    {
        if (value is { } v && (double.IsNaN(v) || v is < 0 or > 1))
            problems.Add($"{prefix}:FixVerify:ReplyMinConfidence must be between 0 and 1.");
    }

    /// <summary>
    /// GitHub #155 follow-up: a round row's <c>FactsBlock</c> is placement, worthFloor or minFactsWorth (null passes); worthFloor needs
    /// <c>FactsBlockWorthAtLeast</c>, and a floor is between 0 and 1.
    /// </summary>
    internal static void FactsBlock(List<string> problems, string row, ReviewRoundBarSettings bar)
    {
        if (ReviewFactsBlock.Parse(bar.FactsBlock) is not { } mode)
            problems.Add($"{row}:FactsBlock '{bar.FactsBlock}' is not {string.Join(", ", ReviewFactsBlock.All)}.");
        else if (mode == ReviewFactsBlock.WorthFloor && bar.FactsBlockWorthAtLeast is null)
            problems.Add($"{row}:FactsBlock worthFloor needs FactsBlockWorthAtLeast (0 to 1).");
        if (bar.FactsBlockWorthAtLeast is { } floor && (double.IsNaN(floor) || floor is < 0 or > 1))
            problems.Add($"{row}:FactsBlockWorthAtLeast must be between 0 and 1.");
    }

    /// <summary>GitHub #200: Rounds:CarryForward is raisedRound or currentRound; null (unset) passes.</summary>
    private static void CarryForward(List<string> problems, string prefix, ReviewRoundsSettings? rounds)
    {
        if (rounds?.CarryForward is { } value && ReviewCarryForward.Parse(value) is null)
            problems.Add($"{prefix}:Rounds:CarryForward '{value}' is not {string.Join(", ", ReviewCarryForward.All)}.");
    }

    /// <summary>GitHub #218: Deck:Generation and each Deck:Kinds value are never, lazy or auto; null (unset) passes.</summary>
    private static void DeckGeneration(List<string> problems, string prefix, ReviewDeckPolicySettings? deck)
    {
        if (deck?.Generation is { } value && ReviewDeckGenerationMode.Parse(value) is null)
            problems.Add($"{prefix}:Deck:Generation '{value}' is not {string.Join(", ", ReviewDeckGenerationMode.All)}.");
        foreach (var (kind, mode) in deck?.Kinds ?? [])
        {
            if (ReviewDeckGenerationMode.Parse(mode) is null)
                problems.Add($"{prefix}:Deck:Kinds:{kind} '{mode}' is not {string.Join(", ", ReviewDeckGenerationMode.All)}.");
            // GitHub #219: a kind must be one the engine writes.
            if (Antiphon.Server.Application.Review.Deck.ReviewDeckKinds.Find(kind) is null)
                problems.Add($"{prefix}:Deck:Kinds:{kind} is not a deck kind ({string.Join(", ", Antiphon.Server.Application.Review.Deck.ReviewDeckKinds.All.Select(k => k.Id))}).");
        }
        // GitHub #218 follow-up: the incremental deck's input budget.
        if (deck?.BudgetChars is { } budget && budget < ReviewDeckPolicySettings.MinBudgetChars)
            problems.Add($"{prefix}:Deck:BudgetChars {budget} is below {ReviewDeckPolicySettings.MinBudgetChars}.");
        if (deck?.DiffChars is { } diff && diff < ReviewDeckPolicySettings.MinDiffChars)
            problems.Add($"{prefix}:Deck:DiffChars {diff} is below {ReviewDeckPolicySettings.MinDiffChars}.");
        // GitHub #218 (reopened): the deck's own chain and call timeout.
        if (deck?.Chain is { } chain && string.IsNullOrWhiteSpace(chain))
            problems.Add($"{prefix}:Deck:Chain is empty; leave it unset to use the default completion chain.");
        if (deck?.TimeoutSeconds is { } timeout && timeout < ReviewDeckPolicySettings.MinTimeoutSeconds)
            problems.Add($"{prefix}:Deck:TimeoutSeconds {timeout} is below {ReviewDeckPolicySettings.MinTimeoutSeconds}.");
        DeckOutlines(problems, prefix, deck?.Outlines);
        // GitHub #316: what a reviewer deck seeds as questions.
        if (deck?.Questions is { } questions && Antiphon.Server.Application.Review.Deck.ReviewDeckQuestions.Parse(questions) is null)
            problems.Add($"{prefix}:Deck:Questions '{questions}' is not {string.Join(", ", Antiphon.Server.Application.Review.Deck.ReviewDeckQuestions.All)}.");
    }

    /// <summary>
    /// GitHub #314: each Deck:Outlines entry is a reviewer or release deck; its slides are ones that kind makes, each at most once; a
    /// word limit is within the bounds; Files is set only on the change slide.
    /// </summary>
    private static void DeckOutlines(List<string> problems, string prefix, Dictionary<string, List<ReviewDeckOutlineSlideSettings>>? outlines)
    {
        foreach (var (kind, slides) in outlines ?? [])
        {
            var at = $"{prefix}:Deck:Outlines:{kind}";
            var allowed = Antiphon.Server.Application.Review.Deck.ReviewDeckOutline.SlidesOf(kind);
            if (allowed.Count == 0)
            {
                problems.Add($"{at}: only the reviewer and release decks take an outline.");
                continue;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < (slides?.Count ?? 0); i++)
            {
                var slide = slides![i];
                if (slide is null || !allowed.Contains(slide.Slide))
                    problems.Add($"{at}:{i}:Slide '{slide?.Slide}' is not a {kind} deck slide ({string.Join(", ", allowed)}).");
                else if (!seen.Add(slide.Slide))
                    problems.Add($"{at}:{i}:Slide '{slide.Slide}' is listed twice.");
                if (slide?.Words is { } words
                    && (words < Antiphon.Server.Application.Review.Deck.ReviewDeckOutline.MinWords || words > Antiphon.Server.Application.Review.Deck.ReviewDeckOutline.MaxWords))
                    problems.Add($"{at}:{i}:Words {words} is not between {Antiphon.Server.Application.Review.Deck.ReviewDeckOutline.MinWords} and "
                        + $"{Antiphon.Server.Application.Review.Deck.ReviewDeckOutline.MaxWords}.");
                if (slide?.Files is not null && slide.Slide != Antiphon.Server.Application.Review.Deck.ReviewDeckOutline.Change)
                    problems.Add($"{at}:{i}:Files applies only to the change slide.");
            }
        }
    }

    /// <summary>
    /// GitHub #137: <c>LargeSizes</c> may hold <c>none</c> (no size gate) only alone, and <c>SizeExclude</c> may name only
    /// non-production file classes (or <c>none</c> alone) and usable globs. Other bucket names are not refused, so a
    /// never-matching bucket set before <c>none</c> existed keeps working. GitHub #338: <c>SizeCountDeletedFiles</c> is <c>full</c>,
    /// <c>none</c> or <c>weighted:&lt;0..1&gt;</c>.
    /// </summary>
    private static void Size(List<string> problems, string prefix, List<string>? largeSizes, ReviewSizeExcludeSettings? sizeExclude,
        string? countDeletedFiles)
    {
        if (largeSizes is { Count: > 1 } && largeSizes.Any(ReviewSize.IsNone))
            problems.Add($"{prefix}:LargeSizes lists 'none' with size buckets; 'none' must be alone (it turns the size gate off).");
        problems.AddRange(ReviewSize.Problems($"{prefix}:SizeExclude", sizeExclude));
        if (ReviewSize.DeletedProblem($"{prefix}:SizeCountDeletedFiles", countDeletedFiles) is { } deleted)
            problems.Add(deleted);
    }

    private static void VerifyThresholds(List<string> problems, string prefix, double? facts, double? worth, double? advice)
    {
        if (facts is { } f && (double.IsNaN(f) || f is < 0 or > 1))
            problems.Add($"{prefix}:FactsDropBelow must be between 0 and 1.");
        if (worth is { } w && (double.IsNaN(w) || w is < 0 or > 1))
            problems.Add($"{prefix}:WorthSummaryBelow must be between 0 and 1.");
        if (advice is { } a && (double.IsNaN(a) || a is < 0 or > 1))
            problems.Add($"{prefix}:WorthAdviceBelow must be between 0 and 1.");
    }

    /// <summary>GitHub #198: Approval:RationaleDetail is minimal, standard or full; null (the default, standard) passes.</summary>
    private static void RationaleDetail(List<string> problems, string prefix, ReviewApprovalSettings? approval)
    {
        if (approval?.RationaleDetail is { } value && ReviewApprovalDetail.Parse(value) is null)
            problems.Add($"{prefix}:Approval:RationaleDetail '{value}' is not {string.Join(", ", ReviewApprovalDetail.Levels)}.");
    }

    /// <summary>GitHub #153: RoutedGrouping is split, absorb or merge; null (a repo that leaves it unset) passes.</summary>
    private static void RoutedGrouping(List<string> problems, string prefix, string? value)
    {
        if (value is not null && ReviewRoutedGrouping.Parse(value) is null)
            problems.Add($"{prefix}:RoutedGrouping '{value}' is not {string.Join(", ", ReviewRoutedGrouping.All)}.");
    }

    /// <summary>GitHub #163: BaseMovedScope is interdiff or full; null (a repo that leaves it unset) passes.</summary>
    private static void BaseMovedScope(List<string> problems, string prefix, string? value)
    {
        if (value is not null && ReviewBaseMovedScope.Parse(value) is null)
            problems.Add($"{prefix}:BaseMovedScope '{value}' is not {string.Join(", ", ReviewBaseMovedScope.All)}.");
    }

    /// <summary>
    /// GitHub #280: each queue filter has a name (unique, case ignored), a query that reads, <c>on</c> or <c>off</c> as its default, and a
    /// short icon name when it has one.
    /// </summary>
    public static IEnumerable<string> QueueFilterProblems(string prefix, IReadOnlyList<ReviewQueueFilterSettings>? filters)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < (filters?.Count ?? 0); i++)
        {
            var filter = filters![i];
            var at = $"{prefix}:{i}";
            if (filter is null)
            {
                yield return $"{at} is empty.";
                continue;
            }

            if (string.IsNullOrWhiteSpace(filter.Name))
                yield return $"{at}:Name is required.";
            else if (filter.Name.Trim().Length > 60)
                yield return $"{at}:Name '{filter.Name}' is longer than 60 characters.";
            else if (filter.Name.Contains(','))
                yield return $"{at}:Name '{filter.Name}' has a comma; the UI keeps the chips that are on in the URL, comma-separated.";
            else if (!names.Add(filter.Name.Trim()))
                yield return $"{at}:Name '{filter.Name}' is used by an earlier filter.";
            if (string.IsNullOrWhiteSpace(filter.Query))
                yield return $"{at}:Query is required.";
            else if (filter.Query.Length > 1000)
                yield return $"{at}:Query is longer than 1000 characters.";
            else if (ReviewRunQuery.Problem(filter.Query) is { } problem)
                yield return $"{at}:Query '{filter.Query}': {problem}";
            if (filter.Default is not (ReviewQueueFilterSettings.On or ReviewQueueFilterSettings.Off))
                yield return $"{at}:Default '{filter.Default}' is not on or off.";
            if (filter.Icon is { } icon && (icon.Length > 30 || !icon.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')))
                yield return $"{at}:Icon '{icon}' is not a short icon name (letters, digits and -).";
        }
    }

    /// <summary>
    /// GitHub #281: each queue section has a short, unique name and either a query that reads or a known built-in (listed once), and an
    /// order between -1000 and 1000. A viewer's own sections (<paramref name="personal"/>) cannot name a built-in.
    /// </summary>
    public static IEnumerable<string> QueueSectionProblems(string prefix, IReadOnlyList<ReviewQueueSectionSettings>? sections, bool personal = false)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var builtIns = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < (sections?.Count ?? 0); i++)
        {
            var section = sections![i];
            var at = $"{prefix}:{i}";
            if (section is null)
            {
                yield return $"{at} is empty.";
                continue;
            }

            if (string.IsNullOrWhiteSpace(section.Name))
                yield return $"{at}:Name is required.";
            else if (section.Name.Trim().Length > 60)
                yield return $"{at}:Name '{section.Name}' is longer than 60 characters.";
            else if (section.Name.Contains(','))
                yield return $"{at}:Name '{section.Name}' has a comma; the UI keeps collapsed and hidden sections in the URL, comma-separated.";
            else if (!names.Add(section.Name.Trim()))
                yield return $"{at}:Name '{section.Name}' is used by an earlier section.";
            if (section.BuiltIn is { } builtIn)
            {
                if (personal)
                    yield return $"{at}:BuiltIn is set; a person's own section is a query.";
                else if (!ReviewQueueSectionSettings.BuiltIns.Contains(builtIn))
                    yield return $"{at}:BuiltIn '{builtIn}' is not {string.Join(", ", ReviewQueueSectionSettings.BuiltIns)}.";
                else if (!builtIns.Add(builtIn))
                    yield return $"{at}:BuiltIn '{builtIn}' is set by an earlier section.";
                if (!string.IsNullOrWhiteSpace(section.Query))
                    yield return $"{at} sets both BuiltIn and Query; a built-in section takes the runs no other section took.";
                if (section.Repeat)
                    yield return $"{at}:Repeat is set on a built-in section, which takes only the runs left over.";
            }
            else if (string.IsNullOrWhiteSpace(section.Query))
                yield return $"{at}:Query is required (or BuiltIn: {string.Join(", ", ReviewQueueSectionSettings.BuiltIns)}).";
            else if (section.Query.Length > 1000)
                yield return $"{at}:Query is longer than 1000 characters.";
            else if (ReviewRunQuery.Problem(section.Query) is { } problem)
                yield return $"{at}:Query '{section.Query}': {problem}";
            if (section.Order is < -1000 or > 1000)
                yield return $"{at}:Order {section.Order} is not between -1000 and 1000.";
        }
    }

    /// <summary>
    /// GitHub #278: SummaryShape is default, compact or layout; null (unset, or a repo that leaves it unset) passes. The SummaryLayout,
    /// when set, has usable titles, known sections that keep each comment's required block, and plain emoji.
    /// </summary>
    private static void SummaryShape(List<string> problems, string prefix, string? value, ReviewSummaryLayoutSettings? layout)
    {
        if (value is not null && ReviewCompactSummary.ParseShape(value) is null)
            problems.Add($"{prefix}:SummaryShape '{value}' is not {ReviewCompactSummary.Default}, {ReviewCompactSummary.Compact} or {ReviewSummaryLayout.Shape}.");
        problems.AddRange(ReviewSummaryLayout.Problems(prefix, layout));
    }

    /// <summary>GitHub #114: ShowCost, CostCurrencySymbol and CostLayout; null (a repo that leaves one unset) passes.</summary>
    private static void CostDisplay(List<string> problems, string prefix, string? showCost, string? symbol, string? layout,
        int? turnsWarnAt = null)
    {
        // GitHub #201: the turn count at which a reviewer call is called out; 0 calls out capped calls only.
        if (turnsWarnAt is < 0)
            problems.Add($"{prefix}:CostTurnsWarnAt must not be negative; 0 calls out capped calls only.");
        if (showCost is not null && ReviewCostDisplay.ParseMode(showCost) is null)
            problems.Add($"{prefix}:ShowCost '{showCost}' is not off, summary or footer.");
        if (symbol is not null && ReviewCostDisplay.CurrencySymbolProblem(symbol) is { } bad)
            problems.Add($"{prefix}:CostCurrencySymbol {bad}.");
        if (layout is not null && ReviewCostDisplay.ParseLayout(layout) is null)
            problems.Add($"{prefix}:CostLayout '{layout}' is not compact or table.");
    }

    private static void Check(List<string> problems, string prefix, IReadOnlyList<ReviewSimpleChangeRule>? rules, ReviewFactsSettings? facts,
        ReviewNoHumanSettings? noHuman)
    {
        for (var i = 0; i < (rules?.Count ?? 0); i++)
        {
            var rule = rules![i];
            var key = $"{prefix}:SimpleChange:{i}";
            if (ReviewRationaleTemplate.Problem(rule.Rationale) is { } template)
                problems.Add($"{key}:Rationale (rule '{rule.Id}') {template}.");
            RequireFacts(problems, $"{key}:RequireFacts", rule.RequireFacts);
            KeyBounds(problems, key, rule);
            // GitHub #365: a blank lane check id names no check.
            for (var c = 0; c < (rule.Checks?.Count ?? 0); c++)
            {
                if (string.IsNullOrWhiteSpace(rule.Checks![c]))
                    problems.Add($"{key}:Checks:{c} (rule '{rule.Id}') is empty; name a check id, or remove the entry.");
            }
        }

        if (facts is not null)
        {
            for (var i = 0; i < facts.PathPatterns.Count; i++)
            {
                if (ReviewPathFacts.Problem(facts.PathPatterns[i]) is { } path)
                    problems.Add($"{prefix}:Facts:PathPatterns:{i} {path}.");
            }

            if (facts.ChangeTicketPattern is { } ticket && (string.IsNullOrWhiteSpace(ticket) ? "is empty; leave it unset to look for none" : ReviewChangeTicket.Problem(ticket)) is { } bad)
                problems.Add($"{prefix}:Facts:ChangeTicketPattern {bad}.");
        }

        if (noHuman is not null)
        {
            if (ReviewRationaleTemplate.Problem(noHuman.Rationale) is { } template)
                problems.Add($"{prefix}:NoHuman:Rationale {template}.");
            RequireFacts(problems, $"{prefix}:NoHuman:RequireFacts", noHuman.RequireFacts);
        }
    }

    /// <summary>GitHub #365: a bound with no key, with Min above Max, or with MaxFactor below 1 could never be met as written.</summary>
    private static void KeyBounds(List<string> problems, string key, ReviewSimpleChangeRule rule)
    {
        for (var i = 0; i < (rule.KeyBounds?.Count ?? 0); i++)
        {
            var bound = rule.KeyBounds![i];
            var at = $"{key}:KeyBounds:{i}";
            if (bound is null || string.IsNullOrWhiteSpace(bound.Key))
            {
                problems.Add($"{at}:Key (rule '{rule.Id}') is empty; name the dotted key the bound applies to.");
                continue;
            }

            if (bound.Min > bound.Max)
                problems.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"{at} (rule '{rule.Id}', key {bound.Key}) has Min {bound.Min} above Max {bound.Max}, so no value could pass."));
            if (bound.MaxFactor < 1)
                problems.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"{at}:MaxFactor (rule '{rule.Id}', key {bound.Key}) is {bound.MaxFactor}; it must be at least 1."));
        }
    }

    private static void RequireFacts(List<string> problems, string key, Dictionary<string, List<string>>? required)
    {
        foreach (var (fact, allowed) in required ?? [])
        {
            if (string.IsNullOrWhiteSpace(fact))
                problems.Add($"{key} has an empty fact name.");
            else if (allowed is null || !allowed.Any(a => !string.IsNullOrWhiteSpace(a)))
                problems.Add($"{key}:{fact} lists no allowed value, so it could never pass; list the values that need no person.");
        }
    }
}
