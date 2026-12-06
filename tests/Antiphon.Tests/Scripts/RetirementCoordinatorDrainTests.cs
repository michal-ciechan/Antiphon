using System.IO.Abstractions;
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

    private static (int Exit, string Receipt, ExitedChild Child) CoordinateAtDeadline(int lateByMs, Action<ExitedChild> closePipes, int childExit = 0)
    {
        var child = new ExitedChild(childExit);
        using var world = new C590BridgeWorld { CoordinatorProcess = child };
        using var output = new StringWriter();
        using var error = new StringWriter();
        var clock = new FakeTimeProvider();
        var receiptPath = Path.Combine(world.Root, "remote-output.txt");
        var session = new C590Bridge.Session(world.Checkout, world.Host(output, error), new FileSystem(), world.Seams(), false);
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

        var exit = session.Coordinate("true", world.Root, "c727aabbccddee00", "", "", receiptPath, clock, Poll);
        return (exit, File.ReadAllText(receiptPath), child);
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

        public void Write(string text) => _pipe.Write(text);
        public void Complete() => _pipe.Complete();

        public override Task<int> ReadAsync(char[] buffer, int index, int count)
        {
            Reads++;
            return PendingRead = _pipe.ReadAsync(buffer, index, count);
        }
    }
}
