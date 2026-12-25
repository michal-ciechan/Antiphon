using System.IO.Abstractions;
using System.Text.Json.Nodes;
using Antiphon.Nightly;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

[Category("Unit")]
public sealed class RetirementCoordinatorDrainTests
{
    [Test]
    public void Late_poll_drains_both_completed_eof_reads()
    {
        var (exit, receipt, child) = CoordinateAtDeadline(1, child =>
        {
            child.Output.Complete();
            child.Error.Complete();
        });

        exit.ShouldBe(0, receipt);
        receipt.ShouldBe(Receipt(0));
        child.WaitedForExit.ShouldBeTrue();
    }

    [Test]
    public void Reads_ready_at_the_deadline_win()
    {
        var (exit, receipt, child) = CoordinateAtDeadline(0, child =>
        {
            child.Output.Complete();
            child.Error.Complete();
        });

        exit.ShouldBe(0, receipt);
        receipt.ShouldBe(Receipt(0));
        child.WaitedForExit.ShouldBeTrue();
    }

    [Test]
    public void Open_stdout_still_refuses_after_the_deadline()
    {
        var (exit, receipt, child) = CoordinateAtDeadline(1, child => child.Error.Complete());

        exit.ShouldBe(2);
        receipt.ShouldBe(Receipt(2, C1609Coordinator.Site, "drain"));
        child.Output.PendingRead!.IsCompleted.ShouldBeFalse();
        child.WaitedForExit.ShouldBeFalse();
    }

    [Test]
    public void Ready_stdout_is_consumed_before_refusing_open_stderr()
    {
        var (exit, receipt, child) = CoordinateAtDeadline(1, child =>
        {
            child.Output.Write("ordinary output\n");
            child.Output.Complete();
        });

        exit.ShouldBe(2);
        receipt.ShouldBe(Receipt(2, C1609Coordinator.Site, "drain"));
        // An ordinary stdout line is discarded. The next stdout read reaches EOF even though stderr stays open.
        child.Output.Reads.ShouldBe(2);
        child.Error.PendingRead!.IsCompleted.ShouldBeFalse();
        child.WaitedForExit.ShouldBeFalse();
    }

    [Test]
    public void Late_eof_preserves_a_failed_ssh_exit()
    {
        var (exit, receipt, child) = CoordinateAtDeadline(1, child =>
        {
            child.Output.Complete();
            child.Error.Complete();
        }, childExit: 7);

        exit.ShouldBe(7, receipt);
        receipt.ShouldBe(Receipt(7));
        child.WaitedForExit.ShouldBeTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void Follow_up_read_cannot_erase_an_overdue_pipe(bool stdoutReady)
    {
        var (exit, receipt, child) = CoordinateAtDeadline(1, child =>
        {
            var ready = stdoutReady ? child.Output : child.Error;
            var pending = stdoutReady ? child.Error : child.Output;
            QueueTwoChunks(ready);
            ready.OnFollowUpRead = pending.Complete;
        });

        exit.ShouldBe(2, receipt);
        receipt.ShouldBe(Receipt(2, C1609Coordinator.Site, "drain"));
        (stdoutReady ? child.Output : child.Error).Reads.ShouldBe(2);
        child.WaitedForExit.ShouldBeFalse();
    }

    [Test]
    public void Eof_at_the_deadline_wins_with_two_buffered_chunks_on_the_other_pipe()
    {
        var (exit, receipt, child) = CoordinateAtDeadline(0, child =>
        {
            QueueTwoChunks(child.Error);
            child.Output.Complete();
        });

        exit.ShouldBe(0, receipt);
        receipt.ShouldBe(Receipt(0));
        child.Error.Reads.ShouldBe(3);
        child.WaitedForExit.ShouldBeTrue();
    }

    [Test]
    public void Buffered_proof_request_from_exited_peer_starts_no_proof_processes()
    {
        var child = new ExitedChild(0);
        using var world = new C590BridgeWorld { CoordinatorProcess = child };
        Directory.CreateDirectory(world.Remote);
        File.WriteAllText(Path.Combine(world.Remote, "c590-result.json"), """{"accepted":true}""");
        File.WriteAllText(Path.Combine(world.Remote, "private-origins.txt"), "");
        world.Rules(new JsonArray(new JsonObject
        {
            ["name"] = "scp",
            ["copyFrom"] = world.Remote,
        }));
        child.Output.Write($"C1609_PROOF_REQUEST {new string('1', 32)} {new string('2', 32)} initial none {new string('3', 64)}\n");
        child.Output.Complete();
        child.Error.Complete();

        var (exit, receipt) = Coordinate(world, new FakeTimeProvider(), () => throw new InvalidOperationException("Both pipes are ready."));

        (world.Names().Length - 1).ShouldBe(0, "only the coordinator SSH child should start");
        exit.ShouldBe(2, receipt);
        receipt.ShouldBe(Receipt(2, C1609Coordinator.Site, "controller-eof"));
    }

    private static void QueueTwoChunks(ObservedPipe pipe)
    {
        // Fill the first 4096-character read and leave data buffered for its follow-up.
        pipe.Write(new string('x', 4095) + "\nsecond chunk\n");
        pipe.Complete();
    }

    private static (int Exit, string Receipt, ExitedChild Child) CoordinateAtDeadline(int lateByMs, Action<ExitedChild> closePipes, int childExit = 0)
    {
        var child = new ExitedChild(childExit);
        using var world = new C590BridgeWorld { CoordinatorProcess = child };
        var clock = new FakeTimeProvider();
        var polls = 0;

        void Poll()
        {
            if (++polls == 1)
            {
                // The first poll has observed SSH exit with two pending reads. At a late poll, the pipes
                // become ready inside the two-second window and the coordinator is scheduled after it.
                clock.Advance(TimeSpan.FromMilliseconds(lateByMs > 0 ? 1999 : 2000));
                closePipes(child);
                if (lateByMs > 0) clock.Advance(TimeSpan.FromMilliseconds(lateByMs + 1));
            }
            else
            {
                clock.Advance(TimeSpan.FromMilliseconds(10));
            }
        }

        var (exit, receipt) = Coordinate(world, clock, Poll);
        return (exit, receipt, child);
    }

    private static (int Exit, string Receipt) Coordinate(C590BridgeWorld world, FakeTimeProvider clock, Action poll)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var receiptPath = Path.Combine(world.Root, "remote-output.txt");
        var session = new C590Bridge.Session(world.Checkout, world.Host(output, error), new FileSystem(), world.Seams(), false);
        var exit = session.Coordinate("true", world.Root, "c727aabbccddee00", "c1008" + new string('4', 32), "", receiptPath, clock, poll);
        return (exit, File.ReadAllText(receiptPath));
    }

    private static string Receipt(int exit, string site = "", string reason = "") =>
        $"transport-exit={exit}\nfailure-line=0\nfailure-script={site}\nfailure-reason={reason}\n";

    private sealed class ExitedChild(int exitCode) : IC1609Duplex
    {
        public ObservedPipe Output { get; } = new();
        public ObservedPipe Error { get; } = new();
        public bool WaitedForExit { get; private set; }
        public TextReader Stdout => Output;
        public TextReader Stderr => Error;
        public TextWriter Stdin => TextWriter.Null;
        public bool HasExited => true;
        public int ExitCode => exitCode;

        public bool WaitForExit(int milliseconds)
        {
            WaitedForExit = true;
            return true;
        }

        public void Kill() => throw new InvalidOperationException("SSH has already exited.");
        public void Dispose() { }
    }

    private sealed class ObservedPipe : TextReader
    {
        private readonly C590BridgeWorld.QueueReader _pipe = new();

        public int Reads { get; private set; }
        public Task<int>? PendingRead { get; private set; }
        public Action? OnFollowUpRead { get; set; }

        public void Write(string text) => _pipe.Write(text);
        public void Complete() => _pipe.Complete();

        public override Task<int> ReadAsync(char[] buffer, int index, int count)
        {
            Reads++;
            PendingRead = _pipe.ReadAsync(buffer, index, count);
            if (Reads == 2) OnFollowUpRead?.Invoke();
            return PendingRead;
        }
    }
}
