using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Shouldly;
using TUnit.Core;
using H = Antiphon.Tests.Scripts.Nightly.FailedFirstHistoryCases;

namespace Antiphon.Tests.Scripts;

[Category("Integration")]
[NotInParallel("nightly-history-statics")]
public sealed class RcExpectedSkipHistoryTests
{
    private const string ClassName = "Antiphon.Tests.Infrastructure.WorktreeNoFollowDeleteTests";
    private const string Method = "C1717_B2_ReusedInodeIsANewDirectoryIdentity";
    private const string Completed = "2026-12-01T00:00:00Z";

    private static PlainObject Row(string chunk, string? field = null, object? value = null)
    {
        var row = new PlainObject(("id", "antiphon"), ("chunk", chunk), ("result", "pass"), ("exitCode", 8),
            ("processExitTolerated", true), ("skipped", false), ("timedOut", false));
        if (field != null) row[field] = value;
        return row;
    }

    [Test]
    public void Only_the_tolerated_exit_advances_the_lane_past_the_skip()
    {
        var sha = new string('a', 40);
        var unmarked = Row("unmarked");
        unmarked.Remove("processExitTolerated");
        var rows = new[]
        {
            Row("expected"), unmarked, Row("other-exit", "exitCode", 1), Row("timeout", "timedOut", true),
            Row("failed", "result", "FAIL"), Row("incomplete", "coverageComplete", false), Row("skipped", "skipped", true)
        };
        var previous = new PlainObject(("schemaVersion", 1), ("liveness", "closed"), ("sha", sha),
            ("completedAt", Completed), ("suites", rows));
        var entries = rows.Select(row => row["chunk"]).Prepend("unrun")
            .Select(chunk => new PlainObject(("suite", "antiphon"), ("chunk", chunk))).ToArray();

        var order = DispatchSchedule.PreviousRunOrder(entries, previous, sha, new DateTime(2026, 12, 1, 1, 0, 0, DateTimeKind.Utc));

        H.Str(order, "reason").ShouldBe("previous-run-order");
        H.Items(order, "entries").Select(e => H.Str(e, "chunk")).ShouldBe(
            new[] { "unmarked", "other-exit", "timeout", "failed", "incomplete", "skipped", "unrun", "expected" });
        H.Str(H.Items(order, "lanes").Single(), "lastPassedChunk").ShouldBe("expected");
    }

    [Test]
    [Arguments("NotExecuted")]
    [Arguments("notexecuted")]
    public void Listed_Windows_skip_exports_no_prior_failure_or_fallback(string outcome)
    {
        var history = Export(Row("all"), outcome);
        H.Items(history, "fallbackChunks").ShouldBeEmpty();
        H.Items(history, "members").ShouldBeEmpty();
        H.Items(history, "unresolved").ShouldBeEmpty();
        H.True(history, "membershipComplete").ShouldBeTrue();
    }

    [Test]
    [Arguments("processExitTolerated", false, "incomplete-trx")]
    [Arguments("exitCode", 1, "incomplete-trx")]
    [Arguments("coverageComplete", false, "retained-incomplete-coverage")]
    [Arguments("timedOut", true, "timed-out")]
    [Arguments("result", "FAIL", "summary-failed-result")]
    public void Other_failure_evidence_still_requires_fallback(string field, object value, string reason)
    {
        var history = Export(Row("all", field, value), "NotExecuted");
        H.Str(H.Items(history, "fallbackChunks").Single(), "reason").Split(',').ShouldContain(reason);
    }

    [Test]
    public void Tolerance_cannot_hide_a_failed_TRX_row()
    {
        var history = Export(Row("all"), "Failed");
        var member = H.Items(history, "members").Single();
        H.Str(member, "className").ShouldBe(ClassName);
        H.Str(H.Items(member, "observations").Single(), "reason").ShouldBe("prior-failure");
    }

    private static object Export(PlainObject row, string outcome)
    {
        using var fixture = NightlyFixture.Create("ff-expected-skip");
        HistoryLinkCache.Reset();
        var run = Directory.CreateDirectory(fixture.PathOf("run")).FullName;
        var trx = Path.Combine(run, "antiphon-all.trx");
        File.WriteAllText(trx, $"""
            <TestRun>
              <TestDefinitions><UnitTest id="t1"><TestMethod className="{ClassName}" name="{Method}" /></UnitTest></TestDefinitions>
              <Results><UnitTestResult testId="t1" outcome="{outcome}">
                <Output><DebugTrace>Skipped: Inode reuse is the Linux identity; Windows file ids are a separate native witness.</DebugTrace></Output>
              </UnitTestResult></Results>
            </TestRun>
            """);
        var verdict = (PlainObject)NightlyChunkVerdict.CoverageVerdict(NightlyTrx.ReadIdentities(trx), 8, "a", "a", "r", "r", "p", "p", [], [], false, "windows",
            NightlyChunkVerdict.SkipRoster(Path.Combine(NightlyPlanCases.Repo, "tests", "expected-platform-skips.json")), null!);
        if (outcome != "Failed")
        {
            verdict["processExitTolerated"].ShouldBe(true);
            verdict["coverageComplete"].ShouldBe(true);
        }
        H.WriteJson(Path.Combine(run, "summary.json"), new
        {
            runId = "skip-history", completedAt = Completed, sha = new string('a', 40), profile = "rc", platform = "windows",
            policyHash = new string('b', 64), suites = new[] { row }, toleratedSkips = verdict["toleratedSkips"]
        });
        var export = PriorFailureHistory.Export(run, fixture.PathOf("history.json"));
        return PriorFailureHistory.Read(H.Str(export, "Path"), H.Str(export, "Digest"), "");
    }
}
