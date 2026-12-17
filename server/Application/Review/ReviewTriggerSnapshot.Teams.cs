using System.Collections.Concurrent;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Review;

public sealed partial class ReviewTriggerSnapshot
{
    private readonly ConcurrentDictionary<(string Host, string Team, string Login), CacheEntry<bool>> _membership = new();
    private readonly ConcurrentDictionary<string, CacheEntry<LayerTeam>> _layerTeams = new();

    private sealed record CacheEntry<T>(DateTimeOffset Expires, Lazy<Task<T>> Value);
    public sealed record LayerTeam(string? Team, string? Source);

    public LayerTeam EffectiveLayerTeam(Snapshot snapshot, string id) =>
        snapshot.ById(id)?.LayerTeam is { } team ? new(team, "explicit") : CachedLayerTeam(id) ?? new(null, null);

    /// <summary>The layer team read from CODEOWNERS, or null when it has not been read (or the read failed).</summary>
    private LayerTeam? CachedLayerTeam(string id) =>
        _layerTeams.TryGetValue(id, out var entry) && entry.Value.IsValueCreated
            && entry.Value.Value.IsCompletedSuccessfully ? entry.Value.Value.Result : null;

    /// <summary>GitHub #271: the repo's layer team when it is known (set on the repo, or read from CODEOWNERS), else null.</summary>
    private LayerTeam? KnownLayerTeam(ReviewTriggerRepository repo) =>
        repo.LayerTeam is { } team ? new(team, "explicit") : CachedLayerTeam(repo.RepositoryId);

    public async Task<LayerTeam> LayerTeamAsync(Snapshot snapshot, ReviewPollingRepo repo, string id, CancellationToken ct)
    {
        if (snapshot.ById(id)?.LayerTeam is { } team)
            return new(team, "explicit");
        if (id.Length == 0)
            return new(null, null);
        try
        {
            return await CachedAsync(_layerTeams, id, TimeSpan.FromDays(1), async () =>
            {
                if (await DefaultBranchOwnersAsync(repo, id, ct) is { } owners)
                {
                    var catchAll = owners.Rules.LastOrDefault(rule => rule.Pattern == "*");
                    var owner = catchAll?.Owners.FirstOrDefault();
                    return new LayerTeam(owner is not null && owner.StartsWith('@') && NormalizeTeam(owner) is { } slug
                        ? slug : null, owners.Location);
                }
                return new LayerTeam(null, null);
            });
        }
        catch (CodeHostException ex)
        {
            logger.LogWarning(ex, "Could not read the layer team for {Repo}", repo.Repo);
            return new(null, null);
        }
    }

    /// <summary>
    /// GitHub #323: how long the default branch's CODEOWNERS copy in the store is used before the branch and the file are read again. A
    /// push to the default branch that touches CODEOWNERS drops it at once (<see cref="RefreshLayerTeamAsync"/>).
    /// </summary>
    internal static readonly TimeSpan DefaultBranchOwnersTtl = TimeSpan.FromDays(1);

    internal static string DefaultBranchOwnersKey(string repositoryId) => $"{repositoryId}#default-branch";

    /// <summary>
    /// The CODEOWNERS file on the repo's default branch (null: none, or files cannot be read). GitHub #323: with a store it is kept (the
    /// file, or that there is none, with the tip SHA it was read at) for <see cref="DefaultBranchOwnersTtl"/>, so a restart reads neither
    /// the branch nor the file. A failed read throws and keeps nothing.
    /// </summary>
    private async Task<ReviewCodeOwners.OwnerFile?> DefaultBranchOwnersAsync(ReviewPollingRepo repo, string id, CancellationToken ct)
    {
        if (store is not null && await store.GetAsync(ReviewCodeOwners.StoreNamespace, DefaultBranchOwnersKey(id), ct) is { } kept
            && kept.Json<ReviewCodeOwners.StoredOwnerFile>() is { } file)
            return ReviewCodeOwners.FileOf(file);
        await using var scope = scopes.CreateAsyncScope();
        var binding = scope.ServiceProvider.GetRequiredService<CodeHostRouter>().Resolve(repo.Host, repo.Repo, null, null, null);
        if (!binding.Host.Capabilities.CanReadFiles
            || await binding.Host.ReadTemplateEvidenceAsync(binding.Target, CodeHostTemplateEvidence.DefaultBranch, "", ct)
                is not { Count: > 0 } branches)
            return null;
        var target = binding.Target with { Repository = CodeHostRepositoryIdentity.Parse(id) };
        var branch = await binding.Host.GetBranchStateAsync(target, branches[0], branches[0], ct);
        if (store is null)
            return await OwnerFileAsync(binding with { Target = target }, branch.BaseTipSha, ct);
        var owners = await ReviewCodeOwners.ReadRulesStrictAsync(binding with { Target = target }, branch.BaseTipSha, store, ct);
        await store.PutAsync(ReviewCodeOwners.StoreNamespace, DefaultBranchOwnersKey(id),
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new ReviewCodeOwners.StoredOwnerFile(owners?.Location, owners?.Text)),
            new LocalStorePut(DefaultBranchOwnersTtl, branch.BaseTipSha), ct);
        return owners;
    }

    public async Task<bool> IsTeamMemberAsync(ReviewPollingRepo repo, string team, string login, CancellationToken ct)
    {
        if (NormalizeTeam(team) is not { } slug || string.IsNullOrWhiteSpace(login))
            return false;
        await using var scope = scopes.CreateAsyncScope();
        var binding = scope.ServiceProvider.GetRequiredService<CodeHostRouter>().Resolve(repo.Host, repo.Repo, null, null, null);
        if (!binding.Host.Capabilities.CanReadTeamMembership)
            return false;
        var parts = slug.Split('/');
        return await CachedAsync(_membership, (binding.Target.HostId, slug, login.ToLowerInvariant()),
            TimeSpan.FromHours(6), () => binding.Host.IsTeamMemberAsync(binding.Target, parts[0], parts[1], login, ct));
    }

    public async Task<IReadOnlyList<ReviewTriggerRule>> RulesAsync(Snapshot snapshot, ReviewPollingRepo repo,
        string id, string author, CancellationToken ct)
    {
        snapshot = await RefreshRepoFileAsync(snapshot, repo, id, ct);
        // GitHub #271: a layer-team selector needs the layer team read before rules are matched against it.
        var layer = snapshot.Rules.Any(rule => !rule.Deleted && rule.Settings.Selector?.LayerTeam is not null)
            ? await LayerTeamAsync(snapshot, repo, id, ct) : null;
        var teams = snapshot.Rules.Where(rule => !rule.Deleted && rule.Origin.Scope == ReviewTriggerScope.Team
            && (rule.Settings.Selector is null || rule.Settings.Selector.Matches(snapshot.ById(id), layer?.Team))).ToArray();
        if (teams.Length == 0)
            return Rules(snapshot, repo, id, author);
        layer ??= teams.Any(AppliesAsLayer) ? await LayerTeamAsync(snapshot, repo, id, ct) : new LayerTeam(null, null);
        var rules = Rules(snapshot, repo, id, author).Where(rule => rule.Origin.Scope != ReviewTriggerScope.Team).ToList();
        foreach (var team in teams)
        {
            var isLayer = AppliesAsLayer(team) && team.Origin.Key == layer.Team;
            var isAuthor = team.Settings.AppliesTo?.Contains("authors") == true
                && !isLayer && await IsTeamMemberAsync(repo, team.Origin.Key, author, ct);
            var isOwner = team.Settings.AppliesTo?.Contains("owners") == true;
            if (isLayer || isAuthor || isOwner)
                rules.Add(team with { IsLayerTeam = isLayer, OwnerOnly = !isLayer && !isAuthor });
        }
        return rules;
    }

    internal void MembershipChanged(ReviewWebhookEvent evt)
    {
        var org = ReviewWebhookEvents.Str(evt.Payload, "organization", "login") ?? ReviewWebhookEvents.Str(evt.Payload, "team", "organization", "login");
        // GitHub #235: an organization member event drops every cached membership of that member in the organization.
        if (evt.EventType == "organization")
        {
            var member = ReviewWebhookEvents.Str(evt.Payload, "membership", "user", "login");
            if (org is null)
                return;
            foreach (var key in _membership.Keys)
                if (key.Team.StartsWith(org + "/", StringComparison.OrdinalIgnoreCase)
                    && (member is null || key.Login.Equals(member, StringComparison.OrdinalIgnoreCase)))
                    _membership.TryRemove(key, out _);
            return;
        }

        var slug = ReviewWebhookEvents.Str(evt.Payload, "team", "slug");
        if (org is null || slug is null)
            return;
        var team = NormalizeTeam($"{org}/{slug}");
        var login = ReviewWebhookEvents.Str(evt.Payload, "member", "login");
        // A rename webhook may omit the old slug. Invalidate the organization's cached memberships.
        foreach (var key in _membership.Keys)
            if (evt.EventType == "team" ? key.Team.StartsWith(org + "/", StringComparison.OrdinalIgnoreCase)
                : key.Team == team && key.Login.Equals(login, StringComparison.OrdinalIgnoreCase))
                _membership.TryRemove(key, out _);
    }

    private static bool AppliesAsLayer(ReviewTriggerRule rule) =>
        rule.Settings.AppliesTo is null or ["authors"] || rule.Settings.AppliesTo.Contains("layer");

    internal async Task RefreshLayerTeamAsync(ReviewTriggerRoute route, ReviewTriggerAction action, ReviewWebhookEvent evt, CancellationToken ct)
    {
        if (action.Branch != ReviewWebhookEvents.Str(evt.Payload, "repository", "default_branch")
            || !ReviewWebhookEvents.TouchesCodeOwners(evt.Payload))
            return;
        _layerTeams.TryRemove(route.RepositoryId, out _);
        store?.Delete(ReviewCodeOwners.StoreNamespace, DefaultBranchOwnersKey(route.RepositoryId));
        var snapshot = await GetAsync(ct);
        // GitHub #271: a repo enrolled (or enrollable) by a layer-team selector is reconciled against the new layer team at once.
        var enrollsByLayer = snapshot.ById(route.RepositoryId) is { } row && EnrollsByLayerTeam(snapshot, row);
        if (enrollsByLayer || route.Enrolled && snapshot.Rules.Any(rule => !rule.Deleted && rule.Origin.Scope == ReviewTriggerScope.Team
            && AppliesAsLayer(rule)))
            await LayerTeamAsync(snapshot, route.Repo, route.RepositoryId, ct);
        if (enrollsByLayer)
            await ReloadAsync(ct);
    }

    public static string? NormalizeTeam(string team)
    {
        var parts = team.Trim().TrimStart('@').Split('/');
        return parts is [{ Length: > 0 }, { Length: > 0 }]
            && parts.All(part => part.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'))
            ? string.Join('/', parts).ToLowerInvariant() : null;
    }

    private async Task<T> CachedAsync<TKey, T>(ConcurrentDictionary<TKey, CacheEntry<T>> cache, TKey key,
        TimeSpan ttl, Func<Task<T>> read) where TKey : notnull
    {
        var now = time.GetUtcNow();
        var candidate = new CacheEntry<T>(now + ttl, new(read));
        var entry = cache.AddOrUpdate(key, candidate, (_, previous) => previous.Expires > now ? previous : candidate);
        try
        {
            return await entry.Value.Value;
        }
        catch
        {
            cache.TryRemove(new KeyValuePair<TKey, CacheEntry<T>>(key, entry));
            throw;
        }
    }
}
