using System.Data.Common;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Configuration;

/// <summary>
/// GitHub #264: reads the server's override rows through the application's database context and applies a changed set at
/// once. Program reads them once after the migrations, before any service reads its options; this service then rereads
/// them every <see cref="SettingKeys.OverridesPollSecondsKey"/> seconds (default 5), and the API after every write. A
/// failed read keeps the last good set and is reported in the catalog.
/// </summary>
public sealed class DatabaseSettingsReloadService(
    DatabaseSettingsSource source,
    IServiceScopeFactory scopes,
    IConfiguration configuration,
    TimeProvider time,
    ILogger<DatabaseSettingsReloadService> logger) : BackgroundService
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private string? lastLoggedError;
    private string lastRefused = "";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!source.Enabled)
            return;
        while (!stoppingToken.IsCancellationRequested)
        {
            var seconds = Math.Clamp(configuration.GetValue(SettingKeys.OverridesPollSecondsKey, SettingKeys.DefaultPollSeconds), 1, 3600);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds), time, stoppingToken);
                await ReloadAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>Reads and applies the rows now; true when the effective overrides changed.</summary>
    public async Task<bool> ReloadAsync(CancellationToken ct)
    {
        if (!source.Enabled)
            return false;
        await gate.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<ISettingOverrideStore>() is not { } store)
                return false;
            IReadOnlyList<SettingOverrideRow> rows;
            try
            {
                rows = (await store.ListAsync(SettingOverride.ServerScope, ct)).Select(o => new SettingOverrideRow(o.Key, o.Value)).ToList();
            }
            catch (Exception e) when (Missing(e))
            {
                rows = [];
            }

            var changed = source.Provider.Apply(rows);
            lastLoggedError = null;
            if (changed)
                logger.LogInformation("Applied {Count} database setting overrides: {Keys}", rows.Count,
                    string.Join(", ", rows.Select(row => row.Key)));
            if (changed && source.Provider.ListenerError is { } listener)
                logger.LogError("Database setting overrides were applied, but a settings section now fails its validation and keeps its last "
                    + "valid value where it is read live: {Error}", listener);
            var refusedKeys = string.Join("\n", source.Provider.Refused.Select(refused => refused.Key));
            if (refusedKeys != lastRefused)
                foreach (var refused in source.Provider.Refused)
                    logger.LogWarning("Database setting override {Key} is not applied: {Refusal}", refused.Key, refused.Refusal);
            lastRefused = refusedKeys;
            return changed;
        }
        catch (Exception e) when (!ct.IsCancellationRequested && (e is DbException || e.InnerException is DbException))
        {
            source.Provider.Fail(e);
            if (lastLoggedError != e.Message)
                logger.LogWarning(e, "Reading database setting overrides failed; the last good set stays applied");
            lastLoggedError = e.Message;
            return false;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The table does not exist yet: a database the migrations have not reached has no overrides.</summary>
    private static bool Missing(Exception e) =>
        (e as PostgresException ?? e.InnerException as PostgresException)?.SqlState == PostgresErrorCodes.UndefinedTable;
}
