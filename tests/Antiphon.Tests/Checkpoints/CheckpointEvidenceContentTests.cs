using Antiphon.Checkpoints;
using System.Text.Json;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
public sealed class CheckpointEvidenceContentTests
{
    [Test]
    public async Task Oversized_receipt_writes_a_compact_pair_with_outcome_and_refusal()
    {
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            var model = new ReportModel
            {
                RunId = "compact-fixture",
                Verdict = "RED",
                ExitCode = 1,
                Rows = [new()
                {
                    Id = "CP-1", Executed = 2, Passed = 1, Failed = 1, Skipped = 0, ExitCode = 1,
                    Failures = [new() { Name = "Fixture.Method", StdOut = new string('x', 26 << 20) }],
                }],
            };
            ReportWriter.WriteFiles(root, model);

            using var report = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, "report.json")));
            var row = report.RootElement.GetProperty("rows")[0];
            row.GetProperty("executed").GetInt32().ShouldBe(2);
            row.GetProperty("failed").GetInt32().ShouldBe(1);
            row.GetProperty("failures")[0].GetProperty("name").GetString().ShouldBe("Fixture.Method");
            report.RootElement.GetProperty("cleanupRefusals")[0].GetString().ShouldContain("report.json");
            (await File.ReadAllTextAsync(Path.Combine(root, "report.md"))).ShouldContain("evidence_file_too_large: report.json");
        }
        finally
        {
            OwnedTempRoot.Release(root);
        }
    }

    [Test]
    [Arguments("bin-x", "evidence_forbidden_path")]
    [Arguments("large.log", "evidence_file_too_large")]
    [Arguments("Program.cs", "evidence_file_type")]
    public async Task Guard_rejects_disallowed_evidence(string leaf, string reason)
    {
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            var path = Path.Combine(root, leaf);
            if (leaf == "bin-x")
                Directory.CreateDirectory(path);
            else
            {
                using var file = File.Create(path);
                if (leaf == "large.log")
                    file.SetLength(30L << 20);
            }
            using var log = new StringWriter();
            var exit = await Antiphon.Checkpoints.Program.RunAsync(["guard-evidence", "--evidence", root, "--repo-root", root],
                new CheckpointApp.Runtime { Output = log });
            exit.ShouldBe(2);
            log.ToString().ShouldContain(reason);
        }
        finally
        {
            OwnedTempRoot.Release(root);
        }
    }
}
