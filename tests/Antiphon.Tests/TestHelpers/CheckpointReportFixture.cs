using Antiphon.Checkpoints;

namespace Antiphon.Tests.TestHelpers;

internal static class CheckpointReportFixture
{
    internal static readonly string Sha = new('a', 40);

    internal static readonly string Fingerprint = new('1', 64);

    internal static ReportModel CountReport()
    {
        var report = ValidReport();
        report.MarkdownSha256 = new string('c', 64);
        report.Source.BuildSource = "verified";
        var row = report.Rows.Single();
        row.Command = null;
        row.Executed = row.Passed = 3;
        row.Failed = row.Skipped = 0;
        row.Line = $"CHECKPOINT CP-1 commit={Sha} build=ok executed=3 passed=3 failed=0 skipped=0 dirty=0 source={Sha} sourceState=clean buildSource=verified";
        return report;
    }

    internal static SourceObservation Observe(string sha, int dirty) =>
        new(sha, dirty, dirty == 0 ? Fingerprint : new string('2', 64), DateTimeOffset.UtcNow, "known");

    internal static SourceEvidence Evidence(SourceObservation observation, string state, string binding) => new()
    {
        Start = observation, End = observation, State = state, BuildSource = binding,
    };

    internal static ReportModel ValidReport()
    {
        var source = Evidence(Observe(Sha, 0), "clean", "notApplicable");
        var row = new ReportRow
        {
            Id = "CP-1", Command = "true", State = "green", ExitCode = 0, Source = source,
        };
        row.Line = CheckpointLine.Format(new CheckpointLineModel
        {
            Name = row.Id, Commit = Sha, Build = "n/a", Filter = "true", Command = true,
            ExitCode = 0, Source = source,
        });
        return new ReportModel
        {
            SchemaVersion = 2, Source = source, Commit = Sha, RunId = "fixture",
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-2), EndedAt = DateTimeOffset.UtcNow,
            Rows = [row],
        };
    }
}
