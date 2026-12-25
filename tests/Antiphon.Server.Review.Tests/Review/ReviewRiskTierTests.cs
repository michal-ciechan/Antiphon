using System.Text.Json.Nodes;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #196: declared per-path risk tiers. A tier applies only when every changed production file (generated and snapshot files left
/// out) falls in it, a mixed change takes its riskiest tier, and the tier's policy block is a layer after the repo file. Severity guards
/// cap a repo-declared tier but not one the instance chose; PR labels and path facts only raise the tier unless the instance allows
/// lowering; <c>policyPaths</c> gains <c>appliesWhen: all</c>. With nothing declared a run is resolved exactly as before.
/// </summary>
[Category("Unit")]
public sealed class ReviewRiskTierTests
{
    private const string Repo = "acme/widgets";
    private const string Reason = "dev only simulator never deployed to production";

    private const string Simulator = $"""
        riskTiers:
          - match: ["Simulator/**", "Simulator.Tests/**"]
            tier: low
            name: simulator
            reason: {Reason}
        """;

    private static readonly string[] SimulatorOnly = ["Simulator/Sim.cs", "Simulator.Tests/SimTests.cs", "Reporting/Generated/Api.g.cs"];
    private static readonly string[] Mixed = ["Simulator/Sim.cs", "Simulator.Tests/SimTests.cs", "Reporting/Service.cs"];

    [Test]
    public async Task With_no_tier_declared_nothing_changes()
    {
        const string paths = "policyPaths:\n  - { match: [\"docs/**\"], policy: { showCost: footer } }\n";
        var plain = await Resolve(paths, SimulatorOnly);

        plain.RiskTier.ShouldBeNull();
        ReviewPolicyLayering.StampOf(plain).ShouldNotContain("riskTier");
        ReviewPolicyLayering.Tree(new ReviewPolicySettings()).ContainsKey("riskTiers").ShouldBeFalse("an unset riskTiers moves no policy hash");
        plain.Layers.ShouldNotContain(l => l.Layer == ReviewPolicyLayering.RiskTierLayer);
        ReviewSummaryRenderer.PolicyPaths(ReviewPolicyLayering.StampOf(plain), "\n").ShouldBeNull();
    }

    [Test]
    public async Task A_change_only_in_a_low_tier_takes_its_policy_and_names_the_tier_reason_files_and_effect()
    {
        var resolved = await Resolve(Simulator, SimulatorOnly);

        var tier = resolved.RiskTier.ShouldNotBeNull();
        (tier.Tier, tier.Applied, tier.DecidedBy, tier.Guarded, tier.IsDefault).ShouldBe(("low", true, ReviewRiskTierOutcome.ByPaths, true, false));
        tier.Label.ShouldBe(new ReviewLayerLabel("low", Reason));
        // The generated file does not count.
        tier.Files.ShouldBe(["Simulator/Sim.cs", "Simulator.Tests/SimTests.cs"]);
        tier.Effect.ShouldBe("Majors and below are advice");
        var bar = resolved.Values.Single(v => v.Path == "approval.blockAtLeast");
        (bar.Value!.GetValue<string>(), bar.Source, bar.Detail, bar.Label).ShouldBe(("blocker", "tier", "risk tier 'low'", tier.Label));

        var stamp = ReviewPolicyLayering.StampOf(resolved);
        // The approval renderer (#198) reads the tier from the stamp.
        ReviewPolicyLayering.RiskTierOf(stamp).ShouldNotBeNull().Files.ShouldBe(tier.Files);
        ReviewPolicyLayering.LabelledSentencesOf(stamp).ShouldBe(
            [$"Risk tier 'low' applied: {Reason}; Majors and below are advice. Files: Simulator/Sim.cs, Simulator.Tests/SimTests.cs."]);
        var line = ReviewSummaryRenderer.PolicyPaths(stamp, "\n").ShouldNotBeNull();
        line.ShouldStartWith($"Risk tier 'low' applied: {Reason}; Majors and below are advice.");
        ReviewDecideSteps.ApprovalBody(1, [], policyPaths: line).ShouldContain(line);
    }

    [Test]
    public async Task A_mixed_change_takes_its_riskiest_tier_and_a_later_riskier_push_needs_a_person()
    {
        var mixed = (await Resolve(Simulator, Mixed)).RiskTier.ShouldNotBeNull();

        (mixed.Tier, mixed.Applied, mixed.DecidedBy, mixed.Noteworthy).ShouldBe(("standard", false, ReviewRiskTierOutcome.ByDefault, true));
        mixed.Files.ShouldBe(["Reporting/Service.cs"]);
        mixed.Mix.ShouldBe(["standard: 1 file", "low: 2 files"]);
        mixed.Label.Reason.ShouldBe("1 file outside every declared tier");
        // A mixed change keeps the normal bar.
        (await Resolve(Simulator, Mixed)).Values.ShouldNotContain(v => v.Source == ReviewPolicyLayering.RiskTierLayer);

        // The policy is stamped at intake: a push that adds a production file outside the tier lapses it.
        var low = (await Resolve(Simulator, SimulatorOnly)).RiskTier.ShouldNotBeNull();
        ReviewRiskTiers.Lapsed(low, SimulatorOnly, ReviewFileClassifier.Default).ShouldBeNull();
        ReviewRiskTiers.Lapsed(low, Mixed, ReviewFileClassifier.Default)
            .ShouldBe("risk tier 'low' was decided at intake, but Reporting/Service.cs is now in the riskier tier 'standard' (GitHub #196)");
    }

    [Test]
    public async Task PolicyPaths_appliesWhen_all_needs_every_production_file_and_any_stays_the_default()
    {
        const string yaml = """
            policyPaths:
              - match: ["Simulator/**", "Simulator.Tests/**"]
                appliesWhen: all
                policy: { approval: { blockAtLeast: blocker } }
              - match: ["Simulator/**"]
                policy: { showCost: footer }
            """;

        var mixed = await Resolve(yaml, Mixed);
        mixed.Layers.ShouldNotContain(l => l.Key == $"{Repo}:policyPaths[0]");
        // any (the default) applies on one matching file, as before.
        mixed.Layers.Single(l => l.Key == $"{Repo}:policyPaths[1]").Applied.ShouldBeTrue();
        var only = await Resolve(yaml, SimulatorOnly);
        only.Layers.Single(l => l.Key == $"{Repo}:policyPaths[0]").Detail.ShouldBe("repo policyPaths[0] (Simulator/**, Simulator.Tests/**; all files)");
        only.Values.Single(v => v.Path == "approval.blockAtLeast").Value!.GetValue<string>().ShouldBe("blocker");
        ReviewTriggerRepoFile.ParsePolicy("policyPaths:\n  - { match: a/**, appliesWhen: some, policy: { showCost: footer } }\n")
            .Problem.ShouldBe("policyPaths[0].appliesWhen must be any or all.");
    }

    [Test]
    public async Task A_severity_guard_caps_a_repo_declared_tier_but_not_one_the_instance_declared()
    {
        var guard = new ReviewPolicyGuard { Path = "approval.blockAtLeast", MaxSeverity = "major" };
        var capped = await Resolve(Simulator, SimulatorOnly, new ReviewPolicySettings { Guards = [guard] });

        var tier = capped.RiskTier.ShouldNotBeNull();
        (tier.Tier, tier.Applied, tier.Guarded).ShouldBe(("low", false, true));
        tier.Effect.ShouldBe("a guard kept approval.blockAtLeast");
        capped.Values.ShouldNotContain(v => v.Source == ReviewPolicyLayering.RiskTierLayer);
        capped.Warnings.ShouldContain(w => w.Contains("is above the instance maximum severity major", StringComparison.Ordinal));
        // A bar the guard allows passes: a team-defined low tier that makes Minors advice.
        var allowed = await Resolve(Simulator + "\npolicy:\n  riskTiers:\n    tiers:\n      - { name: low, policy: { approval: { blockAtLeast: major } } }\n",
            SimulatorOnly, new ReviewPolicySettings { Guards = [guard] });
        (allowed.RiskTier!.Applied, allowed.RiskTier.Effect).ShouldBe((true, "Minors and below are advice"));

        var instance = new ReviewPolicySettings
        {
            Guards = [guard],
            RiskTiers = new ReviewRiskTierSettings { Paths = [new ReviewRiskTierPath { Match = ["Simulator/**", "Simulator.Tests/**"], Tier = "low" }] },
        };
        var trusted = await Resolve(null, SimulatorOnly, instance);
        (trusted.RiskTier!.Applied, trusted.RiskTier.Guarded).ShouldBe((true, false));
        trusted.Values.Single(v => v.Path == "approval.blockAtLeast").Value!.GetValue<string>().ShouldBe("blocker");

        // layer.yaml reads max: major as a severity bound; the instance validator checks one.
        var yaml = new YamlStream();
        yaml.Load(new StringReader("policy:\n  - { path: approval.blockAtLeast, max: major }\n"));
        ReviewLayerGuards.Parse(yaml.Documents[0].RootNode, "acme/payments", []).Policy.ShouldHaveSingleItem().MaxSeverity.ShouldBe("major");
        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings { Guards = [new ReviewPolicyGuard { Path = "approval.blockAtLeast", MaxSeverity = "huge" }] })
            .ShouldContain("Review:Policy:Guards:0:MaxSeverity 'huge' is not nit, minor, major, blocker.");
    }

    [Test]
    public async Task Labels_and_path_facts_only_raise_the_tier_unless_the_instance_allows_lowering()
    {
        ReviewPolicySettings Instance(bool mayLower) => new()
        {
            Facts = new ReviewFactsSettings { PathPatterns = ["deploy/<env>/"] },
            RiskTiers = new ReviewRiskTierSettings
            {
                LabelRules = [new() { Label = "risk:high", Tier = "high" }, new() { Label = "risk:low", Tier = "low" }],
                FactRules = [new() { Fact = "env", Value = "prod", Tier = "high" }],
                SourcesMayLower = mayLower,
            },
        };

        var raised = (await Resolve(Simulator, SimulatorOnly, Instance(false), ["risk:high"])).RiskTier.ShouldNotBeNull();
        (raised.Tier, raised.DecidedBy, raised.Change).ShouldBe(("high", ReviewRiskTierOutcome.ByLabel, "raised from 'low' by the PR label 'risk:high'"));
        (await Resolve(null, ["Reporting/Service.cs"], Instance(false), ["risk:low"])).RiskTier.ShouldBeNull("no rule matched and nothing is declared");
        (await Resolve(Simulator, Mixed, Instance(false), ["risk:low"])).RiskTier!.Tier.ShouldBe("standard", "a label only raises by default");
        var lowered = (await Resolve(Simulator, Mixed, Instance(true), ["risk:low"])).RiskTier.ShouldNotBeNull();
        (lowered.Tier, lowered.Applied, lowered.Change).ShouldBe(("low", true, "lowered from 'standard' by the PR label 'risk:low'"));

        var fact = (await Resolve(Simulator, ["Simulator/Sim.cs", "deploy/prod/app.yaml"], Instance(false))).RiskTier.ShouldNotBeNull();
        (fact.Tier, fact.DecidedBy).ShouldBe(("high", ReviewRiskTierOutcome.ByFact));
        fact.Files.ShouldBe(["deploy/prod/app.yaml"]);
        (fact.Label.Reason, fact.Change).ShouldBe(("path fact env=prod", "raised from 'standard' by the path fact env=prod"));
    }

    [Test]
    public async Task A_layer_cannot_set_the_instance_only_rules_and_bad_declarations_are_reported()
    {
        const string yaml = """
            policy:
              riskTiers:
                sourcesMayLower: true
            riskTiers:
              - { match: ["Simulator/**"], tier: tiny }
            """;

        var resolved = await Resolve(yaml, SimulatorOnly);

        resolved.Warnings.ShouldContain(w => w.Contains("riskTiers.sourcesMayLower is not a layered setting", StringComparison.Ordinal));
        resolved.Warnings.ShouldContain("repo riskTiers[0] (Simulator/**): the risk tier 'tiny' is not defined; the declaration was left out.");
        ReviewRiskTiers.Problems("Review:Policy:RiskTiers", new ReviewRiskTierSettings
        {
            Tiers = [new() { Name = "medium" }],
            Paths = [new() { Match = ["src/**"], Tier = "tiny" }],
        }).ShouldBe([
            "Review:Policy:RiskTiers:Tiers:0 ('medium') needs a Rank (higher is riskier; low is 10, standard 20, high 30).",
            "Review:Policy:RiskTiers:Paths:0:Tier 'tiny' is not a defined tier.",
        ]);
    }

    private const string CatD = "Cat D: scripts and tooling, never deployed to production";

    private static ReviewRiskTierDefinition Tooling(string? blockAtLeast = "none") => new()
    {
        Name = "tooling",
        Aliases = ["cat-d", "catd", "scripts"],
        Rank = 5,
        Reason = CatD,
        Policy = blockAtLeast is null ? null : new ReviewRiskTierPolicy { Approval = new ReviewApprovalSettings { BlockAtLeast = blockAtLeast } },
    };

    [Test]
    public async Task An_alias_names_its_tier_in_a_declaration_and_the_run_shows_the_canonical_name_and_the_alias()
    {
        // GitHub #248: the instance defines tooling once; a repo writes tier: cat-d (or CatD) and gets the same tier.
        var instance = new ReviewPolicySettings { RiskTiers = new ReviewRiskTierSettings { Tiers = [Tooling()] } };
        var resolved = await Resolve(Simulator.Replace("tier: low", "tier: cat-d"), SimulatorOnly, instance);

        var tier = resolved.RiskTier.ShouldNotBeNull();
        (tier.Tier, tier.Rank, tier.Applied, tier.DecidedBy).ShouldBe(("tooling", 5, true, ReviewRiskTierOutcome.ByPaths));
        tier.NamedAs.ShouldBe(["cat-d"]);
        var declaration = tier.Declarations.ShouldHaveSingleItem();
        (declaration.Tier, declaration.Alias, declaration.Rank).ShouldBe(("tooling", "cat-d", 5));
        // GitHub #249: the tier's none bar is what it did, in the summary and the approval comment's sentence.
        tier.Effect.ShouldBe("no finding blocks approval (every finding is advice)");
        tier.Sentence().ShouldStartWith($"Risk tier 'tooling' (alias 'cat-d') applied: {Reason}; no finding blocks approval (every finding is advice).");
        // The summary escapes literal text, the alias too.
        ReviewSummaryRenderer.PolicyPaths(ReviewPolicyLayering.StampOf(resolved), "\n")!.ShouldStartWith("Risk tier 'tooling' (alias 'cat&#45;d') applied");
        resolved.Values.Single(v => v.Path == "approval.blockAtLeast").Value!.GetValue<string>().ShouldBe("none");
        var stamped = ReviewPolicyLayering.RiskTierOf(ReviewPolicyLayering.StampOf(resolved)).ShouldNotBeNull();
        (stamped.Tier, stamped.NamedAs!.Single(), stamped.Declarations.Single().Alias).ShouldBe(("tooling", "cat-d", "cat-d"));

        // Case does not matter, and the canonical name records no alias.
        (await Resolve(Simulator.Replace("tier: low", "tier: CatD"), SimulatorOnly, instance)).RiskTier!.NamedAs.ShouldBe(["CatD"]);
        var byName = (await Resolve(Simulator.Replace("tier: low", "tier: tooling"), SimulatorOnly, instance)).RiskTier.ShouldNotBeNull();
        (byName.Tier, byName.NamedAs, byName.Sentence().StartsWith("Risk tier 'tooling' applied", StringComparison.Ordinal)).ShouldBe(("tooling", null, true));

        // A layer may define the tier and its aliases too (tiers merge by name across layers).
        var layered = await Resolve(Simulator.Replace("tier: low", "tier: scripts")
            + "\npolicy:\n  riskTiers:\n    tiers:\n      - { name: tooling, aliases: [scripts], rank: 5, policy: { approval: { blockAtLeast: blocker } } }\n",
            SimulatorOnly);
        (layered.RiskTier!.Tier, layered.RiskTier.NamedAs!.Single(), layered.RiskTier.Applied).ShouldBe(("tooling", "scripts", true));
    }

    [Test]
    public async Task An_alias_names_its_tier_as_the_default_and_in_label_and_fact_rules()
    {
        ReviewPolicySettings Instance(string? defaultTier = null) => new()
        {
            Facts = new ReviewFactsSettings { PathPatterns = ["deploy/<env>/"] },
            RiskTiers = new ReviewRiskTierSettings
            {
                Tiers = [Tooling()],
                DefaultTier = defaultTier,
                LabelRules = [new() { Label = "risk:cat-d", Tier = "CatD" }],
                FactRules = [new() { Fact = "env", Value = "sandbox", Tier = "scripts" }],
                SourcesMayLower = true,
            },
        };

        var label = (await Resolve(null, ["Reporting/Service.cs"], Instance(), ["risk:cat-d"])).RiskTier.ShouldNotBeNull();
        (label.Tier, label.DecidedBy, label.NamedAs!.Single(), label.Change).ShouldBe(
            ("tooling", ReviewRiskTierOutcome.ByLabel, "CatD", "lowered from 'standard' by the PR label 'risk:cat-d'"));
        var fact = (await Resolve(null, ["deploy/sandbox/app.yaml"], Instance())).RiskTier.ShouldNotBeNull();
        (fact.Tier, fact.DecidedBy, fact.NamedAs!.Single()).ShouldBe(("tooling", ReviewRiskTierOutcome.ByFact, "scripts"));
        var byDefault = (await Resolve(Simulator, ["Reporting/Service.cs"], Instance("cat-d"))).RiskTier.ShouldNotBeNull();
        (byDefault.Tier, byDefault.IsDefault, byDefault.DefaultTier, byDefault.NamedAs!.Single()).ShouldBe(("tooling", true, "tooling", "cat-d"));
        ReviewRiskTiers.Problems("Review:Policy:RiskTiers", Instance("cat-d").RiskTiers).ShouldBeEmpty();
    }

    [Test]
    public void Two_tiers_sharing_an_alias_or_an_alias_that_is_another_tiers_name_are_configuration_errors()
    {
        ReviewRiskTiers.Problems("Review:Policy:RiskTiers", new ReviewRiskTierSettings
        {
            Tiers =
            [
                new() { Name = "tooling", Rank = 5, Aliases = ["cat-d", "low", "tooling"] },
                new() { Name = "sandbox", Rank = 6, Aliases = ["CAT-D", " "] },
            ],
            Paths = [new() { Match = ["scripts/**"], Tier = "cat-d" }, new() { Match = ["tools/**"], Tier = "cat-e" }],
        }).ShouldBe([
            "Review:Policy:RiskTiers:Tiers:1:Aliases:1 is blank.",
            "Review:Policy:RiskTiers:Tiers: the alias 'low' of the tier 'tooling' is the name of the tier 'low'.",
            "Review:Policy:RiskTiers:Tiers: the tiers 'tooling' and 'sandbox' share the alias 'CAT-D'; an alias names one tier.",
            "Review:Policy:RiskTiers:Paths:1:Tier 'cat-e' is not a defined tier.",
        ]);
        // GitHub #249: none is a valid bar; anything else still names the values.
        ReviewRiskTiers.Problems("Review:Policy:RiskTiers", new ReviewRiskTierSettings { Tiers = [Tooling(), Tooling("never")] })
            .ShouldContain("Review:Policy:RiskTiers:Tiers:1:Policy:Approval:BlockAtLeast 'never' is not nit, minor, major, blocker, none.");
        ReviewRiskTiers.Problems("Review:Policy:RiskTiers", new ReviewRiskTierSettings { Tiers = [Tooling()] }).ShouldBeEmpty();
    }

    [Test]
    public async Task A_severity_guard_caps_a_repo_declared_none_bar_and_moving_to_none_lowers_the_gate()
    {
        // GitHub #249: none ranks above blocker, so a MaxSeverity guard refuses it in a tier a repo declared.
        var guard = new ReviewPolicyGuard { Path = "approval.blockAtLeast", MaxSeverity = "blocker" };
        var instance = new ReviewPolicySettings { Guards = [guard], RiskTiers = new ReviewRiskTierSettings { Tiers = [Tooling()] } };
        var capped = await Resolve(Simulator.Replace("tier: low", "tier: cat-d"), SimulatorOnly, instance);

        (capped.RiskTier!.Tier, capped.RiskTier.Applied, capped.RiskTier.Effect).ShouldBe(("tooling", false, "a guard kept approval.blockAtLeast"));
        capped.Warnings.ShouldContain(w => w.Contains("\"none\" is above the instance maximum severity blocker", StringComparison.Ordinal));
        capped.Values.ShouldNotContain(v => v.Source == ReviewPolicyLayering.RiskTierLayer);

        // A repo policy that sets none lowers the approval gate; an unknown bar is refused with the values it may take.
        ReviewPolicyLayering.Loosened(new JsonObject { ["approval"] = new JsonObject { ["blockAtLeast"] = "blocker" } },
                new JsonObject { ["approval"] = new JsonObject { ["blockAtLeast"] = "none" } })
            .ShouldBe(["lowering the gate approval.blockAtLeast (\"blocker\" -> \"none\")"]);
        var none = await Resolve("policy:\n  approval:\n    blockAtLeast: none\n", SimulatorOnly);
        none.Values.Single(v => v.Path == "approval.blockAtLeast").Value!.GetValue<string>().ShouldBe("none");
        var garbled = await Resolve("policy:\n  approval:\n    blockAtLeast: never\n", SimulatorOnly);
        garbled.Warnings.ShouldContain(w => w.Contains("approval.blockAtLeast 'never' is not nit, minor, major, blocker, none.", StringComparison.Ordinal));
    }

    private static Task<ReviewResolvedPolicy> Resolve(string? yaml, IReadOnlyList<string> changed, ReviewPolicySettings? instance = null,
        IReadOnlyList<string>? labels = null) =>
        new ReviewPolicyResolver(Options.Create(instance ?? new ReviewPolicySettings()), new CodeHostRouter([], Options.Create(new ReviewCodeHostSettings())))
            .ResolveAsync(new ReviewPolicyResolver.Context(ReviewHost.GitHub, Repo, ChangedPaths: changed, RepoFileContent: yaml ?? "", Labels: labels),
                CancellationToken.None);
}
