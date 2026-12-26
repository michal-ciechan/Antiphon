using System.Text.Json.Nodes;
using System.IO.Abstractions.TestingHelpers;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-2740: report, status and watch lead with the same bounded reasons, including when a test is red.
/// </summary>
[Category("Unit")]
public sealed class QualificationRefusalLinesTests
{
    const string Gap = "DelegateWatchScriptTests.Releases_the_state_lock_while_a_forked_child_still_holds_a_copy_of_its_descriptor";
    const string Red = "failed-row";
    static readonly string Roster = "unexecuted-outcome:" + Gap;
    static readonly DateTimeOffset Now = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public void Red_test_and_missing_roster_row_are_both_named_in_the_first_lines()
    {
        var section = NightlyReport.RunSection(Summary(Red, Roster), null, Now.UtcDateTime);
        var lines = Lines(section);
        lines[0].ShouldStartWith("## Run ");
        lines[1].ShouldBe("REFUSAL " + Red);
        lines[2].ShouldBe("REFUSAL " + Roster);
        var delta = Array.IndexOf(lines, "### New since last run (1)");
        delta.ShouldBeGreaterThan(2);
        lines[delta + 1].ShouldBe("- Sample.Red");
    }

    [Test]
    public void Hundreds_of_reasons_leave_room_for_steps_failures_and_rerun_on_the_card()
    {
        var reasons = LongReasons();
        var summary = Summary(reasons);
        summary["suites"]![0]!["failedTests"]!.AsArray().Add("Sample.Still");
        var previous = Summary();
        previous["suites"]![0]!["failedTests"] = new JsonArray("Sample.Still", "Sample.Fixed");

        var card = NightlyReport.LimitDescription(NightlyReport.RunSection(summary, previous, Now.UtcDateTime));
        card.Length.ShouldBeLessThanOrEqualTo(20_000);
        var lines = Lines(card);
        lines.Any(line => line == "| Step | Result | Detail |").ShouldBeTrue();
        lines.ShouldContain(line => line.StartsWith("| Antiphon.Tests | FAIL |"));
        lines.ShouldContain("- Sample.Red");
        lines.ShouldContain("- still: Sample.Still");
        lines.ShouldContain("- fixed: Sample.Fixed");
        lines.ShouldContain(line => line.StartsWith("Re-run one: ") && line.Contains("Sample.Red"));
        lines[1].ShouldBe("REFUSAL " + reasons[0][..297] + "...");
        CheckBoundedLines(lines, reasons);
        summary["reasons"]!.AsArray().Count.ShouldBe(reasons.Length);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void Watch_and_status_bound_the_list_and_replace_controls_before_printing(bool watch)
    {
        var reasons = LongReasons();
        reasons[0] = "bad\r\nRUN-ENDED\t\u001b\u0085\u2028\u2029end";
        var summary = Summary(reasons);
        var snapshot = Snapshot();
        snapshot["rc"]!["lastRun"] = summary;
        var lines = watch ? Watch(summary.ToJsonString()) : Status(snapshot);
        lines.Count(line => line.StartsWith("RUN-ENDED")).ShouldBe(watch ? 1 : 0);
        lines.ShouldContain("REFUSAL bad  RUN-ENDED     end");
        CheckBoundedLines(lines, reasons);
    }

    static string[] LongReasons() =>
        Enumerable.Range(0, 200).Select(i => $"skipped:{i}:" + new string('x', 301)).ToArray();

    static void CheckBoundedLines(string[] lines, string[] reasons)
    {
        var printed = lines.Where(line => line.StartsWith("REFUSAL ", StringComparison.Ordinal)).ToArray();
        printed[^1].ShouldBe("REFUSAL +180 more, full list in summary.json");
        var shown = printed[..^1];
        shown.Length.ShouldBe(20);
        for (var i = 1; i < shown.Length; i++)
            shown[i].ShouldBe("REFUSAL " + reasons[i][..297] + "...");
    }

    [Test]
    public void Credit_counts_early_flags_once_and_keeps_the_unknown_suffix_after_overflow()
    {
        var facts = Facts(false, false);
        var reasons = LongReasons();
        reasons[0] = "bad\nrow";
        facts["reasons"] = new JsonArray([.. reasons.Select(r => JsonValue.Create(r)), reasons[1], " ", "impact-exit:exitCode"]);
        var text = RcImpactCredit.CollectEarly(Candidate, Run, Repository, Journal(), facts);
        var parts = text.Split("; ");
        parts.Length.ShouldBe(22);
        parts[0].ShouldBe("impact-flag:coverageComplete");
        parts[5].ShouldBe("bad row");
        parts[19].ShouldBe(reasons[14][..297] + "...");
        parts[20].ShouldBe("+185 more, full list in summary.json");
        parts[21].ShouldBe("later reasons are unknown");
    }

    [Test]
    public void Failed_candidate_read_keeps_the_reason_and_marks_later_reasons_unknown()
    {
        using var release = new ReportTempWorkspace();
        var refused = Should.Throw<NightlyRefusal>(() => RcImpactCredit.Admit(release.Path, Candidate, Run,
            Path.Combine(release.Path, "checkout"), Repository, null, null, "", Now.UtcDateTime));
        refused.Message.ShouldBe("missing-evidence; later reasons are unknown");
    }

    [Test]
    public void No_run_prints_no_refusal_line()
    {
        var snapshot = Snapshot();
        snapshot["rc"]!["lastRun"] = null;
        Status(snapshot).ShouldNotContain(line => line.StartsWith("REFUSAL ", StringComparison.Ordinal));

        snapshot["rc"]!.AsObject().Remove("lastRun");
        Status(snapshot).ShouldNotContain(line => line.StartsWith("REFUSAL ", StringComparison.Ordinal));

        var files = new MockFileSystem();
        var state = files.Path.Combine(files.Path.GetTempPath(), "empty-state");
        files.Directory.CreateDirectory(state);
        var errors = new List<string>();
        var read = OperatorRcStatus.Read(new StatusSnapshotOptions { RcStateDir = state }, files, Now, errors);
        read["lastRun"].ShouldBeNull();
        snapshot["rc"] = read;
        Status(snapshot, errors).ShouldNotContain(line => line.StartsWith("REFUSAL ", StringComparison.Ordinal));

        errors.Clear();
        read = OperatorRcStatus.Read(new StatusSnapshotOptions(), files, Now, errors);
        read["lastRun"].ShouldBeNull();
        snapshot["rc"] = read;
        Status(snapshot, errors).ShouldNotContain(line => line.StartsWith("REFUSAL ", StringComparison.Ordinal));
    }

    [Test]
    public void Unreadable_last_run_prints_the_same_unknown_line_as_watch()
    {
        var files = new MockFileSystem();
        var state = files.Path.Combine(files.Path.GetTempPath(), "state");
        files.Directory.CreateDirectory(state);
        files.File.WriteAllText(files.Path.Combine(state, "last-run.json"), "not-json");
        var snapshot = Snapshot();
        var errors = new List<string>();
        snapshot["rc"] = OperatorRcStatus.Read(new StatusSnapshotOptions { RcStateDir = state }, files, Now, errors);
        errors.ShouldContain(error => error.Contains("last-run.json") && error.Contains("invalid-json-object"));
        Status(snapshot, errors).Where(line => line.StartsWith("REFUSAL ", StringComparison.Ordinal)).ShouldHaveSingleItem()
            .ShouldBe("REFUSAL later reasons are unknown");
    }

    [Test]
    public void Watch_and_status_print_the_same_two_reasons()
    {
        var files = new MockFileSystem();
        var logs = files.Path.Combine(files.Path.GetTempPath(), "logs");
        files.Directory.CreateDirectory(logs);
        files.File.WriteAllText(files.Path.Combine(logs, "summary.json"), Summary(Red, Roster).ToJsonString());
        var trx = files.Path.Combine(logs, "chunk.trx");
        files.File.WriteAllText(trx, Trx);
        // The fake clock is noon. A just-written file is stamped with wall-clock now, which is later, so age it.
        files.File.SetLastWriteTimeUtc(trx, Now.UtcDateTime.AddSeconds(-60));
        var output = new StringWriter();
        var host = Host(output);
        WatchQual.Run(new WatchQualOptions
        {
            LogDir = logs,
            StateFile = files.Path.Combine(files.Path.GetTempPath(), "seen.txt"),
            Heartbeat = files.Path.Combine(files.Path.GetTempPath(), "heartbeat.json"),
            Once = true,
            MinFileAgeSeconds = 0,
        }, host, files).ShouldBe(0);
        var watched = Lines(output.ToString());
        watched.ShouldContain("FAILURES chunk.trx: 1 failed :: SampleTests 1");
        watched.ShouldContain("REFUSAL " + Red);
        watched.ShouldContain("REFUSAL " + Roster);
        IndexOf(watched, "REFUSAL " + Red).ShouldBeLessThan(IndexOf(watched, "RUN-ENDED summary.json present in " + logs));
        IndexOf(watched, "REFUSAL " + Roster).ShouldBeLessThan(IndexOf(watched, "RUN-ENDED summary.json present in " + logs));

        var status = Status(Snapshot());
        status.ShouldContain("rc FAILURES 1");
        status.ShouldContain("REFUSAL " + Red);
        status.ShouldContain("REFUSAL " + Roster);
    }

    [Test]
    public void Unreadable_summary_names_no_invented_row_reason()
    {
        var lines = Watch("not-json");
        lines.ShouldContain("REFUSAL later reasons are unknown");
        lines.ShouldNotContain(line => line.Contains("unexecuted-outcome:", StringComparison.Ordinal));
    }

    static string[] Status(JsonObject snapshot) => Status(snapshot, Array.Empty<string>());

    static string[] Status(JsonObject snapshot, IEnumerable<string> errors)
    {
        var printed = new StringWriter();
        OperatorFleetStatus.Print(snapshot, printed, errors);
        return Lines(printed.ToString());
    }

    static string[] Watch(string summary)
    {
        var files = new MockFileSystem();
        var logs = files.Path.Combine(files.Path.GetTempPath(), "logs");
        files.Directory.CreateDirectory(logs);
        files.File.WriteAllText(files.Path.Combine(logs, "summary.json"), summary);
        var output = new StringWriter();
        WatchQual.Run(new WatchQualOptions
        {
            LogDir = logs,
            StateFile = files.Path.Combine(files.Path.GetTempPath(), "seen.txt"),
            Heartbeat = files.Path.Combine(files.Path.GetTempPath(), "heartbeat.json"),
            Once = true,
        }, Host(output), files).ShouldBe(0);
        var lines = Lines(output.ToString());
        lines.ShouldContain("RUN-ENDED summary.json present in " + logs);
        return lines;
    }

    [Test]
    public void Credit_names_the_red_flags_and_the_roster_gap_then_stops()
    {
        var red = RcImpactCredit.CollectEarly(Candidate, Run, Repository, Journal(), Facts(false, true));
        red.ShouldBe(string.Join("; ", new[]
        {
            "impact-flag:coverageComplete",
            "impact-flag:testsPassed",
            "impact-flag:succeeded",
            "impact-exit:testExit",
            "impact-exit:exitCode",
            Red,
            Roster,
            "later reasons are unknown",
        }));
        RcImpactCredit.CollectEarly(Candidate, Run, Repository, Journal(), Facts(true, true)).ShouldBeNull();
        var bare = RcImpactCredit.CollectEarly(Candidate, Run, Repository, Journal(), Facts(false, false));
        bare.ShouldNotContain("unexecuted-outcome:");
        bare.ShouldEndWith("later reasons are unknown");
        bare.Split("; ", StringSplitOptions.None)[0].ShouldBe("impact-flag:coverageComplete");
    }

    const string Sha = "0123456789abcdef0123456789abcdef01234567";
    const string Ref = "rc/2026-12-23";
    const string Candidate = "rc-2026-12-23-0123456789ab";
    const string Run = "f97c799e";
    const string Repository = "acme/antiphon";

    static JsonObject Journal() => new()
    {
        ["candidateId"] = Candidate,
        ["sha"] = Sha,
        ["ref"] = Ref,
        ["schemaVersion"] = 1,
        ["sourceRef"] = Ref,
        ["pushed"] = false,
        ["remoteUrl"] = "https://github.com/acme/antiphon.git",
    };

    static JsonObject Facts(bool green, bool reasons)
    {
        var facts = new JsonObject
        {
            ["sha"] = Sha,
            ["ref"] = Ref,
            ["candidateId"] = Candidate,
            ["runId"] = Run,
            ["expectedSha"] = Sha,
            ["phase"] = "final",
            ["profile"] = "rc",
            ["trigger"] = "rc",
            ["selectionMode"] = "Impact",
            ["coverageScope"] = "Impact",
            ["platform"] = "windows",
            ["requestedSelectionMode"] = "",
            ["coverageComplete"] = green,
            ["testsPassed"] = green,
            ["reportDelivered"] = true,
            ["succeeded"] = green,
            ["testExit"] = green ? 0 : 1,
            ["reportExit"] = 0,
            ["exitCode"] = green ? 0 : 1,
        };
        if (reasons)
            facts["reasons"] = new JsonArray(JsonValue.Create(Red), JsonValue.Create(Roster));
        return facts;
    }

    static JsonObject Summary(params string[] reasons)
    {
        var summary = new JsonObject
        {
            ["startedAt"] = "2026-12-25T00:30:00Z",
            ["durationSeconds"] = 600,
            ["sha"] = "0123456789abcdef0123456789abcdef01234567",
            ["gitRef"] = "rc/2026-12-23",
            ["succeeded"] = false,
            ["outcome"] = "TESTS",
            ["clone"] = @"C:\Antiphon\nightly\checkout",
            ["logDir"] = @"C:\Antiphon\rc\logs",
            ["builds"] = new JsonArray(),
            ["suites"] = new JsonArray(new JsonObject
            {
                ["id"] = "antiphon",
                ["name"] = "Antiphon.Tests",
                ["exitCode"] = 1,
                ["result"] = "FAIL",
                ["failedTests"] = new JsonArray(JsonValue.Create("Sample.Red")),
            }),
        };
        if (reasons.Length > 0)
        {
            var listed = new JsonArray();
            foreach (var reason in reasons) listed.Add(JsonValue.Create(reason));
            summary["reasons"] = listed;
        }
        return summary;
    }

    static JsonObject Snapshot() => new()
    {
        ["observedAtUtc"] = "2026-12-25T12:00:00Z",
        ["projectId"] = "project",
        ["master"] = new JsonObject { ["tip"] = "0123456789abcdef0123456789abcdef01234567" },
        ["rc"] = new JsonObject
        {
            ["failures"] = new JsonArray(new JsonObject { ["chunk"] = "H", ["testName"] = "Sample.Red" }),
            ["lastRun"] = new JsonObject
            {
                ["reasons"] = new JsonArray(JsonValue.Create(Red), JsonValue.Create(Roster)),
            },
        },
    };

    static NightlyHost Host(StringWriter output) => new()
    {
        Clock = new FakeTimeProvider(Now),
        Git = new FakeGit().Run,
        Launcher = new RecordingLauncher(),
        Processes = new FakeProcessTable(),
        Probe = new FakeHostProbe(),
        Out = output,
        Error = TextWriter.Null,
        Trace = TextWriter.Null,
        Sleep = _ => throw new InvalidOperationException("no sleep expected"),
    };

    const string Trx = """
        <?xml version="1.0" encoding="utf-8"?>
        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <Results>
            <UnitTestResult testId="red" testName="Sample.Red" outcome="Failed" />
          </Results>
          <TestDefinitions>
            <UnitTest id="red"><TestMethod className="Sample.SampleTests" name="Red" /></UnitTest>
          </TestDefinitions>
          <ResultSummary outcome="Failed"><Counters total="1" passed="0" failed="1" /></ResultSummary>
        </TestRun>
        """;

    static string[] Lines(string text) =>
        text.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Length > 0).ToArray();

    static int IndexOf(string[] lines, string expected)
    {
        var index = Array.IndexOf(lines, expected);
        index.ShouldBeGreaterThanOrEqualTo(0, expected);
        return index;
    }
}
