using Antiphon.Checkpoints;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
public sealed class ParentHoldTests
{
    [Test]
    public void reused_parent_id_releases_the_hold()
    {
        var probe = new ProcessIdentityProbe();
        var reused = probe.Current() with { StartUtcTicks = 1 };
        probe.Observe(reused).Verdict.ShouldBe(ProcessVerdict.ReusedPid);
        ParentHold.KeepsLease(ProcessVerdict.ReusedPid, pidAlive: true).ShouldBeFalse();
    }

    [Test]
    public void unknown_parent_keeps_the_living_pid_check()
    {
        ParentHold.KeepsLease(ProcessVerdict.Unknown, pidAlive: true).ShouldBeTrue();
        ParentHold.KeepsLease(ProcessVerdict.Unknown, pidAlive: false).ShouldBeFalse();
    }

    [Test]
    public void same_parent_keeps_the_hold() =>
        ParentHold.KeepsLease(ProcessVerdict.AliveSame, pidAlive: true).ShouldBeTrue();

    [Test]
    public void dead_parent_releases_the_hold() =>
        ParentHold.KeepsLease(ProcessVerdict.Dead, pidAlive: true).ShouldBeFalse();
}
