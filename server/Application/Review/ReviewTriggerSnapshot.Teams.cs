using System.Collections.Concurrent;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Review;

public sealed partial class ReviewTriggerSnapshot
{
    private readonly ConcurrentDictionary<(string Host, string Team, string Login), CacheEntry<bool>> _membership = new();
    private readonly ConcurrentDictionary<string, LayerTeamEntry> _layerTeams = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _ownerGates = new(StringComparer.Ordinal);

    private sealed record CacheEntry<T>(DateTimeOffset Expires, Lazy<Task<T>> Value);
    public sealed record LayerTeam(string? Team, string? Source);

    /// <summary>CARD-2575: the layer team read from CODEOWNERS until <paramref name="Due"/>; a null team: the last check failed (unknown).</summary>
    private sealed record LayerTeamEntry(DateTimeOffset Due, LayerTeam? Team);

    public LayerTeam EffectiveLayerTeam(Snapshot snapshot, string id) =>
        snapshot.ById(id)?.LayerTeam is { } team ? new(team, "explicit") : CachedLayerTeam(id) ?? new(null, null);

    /// <summary>The layer team read from CODEOWNERS, or null when it has not been read (or the read failed).</summary>
    private LayerTeam? CachedLayerTeam(string id) => _layerTeams.TryGetValue(id, out var entry) ? entry.Team : null;

    /// <summary>GitHub #271: the repo's layer team when it is known (set on the repo, or read from CODEOWNERS), else null.</summary>
    private LayerTeam? KnownLayerTeam(ReviewTriggerRepository repo) =>
        repo.LayerTeam is { } team ? new(team, "explicit") : CachedLayerTeam(repo.RepositoryId);

    /// <summary>
    /// The repo's layer team: set on the repo, else the catch-all owner in its default branch's CODEOWNERS. CARD-2575: the CODEOWNERS answer
    /// is kept in memory only until its check is due (<see cref="DefaultBranchOwnersRecheck"/> after it was read, also across a restart), and
    /// one read at a time per repository refreshes it, serialized with a push's invalidation. A failed check leaves the team unknown.
    /// </summary>
    public async Task<LayerTeam> LayerTeamAsync(Snapshot snapshot, ReviewPollingRepo repo, string id, CancellationToken ct)
    {
        if (snapshot.ById(id)?.LayerTeam is { } team)
            return new(team, "explicit");
        if (id.Length == 0)
            return new(null, null);
        if (FreshLayerTeam(id) is { } fresh)
            return fresh.Team ?? new(null, null);
        var gate = OwnerGate(id);
        await gate.WaitAsync(ct);
        try
        {
            if (FreshLayerTeam(id) is { } current)
                return current.Team ?? new(null, null);
            var read = await DefaultBranchOwnersAsync(repo, id, ct);
            var known = read.Known ? TeamOf(read.File) : null;
            _layerTeams[id] = new(read.Due, known);
            return known ?? new(null, null);
        }
        catch (CodeHostException ex)
        {
            _layerTeams.TryRemove(id, out _);
            logger.LogWarning(ex, "Could not read the layer team for {Repo}", repo.Repo);
            return new(null, null);
        }
        finally
        {
            gate.Release();
        }
    }

    private LayerTeamEntry? FreshLayerTeam(string id) =>
        _layerTeams.TryGetValue(id, out var entry) && entry.Due > time.GetUtcNow() ? entry : null;

    /// <summary>CARD-2575: serializes a repository's default-branch CODEOWNERS read with a push's invalidation of it.</summary>
    private SemaphoreSlim OwnerGate(string id) => _ownerGates.GetOrAdd(id, _ => new(1, 1));

    private static LayerTeam TeamOf(ReviewCodeOwners.OwnerFile? owners)
    {
        if (owners is null)
            return new(null, null);
        var catchAll = owners.Rules.LastOrDefault(rule => rule.Pattern == "*");
        var owner = catchAll?.Owners.FirstOrDefault();
        return new(owner is not null && owner.StartsWith('@') && NormalizeTeam(owner) is { } slug ? slug : null, owners.Location);
    }

    /// <summary>
    /// GitHub #323, CARD-2575: how long the default branch's CODEOWNERS answer is used before it is checked again. The store keeps the copy
    /// for the namespace's time to live, so the check can be conditional. A push to the default branch that may have changed CODEOWNERS
    /// drops it at once (<see cref="InvalidateOwnerFilesAsync"/>).
    /// </summary>
    internal static readonly TimeSpan DefaultBranchOwnersRecheck = TimeSpan.FromDays(1);

    internal static string DefaultBranchOwnersKey(string repositoryId) => $"{repositoryId}#default-branch";

    /// <summary>What a check found: the file (null: none), whether it is known (false: the check failed), and when to check again.</summary>
    private sealed record DefaultOwners(ReviewCodeOwners.OwnerFile? File, bool Known, DateTimeOffset Due);

    /// <summary>
    /// CARD-2575: the stored default-branch copy: the winning location and its text (none: no CODEOWNERS), its ETag as the entry's version,
    /// and after a failed check the time to check again (until then the copy only validates the next check).
    /// </summary>
    private sealed record StoredDefaultOwners(string? Location, string? Text, DateTimeOffset? RetryAt = null);

    private sealed record DefaultRead(string? Location, string? Text, string? ETag);

    /// <summary>
    /// The CODEOWNERS file on the repo's default branch. GitHub #323, CARD-2575: with a store, the copy (the file, or that there is none) is
    /// used until its check is due, then revalidated with its ETag sent only to the location that issued it, probing the locations in
    /// order. Each successful check is stored again (a 304 included). A failed check with a copy kept stores a retry time a day out and
    /// leaves the team unknown until then; a failed check with nothing kept throws and stores nothing. A host without a default-branch
    /// read, or no store, reads the file at the branch tip as before.
    /// </summary>
    private async Task<DefaultOwners> DefaultBranchOwnersAsync(ReviewPollingRepo repo, string id, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var key = DefaultBranchOwnersKey(id);
        LocalStoreEntry? kept = null;
        StoredDefaultOwners? stored = null;
        if (store is not null && await store.GetAsync(ReviewCodeOwners.StoreNamespace, key, ct) is { } entry
            && entry.Json<StoredDefaultOwners>() is { } value)
        {
            (kept, stored) = (entry, value);
            // A failed check's retry time comes before age: the copy it kept is a validator, not an answer.
            if (value.RetryAt is { } retry)
            {
                if (now < retry)
                    return new(null, false, retry);
            }
            else if (entry.Info.Created + DefaultBranchOwnersRecheck is var due && now < due)
                return new(FileOf(value.Location, value.Text), true, due);
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var binding = scope.ServiceProvider.GetRequiredService<CodeHostRouter>().Resolve(repo.Host, repo.Repo, null, null, null);
            if (!binding.Host.Capabilities.CanReadFiles)
                return new(null, true, now + DefaultBranchOwnersRecheck);
            var target = binding.Target with { Repository = CodeHostRepositoryIdentity.Parse(id) };
            if (store is not null)
            {
                string? priorLocation = null;
                CodeHostFileVersion? prior = null;
                if (stored is { Location: { } location, Text: { } text } && IsETag(kept!.Info.Version))
                    (priorLocation, prior) = (location, new CodeHostFileVersion(text, kept.Info.Version));
                if (await ReadDefaultOwnersAsync(binding.Host, target, priorLocation, prior, ct) is { } read)
                {
                    await PutDefaultOwnersAsync(key, new(read.Location, read.Text), new(Version: IsETag(read.ETag) ? read.ETag : null), ct);
                    return new(FileOf(read.Location, read.Text), true, now + DefaultBranchOwnersRecheck);
                }
            }

            if (await binding.Host.ReadTemplateEvidenceAsync(binding.Target, CodeHostTemplateEvidence.DefaultBranch, "", ct)
                is not { Count: > 0 } branches)
                return new(null, true, now + DefaultBranchOwnersRecheck);
            var branch = await binding.Host.GetBranchStateAsync(target, branches[0], branches[0], ct);
            if (store is null)
                return new(await OwnerFileAsync(binding with { Target = target }, branch.BaseTipSha, ct), true, now + DefaultBranchOwnersRecheck);
            var owners = await ReviewCodeOwners.ReadRulesStrictAsync(binding with { Target = target }, branch.BaseTipSha, store, ct);
            await PutDefaultOwnersAsync(key, new(owners?.Location, owners?.Text), new(Version: branch.BaseTipSha), ct);
            return new(owners, true, now + DefaultBranchOwnersRecheck);
        }
        catch (CodeHostException ex) when (kept is not null && stored is not null)
        {
            logger.LogWarning(ex, "Could not check the default branch's CODEOWNERS for {Repo}; its layer team is unknown for a day", repo.Repo);
            var retry = now + DefaultBranchOwnersRecheck;
            await PutDefaultOwnersAsync(key, stored with { RetryAt = retry },
                new(kept.Info.Expires is { } expires ? expires - now : null, kept.Info.Version), ct);
            return new(null, false, retry);
        }
    }

    /// <summary>CARD-2575: one priority scan of the default branch; null when the host has no default-branch read.</summary>
    private static async Task<DefaultRead?> ReadDefaultOwnersAsync(ICodeHost host, CodeHostTarget target, string? priorLocation,
        CodeHostFileVersion? prior, CancellationToken ct)
    {
        using var attribution = CodeHostCallContext.Owners();
        foreach (var location in ReviewCodeOwners.Locations)
        {
            var read = await host.ReadDefaultBranchFileAsync(target, location, location == priorLocation ? prior : null, ct);
            if (read is null)
                return null;
            if (read.Text is { } text)
                return new(location, text, read.ETag);
        }
        return new(null, null, null);
    }

    private Task PutDefaultOwnersAsync(string key, StoredDefaultOwners value, LocalStorePut options, CancellationToken ct) =>
        store!.PutAsync(ReviewCodeOwners.StoreNamespace, key, JsonSerializer.SerializeToUtf8Bytes(value), options, ct);

    private static ReviewCodeOwners.OwnerFile? FileOf(string? location, string? text) => ReviewCodeOwners.FileOf(new(location, text));

    /// <summary>CARD-2575: an entity tag as HTTP writes it (<c>"x"</c> or <c>W/"x"</c>); a commit SHA from an older entry is none.</summary>
    internal static bool IsETag(string? value) =>
        value is not null && (value.StartsWith("W/", StringComparison.Ordinal) ? value[2..] : value) is { Length: >= 2 } tag
        && tag[0] == '"' && tag[^1] == '"' && tag.IndexOf('"', 1) == tag.Length - 1;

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

    /// <summary>
    /// After a push that may have changed CODEOWNERS (<see cref="ReviewTriggerRoute.CodeOwnersChanged"/>; the copy was already dropped when
    /// it was routed), reads the layer team again where it matters at once and reconciles selector enrollment.
    /// </summary>
    internal async Task RefreshLayerTeamAsync(ReviewTriggerRoute route, CancellationToken ct)
    {
        if (!route.CodeOwnersChanged)
            return;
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
