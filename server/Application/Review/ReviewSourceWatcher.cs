using System.Collections.Concurrent;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>One source's upstream state (GitHub #68): its pin, the tip of the ref it follows, and what changed under its path.</summary>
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
    DateTime CheckedAt);

/// <summary>
/// GitHub #68, first slice: watches pinned sources (<c>Review:Sources</c> entries with both a <c>Sha</c> and a <c>Ref</c>)
/// for upstream changes. Every <c>Review:SourceWatchMinutes</c> (0: only on request) it compares the pin with the tip of the
/// ref and keeps, per source, the changed files under its path and their diff, logging once per new upstream commit.
/// Moving the pin stays an explicit config change (#67): the status names the commit to pin. Drafting the merge with an
/// agent and gating it is not built.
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
        foreach (var gone in _status.Keys.Where(k => configured.All(s => s.Name != k)).ToList())
            _status.TryRemove(gone, out _);
        foreach (var source in configured.Where(s => !string.IsNullOrWhiteSpace(s.Name)))
            _status[source.Name] = await CheckOneAsync(router, source, ct);
        return Status;
    }

    private async Task<ReviewSourceStatusDto> CheckOneAsync(CodeHostRouter router, ReviewSourceSettings source, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        ReviewSourceStatusDto Status(string state, string? upstream = null, int ahead = 0, IReadOnlyList<string>? paths = null, string? diff = null,
            string? detail = null) =>
            new(source.Name, source.Repo, source.Path, source.Mode, source.Sha, source.Ref, state, upstream, ahead, paths ?? [], diff, detail, now);

        if (string.IsNullOrWhiteSpace(source.Sha) || string.IsNullOrWhiteSpace(source.Ref))
            return Status("not-watched", detail: "set both Sha (the pin) and Ref (what to follow) to watch a source");

        try
        {
            var binding = router.Resolve(source.Host, source.Repo.Trim(), null, null, null);
            var comparison = await binding.Host.CompareAsync(binding.Target, source.Sha.Trim(), source.Ref.Trim(), ct);
            if (comparison.AheadBy == 0 || string.Equals(comparison.ToSha, source.Sha.Trim(), StringComparison.OrdinalIgnoreCase))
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
                var full = await binding.Host.GetDiffAsync(binding.Target, new CodeHostRange(source.Sha.Trim(), comparison.ToSha), ct);
                var kept = string.Concat(ReviewDiffAnchors.Sections(full).Where(s => paths.Contains(s.Key)).Select(s => s.Value));
                diff = kept.Length <= MaxDiffChars ? kept : kept[..MaxDiffChars] + "\n[diff truncated]";
            }
            catch (CodeHostException ex)
            {
                diff = $"(diff unavailable: {ex.Message})";
            }

            if (_reported.TryAdd($"{source.Name}|{comparison.ToSha}", 0))
                logger.LogWarning(
                    "Review source {Source} ({Repo}:{Path}) moved upstream: {Ref} is {Upstream}, {Ahead} commits after the pin {Pin}; {Count} files changed. Pin the new commit in Review:Sources to take it",
                    source.Name, source.Repo, root, source.Ref, comparison.ToSha, comparison.AheadBy, source.Sha, paths.Count);
            return Status("moved", comparison.ToSha, comparison.AheadBy, paths, diff,
                $"{paths.Count} files changed under {(root.Length == 0 ? "the repo" : root)}; set Sha to {comparison.ToSha} to take them");
        }
        catch (CodeHostException ex)
        {
            return Status("error", detail: ex.Message);
        }
    }
}
