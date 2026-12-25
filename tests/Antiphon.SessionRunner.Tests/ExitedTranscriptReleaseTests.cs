using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// CARD-2745: an exited session stays in the runner until its slot is released, often for days. Once
/// its Claude transcript loop sleeps, the session holds none of the entries it parsed; a read parses
/// the file again and gets the same entries with the same sequence numbers. A file that is gone or
/// changed meanwhile never reads as complete. Time is a fake clock: no test waits for it to pass.
/// </summary>
public class ExitedTranscriptReleaseTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    [Test]
    public async Task Exited_quiet_session_holds_no_entries_and_reads_them_back_unchanged()
    {
        SkipWithoutFileIdentity();
        await using var world = World.Start(Lines(4000, textChars: 2000));
        await world.PumpUntil(() => world.Tailer.SnapshotAfter(long.MaxValue).Readiness?.Status == "Ready", "the whole file");
        var (count, digest, lastSequence) = Describe(world.Tailer);
        world.Tailer.HeldEntries.ShouldBe(count);
        count.ShouldBe(8000, "each line is a text and a tool call");
        var awake = Measure();

        world.Tailer.NotifyChildExited();
        await world.PumpUntil(() => world.Tailer.IsAsleep, "the loop to fall asleep");

        world.Tailer.HeldEntries.ShouldBe(0, "an exited, complete, quiet session holds none of its parsed entries");
        Console.WriteLine($"CARD-2745 managed heap with {count} entries held: {awake} bytes; released: {Measure()} bytes; "
            + $"file {new FileInfo(world.Path).Length} bytes");
        Describe(world.Tailer).ShouldBe((count, digest, lastSequence), "a read parses the file again into the same entries and numbers");
        var read = world.Tailer.Snapshot();
        read.TerminalComplete.ShouldBeTrue();
        read.Readiness!.Status.ShouldBe("Ready");
        world.Tailer.HeldEntries.ShouldBe(0, "a read does not keep what it parsed");
        world.Tailer.IsAsleep.ShouldBeTrue("reading an unchanged file does not wake the loop");
    }

    [Test]
    public async Task Cursor_and_page_reads_of_released_entries_match_the_reads_before()
    {
        SkipWithoutFileIdentity();
        await using var world = World.Start(Lines(12, textChars: 40) + "\r\n" + Lines(3, textChars: 10).Replace("\n", "\r\n"));
        await world.PumpUntil(() => world.Tailer.SnapshotAfter(long.MaxValue).Readiness?.Status == "Ready", "the whole file");
        var after = world.Tailer.SnapshotAfter(7).Entries.ToArray();
        var page = world.Tailer.SnapshotPage(3, default).Entries.ToArray();
        after.Length.ShouldBe(23);

        world.Tailer.NotifyChildExited();
        await world.PumpUntil(() => world.Tailer.IsAsleep, "the loop to fall asleep");
        world.Tailer.HeldEntries.ShouldBe(0);

        world.Tailer.SnapshotAfter(7).Entries.ShouldBe(after);
        world.Tailer.SnapshotPage(3, default).Entries.ShouldBe(page);
        world.Tailer.SnapshotAfter(30).Entries.ShouldBeEmpty();
    }

    [Test]
    public async Task Late_line_after_the_release_follows_the_same_numbers()
    {
        SkipWithoutFileIdentity();
        await using var world = await World.ReleasedAsync(Lines(5, textChars: 30));
        var before = world.Tailer.Snapshot().Entries.ToArray();

        File.AppendAllText(world.Path, Line(99, textChars: 30));
        var first = world.Tailer.Snapshot();
        first.TerminalComplete.ShouldBeFalse("the loop has not read the new line, so it cannot vouch for the file");
        first.Entries.ShouldBe(before, "the read that woke the loop still answers from the file");

        await world.PumpUntil(() => world.Tailer.SnapshotAfter(long.MaxValue).TerminalComplete, "the late line and completion");
        var woken = world.Tailer.Snapshot().Entries.ToArray();
        woken.Length.ShouldBe(12);
        woken[..10].ShouldBe(before);
        woken[10..].Select(e => e.Sequence).ShouldBe([11L, 12L]);
        woken[10].Text.ShouldStartWith("line 99 ");

        await world.PumpUntil(() => world.Tailer.IsAsleep, "the loop to fall asleep again");
        world.Tailer.HeldEntries.ShouldBe(0);
        world.Tailer.Snapshot().Entries.ShouldBe(woken);
    }

    [Test]
    [Arguments("deleted")]
    [Arguments("truncated")]
    [Arguments("rewritten")]
    public async Task File_gone_or_changed_after_the_release_never_reads_as_complete(string change)
    {
        SkipWithoutFileIdentity();
        await using var world = await World.ReleasedAsync(Lines(5, textChars: 30));
        var before = world.Tailer.Snapshot().Entries.ToArray();
        switch (change)
        {
            case "deleted":
                File.Delete(world.Path);
                break;
            case "truncated":
                using (var file = new FileStream(world.Path, FileMode.Open, FileAccess.Write))
                    file.SetLength(file.Length / 2);
                break;
            default:
                // Same inode, same length: only the content says the file changed.
                using (var file = new FileStream(world.Path, FileMode.Open, FileAccess.Write))
                {
                    file.Seek(-20, SeekOrigin.End);
                    file.Write("xxxxx"u8);
                }
                break;
        }

        AssertHonest(world.Tailer.Snapshot(), before);
        await world.PumpUntil(() => world.Tailer.IsAsleep, "the loop to fall asleep again");
        AssertHonest(world.Tailer.Snapshot(), before);
        AssertHonest(world.Tailer.SnapshotAfter(2), before);

        static void AssertHonest(RunnerTranscriptDto read, RunnerTranscriptEvent[] original)
        {
            read.TerminalComplete.ShouldBeFalse();
            read.Readiness!.Status.ShouldBe("Unknown");
            read.LastSequence.ShouldBe(10);
            foreach (var entry in read.Entries)
                entry.ShouldBe(original[entry.Sequence - 1], "no entry may differ from the one first read under its number");
        }
    }

    [Test]
    public async Task Herdr_pane_exit_packs_the_screen_output_and_tells_the_tailer()
    {
        await using var session = new SessionRunnerRuntime.RunnerSession(Guid.NewGuid(),
            new SessionRunnerSettings { ReplayBufferMaxChars = 64 * 1024 }, new SessionRunnerEventHub(), NullLogger.Instance);
        session.ArmPtyReadForTest(new DateTime(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc), null);
        var tailer = new ExitCountingTailer();
        session.AttachTailerForTest(tailer);
        for (var i = 1; i <= 500; i++)
            session.OutputForTest(i, $"\u001b[2K step {i}\r\n");

        session.PaneExitForTest(new ChildExit(0, "Exited"));

        session.HeldLiveBuffer.Packed.ShouldBeTrue();
        tailer.Exits.ShouldBe(1);
    }

    private static void SkipWithoutFileIdentity() =>
        Skip.When(OperatingSystem.IsMacOS(), "the runner has no file identity on macOS, so no transcript counts as complete");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (int Count, string Digest, long LastSequence) Describe(TranscriptTailer tailer)
    {
        var read = tailer.Snapshot();
        var json = JsonSerializer.SerializeToUtf8Bytes(read.Entries);
        return (read.Entries.Count, Convert.ToHexString(SHA256.HashData(json)), read.LastSequence);
    }

    private static long Measure() => GC.GetTotalMemory(forceFullCollection: true);

    private static string Lines(int count, int textChars)
    {
        var all = new StringBuilder();
        for (var i = 1; i <= count; i++)
            all.Append(Line(i, textChars));
        return all.ToString();
    }

    // One assistant record: a text block and a tool call, so a line yields two entries.
    private static string Line(int i, int textChars) => JsonSerializer.Serialize(new
    {
        type = "assistant",
        uuid = $"00000000-0000-0000-0000-{i:D12}",
        timestamp = new DateTime(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc).AddSeconds(i),
        message = new
        {
            role = "assistant",
            content = new object[]
            {
                new { type = "text", text = $"line {i} " + new string((char)('a' + i % 26), textChars) },
                new { type = "tool_use", id = $"tool-{i}", name = "Bash", input = new { command = $"echo {i}" } },
            },
        },
    }) + "\n";

    private sealed class World : IAsyncDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("antiphon-release-").FullName;

        private World(string content)
        {
            Path = System.IO.Path.Combine(_root, "transcript.jsonl");
            File.WriteAllText(Path, content);
            // Far behind the wall clock, which the exit settle of completion still reads.
            Time = new FakeTimeProvider(DateTimeOffset.UtcNow.AddDays(-30));
            Tailer = new TranscriptTailer(Guid.NewGuid(), _root, new SessionRunnerEventHub(), NullLogger.Instance,
                knownTranscriptPath: Path, projectsRoot: System.IO.Path.Combine(_root, "projects"), timeProvider: Time);
        }

        public string Path { get; }
        public FakeTimeProvider Time { get; }
        public TranscriptTailer Tailer { get; }

        public static World Start(string content)
        {
            var world = new World(content);
            world.Tailer.Start();
            return world;
        }

        public static async Task<World> ReleasedAsync(string content)
        {
            var world = Start(content);
            await world.PumpUntil(() => world.Tailer.SnapshotAfter(long.MaxValue).Readiness?.Status == "Ready", "the whole file");
            world.Tailer.NotifyChildExited();
            await world.PumpUntil(() => world.Tailer.IsAsleep, "the loop to fall asleep");
            world.Tailer.HeldEntries.ShouldBe(0);
            return world;
        }

        /// <summary>Moves the fake clock one fast poll at a time until <paramref name="done"/>.</summary>
        public async Task PumpUntil(Func<bool> done, string what)
        {
            var deadline = DateTime.UtcNow + Patience;
            while (!done())
            {
                DateTime.UtcNow.ShouldBeLessThan(deadline, "waiting for " + what);
                Time.Advance(TranscriptTailer.PollInterval);
                await Task.Yield();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Tailer.DisposeAsync();
            try { Directory.Delete(_root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private sealed class ExitCountingTailer : ITranscriptTailer
    {
        private int _exits;
        public int Exits => Volatile.Read(ref _exits);
        public void NotifyChildExited() => Interlocked.Increment(ref _exits);
        public RunnerTranscriptDto Snapshot() => new(Guid.Empty, [], 0);
        public RunnerTranscriptDto SnapshotPage(long since, TranscriptPageFormat format) => Snapshot();
        public string? BoundTranscriptPath => null;
        public string? BindHow => null;
        public string? UnboundReason => "locating";
        public void Start() { }
        public void NotifyClaimRevoked(string path, Guid newOwner) { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
