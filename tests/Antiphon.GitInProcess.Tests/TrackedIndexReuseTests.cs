using Antiphon.GitInProcess;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// The tracked-path cache's reuse rule (TrackedIndexCache.Reusable, group-110 round 36 review): a loaded index is kept
/// only when a rewrite must show in its stamp, a file id that cannot repeat (local NTFS) or a change time the filesystem
/// really keeps, over two seconds old. A zero change time (FAT and exFAT, a statx without STATX_CTIME) or one before
/// the last write is never aged into reuse. Pure stamp logic; the real filesystems are in the checkpoint contracts
/// (SafeDeleteTrackedPathDifferentialTests).
/// </summary>
[Category("Unit")]
public sealed class TrackedIndexReuseTests
{
    private static readonly DateTime Started = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
    private static readonly long LongAgo = Started.AddMinutes(-5).ToFileTimeUtc();
    private static readonly long JustNow = Started.AddSeconds(-1).ToFileTimeUtc();

    private static TrackedIndexCache.FileStamp Stamp(long modified, long changed, bool hasId = true, bool uniqueId = false) =>
        new(true, 1234, modified, changed, 7, 42, hasId, uniqueId);

    [Test]
    public void A_change_time_kept_and_aged_is_reused()
    {
        TrackedIndexCache.Reusable(Stamp(LongAgo, LongAgo), Started).ShouldBeTrue();
        TrackedIndexCache.Reusable(Stamp(LongAgo, JustNow), Started).ShouldBeFalse("changed within two seconds");
    }

    [Test]
    public void A_zero_change_time_is_never_reused()
    {
        // FAT/exFAT report ChangeTime 0; with the file id reusable there, an aged-looking zero would keep a stale index.
        TrackedIndexCache.Reusable(Stamp(LongAgo, 0), Started).ShouldBeFalse();
        TrackedIndexCache.Reusable(Stamp(0, 0), Started).ShouldBeFalse();
    }

    [Test]
    public void A_change_time_before_the_last_write_is_never_reused()
    {
        TrackedIndexCache.Reusable(Stamp(JustNow, LongAgo), Started).ShouldBeFalse();
    }

    [Test]
    public void A_unique_file_id_is_reused_at_once_and_no_id_never()
    {
        TrackedIndexCache.Reusable(Stamp(JustNow, 0, uniqueId: true), Started).ShouldBeTrue("local NTFS");
        TrackedIndexCache.Reusable(Stamp(LongAgo, LongAgo, hasId: false), Started).ShouldBeFalse();
        TrackedIndexCache.Reusable(default, Started).ShouldBeFalse("no index");
    }
}
