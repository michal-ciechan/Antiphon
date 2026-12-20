using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging;
using Shouldly;
using TUnit.Core;
using static Antiphon.SessionRunner.Tests.C0824SlotScratch;

namespace Antiphon.SessionRunner.Tests;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(60_000)] // CARD-1722 Git floor, as for C0824WorkspaceSlotProcessScanTests.
public sealed class C2616SettledSlotHolderTests
{
    private const string Report = ".antiphon/reports/r.md";
    private const string Sentinel = "untrusted-2616-";
    private static WorkspaceSlotHolder Holder(int pid, string kind) => new(pid, Sentinel + "argv", kind);

    [Test]
    public async Task Settled_holder_warns_then_releases(CancellationToken ct)
    {
        using var scratch = Create();
        var trace = new Trace(scratch);
        using var pool = trace.Pool;
        var b = await pool.LeaseAsync(scratch.RequestB(), ct);
        (await pool.ReleaseAsync(new(b.SlotId, b.Generation, TaskB), ct)).Outcome.ShouldBe("released");
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        (a.Path, a.Generation).ShouldBe((b.Path, 2));
        var directory = pool.Ledger().Slot(a.SlotId)!.DirectoryGeneration;
        directory.ShouldBe(1);
        Plant(a.Path, Report, "retained A");
        var held = new HolderScan(true, [Holder(9000001, "cwd")]);
        trace.Arm(a, held);
        var release = new PhoneHomeWorkspaceSlotReleaseRequest(a.SlotId, a.Generation, TaskA, TaskSettled: true);

        async Task Refused(PhoneHomeWorkspaceSlotReleaseRequest stale, string reason)
        {
            var before = trace.LedgerBytes();
            var tree = Tree(a.Path);
            var refusal = await Should.ThrowAsync<PhoneHomeAdmissionException>(() => pool.ReleaseAsync(stale, ct));
            refusal.Message.ShouldBe(reason);
            trace.LedgerBytes().ShouldBe(before);
            Tree(a.Path).ShouldBe(tree);
            trace.Table[a.Path].Holders.Single().Pid.ShouldBe(9000001);
            trace.Events.ShouldBeEmpty();
        }
        await Refused(release with { Generation = b.Generation }, WorkspaceSlotCodes.GenerationMismatch);
        await Refused(release with { TaskId = TaskB }, WorkspaceSlotCodes.TaskMismatch);

        (await pool.ReleaseAsync(release, ct)).Outcome.ShouldBe("deferred");
        AssertHeld(pool, a, TaskA, true, 1, T0.AddMinutes(1), "retained A");
        trace.Scans.Count.ShouldBe(1);
        var first = trace.Warnings.ToArray();
        trace.Table.Remove(a.Path);
        var tick = TimeSpan.FromTicks(1);
        scratch.Clock.Advance(TimeSpan.FromMinutes(1) - tick);
        (await pool.ReleaseAsync(release, ct)).Outcome.ShouldBe("deferred");
        await pool.MaintainAsync(ct);
        AssertHeld(pool, a, TaskA, true, 1, T0.AddMinutes(1), "retained A");
        trace.Scans.Count.ShouldBe(1);
        trace.Events.ShouldNotContain("before-clean");

        scratch.Clock.Advance(tick);
        (await pool.ReleaseAsync(release, ct)).Outcome.ShouldBe("released", "due-release");
        var due = trace.Scans[1];
        due.At.ShouldBe(T0.AddMinutes(1));
        due.Path.ShouldBe(a.Path);
        due.Result.Complete.ShouldBeTrue();
        due.Result.Holders.ShouldBeEmpty();
        due.Index.ShouldBeLessThan(trace.Events.IndexOf("before-clean"));
        var free = pool.Ledger().Slot(a.SlotId)!;
        (free.State, free.Path, free.DirectoryGeneration).ShouldBe((WorkspaceSlotStates.Free, a.Path, directory));
        pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
        File.ReadAllText($"{pool.RetainedRoot}/{TaskA:N}/2/{Report}").ShouldBe("retained A");
        var events = trace.Events.Count;
        (await pool.ReleaseAsync(release, ct)).Outcome.ShouldBe("already_free");
        trace.Events.Count.ShouldBe(events);

        Console.WriteLine($"Git requests including in-process reads: {scratch.Argv.Count}");
        first.Length.ShouldBe(1, "first-defer-warning");
        trace.Warnings.Count.ShouldBe(1);
        trace.AssertWarning(0, a, directory, "defer", true, 1, "9000001:cwd");
    }

    [Test]
    public async Task Uncertain_holders_warn_and_stay_quarantined(CancellationToken ct)
    {
        using var scratch = Create();
        var trace = new Trace(scratch);
        using var pool = trace.Pool;
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        var directory = pool.Ledger().Slot(a.SlotId)!.DirectoryGeneration;
        Plant(a.Path, Report, "held A");
        trace.Arm(a, new(false, [], new(8000, null, true, Sentinel + "stderr")));
        (await pool.ReleaseAsync(new(a.SlotId, a.Generation, TaskA, TaskSettled: true), ct))
            .Outcome.ShouldBe("deferred", "incomplete-hold");
        int[] counts = [trace.Warnings.Count, 0, 0, 0];
        AssertHeld(pool, a, TaskA, true, 1, T0.AddMinutes(1), "held A");
        var cwd = Holder(9000001, "cwd");
        var fd = Holder(9000002, "fd");
        var unknown = Holder(9000003, Sentinel + "kind");
        WorkspaceSlotHolder[][] observations =
        [
            [cwd], [fd], [Holder(0, "cwd"), cwd, fd, unknown, Holder(9000004, "cwd")],
        ];
        int[] minutes = [0, 1, 3, 7];
        for (var i = 1; i <= 3; i++)
        {
            trace.Table[a.Path] = new(true, observations[i - 1]);
            var previousWarnings = trace.Warnings.Count;
            scratch.Clock.Advance(TimeSpan.FromMinutes(minutes[i] - minutes[i - 1]));
            await pool.MaintainAsync(ct);
            counts[i] = trace.Warnings.Count - previousWarnings;
            if (i < 3)
                AssertHeld(pool, a, TaskA, true, i + 1, T0.AddMinutes(minutes[i + 1]), "held A");
        }
        trace.Scans.Select(s => s.At).ShouldBe(minutes.Select(m => T0.AddMinutes(m)));
        trace.Scans.All(s => s.Path == a.Path).ShouldBeTrue();
        trace.Events.ShouldNotContain("before-clean");
        var row = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        AssertLocked(row, a, TaskA, directory, "held A");
        row.SettledLeaseGeneration.ShouldBe(a.Generation);
        row.LastAutoCheckAt.ShouldBe(scratch.Clock.GetUtcNow());
        row.Outcome.ShouldBe(OperatingSystem.IsLinux() ? "automatic: holders" : "automatic: protected_removal_unsupported");
        if (OperatingSystem.IsLinux())
            trace.Rechecks.ShouldHaveSingleItem().Result.Holders.ShouldBe(observations[2]);
        row.Error.ShouldContain("pid=9000003");
        row.Error.ShouldContain(Sentinel + "kind");
        var replacement = pool.Ledger().Slot(a.SlotId)!;
        replacement.State.ShouldBe(WorkspaceSlotStates.Free);
        replacement.Path.ShouldNotBe(a.Path);
        replacement.DirectoryGeneration.ShouldBeGreaterThan(directory);
        var warningsA = trace.Warnings.Count;

        var b = await pool.LeaseAsync(scratch.RequestB(), ct);
        (b.SlotId, b.Path).ShouldBe((a.SlotId, replacement.Path));
        Plant(b.Path, Report, "live B");
        trace.Table[b.Path] = new(true, [Holder(9000005, "fd")]);
        var before = trace.Scans.Count;
        scratch.Clock.Advance(TimeSpan.FromMinutes(1));
        await pool.MaintainAsync(ct);
        var live = pool.Ledger().Slot(b.SlotId)!;
        live.State.ShouldBe(WorkspaceSlotStates.Leased);
        live.ReleaseRequested.ShouldBeFalse();
        trace.Scans.Count.ShouldBe(before);
        var start = scratch.Clock.GetUtcNow();
        (await pool.ReleaseAsync(new(b.SlotId, b.Generation, TaskB, TaskSettled: false), ct)).Outcome.ShouldBe("deferred");
        var firstB = trace.Warnings.Count - warningsA;
        for (var i = 1; i <= 3; i++)
        {
            AssertHeld(pool, b, TaskB, false, i, start.AddMinutes(minutes[i]), "live B");
            scratch.Clock.Advance(TimeSpan.FromMinutes(minutes[i] - minutes[i - 1]));
            await pool.MaintainAsync(ct);
        }
        trace.Scans.Skip(before).Select(s => s.At).ShouldBe(minutes.Select(m => start.AddMinutes(m)));
        trace.Scans.Skip(before).All(s => s.Path == b.Path && s.Result.Holders.Single().Pid == 9000005).ShouldBeTrue();
        trace.Table[a.Path].Holders.Select(h => h.Pid).ShouldBe(new[] { 0, 9000001, 9000002, 9000003, 9000004 });
        var unsettled = pool.Ledger().QuarantinedDirectories.Single(q => q.Path == b.Path);
        AssertLocked(unsettled, b, TaskB, replacement.DirectoryGeneration, "live B");
        unsettled.SettledLeaseGeneration.ShouldBeNull();
        trace.Table.Remove(b.Path);
        await pool.MaintainAsync(ct);
        var rows = pool.Ledger().QuarantinedDirectories;
        rows.Count.ShouldBe(2);
        AssertLocked(rows.Single(q => q.Path == a.Path), a, TaskA, directory, "held A");
        unsettled = rows.Single(q => q.Path == b.Path);
        AssertLocked(unsettled, b, TaskB, replacement.DirectoryGeneration, "live B");
        unsettled.LastAutoCheckAt.ShouldBeNull();
        unsettled.SettledLeaseGeneration.ShouldBeNull();
        trace.Scans.Count.ShouldBe(before + 4);
        trace.Rechecks.Count.ShouldBe(OperatingSystem.IsLinux() ? 6 : 0);
        trace.Rechecks.All(scan => scan.Path == a.Path && scan.Result.Holders.SequenceEqual(observations[2])).ShouldBeTrue();
        trace.Events.ShouldNotContain("before-quarantine-removal");
        trace.Events.ShouldNotContain("before-clean");

        Console.WriteLine($"Git requests including in-process reads: {scratch.Argv.Count}");
        counts.ShouldBe(new[] { 1, 1, 1, 1 }, "due-warnings");
        trace.Warnings.Any(w => w.Text.Contains(Sentinel) || w.Text.Contains(a.Path) || w.Text.Contains(b.Path)
            || w.Text.Contains("argv0=") || w.Text.Contains("stderr=")).ShouldBeFalse("warning-leak");
        trace.AssertWarning(0, a, directory, "defer", false, 0, "none");
        trace.AssertWarning(1, a, directory, "defer", true, 1, "9000001:cwd");
        trace.AssertWarning(2, a, directory, "defer", true, 1, "9000002:fd");
        trace.AssertWarning(3, a, directory, "quarantine", true, 5, "9000001:cwd,9000002:fd,9000003:other");
        firstB.ShouldBe(0, "unsettled-warning");
        trace.Warnings.Count.ShouldBe(warningsA);
    }

    private static void AssertHeld(RunnerWorkspaceSlotPool pool, WorkspaceSlotLease lease, Guid task, bool settled,
        int attempt, DateTimeOffset due, string evidence)
    {
        var slot = pool.Ledger().Slot(lease.SlotId)!;
        (slot.State, slot.TaskId, slot.Path, slot.LeaseGeneration)
            .ShouldBe((WorkspaceSlotStates.Leased, (Guid?)task, lease.Path, lease.Generation));
        slot.ReleaseRequested.ShouldBeTrue();
        slot.SettledRelease.ShouldBe(settled);
        slot.LingerAttempts.ShouldBe(attempt);
        slot.NextLingerAt.ShouldBe(due);
        File.ReadAllText(Path.Combine(lease.Path, Report)).ShouldBe(evidence);
    }

    private static void AssertLocked(QuarantinedDirectoryRecord row, WorkspaceSlotLease lease, Guid task,
        int directory, string evidence)
    {
        (row.Class, row.Reason).ShouldBe(("custody", "lingering"));
        (row.Path, row.SlotId, row.TaskId, row.DirectoryGeneration).ShouldBe((lease.Path, lease.SlotId, (Guid?)task, directory));
        row.IsOpen.ShouldBeTrue();
        row.Locked.ShouldBeTrue();
        row.Disposition.ShouldBeNull();
        row.AutoRemovalStarted.ShouldBeFalse();
        var pointer = File.ReadAllText(Path.Combine(lease.Path, ".git")).Trim();
        pointer.ShouldStartWith("gitdir: ");
        File.ReadAllText(Path.Combine(lease.Path, pointer["gitdir: ".Length..], "locked")).ShouldContain("custody lingering");
        File.ReadAllText(Path.Combine(lease.Path, Report)).ShouldBe(evidence);
    }

    private sealed record Probe(int Index, string Path, DateTimeOffset At, HolderScan Result, byte[] Ledger, WorkspaceSlotRecord Slot);
    private sealed record Warning(int Index, Dictionary<string, object?> Fields, string Text, byte[] Ledger);

    private sealed class Trace : IWorkspaceSlotProcessProbe, IWorkspaceHolderScan, ILogger
    {
        private readonly C0824SlotScratch _scratch;
        private bool _armed;
        public RunnerWorkspaceSlotPool Pool { get; }
        public List<string> Events { get; } = [];
        public List<Probe> Scans { get; } = [];
        public List<Probe> Rechecks { get; } = [];
        public List<Warning> Warnings { get; } = [];
        public Dictionary<string, HolderScan> Table { get; } = [];

        public Trace(C0824SlotScratch scratch)
        {
            _scratch = scratch;
            var service = scratch.Service();
            Pool = new(service, Settings(), 1, scratch.Clock, scratch.FileSystem, this, scratch.Disk, logger: this);
            service.SlotPool = Pool;
            Pool.PhaseCut = Events.Add;
        }

        public byte[] LedgerBytes() => File.ReadAllBytes(Path.Combine(Pool.LedgerRoot, "ledger.json"));

        public void Arm(WorkspaceSlotLease lease, HolderScan first)
        {
            _armed = true;
            Events.Clear();
            Warnings.Clear();
            Table[lease.Path] = first;
        }

        public IReadOnlyList<WorkspaceSlotHolder> Holders(string path) => throw new InvalidOperationException("holders-only fallback");
        public HolderScan ScanForUnlink(string path, CancellationToken ct) => throw new InvalidOperationException("unexpected unlink");

        public HolderScan Scan(string path)
        {
            if (!_armed) return new(true, []);
            var result = Table.GetValueOrDefault(path) ?? new HolderScan(true, []);
            if (!result.Complete) Table.Remove(path); // one incomplete sample, subsequent reset scans would be empty
            var state = Pool.Ledger();
            var probes = state.QuarantinedDirectories.Any(row => row.IsOpen && row.Path == path) ? Rechecks : Scans;
            probes.Add(new(Events.Count, path, _scratch.Clock.GetUtcNow(), result, LedgerBytes(), state.Slots.Single()));
            Events.Add("scan");
            return result;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Warning) return;
            var fields = ((IEnumerable<KeyValuePair<string, object?>>)(object)state!).ToDictionary();
            var text = formatter(state, exception) + exception + string.Join(" ", fields);
            Warnings.Add(new(Events.Count, fields, text, LedgerBytes()));
            Events.Add("warning");
        }

        public void AssertWarning(int index, WorkspaceSlotLease lease, int directory, string decision,
            bool complete, int count, string sample)
        {
            var warning = Warnings[index];
            var scan = Scans[index];
            Events[scan.Index - 1].ShouldBe("releasing");
            warning.Index.ShouldBe(scan.Index + 1);
            warning.Ledger.ShouldBe(scan.Ledger);
            scan.Slot.State.ShouldBe(WorkspaceSlotStates.Releasing);
            scan.Slot.SettledRelease.ShouldBeTrue();
            (scan.Slot.Id, scan.Slot.TaskId, scan.Slot.LeaseGeneration, scan.Slot.DirectoryGeneration)
                .ShouldBe((lease.SlotId, (Guid?)TaskA, lease.Generation, directory));
            var fields = warning.Fields;
            fields.Count.ShouldBe(10); // nine safe properties and the template
            fields["SlotId"].ShouldBe(lease.SlotId);
            fields["TaskId"].ShouldBe(TaskA);
            fields["LeaseGeneration"].ShouldBe(lease.Generation);
            fields["DirectoryGeneration"].ShouldBe(directory);
            fields["Attempt"].ShouldBe(index + 1);
            fields["Decision"].ShouldBe(decision);
            fields["ScanComplete"].ShouldBe(complete);
            fields["HolderCount"].ShouldBe(count);
            fields["Sample"].ShouldBe(sample);
        }
    }
}
