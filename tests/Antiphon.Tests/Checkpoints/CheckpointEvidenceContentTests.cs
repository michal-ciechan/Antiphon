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
    [Arguments("builds/bin-x/App.dll", "evidence_forbidden_path: builds/bin-x/App.dll")]
    [Arguments("builds/bin-x/build.txt", "evidence_forbidden_path: builds/bin-x/build.txt")]
    [Arguments("builds/bin-x/net9.0/build.log", "evidence_forbidden_path: builds/bin-x/net9.0")]
    [Arguments("builds/bin-x/build.log/", "evidence_forbidden_path: builds/bin-x/build.log")]
    [Arguments("rows/bin-x/build.log", "evidence_forbidden_path: rows/bin-x")]
    [Arguments("builds/bin/build.log", "evidence_forbidden_path: builds/bin")]
    [Arguments("builds/bin-x/build.log!", "evidence_file_too_large: builds/bin-x/build.log")]
    public async Task C2191_build_log_folder_admits_only_its_build_log(string entry, string reason)
    {
        // The run's builds/<bin-id>/build.log is the one admitted file; anything else under a bin* folder stays refused.
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            File.WriteAllText(Path.Combine(root, "report.json"), "{}");
            var log = Path.Combine(root, "builds", "bin-y", "build.log");
            Directory.CreateDirectory(Path.GetDirectoryName(log)!);
            File.WriteAllText(log, "Build succeeded.\n");
            var valid = new StringWriter();
            (await Antiphon.Checkpoints.Program.RunAsync(["guard-evidence", "--evidence", root, "--repo-root", root],
                new CheckpointApp.Runtime { Output = valid })).ShouldBe(0, valid.ToString());

            var path = Path.Combine(root, entry.TrimEnd('/', '!').Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (entry.EndsWith('/'))
                Directory.CreateDirectory(path);
            else
            {
                using var file = File.Create(path);
                if (entry.EndsWith('!'))
                    file.SetLength(30L << 20);
            }
            using var output = new StringWriter();
            var exit = await Antiphon.Checkpoints.Program.RunAsync(["guard-evidence", "--evidence", root, "--repo-root", root],
                new CheckpointApp.Runtime { Output = output });
            exit.ShouldBe(2);
            output.ToString().Replace('\\', '/').ShouldContain(reason);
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
