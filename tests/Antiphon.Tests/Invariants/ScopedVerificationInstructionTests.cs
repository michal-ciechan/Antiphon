using Antiphon.Tests.Application;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class ScopedVerificationInstructionTests
{
    private static string Compose(AgentTaskRole role) =>
        InstructionBundleComposer.Compose(InstructionBundles.ForDelegate(AgentTaskKind.Worker, role)).Text;

    [Test]
    public void C487_G127()
    {
        var code = Compose(AgentTaskRole.Code);
        code.ShouldNotContain("skip the Unit lane");
        code.ShouldContain("Closed rows plus the named affected integration classes; the Unit lane is nightly/rc.");
        File.ReadAllText(Path.Combine(RepoRoot, "docs", "testing-and-build.md"))
            .ShouldContain("does not activate that plan's reduced-dispatch policy");
    }

    [Test]
    public void C487_G128()
    {
        var code = Compose(AgentTaskRole.Code);
        code.ShouldNotContain("credit nightly without a current monitor");
        File.ReadAllText(Path.Combine(RepoRoot, "docs", "testing-and-build.md"))
            .ShouldContain("operational full-suite backstop");
    }

    [Test]
    public void C487_G129()
    {
        Compose(AgentTaskRole.Code).ShouldContain("Closed rows plus the named affected integration classes; the Unit lane is nightly/rc.");
        Compose(AgentTaskRole.Review).ShouldContain("Read-only");
    }

    [Test]
    public void C487_G130()
    {
        Compose(AgentTaskRole.TestDesign).ShouldContain("### Positive controls");
        Compose(AgentTaskRole.Plan).ShouldContain("## Verification design");
    }

    [Test]
    public void C487_G131()
    {
        Compose(AgentTaskRole.TestDesign).ShouldContain("Every guard that protects a safety-critical assertion gets a PC-n positive control");
    }

    [Test]
    public void C487_G132()
    {
        File.ReadAllText(Path.Combine(RepoRoot, "docs", "superpowers", "plans", "2026-09-11-card-0487-scoped-dispatch-testing-plan.md"))
            .ShouldContain("do not write only \"rest nightly\"");
    }

    [Test]
    public void C487_G133()
    {
        File.ReadAllText(Path.Combine(RepoRoot, "docs", "superpowers", "plans", "2026-09-11-card-0487-scoped-dispatch-testing-plan.md"))
            .ShouldContain("A skipped required manual test remains pending, not green");
    }

    [Test]
    public void C487_G134()
    {
        Compose(AgentTaskRole.Code).ShouldContain("Report every PC-n/variant pending");
    }

    [Test]
    public void C487_G135()
    {
        Compose(AgentTaskRole.TestDesign).ShouldContain("Every guard that protects a safety-critical assertion gets a PC-n positive control");
        Compose(AgentTaskRole.Mutation).ShouldContain("missing PC");
    }

    [Test]
    public void C487_G136()
    {
        var code = Compose(AgentTaskRole.Code);
        code.ShouldNotContain("Run each PC-n as red-then-green");
        code.ShouldContain("pending for Mutation");
        Compose(AgentTaskRole.Mutation).ShouldContain("intended assertion red");
    }

    [Test]
    public void C487_G137()
    {
        Compose(AgentTaskRole.TestDesign).ShouldContain("producer");
        File.ReadAllText(Path.Combine(RepoRoot, "docs", "testing-and-build.md"))
            .ShouldContain("Asynchronous outcome delivery verification");
    }

    [Test]
    public void C487_G138()
    {
        Compose(AgentTaskRole.TestDesign).ShouldContain("do not rewrite the fix design");
    }

    [Test]
    public void C487_G139()
    {
        Compose(AgentTaskRole.TestDesign).ShouldContain("ordinary V/R floor (Code)");
        Compose(AgentTaskRole.TestDesign).ShouldContain("PC floor (Mutation)");
    }

    [Test]
    public void C487_G140()
    {
        foreach (var key in new[]
                 {
                     InstructionBundles.StageCode, InstructionBundles.StageMutation,
                     InstructionBundles.StageReview, InstructionBundles.StageTestDesign
                 })
        {
            foreach (var ch in InstructionBundles.TextOf(key))
                ((int)ch).ShouldBeLessThan(128, key);
        }
    }

    [Test]
    public void C487_G141()
    {
        foreach (var key in new[]
                 {
                     InstructionBundles.StageInvestigate, InstructionBundles.StagePlan,
                     InstructionBundles.StageTestDesign, InstructionBundles.StageCode,
                     InstructionBundles.StageMutation, InstructionBundles.StageReview
                 })
        {
            // CARD-1647: stage-review carries the review-rounds evidence lines under a 2,600 cap.
            // CARD-2626: raised to 2,700 for the scratch-destination line (.antiphon/review/ is the tracked layer).
            InstructionBundles.TextOf(key).Length.ShouldBeLessThanOrEqualTo(key == InstructionBundles.StageReview ? 2700 : 2500, key);
        }
    }

    [Test]
    public void C487_G142()
    {
        // CARD-0544 TestDesign: the commissioned contract is Code -> Review (CARD-0470 moved Mutation
        // after land); the earlier Code -> Mutation wording was stale text, not a behavior.
        Compose(AgentTaskRole.Code).ShouldContain("next: review when implementation and ordinary V/R are complete, even with zero PCs");
        Compose(AgentTaskRole.Review).ShouldContain("Read-only, including PCs; fix nothing.");
    }

    [Test]
    public void C487_G143()
    {
        Compose(AgentTaskRole.Code).ShouldContain("original Code task ID");
        Compose(AgentTaskRole.Mutation).ShouldContain("original Code task ID");
    }

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
                dir = dir.Parent;
            return dir?.FullName ?? throw new DirectoryNotFoundException("repo");
        }
    }
}
