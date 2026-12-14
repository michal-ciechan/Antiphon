using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #268: on a later push the reviewer's diff is the change since the last reviewed push. Groups that run a review-config check
/// also get each changed review configuration file against the base, labelled as the change against the effective policy; a finding
/// the author deferred is not raised again.
/// </summary>
[Category("Unit")]
public sealed class ReviewConfigBaselineTests
{
    private const string PolicyPath = ".antiphon/review/policy.yaml";

    private const string WholeDiff = """
        diff --git a/.antiphon/review/policy.yaml b/.antiphon/review/policy.yaml
        new file mode 100644
        --- /dev/null
        +++ b/.antiphon/review/policy.yaml
        @@ -0,0 +1,3 @@
        +riskTiers:
        +  - { tier: tooling, globs: ["tools/**"] }
        +approval: { blockAtLeast: blocker }
        diff --git a/tools/run.ps1 b/tools/run.ps1
        --- a/tools/run.ps1
        +++ b/tools/run.ps1
        @@ -1 +1 @@
        -Write-Host old
        +Write-Host new
        """;

    [Test]
    public async Task C268_a_later_push_shows_the_review_configuration_against_the_base_to_review_config_groups_only()
    {
        using var world = new World();
        var walk = world.Walk();
        var layer = ReviewLayerReviewChecks.Load([]).Single(c => c.Id == "LAYER-0001");
        ReviewConfigBaseline.IsReviewConfig(layer).ShouldBeTrue();
        var since = Scope(walk, new CodeHostRange("base", "head", "prev"), "changes since prev");

        var (section, paths) = await ReviewConfigBaseline.BuildAsync(walk, since, [layer], CancellationToken.None);

        paths.ShouldBe([PolicyPath], "only the review configuration file, not the tool script");
        section.ShouldContain(ReviewConfigBaseline.Heading);
        section.ShouldContain("The diff above covers changes since prev, not the whole pull request.");
        section.ShouldContain("The review configuration in effect is the base branch's (base)");
        section.ShouldContain("never took effect, so changing or removing it between pushes is not a loosening");
        section.ShouldContain("+approval: { blockAtLeast: blocker }");
        section.ShouldNotContain("Write-Host new");

        (await ReviewConfigBaseline.BuildAsync(walk, Scope(walk, new CodeHostRange("base", "head"), "full review"), [layer], CancellationToken.None))
            .Section.ShouldBeEmpty("a full review's diff is already against the base");
        (await ReviewConfigBaseline.BuildAsync(walk, since, [], CancellationToken.None)).Section.ShouldBeEmpty("no review-config check runs");
        var other = new ReviewCheck("SEED-0001", "Check", "correctness", ReviewSeverity.Major, [], "active", false,
            new ReviewCheckTriggers(["**/*.yaml"], [], [], []), [], [], "", "seed:SEED-0001");
        ReviewConfigBaseline.IsReviewConfig(other).ShouldBeFalse();
    }

    [Test]
    public void C268_the_policy_check_names_the_base_value_as_the_old_value()
    {
        var layer = ReviewLayerReviewChecks.Load([]).Single(c => c.Id == "LAYER-0001");
        var prompt = string.Join(" ", layer.Sections.Where(s => s.Name == "Prompt").Select(s => s.Body)).ReplaceLineEndings(" ");
        prompt.ShouldContain("The old value is the one in effect: the base branch's");
        prompt.ShouldContain("a change between two pushes is not a loosening");
    }

    [Test]
    public void C268_a_restatement_of_a_deferred_finding_by_its_own_check_is_its_twin()
    {
        var deferred = new ReviewFinding
        {
            Key = "F3", CheckId = "LAYER-0001", Severity = ReviewSeverity.Major, Status = ReviewFindingStatus.Deferred, FilePath = PolicyPath,
            LineStart = 2, Anchor = "  - { tier: low, globs: [\"tools/**\"] }", Title = "The tool folder's settings files are at the tooling bar",
        };
        FindingCandidate Candidate(string check, int line, string title) => new("C1", "review-config", check, ReviewSeverity.Major, 0.9,
            PolicyPath, line, null, true, "  - { tier: tooling, globs: [\"tools/**\"] }", title, "", null, [], null);

        ReviewCrossCheckDedupe.DeferredTwin(Candidate("LAYER-0001", 2, "The tool folder's settings files move to the tooling bar"), [deferred], 3, 0.5)
            .ShouldBe(deferred, "the same check restating it");
        ReviewCrossCheckDedupe.OpenTwin(Candidate("LAYER-0001", 2, "The tool folder's settings files move to the tooling bar"), [deferred], 3, 0.5)
            .ShouldBeNull("OpenTwin pairs other checks only");
        ReviewCrossCheckDedupe.DeferredTwin(Candidate("LAYER-0001", 2, "approval.blockAtLeast changes to blocker"), [deferred], 3, 0.5)
            .ShouldBeNull("a different point on the same lines");
        ReviewCrossCheckDedupe.DeferredTwin(Candidate("LAYER-0001", 40, "The tool folder's settings files move to the tooling bar"), [deferred], 3, 0.5)
            .ShouldBeNull("too far away");
    }

    private static DeltaScope Scope(ReviewWalk walk, CodeHostRange range, string description) =>
        new(walk.Binding, range, [new(PolicyPath, CodeHostFileStatus.Added, 3, 0)], description, null);

    private sealed class World : IDisposable
    {
        private readonly ServiceProvider _services;

        public ScriptedCodeHost Host { get; } = new();

        public World()
        {
            Host.Open(7, "Tooling tier", "dev", "base", "head",
                [new(PolicyPath, CodeHostFileStatus.Added, 3, 0), new("tools/run.ps1", CodeHostFileStatus.Modified, 1, 1)], WholeDiff);
            var hosts = new ReviewCodeHostSettings();
            hosts.ApplyDefaults();
            _services = new ServiceCollection()
                .AddSingleton(Options.Create(new ReviewPolicySettings()))
                .AddSingleton(new CodeHostRouter([Host], Options.Create(hosts)))
                .BuildServiceProvider();
        }

        public ReviewWalk Walk()
        {
            var run = new ReviewRun
            {
                Id = Guid.NewGuid(), Round = 2,
                Subject = new ReviewSubject
                {
                    Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 7, Title = "Tooling tier", AuthorLogin = "dev", BaseSha = "base", HeadSha = "head",
                },
            };
            return new ReviewWalk(_services, null!, null!, run, new ReviewIteration { Iteration = 2, BaseSha = "base", HeadSha = "head", Trigger = "push" },
                ReviewWorkflowYaml.LoadDefault(), TimeProvider.System);
        }

        public void Dispose() => _services.Dispose();
    }
}
