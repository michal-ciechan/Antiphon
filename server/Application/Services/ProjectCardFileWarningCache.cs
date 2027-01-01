using System.Collections.Concurrent;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2928: the project list's card-file warnings. Working them out runs Git checks for every board of every project under the
/// project lease, about six seconds on the desktop for four kilobytes of answer. The list keeps each project's last answer:
/// younger than <see cref="ProjectsSettings.CardFileWarningFreshSeconds"/> it is served as is; older, up to
/// <see cref="ProjectsSettings.CardFileWarningMaxAgeSeconds"/>, it is served while one background check per project replaces it;
/// past that, or never worked out, the list works it out while it waits, as it always did. A project write drops the project's
/// answer (<see cref="Remove"/>), and an answer worked out across a drop is not kept.
/// </summary>
public sealed class ProjectCardFileWarningCache : IResettableCache, IDisposable
{
    private sealed record Entry(string[] Warnings, DateTimeOffset StartedAt);

    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();
    private readonly ConcurrentDictionary<Guid, long> _generations = new();
    private readonly ConcurrentDictionary<Guid, Task> _refreshes = new();
    private readonly IOptions<ProjectsSettings> _settings;
    private readonly TimeProvider _time;
    private readonly Func<Guid, CancellationToken, Task<string[]>>? _refresh;
    private readonly ILogger<ProjectCardFileWarningCache>? _logger;
    private readonly CancellationTokenSource _stopping = new();
    private int _disposed;

    /// <param name="refresh">Works one project's warnings out in its own scope, for the background check. Null: no background
    /// check, so an answer older than the fresh window is worked out while the list waits.</param>
    public ProjectCardFileWarningCache(
        IOptions<ProjectsSettings> settings,
        TimeProvider? time = null,
        Func<Guid, CancellationToken, Task<string[]>>? refresh = null,
        ILogger<ProjectCardFileWarningCache>? logger = null)
    {
        _settings = settings;
        _time = time ?? TimeProvider.System;
        _refresh = refresh;
        _logger = logger;
    }

    /// <summary>The background checks in flight, for tests and shutdown.</summary>
    public IReadOnlyCollection<Task> Refreshes => _refreshes.Values.ToArray();

    public async Task<string[]> GetAsync(Guid projectId, Func<CancellationToken, Task<string[]>> workOut, CancellationToken ct)
    {
        var settings = _settings.Value;
        var fresh = TimeSpan.FromSeconds(Math.Max(0, settings.CardFileWarningFreshSeconds));
        var maxAge = TimeSpan.FromSeconds(Math.Max(settings.CardFileWarningFreshSeconds, settings.CardFileWarningMaxAgeSeconds));
        if (_entries.TryGetValue(projectId, out var entry))
        {
            var age = _time.GetUtcNow() - entry.StartedAt;
            if (age <= fresh) return entry.Warnings;
            if (age <= maxAge && _refresh is not null)
            {
                BeginRefresh(projectId);
                return entry.Warnings;
            }
        }

        var generation = Generation(projectId);
        var startedAt = _time.GetUtcNow();
        var warnings = await workOut(ct);
        Keep(projectId, warnings, startedAt, generation);
        return warnings;
    }

    public void Remove(Guid projectId)
    {
        _generations.AddOrUpdate(projectId, 1, (_, g) => g + 1);
        _entries.TryRemove(projectId, out _);
    }

    public void Clear()
    {
        foreach (var projectId in _entries.Keys.Concat(_generations.Keys).Distinct().ToArray())
            Remove(projectId);
    }

    // The container disposes it once per registration (itself and IResettableCache), so a second call does nothing.
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stopping.Cancel();
        _stopping.Dispose();
    }

    private long Generation(Guid projectId) => _generations.GetValueOrDefault(projectId);

    // The age of an answer counts from when its check started, so a slow check never makes it look younger than it is.
    private void Keep(Guid projectId, string[] warnings, DateTimeOffset startedAt, long generation)
    {
        if (Generation(projectId) != generation) return;
        _entries.AddOrUpdate(projectId, new Entry(warnings, startedAt),
            (_, old) => old.StartedAt > startedAt ? old : new Entry(warnings, startedAt));
    }

    private void BeginRefresh(Guid projectId)
    {
        if (_refreshes.ContainsKey(projectId) || Volatile.Read(ref _disposed) != 0) return;
        CancellationToken token;
        try { token = _stopping.Token; }
        catch (ObjectDisposedException) { return; }
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_refreshes.TryAdd(projectId, gate.Task)) return;
        var generation = Generation(projectId);
        var startedAt = _time.GetUtcNow();
        _ = Task.Run(async () =>
        {
            try
            {
                var warnings = await _refresh!(projectId, token);
                Keep(projectId, warnings, startedAt, generation);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                // The old answer stays until it passes the maximum age; then the list works it out while it waits.
                _logger?.LogWarning(ex, "Background card-file warning check failed for project {ProjectId}", projectId);
            }
            finally
            {
                _refreshes.TryRemove(projectId, out _);
                gate.TrySetResult();
            }
        }, CancellationToken.None);
    }
}
