using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Orchestration;

/// <summary>GitHub #235: the state of the GitHub team sync, for <c>GET /api/teams</c>.</summary>
public sealed record TeamSyncStatus(string? Organization, DateTime? LastSyncAt, TeamSyncResult? LastResult, string? LastError,
    DateTime? NextSyncAt);

/// <summary>
/// GitHub #235 (review-engine design section 12): syncs a GitHub organisation's teams and memberships into
/// <c>Teams</c>/<c>TeamMemberships</c>. Runs shortly after start, then every <c>TeamHome:TeamSync:IntervalHours</c> (the code
/// host's response cache sends conditional requests, so an unchanged team costs a 304), and at once when a
/// <c>membership</c>/<c>team</c>/<c>organization</c> webhook arrives (<see cref="RequestSync"/>). Manual overrides are never
/// touched. Off while <c>TeamHome:TeamSync:Organization</c> is blank.
/// </summary>
public sealed class TeamSyncHostedService(
    IServiceScopeFactory scopes,
    IOptionsMonitor<TeamHomeSettings> settings,
    PersonDirectory directory,
    TimeProvider time,
    ILogger<TeamSyncHostedService> logger) : BackgroundService, ITeamSyncTrigger
{
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WebhookDebounce = TimeSpan.FromSeconds(20);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly SemaphoreSlim _running = new(1, 1);
    private DateTime? _lastSyncAt;
    private DateTime? _nextSyncAt;
    private TeamSyncResult? _lastResult;
    private string? _lastError;

    public TeamSyncStatus Status => new(Organization, _lastSyncAt, _lastResult, _lastError, _nextSyncAt);

    private string? Organization => settings.CurrentValue.TeamSync.Organization is { } org && !string.IsNullOrWhiteSpace(org) ? org.Trim() : null;

    /// <summary>Ask for a sync soon (a membership webhook, or a person pressing Sync).</summary>
    public void RequestSync()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // A sync is already requested.
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartDelay, time, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            if (Organization is not null)
            {
                try
                {
                    await SyncOnceAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "GitHub team sync failed");
                }
            }

            var interval = TimeSpan.FromHours(Math.Max(1, settings.CurrentValue.TeamSync.IntervalHours));
            _nextSyncAt = time.GetUtcNow().UtcDateTime + interval;
            try
            {
                if (await _wake.WaitAsync(interval, stoppingToken))
                    await Task.Delay(WebhookDebounce, time, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>One sync now. Null when no organisation is configured. Throws when the code host cannot list teams.</summary>
    public async Task<TeamSyncResult?> SyncOnceAsync(CancellationToken ct)
    {
        if (Organization is not { } org)
            return null;
        await _running.WaitAsync(ct);
        try
        {
            var sync = settings.CurrentValue.TeamSync;
            await using var scope = scopes.CreateAsyncScope();
            using var passCost = BackgroundCosts.Start(scope.ServiceProvider, nameof(TeamSyncHostedService));
            var router = scope.ServiceProvider.GetRequiredService<CodeHostRouter>();
            var repo = string.IsNullOrWhiteSpace(sync.Repository) ? $"{org}/.github" : sync.Repository.Trim();
            var binding = router.Resolve(ReviewHost.GitHub, repo, null, null, null);
            var teams = await binding.Host.ListTeamsAsync(binding.Target, org, Math.Max(1, sync.MaxTeams), ct)
                ?? throw new InvalidOperationException("The code host cannot list organisation teams.");
            var synced = new List<SyncedTeam>();
            foreach (var team in teams)
            {
                var members = await binding.Host.ListTeamMembersAsync(binding.Target, org, team.Slug, ct) ?? [];
                synced.Add(new SyncedTeam(team.Slug, team.Name, team.ParentSlug,
                    members.Select(m => new SyncedMember(m.Login, m.Role)).ToList()));
            }

            var now = time.GetUtcNow().UtcDateTime;
            var result = await scope.ServiceProvider.GetRequiredService<ITeamHomeStore>().ApplyOrgSyncAsync(org, synced, now, ct);
            // GitHub #290: new teammates with the same random icon: the later one gets another.
            await scope.ServiceProvider.GetRequiredService<AvatarAssigner>().SpreadTeamsAsync(ct);
            directory.Invalidate();
            _lastSyncAt = now;
            _lastResult = result;
            _lastError = null;
            logger.LogInformation("GitHub team sync for {Org}: {Teams} teams, +{Added} -{Removed} memberships", org, result.Teams,
                result.MembershipsAdded, result.MembershipsRemoved);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _lastError = ex.Message;
            throw;
        }
        finally
        {
            _running.Release();
        }
    }
}
