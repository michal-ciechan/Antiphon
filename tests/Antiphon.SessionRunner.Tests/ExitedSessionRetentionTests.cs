using System.Text;
using Antiphon.PtyHost.Protocol;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// CARD-2738: an exited session stays in the runner until its slot is released, often for days. Its
/// screen output is kept compressed and reads back unchanged, and its Claude transcript loop stops
/// polling once the file has been quiet, without missing a later change or a revoked claim.
/// </summary>
public class ExitedSessionRetentionTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    [Test]
    public async Task Screen_output_is_packed_at_exit_and_reads_back_exactly()
    {
        await using var session = NewSession(cap: 256 * 1024);
        var expected = Fill(session, 400_000);
        var live = session.HeldLiveBuffer;
        live.Packed.ShouldBeFalse("a running session is read often and keeps its text as it is");

        session.ExitForTest(Exited());

        var held = session.HeldLiveBuffer;
        held.Packed.ShouldBeTrue();
        held.Bytes.ShouldBeLessThan(live.Bytes / 5, $"from {live.Bytes} bytes");
        (await Raw(session)).ShouldBe(expected);
        (await Raw(session)).ShouldBe(expected, "a read must not use the packed text up");
    }

    [Test]
    public async Task Output_after_the_exit_is_appended_to_the_packed_text()
    {
        await using var session = NewSession(cap: 1000);
        var expected = Fill(session, 1500);
        session.ExitForTest(Exited());

        session.OutputForTest(1_000_001, "late");
        (await Raw(session)).ShouldBe(expected + "late");

        // Trimming goes on over the whole text, as it does for a running session.
        session.OutputForTest(1_000_002, new string('z', 600));
        (await Raw(session)).ShouldBe((expected + "late" + new string('z', 600))[^1000..]);
    }

    [Test]
    public async Task Clearing_an_exited_session_clears_the_packed_text()
    {
        await using var session = NewSession(cap: 1000);
        Fill(session, 900);
        session.ExitForTest(Exited());

        await session.ClearLiveBufferAsync(CancellationToken.None);

        (await Raw(session)).ShouldBe("");
        session.HeldLiveBuffer.Packed.ShouldBeFalse();
    }

    [Test]
    public void Packed_text_keeps_half_a_surrogate_pair()
    {
        // A trim cuts at a character count, so the text can start with the second half of an emoji.
        var text = new StringBuilder("😀 done 日本語 😀");
        text.Remove(0, 1);

        var packed = PackedText.Pack(text);

        packed.Length.ShouldBe(text.Length);
        packed.Unpack().ShouldBe(text.ToString());
    }

    [Test]
    public async Task Finished_transcript_stops_being_polled_and_stays_complete()
    {
        SkipWithoutFileIdentity();
        await using var world = World.Start();
        world.WriteNeighbour();
        await world.Until(() => world.Tailer.HeldCandidates.Probes == 1, "the fork scan to look at the neighbour");
        world.Tailer.NotifyChildExited();
        await world.UntilAsleep();
        world.Tailer.Snapshot().TerminalComplete.ShouldBeTrue();
        world.Tailer.HeldCandidates.Probes.ShouldBe(0, "the fork scan's candidates go too");

        // Polling is at most one quiet poll apart, so this window holds one if the loop still runs.
        var polls = world.Polls;
        await Task.Delay(TranscriptTailer.QuietPollCap + TimeSpan.FromMilliseconds(500));

        world.Polls.ShouldBe(polls);
        world.Tailer.IsAsleep.ShouldBeTrue("reading an unchanged transcript must not wake the loop");
        world.Tailer.Snapshot().TerminalComplete.ShouldBeTrue();
    }

    [Test]
    public async Task Running_session_is_never_put_to_sleep()
    {
        await using var world = World.Start();
        await world.Until(() => world.Polls >= 5, "five polls");
        world.Tailer.IsAsleep.ShouldBeFalse();
    }

    [Test]
    public async Task Line_written_while_asleep_is_read_when_someone_asks()
    {
        SkipWithoutFileIdentity();
        await using var world = await World.AsleepAsync();
        File.AppendAllText(world.Path, Line("written very late"));

        var first = world.Tailer.Snapshot();
        first.TerminalComplete.ShouldBeFalse("the loop has not read the new line, so it cannot vouch for the file");

        await world.Until(() => world.Tailer.Snapshot() is { TerminalComplete: true } done
            && done.Entries.Any(e => e.Text == "written very late"), "the late line and completion");
    }

    [Test]
    public async Task Revoked_claim_wakes_the_loop_and_drops_the_binding()
    {
        await using var world = await World.AsleepAsync();

        world.Tailer.NotifyClaimRevoked(world.Path, Guid.NewGuid());

        await world.Until(() => world.Unbound == 1, "the unbind callback");
        world.Tailer.Snapshot().TerminalComplete.ShouldBeFalse();
    }

    [Test]
    public async Task Unfinished_last_line_also_stops_polling_but_never_counts_as_complete()
    {
        SkipWithoutFileIdentity();
        await using var world = World.Start("{\"partial\":");
        world.Tailer.NotifyChildExited();
        await world.UntilAsleep();
        world.Tailer.Snapshot().TerminalComplete.ShouldBeFalse();
        world.Tailer.IsAsleep.ShouldBeTrue();

        File.AppendAllText(world.Path, "1}\n");

        await world.Until(() => world.Tailer.Snapshot().TerminalComplete, "completion once the line is whole");
    }

    [Test]
    public async Task Sleeping_loop_ends_when_the_session_is_disposed()
    {
        var world = await World.AsleepAsync();
        await world.DisposeAsync().AsTask().WaitAsync(Patience);
    }

    // The runner reads a file's identity on Linux and Windows only; without it no transcript is complete.
    private static void SkipWithoutFileIdentity() =>
        Skip.When(OperatingSystem.IsMacOS(), "the runner has no file identity on macOS, so no transcript counts as complete");

    private static SessionRunnerRuntime.RunnerSession NewSession(int cap)
    {
        var session = new SessionRunnerRuntime.RunnerSession(Guid.NewGuid(),
            new SessionRunnerSettings { ReplayBufferMaxChars = cap }, new SessionRunnerEventHub(), NullLogger.Instance);
        session.ArmPtyReadForTest(new DateTime(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc), null);
        return session;
    }

    // Lines that differ, with the escape codes a terminal program repeats.
    private static string Fill(SessionRunnerRuntime.RunnerSession session, int chars)
    {
        var all = new StringBuilder();
        for (var i = 1; all.Length < chars; i++)
        {
            var line = $"\u001b[2K\u001b[38;5;{i % 255}m● step {i * 7919 % 100_003} 日本\u001b[0m\r\n";
            all.Append(line);
            session.OutputForTest(i, line);
        }
        return all.ToString();
    }

    private static ExitedMessage Exited() => new(0, "Exited", 1_000_000);

    private static async Task<string> Raw(SessionRunnerRuntime.RunnerSession session) =>
        (await session.GetSnapshotAsync(TimeProvider.System, TimeSpan.FromSeconds(5), CancellationToken.None)).RawOutput;

    private static string Line(string text) =>
        "{\"type\":\"user\",\"uuid\":\"" + Guid.NewGuid() + "\",\"message\":{\"role\":\"user\",\"content\":\"" + text + "\"}}\n";

    private sealed class World : IAsyncDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("antiphon-exited-").FullName;
        private int _polls;
        private int _unbound;

        private World(string extra)
        {
            Path = System.IO.Path.Combine(_root, "transcript.jsonl");
            File.WriteAllText(Path, Line("hello") + extra);
            Tailer = new TranscriptTailer(Guid.NewGuid(), _root, new SessionRunnerEventHub(), NullLogger.Instance,
                knownTranscriptPath: Path, onUnbound: () => Interlocked.Increment(ref _unbound),
                forkScanInterval: TimeSpan.FromMilliseconds(100), projectsRoot: System.IO.Path.Combine(_root, "projects"))
            {
                // Shorter than the 3 s exit grace, so the test also proves that the loop waits for completion.
                ExitedSleepAfter = TimeSpan.FromMilliseconds(500),
            };
            Tailer.TerminalObservation.BeforePoll = _ =>
            {
                Interlocked.Increment(ref _polls);
                return Task.CompletedTask;
            };
        }

        public string Path { get; }
        public TranscriptTailer Tailer { get; }
        public int Polls => Volatile.Read(ref _polls);
        public int Unbound => Volatile.Read(ref _unbound);

        public static World Start(string extra = "")
        {
            var world = new World(extra);
            world.Tailer.Start();
            return world;
        }

        public static async Task<World> AsleepAsync()
        {
            var world = Start();
            world.Tailer.NotifyChildExited();
            await world.UntilAsleep();
            return world;
        }

        /// <summary>A newer conversation of the same directory that this session has no claim to.</summary>
        public void WriteNeighbour() => File.WriteAllText(System.IO.Path.Combine(_root, Guid.NewGuid() + ".jsonl"),
            System.Text.Json.JsonSerializer.Serialize(new { cwd = _root, type = "user", uuid = Guid.NewGuid(), timestamp = DateTime.UtcNow, message = new { role = "user", content = "someone else's prompt" } }) + "\n");

        public Task UntilAsleep() => Until(() => Tailer.IsAsleep, "the loop to fall asleep");

        public async Task Until(Func<bool> done, string what)
        {
            var deadline = DateTime.UtcNow + Patience;
            while (!done())
            {
                DateTime.UtcNow.ShouldBeLessThan(deadline, "waiting for " + what);
                await Task.Delay(20);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Tailer.DisposeAsync();
            try { Directory.Delete(_root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
