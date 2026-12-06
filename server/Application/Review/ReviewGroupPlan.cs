using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #153: what to plan. <see cref="CheckIds"/> or <see cref="Categories"/> narrow the instance catalogue (seeds and
/// instance checks; every active check when both are empty). <see cref="Repo"/> picks the per-repo policy. <see cref="Grouping"/>
/// is the routed grouping to mark as proposed (the policy's own is always planned too). <see cref="PrefixTokens"/> is the assumed
/// shared pack prefix per reviewer (default <c>Review:Policy:PackDiffTokenBudget</c>) and <see cref="OutputTokens"/> the assumed
/// answer size (default <see cref="ReviewGroupPlanner.DefaultOutputTokens"/>).
/// </summary>
public sealed record ReviewGroupPlanRequest(
    IReadOnlyList<string>? CheckIds = null,
    IReadOnlyList<string>? Categories = null,
    string? Repo = null,
    string? Grouping = null,
    int? PrefixTokens = null,
    int? OutputTokens = null);

/// <summary>
/// One planned reviewer: its checks and categories, the categories a route moved into it, its tier and route, the chain fallback
/// tier, the provider and model it resolves to, its token estimate and its estimated cost. <see cref="EstimatedCostUsd"/> is null
/// (unknown) when no <c>Review:Providers:&lt;provider&gt;:Prices</c> row prices the model; <see cref="PriceSource"/> says which row
/// priced it or why none did.
/// </summary>
public sealed record ReviewGroupPlanGroup(
    string Key,
    IReadOnlyList<string> CheckIds,
    IReadOnlyList<string> Categories,
    IReadOnlyList<string>? RoutedFrom,
    bool Bypass,
    string Tier,
    string Route,
    string? ChainFallback,
    string? Provider,
    string? Model,
    int SuffixTokens,
    long InputTokens,
    long OutputTokens,
    decimal? EstimatedCostUsd,
    string PriceSource);

/// <summary>One grouping's plan: its reviewers and their total estimated cost (null when any reviewer could not be priced).</summary>
public sealed record ReviewGroupPlan(string Grouping, bool Effective, IReadOnlyList<ReviewGroupPlanGroup> Groups, decimal? EstimatedCostUsd,
    decimal PricedCostUsd, int UnpricedGroups)
{
    public int Reviewers => Groups.Count;
}

/// <summary>GitHub #153: the projected group plan for a check set, one plan per routed grouping, with the assumptions behind the estimate.</summary>
public sealed record ReviewGroupPlanResponse(
    string? Repo,
    string PolicySource,
    string EffectiveGrouping,
    int Checks,
    int RoutedChecks,
    int PrefixTokens,
    int OutputTokens,
    string Transport,
    IReadOnlyList<ReviewGroupPlan> Plans,
    IReadOnlyList<string> Problems);

/// <summary>
/// GitHub #153: projects the reviewer groups a check set gets under each routed grouping (<c>split</c>, <c>absorb</c>,
/// <c>merge</c>), the model each group resolves to, and an estimated cost per group from the GitHub #152 price table, so the cost
/// of a routing change is visible before it is deployed. It never calls a model. The estimate prices
/// <c>prefix + group suffix</c> input tokens and the assumed output tokens at the price row's rates (cache rates are not
/// modelled); a model with no price row is reported as unknown, never guessed. Pure.
/// </summary>
public static class ReviewGroupPlanner
{
    public const int DefaultOutputTokens = 2_000;

    public static ReviewGroupPlanResponse Plan(IReadOnlyList<ReviewCheck> checks, ReviewGroupPlanRequest request, ReviewPolicySettings policy,
        ReviewReviewerSettings? reviewers, ReviewAgentSettings agents, IReadOnlyDictionary<string, ReviewProviderPriceSettings>? prices,
        ReviewCompletionSettings? completions, bool perCheck = false)
    {
        var repo = string.IsNullOrWhiteSpace(request.Repo) ? null : request.Repo.Trim();
        var effective = repo is null ? new ReviewEffectivePolicy(policy, "instance") : policy.ForRepo(repo);
        var current = ReviewRoutedGrouping.Parse(effective.Policy.RoutedGrouping) ?? ReviewRoutedGrouping.Split;
        var problems = new List<string>();
        if (request.Grouping is { } asked && ReviewRoutedGrouping.Parse(asked) is null)
            problems.Add($"grouping '{asked}' is not {string.Join(", ", ReviewRoutedGrouping.All)}; planned every grouping.");

        var ids = request.CheckIds?.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        var categories = request.Categories?.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        var selected = checks.Where(c => c.IsActive && (ids.Count == 0 || ids.Contains(c.Id)) && (categories.Count == 0 || categories.Contains(c.Category)))
            .OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
        foreach (var missing in ids.Where(id => selected.All(c => !string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase))).Order(StringComparer.Ordinal))
            problems.Add($"check '{missing}' is not an active check in the instance catalogue.");

        var routes = ReviewModelRouting.ResolveAll(selected, reviewers);
        problems.AddRange(ReviewModelRouting.Problems(routes, selected, agents,
            completions is null ? null : chain => completions.Chains.TryGetValue(chain, out var entries) && entries.Count > 0));

        var prefix = Math.Max(0, request.PrefixTokens ?? effective.Policy.PackDiffTokenBudget);
        var output = Math.Max(0, request.OutputTokens ?? DefaultOutputTokens);
        var isCli = ReviewAgentTransports.IsKnown(agents.Transport) && ReviewAgentTransports.IsCli(agents.Transport);
        var plans = ReviewRoutedGrouping.All.Select(grouping =>
        {
            var groups = ReviewGrouping.Group(selected, effective.Policy.EffectiveBypassCategories, effective.Policy.GroupTokenBudget,
                effective.Policy.OwnGroupChecks, routes, grouping, agents.EffectiveTiers);
            if (perCheck)
                groups = ReviewGrouping.PerCheck(groups, selected, routes);
            var rows = groups.Select(g => Row(g, selected, prefix, output, agents, isCli, repo ?? "", prices, completions)).ToList();
            var unpriced = rows.Count(r => r.EstimatedCostUsd is null);
            var priced = rows.Sum(r => r.EstimatedCostUsd ?? 0m);
            return new ReviewGroupPlan(grouping, grouping == current, rows, unpriced == 0 ? priced : null, priced, unpriced);
        }).ToList();

        return new ReviewGroupPlanResponse(repo, effective.Source, current, selected.Count, routes.Count, prefix, output,
            isCli ? ReviewAgentTransports.Cli : ReviewAgentTransports.Delegation, plans, problems);
    }

    private static ReviewGroupPlanGroup Row(ReviewGroup group, IReadOnlyList<ReviewCheck> checks, int prefix, int output, ReviewAgentSettings agents,
        bool isCli, string repo, IReadOnlyDictionary<string, ReviewProviderPriceSettings>? prices, ReviewCompletionSettings? completions)
    {
        var categories = group.CheckIds.Select(id => checks.First(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase)).Category)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();
        var (provider, model, note) = Resolve(group, agents, isCli, repo, completions);
        var input = (long)prefix + group.Tokens;
        decimal? cost = null;
        var source = note;
        if (provider is not null && prices is not null && prices.TryGetValue(provider, out var table) && table is not null)
        {
            var row = table.Find(model);
            var key = model;
            if (row is null)
            {
                row = table.Find(ReviewProviderPriceSettings.AnyModel);
                key = ReviewProviderPriceSettings.AnyModel;
            }

            if (row is not null)
            {
                cost = (input * row.Input + output * row.Output) / 1_000_000m;
                source = $"price table {provider}:{key}";
            }
            else
            {
                source = $"no price row for {provider}:{model ?? "(default model)"}";
            }
        }
        else if (provider is not null)
        {
            source = $"no price table for {provider}";
        }

        return new ReviewGroupPlanGroup(group.Key, group.CheckIds, categories, group.RoutedFrom, group.Bypass, group.Tier, group.EffectiveRoute.Describe(),
            group.ChainFallback, provider, model, group.Tokens, input, output, cost, source);
    }

    /// <summary>
    /// The provider id a price row is keyed by and the model a group resolves to: a chain's first entry and that provider's model,
    /// else the CLI profile and its model for the group's tier, else (delegation) the agent kind and level, which no price row covers.
    /// </summary>
    private static (string? Provider, string? Model, string Note) Resolve(ReviewGroup group, ReviewAgentSettings agents, bool isCli, string repo,
        ReviewCompletionSettings? completions)
    {
        if (group.Chain is { } chain)
        {
            var entry = completions is not null && completions.Chains.TryGetValue(chain, out var entries) ? entries.FirstOrDefault() : null;
            if (entry is null)
                return (null, null, $"chain '{chain}' is not configured");
            var model = completions!.Providers.TryGetValue(entry.Provider, out var provider) ? provider.Model : null;
            return (entry.Provider, model, $"chain '{chain}' entry 0");
        }

        if (isCli)
        {
            var (name, _) = agents.CliProfileFor(null, group.Key, repo, group.Profile);
            var profile = ReviewCliProfiles.Find(name) ?? ReviewCliProfiles.Default;
            var model = agents.CliModelFor(profile, group.Tier).Value;
            return (profile.Provider, model.Length == 0 ? null : model, $"cli profile {profile.Name}");
        }

        return (null, $"{agents.KindFor(group.Profile)} {agents.ResolveLevel(group.Tier).Value}",
            "delegation reviewers have no price row; estimate unknown");
    }
}
