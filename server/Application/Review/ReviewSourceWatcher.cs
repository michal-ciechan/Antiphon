using System.Collections.Concurrent;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>One source's upstream state (GitHub #68): its pin, the tip of the ref it follows, and what changed under its path.</summary>
/// <remarks>
/// GitHub #119: <see cref="Outputs"/> are the check ids and instruction files the source declares as converted from it;
/// <see cref="Flagged"/> repeats them while the source has moved (empty otherwise), so a move flags exactly those; and
/// <see cref="Draft"/> is the conversion an agent drafted for the upstream commit, when one was made.
/// </remarks>
public sealed record ReviewSourceStatusDto(
    string Name,
    string Repo,
    string? Path,
    string Mode,
    string? PinnedSha,
    string? Ref,
    string State,
    string? UpstreamSha,
    int AheadBy,
    IReadOnlyList<string> ChangedPaths,
    string? Diff,
    string? Detail,
    DateTime CheckedAt,
    ReviewSourceOutputsDto? Outputs = null,
    ReviewSourceOutputsDto? Flagged = null,
    ReviewSourceDraftDto? Draft = null);

/// <summary>GitHub #119: the check ids and reviewer instruction files derived from a source.</summary>
public sealed record ReviewSourceOutputsDto(IReadOnlyList<string> Checks, IReadOnlyList<string> Instructions)
{
    public static readonly ReviewSourceOutputsDto None = new([], []);

    public bool IsEmpty => Checks.Count == 0 && Instructions.Count == 0;

    public static ReviewSourceOutputsDto Of(ReviewSourceSettings source) =>
        new(source.Outputs.Checks.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList(),
            source.Outputs.Instructions.Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i.Trim()).ToList());

    /// <summary>One line per output (<c>check:ID</c>, <c>instructions:path</c>), as the decision audit records them.</summary>
    public IReadOnlyList<string> Lines() => Checks.Select(c => "check:" + c).Concat(Instructions.Select(i => "instructions:" + i)).ToList();
}

/// <summary>GitHub #119: a drafted conversion of an upstream move into the instance's checks and reviewer instructions.</summary>
public sealed record ReviewSourceDraftDto(string UpstreamSha, string Text, string Chain, string? Model, decimal CostUsd, DateTime At);

/// <summary>
/// GitHub #68, first slice: watches pinned sources (<c>Review:Sources</c> entries with both a <c>Sha</c> and a <c>Ref</c>)
/// for upstream changes. Every <c>Review:SourceWatchMinutes</c> (0: only on request) it compares the pin with the tip of the
/// ref and keeps, per source, the changed files under its path and their diff, logging once per new upstream commit.
/// A moved source is an open gate: a person accepts or rejects its upstream commit (<see cref="ReviewSourcePinService"/>).
/// GitHub #119: with <c>Review:SourceDraftChain</c> set, each periodic pass also drafts, once per upstream commit, the
/// conversion for every moved source that declares its outputs (<see cref="ReviewSourceDrafts"/>).
/// </summary>
public sealed class ReviewSourceWatcher(
    IServiceScopeFactory scopes,
    IOptions<ReviewSettings> settings,
    TimeProvider time,
    ILogger<ReviewSourceWatcher> logger) : BackgroundService
{
    public const int MaxDiffChars = 20_000;

    private readonly ConcurrentDictionary<string, ReviewSourceStatusDto> _status = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _reported = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ReviewSourceDraftDto> _drafts = new(StringComparer.Ordinal);

    public IReadOnlyList<ReviewSourceStatusDto> Status => _status.Values.OrderBy(s => s.Name, StringComparer.Ordinal).ToList();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var minutes = settings.Value.SourceWatchMinutes;
            if (minutes <= 0)
            {
                await Task.Delay(TimeSpan.FromMinutes(5), time, stoppingToken);
                continue;
            }

            try
            {
                await CheckAsync(stoppingToken);
                await DraftMovedAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Review source watch failed; the next pass tries again");
            }

            await Task.Delay(TimeSpan.FromMinutes(minutes), time, stoppingToken);
        }
    }

    /// <summary>Checks every configured source now and returns the new status.</summary>
    public async Task<IReadOnlyList<ReviewSourceStatusDto>> CheckAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var router = scope.ServiceProvider.GetRequiredService<CodeHostRouter>();
        var configured = settings.Value.Sources;
        // GitHub #68: accepted and rejected upstream commits.
        var names = configured.Select(s => s.Name).ToList();
        var events = scope.ServiceProvider.GetService<Interfaces.IReviewSourcePinStore>() is { } pins && names.Count > 0
            ? await pins.EventsForAsync(names, ct)
            : [];
        foreach (var gone in _status.Keys.Where(k => configured.All(s => s.Name != k)).ToList())
            _status.TryRemove(gone, out _);
        foreach (var source in configured.Where(s => !string.IsNullOrWhiteSpace(s.Name)))
            _status[source.Name] = await CheckOneAsync(router, source, events, ct);
        return Status;
    }

    /// <summary>GitHub #119: the conversion drafted for a source's upstream commit, if any.</summary>
    public ReviewSourceDraftDto? DraftFor(string name, string? upstreamSha) =>
        upstreamSha is not null && _drafts.TryGetValue(Key(name, upstreamSha), out var draft) ? draft : null;

    /// <summary>GitHub #119: keeps a drafted conversion for its upstream commit and shows it in the source's status.</summary>
    public void KeepDraft(string name, ReviewSourceDraftDto draft)
    {
        _drafts[Key(name, draft.UpstreamSha)] = draft;
        if (_status.TryGetValue(name, out var status) && string.Equals(status.UpstreamSha, draft.UpstreamSha, StringComparison.OrdinalIgnoreCase))
            _status[name] = status with { Draft = draft };
    }

    /// <summary>
    /// GitHub #119: drafts, once per upstream commit, the conversion of every moved source that declares outputs, when
    /// <c>Review:SourceDraftChain</c> names a configured completion chain. A failed draft is logged; the gate works without it.
    /// </summary>
    public async Task<int> DraftMovedAsync(CancellationToken ct)
    {
        var chainName = settings.Value.SourceDraftChain;
        if (string.IsNullOrWhiteSpace(chainName))
            return 0;
        var drafted = 0;
        foreach (var status in Status.Where(s => s is { State: "moved", Draft: null, UpstreamSha: not null } && s.Outputs is { IsEmpty: false }))
        {
            if (settings.Value.Sources.FirstOrDefault(s => s.Name == status.Name) is not { } source)
                continue;
            await using var scope = scopes.CreateAsyncScope();
            var chain = scope.ServiceProvider.GetRequiredService<CompletionChain>();
            if (!chain.IsConfigured(chainName))
            {
                logger.LogWarning("Review:SourceDraftChain {Chain} is not a configured completion chain; no conversion is drafted", chainName);
                return drafted;
            }

            try
            {
                KeepDraft(source.Name, await ReviewSourceDrafts.DraftAsync(chain, chainName, source, status, settings.Value, time, ct));
                drafted++;
            }
            catch (DecisionChainException ex)
            {
                logger.LogWarning("Drafting the conversion of review source {Source} at {Upstream} failed: {Message}", source.Name, status.UpstreamSha, ex.Message);
            }
        }

        return drafted;
    }

    private static string Key(string name, string upstreamSha) => $"{name}|{upstreamSha.ToLowerInvariant()}";

    private async Task<ReviewSourceStatusDto> CheckOneAsync(CodeHostRouter router, ReviewSourceSettings source,
        IReadOnlyList<Domain.Entities.ReviewSourcePinEvent> events, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var outputs = ReviewSourceOutputsDto.Of(source);
        ReviewSourceStatusDto Status(string state, string? upstream = null, int ahead = 0, IReadOnlyList<string>? paths = null, string? diff = null,
            string? detail = null) =>
            new(source.Name, source.Repo, source.Path, source.Mode, ReviewSourcePins.Effective(source, events), source.Ref, state, upstream, ahead, paths ?? [], diff,
                detail, now, outputs,
                // GitHub #119: a move flags exactly the outputs this source declares.
                state == "moved" ? outputs : ReviewSourceOutputsDto.None,
                state is "moved" or "rejected" ? DraftFor(source.Name, upstream) : null);

        if (string.IsNullOrWhiteSpace(source.Sha) || string.IsNullOrWhiteSpace(source.Ref))
            return Status("not-watched", detail: "set both Sha (the pin) and Ref (what to follow) to watch a source");

        try
        {
            var binding = router.Resolve(source.Host, source.Repo.Trim(), null, null, null);
            var pin = ReviewSourcePins.Effective(source, events)!;
            var comparison = await binding.Host.CompareAsync(binding.Target, pin, source.Ref.Trim(), ct);
            if (comparison.AheadBy == 0 || string.Equals(comparison.ToSha, pin, StringComparison.OrdinalIgnoreCase))
                return Status("current", comparison.ToSha);

            var root = (source.Path ?? "").Trim().Trim('/');
            var paths = comparison.Files.Select(f => f.Path)
                .Where(p => root.Length == 0 || p == root || p.StartsWith(root + "/", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal).ToList();
            if (paths.Count == 0)
                return Status("current", comparison.ToSha, comparison.AheadBy,
                    detail: $"{comparison.AheadBy} upstream commits, none under {(root.Length == 0 ? "the repo" : root)}");

            string? diff = null;
            try
            {
                var full = await binding.Host.GetDiffAsync(binding.Target, new CodeHostRange(pin, comparison.ToSha), ct);
                var kept = string.Concat(ReviewDiffAnchors.Sections(full).Where(s => paths.Contains(s.Key)).Select(s => s.Value));
                diff = kept.Length <= MaxDiffChars ? kept : kept[..MaxDiffChars] + "\n[diff truncated]";
            }
            catch (CodeHostException ex)
            {
                diff = $"(diff unavailable: {ex.Message})";
            }

            if (ReviewSourcePins.IsRejected(source, pin, comparison.ToSha, events))
                return Status("rejected", comparison.ToSha, comparison.AheadBy, paths, diff,
                    $"{comparison.ToSha} was rejected (GET /api/review-sources/{source.Name}/history); a newer upstream commit is reported again");

            if (_reported.TryAdd($"{source.Name}|{comparison.ToSha}", 0))
                logger.LogWarning(
                    "Review source {Source} ({Repo}:{Path}) moved upstream: {Ref} is {Upstream}, {Ahead} commits after the pin {Pin}; {Count} files changed. Accept it with POST /api/review-sources/{Source}/accept, or pin it in Review:Sources",
                    source.Name, source.Repo, root, source.Ref, comparison.ToSha, comparison.AheadBy, pin, paths.Count, source.Name);
            var flagged = outputs.IsEmpty ? "" : $"; converted outputs to update: {string.Join(", ", outputs.Lines())}";
            return Status("moved", comparison.ToSha, comparison.AheadBy, paths, diff,
                $"{paths.Count} files changed under {(root.Length == 0 ? "the repo" : root)}; accept {comparison.ToSha} (POST /api/review-sources/{source.Name}/accept) or set Sha to it{flagged}");
        }
        catch (CodeHostException ex)
        {
            return Status("error", detail: ex.Message);
        }
    }
}
