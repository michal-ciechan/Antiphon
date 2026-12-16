using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Chasers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Caps;

/// <summary>GitHub #303: a cap notice as the caps API lists it, with the PRs a reached trigger budget skipped (those the viewer can see).</summary>
public sealed record ReviewCapNoticeDto(Guid Id, string CapKind, string Scope, string Key, string Label, string Event, string? Threshold,
    decimal? Limit, decimal Used, string Window, DateTime? WindowStart, DateTime? ResetsAt, int Blocked, string? FirstRepo, int? FirstPr,
    Guid? FirstRunId, DateTime CreatedAt, IReadOnlyList<ReviewCapSkippedPrDto> Skipped, string Text);

public sealed record ReviewCapSkippedPrDto(string Repo, int Pr, string HeadSha, DateTimeOffset At);

/// <summary>GitHub #303: what "run them now" did for one skipped PR.</summary>
public sealed record ReviewCapRunStarted(string Repo, int Pr, Guid? RunId, bool Existing, string? Error);

/// <summary>GitHub #303: one sweep: the warnings opened, the notices closed (resets among them), and the notices whose targets were told.</summary>
public sealed record ReviewCapTickResult(int Warnings, int Closed, int Resets, int Notified);

/// <summary>
/// GitHub #303: the cap notices beyond the refusals that open them (a trigger budget in <c>ReviewTriggerStore.RecordAsync</c>, a
/// credential cap in <see cref="ReviewCredentialResolver"/>). Each pass: opens the warnings due for today's use of every trigger budget
/// scope and every credential profile with a threshold; closes a day's notices once the day is over and a rolling credential notice once
/// the spend is back under it, a reached one with a <c>review.cap.reset</c> event listing the skipped PRs; and sends each new notice to its
/// rule's or profile's <c>notify</c> channel and people.
/// </summary>
public sealed class ReviewCapService(
    IReviewCapNoticeStore notices,
    IReviewTriggerStore triggers,
    IReviewWorkflowExecutorStore executor,
    IOptionsMonitor<ReviewCredentialSettings> credentials,
    IOptions<ReviewSettings> settings,
    TimeProvider time,
    ILogger<ReviewCapService> logger,
    ReviewChaserService? chasers = null,
    IReviewStoredCredentialStore? stored = null,
    IOptions<ReviewTriggerRuleSettings>? triggerDefaults = null)
{
    public async Task<ReviewCapTickResult> TickAsync(DateTime now, CancellationToken ct)
    {
        var rules = await triggers.RulesAsync(ct);
        var scopes = ReviewCaps.Scopes(rules, triggerDefaults?.Value);
        var day = DateOnly.FromDateTime(now);
        var start = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var names = scopes.Any(s => s.Scope == nameof(ReviewTriggerScope.Repo))
            ? (await triggers.RepositoriesAsync(ct)).GroupBy(r => r.RepositoryId).ToDictionary(g => g.Key, g => g.First().FullName)
            : new Dictionary<string, string>();
        var warnings = 0;
        foreach (var scope in scopes.Where(s => s.Warns))
        {
            var runs = scope.MaxRuns is null ? 0 : await triggers.RunsTodayAsync(scope.Scope, scope.Key, day, ct);
            var rounds = scope.MaxRounds is null ? 0 : await triggers.RoundsTodayAsync(scope.Scope, scope.Key, day, ct);
            var spent = scope.MaxUsd is null && scope.NotifyAtUsd is null ? 0m : await triggers.SpentTodayAsync(scope.Scope, scope.Key, day, ct);
            var label = scope.Scope == nameof(ReviewTriggerScope.Repo) ? names.GetValueOrDefault(scope.Key, scope.Key) : scope.Key;
            foreach (var due in ReviewCaps.Warnings(scope, runs, rounds, spent))
            {
                if (await notices.OpenAsync(new ReviewCapHit(due.CapKind, scope.Scope, scope.Key, label, ReviewCapNotice.Warning, due.Threshold,
                        day.ToString("yyyy-MM-dd"), start, start.AddDays(1), due.Limit, due.Used, now), ct) is not null)
                    warnings++;
            }
        }

        var options = credentials.CurrentValue;
        foreach (var (name, profile) in options.Profiles.Where(p => p.Value.NotifyAtPercent is { Count: > 0 } || p.Value.NotifyAtUsd is not null))
        {
            var spent = await executor.CredentialSpend.SpentAsync(options.Canonical(name), profile.SpendCapDays, now, ct);
            foreach (var due in ReviewCaps.ProfileWarnings(profile.SpendCapUsd, profile.NotifyAtPercent, profile.NotifyAtUsd, spent))
            {
                if (await notices.OpenAsync(new ReviewCapHit(due.CapKind, ReviewCaps.ProfileScope, name, name, ReviewCapNotice.Warning, due.Threshold,
                        ReviewCapNotice.Rolling, profile.SpendCapDays is { } days ? now.AddDays(-days) : null, null, due.Limit, due.Used, now), ct) is not null)
                    warnings++;
            }
        }

        var (closed, resets) = await CloseAsync(now, day, scopes, ct);
        var notified = await NotifyAsync(now, scopes, ct);
        return new ReviewCapTickResult(warnings, closed, resets, notified);
    }

    /// <summary>The open notices, newest last, each with the PRs it skipped that <paramref name="canSee"/> allows.</summary>
    public async Task<IReadOnlyList<ReviewCapNoticeDto>> ActiveAsync(Func<string, bool> canSee, bool firstBlocked, CancellationToken ct)
    {
        var list = new List<ReviewCapNoticeDto>();
        foreach (var notice in await notices.OpenNoticesAsync(ct))
        {
            var skipped = await SkippedAsync(notice, ct);
            list.Add(new ReviewCapNoticeDto(notice.Id, notice.CapKind, notice.Scope, notice.Key, notice.Label, notice.Event,
                notice.Event == ReviewCapNotice.Warning ? notice.Threshold : null, notice.Limit, notice.Used, notice.Window, notice.WindowStart,
                notice.WindowEnd, notice.Blocked, firstBlocked ? notice.FirstRepo : null, firstBlocked ? notice.FirstPr : null,
                firstBlocked ? notice.FirstRunId : null, notice.CreatedAt,
                skipped.Where(s => canSee(s.RepositoryId)).Select(s => new ReviewCapSkippedPrDto(s.Repo, s.Pr, s.HeadSha, s.At)).ToList(),
                ReviewCaps.Text(notice, Link())));
        }

        return list;
    }

    /// <summary>
    /// "Run them now": a review of each PR a reached trigger budget skipped that <paramref name="canSee"/> allows, through
    /// <paramref name="start"/> (the create-run path, with the viewer's own permissions). A PR with an open run gets that run back.
    /// </summary>
    public async Task<IReadOnlyList<ReviewCapRunStarted>> RunSkippedAsync(Guid id, Func<string, bool> canSee,
        Func<CreateReviewRunRequest, CancellationToken, Task<ReviewRunDetailDto>> start, CancellationToken ct)
    {
        var notice = await notices.FindAsync(id, ct) ?? throw new Exceptions.NotFoundException("Review cap notice", id);
        if (notice.Event != ReviewCapNotice.Reached || notice.Scope == ReviewCaps.ProfileScope)
            throw new Exceptions.BadRequestException("Only a reached trigger budget skips PRs.");
        var hosts = (await triggers.RepositoriesAsync(ct)).GroupBy(r => r.RepositoryId).ToDictionary(g => g.Key, g => g.First().Host);
        var started = new List<ReviewCapRunStarted>();
        foreach (var pr in (await SkippedAsync(notice, ct)).Where(s => canSee(s.RepositoryId)))
        {
            try
            {
                var run = await start(new CreateReviewRunRequest(hosts.GetValueOrDefault(pr.RepositoryId, ReviewHost.GitHub), pr.Repo, pr.Pr), ct);
                started.Add(new(pr.Repo, pr.Pr, run.Id, run.Existing, null));
            }
            catch (Exceptions.HttpException ex)
            {
                started.Add(new(pr.Repo, pr.Pr, null, false, ex.Message));
            }
        }

        return started;
    }

    private async Task<IReadOnlyList<ReviewCapSkippedPr>> SkippedAsync(ReviewCapNotice notice, CancellationToken ct) =>
        notice.Event == ReviewCapNotice.Reached && notice.Scope != ReviewCaps.ProfileScope && DateOnly.TryParse(notice.Window, out var day)
            ? await notices.SkippedAsync(notice.Scope, notice.Key, day, ct)
            : [];

    private async Task<(int Closed, int Resets)> CloseAsync(DateTime now, DateOnly day, IReadOnlyList<ReviewCaps.ScopeCaps> scopes, CancellationToken ct)
    {
        var (closed, resets) = (0, 0);
        foreach (var notice in await notices.OpenNoticesAsync(ct))
        {
            bool close;
            if (notice.Window != ReviewCapNotice.Rolling)
                close = !DateOnly.TryParse(notice.Window, out var noticeDay) || noticeDay < day;
            else
            {
                var (cap, spent) = await ProfileSpendAsync(notice.Key, now, ct);
                close = notice.Event == ReviewCapNotice.Reached
                    ? cap is null || spent < cap
                    : ReviewCaps.ThresholdValue(notice.Threshold, cap) is not { } value || spent < value;
            }

            if (!close)
                continue;
            closed++;
            if (notice.Event != ReviewCapNotice.Reached)
            {
                await notices.CloseAsync(notice.Id, now, null, ct);
                continue;
            }

            var skipped = await SkippedAsync(notice, ct);
            await notices.CloseAsync(notice.Id, now, new ReviewCapReset(skipped, now), ct);
            resets++;
            await DeliverAsync(Targets(notice, scopes), ReviewCaps.ResetText(notice, skipped, Link()), ct);
        }

        return (closed, resets);
    }

    private async Task<int> NotifyAsync(DateTime now, IReadOnlyList<ReviewCaps.ScopeCaps> scopes, CancellationToken ct)
    {
        var notified = 0;
        foreach (var notice in (await notices.OpenNoticesAsync(ct)).Where(n => n.NotifiedAt is null))
        {
            await DeliverAsync(Targets(notice, scopes), ReviewCaps.Text(notice, Link()), ct);
            await notices.MarkNotifiedAsync(notice.Id, now, ct);
            notified++;
        }

        return notified;
    }

    /// <summary>The cap and the spend now of a configured profile or a stored credential (<c>cred:&lt;id&gt;</c>); a null cap is none any more.</summary>
    private async Task<(decimal? Cap, decimal Spent)> ProfileSpendAsync(string name, DateTime now, CancellationToken ct)
    {
        if (ReviewStoredCredential.TryParseProfile(name, out var id))
        {
            if (stored is null || await stored.FindAsync(id, tracked: false, ct) is not { RevokedAt: null } credential)
                return (null, 0m);
            return (credential.SpendCapUsd, await stored.SpentAsync(name, credential.SpendCapDays, now, ct));
        }

        var options = credentials.CurrentValue;
        if (options.Find(name) is not { } profile)
            return (null, 0m);
        return (profile.SpendCapUsd, await executor.CredentialSpend.SpentAsync(options.Canonical(name), profile.SpendCapDays, now, ct));
    }

    private ReviewCapNotifyTargets? Targets(ReviewCapNotice notice, IReadOnlyList<ReviewCaps.ScopeCaps> scopes) =>
        notice.Scope == ReviewCaps.ProfileScope
            ? credentials.CurrentValue.Find(notice.Key)?.Notify
            : scopes.FirstOrDefault(s => s.Scope == notice.Scope && s.Key == notice.Key)?.Notify;

    private async Task DeliverAsync(ReviewCapNotifyTargets? targets, string text, CancellationToken ct)
    {
        if (targets is null || chasers is null)
            return;
        try
        {
            if (!string.IsNullOrWhiteSpace(targets.Channel))
                await chasers.DeliverToAsync(ReviewChasers.TeamKind, "caps", targets.Channel, text, ct);
            foreach (var login in targets.Users ?? [])
                await chasers.DeliverToAsync(ReviewChasers.PersonalKind, login.Trim().ToLowerInvariant(), null, text, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "A review cap notice could not be sent to its chat targets");
        }
    }

    private string Link() => (settings.Value.PublicBaseUrl?.TrimEnd('/') ?? "") + "/reviews";
}

/// <summary>GitHub #303: runs the cap notice pass every minute.</summary>
public sealed class ReviewCapScheduler(IServiceScopeFactory scopes, TimeProvider time, ILogger<ReviewCapScheduler> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = ReviewSystemViewer.CreateScope(scopes, "system:caps");
                await scope.ServiceProvider.GetRequiredService<ReviewCapService>().TickAsync(time.GetUtcNow().UtcDateTime, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "A review cap notice pass failed; the next pass tries again");
            }

            try
            {
                await Task.Delay(Interval, time, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }
}
