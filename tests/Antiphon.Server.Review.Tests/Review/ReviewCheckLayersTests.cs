using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #73: seeds stay a base layer under instance and repo checks, and a check can ask for its own reviewer.</summary>
[Category("Unit")]
public class ReviewCheckLayersTests
{
    private static ReviewCheck Check(string id, string source, string category = "correctness", bool own = false, params string[] flags) =>
        new(id, $"Check {id}", category, ReviewSeverity.Minor, flags, "active", false, ReviewCheckTriggers.None, [],
            [new ReviewCheckSection("model", "Prompt", new string('x', 400))], "", source, own);

    [Test]
    public void Instance_and_repo_checks_replace_seeds_by_id_and_the_sources_count_each_layer()
    {
        var seeds = new[] { Check("SEED-0001", "seed:correctness/a.md"), Check("SEED-0002", "seed:security/b.md") };
        var instance = new[] { Check("SEED-0002", "instance:security/b.md"), Check("ACME-0001", "instance:data/c.md") };
        var repo = new[] { Check("ACME-0001", ".antiphon/review/checks/data/c.md") };

        var (checks, sources) = ReviewCheckCatalogue.Layer(seeds, instance, repo);

        checks.Select(c => (c.Id, c.Layer)).ShouldBe([("ACME-0001", "repo"), ("SEED-0001", "seed"), ("SEED-0002", "instance")]);
        sources.ShouldBe("1 built-in seed, 1 instance, 1 repo");
        ReviewCheckCatalogue.Layer([], [], []).Sources.ShouldBe("no checks");
    }

    [Test]
    public void A_check_with_group_own_or_on_the_policy_list_gets_a_reviewer_of_its_own_without_bypass()
    {
        var checks = new[]
        {
            Check("C1", "instance:x.md"), Check("C2", "instance:y.md"), Check("DUP", "instance:dup.md", own: true),
            Check("RET", "instance:ret.md"), Check("S1", "instance:s.md", "web", own: true, "security"),
        };

        var groups = ReviewGrouping.Group(checks, ["security"], tokenBudget: 10_000, ownGroupChecks: ["ret"]);

        groups.Select(g => (g.Key, string.Join(",", g.CheckIds), g.Bypass)).ShouldBe(
        [
            ("security", "S1", true), ("dup", "DUP", false), ("ret", "RET", false), ("correctness", "C1,C2", false),
        ], "a bypass check stays in its bypass group even with group: own");
    }

    [Test]
    public void The_parser_reads_group_own_from_front_matter()
    {
        var parsed = ReviewCheckParser.Parse("""
            ---
            id: DUP-0001
            title: Duplicated logic
            severity: minor
            group: own
            ---
            # @model: Selector
            Does the change copy existing logic?
            """, "instance:dup.md", "maintainability");
        parsed.Check.ShouldNotBeNull().OwnGroup.ShouldBeTrue();
        parsed.Check.Layer.ShouldBe("instance");
    }

    private const string InstanceCheck = """
        ---
        id: ACME-0001
        title: Leases are released after the save
        severity: major
        ---
        # @model: Selector
        Does the change hold a lease across an awaited save, and release it in a finally block?
        """;

    /// <summary>
    /// GitHub #73 regression, through <see cref="ReviewCheckCatalogue.LoadAsync"/> itself: seeds stay under an instance
    /// check by default; <c>IncludeSeeds=false</c> drops them only when another check exists.
    /// </summary>
    [Test]
    [Arguments(true, true, true)]
    [Arguments(false, true, false)]
    [Arguments(false, false, true)]
    public async Task LoadAsync_layers_seeds_under_instance_checks_as_IncludeSeeds_says(bool includeSeeds, bool withInstanceCheck, bool seedsExpected)
    {
        var root = Path.Combine(Path.GetTempPath(), "antiphon-check-layers-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "data"));
        try
        {
            if (withInstanceCheck)
                File.WriteAllText(Path.Combine(root, "data", "acme-0001.md"), InstanceCheck);
            var settings = new ReviewSettings { InstanceChecksPath = root, IncludeSeeds = includeSeeds };
            var catalogue = new ReviewCheckCatalogue(Options.Create(settings), NullLogger<ReviewCheckCatalogue>.Instance);
            var host = new ScriptedCodeHost(); // reads no files, so there is no repo layer
            var binding = new CodeHostBinding(host, new CodeHostTarget("github", ReviewHost.GitHub, "acme/widgets", 1));

            var set = await catalogue.LoadAsync(binding, new string('a', 40), CancellationToken.None);

            set.Problems.ShouldBeEmpty();
            var seedCount = catalogue.LoadSeeds([]).Count;
            seedCount.ShouldBeGreaterThan(0);
            set.Checks.Count(c => c.Layer == "seed").ShouldBe(seedsExpected ? seedCount : 0);
            set.Checks.Any(c => c.Id == "ACME-0001" && c.Layer == "instance").ShouldBe(withInstanceCheck);
            set.Sources.ShouldBe((seedsExpected, withInstanceCheck) switch
            {
                (true, true) => $"{seedCount} built-in seed, 1 instance",
                (true, false) => $"{seedCount} built-in seed",
                _ => "1 instance",
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
