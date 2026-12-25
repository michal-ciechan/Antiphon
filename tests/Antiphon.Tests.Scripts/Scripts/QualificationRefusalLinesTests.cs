using System.Text.Json.Nodes;
using System.IO.Abstractions.TestingHelpers;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-2740: a qualification summary names every refusal reason in its first lines, including when a test is red.
/// Status and watch print that same list. One red row and one roster gap must both appear.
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
    public void Watch_and_status_print_the_same_two_reasons()
    {
        var files = new MockFileSystem();
        var logs = files.Path.Combine(files.Path.GetTempPath(), "logs");
        files.Directory.CreateDirectory(logs);
        files.File.WriteAllText(files.Path.Combine(logs, "summary.json"), Summary(Red, Roster).ToJsonString());
        files.File.WriteAllText(files.Path.Combine(logs, "chunk.trx"), Trx);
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

        var printed = new StringWriter();
        OperatorFleetStatus.Print(Snapshot(), printed, Array.Empty<string>());
        var status = Lines(printed.ToString());
        status.ShouldContain("rc FAILURES 1");
        status.ShouldContain("REFUSAL " + Red);
        status.ShouldContain("REFUSAL " + Roster);
    }

    [Test]
    public void Unreadable_summary_names_no_invented_row_reason()
    {
        var files = new MockFileSystem();
        var logs = files.Path.Combine(files.Path.GetTempPath(), "logs");
        files.Directory.CreateDirectory(logs);
        files.File.WriteAllText(files.Path.Combine(logs, "summary.json"), "not-json");
        var output = new StringWriter();
        WatchQual.Run(new WatchQualOptions
        {
            LogDir = logs,
            StateFile = files.Path.Combine(files.Path.GetTempPath(), "seen.txt"),
            Heartbeat = files.Path.Combine(files.Path.GetTempPath(), "heartbeat.json"),
            Once = true,
        }, Host(output), files).ShouldBe(0);
        var lines = Lines(output.ToString());
        lines.ShouldContain("REFUSAL later reasons are unknown");
        lines.ShouldNotContain(line => line.Contains("unexecuted-outcome:", StringComparison.Ordinal));
        lines.ShouldContain("RUN-ENDED summary.json present in " + logs);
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
