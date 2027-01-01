using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2928: what a project's card-file warnings depend on besides Git: the project's repository and every board that is the
/// project's or shares its repository, with their card-file fields. <see cref="Key"/> changes when any of those does;
/// <see cref="BoardIds"/> names the boards, so a card-visibility write on one of them drops the project's answer.
/// </summary>
public sealed record ProjectCardFileInputs(string Key, IReadOnlySet<Guid> BoardIds)
{
    /// <summary>No inputs known: the answer is kept until its age or a drop ends it.</summary>
    public static readonly ProjectCardFileInputs Unknown = new("", new HashSet<Guid>());
}

/// <summary>
/// CARD-2928: the project list's card-file warnings. Working them out runs Git checks for every board of every project under the
/// project lease, about six seconds on the desktop for four kilobytes of answer. The list keeps each project's last answer:
/// younger than <see cref="ProjectsSettings.CardFileWarningFreshSeconds"/> (capped at the maximum age) it is served as is;
/// older, up to <see cref="ProjectsSettings.CardFileWarningMaxAgeSeconds"/>, it is served while one background check per project
/// replaces it; past that, or never worked out, the list works it out while it waits, as it always did.
/// </summary>
/// <remarks>
/// <para>Answers are dropped per project. An answer is kept with its <see cref="ProjectCardFileInputs"/>; when the list asks
/// with different inputs (a board added, moved, archived or re-pointed, the project's repository changed) the answer no longer
/// applies and is worked out again. A card-visibility write drops the answer of every project whose inputs name that board, and
/// a project write drops that project's answer. Any other board event (a comment, a card move) leaves the answers alone. A drop
/// moves the project's drop count on, and an answer is kept only if the count it started under is still current, checked and
/// stored under one lock, so an answer worked out across a drop is never kept.</para>
/// <para>A check that could not finish says <c>status_unavailable</c>. Such an incomplete check never changes the last complete
/// answer nor its age: it sets "last check incomplete", which adds <c>status_unavailable</c> to what is shown, and the warnings
/// it did find are shown beside the complete answer without being stored as complete. A later complete answer that started
/// after the incomplete check replaces both. So a known warning (a staged private file above all) never disappears because
/// Git timed out.</para>
/// </remarks>
public sealed class ProjectCardFileWarningCache : IResettableCache, IDisposable
{
    internal const string Unavailable = "status_unavailable";

    // Complete/CompleteAt: the last complete answer and when its check started. Partial/LastIncompleteAt: the warnings found by
    // incomplete checks since (never stored as complete) and when the latest of them started.
    private sealed record Entry(string[]? Complete, DateTimeOffset? CompleteAt, string[] Partial, DateTimeOffset? LastIncompleteAt,
        ProjectCardFileInputs Inputs)
    {
        public bool Incomplete => LastIncompleteAt is not null;

        // The age that decides fresh, background or waiting: the complete answer's, or with none yet the incomplete check's.
        public DateTimeOffset AgeFrom => CompleteAt ?? LastIncompleteAt!.Value;

        public string[] Shown => Incomplete
            ? (Complete ?? []).Concat(Partial).Append(Unavailable).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
            : Complete ?? [];
    }

    private readonly object _lock = new();
    private Dictionary<Guid, Entry> _entries = new();
    private Dictionary<Guid, long> _drops = new();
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
    /// <param name="boardLookup">The process's card-file board lookup; a card-visibility write it reports drops the answers whose
    /// inputs name that board.</param>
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
        if (_boardLookup is not null) _boardLookup.CardVisibilityChanged += RemoveBoard;
    }

    /// <summary>The background checks in flight, for tests and shutdown.</summary>
    public IReadOnlyCollection<Task> Refreshes { get { lock (_lock) return _refreshes.Values.ToArray(); } }

    public Task<string[]> GetAsync(Guid projectId, Func<CancellationToken, Task<string[]>> workOut, CancellationToken ct) =>
        GetAsync(projectId, ProjectCardFileInputs.Unknown, workOut, ct);

    public async Task<string[]> GetAsync(Guid projectId, ProjectCardFileInputs inputs,
        Func<CancellationToken, Task<string[]>> workOut, CancellationToken ct)
    {
        var (fresh, maxAge) = Windows();
        Entry? entry;
        long epoch, drop;
        lock (_lock)
        {
            _entries.TryGetValue(projectId, out entry);
            epoch = _epoch;
            drop = _drops.GetValueOrDefault(projectId);
        }
        if (entry is not null && entry.Inputs.Key == inputs.Key)
        {
            var age = _time.GetUtcNow() - entry.AgeFrom;
            if (age <= fresh) return entry.Shown;
            if (age <= maxAge && _refresh is not null)
            {
                BeginRefresh(projectId, inputs);
                return entry.Shown;
            }
        }

        var startedAt = _time.GetUtcNow();
        var warnings = await workOut(ct);
        return Keep(projectId, inputs, warnings, startedAt, epoch, drop) ?? warnings;
    }

    public void Remove(Guid projectId)
    {
        lock (_lock) DropUnderLock(projectId);
    }

    /// <summary>Drops the answer of every project whose inputs name the board (a card-visibility write on it).</summary>
    /// <remarks>A check in flight has no entry to name its boards yet, so the epoch moves on too: no check that started before
    /// the write is kept, whichever project it was for. Kept answers of other projects stay.</remarks>
    public void RemoveBoard(Guid boardId)
    {
        lock (_lock)
        {
            _epoch++;
            foreach (var projectId in _entries.Where(e => e.Value.Inputs.BoardIds.Contains(boardId)).Select(e => e.Key).ToArray())
                DropUnderLock(projectId);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _epoch++;
            _entries = new Dictionary<Guid, Entry>();
            _drops = new Dictionary<Guid, long>();
        }
    }

    // The container disposes it once per registration (itself and IResettableCache), so a second call does nothing.
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_boardLookup is not null) _boardLookup.CardVisibilityChanged -= RemoveBoard;
        _stopping.Cancel();
        _stopping.Dispose();
    }

    private void DropUnderLock(Guid projectId)
    {
        _drops[projectId] = _drops.GetValueOrDefault(projectId) + 1;
        _entries.Remove(projectId);
    }

    // The fresh window never outlasts the maximum age, whatever the two live values are.
    private (TimeSpan Fresh, TimeSpan MaxAge) Windows()
    {
        var settings = _settings.Value;
        var maxAge = Math.Max(0, settings.CardFileWarningMaxAgeSeconds);
        var fresh = Math.Clamp(settings.CardFileWarningFreshSeconds, 0, maxAge);
        return (TimeSpan.FromSeconds(fresh), TimeSpan.FromSeconds(maxAge));
    }

    // Keeps the answer if the project was not dropped since it started, and returns what is now shown for the project (null: not
    // kept). Ages count from when a check started, so a slow check never makes an answer look younger than it is.
    private string[]? Keep(Guid projectId, ProjectCardFileInputs inputs, string[] warnings, DateTimeOffset startedAt, long epoch, long drop)
    {
        lock (_lock)
        {
            if (_epoch != epoch || _drops.GetValueOrDefault(projectId) != drop) return null;
            _entries.TryGetValue(projectId, out var old);
            // Answers worked out under other inputs do not apply to these.
            if (old is not null && old.Inputs.Key != inputs.Key) old = null;
            // A complete answer newer than this check outranks it, complete or not.
            if (old?.CompleteAt > startedAt) return old.Shown;
            Entry entry;
            if (!warnings.Contains(Unavailable))
            {
                // Warnings an incomplete check found after this one started are not answered by it: they stay.
                var later = old is not null && old.LastIncompleteAt > startedAt;
                entry = new Entry(warnings, startedAt, later ? old!.Partial : [], later ? old!.LastIncompleteAt : null, inputs);
            }
            else
            {
                var found = warnings.Where(w => w != Unavailable);
                var last = old?.LastIncompleteAt is { } previous && previous > startedAt ? previous : startedAt;
                entry = new Entry(old?.Complete, old?.CompleteAt,
                    (old?.Partial ?? []).Concat(found).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                    last, inputs);
            }
            _entries[projectId] = entry;
            return entry.Shown;
        }
    }

    private void BeginRefresh(Guid projectId, ProjectCardFileInputs inputs)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        CancellationToken token;
        try { token = _stopping.Token; }
        catch (ObjectDisposedException) { return; }
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long epoch, drop;
        lock (_lock)
        {
            if (!_refreshes.TryAdd(projectId, gate.Task)) return;
            epoch = _epoch;
            drop = _drops.GetValueOrDefault(projectId);
        }
        var startedAt = _time.GetUtcNow();
        _ = Task.Run(async () =>
        {
            try
            {
                var warnings = await _refresh!(projectId, token);
                Keep(projectId, inputs, warnings, startedAt, epoch, drop);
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
