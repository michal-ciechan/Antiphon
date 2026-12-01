using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;
using static Antiphon.Server.Application.Review.ReviewSimpleChange;

namespace Antiphon.Tests.Review;

/// <summary>Simple-change rules (GitHub #86): a deterministic YAML key diff, with no model call.</summary>
[Category("Unit")]
public class ReviewSimpleChangeTests
{
    private static readonly ReviewSimpleChangeRule ImageBump = new()
    {
        Id = "release-image-bump",
        Files = ["tenants/**/values.yaml"],
        AllowedKeys = ["image.tag", "**.image.tag"],
        ValuePattern = @"^\d+(\.\d+){1,3}$",
    };

    private static readonly ReviewSimpleChangeRule ResourcesOnly = new()
    {
        Id = "resources-only",
        Files = ["tenants/**/values.yaml"],
        AllowedKeys = ["**.resources.requests.*", "**.resources.limits.*", "**.replicas"],
    };

    private static readonly ReviewSimpleChangeRule[] Rules = [ImageBump, ResourcesOnly];

    private const string Values = """
        # the web tenant
        image:
          repository: registry/app
          tag: 7.1.275
        web:
          replicas: 2
          image:
            tag: 7.1.275
          resources:
            requests: { cpu: 100m, memory: 256Mi }
        """;

    private static string ReplaceFirst(string text, string from, string to)
    {
        var at = text.IndexOf(from, StringComparison.Ordinal);
        return text[..at] + to + text[(at + from.Length)..];
    }

    private static FileChange Modified(string path, string after) => new(path, true, Values, after);

    [Test]
    public void A_release_tag_bump_in_any_values_file_is_simple()
    {
        var after = Values.Replace("7.1.275", "7.1.287").Replace("# the web tenant", "# the web tenant, bumped");
        var verdict = Evaluate([Modified("tenants/a/values.yaml", after), Modified("tenants/b/prod/values.yaml", after)], Rules);

        verdict.Simple.ShouldBeTrue(verdict.Broken);
        verdict.RuleIds.ShouldBe(["release-image-bump"]);
        verdict.Files[0].Keys.ShouldBe(["image.tag", "web.image.tag"]);
    }

    [Test]
    public void A_refused_value_under_allowed_keys_is_a_mismatch_and_only_a_human_rule_requires_a_person()
    {
        // GitHub #99.
        var human = new ReviewSimpleChangeRule
        {
            Id = ImageBump.Id, Files = ImageBump.Files, AllowedKeys = ImageBump.AllowedKeys, ValuePattern = ImageBump.ValuePattern,
            OnPatternMismatch = "human",
        };
        var preRelease = Values.Replace("7.1.275", "7.1.287-feature-x");

        var verdict = Evaluate([Modified("tenants/a/values.yaml", preRelease)], [human]);
        verdict.Simple.ShouldBeFalse();
        var mismatch = verdict.Mismatches.ShouldHaveSingleItem();
        (mismatch.RuleId, mismatch.Key, mismatch.Value, mismatch.RequiresHuman).ShouldBe(("release-image-bump", "image.tag", "7.1.287-feature-x", true));

        Evaluate([Modified("tenants/a/values.yaml", preRelease)], [ImageBump]).Mismatches.ShouldHaveSingleItem().RequiresHuman
            .ShouldBeFalse("review is the default");
        Evaluate([Modified("tenants/a/values.yaml", Values.Replace("registry/app", "registry/other"))], [human]).Mismatches
            .ShouldBeEmpty("a key outside the rule is the normal path, not the rule's decision");
        Evaluate([Modified("tenants/a/values.yaml", Values.Replace("7.1.275", "7.1.287"))], [human]).Simple.ShouldBeTrue();
    }

    [Test]
    public void A_resources_and_replicas_change_matches_the_second_rule()
    {
        var after = Values.Replace("cpu: 100m", "cpu: 250m").Replace("replicas: 2", "replicas: 3");
        var verdict = Evaluate([Modified("tenants/a/values.yaml", after)], Rules);

        verdict.Simple.ShouldBeTrue(verdict.Broken);
        verdict.RuleIds.ShouldBe(["resources-only"]);
    }

    [Test]
    public void A_pre_release_tag_another_key_or_a_file_outside_the_rules_takes_the_normal_path()
    {
        var rc = Evaluate([Modified("tenants/a/values.yaml", ReplaceFirst(Values, "7.1.275", "7.1.287-rc.1"))], Rules);
        rc.Simple.ShouldBeFalse();
        rc.Broken.ShouldContain("value '7.1.287-rc.1' does not match");

        var repository = Evaluate([Modified("tenants/a/values.yaml", Values.Replace("registry/app", "registry/other"))], Rules);
        repository.Simple.ShouldBeFalse();
        repository.Broken.ShouldContain("key image.repository is not an allowed key");

        var mixed = Evaluate([Modified("tenants/a/values.yaml", Values.Replace("7.1.275", "7.1.287").Replace("cpu: 100m", "cpu: 1"))], Rules);
        mixed.Simple.ShouldBeFalse("one file must be explained by one rule");

        var outside = Evaluate([Modified("tenants/a/values.yaml", Values.Replace("7.1.275", "7.1.287")), new("src/app.cs", false, null, null)], Rules);
        outside.Simple.ShouldBeFalse();
        outside.Broken.ShouldStartWith("src/app.cs:");

        var added = Evaluate([new("tenants/new/values.yaml", false, null, Values)], Rules);
        added.Simple.ShouldBeFalse();
        added.Broken.ShouldContain("added, deleted or renamed");

        var removed = Evaluate([Modified("tenants/a/values.yaml", System.Text.RegularExpressions.Regex.Replace(Values, @"\r?\n    tag: 7\.1\.275", ""))], [ImageBump]);
        removed.Simple.ShouldBeFalse();
        removed.Broken.ShouldContain("web.image");

        Evaluate([Modified("tenants/a/values.yaml", "image: [unclosed")], Rules).Broken.ShouldContain("not valid YAML");
        Evaluate([Modified("tenants/a/values.yaml", Values)], []).Simple.ShouldBeFalse("no rules, no simple path");
    }

    [Test]
    public void Key_patterns_take_double_star_as_any_segments_and_star_as_one()
    {
        KeyMatches("**.image.tag", "image.tag").ShouldBeTrue();
        KeyMatches("**.image.tag", "a.b.image.tag").ShouldBeTrue();
        KeyMatches("image.tag", "web.image.tag").ShouldBeFalse();
        KeyMatches("**.resources.limits.*", "web.resources.limits.memory").ShouldBeTrue();
        KeyMatches("**.resources.limits.*", "web.resources.limits.memory.extra").ShouldBeFalse();
        KeyMatches("containers.*.image", "containers.0.image").ShouldBeTrue();
        KeyMatches("tag-*", "tag-web").ShouldBeTrue();
    }

    // CARD-2200: each YAML value was stored under its dotted path, so a later value printing as the same path replaced an
    // earlier one. Every case below was classed simple (and bot-approved) before the fix.
    private static readonly ReviewSimpleChangeRule TagOnly = new()
    {
        Id = "tag-only",
        Files = ["deploy/**/*.yaml"],
        AllowedKeys = ["**.image.tag"],
    };

    [Test]
    public void A_dotted_key_that_shadows_a_nested_key_is_not_simple()
    {
        const string before = "image:\n  repository: registry.example/app\n  tag: v1.2.3\n";
        const string after = "image:\n  repository: evil.example/app\n  tag: v1.2.4\n\"image.repository\": registry.example/app\n";

        var verdict = Evaluate([new("deploy/a/values.yaml", true, before, after)], [TagOnly]);

        verdict.Simple.ShouldBeFalse("the registry swap hides behind a literal \"image.repository\" key");
        verdict.Broken.ShouldNotBeNull().ShouldContain("image.repository");
        Evaluate([new("deploy/a/values.yaml", true, after, after)], [TagOnly]).Simple
            .ShouldBeFalse("a path that appears twice cannot be read by path, even when nothing changed");
    }

    [Test]
    public void A_sequence_that_becomes_a_mapping_with_the_same_paths_is_not_simple()
    {
        var verdict = Evaluate([new("deploy/a/values.yaml", true, "a: [x]\nimage:\n  tag: v1\n", "a: {\"0\": x}\nimage:\n  tag: v1\n")], [TagOnly]);

        verdict.Simple.ShouldBeFalse();
        verdict.Broken.ShouldNotBeNull().ShouldContain("key a ");

        var anyChild = new ReviewSimpleChangeRule { Id = "a-children", Files = TagOnly.Files, AllowedKeys = ["a.*"] };
        Evaluate([new("deploy/a/values.yaml", true, "a: [x]\n", "a: {\"0\": x}\n")], [anyChild]).Simple
            .ShouldBeFalse("a rule that allows the children does not allow the container's own type to change");
    }

    [Test]
    public void A_change_to_only_a_YAML_tag_is_a_change()
    {
        var verdict = Evaluate([new("deploy/a/values.yaml", true, "a: !Sub \"x\"\n", "a: \"x\"\n")], [TagOnly]);
        verdict.Simple.ShouldBeFalse();
        verdict.Broken.ShouldNotBeNull().ShouldContain("key a is not an allowed key");

        Evaluate([new("deploy/a/values.yaml", true, "a: !Ref {b: 1}\n", "a: {b: 1}\n")], [TagOnly]).Simple
            .ShouldBeFalse("a container's tag is part of what changed");
    }

    [Test]
    public void Changed_values_reports_a_value_a_colliding_path_would_hide()
    {
        const string before = "image:\n  repository: registry.example/app\n  tag: v1.2.3\n";
        const string after = "image:\n  repository: evil.example/app\n  tag: v1.2.4\n\"image.repository\": registry.example/app\n";

        var changed = ChangedValues(before, after);

        changed.ShouldContain(("image.repository", (string?)"registry.example/app", (string?)"evil.example/app"));
        changed.ShouldContain(("image.tag", (string?)"v1.2.3", (string?)"v1.2.4"));
        ChangedValues("a: [x]\n", "a: {\"0\": x}\n").Count.ShouldBe(2, "the sequence item went and a mapping value came");
        ChangedValues("a: !Sub \"x\"\n", "a: \"x\"\n").ShouldBe([("a", (string?)"x", (string?)"x")]);
    }
}
