using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2928: the project list's card-file warnings. Working them out runs Git checks for every board of every project under the
/// project lease, about six seconds on the desktop for four kilobytes of answer. The list keeps each project's last answer:
/// younger than <see cref="ProjectsSettings.CardFileWarningFreshSeconds"/> (capped at the maximum age) it is served as is;
/// older, up to <see cref="ProjectsSettings.CardFileWarningMaxAgeSeconds"/>, it is served while one background check per project
/// replaces it; past that, or never worked out, the list works it out while it waits, as it always did.
/// </summary>
/// <remarks>
/// <para>Every board-lookup invalidation (<see cref="CardFileBoardLookup.Invalidate"/>: each BoardChanged event and every
/// project, board and card-visibility write) drops every answer. One epoch covers every project: a drop moves it on, and an
/// answer is kept only if the epoch it started under is still current, checked and stored under one lock. So an answer worked
/// out across a drop, the project's first included, is never kept, and a drop leaves no per-project state behind.</para>
/// <para>A check that could not finish says <c>status_unavailable</c> instead of throwing. Such an answer keeps the warnings
/// already known for the project while they are within the maximum age, with their own age, and adds the unavailable one; it
/// never makes a known warning disappear.</para>
/// </remarks>
public sealed class ProjectCardFileWarningCache : IResettableCache, IDisposable
{
    internal const string Unavailable = "status_unavailable";

    private sealed record Entry(string[] Warnings, DateTimeOffset StartedAt);

    private readonly object _lock = new();
    private Dictionary<Guid, Entry> _entries = new();
    private long _epoch;
    private readonly Dictionary<Guid, Task> _refreshes = new();
    private readonly IOptions<ProjectsSettings> _settings;
    private readonly TimeProvider _time;
    private readonly Func<Guid, CancellationToken, Task<string[]>>? _refresh;
    private readonly ILogger<ProjectCardFileWarningCache>? _logger;
    private readonly CardFileBoardLookup? _boardLookup;
    private readonly CancellationTokenSource _stopping = new();
    private int _disposed;

    /// <param name="refresh">Works one project's warnings out in its own scope, for the background check. Null: no background
    /// check, so an answer older than the fresh window is worked out while the list waits.</param>
    /// <param name="boardLookup">The process's card-file board lookup; each of its invalidations drops every answer.</param>
    public ProjectCardFileWarningCache(
        IOptions<ProjectsSettings> settings,
        TimeProvider? time = null,
        Func<Guid, CancellationToken, Task<string[]>>? refresh = null,
        ILogger<ProjectCardFileWarningCache>? logger = null,
        CardFileBoardLookup? boardLookup = null)
    {
        _settings = settings;
        _time = time ?? TimeProvider.System;
        _refresh = refresh;
        _logger = logger;
        _boardLookup = boardLookup;
        if (_boardLookup is not null) _boardLookup.Invalidated += Clear;
    }

    /// <summary>The background checks in flight, for tests and shutdown.</summary>
    public IReadOnlyCollection<Task> Refreshes { get { lock (_lock) return _refreshes.Values.ToArray(); } }

    public async Task<string[]> GetAsync(Guid projectId, Func<CancellationToken, Task<string[]>> workOut, CancellationToken ct)
    {
        var (fresh, maxAge) = Windows();
        Entry? entry;
        long epoch;
        lock (_lock)
        {
            _entries.TryGetValue(projectId, out entry);
            epoch = _epoch;
        }
        if (entry is not null)
        {
            var age = _time.GetUtcNow() - entry.StartedAt;
            if (age <= fresh) return entry.Warnings;
            if (age <= maxAge && _refresh is not null)
            {
                BeginRefresh(projectId);
                return entry.Warnings;
            }
        }

        var startedAt = _time.GetUtcNow();
        var warnings = await workOut(ct);
        return Keep(projectId, warnings, startedAt, epoch) ?? warnings;
    }

    public void Remove(Guid projectId)
    {
        lock (_lock)
        {
            _epoch++;
            _entries.Remove(projectId);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _epoch++;
            _entries = new Dictionary<Guid, Entry>();
        }
    }

    // The container disposes it once per registration (itself and IResettableCache), so a second call does nothing.
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_boardLookup is not null) _boardLookup.Invalidated -= Clear;
        _stopping.Cancel();
        _stopping.Dispose();
    }

    // The fresh window never outlasts the maximum age, whatever the two live values are.
    private (TimeSpan Fresh, TimeSpan MaxAge) Windows()
    {
        var settings = _settings.Value;
        var maxAge = Math.Max(0, settings.CardFileWarningMaxAgeSeconds);
        var fresh = Math.Clamp(settings.CardFileWarningFreshSeconds, 0, maxAge);
        return (TimeSpan.FromSeconds(fresh), TimeSpan.FromSeconds(maxAge));
    }

    // Keeps the answer if no drop came since it started, and returns what is now remembered for the project (null: not kept).
    // The age of an answer counts from when its check started, so a slow check never makes it look younger than it is.
    private string[]? Keep(Guid projectId, string[] warnings, DateTimeOffset startedAt, long epoch)
    {
        var maxAge = Windows().MaxAge;
        lock (_lock)
        {
            if (_epoch != epoch) return null;
            _entries.TryGetValue(projectId, out var old);
            if (old is not null && old.StartedAt > startedAt) return old.Warnings;
            var entry = new Entry(warnings, startedAt);
            if (warnings.Contains(Unavailable) && old is not null && startedAt - old.StartedAt <= maxAge)
                entry = new Entry(old.Warnings.Union(warnings).Order(StringComparer.Ordinal).ToArray(), old.StartedAt);
            _entries[projectId] = entry;
            return entry.Warnings;
        }
    }

    private void BeginRefresh(Guid projectId)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        CancellationToken token;
        try { token = _stopping.Token; }
        catch (ObjectDisposedException) { return; }
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long epoch;
        lock (_lock)
        {
            if (!_refreshes.TryAdd(projectId, gate.Task)) return;
            epoch = _epoch;
        }
        var startedAt = _time.GetUtcNow();
        _ = Task.Run(async () =>
        {
            try
            {
                var warnings = await _refresh!(projectId, token);
                Keep(projectId, warnings, startedAt, epoch);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                // The old answer stays until it passes the maximum age; then the list works it out while it waits.
                _logger?.LogWarning(ex, "Background card-file warning check failed for project {ProjectId}", projectId);
            }
            finally
            {
                lock (_lock) _refreshes.Remove(projectId);
                gate.TrySetResult();
            }
        }, CancellationToken.None);
    }
}
