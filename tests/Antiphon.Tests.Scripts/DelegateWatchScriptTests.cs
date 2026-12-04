using System.IO.Abstractions;
using System.Runtime.InteropServices;
using System.Text.Json;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

[Category("Integration")]
public sealed class DelegateWatchScriptTests
{
    private const string First = "da123456-1111-2222-3333-444444444444";
    private const string Second = "ab123456-1111-2222-3333-444444444444";
    private const string Prefix = "da123456";
    private const string Sha = "1234567890abcdef1234567890abcdef12345678";

    [Test]
    public void Reports_every_id_on_first_sight_including_already_finished_tasks()
    {
        using var watch = new Watch();
        var exit = watch.Run(id => id == Prefix ? Detail(First, "Succeeded") : Detail(Second, "Canceled"), Prefix, Second);

        exit.ShouldBe(0, watch.Error);
        watch.Requests.ShouldBe([Prefix, Second]);
        watch.Lines.Length.ShouldBe(2);
        watch.Lines[0].ShouldStartWith($"FIRST {First} Succeeded Code ");
        watch.Lines[1].ShouldStartWith($"FIRST {Second} Canceled Code ");
    }

    [Test]
    public void Combines_space_comma_and_file_inputs_and_deduplicates_canonical_ids()
    {
        using var watch = new Watch();
        const string third = "33333333-1111-2222-3333-444444444444";
        const string fourth = "44444444-1111-2222-3333-444444444444";
        File.WriteAllText(watch.PathOf("ids.txt"), $"33333333,\n\t{fourth} {First}\n");

        var exit = watch.Run(id => Detail(id switch { Prefix => First, "33333333" => third, _ => id }, "Succeeded"),
            "DA123456, " + Second, "--ids-file", "ids.txt", fourth);

        exit.ShouldBe(0, watch.Error);
        watch.Requests.ShouldBe([Prefix, Second, fourth, "33333333", First]);
        watch.Lines.Length.ShouldBe(4);
        watch.Lines.Select(line => line.Split(' ')[1]).ShouldBe([First, Second, fourth, third]);
    }

    [Test]
    public void Unknown_and_ambiguous_ids_are_all_named_and_refuse_the_entire_watch()
    {
        using var watch = new Watch();
        var exit = watch.Run(id => id switch
        {
            "00000001" => new(404, ""),
            "00000002" => new(409, ""),
            _ => Detail(First, "Succeeded"),
        }, "00000001", Prefix, "00000002");

        exit.ShouldBe(2);
        watch.Requests.ShouldBe(["00000001", Prefix, "00000002"]);
        watch.Lines.ShouldBe([
            "ERROR 00000001 unknown task ID pollErrors=0",
            "ERROR 00000002 ambiguous task ID; use the full GUID pollErrors=0",
        ]);
        watch.SavedStates().ShouldBeEmpty();
    }

    [Test]
    public void State_file_reports_a_missed_transition_and_preserves_other_tasks()
    {
        using var watch = new Watch();
        watch.Run(id => id == Prefix ? Detail(First, "Working") : Detail(Second, "Canceled"), Prefix, Second, "--until", "any-terminal")
            .ShouldBe(0);
        watch.Run(_ => Detail(First, "Succeeded"), First).ShouldBe(0);

        watch.Lines.ShouldHaveSingleItem().ShouldStartWith($"CHANGED-SINCE-LAST-WATCH {First} Working -> Succeeded Code ");
        watch.SavedStates()[First].ShouldBe("Succeeded");
        watch.SavedStates()[Second].ShouldBe("Canceled");
        watch.Run(_ => Detail(First, "Succeeded"), Prefix).ShouldBe(0);
        watch.Lines.ShouldHaveSingleItem().ShouldStartWith($"FIRST {First} Succeeded Code ");
    }

    [Test]
    public void Reports_terminal_verdict_fields_in_safe_flushed_json_lines()
    {
        using var watch = new Watch();
        watch.Run(_ => Detail(First, "Succeeded", title: "Publish\ncontrol\u001b[2J",
            next: "TestDesign", report: "Marked", remoteSync: new { attempt = 2, state = "Synchronized", confirmedSha = Sha }),
            Prefix, "--json").ShouldBe(0);

        var line = watch.Lines.ShouldHaveSingleItem();
        line.ShouldNotContain("\u001b");
        watch.Flushes.ShouldBe(1);
        using var json = JsonDocument.Parse(line);
        var entry = json.RootElement;
        entry.GetProperty("event").GetString().ShouldBe("FIRST");
        entry.GetProperty("id").GetString().ShouldBe(First);
        entry.GetProperty("state").GetString().ShouldBe("Succeeded");
        entry.GetProperty("role").GetString().ShouldBe("Code");
        entry.GetProperty("title").GetString().ShouldBe("Publish control [2J");
        entry.GetProperty("next").GetString().ShouldBe("test-design");
        entry.GetProperty("report").GetString().ShouldBe("marked");
        entry.GetProperty("pushedSha").GetString().ShouldBe(Sha);
    }

    [Test]
    public void Omits_stale_pushed_sha_and_ignores_claims_in_the_report_body()
    {
        using var watch = new Watch();
        watch.Run(_ => Detail(First, "Blocked", next: "Decide", report: "UnmarkedWaiting",
            remoteSync: new { attempt = 1, state = "Synchronized", confirmedSha = Sha }),
            Prefix).ShouldBe(0);

        var line = watch.Lines.ShouldHaveSingleItem();
        line.ShouldContain("next=decide report=unmarked");
        line.ShouldNotContain("pushed-sha");
        line.ShouldNotContain("next=land");
    }

    [Test]
    public void Failed_retry_omits_the_previous_attempts_terminal_facts()
    {
        using var watch = new Watch();
        watch.Run(_ => Detail(First, "Succeeded", next: "Land", report: "Marked"), First).ShouldBe(0);
        watch.Lines.ShouldHaveSingleItem().ShouldContain("next=land report=marked");

        watch.Run(_ => Detail(First, "Failed", next: "Land", report: "Marked", verdictAttempt: 1),
            First, "--json").ShouldBe(0);
        using var json = JsonDocument.Parse(watch.Lines.ShouldHaveSingleItem());
        var entry = json.RootElement;
        entry.GetProperty("event").GetString().ShouldBe("CHANGED-SINCE-LAST-WATCH");
        entry.GetProperty("next").GetString().ShouldBe("unknown", "the Land handoff belongs to the earlier attempt");
        entry.TryGetProperty("report", out _).ShouldBeFalse();
    }

    [Test]
    public void Pollerr_counts_empty_unparsable_and_mismatched_status_and_keeps_the_last_sighting()
    {
        using var watch = new Watch();
        watch.Run(id => id == Prefix ? Detail(First, "Working") : watch.Requests.Count switch
        {
            2 => new(200, ""),
            3 => new(200, "{"),
            _ => Detail(Second, "Succeeded"),
        }, Prefix).ShouldBe(3);

        watch.Requests.ShouldBe([Prefix, First, First, First]);
        watch.Lines.Length.ShouldBe(4);
        watch.Lines[1].ShouldBe($"POLLERR {First} empty status response attempt=1/3 pollErrors=1 retrying");
        watch.Lines[2].ShouldBe($"POLLERR {First} unparsable or mismatched task status attempt=2/3 pollErrors=2 retrying");
        watch.Lines[3].ShouldBe($"POLLERR {First} unparsable or mismatched task status attempt=3/3 pollErrors=3");
        watch.SavedStates()[First].ShouldBe("Working");
    }

    [Test]
    public void Retries_transient_http_with_backoff_then_emits_only_the_state_change()
    {
        using var watch = new Watch();
        var exit = watch.Run(id => id == Prefix ? Detail(First, "Working") : watch.Requests.Count switch
        {
            2 => new(503, "arbitrary response body"),
            3 => Detail(First, "Working"),
            _ => Detail(First, "Failed"),
        }, Prefix);

        exit.ShouldBe(0);
        watch.Delays.ShouldBe([TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10)]);
        watch.Lines.Length.ShouldBe(3);
        watch.Lines[1].ShouldBe($"POLLERR {First} HTTP 503 attempt=1/3 pollErrors=1 retrying");
        watch.Lines[2].ShouldStartWith($"CHANGED {First} Working -> Failed Code ");
        watch.SavedStates()[First].ShouldBe("Failed");
    }

    [Test]
    public void All_terminal_waits_for_the_last_task_and_polls_using_full_ids()
    {
        using var watch = new Watch();
        watch.Run(id => id switch
        {
            Prefix or First => Detail(First, "Canceled"),
            "ab123456" => Detail(Second, "Dispatched"),
            _ => Detail(Second, "Succeeded"),
        }, Prefix, "ab123456").ShouldBe(0);

        watch.Requests.ShouldBe([Prefix, "ab123456", First, Second]);
        watch.Lines.Length.ShouldBe(3);
        watch.Lines[^1].ShouldStartWith($"CHANGED {Second} Dispatched -> Succeeded Code ");
    }

    [Test]
    public void Any_terminal_stops_at_the_first_terminal_observation_after_admission()
    {
        using var watch = new Watch();
        watch.Run(id => watch.Requests.Count switch
        {
            <= 2 => Detail(id, "Working"),
            3 => Detail(id, "Succeeded"),
            _ => new(403, ""),
        }, First, Second, "--until", "any-terminal").ShouldBe(0);

        watch.Requests.ShouldBe([First, Second, First]);
        watch.Lines.Length.ShouldBe(3);
        watch.Lines[^1].ShouldStartWith($"CHANGED {First} Working -> Succeeded Code ");
        watch.SavedStates()[Second].ShouldBe("Working");
    }

    [Test]
    public void Administrative_cancel_reports_state_without_a_retained_verdict()
    {
        using var watch = new Watch();
        watch.Run(_ => Detail(First, "Canceled", next: "Review", report: "Marked",
            remoteSync: new { attempt = 2, state = "Synchronized", confirmedSha = Sha }), Prefix, "--json")
            .ShouldBe(0);

        using var json = JsonDocument.Parse(watch.Lines.ShouldHaveSingleItem());
        var entry = json.RootElement;
        entry.GetProperty("state").GetString().ShouldBe("Canceled");
        entry.TryGetProperty("next", out _).ShouldBeFalse();
        entry.TryGetProperty("report", out _).ShouldBeFalse();
        entry.TryGetProperty("pushedSha", out _).ShouldBeFalse();
    }

    [Test]
    public void Rejects_unknown_flags_and_malformed_ids_before_http()
    {
        using var watch = new Watch();
        NightlyReportHttpResponse Never(string _) => throw new InvalidOperationException("invalid input reached HTTP");

        watch.Run(Never, Prefix, "--heartbeet-minutes", "1").ShouldBe(2);
        watch.Error.ShouldContain("unknown flag --heartbeet-minutes");
        watch.Run(Never, Prefix, "--role", "Code").ShouldBe(2);
        watch.Error.ShouldContain("--role");
        watch.Run(Never, Prefix, "abcd123z", "other-invalid").ShouldBe(2);
        watch.Error.ShouldContain("malformed task ID(s): abcd123z, other-invalid");
        watch.Run(Never, Prefix, "--timeout-minutes", "0").ShouldBe(2);
        watch.Error.ShouldContain("--timeout-minutes");
        File.Exists(watch.StatePath).ShouldBeFalse();
    }

    [Test]
    public void Never_mode_heartbeats_on_already_terminal_tasks_and_times_out_with_state()
    {
        using var watch = new Watch();
        watch.Run(_ => Detail(First, "Succeeded"), Prefix, "--until", "never", "--timeout-minutes", "2", "--heartbeat-minutes", "1")
            .ShouldBe(4);

        watch.Lines.Length.ShouldBe(3);
        watch.Lines[1].ShouldBe($"HEARTBEAT {First}=Succeeded pollErrors=0");
        watch.Lines[2].ShouldBe("ERROR watch timeout expired pollErrors=0");
        watch.Delays.Aggregate(TimeSpan.Zero, (total, delay) => total + delay).ShouldBe(TimeSpan.FromMinutes(2));
        watch.SavedStates()[First].ShouldBe("Succeeded");
    }

    [Test]
    public void Stops_on_repeated_server_failure_during_initial_resolution()
    {
        using var watch = new Watch();
        watch.Run(_ => new(503, "unavailable"), Prefix).ShouldBe(3);

        watch.Requests.ShouldBe([Prefix, Prefix, Prefix]);
        watch.Lines.Length.ShouldBe(3);
        watch.Lines[^1].ShouldBe($"POLLERR {Prefix} HTTP 503 attempt=3/3 pollErrors=3");
        watch.SavedStates().ShouldBeEmpty();
    }

    [Test]
    public void Busy_or_corrupt_state_file_is_refused_without_overwriting_it()
    {
        using var watch = new Watch();
        NightlyReportHttpResponse Never(string _) => throw new InvalidOperationException("invalid state path reached HTTP");
        using (File.Open(watch.StatePath + ".lock", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            watch.Run(Never, Prefix).ShouldBe(5);
            watch.Lines.ShouldHaveSingleItem().ShouldContain("cannot open, lock or write state file");
        }

        File.WriteAllText(watch.StatePath, "incomplete state");
        watch.Run(Never, Prefix).ShouldBe(5);
        watch.Lines.ShouldHaveSingleItem().ShouldContain("invalid state file");
        File.ReadAllText(watch.StatePath).ShouldBe("incomplete state");
    }

    [Test]
    [Arguments("--ids-file", 2)]
    [Arguments("--state-file", 5)]
    public async Task Refuses_a_fifo_while_its_writer_is_still_open(string flag, int expectedExit)
    {
        if (!OperatingSystem.IsLinux())
            Skip.Test("The FIFO input witness requires Linux mkfifo.");

        using var watch = new Watch();
        // The known state path lets the state case exercise the ordinary lock and load path.
        var fifo = flag == "--state-file" ? watch.StatePath : watch.PathOf("ids.fifo");
        MkFifo(fifo, 0x180).ShouldBe(0, "mkfifo must create a private FIFO");
        using var writer = File.Open(fifo, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        var args = flag == "--state-file"
            ? new[] { First, "--timeout-minutes", "1" }
            : new[] { flag, fifo, "--timeout-minutes", "1" };
        var run = Task.Run(() => watch.Run(_ => Detail(First, "Succeeded"), args));
        try
        {
            var finished = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(2)));
            ReferenceEquals(finished, run).ShouldBeTrue(flag + " blocked on an open FIFO");
            (await run).ShouldBe(expectedExit);
            watch.Requests.ShouldBeEmpty();
            (watch.Error + string.Join("\n", watch.Lines)).ShouldContain("regular file");
        }
        finally
        {
            writer.Dispose();
            await run;
        }
    }

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MkFifo(string path, uint mode);

    private static NightlyReportHttpResponse Detail(string id, string status, string title = "Publish tests",
        string? next = null, string? report = null, object? remoteSync = null, int verdictAttempt = 2) =>
        new(200, JsonSerializer.Serialize(new
        {
            summary = new { id, status, role = "Code", title, attempt = 2, reportEvidence = report },
            nextStage = next,
            verdictAttempt,
            progressEvidence = new { remoteSync },
            result = $"next=land pushed-sha={Sha}",
        }));

    private sealed class RecordingWriter : StringWriter
    {
        public int Flushes { get; private set; }
        public override void Flush() => Flushes++;
    }

    private sealed class Watch : IDisposable
    {
        private readonly NightlyFixture _fixture = NightlyFixture.Create("delegate-watch");
        private readonly FakeTimeProvider _clock = new(NightlyFixture.DefaultNow);
        private readonly RecordingWriter _output = new();
        private readonly StringWriter _error = new();

        public List<string> Requests { get; } = [];
        public List<TimeSpan> Delays { get; } = [];
        public string[] Lines => _output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        public string Error => _error.ToString();
        public int Flushes => _output.Flushes;
        public string StatePath => PathOf("watch.json");
        public string PathOf(string name) => _fixture.PathOf(name);

        public Dictionary<string, string> SavedStates()
        {
            using var json = JsonDocument.Parse(File.ReadAllText(StatePath));
            return json.RootElement.GetProperty("tasks").Deserialize<Dictionary<string, string>>()!;
        }

        public int Run(Func<string, NightlyReportHttpResponse> respond, params string[] args)
        {
            Requests.Clear();
            Delays.Clear();
            _output.GetStringBuilder().Clear();
            _error.GetStringBuilder().Clear();
            var env = new DelegateCliEnvironment { Api = "http://delegate.test", WorkingDirectory = _fixture.Root };
            var host = new NightlyHost
            {
                Clock = _clock, Sleep = delay => { Delays.Add(delay); _clock.Advance(delay); },
                Git = new FakeGit().Run, Launcher = new RecordingLauncher(),
                Processes = new FakeProcessTable(), Probe = new FakeHostProbe(), Out = _output, Error = _error,
                Trace = TextWriter.Null,
            };
            NightlyReportHttp http = (method, url, headers, body) =>
            {
                const string prefix = "http://delegate.test/api/agent-tasks/";
                const string suffix = "/watch";
                method.ShouldBe("GET");
                body.ShouldBeNull();
                url.ShouldStartWith(prefix);
                url.ShouldEndWith(suffix);
                var id = url[prefix.Length..^suffix.Length];
                Requests.Add(id);
                return respond(id);
            };
            try
            {
                var options = DelegateCliOptions.Parse(["watch", "--state-file", StatePath, .. args], env);
                return DelegateCli.Run(options, host, new FileSystem(), http, http, null!);
            }
            catch (NightlyUsageException error)
            {
                _error.WriteLine(error.Message);
                return 2;
            }
        }

        public void Dispose()
        {
            _output.Dispose();
            _error.Dispose();
            _fixture.Dispose();
        }
    }
}
