using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>One budget and report for evidence, registered entries and the final zero-byte pass.</summary>
internal sealed class TempSweepTick(PhoneHomeTempSweepRequest request, TempSweepLimits limits,
    TimeProvider clock, IWorkspaceHolderScan holders, CancellationToken cancellation)
{
    internal PhoneHomeTempSweepRequest Request { get; } = request;
    internal IWorkspaceHolderScan Holders { get; } = holders;
    private readonly Lazy<Func<string, HolderScan>> _snapshot = new(() => holders.Capture(cancellation));
    private readonly WorkspaceSlotWalk _deadline = new(clock, limits.TimeBudget, cancellation);
    private readonly Dictionary<string, TempSweepFamilySummary> _families = new(StringComparer.Ordinal);
    private readonly List<TempSweepCandidate> _acted = [];
    private readonly List<TempSweepCandidate> _kept = [];
    private readonly List<TempSweepCandidate> _evidenceKept = [];
    private readonly int _maxEntries = Math.Min(request.MaxEntries, limits.MaxEntries);
    private readonly long _maxBytes = Math.Min(request.MaxBytes, limits.MaxBytes);
    private int? _emptyAttemptsLeft;
    private long _bytes;

    internal bool Expired => _deadline.Expired;
    internal bool Complete { get; set; } = true;
    internal bool Truncated { get; set; }
    internal int Remaining => _maxEntries - _acted.Count;

    internal HolderScan InspectHolders(string path) => _snapshot.Value(path);

    internal bool CanList(WorkspaceSlotWalk? evidence = null)
    {
        if (!Expired && evidence?.Expired != true)
            return true;
        Complete = false;
        return false;
    }

    internal void Found(string family, long size)
    {
        if (!_families.TryGetValue(family, out var row))
            row = new(family, 0, 0, 0, 0);
        _families[family] = row with { FoundCount = row.FoundCount + 1, FoundBytes = row.FoundBytes + size };
    }

    // Empty entries run last. Even a refusal spends one of the remaining attempts, so a
    // backlog of held pipes cannot turn the final pass into an unbounded holder census.
    internal bool Admit(long size)
    {
        if (Remaining <= 0 || size > _maxBytes - _bytes)
            return false;
        if (size != 0)
            return true;
        _emptyAttemptsLeft ??= Remaining;
        if (_emptyAttemptsLeft == 0)
            return false;
        _emptyAttemptsLeft--;
        return true;
    }

    internal void Record(TempSweepCandidate row, bool evidence = false)
    {
        if (row.Verdict is TempSweepCodes.Removed or TempSweepCodes.WouldRemove)
        {
            _acted.Add(row);
            _bytes += row.Bytes;
            var family = _families[row.Family];
            _families[row.Family] = family with
            {
                WouldRemoveNowCount = family.WouldRemoveNowCount + 1,
                WouldRemoveNowBytes = family.WouldRemoveNowBytes + row.Bytes,
            };
            return;
        }
        // Each listing has its own detail allowance. A full evidence report must
        // still leave room for registered-family refusal reasons.
        var kept = evidence ? _evidenceKept : _kept;
        if (kept.Count < limits.MaxReportedKept)
            kept.Add(row);
        else
            Truncated = true;
    }

    internal PhoneHomeTempSweepResponse Report(string root, IReadOnlyList<TempSweepUnregistered> unregistered,
        bool authorityLost = false) =>
        new(Request.Mode, [.. _acted, .. _evidenceKept, .. _kept], unregistered, Complete && !authorityLost, Truncated,
            _acted.Count, _bytes, Reason: authorityLost ? "retention_authority_unavailable" : null, Root: root,
            Families: _families.Values.OrderBy(row => row.Family, StringComparer.Ordinal).ToArray());
}
