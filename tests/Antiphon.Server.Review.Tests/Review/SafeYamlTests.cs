using System.Text;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2222: untrusted YAML is scanned before YamlStream.Load. A key that is an alias containing itself overflowed the
/// stack inside Load (the whole server died); alias multipliers and deep nesting are refused by budget.
/// </summary>
[Category("Unit")]
public class SafeYamlTests
{
    private const string SelfAliasKey = "? &x [*x]\n: y\n";

    private const string Header = "workflow: t\nversion: 1\n";

    /// <summary>Nine levels of ten aliases each: 10^9 nodes when expanded, a few hundred bytes of text.</summary>
    private static string Laughs()
    {
        var text = new StringBuilder("l0: &l0 lol\n");
        for (var i = 1; i <= 9; i++)
            text.Append($"l{i}: &l{i} [{string.Join(", ", Enumerable.Repeat($"*l{i - 1}", 10))}]\n");
        return text.ToString();
    }

    [Test]
    [Arguments(101)]
    [Arguments(128)]
    public void C2860_Load_accepts_the_full_depth_budget(int depth)
    {
        var yaml = new string('[', depth) + new string(']', depth);
        var node = SafeYaml.Load(yaml).Documents.Single().RootNode;
        for (var i = 1; i < depth; i++)
            node = ((YamlSequenceNode)node).Children.Single();
        ((YamlSequenceNode)node).Children.ShouldBeEmpty();
    }

    [Test]
    public void C2860_Load_rejects_depth_129_with_the_alias_aware_guard()
    {
        var yaml = new string('[', 128) + "leaf" + new string(']', 128);
        Should.Throw<YamlException>(() => SafeYaml.Load(yaml)).Message.ShouldContain("nests deeper than 128");
    }

    [Test]
    public void C2860_An_alias_cannot_bypass_the_node_budget_by_preceding_its_anchor()
    {
        // The outer sequence plus two copies of [ok] expand to five nodes.
        Should.Throw<YamlException>(() => SafeYaml.Load("[*v, &v [ok]]", maxNodes: 4))
            .Message.ShouldContain("no preceding anchor");
    }

    [Test]
    public void C2860_Backward_aliases_count_toward_stricter_caller_limits()
    {
        const string yaml = "[&v [ok], [*v]]";
        var root = (YamlSequenceNode)SafeYaml.Load(yaml, maxDepth: 4, maxNodes: 6).Documents.Single().RootNode;
        ((YamlScalarNode)root[1][0][0]).Value.ShouldBe("ok");
        Should.Throw<YamlException>(() => SafeYaml.Load(yaml, maxDepth: 3)).Message.ShouldContain("nests deeper than 3");
        Should.Throw<YamlException>(() => SafeYaml.Load(yaml, maxNodes: 5)).Message.ShouldContain("more than 5 nodes");
    }

    [Test]
    public void C2222_A_self_containing_alias_key_is_refused_before_load()
    {
        Should.Throw<YamlException>(() => SafeYaml.Check(SelfAliasKey)).Message.ShouldContain("contains itself");
        Should.Throw<YamlException>(() => SafeYaml.Load("{ ? &m { k: *m } : v }")).Message.ShouldContain("contains itself");
        Should.Throw<YamlException>(() => SafeYaml.Check("root: &r [a, [b, *r]]\n")).Message.ShouldContain("contains itself");
    }

    [Test]
    public void C2222_An_alias_multiplier_is_refused_by_the_node_budget()
    {
        Should.Throw<YamlException>(() => SafeYaml.Check(Laughs())).Message.ShouldContain("more than 1000000 nodes");
    }

    [Test]
    public void C2222_Nesting_deeper_than_the_cap_is_refused_also_through_aliases()
    {
        Should.Throw<YamlException>(() => SafeYaml.Check(new string('[', 200) + new string(']', 200)))
            .Message.ShouldContain("nests deeper than 128");

        // Fifteen anchors, each ten levels around the previous one: 160 levels expanded, 10 in the text.
        var chain = new StringBuilder("a0: &a0 x\n");
        for (var i = 1; i <= 15; i++)
            chain.Append($"a{i}: &a{i} {new string('[', 10)}*a{i - 1}{new string(']', 10)}\n");
        Should.Throw<YamlException>(() => SafeYaml.Check(chain.ToString())).Message.ShouldContain("nests deeper than 128");
    }

    [Test]
    public void C2222_A_values_file_with_a_self_aliasing_key_is_not_simple_and_does_not_crash()
    {
        var rule = new ReviewSimpleChangeRule { Id = "any", Files = ["tenants/**/values.yaml"], AllowedKeys = ["**"] };
        var verdict = ReviewSimpleChange.Evaluate(
            [new ReviewSimpleChange.FileChange("tenants/a/values.yaml", true, "image: { tag: 1.0 }\n", SelfAliasKey)], [rule]);

        verdict.Simple.ShouldBeFalse();
        verdict.Broken.ShouldNotBeNull().ShouldContain("contains itself");
        Should.Throw<YamlException>(() => ReviewSimpleChange.ChangedValues("a: 1\n", SelfAliasKey));
    }

    [Test]
    public void C2222_A_workflow_yaml_with_a_self_aliasing_key_is_a_workflow_yaml_error()
    {
        Should.Throw<WorkflowYamlException>(() => ReviewWorkflowYaml.Parse(Header + SelfAliasKey)).Message.ShouldContain("contains itself");
        Should.Throw<WorkflowYamlException>(() => ReviewWorkflowYaml.Parse(Header + Laughs())).Message.ShouldContain("nodes");

        var overlay = ReviewWorkflowOverlay.Apply(ReviewWorkflowYaml.LoadDefault(), "extends: pr-review\n" + SelfAliasKey);
        overlay.Effective.ShouldBeNull();
        overlay.Conflicts.ShouldHaveSingleItem().ShouldContain("contains itself");
    }

    [Test]
    public void C2222_Ordinary_anchors_and_aliases_still_load()
    {
        const string text = """
            defaults: &defaults { cpu: 100m, memory: 256Mi }
            tag: &tag 7.1.275
            web:
              resources: *defaults
              image: { tag: *tag }
            jobs: [*defaults, *defaults]
            ? [a, b]
            : composite key
            ---
            defaults: &defaults [1, 2]
            again: *defaults
            """;
        SafeYaml.Check(text);
        var stream = SafeYaml.Load(text);
        stream.Documents.Count.ShouldBe(2);
        var web = (YamlMappingNode)((YamlMappingNode)stream.Documents[0].RootNode)["web"];
        ((YamlScalarNode)((YamlMappingNode)web["resources"])["cpu"]).Value.ShouldBe("100m");

        var after = text.Replace("&tag 7.1.275", "&tag 7.1.287");
        ReviewSimpleChange.ChangedValues(text, after).Select(c => c.Path).ShouldBe(["tag", "web.image.tag"]);
    }
}
