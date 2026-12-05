using System.Globalization;
using Antiphon.Tests.Infrastructure;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

[Category("Unit")]
public sealed class OwnedFixtureProcessTests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void Spawn_and_cleanup_follow_the_owned_generation(bool pushBudgetKillsHolder)
    {
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            var table = new FakeProcessTable();
            var holder = table.Start(new ProcessIdentity(Pid: 123, StartTime: 100));
            var capturedWhileAlive = holder.Identity;
            var pidFile = Path.Combine(root, "holder.pid");
            File.WriteAllText(pidFile, capturedWhileAlive.Pid.ToString(CultureInfo.InvariantCulture));

            if (pushBudgetKillsHolder)
            {
                // The budget's tree kill has already completed when the stale marker is read.
                holder.Exit();
                var unrelated = table.Start(capturedWhileAlive with { StartTime = 200 });

                LandingGitTests.KillHolder(pidFile, table.Open);

                table.Signalled.ShouldBeEmpty($"cleanup killed the unrelated process {unrelated.Identity} after the push timed out");
                table.Opened.ShouldBeEmpty("cleanup must not reopen or adopt the stale PID");
                unrelated.HasExited.ShouldBeFalse();
            }
            else
            {
                LandingGitTests.KillHolder(pidFile, table.Open);

                table.Signalled.ShouldBe([capturedWhileAlive]);
                holder.HasExited.ShouldBeTrue();
            }
        }
        finally
        {
            OwnedTempRoot.Release(root);
        }
    }

    private readonly record struct ProcessIdentity(int Pid, long StartTime);

    private sealed class FakeProcessTable
    {
        private FakeProcess? occupant;

        public List<ProcessIdentity> Opened { get; } = [];
        public List<ProcessIdentity> Signalled { get; } = [];

        public FakeProcess Start(ProcessIdentity identity)
        {
            (occupant is null || occupant.HasExited).ShouldBeTrue("the old occupant must exit before its PID can be reused");
            return occupant = new FakeProcess(identity, Signalled);
        }

        public LandingGitTests.IHolderProcess Open(int pid)
        {
            if (occupant is null || occupant.Identity.Pid != pid || occupant.HasExited)
                throw new ArgumentException("No live process owns the PID.", nameof(pid));

            Opened.Add(occupant.Identity);
            return occupant;
        }
    }

    private sealed class FakeProcess(ProcessIdentity identity, List<ProcessIdentity> signalled)
        : LandingGitTests.IHolderProcess
    {
        public ProcessIdentity Identity { get; } = identity;
        public bool HasExited { get; private set; }

        public void Kill(bool entireProcessTree)
        {
            entireProcessTree.ShouldBeTrue("the predecessor requests a tree kill");
            signalled.Add(Identity);
            Exit();
        }

        public void Exit() => HasExited = true;
        public void Dispose() { }
    }
}
