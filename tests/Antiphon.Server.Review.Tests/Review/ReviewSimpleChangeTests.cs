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
        text = text.ReplaceLineEndings("\n");
        from = from.ReplaceLineEndings("\n");
        to = to.ReplaceLineEndings("\n");

        var at = text.IndexOf(from, StringComparison.Ordinal);
        at.ShouldBeGreaterThanOrEqualTo(0, $"YAML fixture is missing the replacement snippet '{from}'.");
        return text[..at] + to + text[(at + from.Length)..];
    }

    private static FileChange Modified(string path, string after) => new(path, true, Values, after);

    [Test]
    public void ReplaceFirst_matches_an_LF_snippet_in_CRLF_text()
    {
        const string text = "tag: old\r\ntag: old\r\n";

        ReplaceFirst(text, "tag: old\n", "tag: new\r\n").ShouldBe("tag: new\ntag: old\n");
    }

    [Test]
    public void A_release_tag_bump_in_any_values_file_is_simple()
    {
        // A comment edit beside the bump is no longer simple (GitHub #141): see the raw-text tests below.
        var after = Values.Replace("7.1.275", "7.1.287");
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

    [Test]
    public void An_invalid_or_slow_value_pattern_takes_the_normal_path_with_a_reason()
    {
        // CARD-2200 item 2: a bad ValuePattern used to throw out of the step and fail every PR of the repo.
        var invalid = new ReviewSimpleChangeRule { Id = "bad-pattern", Files = ImageBump.Files, AllowedKeys = ImageBump.AllowedKeys, ValuePattern = @"^(\d+" };
        var bump = Modified("tenants/a/values.yaml", Values.Replace("7.1.275", "7.1.287"));

        var verdict = Evaluate([bump], [invalid]);
        verdict.Simple.ShouldBeFalse();
        verdict.Broken.ShouldNotBeNull().ShouldContain("ValuePattern");
        Evaluate([bump], [invalid, ImageBump]).Simple.ShouldBeTrue("a later rule can still explain the file");

        var slow = new ReviewSimpleChangeRule { Id = "slow-pattern", Files = ImageBump.Files, AllowedKeys = ImageBump.AllowedKeys, ValuePattern = "^(a+)+$" };
        var timedOut = Evaluate([Modified("tenants/a/values.yaml", Values.Replace("7.1.275", new string('a', 40) + "!"))], [slow]);
        timedOut.Simple.ShouldBeFalse();
        timedOut.Broken.ShouldNotBeNull().ShouldContain("timed out");
    }

    [Test]
    public void A_removed_allowed_key_never_matches_the_value_pattern()
    {
        // Only image.tag goes; image.repository stays, so the removal is of an allowed key and reaches the pattern check.
        var after = new System.Text.RegularExpressions.Regex(@"^  tag: 7\.1\.275\r?\n", System.Text.RegularExpressions.RegexOptions.Multiline).Replace(Values, "", 1);

        var verdict = Evaluate([Modified("tenants/a/values.yaml", after)], [ImageBump]);

        verdict.Simple.ShouldBeFalse();
        verdict.Broken.ShouldNotBeNull().ShouldContain("key image.tag was removed");
    }

    [Test]
    public void Each_document_of_a_multi_document_file_is_compared_with_its_own_counterpart()
    {
        const string before = "replicas: 2\n---\nimage:\n  tag: 1.0.0\n";

        var bump = Evaluate([Modified("tenants/a/values.yaml", "replicas: 2\n---\nimage:\n  tag: 1.0.1\n") with { Before = before }], Rules);
        bump.Simple.ShouldBeTrue(bump.Broken);
        bump.Files.ShouldHaveSingleItem().Keys.ShouldBe(["image.tag"]);

        var swapped = Evaluate([Modified("tenants/a/values.yaml", "image:\n  tag: 1.0.0\n---\nreplicas: 2\n") with { Before = before }], [ImageBump]);
        swapped.Simple.ShouldBeFalse("a value that moves to another document is a change");
    }

    [Test]
    public void A_file_the_first_rule_refuses_by_pattern_is_simple_when_a_second_rule_explains_it()
    {
        // GitHub #99: the first rule's mismatch is discarded once another rule explains the file.
        var anyTag = new ReviewSimpleChangeRule { Id = "any-tag", Files = ImageBump.Files, AllowedKeys = ["**.image.tag"] };
        var human = new ReviewSimpleChangeRule
        {
            Id = ImageBump.Id, Files = ImageBump.Files, AllowedKeys = ImageBump.AllowedKeys, ValuePattern = ImageBump.ValuePattern,
            OnPatternMismatch = "human",
        };

        var verdict = Evaluate([Modified("tenants/a/values.yaml", Values.Replace("7.1.275", "7.1.287-rc.1"))], [human, anyTag]);

        verdict.Simple.ShouldBeTrue(verdict.Broken);
        verdict.RuleIds.ShouldBe(["any-tag"]);
        verdict.Mismatches.ShouldBeEmpty();
    }

    [Test]
    public void A_mismatch_in_one_file_is_recorded_when_another_file_breaks_the_rules()
    {
        // GitHub #99: every file is read, so file B's refused value still needs a person even though file A broke first.
        var human = new ReviewSimpleChangeRule
        {
            Id = ImageBump.Id, Files = ImageBump.Files, AllowedKeys = ImageBump.AllowedKeys, ValuePattern = ImageBump.ValuePattern,
            OnPatternMismatch = "human",
        };

        var verdict = Evaluate(
        [
            Modified("tenants/a/values.yaml", Values.Replace("registry/app", "registry/other")),
            Modified("tenants/b/values.yaml", Values.Replace("7.1.275", "7.1.287-feature-x")),
        ], [human]);

        verdict.Simple.ShouldBeFalse();
        verdict.Broken.ShouldNotBeNull().ShouldStartWith("tenants/a/values.yaml:");
        var mismatch = verdict.Mismatches.ShouldHaveSingleItem();
        (mismatch.Path, mismatch.RequiresHuman).ShouldBe(("tenants/b/values.yaml", true));
    }

    /// <summary>
    /// GitHub #86 (engine finding R1-F1): the depth and node caps are the only guard against a PR author crashing the
    /// server with an alias that contains itself or a file nested past the walk. Each such file is not simple, with a
    /// reason, in both the verdict and <see cref="ChangedValues"/>; without the caps this test overflows the stack.
    /// </summary>
    [Test]
    [Arguments("cycle", "an alias that contains itself")]
    [Arguments("deep", "nests deeper than 64 levels, or an alias contains itself")]
    [Arguments("laughs", "more than 20000 nodes")]
    public void A_self_containing_alias_or_an_over_deep_or_over_large_file_is_not_simple_and_has_a_reason(string shape, string reason)
    {
        var extra = shape switch
        {
            "cycle" => "loop: &x [1, *x]\n",
            "deep" => "deep: " + new string('[', 65) + new string(']', 65) + "\n",
            _ => "a: &a [x, x, x, x, x, x, x, x, x, x]\n"
                + "b: &b [*a, *a, *a, *a, *a, *a, *a, *a, *a, *a]\n"
                + "c: &c [*b, *b, *b, *b, *b, *b, *b, *b, *b, *b]\n"
                + "d: &d [*c, *c, *c, *c, *c, *c, *c, *c, *c, *c]\n"
                + "e: [*d, *d, *d, *d, *d, *d, *d, *d, *d, *d]\n",
        };
        var after = Values.Replace("7.1.275", "7.1.287") + "\n" + extra;

        var verdict = Evaluate([Modified("tenants/a/values.yaml", after)], Rules);

        verdict.Simple.ShouldBeFalse();
        verdict.Broken.ShouldNotBeNull().ShouldContain("not valid YAML");
        verdict.Broken.ShouldContain(reason);
        Should.Throw<YamlDotNet.Core.YamlException>(() => ChangedValues(Values, after)).Message.ShouldContain(reason);
    }

    [Test]
    public void A_renamed_file_is_never_simple()
    {
        var verdict = Evaluate([new("tenants/b/values.yaml", false, Values, Values.Replace("7.1.275", "7.1.287"))], Rules);

        verdict.Simple.ShouldBeFalse();
        verdict.Broken.ShouldNotBeNull().ShouldContain("added, deleted or renamed");
    }

    private static ReviewSimpleChangeRule WithMismatch(string onMismatch, string pattern) => new()
    {
        Id = ImageBump.Id, Files = ImageBump.Files, AllowedKeys = ImageBump.AllowedKeys, ValuePattern = pattern,
        OnPatternMismatch = onMismatch,
    };

    [Test]
    [Arguments("human", true)]
    [Arguments("review", false)]
    public void A_removed_allowed_value_is_a_mismatch_that_a_human_rule_sends_to_a_person(string onMismatch, bool requiresHuman)
    {
        // CARD-2214 (GitHub #99): deleting image.tag leaves no release tag, so a human rule must not let it fail open.
        var removed = ReplaceFirst(Values, "  tag: 7.1.275\n", "");

        var verdict = Evaluate([Modified("tenants/a/values.yaml", removed)], [WithMismatch(onMismatch, ImageBump.ValuePattern!)]);

        verdict.Simple.ShouldBeFalse();
        verdict.Broken.ShouldNotBeNull().ShouldContain("key image.tag was removed");
        var mismatch = verdict.Mismatches.ShouldHaveSingleItem();
        (mismatch.Key, mismatch.RequiresHuman).ShouldBe(("image.tag", requiresHuman));
        mismatch.Reason.ShouldBe($"simple-change release-image-bump: the value of image.tag in tenants/a/values.yaml was removed");
    }

    [Test]
    [Arguments("human", true)]
    [Arguments("review", false)]
    public void A_pattern_timeout_on_the_PR_value_is_a_mismatch_that_a_human_rule_sends_to_a_person(string onMismatch, bool requiresHuman)
    {
        // CARD-2214 (GitHub #99): the value comes from the PR author, so a pattern that times out on it must not fail open.
        const string slow = @"^(\d+|\d+\.?)+$";
        var after = ReplaceFirst(Values, "tag: 7.1.275", "tag: " + new string('1', 40) + "x");

        var verdict = Evaluate([Modified("tenants/a/values.yaml", after)], [WithMismatch(onMismatch, slow)]);

        verdict.Simple.ShouldBeFalse();
        verdict.Broken.ShouldNotBeNull().ShouldContain("timed out on the value of image.tag");
        var mismatch = verdict.Mismatches.ShouldHaveSingleItem();
        (mismatch.Key, mismatch.RequiresHuman).ShouldBe(("image.tag", requiresHuman));
        mismatch.Reason.ShouldBe($"simple-change release-image-bump: pattern {slow} timed out on the value of image.tag in tenants/a/values.yaml");
    }

    [Test]
    [Arguments("human", true)]
    [Arguments("review", false)]
    public void An_invalid_pattern_is_a_mismatch_that_a_human_rule_sends_to_a_person(string onMismatch, bool requiresHuman)
    {
        // CARD-2214 (GitHub #99): an operator's broken pattern is never silently downgraded under a human rule.
        const string invalid = @"^(\d+";

        var verdict = Evaluate([Modified("tenants/a/values.yaml", ReplaceFirst(Values, "7.1.275", "7.1.287"))], [WithMismatch(onMismatch, invalid)]);

        verdict.Simple.ShouldBeFalse();
        verdict.Broken.ShouldNotBeNull().ShouldContain("is not a valid regular expression");
        var mismatch = verdict.Mismatches.ShouldHaveSingleItem();
        (mismatch.Key, mismatch.RequiresHuman).ShouldBe(("image.tag", requiresHuman));
        mismatch.Reason.ShouldBe($"simple-change release-image-bump: pattern {invalid} is invalid, so the value of image.tag in tenants/a/values.yaml was not checked");
    }

    // GitHub #141: only the parsed YAML was compared, so a whole-file LF to CRLF rewrite (or a whitespace, comment or reorder
    // edit) beside one allowed bump was classed simple and bot-approved. The fixtures spell out their line endings, so they
    // do not depend on the checkout's.
    private const string LfFile = "image:\n  repository: registry/app\n  tag: 7.1.275\n";

    private static readonly ReviewSimpleChangeRule AnyTag = new() { Id = "any-tag", Files = ImageBump.Files, AllowedKeys = ["**.image.tag"] };

    [Test]
    [Arguments("lf-to-crlf")]
    [Arguments("crlf-to-lf")]
    [Arguments("lf-to-mixed")]
    public void A_line_ending_rewrite_beside_an_allowed_bump_is_not_simple_and_names_the_line_endings(string flip)
    {
        var (before, after, reason) = flip switch
        {
            "lf-to-crlf" => (LfFile, "image:\r\n  repository: registry/app\r\n  tag: 7.1.287\r\n",
                "line endings changed LF -> CRLF; raw diff changes 3 lines but only 1 allowed key changed (head line 1 is not a line of a changed key)"),
            "crlf-to-lf" => ("image:\r\n  repository: registry/app\r\n  tag: 7.1.275\r\n", "image:\n  repository: registry/app\n  tag: 7.1.287\n",
                "line endings changed CRLF -> LF; raw diff changes 3 lines but only 1 allowed key changed (head line 1 is not a line of a changed key)"),
            _ => (LfFile, "image:\r\n  repository: registry/app\n  tag: 7.1.287\n",
                "line endings changed LF -> mixed (1 CRLF, 2 LF); raw diff changes 2 lines but only 1 allowed key changed (head line 1 is not a line of a changed key)"),
        };

        var verdict = Evaluate([new("tenants/a/values.yaml", true, before, after)], [ImageBump]);

        verdict.Simple.ShouldBeFalse();
        verdict.Broken.ShouldBe($"tenants/a/values.yaml: release-image-bump: {reason}");
    }

    [Test]
    [Arguments("trailing-whitespace", "# web\nimage:  \n  repository: registry/app\n  tag: 7.1.287\n", "raw diff changes 2 lines but only 1 allowed key changed (head line 2 is not")]
    [Arguments("comment", "# web, bumped\nimage:\n  repository: registry/app\n  tag: 7.1.287\n", "raw diff changes 2 lines but only 1 allowed key changed (head line 1 is not")]
    [Arguments("blank-line", "# web\n\nimage:\n  repository: registry/app\n  tag: 7.1.287\n", "raw diff changes 2 lines but only 1 allowed key changed (head line 2 is not")]
    [Arguments("reorder", "# web\nimage:\n  tag: 7.1.287\n  repository: registry/app\n", "raw diff changes 1 line but only 1 allowed key changed (head line 3 is not")]
    public void A_formatting_or_comment_edit_beside_an_allowed_bump_is_not_simple(string edit, string after, string reason)
    {
        const string before = "# web\nimage:\n  repository: registry/app\n  tag: 7.1.275\n";

        var verdict = Evaluate([new("tenants/a/values.yaml", true, before, after)], [ImageBump]);

        verdict.Simple.ShouldBeFalse(edit);
        verdict.Broken.ShouldNotBeNull().ShouldContain(reason);
        verdict.Broken.ShouldNotContain("line endings");
    }

    [Test]
    [Arguments("\n")]
    [Arguments("\r\n")]
    public void A_pure_tag_bump_stays_simple_with_either_line_ending(string eol)
    {
        string File(string tag) => string.Join(eol, "# the web tenant", "image:", "  repository: registry/app", $"  tag: {tag}  # pinned",
            "web:", "  replicas: 2", "  image:", $"    tag: {tag}", "");

        var verdict = Evaluate([new("tenants/a/values.yaml", true, File("7.1.275"), File("7.1.287"))], Rules);

        verdict.Simple.ShouldBeTrue(verdict.Broken);
        verdict.RuleIds.ShouldBe(["release-image-bump"]);
        verdict.Files.ShouldHaveSingleItem().Keys.ShouldBe(["image.tag", "web.image.tag"]);
    }

    [Test]
    public void AllowFormattingChanges_keeps_the_parsed_only_comparison()
    {
        var lenient = new ReviewSimpleChangeRule
        {
            Id = ImageBump.Id, Files = ImageBump.Files, AllowedKeys = ImageBump.AllowedKeys, ValuePattern = ImageBump.ValuePattern,
            AllowFormattingChanges = true,
        };
        const string crlfBump = "image:\r\n  repository: registry/app\r\n  tag: 7.1.287\r\n";
        const string commentBump = "# bumped\nimage:\n  repository: registry/app\n  tag: 7.1.287   \n";

        var flip = Evaluate([new("tenants/a/values.yaml", true, LfFile, crlfBump)], [lenient]);
        flip.Simple.ShouldBeTrue(flip.Broken);
        flip.Files.ShouldHaveSingleItem().Keys.ShouldBe(["image.tag"]);
        Evaluate([new("tenants/a/values.yaml", true, LfFile, commentBump)], [lenient]).Simple.ShouldBeTrue();

        new ReviewSimpleChangeRule().AllowFormattingChanges.ShouldBeFalse("the raw-text check is the default");
        Evaluate([new("tenants/a/values.yaml", true, LfFile, crlfBump)], [ImageBump]).Simple.ShouldBeFalse();
        Evaluate([new("tenants/a/values.yaml", true, LfFile, crlfBump)], [ImageBump, lenient]).RuleIds
            .ShouldBe(["release-image-bump"], "a later lenient rule can still explain the file");
    }

    [Test]
    public void A_block_scalar_owns_its_own_lines_but_not_the_next_key()
    {
        const string before = "image:\n  tag: |\n    1.0.0\n    notes\n  repository: r\n";

        var longer = Evaluate([new("tenants/a/values.yaml", true, before, "image:\n  tag: |\n    1.0.1\n    notes\n    more\n  repository: r\n")], [AnyTag]);
        longer.Simple.ShouldBeTrue(longer.Broken);

        var touched = Evaluate([new("tenants/a/values.yaml", true, before, "image:\n  tag: |\n    1.0.1\n    notes\n  repository: r  \n")], [AnyTag]);
        touched.Simple.ShouldBeFalse("the line after the block scalar is not the tag's");
        touched.Broken.ShouldNotBeNull().ShouldContain("head line 5 is not a line of a changed key");
    }

    [Test]
    public void An_added_allowed_key_is_simple_only_when_no_parent_line_is_added()
    {
        const string before = "image:\n  repository: r\n";

        var added = Evaluate([new("tenants/a/values.yaml", true, before, "image:\n  repository: r\n  tag: 1.0.0\n")], [AnyTag]);
        added.Simple.ShouldBeTrue(added.Broken);

        var withParents = Evaluate([new("tenants/a/values.yaml", true, before, "image:\n  repository: r\nweb:\n  image:\n    tag: 1.0.0\n")], [AnyTag]);
        withParents.Simple.ShouldBeFalse("the new web: and image: lines are parent lines, not the tag's own line");
        withParents.Broken.ShouldNotBeNull().ShouldContain("head line 3 is not a line of a changed key");
    }
}
