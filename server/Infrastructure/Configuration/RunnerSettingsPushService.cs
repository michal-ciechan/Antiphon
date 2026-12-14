using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Infrastructure.Configuration;

/// <summary>GitHub #264: what a connected runner did with its setting overrides, as of the last push.</summary>
public sealed record RunnerSettingsState(
    string RunnerId,
    bool Connected,
    bool Supported,
    string Digest,
    int Count,
    DateTime? PushedAt,
    IReadOnlyList<string> Applied,
    IReadOnlyList<PhoneHomeRefusedSetting> Refused,
    IReadOnlyList<string> PendingRestart,
    string? Error);

/// <summary>
/// GitHub #264: pushes each connected phone-home runner its setting overrides: the <see cref="SettingOverride.AllRunnersScope"/> rows,
/// then its own <see cref="SettingOverride.RunnerScope"/> rows key by key. A runner is pushed the whole set when it connects (a new
/// connection epoch or store) and whenever the set's digest changes, checked every <c>Settings:DatabaseOverrides:PollSeconds</c> and
/// after each runner-scope write; it keeps the set on its state volume, so it restarts with it. A runner without
/// <c>settingOverridesV1</c> (older, or overrides off there) is reported unsupported and asked again each pass.
/// </summary>
public sealed class RunnerSettingsPushService : BackgroundService
{
    private readonly IRunnerSettingsTargets targets;
    private readonly IServiceScopeFactory scopes;
    private readonly IConfiguration configuration;
    private readonly TimeProvider time;
    private readonly ILogger<RunnerSettingsPushService> logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, Pushed> _pushed = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RunnerSettingsState> _states = new(StringComparer.Ordinal);

    private sealed record Pushed(long Epoch, Guid StoreId, string Digest);

    public RunnerSettingsPushService(IPhoneHomeRecoveryDirectory recovery, IPhoneHomeRunnerDirectory runners, IServiceScopeFactory scopes,
        IConfiguration configuration, TimeProvider time, ILogger<RunnerSettingsPushService> logger)
        : this(new PhoneHomeTargets(recovery, runners), scopes, configuration, time, logger)
    {
    }

    internal RunnerSettingsPushService(IRunnerSettingsTargets targets, IServiceScopeFactory scopes, IConfiguration configuration,
        TimeProvider time, ILogger<RunnerSettingsPushService> logger)
    {
        this.targets = targets;
        this.scopes = scopes;
        this.configuration = configuration;
        this.time = time;
        this.logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PushAsync(stoppingToken);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(e, "Pushing setting overrides to the runners failed; trying again next pass");
            }

            var seconds = Math.Clamp(configuration.GetValue(SettingKeys.OverridesPollSecondsKey, SettingKeys.DefaultPollSeconds), 1, 3600);
            await Task.Delay(TimeSpan.FromSeconds(seconds), time, stoppingToken);
        }
    }

    /// <summary>Pushes every connected runner whose set changed or that reconnected; returns each connected runner's state.</summary>
    public async Task<IReadOnlyList<RunnerSettingsState>> PushAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            IReadOnlyList<SettingOverride> rows;
            await using (var scope = scopes.CreateAsyncScope())
            {
                if (scope.ServiceProvider.GetService<ISettingOverrideStore>() is not { } store)
                    return [];
                rows = await store.ListScopesAsync(SettingOverride.RunnerScopePrefix, ct);
            }

            var states = new List<RunnerSettingsState>();
            foreach (var runnerId in targets.RunnerIds)
            {
                ct.ThrowIfCancellationRequested();
                if (await PushOneAsync(runnerId, ValuesFor(rows, runnerId), ct) is { } state)
                    states.Add(state);
            }

            return states;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The last known state of every runner pushed or connected, connected ones first.</summary>
    public IReadOnlyList<RunnerSettingsState> States()
    {
        var connected = targets.RunnerIds.Where(id => targets.Connection(id) is not null).ToHashSet(StringComparer.Ordinal);
        return _states.Values.Select(state => state with { Connected = connected.Contains(state.RunnerId) })
            .OrderByDescending(state => state.Connected).ThenBy(state => state.RunnerId, StringComparer.Ordinal).ToList();
    }

    /// <summary>The runner's set: every runner's overrides, then its own over them, key by key (keys match case-insensitively).</summary>
    internal static Dictionary<string, string> ValuesFor(IEnumerable<SettingOverride> rows, string runnerId)
    {
        var own = SettingOverride.RunnerScope(runnerId);
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows.Where(r => r.Scope == SettingOverride.AllRunnersScope))
            values[row.Key] = row.Value;
        foreach (var row in rows.Where(r => r.Scope == own))
            values[row.Key] = row.Value;
        return values;
    }

    /// <summary>A short digest of a set, independent of key order and key case.</summary>
    internal static string DigestOf(IReadOnlyDictionary<string, string> values)
    {
        var text = new StringBuilder();
        foreach (var (key, value) in values.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            text.Append(key.ToLowerInvariant()).Append('\n').Append(value.Replace("\n", "\\n", StringComparison.Ordinal)).Append('\n');
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..16];
    }

    private async Task<RunnerSettingsState?> PushOneAsync(string runnerId, Dictionary<string, string> values, CancellationToken ct)
    {
        if (targets.Connection(runnerId) is not { } connection)
            return null;
        var digest = DigestOf(values);
        if (_pushed.TryGetValue(runnerId, out var last) && last == new Pushed(connection.Epoch, connection.StoreId, digest)
            && _states.TryGetValue(runnerId, out var known))
            return known with { Connected = true };
        if (targets.ApplyAsync(runnerId, new PhoneHomeApplySettingsRequest(values, digest), ct) is not { } apply)
            return null;

        PhoneHomeApplySettingsResult? result;
        try
        {
            result = await apply;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            return Remember(Unsupported(runnerId, digest, values.Count, $"{e.GetType().Name}: {e.Message}"));
        }

        if (result is null)
        {
            _pushed.TryRemove(runnerId, out _);
            return Remember(Unsupported(runnerId, digest, values.Count,
                "The runner does not take setting overrides (an older runner, or Settings:DatabaseOverrides:Enabled is false there), "
                + "or it did not answer."));
        }

        _pushed[runnerId] = new Pushed(connection.Epoch, connection.StoreId, digest);
        if (result.Refused.Count > 0)
            logger.LogWarning("Runner {RunnerId} refused setting overrides: {Refused}", runnerId,
                string.Join(", ", result.Refused.Select(r => $"{r.Key} ({r.Refusal})")));
        logger.LogInformation("Pushed {Count} setting override(s) to runner {RunnerId} (digest {Digest}); waiting for its restart: {Pending}",
            result.Applied.Count, runnerId, digest, result.PendingRestart.Count == 0 ? "none" : string.Join(", ", result.PendingRestart));
        return Remember(new RunnerSettingsState(runnerId, true, true, digest, values.Count, time.GetUtcNow().UtcDateTime, result.Applied,
            result.Refused, result.PendingRestart, null));
    }

    private RunnerSettingsState Unsupported(string runnerId, string digest, int count, string error) =>
        new(runnerId, true, false, digest, count, null, [], [], [], error);

    private RunnerSettingsState Remember(RunnerSettingsState state)
    {
        _states[state.RunnerId] = state;
        return state;
    }
}

/// <summary>GitHub #264: the runners a settings push reaches: their ids, their live connection, and the push itself.</summary>
internal interface IRunnerSettingsTargets
{
    IReadOnlyList<string> RunnerIds { get; }

    /// <summary>The runner's live connection (epoch and store), or null when it is not connected.</summary>
    (long Epoch, Guid StoreId)? Connection(string runnerId);

    /// <summary>The push, or null when the runner has no live client.</summary>
    Task<PhoneHomeApplySettingsResult?>? ApplyAsync(string runnerId, PhoneHomeApplySettingsRequest request, CancellationToken ct);
}

internal sealed class PhoneHomeTargets(IPhoneHomeRecoveryDirectory recovery, IPhoneHomeRunnerDirectory runners) : IRunnerSettingsTargets
{
    public IReadOnlyList<string> RunnerIds => recovery.RemoteRunnerIds;

    public (long Epoch, Guid StoreId)? Connection(string runnerId) =>
        recovery.SnapshotRecoveryConnection(runnerId) is { SocketOpen: true } live ? (live.Epoch, live.RunnerStoreId) : null;

    public Task<PhoneHomeApplySettingsResult?>? ApplyAsync(string runnerId, PhoneHomeApplySettingsRequest request, CancellationToken ct) =>
        runners.TryGetLiveClient(runnerId)?.ApplySettingsAsync(request, ct);
}
