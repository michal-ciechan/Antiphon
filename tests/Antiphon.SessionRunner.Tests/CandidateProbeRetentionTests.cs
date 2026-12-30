using System.Text.Json;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// CARD-2738: a tailer looks at every transcript on the machine to find its own, and a runner keeps
/// the tailers of exited sessions. The server2 runner reached 33 GB in four days: 450,000 kept 64 KB
/// read buffers. These cases pin what a tailer HOLDS, not process memory.
/// </summary>
public class CandidateProbeRetentionTests
{
    private const int Strangers = 12;
    private const string Prompt = "Please summarise the retention case for this session";
    // Longer than a probe's 64 KB lead, so the lead ends inside a line and leaves bytes pending.
    private static readonly string Filler = new('x', 200_000);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    [Test]
    [Arguments("queue-operation")]
    [Arguments("attachment")]
    [Arguments("user")]
    [Arguments("idle user")]
    public void C2889_Claude_adoption_matches_the_input_log_against_the_body(string type)
    {
        var wrapped = $"<pasted_content id=\"cb31\">\n{Prompt}\n</pasted_content id=\"cb31\">";
        var line = type switch
        {
            "queue-operation" => JsonSerializer.Serialize(new { type, operation = "enqueue", content = wrapped }),
            "attachment" => JsonSerializer.Serialize(new { type, attachment = new { type = "queued_command", prompt = wrapped } }),
            "idle user" => ClaudeLine("/elsewhere", "\n\n" + wrapped + "\n"),
            _ => ClaudeLine("/elsewhere", wrapped),
        };
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, line + "\n");
            var input = new SessionInputLog();
            input.Append("Unrelated input to another conversation");
            var probe = new TranscriptCandidateProbe(file);
            probe.Refresh(input).ShouldBeTrue();
            probe.ContentMatched.ShouldBeFalse();
            input.Append(Prompt);
            probe.Refresh(input);
            probe.ContentMatched.ShouldBeTrue();
        }
        finally { File.Delete(file); }
    }

    [Test]
    [Arguments("Claude")]
    [Arguments("Codex")]
    public async Task A_tailer_still_looking_keeps_nothing_it_read_of_other_cwds(string provider)
    {
        await using var world = new World(provider);
        world.Start();

        // Every stranger is remembered, but without its bytes.
        await world.Until(held => held.Probes == Strangers && held.Bytes == 0);
        // Remembered means not read again (Claude counts its opens).
        if (world.ClaudeCounters is { } counters)
        {
            await world.Until(_ => counters.FullScans >= 2); // the first scan has read them all
            var (scans, opens) = (counters.FullScans, counters.Opens);
            await world.Until(_ => counters.FullScans >= scans + 2);
            counters.Opens.ShouldBe(opens);
        }
        world.Bound.ShouldBeNull();
    }

    [Test]
    [Arguments("Claude")]
    [Arguments("Codex")]
    public async Task A_bound_tailer_keeps_nothing_of_the_strangers(string provider)
    {
        await using var world = new World(provider);
        var own = world.WriteOwn();
        world.Start();

        await world.UntilBound(own);
        await world.Until(held => held.Probes <= (provider == "Claude" ? 1 : 0) && held.Bytes < 4096);
    }

    [Test]
    [Arguments("Claude")]
    [Arguments("Codex")]
    public async Task A_tailer_that_gave_up_keeps_nothing(string provider)
    {
        await using var world = new World(provider);
        world.Start();
        await world.Until(held => held.Probes == Strangers);

        world.ChildExited();

        await world.Until(held => held == (0, 0));
        world.Bound.ShouldBeNull();
    }

    [Test]
    [Arguments("Claude")]
    [Arguments("Codex")]
    public async Task A_revoked_claim_searches_again_and_binds_the_next_file(string provider)
    {
        await using var world = new World(provider);
        var first = world.WriteOwn();
        world.Start();
        await world.UntilBound(first);
        await world.Until(held => held.Probes <= 1);

        // The namesake takes the file back; the tailer has to find its real one with new probes.
        world.Claims.ReleaseAll(world.SessionId);
        world.Claims.TryClaim(first, Guid.NewGuid()).Claimed.ShouldBeTrue();
        world.Revoke(first);
        await world.Until(held => held.Probes >= Strangers);
        var second = world.WriteOwn();

        await world.UntilBound(second);
        await world.Until(held => held.Probes <= (provider == "Claude" ? 2 : 0));
    }

    [Test]
    public async Task A_tailer_bound_by_discovery_still_follows_a_fork()
    {
        await using var world = new World("Claude");
        var first = world.WriteOwn();
        world.Start();
        await world.UntilBound(first);
        await world.Until(held => held.Probes <= 1);

        // /clear: the conversation goes on in a new file of the same cwd.
        var fork = world.WriteOwn();

        await world.UntilBound(fork);
    }

    [Test]
    public void A_released_probe_reads_the_dropped_bytes_again()
    {
        var path = Path.Combine(Path.GetTempPath(), $"antiphon-probe-{Guid.NewGuid():N}.jsonl");
        var input = new SessionInputLog();
        input.Append(Prompt);
        try
        {
            // The lead ends 40 bytes into the only line that holds the prompt.
            var meta = CodexMeta("/elsewhere");
            File.WriteAllText(path, meta + CodexPrompt(new string('x', CodexRolloutProbe.LeadScanBytes - meta.Length - CodexPrompt("").Length - 40))
                + CodexPrompt(Prompt));
            var codex = new CodexRolloutProbe(path);
            codex.Refresh(input, CodexRolloutProbe.LeadScanBytes).ShouldBeTrue();
            codex.HeldBytes.ShouldBeGreaterThanOrEqualTo(40);
            codex.ReleaseRead();
            codex.HeldBytes.ShouldBe(0);
            codex.Refresh(input).ShouldBeTrue();
            codex.ContentMatched.ShouldBeTrue();

            File.WriteAllText(path, ClaudeLine("/elsewhere", new string('x', TranscriptCandidateProbe.LeadScanBytes - ClaudeLine("/elsewhere", "").Length - 40))
                + ClaudeLine("/elsewhere", Prompt));
            var claude = new TranscriptCandidateProbe(path);
            claude.Refresh(input, TranscriptCandidateProbe.LeadScanBytes).ShouldBeTrue();
            claude.HeldBytes.ShouldBeGreaterThanOrEqualTo(40);
            claude.ReleaseRead();
            claude.HeldBytes.ShouldBe(0);
            claude.Refresh(input).ShouldBeTrue();
            claude.ContentMatched.ShouldBeTrue();
        }
        finally { File.Delete(path); }
    }

    private static string Now => DateTime.UtcNow.ToString("O");

    private static string CodexMeta(string cwd) =>
        JsonSerializer.Serialize(new { timestamp = Now, type = "session_meta", payload = new { id = Guid.NewGuid(), cwd, originator = "codex-tui" } }) + "\n";

    private static string CodexPrompt(string text) =>
        JsonSerializer.Serialize(new { timestamp = Now, type = "event_msg", payload = new { type = "user_message", message = text } }) + "\n";

    private static string ClaudeLine(string cwd, string text) =>
        JsonSerializer.Serialize(new { type = "user", uuid = Guid.NewGuid(), cwd, timestamp = Now, message = new { role = "user", content = text } }) + "\n";

    private sealed class World : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"antiphon-retention-{Guid.NewGuid():N}");
        private readonly string _cwd;
        private readonly bool _codex;
        private readonly TranscriptTailer? _claudeTailer;
        private readonly CodexTranscriptTailer? _codexTailer;

        public World(string provider)
        {
            _codex = provider == "Codex";
            _cwd = Path.Combine(_root, "work");
            Directory.CreateDirectory(_cwd);
            Directory.CreateDirectory(Path.Combine(_root, "files", "project"));
            for (var i = 0; i < Strangers; i++)
                Write(Path.Combine(_root, "elsewhere-" + i), "someone else's prompt", Filler);

            var input = new SessionInputLog();
            input.Append(Prompt);
            var started = DateTime.UtcNow.AddSeconds(-5);
            var files = Path.Combine(_root, "files");
            if (_codex)
            {
                _codexTailer = new CodexTranscriptTailer(SessionId, _cwd, new SessionRunnerEventHub(), NullLogger.Instance,
                    pollInterval: TimeSpan.FromMilliseconds(20), locatePollInterval: TimeSpan.FromMilliseconds(20),
                    claims: Claims, inputLog: input, childStartUtc: started, sessionsRoot: files);
            }
            else
            {
                _claudeTailer = new TranscriptTailer(SessionId, _cwd, new SessionRunnerEventHub(), NullLogger.Instance,
                    exactIdGrace: TimeSpan.Zero, forkScanInterval: TimeSpan.FromMilliseconds(100),
                    claims: Claims, inputLog: input, childStartUtc: started, projectsRoot: files);
            }
        }

        public Guid SessionId { get; } = Guid.NewGuid();
        public TranscriptClaimRegistry Claims { get; } = new();
        public string? Bound => _codex ? _codexTailer!.BoundTranscriptPath : _claudeTailer!.BoundTranscriptPath;

        private (int Probes, long Bytes) Held => _codex ? _codexTailer!.HeldCandidates : _claudeTailer!.HeldCandidates;

        public TranscriptLocateCounters? ClaudeCounters => _claudeTailer?.LocateCounters;

        public string WriteOwn() => Write(_cwd, Prompt, "a short reply");

        private string Write(string cwd, string prompt, string rest)
        {
            var path = Path.Combine(_root, "files", "project", (_codex ? "rollout-" : "") + Guid.NewGuid().ToString("D") + ".jsonl");
            File.WriteAllText(path, _codex
                ? CodexMeta(cwd) + CodexPrompt(prompt) + CodexPrompt(rest)
                : ClaudeLine(cwd, prompt) + ClaudeLine(cwd, rest));
            return path;
        }

        public void Start()
        {
            if (_codex) _codexTailer!.Start(); else _claudeTailer!.Start();
        }

        public void ChildExited()
        {
            if (_codex) _codexTailer!.NotifyChildExited(); else _claudeTailer!.NotifyChildExited();
        }

        public void Revoke(string path)
        {
            if (_codex) _codexTailer!.NotifyClaimRevoked(path, Guid.NewGuid()); else _claudeTailer!.NotifyClaimRevoked(path, Guid.NewGuid());
        }

        public Task UntilBound(string path) => Poll(() => Bound == path, () => $"bound to '{Bound}', expected '{path}'");

        public Task Until(Func<(int Probes, long Bytes), bool> state)
        {
            (int, long) last = (-1, -1);
            return Poll(() =>
            {
                // The search changes the table while this reads it; such a read is simply retried.
                try { return state(Held) || Note(Held); }
                catch (Exception e) when (e is InvalidOperationException or ArgumentException or NullReferenceException or IndexOutOfRangeException)
                {
                    return false;
                }
            }, () => $"last held (probes, bytes): {last}");

            bool Note((int, long) held) { last = held; return false; }
        }

        private static async Task Poll(Func<bool> done, Func<string> detail)
        {
            var deadline = DateTime.UtcNow + Patience;
            while (!done())
            {
                DateTime.UtcNow.ShouldBeLessThan(deadline, detail());
                await Task.Delay(20);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_codexTailer is not null) await _codexTailer.DisposeAsync();
            if (_claudeTailer is not null) await _claudeTailer.DisposeAsync();
            try { Directory.Delete(_root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
