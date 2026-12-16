using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #197: a <c>policyPaths</c> entry (repo file or bundle <c>policy.yaml</c>) may carry <c>name</c>, <c>reason</c> and <c>ref</c>. The
/// label rides with the layer to each value it set and to its applied-layer row (the Policy tab and the effective config view read
/// those), changes no policy hash, and an applied entry is named in the run summary, the approval comment, the eval score and the trace.
/// An unknown entry key is a warning, not a failure.
/// </summary>
[Category("Unit")]
public sealed class ReviewPolicyPathLabelTests
{
    private const string Repo = "acme/widgets";
    private const string Sentence = "Path policy 'simulator' applied: Majors and Minors are advice (https://wiki.example.com/sim)";

    private const string Named = """
        policyPaths:
          - match: ["Example.Simulator/**", "Example.Simulator.Tests/**"]
            name: simulator
            reason: Majors and Minors are advice
            ref: https://wiki.example.com/sim
            owner: platform-team
            policy:
              approval:
                blockAtLeast: blocker
        """;

    private const string Unnamed = """
        policyPaths:
          - match: ["Example.Simulator/**", "Example.Simulator.Tests/**"]
            policy:
              approval:
                blockAtLeast: blocker
        """;

    private static readonly ReviewLayerLabel Label = new("simulator", "Majors and Minors are advice", "https://wiki.example.com/sim");

    [Test]
    public void An_entry_reads_its_name_reason_and_ref_and_an_unknown_key_warns_instead_of_failing()
    {
        var parsed = ReviewTriggerRepoFile.ParsePolicy(Named);

        parsed.Problem.ShouldBeNull();
        parsed.Paths.ShouldHaveSingleItem().Label.ShouldBe(Label);
        parsed.Warnings.ShouldHaveSingleItem().ShouldBe("policyPaths[0]: ignored the unknown key \"owner\".");
        var plain = ReviewTriggerRepoFile.ParsePolicy(Unnamed);
        plain.Paths.ShouldHaveSingleItem().Label.ShouldBeNull();
        plain.Warnings.ShouldBeEmpty();
        // A label key of the wrong shape is still the file's problem, as any other known key is.
        ReviewTriggerRepoFile.ParsePolicy("policyPaths:\n  - { match: docs/**, name: [a, b], policy: { showCost: footer } }\n")
            .Problem.ShouldBe("policyPaths[0].name must be a string.");
    }

    [Test]
    public async Task The_label_reaches_each_value_and_layer_the_entry_set_and_changes_no_hash()
    {
        var named = await Resolve(Named, "Example.Simulator/Sim.cs");
        var unnamed = await Resolve(Unnamed, "Example.Simulator/Sim.cs");

        var value = named.Values.Single(v => v.Path == "approval.blockAtLeast");
        (value.Source, value.Detail, value.Label).ShouldBe(("repo", "repo policyPaths[0] 'simulator' (Example.Simulator/**, Example.Simulator.Tests/**)", Label));
        var layer = named.Layers.Single(l => l.Key == $"{Repo}:policyPaths[0]");
        (layer.Applied, layer.Label).ShouldBe((true, Label));
        named.Warnings.ShouldContain("repo .antiphon/review/policy.yaml@preview: policyPaths[0]: ignored the unknown key \"owner\".");
        named.Hash.ShouldBe(unnamed.Hash, "a label describes a layer and changes no value");
        unnamed.Values.Single(v => v.Path == "approval.blockAtLeast").Label.ShouldBeNull();

        var stamp = ReviewPolicyLayering.StampOf(named);
        ReviewPolicyLayering.ReadStamp(stamp)!.Values.Single(v => v.Path == "approval.blockAtLeast").Label.ShouldBe(Label);
        ReviewPolicyLayering.LabelledSentencesOf(stamp).ShouldBe([Sentence]);
        ReviewPolicyLayering.LabelledSentencesOf(ReviewPolicyLayering.StampOf(unnamed)).ShouldBeEmpty();
        ReviewPolicyLayering.LabelledSentencesOf(ReviewPolicyLayering.StampOf(await Resolve(Named, "src/Other.cs")))
            .ShouldBeEmpty("an entry that matched no changed file did not apply");
    }

    [Test]
    public void A_bundle_policy_files_entry_carries_its_label_and_warns_on_an_unknown_key()
    {
        var bundle = new ReviewBundle(ReviewLayerKinds.Team, "acme/payments", ReviewHost.GitHub, "acme/review-config", "team",
            "0123456789abcdef0123456789abcdef01234567", true, null, new Dictionary<string, string> { ["policy.yaml"] = Named }, []);
        var notes = new List<string>();

        var layer = ReviewPolicyResolver.BundleLayers(bundle, ReviewPolicyLayering.TeamLayer, ["Example.Simulator/Sim.cs"], notes).ShouldHaveSingleItem();

        layer.Label.ShouldBe(Label);
        layer.Detail.ShouldNotBeNull().ShouldContain("policyPaths[0] 'simulator' (Example.Simulator/**");
        notes.ShouldHaveSingleItem().ShouldEndWith("policy.yaml: policyPaths[0]: ignored the unknown key \"owner\".");
    }

    [Test]
    public async Task An_applied_entry_is_named_in_the_summary_the_approval_the_trace_and_nothing_changes_without_one()
    {
        var stamp = ReviewPolicyLayering.StampOf(await Resolve(Named, "Example.Simulator/Sim.cs"));
        var plain = ReviewPolicyLayering.StampOf(await Resolve(Unnamed, "Example.Simulator/Sim.cs"));

        var line = ReviewSummaryRenderer.PolicyPaths(stamp, "\n").ShouldNotBeNull();
        line.ShouldBe("Path policy 'simulator' applied: Majors and Minors are advice ([ref](https://wiki.example.com/sim))");
        ReviewSummaryRenderer.PolicyPaths(plain, "\n").ShouldBeNull();
        ReviewSummaryRenderer.PolicyPaths(null, "\n").ShouldBeNull();
        ReviewDecideSteps.ApprovalBody(2, [], "No person needed.", policyPaths: line).ShouldBe(
            "Approved by Antiphon: round 2 is clean and no rule needs a human.\n\nNo person needed.\n\n" + line);
        ReviewDecideSteps.ApprovalBody(2, [], policyPaths: null).ShouldBe("Approved by Antiphon: round 2 is clean and no rule needs a human.");

        var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var subject = new ReviewSubject { Id = Guid.NewGuid(), Repo = Repo, PrNumber = 7 };
        var root = ReviewTraceMapper.Map(new ReviewRun { Id = Guid.NewGuid(), StartedAt = now, UpdatedAt = now, Subject = subject, EffectivePolicy = stamp }, now)
            .Spans[0].Attributes.ToDictionary(a => a.Key, a => a.Value);
        root[ReviewTraceMapper.PolicyPathsKey].ShouldBeOfType<string[]>().ShouldBe([Sentence]);
        ReviewTraceMapper.Map(new ReviewRun { Id = Guid.NewGuid(), StartedAt = now, UpdatedAt = now, Subject = subject, EffectivePolicy = plain }, now)
            .Spans[0].Attributes.ShouldNotContain(a => a.Key == ReviewTraceMapper.PolicyPathsKey);
    }

    private static Task<ReviewResolvedPolicy> Resolve(string yaml, string changed) =>
        new ReviewPolicyResolver(Options.Create(new ReviewPolicySettings()), new CodeHostRouter([], Options.Create(new ReviewCodeHostSettings())))
            .ResolveAsync(new ReviewPolicyResolver.Context(ReviewHost.GitHub, Repo, ChangedPaths: [changed], RepoFileContent: yaml), CancellationToken.None);
}
