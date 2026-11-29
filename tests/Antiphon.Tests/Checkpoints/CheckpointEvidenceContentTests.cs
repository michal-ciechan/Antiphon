using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
public sealed class CheckpointEvidenceContentTests
{
    [Test]
    [Arguments("bin-x", "evidence_forbidden_path")]
    [Arguments("large.log", "evidence_file_too_large")]
    [Arguments("Program.cs", "evidence_file_type")]
    public async Task Guard_rejects_disallowed_evidence(string leaf, string reason)
    {
        using var root = new OwnedTempRoot();
        var path = Path.Combine(root.Path, leaf);
        if (leaf == "bin-x")
            Directory.CreateDirectory(path);
        else
        {
            using var file = File.Create(path);
            if (leaf == "large.log")
                file.SetLength(30L << 20);
        }
        using var log = new StringWriter();
        var exit = await Program.RunAsync(["guard-evidence", "--evidence", root.Path, "--repo-root", root.Path],
            new CheckpointApp.Runtime { Output = log });
        exit.ShouldBe(2);
        log.ToString().ShouldContain(reason);
    }
}
