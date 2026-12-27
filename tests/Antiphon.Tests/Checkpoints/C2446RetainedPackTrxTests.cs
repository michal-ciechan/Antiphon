using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// CARD-2446: `validate --verify-pack` qualifies a row's planned Windows-only skips from the TRX inside the retained pack
/// (rows/&lt;id&gt;/run.trx beside report.json), not from the absolute path the report recorded in the original mirror.
/// The recorded path stays a fallback for a pack that holds no copy.
/// </summary>
[Category("Unit")]
// Group-110 round 17: no lane. The skip roster is committed in InMemoryCheckpointGit and the validate verb reads it at the
// receipt's commit through Runtime.Git (ICheckpointGit.ReadCommittedFile, which CheckpointGitFidelityTests keeps equal to
// `git show`), so it starts no git child.
public sealed class C2446RetainedPackTrxTests : CheckpointTestBase
{
    private const string RowId = "CP-5";
    private const string Skipped = "Antiphon.Tests.Scripts.C2446Fixture.Windows_only_case";
    private const string Ran = "Antiphon.Tests.Scripts.C2446Fixture.Portable_case";

    [Test]
    [Timeout(60_000)]
    public async Task C2446_copied_pack_validates_after_the_original_trx_is_removed(CancellationToken cancellationToken)
    {
        var fixture = Arrange();
        File.Delete(fixture.OriginalTrx);

        var (exit, text) = await Validate(fixture.PackReport, fixture.Sha, fixture.Repo, fixture.Git);

        text.ShouldContain("CHECKPOINT SOURCE VALID", customMessage: "the pack's own rows/" + RowId + "/run.trx must qualify the skips");
        exit.ShouldBe(0, text);
    }

    [Test]
    [Timeout(60_000)]
    public async Task C2446_copied_pack_whose_trx_disagrees_with_the_report_is_refused(CancellationToken cancellationToken)
    {
        var fixture = Arrange();
        // The original stays intact; only the pack's copy is altered, so a validator still reading the recorded path passes.
        File.WriteAllText(fixture.PackTrx, Trx(passedOutcome: "Failed"));

        var (exit, text) = await Validate(fixture.PackReport, fixture.Sha, fixture.Repo, fixture.Git);

        text.ShouldContain("CHECKPOINT SOURCE INVALID reason=skip_trx_outcome", customMessage: "the pack's copy is what gets judged");
        exit.ShouldBe(2, text);
    }

    [Test]
    [Timeout(60_000)]
    public async Task C2446_pack_without_a_trx_copy_falls_back_to_the_recorded_path(CancellationToken cancellationToken)
    {
        var fixture = Arrange();
        File.Delete(fixture.PackTrx);

        var (exit, text) = await Validate(fixture.PackReport, fixture.Sha, fixture.Repo, fixture.Git);

        text.ShouldContain("CHECKPOINT SOURCE VALID", customMessage: "the recorded absolute path stays the fallback");
        exit.ShouldBe(0, text);
    }

    [Test]
    public async Task A_listed_skip_alone_cannot_certify_a_row()
    {
        var fixture = Arrange(executed: 0);
        var (exit, text) = await Validate(fixture.PackReport, fixture.Sha, fixture.Repo, fixture.Git);
        exit.ShouldBe(2, text);
        text.ShouldContain("reason=row_failed");
    }

    [Test]
    [Arguments("Debian GNU/Linux 12 (bookworm)", "Skipped: ConPTY [requires:windows]", true)]
    [Arguments("Microsoft Windows 11", "Skipped: ConPTY [requires:windows]", false)]
    [Arguments("Microsoft Windows 11", "Skipped: needs procfs [requires:linux]", true)]
    [Arguments("Linux", "Skipped: needs procfs [requires:linux]", false)]
    [Arguments("Linux", "Skipped: pwsh not on PATH", false)]
    [Arguments("Windows", "Skipped: pwsh not on PATH", false)]
    [Arguments("Unknown", "Skipped: ConPTY [requires:windows]", false)]
    [Arguments("Linux", "Skipped: ConPTY [requires:windows] extra", false)]
    [Arguments("Linux", "Skipped: ConPTY [requires:linux] [requires:windows]", false)]
    [Arguments("Linux", "ConPTY [requires:windows]", false)]
    public async Task Unlisted_skip_requires_the_opposite_recorded_host(string host, string trace, bool admitted)
    {
        var fixture = Arrange(host, trace);
        var (exit, text) = await Validate(fixture.PackReport, fixture.Sha, fixture.Repo, fixture.Git);

        exit.ShouldBe(admitted ? 0 : 2, text);
        text.ShouldContain(admitted ? "CHECKPOINT SOURCE VALID" : "CHECKPOINT SOURCE INVALID reason=skip_");
    }

    private (string Repo, string Sha, string OriginalTrx, string PackReport, string PackTrx, InMemoryCheckpointGit Git) Arrange(
        string host = "Linux 6.8.0", string? unlistedTrace = null, int executed = 1)
    {
        var repo = Path.Combine(TempDir(), "repo");
        var roster = Path.Combine(repo, "tests", "Antiphon.Tests", "Scripts", "WindowsUnitSkipRoster.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(roster)!);
        File.WriteAllText(roster, """
            internal static class WindowsUnitSkipRoster
            {
                internal static readonly Entry[] WindowsOnly =
                [
                    new("Antiphon.Tests.Scripts", "C2446Fixture", "Windows_only_case", 1, "CARD-2446 fixture."),
                ];
            }
            """);
        var git = new InMemoryCheckpointGit(repo);
        git.AddAll();
        var sha = git.Commit();

        var original = Path.Combine(TempDir(), "mirror", "run-c2446");
        var originalTrx = Path.Combine(original, "rows", RowId, "run.trx");
        Directory.CreateDirectory(Path.GetDirectoryName(originalTrx)!);
        File.WriteAllText(originalTrx, Trx("Passed", unlistedTrace, executed));
        var observation = new SourceObservation(sha, 0, new string('b', 64), DateTimeOffset.UnixEpoch, "known");
        var source = new SourceEvidence { Start = observation, End = observation, State = "clean", BuildSource = "verified" };
        ReportWriter.WriteFiles(original, new ReportModel
        {
            RunId = "c2446",
            Commit = sha,
            Source = source,
            Host = new ReportHost { Os = host },
            Rows =
            [
                new ReportRow
                {
                    Id = RowId, State = "green", Source = source, Trx = originalTrx,
                    Executed = executed, Passed = executed, Failed = 0, Skipped = 1,
                    Line = "CHECKPOINT " + RowId + " commit=" + sha + " source=" + sha
                        + $" dirty=0 sourceState=clean buildSource=verified executed={executed} passed={executed} failed=0 skipped=1 trx="
                        + originalTrx + " slot=none",
                },
            ],
        });

        var pack = Path.Combine(TempDir(), "retained", "run-c2446");
        foreach (var file in Directory.EnumerateFiles(original, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(pack, Path.GetRelativePath(original, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        return (repo, sha, originalTrx, Path.Combine(pack, "report.json"), Path.Combine(pack, "rows", RowId, "run.trx"), git);
    }

    private static async Task<(int Exit, string Text)> Validate(string report, string sha, string repo, InMemoryCheckpointGit git)
    {
        using var output = new StringWriter();
        var exit = await Program.RunAsync(
            ["validate", "--evidence", report, "--expected-source-sha", sha, "--verify-pack", "--repo-root", repo],
            new CheckpointApp.Runtime { Output = output, Git = git });
        return (exit, output.ToString().Trim());
    }

    private static string Trx(string passedOutcome, string? unlistedTrace = null, int executed = 1) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <TestDefinitions>
            <UnitTest id="a"><TestMethod className="{Ran[..Ran.LastIndexOf('.')]}" name="{Ran[(Ran.LastIndexOf('.') + 1)..]}" /></UnitTest>
            <UnitTest id="b"><TestMethod className="{Skipped[..Skipped.LastIndexOf('.')]}" name="{(unlistedTrace is null ? Skipped[(Skipped.LastIndexOf('.') + 1)..] : "Unlisted")}" /></UnitTest>
          </TestDefinitions>
          <Results>
            {(executed == 0 ? "" : $"<UnitTestResult testId='a' outcome='{passedOutcome}' />")}
            <UnitTestResult testId="b" outcome="NotExecuted">
              {(unlistedTrace is null ? "" : $"<Output><DebugTrace>{unlistedTrace}</DebugTrace></Output>")}
            </UnitTestResult>
          </Results>
          <ResultSummary>
            <Counters total="{executed + 1}" executed="{executed}" passed="{executed}" failed="0" notExecuted="1" />
          </ResultSummary>
        </TestRun>
        """;
}
