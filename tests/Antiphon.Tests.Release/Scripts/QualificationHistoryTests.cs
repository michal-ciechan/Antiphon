using System.Globalization;
using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;
using Antiphon.Nightly;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

// The ETA's price for each chunk, taken from several earlier runs by what the chunk holds.
[Category("Unit")]
public sealed class QualificationHistoryTests
{
    private static readonly DateTime NowUtc = new(2026, 12, 25, 5, 0, 0, DateTimeKind.Utc);

    private readonly MockFileSystem _files = new();
    private readonly string _logs;
    private readonly string _live;

    public QualificationHistoryTests()
    {
        _logs = _files.Path.Combine(QualificationEtaTests.NewRoot(_files), "candidates", "rc-2026-12-23-0123456789ab", "logs");
        _live = _files.Path.Combine(_logs, "2026-12-25-0045-live");
    }

    [Test]
    public void A_group_name_that_now_holds_other_classes_is_priced_by_its_classes()
    {
        var earlier = Run("2026-12-24-0100-old", "old", ("group-1", ["N.Slow"], 10), ("group-2", ["N.Quick", "N.Other"], 10));
        Trx(earlier, "group-1", 0, 1000, ("N.Slow", 1000));
        // Side by side, the two classes took 40 s of the wall clock for 80 s of tests: 10 s and 30 s of it are theirs.
        Trx(earlier, "group-2", 1000, 40, ("N.Quick", 20), ("N.Other", 60));
        Run("2026-12-25-0045-live", "live", ("group-1", ["N.Quick"], 10));

        Eta().ShouldContain("unpriced=0 pointSeconds=10 ");
    }

    [Test]
    public void Chunks_the_last_run_did_not_have_are_timed_from_the_newest_run_that_finished_them()
    {
        Trx(Run("2026-12-20-0100-oldest", "oldest", ("group-9", ["N.C"], 4)), "group-9", 0, 900, ("N.C", 900));
        Trx(Run("2026-12-21-0100-older", "older", ("group-5", ["N.C"], 4), ("group-6", ["N.Never"], 4)), "group-5", 0, 300, ("N.C", 300));
        Trx(Run("2026-12-24-0100-last", "last", ("group-1", ["N.A"], 4)), "group-1", 0, 100, ("N.A", 100));
        Run("2026-12-25-0045-live", "live", ("group-1", ["N.A"], 4), ("group-2", ["N.C"], 4), ("group-3", ["N.New"], 4));

        var lines = Observe();
        lines[0].ShouldContain("unpriced=1 pointSeconds=400 ");
        lines[0].ShouldContain("lowerBound=true");
        lines[1].ShouldBe("UNVERIFIED rc ETA is a lower bound: no previous timing for 1 remaining chunk(s): suite-group-3.");
    }

    [Test]
    public void A_split_class_is_priced_by_its_part_of_the_planned_tests()
    {
        var earlier = Run("2026-12-24-0100-old", "old", ("split-1", ["N.Big"], 30), ("split-2", ["N.Big"], 10));
        // Only the first part finished: 30 of 40 tests in 300 s, so 400 s for the class.
        Trx(earlier, "split-1", 0, 300, ("N.Big", 300));
        Run("2026-12-25-0045-live", "live", ("split-1", ["N.Big"], 10), ("split-2", ["N.Big"], 10), ("split-3", ["N.Big"], 20));

        Eta().ShouldContain("outstanding=3 running=0 completed=0 unpriced=0 pointSeconds=400 ");
    }

    [Test]
    public void The_time_between_chunks_is_measured_in_this_run_and_added_for_each_one_left()
    {
        var names = Enumerable.Range(1, 9).Select(index => "group-" + index).ToArray();
        (string, string[], int)[] groups = [.. names.Select(name => (name, new[] { "N." + name }, 1))];
        var earlier = Run("2026-12-24-0100-old", "old", groups);
        Run("2026-12-25-0045-live", "live", groups);
        foreach (var name in names) Trx(earlier, name, 0, 10, ("N." + name, 10));
        // Six chunks of 10 s that start 30 s after each other, then one after a 20 minute stop, which is not usual cost.
        for (var index = 0; index < 6; index++) Trx(_live, names[index], index * 30, 10, ("N." + names[index], 10));
        Trx(_live, names[6], 1360, 10, ("N." + names[6], 10));

        // Two left: 2 x (10 s of tests + 20 s between chunks).
        var line = Eta();
        line.ShouldContain("completed=7 unpriced=0 pointSeconds=60 p50=2026-12-25T05:01:00.000Z ");
        line.ShouldEndWith(" Includes 20 s between chunks, the mean of this run so far.");
    }

    [Test]
    public void A_client_suite_is_timed_from_its_sidecar()
    {
        var earlier = _files.Path.Combine(_logs, "2026-12-24-0100-old");
        foreach (var (dir, id) in new[] { (earlier, "old"), (_live, "live") })
        {
            _files.Directory.CreateDirectory(dir);
            _files.File.WriteAllText(_files.Path.Combine(dir, "dispatch-schedule.json"),
                $$"""{"runId":"{{id}}","entries":[{"suite":"client","chunk":"all"}]}""");
        }
        _files.File.WriteAllText(_files.Path.Combine(earlier, "client-all.timing.json"), """
            {"suite":"client","chunk":"all","lastPhase":"complete","startedAt":"2026-12-24T01:00:00Z","completedAt":"2026-12-24T01:04:00Z","runWallSeconds":240,"trxMissing":true}
            """);

        Eta().ShouldContain("unpriced=0 pointSeconds=240 ");
    }

    [Test]
    public void Each_poll_of_a_watch_gives_the_eta_of_that_moment()
    {
        (string, string[], int)[] groups = [("group-1", ["N.A"], 1), ("group-2", ["N.B"], 1)];
        var earlier = Run("2026-12-24-0100-old", "old", groups);
        Run("2026-12-25-0045-live", "live", groups);
        Trx(earlier, "group-1", 0, 3600, ("N.A", 3600));
        Trx(earlier, "group-2", 3600, 1800, ("N.B", 1800));
        var clock = new FakeTimeProvider(NowUtc);
        using var output = new StringWriter();
        var host = QualificationEtaHost.Create(output, output, clock, slept =>
        {
            clock.Advance(slept);
            if (!_files.File.Exists(_files.Path.Combine(_live, "suite-group-1.trx"))) Trx(_live, "group-1", 0, 3600, ("N.A", 3600));
        });

        WatchQual.Run(new WatchQualOptions
        {
            LogDir = _live, TimingRoot = Timing("live"), StateFile = _files.Path.Combine(_files.Path.GetTempPath(), "seen.txt"),
            Heartbeat = _files.Path.Combine(_logs, "none.json"), PollSeconds = 60, MaxMinutes = 2,
        }, host, _files).ShouldBe(0, output.ToString());

        var finishes = output.ToString().Split(Environment.NewLine).Where(line => line.StartsWith("ETA ", StringComparison.Ordinal))
            .Select(line => line.Split(" p50=")[1].Split(' ')[0]).ToArray();
        finishes.ShouldBe(["2026-12-25T06:30:00.000Z", "2026-12-25T05:31:00.000Z"]);
    }

    private string Eta() => Observe()[0];

    private string[] Observe()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        _files.Directory.CreateDirectory(Timing("live"));
        QualificationEta.Run(QualificationEtaOptions.Parse(["--timing-root", Timing("live"), "--run-log-dir", _live]),
            QualificationEtaHost.Create(output, error, new FakeTimeProvider(NowUtc)), _files).ShouldBe(0, error.ToString());
        return output.ToString().Trim().Split(Environment.NewLine);
    }

    private string Timing(string runId) => _files.Path.Combine(_logs, "timing-" + runId);

    // A run's schedule and its plan: each chunk's classes and its number of planned tests.
    private string Run(string directory, string runId, params (string Chunk, string[] Classes, int Tests)[] groups)
    {
        var dir = _files.Path.Combine(_logs, directory);
        QualificationEtaTests.WriteFixtureSchedule(_files, dir, runId, [.. groups.Select(group => group.Chunk)]);
        _files.Directory.CreateDirectory(Timing(runId));
        QualificationEtaTests.WritePlan(_files, Timing(runId), "suite", string.Join(",", groups.Select(group => JsonSerializer.Serialize(new
        {
            chunk = group.Chunk, classes = group.Classes,
            plannedTestIds = Enumerable.Range(0, group.Tests).Select(index => group.Classes[0] + "." + index),
        }))));
        return dir;
    }

    private void Trx(string directory, string chunk, double startSeconds, double seconds, params (string Class, double Seconds)[] classes)
    {
        var start = NowUtc.AddHours(-4).AddSeconds(startSeconds);
        var definitions = string.Concat(classes.Select((test, index) => $"""<UnitTest id="{index}"><TestMethod className="{test.Class}" name="Run" /></UnitTest>"""));
        var results = string.Concat(classes.Select((test, index) => string.Create(CultureInfo.InvariantCulture,
            $"""<UnitTestResult testId="{index}" outcome="Passed" duration="{TimeSpan.FromSeconds(test.Seconds):c}" />""")));
        _files.File.WriteAllText(_files.Path.Combine(directory, "suite-" + chunk + ".trx"), $"""
            <TestRun xmlns="{WatchQual.TrxNamespace}">
              <Times start="{start:O}" finish="{start.AddSeconds(seconds):O}" />
              <TestDefinitions>{definitions}</TestDefinitions>
              <Results>{results}</Results>
              <ResultSummary outcome="Completed" />
            </TestRun>
            """);
    }
}
