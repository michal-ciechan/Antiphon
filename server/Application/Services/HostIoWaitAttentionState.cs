using Antiphon.Server.Application.Settings;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>Process-local iowait episodes fed by committed, authoritative host samples.</summary>
public sealed class HostIoWaitAttentionState(IOptions<HostLoadHistorySettings> settings, TimeProvider time)
{
    internal const int RaisePercent = 25;
    internal const int RaiseMinutes = 5;
    internal const int ClearPercent = 15;
    internal const int ClearSeconds = 60;
    private const int RaiseCount = 61;
    private const int ClearCount = 13;
    private static readonly TimeSpan Freshness = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaximumSpacing = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RaiseDuration = TimeSpan.FromMinutes(RaiseMinutes);
    private static readonly TimeSpan ClearDuration = TimeSpan.FromSeconds(ClearSeconds);

    private readonly DateTimeOffset _startedAt = time.GetUtcNow();
    private readonly HashSet<string> _allowedHosts = new(settings.Value.IoWaitAttentionHosts, StringComparer.Ordinal);
    private readonly Dictionary<string, HostState> _hosts = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    internal bool TracksHost(string hostKey) => _allowedHosts.Contains(hostKey);

    internal void ObserveCommitted(string hostKey, string runnerId, HostLoadSample sample, DateTimeOffset now)
    {
        if (sample.SampledAt < _startedAt)
            return;

        var source = sample.Source;
        var point = new Observation(sample.SampledAt, source.Sequence,
            new IoWaitSampleStream(runnerId, source.RunnerStoreId, source.BootId, sample.BindingRevision, sample.SourceEpoch));
        var reading = sample.MetricScope == "host" ? sample.IoWaitPercent : null;
        lock (_gate)
        {
            if (!_hosts.TryGetValue(hostKey, out var host))
                _hosts.Add(hostKey, host = new HostState());
            host.Observe(point, reading, now);
        }
    }

    internal Episode[] Snapshot()
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            return _hosts.OrderBy(entry => entry.Key, StringComparer.Ordinal)
                .Where(entry => entry.Value.Anchor is not null)
                .Select(entry => entry.Value.Snapshot(entry.Key, now)).ToArray();
        }
    }

    internal readonly record struct Reading(DateTimeOffset At, double Percent);
    internal readonly record struct Episode(string HostKey, DateTimeOffset Since,
        Guid RunnerStoreId, Guid BootId, long Sequence, Reading LastValid, bool CurrentKnown);

    private readonly record struct IoWaitSampleStream(string RunnerId, Guid RunnerStoreId, Guid BootId,
        long? BindingRevision, Guid? SourceEpoch);
    private readonly record struct Observation(DateTimeOffset At, long Sequence, IoWaitSampleStream Stream);

    private static bool IsFresh(DateTimeOffset at, DateTimeOffset now) => now - at <= Freshness;

    private sealed class HostState
    {
        private Observation? _previous;
        private Observation _streakStart;
        private int _streakCount;
        private Reading _lastValid;
        private bool _currentKnown;
        public Observation? Anchor { get; private set; }

        public void Observe(Observation point, double? reading, DateTimeOffset now)
        {
            // Replays and out-of-order points cannot replace the current reading or the frontier.
            if (_previous is { } previous && point.At <= previous.At)
                return;
            if (!IsFresh(point.At, now) || point.At > now)
            {
                ObserveUnknown();
                return;
            }

            // A fresh page can fill the interval after a previously accepted point has aged.
            // Check continuity in sample time so the page boundary cannot invent a gap.
            if (_previous is not { } prior || point.At - prior.At > MaximumSpacing
                || point.Stream != prior.Stream || point.Sequence != prior.Sequence + 1)
                _streakCount = 0;
            _previous = point;

            if (reading is not { } percent || !double.IsFinite(percent) || percent is < 0 or > 100)
            {
                ObserveUnknown();
                return;
            }
            _lastValid = new Reading(point.At, percent);
            _currentKnown = true;

            if (Anchor is null)
                AdvanceRaise(point, percent);
            else
                AdvanceRecovery(point, percent);
        }

        private void ObserveUnknown()
        {
            _currentKnown = false;
            _streakCount = 0;
        }

        private void AdvanceRaise(Observation point, double percent)
        {
            if (percent <= RaisePercent)
            {
                _streakCount = 0;
                return;
            }
            if (AdvanceStreak(point, RaiseCount, RaiseDuration))
            {
                Anchor = _streakStart;
                _streakCount = 0;
            }
        }

        private void AdvanceRecovery(Observation point, double percent)
        {
            if (percent > ClearPercent)
            {
                _streakCount = 0;
                return;
            }
            if (AdvanceStreak(point, ClearCount, ClearDuration))
            {
                Anchor = null;
                _streakCount = 0;
            }
        }

        private bool AdvanceStreak(Observation point, int minimumCount, TimeSpan minimumDuration)
        {
            if (_streakCount == 0)
                _streakStart = point;
            if (_streakCount < minimumCount)
                _streakCount++;
            return _streakCount >= minimumCount && point.At - _streakStart.At >= minimumDuration;
        }

        public Episode Snapshot(string hostKey, DateTimeOffset now)
        {
            var anchor = Anchor!.Value;
            return new Episode(hostKey, anchor.At, anchor.Stream.RunnerStoreId, anchor.Stream.BootId, anchor.Sequence,
                _lastValid, _currentKnown && IsFresh(_lastValid.At, now) && _lastValid.At <= now);
        }
    }
}
