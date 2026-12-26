using System.Threading.Channels;
using Antiphon.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

[Category("Unit")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class OwnedFixtureProcessTests
{
    private const string Nonce = "fixture-nonce";
    private static readonly FixtureProcessIdentity Original = new(123, 100);
    private static readonly FixtureProcessIdentity Replacement = new(123, 200);

    [Test]
    [Arguments("G1")]
    [Arguments("G2")]
    [Arguments("G3")]
    [Arguments("G4")]
    [Arguments("G5")]
    [Arguments("G6")]
    [Timeout(10_000)]
    public Task Spawn_and_cleanup_follow_the_owned_generation(string cut, CancellationToken ct) => cut switch
    {
        "G1" => StopBeforeBind(ct),
        "G2" => BindMissIsTerminal(ct),
        "G3" => ChallengeGuardsOpen(ct),
        "G4" => ExitBelongsToOriginal(ct),
        "G5" => ConcurrentStopsShareOutcome(ct),
        "G6" => CancelAndDuplicateAdmission(ct),
        _ => throw new ArgumentOutOfRangeException(nameof(cut), cut, null),
    };

    [Test]
    [Timeout(10_000)]
    public async Task Missing_pid_lookup_cannot_certify_fixture_holder_exit(CancellationToken ct)
    {
        if (OperatingSystem.IsLinux()) await VerifyRetainedProcFile(ct);

        var lookupAvailable = true;
        var lookups = 0;
        var challenged = false;
        var owner = new FixtureProcessOwner(Nonce, pid => FixtureProcessHandles.Open(pid,
            _ => throw new InvalidOperationException("An unsupported holder must never receive a stop request."),
            isWindows: false, isLinux: false, readIdentity: _ =>
            {
                lookups++;
                return lookupAvailable ? Original : null;
            }));

        var refusal = await Should.ThrowAsync<PlatformNotSupportedException>(async () =>
        {
            var admitted = await owner.BindAsync(new(Nonce, Original), (challenge, token) =>
            {
                challenged = true;
                return Reply(challenge, token);
            }, ct);
            lookupAvailable = false;
            (await owner.StopAsync()).ShouldBeNull("a failed PID lookup after admission cannot certify the holder's exit");
            admitted.ShouldBeNull("a holder without a generation-bound observer must not be admitted");
        });
        refusal.Message.ShouldContain("generation-bound");
        lookups.ShouldBe(0);
        challenged.ShouldBeFalse();
        (await owner.StopAsync()).ShouldBeNull();
    }

    private static async Task VerifyRetainedProcFile(CancellationToken ct)
    {
        var clock = new FakeTimeProvider();
        var pid = Environment.ProcessId;
        var identity = FixtureProcessIdentity.Read(pid).ShouldNotBeNull();
        RecordingProcStat? stat = null;
        var readsAtStopRequest = 0;
        var stopRequests = 0;
        var owner = new FixtureProcessOwner(Nonce, candidate => FixtureProcessHandles.OpenLinux(candidate, _ =>
        {
            stopRequests++;
            readsAtStopRequest = stat.ShouldNotBeNull().ReadCount;
            clock.Advance(FixtureProcessOwner.CleanupBudget);
            return Task.CompletedTask;
        }, _ => (-1, 38), openStat: holderPid => stat = new RecordingProcStat(holderPid)), clock);

        var admitted = await owner.BindAsync(new(Nonce, identity), (challenge, _) =>
            Task.FromResult<FixtureHolderProtocol.Reply?>(new(Nonce, challenge, identity)), ct);
        admitted.ShouldNotBeNull().Backend.ShouldBe("linux-procfs/control");
        var admittedStat = stat.ShouldNotBeNull();
        var admissionReads = admittedStat.ReadCount;

        await FixtureProcessIdentity.ForbidPidLookupsAsync(async () =>
        {
            var stopping = owner.StopAsync();
            var failure = await Should.ThrowAsync<InvalidOperationException>(async () => await stopping.WaitAsync(ct));
            failure.Message.ShouldContain(identity.ToString());
            failure.InnerException.ShouldBeAssignableTo<OperationCanceledException>(
                $"cleanup must reach the deadline for the live holder, observed {failure.InnerException?.Message}");
            stopping.IsFaulted.ShouldBeTrue("cleanup must issue no exit receipt for a holder still alive at the deadline");

            var forbiddenLookup = $"Numeric PID lookup for fixture holder {pid} is forbidden during cleanup.";
            Should.Throw<InvalidOperationException>(() => FixtureProcessIdentity.Read(pid))
                .Message.ShouldBe(forbiddenLookup);
            Should.Throw<InvalidOperationException>(() =>
            {
                using var reopened = FixtureProcessHandles.Open(pid, _ => Task.CompletedTask);
            }).Message.ShouldBe(forbiddenLookup);
            Should.Throw<InvalidOperationException>(() =>
            {
                using var reopened = new FixtureProcessHandles.LinuxProcStat(pid);
            }).Message.ShouldBe(forbiddenLookup);
        });

        stopRequests.ShouldBe(1);
        admissionReads.ShouldBeGreaterThan(0, "admission must read the original holder's procfs descriptor");
        readsAtStopRequest.ShouldBeGreaterThan(admissionReads, "cleanup must read the admitted descriptor before requesting stop");
        admittedStat.ReadCount.ShouldBeGreaterThan(readsAtStopRequest, "cleanup must also join through the admitted descriptor");
    }

    private sealed class RecordingProcStat(int pid) : FixtureProcessHandles.LinuxProcStat(pid)
    {
        public int ReadCount { get; private set; }

        public override (int Count, int Error) Read(byte[] buffer)
        {
            var result = base.Read(buffer);
            if (result.Count > 0) ReadCount++;
            return result;
        }
    }

    private static async Task StopBeforeBind(CancellationToken ct)
    {
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            var table = new FakeProcessTable();
            var holder = table.Start(Original);
            var owner = table.CreateOwner();
            var hello = new FixtureHolderProtocol.Hello(Nonce, holder.Identity);
            var staleMarker = Path.Combine(root, "holder.pid");
            await File.WriteAllTextAsync(staleMarker, "123", ct);

            holder.Exit(); // The timed push killed the original before admission.
            var unrelated = table.Start(Replacement);

            var stopped = await owner.StopAsync();
            var admitted = await owner.BindAsync(hello, Reply, ct);
            table.Signals.ShouldBeEmpty($"cleanup killed the unrelated process {unrelated.Identity} after the push timed out");
            table.Opens.ShouldBeEmpty("cleanup must never open the occupant of the stale PID");
            unrelated.HasExited.ShouldBeFalse();
            stopped.ShouldBeNull("cleanup has no admitted generation");
            admitted.ShouldBeNull("closed admission cannot capture the stale PID");
        }
        finally { OwnedTempRoot.Release(root); }
    }

    private static async Task BindMissIsTerminal(CancellationToken ct)
    {
        var table = new FakeProcessTable();
        var holder = table.Start(Original);
        var owner = table.CreateOwner();
        var hello = new FixtureHolderProtocol.Hello(Nonce, holder.Identity);
        holder.Exit();

        (await owner.BindAsync(hello, Reply, ct)).ShouldBeNull();
        table.Opens.ShouldBe([Original.Pid], "the first bind must hit a vacant PID");
        var replacement = table.Start(Replacement);

        var first = owner.StopAsync();
        var second = owner.StopAsync();
        second.ShouldBeSameAs(first);
        (await second).ShouldBeNull();
        (await owner.BindAsync(hello, Reply, ct)).ShouldBeNull();
        table.Opens.ShouldBe([Original.Pid], "a missed bind closes admission permanently");
        table.Signals.ShouldBeEmpty();
        replacement.HasExited.ShouldBeFalse();
    }

    private static async Task ChallengeGuardsOpen(CancellationToken ct)
    {
        // The original hello has arrived. The leaf exits and the kernel reuses its slot
        // before the owner opens a handle and asks the original connection to prove liveness.
        var table = new FakeProcessTable();
        var holder = table.Start(Original);
        var hello = new FixtureHolderProtocol.Hello(Nonce, holder.Identity);
        holder.Exit();
        var replacement = table.Start(Replacement);
        var owner = table.CreateOwner();
        var badBind = await owner.BindAsync(hello, (_, _) =>
        {
            table.Opens.ShouldBe([Original.Pid], "the fresh challenge follows handle acquisition");
            return Task.FromResult<FixtureHolderProtocol.Reply?>(null);
        }, ct);
        badBind.ShouldBeNull("the original peer is gone before it can answer the fresh challenge");
        table.Disposals.ShouldBe([Replacement]);
        (await owner.StopAsync()).ShouldBeNull();
        table.Signals.ShouldBeEmpty();
        replacement.HasExited.ShouldBeFalse();

        // Drive each reply field independently through the real validator. Leave the handle
        // valid at open in the missing-reply case, then cut the peer after the challenge.
        foreach (var fault in new[] { "eof", "replay", "nonce", "generation" })
        {
            var attempt = new FakeProcessTable();
            var original = attempt.Start(Original);
            var slot = attempt.CreateOwner();
            var result = await slot.BindAsync(hello, (challenge, _) =>
            {
                attempt.Opens.ShouldBe([Original.Pid]);
                var reply = new FixtureHolderProtocol.Reply(Nonce, challenge, Original);
                return Task.FromResult<FixtureHolderProtocol.Reply?>(fault switch
                {
                    "eof" => null,
                    "replay" => reply with { Challenge = "prior-challenge" },
                    "nonce" => reply with { Nonce = "another-launch" },
                    _ => reply with { Identity = Replacement },
                });
            }, ct);
            result.ShouldBeNull($"a {fault} reply must not admit the candidate");
            attempt.Disposals.ShouldBe([original.Identity]);
            (await slot.StopAsync()).ShouldBeNull();
            attempt.Signals.ShouldBeEmpty();
        }
    }

    private static async Task ExitBelongsToOriginal(CancellationToken ct)
    {
        var table = new FakeProcessTable();
        var original = table.Start(Original);
        var owner = table.CreateOwner();
        (await owner.BindAsync(new(Nonce, original.Identity), Reply, ct))!.Identity.ShouldBe(Original);
        original.Exit();
        var replacement = table.Start(Replacement);

        (await owner.StopAsync()).ShouldBe(Original);
        table.Opens.ShouldBe([Original.Pid], "exit must be observed through the already-open handle");
        table.Waits.ShouldBe([Original]);
        table.Signals.ShouldBeEmpty();
        replacement.HasExited.ShouldBeFalse();

        if (!OperatingSystem.IsLinux()) return;
        var askedPeerToStop = 0;
        using var portable = FixtureProcessHandles.OpenLinux(Environment.ProcessId, _ =>
        {
            askedPeerToStop++;
            return Task.CompletedTask;
        }, _ => (-1, 38)).ShouldNotBeNull("pidfd_open ENOSYS must select the procfs/control backend");
        portable.Backend.ShouldBe("linux-procfs/control");
        portable.Identity.Pid.ShouldBe(Environment.ProcessId);
        portable.Identity.StartTime.ShouldBeGreaterThan(0L);
        Guid.TryParse(portable.Identity.BootId, out _).ShouldBeTrue();
        portable.HasExited.ShouldBeFalse();
        await portable.RequestStopAsync(ct);
        askedPeerToStop.ShouldBe(1, "the fallback may request stop only through the captured peer");
    }

    private static async Task ConcurrentStopsShareOutcome(CancellationToken ct)
    {
        foreach (var outcome in new[] { "success", "deadline", "failure" })
        {
            var clock = new FakeTimeProvider();
            var table = new FakeProcessTable();
            var live = table.Start(Original);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            table.Wait = async token =>
            {
                token.IsCancellationRequested.ShouldBeFalse("cleanup must outlive the cancelled caller");
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                if (outcome == "failure") throw new IOException("fixture wait failed");
            };
            var owner = table.CreateOwner(clock);
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
            (await owner.BindAsync(new(Nonce, live.Identity), Reply, caller.Token)).ShouldNotBeNull();
            await caller.CancelAsync();

            var first = owner.StopAsync();
            try
            {
                var reached = await Task.WhenAny(entered.Task, first, Task.Delay(TimeSpan.FromSeconds(30), ct));
                reached.ShouldBeSameAs(entered.Task, "cleanup must attempt to join the original holder after caller cancellation");
                var second = owner.StopAsync();
                second.ShouldBeSameAs(first);
                second.IsCompleted.ShouldBeFalse("both callers must wait for the original holder");
                if (outcome == "deadline") clock.Advance(FixtureProcessOwner.CleanupBudget);
                else release.TrySetResult();

                if (outcome == "success")
                {
                    (await first.WaitAsync(ct)).ShouldBe(Original);
                    (await second).ShouldBe(Original);
                }
                else
                {
                    var finished = await Task.WhenAny(first, Task.Delay(TimeSpan.FromSeconds(30), ct));
                    finished.ShouldBeSameAs(first, "cleanup must return the shared failure within its independent deadline");
                    var error = await Should.ThrowAsync<InvalidOperationException>(async () => await first);
                    error.Message.ShouldContain(Original.ToString());
                    if (outcome == "deadline") error.InnerException.ShouldBeAssignableTo<OperationCanceledException>();
                    else error.InnerException.ShouldBeOfType<IOException>();
                }

                table.Signals.ShouldBe([Original]);
                table.Waits.ShouldBe([Original]);
                table.Disposals.ShouldBe([Original]);
            }
            finally
            {
                release.TrySetResult();
                try { await first; }
                catch when (outcome != "success") { }
            }
        }
    }

    private static async Task CancelAndDuplicateAdmission(CancellationToken ct)
    {
        var table = new FakeProcessTable();
        table.Start(Original);
        var owner = table.CreateOwner();
        var hello = new FixtureHolderProtocol.Hello(Nonce, Original);
        var reachedChallenge = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateBind = owner.BindAsync(hello, async (challenge, token) =>
        {
            reachedChallenge.SetResult();
            await release.Task.WaitAsync(token);
            return new(Nonce, challenge, Original);
        }, ct);
        try
        {
            await reachedChallenge.Task.WaitAsync(ct);
            (await owner.StopAsync()).ShouldBeNull("teardown closes pending admission");
        }
        finally { release.TrySetResult(); }
        (await lateBind).ShouldBeNull("a candidate returning after closure must not acquire custody");
        table.Disposals.ShouldBe([Original]);
        table.Signals.ShouldBeEmpty();

        var duplicate = new FakeProcessTable();
        duplicate.Start(Original);
        var bound = duplicate.CreateOwner();
        var winner = (await bound.BindAsync(hello, Reply, ct)).ShouldNotBeNull();
        (await bound.BindAsync(hello, Reply, ct)).ShouldBeNull("a duplicate must leave the original handle in custody");
        duplicate.Disposals.ShouldBe([Original], "the duplicate's handle must be disposed");
        duplicate.DisposedHandles.ShouldNotContain(winner);
        (await bound.StopAsync()).ShouldBe(Original);
        duplicate.DisposedHandles.Last().ShouldBeSameAs(winner);
        duplicate.Signals.ShouldBe([Original]);

        await VerifyLeafExit(FixtureHolderProtocol.Exit.Aborted, ct);
        await VerifyLeafExit(FixtureHolderProtocol.Exit.Disconnected, ct);
        await VerifyLeafExit(FixtureHolderProtocol.Exit.StartupExpired, ct);
        await VerifyLeafExit(FixtureHolderProtocol.Exit.LifetimeExpired, ct);
    }

    private static async Task VerifyLeafExit(FixtureHolderProtocol.Exit expected, CancellationToken ct)
    {
        var clock = new FakeTimeProvider();
        using var startup = new CancellationTokenSource(FixtureHolderProtocol.AdmissionBudget, clock);
        var inbound = Channel.CreateUnbounded<string>();
        var outbound = Channel.CreateUnbounded<string>();
        var waiting = Channel.CreateUnbounded<bool>();
        async ValueTask<string?> Read(CancellationToken token)
        {
            waiting.Writer.TryWrite(true);
            return await inbound.Reader.WaitToReadAsync(token) ? await inbound.Reader.ReadAsync(token) : null;
        }

        var leaf = FixtureHolderProtocol.HoldAsync(Read, (line, token) => outbound.Writer.WriteAsync(line, token).AsTask(),
            new(Nonce, Original), startup.Token, clock);
        try
        {
            await outbound.Reader.ReadAsync(ct); // hello
            await waiting.Reader.ReadAsync(ct);
            if (expected != FixtureHolderProtocol.Exit.StartupExpired)
            {
                await inbound.Writer.WriteAsync(Guid.NewGuid().ToString("N"), ct);
                await outbound.Reader.ReadAsync(ct); // fresh reply
                await waiting.Reader.ReadAsync(ct);
            }

            switch (expected)
            {
                case FixtureHolderProtocol.Exit.Aborted:
                    await inbound.Writer.WriteAsync(FixtureHolderProtocol.Abort, ct);
                    break;
                case FixtureHolderProtocol.Exit.Disconnected:
                    await inbound.Writer.WriteAsync(FixtureHolderProtocol.Admit, ct);
                    await waiting.Reader.ReadAsync(ct);
                    inbound.Writer.Complete();
                    break;
                case FixtureHolderProtocol.Exit.StartupExpired:
                    clock.Advance(FixtureHolderProtocol.AdmissionBudget);
                    break;
                case FixtureHolderProtocol.Exit.LifetimeExpired:
                    await inbound.Writer.WriteAsync(FixtureHolderProtocol.Admit, ct);
                    await waiting.Reader.ReadAsync(ct);
                    clock.Advance(FixtureHolderProtocol.LifetimeBudget);
                    break;
            }

            var finished = await Task.WhenAny(leaf, Task.Delay(TimeSpan.FromSeconds(30), ct));
            finished.ShouldBeSameAs(leaf, $"the child must exit from {expected} with no competing release");
            (await leaf).ShouldBe(expected);
        }
        finally
        {
            inbound.Writer.TryComplete();
            clock.Advance(FixtureHolderProtocol.AdmissionBudget + FixtureHolderProtocol.LifetimeBudget);
            await leaf.WaitAsync(ct);
        }
    }

    private static Task<FixtureHolderProtocol.Reply?> Reply(string challenge, CancellationToken _) =>
        Task.FromResult<FixtureHolderProtocol.Reply?>(new(Nonce, challenge, Original));

    private sealed class FakeProcessTable
    {
        private Generation? _occupant;

        public List<int> Opens { get; } = [];
        public List<FixtureProcessIdentity> Signals { get; } = [];
        public List<FixtureProcessIdentity> Waits { get; } = [];
        public List<FixtureProcessIdentity> Disposals { get; } = [];
        public List<OwnedFixtureProcess> DisposedHandles { get; } = [];
        public Func<CancellationToken, Task> Wait { get; set; } = _ => Task.CompletedTask;

        public Generation Start(FixtureProcessIdentity identity)
        {
            (_occupant is null || _occupant.HasExited).ShouldBeTrue("PID reuse requires the prior generation to exit");
            return _occupant = new Generation(identity);
        }

        public FixtureProcessOwner CreateOwner(TimeProvider? clock = null) => new(Nonce, Open, clock);

        private OwnedFixtureProcess? Open(int pid)
        {
            Opens.Add(pid);
            return _occupant is { HasExited: false } current && current.Identity.Pid == pid ? new Handle(current, this) : null;
        }

        public sealed class Generation(FixtureProcessIdentity identity)
        {
            public FixtureProcessIdentity Identity { get; } = identity;
            public bool HasExited { get; private set; }
            public void Exit() => HasExited = true;
        }

        private sealed class Handle(Generation generation, FakeProcessTable table)
            : OwnedFixtureProcess(generation.Identity, "fake")
        {
            public override bool HasExited => generation.HasExited;

            public override Task RequestStopAsync(CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                table.Signals.Add(Identity);
                generation.Exit();
                return Task.CompletedTask;
            }

            public override Task WaitForExitAsync(CancellationToken ct)
            {
                table.Waits.Add(Identity);
                return table.Wait(ct);
            }

            public override void Dispose()
            {
                table.Disposals.Add(Identity);
                table.DisposedHandles.Add(this);
            }
        }
    }
}
