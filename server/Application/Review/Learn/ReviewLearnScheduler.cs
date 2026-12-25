using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Learn;

/// <summary>
/// GitHub #205: what one scheduled tick did: the learn pass, how many proposals the A/B gate moved on (0 with the gate off), and how many were
/// found merged or closed on the code host.
/// </summary>
public sealed record ReviewLearnTick(ReviewLearnRunDto Learned, int Advanced, int Synced = 0);

/// <summary>
/// GitHub #191: the scheduled learn pass. Every <c>Review:Learn:IntervalMinutes</c> (GitHub #204, owner steer 2026-12-08: 60 by default; 0
/// only on request) it runs <see cref="ReviewLearnService.LearnAsync"/> over every repo's new signals; GitHub #192: then, with the A/B gate on
/// (<c>Review:Learn:Eval:Enabled</c>, on by default, or on for a layer or repo), <see cref="ReviewLearnEvalService.AdvanceAllAsync"/> (start and
/// decide the A/Bs). GitHub #204: a pass whose prerequisites are missing (<see cref="ReviewLearnPrerequisites.Missing"/>: no
/// <c>Review:Layers</c>, no eval suites or golden suite with the A/B on, no code host that opens pull requests) is skipped, never failed;
/// which one is missing is logged once (at startup, and again only when what is missing changes).
/// GitHub #205: a tick has no request, so it runs as the system actor <see cref="Actor"/> (<see cref="ReviewSystemViewer"/>): instance-wide
/// read scope, and <c>scheduler</c> as the proposals' <c>RequestedBy</c> and the A/B runs' actor.
/// </summary>
public sealed class ReviewLearnScheduler(
    IServiceScopeFactory scopes,
    IOptions<ReviewSettings> settings,
    TimeProvider time,
    ILogger<ReviewLearnScheduler> logger) : BackgroundService
{
    /// <summary>GitHub #205: the identity a scheduled pass acts as.</summary>
    public const string Actor = "scheduler";

    /// <summary>The missing prerequisites logged last ("" when none were missing; null before the first check).</summary>
    private string? _skipped;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var minutes = settings.Value.Learn?.IntervalMinutes ?? 0;
            if (minutes <= 0)
            {
                await Task.Delay(TimeSpan.FromMinutes(5), time, stoppingToken);
                continue;
            }

            try
            {
                await ScheduledTickAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Review learn pass failed; the next pass tries again");
            }

            await Task.Delay(TimeSpan.FromMinutes(minutes), time, stoppingToken);
        }
    }

    /// <summary>
    /// GitHub #204: one scheduled tick, or none when a prerequisite is missing: then null, and the missing prerequisites are logged once (the
    /// same set is not logged again; a change, or their return, is).
    /// </summary>
    public async Task<ReviewLearnTick?> ScheduledTickAsync(CancellationToken ct)
    {
        var missing = Missing();
        var key = string.Join("\n", missing);
        if (missing.Count > 0)
        {
            if (key != _skipped)
                logger.LogInformation("Review learn: the scheduled pass is skipped until its prerequisites are in place: {Missing}. "
                    + "Review:Learn:IntervalMinutes 0 turns the scheduled pass off.", string.Join("; ", missing));
            _skipped = key;
            return null;
        }

        if (_skipped is { Length: > 0 })
            logger.LogInformation("Review learn: the scheduled pass's prerequisites are in place; it runs every {Minutes} minutes",
                settings.Value.Learn?.IntervalMinutes ?? 0);
        _skipped = "";
        return await TickAsync(ct);
    }

    private IReadOnlyList<string> Missing()
    {
        using var scope = scopes.CreateScope();
        return ReviewLearnPrerequisites.Missing(settings.Value, scope.ServiceProvider.GetService<CodeHostRouter>());
    }

    /// <summary>
    /// One scheduled tick, outside any request: the learn pass over every repo, then (with the A/B gate on anywhere) the A/B gate, in one scope
    /// acting as <see cref="Actor"/>. What fails is thrown; the loop logs it and tries again on the next tick.
    /// </summary>
    public async Task<ReviewLearnTick> TickAsync(CancellationToken ct)
    {
        await using var scope = ReviewSystemViewer.CreateScope(scopes, Actor);
        // First, so that no A/B is started or decided for a proposal a person already merged or closed on the code host.
        var synced = await scope.ServiceProvider.GetRequiredService<ReviewRuleChangeService>().SyncPullRequestsAsync(ct);
        if (synced > 0)
            logger.LogInformation("Review learn: {Synced} proposals were merged or closed on the code host", synced);
        var result = await scope.ServiceProvider.GetRequiredService<ReviewLearnService>().LearnAsync(ReviewLearnService.Scheduled, null, null, ct);
        if (result.Proposals.Count > 0)
            logger.LogInformation("Review learn pass {LearnRunId}: {Groups} signal groups, {Proposals} proposals, {PullRequests} pull requests",
                result.LearnRunId, result.Groups, result.Proposals.Count, result.PullRequests.Count(p => p.Number is not null));
        // GitHub #192: then the A/B eval gate starts the new proposals' A/Bs and decides the finished ones.
        var learn = settings.Value.Learn ?? new ReviewLearnSettings();
        var advanced = learn.EvalEnabledAnywhere(settings.Value.Layers)
            ? await scope.ServiceProvider.GetRequiredService<ReviewLearnEvalService>().AdvanceAllAsync(ct)
            : 0;
        if (advanced > 0)
            logger.LogInformation("Review learn A/B gate: {Advanced} proposals changed state", advanced);
        return new ReviewLearnTick(result, advanced, synced);
    }
}
