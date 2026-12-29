using Antiphon.Tests.Checkpoints;
using System.Text;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class CheckpointRepeatDocumentationTests : CheckpointTestBase
{
    [Test]
    public void repeat_budget_reaches_code_briefs_without_bundle_growth()
    {
        var root = CheckpointFixtures.RepoRoot;
        var testing = File.ReadAllText(Path.Combine(root, "docs", "testing-and-build.md"));
        var orchestration = File.ReadAllText(Path.Combine(root, "docs", "orchestration-loop.md"));
        var stage = File.ReadAllBytes(Path.Combine(root, "server", "Bundles", "stage-code.md"));
        var stageText = Encoding.UTF8.GetString(stage);
        var orchestrator = File.ReadAllText(Path.Combine(root, "server", "Bundles", "orchestrator.md"));
        const string template = "repeat-proof: at most 3 normal + 2 loaded repetitions per unchanged proof selection; none required after green. Exceed only for a flake already demonstrated by Review; cite that Review, filter, reason and revised budget.";
        testing.ShouldContain(template, Case.Sensitive, "testing-owner-repeat-cap");
        orchestration.ShouldContain(template, Case.Sensitive, "code-brief-repeat-cap");
        stageText.ShouldContain(template, Case.Sensitive, "stage-code-repeat-cap");
        stageText.ShouldContain("CHECKPOINTS:");
        stageText.ShouldContain("SOURCE:");
        stageText.ShouldContain("slot=");
        stageText.ShouldContain("next: review");
        // CARD-1789 measured 2477 bytes after the sort-after-master MIGRATION line. Still under the 2480 cap.
        stage.Length.ShouldBeLessThan(2480, "stage-code stays under the 2480 bundle cap");
        stage.All(value => value < 128).ShouldBeTrue("stage-code-ascii");
        orchestrator.ShouldContain("one red witness plus one narrow green", Case.Sensitive, "orchestrator-repeat-guidance");
    }
}
