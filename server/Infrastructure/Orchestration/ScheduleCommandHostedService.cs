using Antiphon.RepoCommands;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Orchestration;

/// <summary>
/// GitHub #257: follows Command schedules' runs (<see cref="ScheduleCommandQueue"/>), up to <c>Schedules:CommandWorkers</c> at once: it
/// starts each on its machine, asks how it is doing every <see cref="PollInterval"/>, and records how it ended on the fire row. A run that
/// outlasts its command's timeout plus slack is recorded as failed. At start it fails the fires a previous process left running: the
/// queue is in memory, so nothing would ever finish them, and a schedule is never retried.
/// </summary>
public sealed class ScheduleCommandHostedService(
    ScheduleCommandQueue queue,
    IRepoCommandHosts hosts,
    IServiceScopeFactory scopes,
    IOptions<ScheduleSettings> settings,
    TimeProvider time,
    ILogger<ScheduleCommandHostedService> logger) : BackgroundService
{
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // GitHub #264 slice 4: always running, so turning Schedules:Enabled on needs no restart; while it is off no command fire is
        // queued. CommandWorkers is read once here: a changed worker count needs a restart (SettingKeys.RestartKeys).
        try
        {
            await using (var scope = scopes.CreateAsyncScope())
            {
                var failed = await scope.ServiceProvider.GetRequiredService<ScheduleService>().FailInterruptedCommandsAsync(stoppingToken);
                if (failed > 0)
                    logger.LogWarning("Marked {Count} command schedule fire(s) left running by a previous server process as failed", failed);
            }

            var workers = Enumerable.Range(0, Math.Clamp(settings.Value.CommandWorkers, 1, 16)).Select(_ => WorkAsync(stoppingToken));
            await Task.WhenAll(workers);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown: the next start fails what was running.
        }
    }

    private async Task WorkAsync(CancellationToken ct)
    {
        await foreach (var job in queue.ReadAllAsync(ct))
        {
            RepoCommandRun run;
            try
            {
                run = await FollowAsync(job, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Command {Name} of {Repo} (schedule {ScheduleId} #{FireNumber}) failed", job.Name, job.Repo, job.ScheduleId, job.FireNumber);
                run = RepoCommandRun.NotRun(job.Repo, job.Sha, job.Name, job.Where, $"The run failed: {ex.Message}");
            }

            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<ScheduleService>().CompleteCommandAsync(job, run, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not record command {Name} of schedule {ScheduleId} #{FireNumber}", job.Name, job.ScheduleId, job.FireNumber);
            }
        }
    }

    internal Task<RepoCommandRun> FollowAsync(ScheduleCommandJob job, CancellationToken ct) => FollowRunAsync(job.RunId, job, ct);

    /// <summary>
    /// Follows the run <paramref name="runId"/> of a fire this host started: work it already holds, so the runner it describes is the
    /// one the fire names, never a poll of the runner list (ReviewOnlyStartupCompositionTests; a review-only host holds no runner fire).
    /// </summary>
    private async Task<RepoCommandRun> FollowRunAsync(Guid runId, ScheduleCommandJob job, CancellationToken ct)
    {
        var target = await hosts.DescribeAsync(job.Where, ct);
        if (target is null)
            return RepoCommandRun.NotRun(job.Repo, job.Sha, job.Name, job.Where, $"No runner is called '{job.Where}'.");
        var progress = await hosts.StartAsync(target, runId, job.Repo, job.Sha, job.Name, ct);
        var deadline = time.GetUtcNow() + job.Limit;
        while (progress.Running)
        {
            if (time.GetUtcNow() > deadline)
            {
                return RepoCommandRun.NotRun(job.Repo, job.Sha, job.Name, job.Where,
                    $"No result within {RepoCommandRun.FormatDuration((long)job.Limit.TotalMilliseconds)} (the command's timeout plus slack); the server stopped waiting.");
            }

            await Task.Delay(PollInterval, time, ct);
            progress = await hosts.ProgressAsync(target, runId, job.Repo, job.Sha, job.Name, ct);
        }

        return progress.Run ?? RepoCommandRun.NotRun(job.Repo, job.Sha, job.Name, job.Where, "The run ended without a result.");
    }
}
