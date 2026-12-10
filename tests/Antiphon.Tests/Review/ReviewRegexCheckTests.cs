using System.Text;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Abf;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>CARD-2280: one <c>kind: regex</c> check over the raw added lines of a diff.</summary>
[Category("Unit")]
public class ReviewRegexCheckTests
{
    // An ordinary string, so \r is a CR. A raw string would keep the backslash.
    private const string CrDiff =
        "diff --git a/src/values.yaml b/src/values.yaml\n" +
        "--- a/src/values.yaml\n" +
        "+++ b/src/values.yaml\n" +
        "@@ -1,2 +1,3 @@\n" +
        " line: one\n" +
        "+image: tag\r\n" +
        "+ok: true\n";

    [Test]
    public void cr_at_end_of_an_added_line_is_one_finding_on_that_line()
    {
        var check = new ReviewCheck(
            "no-cr",
            "No CR on added lines",
            "general",
            ReviewSeverity.Minor,
            [],
            "active",
            false,
            ReviewCheckTriggers.None,
            [],
            [],
            "hash",
            "memory")
        {
            Kind = ReviewCheck.RegexKind,
            Pattern = "\\r$",
        };

        var output = ReviewRegexChecks.Evaluate(CrDiff, [check]);

        var finding = output.Findings.ShouldHaveSingleItem();
        finding.File.ShouldBe("src/values.yaml");
        finding.Line.ShouldBe(2);
        finding.Check.ShouldBe("no-cr");
        finding.Severity.ShouldBe("minor");
        finding.Confidence.ShouldBe(1);
    }

    [Test]
    public void lf_added_line_is_not_a_finding()
    {
        var output = ReviewRegexChecks.Evaluate(CrDiff.Replace("\r", "", StringComparison.Ordinal), [CrCheck()]);

        output.Findings.ShouldBeEmpty();
    }

    [Test]
    public void removed_and_context_lines_are_not_scanned()
    {
        var diff =
            "diff --git a/src/values.yaml b/src/values.yaml\n" +
            "--- a/src/values.yaml\n" +
            "+++ b/src/values.yaml\n" +
            "@@ -1,3 +1,3 @@\n" +
            " line: one\r\n" +
            "-image: old\r\n" +
            "+image: tag\n" +
            " ok: true\r\n" +
            "\\ No newline at end of file\r\n";

        ReviewRegexChecks.Evaluate(diff, [CrCheck()]).Findings.ShouldBeEmpty();
    }

    [Test]
    public void crlf_separators_do_not_count_as_a_file_cr()
    {
        var diff = CrDiff.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);

        ReviewRegexChecks.Evaluate(diff, [CrCheck()]).Findings.ShouldBeEmpty();
    }

    [Test]
    public void file_cr_still_matches_when_the_diff_separators_are_crlf()
    {
        var output = ReviewRegexChecks.Evaluate(CrDiff.Replace("\n", "\r\n", StringComparison.Ordinal), [CrCheck()]);

        var finding = output.Findings.ShouldHaveSingleItem();
        finding.File.ShouldBe("src/values.yaml");
        finding.Line.ShouldBe(2);
    }

    [Test]
    public void first_matching_added_line_is_the_anchor_and_the_body_counts_the_rest()
    {
        var diff =
            "diff --git a/src/values.yaml b/src/values.yaml\n" +
            "--- a/src/values.yaml\n" +
            "+++ b/src/values.yaml\n" +
            "@@ -0,0 +4,2 @@\n" +
            "+image: one\r\n" +
            "+image: two\r\n";
        var output = ReviewRegexChecks.Evaluate(diff, [CrCheck(sections: [new ReviewCheckSection("humans", "Why", "because a file CR")])]);

        var finding = output.Findings.ShouldHaveSingleItem();
        finding.Line.ShouldBe(4);
        finding.Anchor.ShouldBe("image: one");
        finding.Body.ShouldContain("2 added lines");
        finding.Body.ShouldContain("because a file CR");
        output.Summary.ShouldContain("1 regex findings");
    }

    [Test]
    public void glob_limits_which_files_are_scanned()
    {
        var diff = FileDiff("src/Program.cs", "+image: tag\r\n") + FileDiff("src/values.yaml", "+image: tag\r\n");
        var globbed = ReviewRegexChecks.Evaluate(diff, [CrCheck(triggers: new(["**/*.yaml"], [], [], []))]);

        globbed.Findings.ShouldHaveSingleItem().File.ShouldBe("src/values.yaml");

        var language = ReviewRegexChecks.Evaluate(diff, [CrCheck(triggers: new([], ["yaml"], [], []))]);
        language.Findings.ShouldHaveSingleItem().File.ShouldBe("src/values.yaml");
    }

    [Test]
    public void symbol_trigger_matches_only_the_file_whose_added_lines_contain_it()
    {
        var diff = FileDiff("src/a.yaml", "+image: tag\r\n") + FileDiff("src/b.yaml", "+other: tag\r\n");

        var finding = ReviewRegexChecks.Evaluate(diff, [CrCheck(triggers: new([], [], [], ["image:"]))]).Findings.ShouldHaveSingleItem();

        finding.File.ShouldBe("src/a.yaml");
    }

    [Test]
    public async Task kind_regex_stores_the_pattern()
    {
        var parsed = ReviewCheckParser.Parse(RegexFile, "checks/no-cr.md");

        parsed.Errors.ShouldBeEmpty();
        parsed.Warnings.ShouldNotContain(w => w.Contains("no '# @model:' section"));
        var check = parsed.Check.ShouldNotBeNull();
        check.Kind.ShouldBe(ReviewCheck.RegexKind);
        check.Pattern.ShouldBe("\\r$");
        var compiled = check.CompiledPattern.ShouldNotBeNull();
        compiled.IsMatch("x\r").ShouldBeTrue();
        compiled.Options.HasFlag(RegexOptions.NonBacktracking).ShouldBeTrue();
        compiled.MatchTimeout.ShouldBe(TimeSpan.FromMilliseconds(100));
        ReviewCheckParser.Parse(RegexFile.Replace("pattern: '\\r$'", "pattern: 'x$'", StringComparison.Ordinal), "checks/no-cr.md")
            .Check!.PromptHash.ShouldNotBe(check.PromptHash);
        ReviewCheckParser.Parse(RegexFile.Replace("A file CR stays.", "Other text.", StringComparison.Ordinal), "checks/no-cr.md")
            .Check!.PromptHash.ShouldBe(check.PromptHash);

        var nested = ReviewRegexChecks.Compile("(a+)+b");
        ReviewRegexChecks.Evaluate(FileDiff("src/a.txt", "+" + new string('a', 32) + "\n"), [CrCheck(id: "nested", pattern: "(a+)+b", compiled: nested)])
            .Findings.ShouldBeEmpty();

        const string orgSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string teamSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        var org = new ReviewBundle(ReviewLayerKinds.Org, "org", ReviewHost.GitHub, "acme/review-config", "org", orgSha, true, null,
            new Dictionary<string, string> { ["checks/no-cr.md"] = RegexFile }, []);
        var team = new ReviewBundle(ReviewLayerKinds.Team, "acme/payments", ReviewHost.GitHub, "acme/review-config", "team", teamSha, true, null,
            new Dictionary<string, string> { ["prompts/no-cr.patch.md"] = "---\npatches: check:no-cr\n---\n@append why-this-check-exists\nStill a file CR.\n" }, []);
        var catalogue = new ReviewCheckCatalogue(Options.Create(new ReviewSettings()), NullLogger<ReviewCheckCatalogue>.Instance);
        var binding = new CodeHostBinding(new ScriptedCodeHost(), new CodeHostTarget("github", ReviewHost.GitHub, "acme/widgets", 7));
        var set = await catalogue.LoadAsync(binding, orgSha, CancellationToken.None, bundles: [org, team]);

        var patched = set.Checks.Single(c => c.Id == "no-cr");
        patched.PatchedBy.ShouldNotBeNull().ShouldContain(p => p.Contains("prompt patched"));
        patched.HumansWhy.ShouldContain("Still a file CR.");
        patched.Kind.ShouldBe(ReviewCheck.RegexKind);
        patched.Pattern.ShouldBe("\\r$");
        patched.CompiledPattern.ShouldNotBeNull().IsMatch("x\r").ShouldBeTrue();

        var upper = ReviewCheckParser.Parse(RegexFile.Replace("kind: regex", "kind: REGEX", StringComparison.Ordinal), "checks/no-cr.md");
        upper.Errors.ShouldBeEmpty();
        upper.Check!.Kind.ShouldBe(ReviewCheck.RegexKind);
    }

    [Test]
    public void invalid_pattern_is_refused_at_parse()
    {
        var parsed = ReviewCheckParser.Parse(BadPattern, "checks/no-cr.md");

        parsed.Check.ShouldBeNull();
        parsed.Errors.ShouldContain(e => e.Contains("checks/no-cr.md") && e.Contains("not usable"));

        var root = Path.Combine(Path.GetTempPath(), "antiphon-regex-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "no-cr.md"), BadPattern);
            var catalogue = new ReviewCheckCatalogue(
                Options.Create(new ReviewSettings { InstanceChecksPath = root, IncludeSeeds = false }),
                NullLogger<ReviewCheckCatalogue>.Instance);

            var set = catalogue.LoadLocal();

            set.Checks.Any(c => c.Id == "no-cr").ShouldBeFalse();
            set.Problems.ShouldContain(p => p.Contains("instance:no-cr.md") && p.Contains("not usable"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void pattern_over_1024_characters_is_refused()
    {
        ReviewCheckParser.Parse(Front("kind: regex", "pattern:"), "checks/no-cr.md").Check.ShouldBeNull();
        ReviewCheckParser.Parse(Front("kind: regex", "pattern: ''"), "checks/no-cr.md").Check.ShouldBeNull();
        ReviewCheckParser.Parse(Front("kind: regex", "pattern: '   '"), "checks/no-cr.md").Check.ShouldBeNull();
        var over = ReviewCheckParser.Parse(Front("kind: regex", "pattern: '" + new string('a', 1025) + "'"), "checks/no-cr.md");

        over.Check.ShouldBeNull();
        over.Errors.ShouldContain(e => e.Contains("1024"));
        ReviewCheckParser.Parse(Front("kind: regex", "pattern: '" + new string('a', 1024) + "'"), "checks/no-cr.md").Errors.ShouldBeEmpty();
    }

    [Test]
    public void tag_only_triggers_are_refused()
    {
        var parsed = ReviewCheckParser.Parse(Front("kind: regex", "pattern: '\\r$'\ntriggers: { tags: [security] }"), "checks/no-cr.md");

        parsed.Check.ShouldBeNull();
        parsed.Errors.ShouldContain(e => e.Contains("cannot be scoped by tags alone"));

        ReviewRegexChecks.Evaluate(CrDiff, [CrCheck(triggers: new([], [], ["security"], []))]).Findings.ShouldBeEmpty();
        var alongside = ReviewCheckParser.Parse(
            Front("kind: regex", "pattern: '\\r$'\ntriggers: { tags: [security], globs: [\"**/*.yaml\"] }"), "checks/no-cr.md");
        alongside.Errors.ShouldBeEmpty();
        alongside.Warnings.ShouldContain(w => w.Contains("tags do not scope"));
    }

    [Test]
    public void model_with_kind_regex_is_refused()
    {
        var combined = ReviewCheckParser.Parse(Front("kind: regex", "pattern: '\\r$'\nmodel: { tier: cheap }"), "checks/no-cr.md");

        combined.Check.ShouldBeNull();
        combined.Errors.ShouldContain(e => e.Contains("cannot be combined with kind: regex"));

        var onModel = ReviewCheckParser.Parse(Front("", "pattern: '\\r$'") + "# @model: Selector\nDoes it?\n", "checks/model.md");
        onModel.Check.ShouldBeNull();
        onModel.Errors.ShouldContain(e => e.Contains("only valid when kind is regex"));

        var unknown = ReviewCheckParser.Parse(Front("kind: glob", "pattern: 'a'"), "checks/no-cr.md");
        unknown.Check.ShouldBeNull();
        unknown.Errors.ShouldContain(e => e.Contains("model") && e.Contains("regex"));
    }

    [Test]
    public void absent_kind_stays_a_model_check()
    {
        const string modelCheck = """
            ---
            id: CHK-0142
            title: Lock released before async save completes
            severity: major
            status: active
            ---
            # @model: Selector
            Does the change release a lock around an async save?
            # @humans: Why this check exists
            Short text for the review UI.
            """;

        var result = ReviewCheckParser.Parse(modelCheck, "checks/concurrency/CHK-0142.md", "concurrency");

        result.Errors.ShouldBeEmpty();
        var check = result.Check.ShouldNotBeNull();
        check.Kind.ShouldBe(ReviewCheck.ModelKind);
        check.Pattern.ShouldBeNull();
        check.PromptHash.ShouldBe(ReviewCheckParser.PromptHash(check.Sections));
    }

    [Test]
    public void shadow_status_is_not_evaluated()
    {
        var output = ReviewRegexChecks.Evaluate(CrDiff,
        [
            CrCheck(status: "shadow"),
            CrCheck(status: "candidate"),
            CrCheck(status: "retired"),
            CrCheck(status: "disabled"),
            new ReviewCheck("model-one", "Model", "general", ReviewSeverity.Minor, [], "active", false, ReviewCheckTriggers.None, [], [], "hash", "memory"),
        ]);

        output.Findings.ShouldBeEmpty();
        output.Summary.ShouldContain("4 regex checks not active were not evaluated");
    }

    [Test]
    public void line_over_8192_characters_is_not_matched()
    {
        var overLong = ReviewRegexChecks.Evaluate(FileDiff("src/values.yaml", "+" + new string('a', 8193) + "\r\n"), [CrCheck()]);
        overLong.Findings.ShouldBeEmpty();
        overLong.Summary.ShouldContain("8192");
        var countedOnce = ReviewRegexChecks.Evaluate(FileDiff("src/values.yaml", "+" + new string('a', 8193) + "\r\n"), [CrCheck(), CrCheck(id: "also")]);
        countedOnce.Summary.ShouldContain("1 added lines over 8192 characters were not matched");
        var exact = new string('a', 8191) + "\r";
        exact.Length.ShouldBe(ReviewRegexChecks.AddedLineMaxChars);
        ReviewRegexChecks.Evaluate(FileDiff("src/values.yaml", "+" + exact + "\n"), [CrCheck()]).Findings.ShouldHaveSingleItem();

        var files = new StringBuilder();
        for (var i = 1; i <= 301; i++)
            files.Append(FileDiff($"f{i:000}.yaml", i == 301 ? "+image: tag\r\n" : "+ok: true\n"));
        var overFiles = ReviewRegexChecks.Evaluate(files.ToString(), [CrCheck()]);
        overFiles.Findings.ShouldBeEmpty();
        overFiles.Summary.ShouldContain("300");

        var lines = new StringBuilder();
        lines.Append("diff --git a/src/values.yaml b/src/values.yaml\n--- a/src/values.yaml\n+++ b/src/values.yaml\n@@ -0,0 +1,2001 @@\n");
        for (var i = 0; i < 2000; i++)
            lines.Append("+ok: true\n");
        lines.Append("+image: tag\r\n");
        var overLines = ReviewRegexChecks.Evaluate(lines.ToString(), [CrCheck()]);
        overLines.Findings.ShouldBeEmpty();
        overLines.Summary.ShouldContain("2000");
        ReviewRegexChecks.Evaluate(lines.ToString(), [CrCheck(), CrCheck(id: "also")])
            .Summary.ShouldContain("1 added lines over the cap of 2000 per file were not matched");
    }

    [Test]
    public void deterministic_findings_take_the_normal_path()
    {
        var conventionsOnly = ReviewIntakeSteps.DeterministicNormalReason(Rows(("tenants/web/values.yaml", "Line endings")), null);
        conventionsOnly.ShouldNotBeNull();
        conventionsOnly.Value.Summary.ShouldBe("1 file-convention findings (tenants/web/values.yaml: Line endings): the normal review");
        conventionsOnly.Value.Broken.ShouldBe("file conventions");

        var capped = ReviewIntakeSteps.DeterministicNormalReason(Rows(("a", "A"), ("b", "B"), ("c", "C"), ("d", "D")), null);
        capped!.Value.Summary.ShouldBe("4 file-convention findings (a: A, b: B, c: C, ...): the normal review");

        var regexOnly = ReviewIntakeSteps.DeterministicNormalReason(null, Rows(("src/values.yaml", "No CR")));
        $"{regexOnly?.Summary} {regexOnly?.Broken}".ShouldContain("regex checks");

        var both = ReviewIntakeSteps.DeterministicNormalReason(
            Rows(("tenants/web/values.yaml", "Line endings")), Rows(("src/values.yaml", "No CR")));
        both.ShouldNotBeNull();
        both.Value.Broken.ShouldBe("file conventions");
        both.Value.Summary.ShouldContain("file-convention findings (tenants/web/values.yaml: Line endings): the normal review");

        ReviewIntakeSteps.DeterministicNormalReason(null, null).ShouldBeNull();
        ReviewIntakeSteps.DeterministicNormalReason(Rows(), Rows()).ShouldBeNull();
    }

    [Test]
    public async Task regex_group_skips_the_verifier_and_is_not_a_model_candidate()
    {
        ReviewReviewSteps.IsDeterministicGroup(ReviewFileConventions.Group).ShouldBeTrue();
        ReviewReviewSteps.IsDeterministicGroup(ReviewRegexChecks.Group).ShouldBeTrue();
        ReviewReviewSteps.IsDeterministicGroup("reviewer").ShouldBeFalse();
        ReviewSelectionSteps.EvaluatedInCode(CrCheck()).ShouldBeTrue();
        ReviewSelectionSteps.EvaluatedInCode(new ReviewCheck(
            "model-one", "Model", "general", ReviewSeverity.Minor, [], "active", false, ReviewCheckTriggers.None, [], [], "hash", "memory"))
            .ShouldBeFalse();

        var unavailable = await StepAsync(new CodeHostException(CodeHostFailureKind.Unavailable, "regex-diff-unavailable"));
        unavailable.Result.Kind.ShouldBe(NodeResultKind.Succeeded);
        unavailable.Result.Outcome.ShouldBeNull();
        var unavailableOutput = unavailable.Result.Output.ShouldBeOfType<ReviewerOutput>();
        unavailableOutput.Findings.ShouldBeEmpty();
        unavailableOutput.Warnings.ShouldContain("regex-diff-unavailable");
        unavailable.Warnings.ShouldContain("regex-diff-unavailable");

        var tooLarge = await StepAsync(new CodeHostException(CodeHostFailureKind.TooLarge, "diff too large"));
        tooLarge.Result.Kind.ShouldBe(NodeResultKind.Succeeded);
        tooLarge.Result.Outcome.ShouldBeNull();
        tooLarge.Result.Summary.ShouldContain("too large");
        tooLarge.Result.Output.ShouldBeOfType<ReviewerOutput>().Findings.ShouldBeEmpty();
    }

    private const string RegexFile = """
        ---
        id: no-cr
        title: No CR on added lines
        severity: minor
        status: active
        kind: regex
        pattern: '\r$'
        ---
        # @humans: Why this check exists
        A file CR stays.
        """;

    private const string BadPattern = """
        ---
        id: no-cr
        title: No CR on added lines
        severity: minor
        kind: regex
        pattern: '(a)\1'
        ---
        """;

    private static ReviewCheck CrCheck(string id = "no-cr", string status = "active", string pattern = "\\r$",
        ReviewCheckTriggers? triggers = null, IReadOnlyList<ReviewCheckSection>? sections = null, Regex? compiled = null) =>
        new(id, "No CR on added lines", "general", ReviewSeverity.Minor, [], status, false,
            triggers ?? ReviewCheckTriggers.None, [], sections ?? [], "hash", "memory")
        {
            Kind = ReviewCheck.RegexKind,
            Pattern = pattern,
            CompiledPattern = compiled,
        };

    private static string Front(string kindLine, string rest) =>
        "---\nid: no-cr\ntitle: No CR on added lines\nseverity: minor\n" + kindLine + "\n" + rest + "\n---\n";

    private static string FileDiff(string path, string addedBody) =>
        $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -1 +1 @@\n" + addedBody;

    private static ReviewerOutput Rows(params (string File, string Title)[] rows) =>
        new(rows.Select((row, i) => new AbfFinding($"F{i + 1}", "check", "minor", 1, row.File, "anchor", "body", row.Title, [], null, null, 1)).ToList(),
            [], null, []);

    private static async Task<(NodeResult Result, List<string> Warnings)> StepAsync(CodeHostException diffFailure)
    {
        var baseSha = new string('a', 40);
        var headSha = new string('b', 40);
        var host = new ScriptedCodeHost();
        host.Open(1, "Bump the web image tag", "dana", baseSha, headSha, [], "");
        host.DiffFailure = _ => diffFailure;
        var hosts = new ReviewCodeHostSettings();
        hosts.ApplyDefaults();
        var catalogue = new ReviewCheckCatalogue(
            Options.Create(new ReviewSettings { IncludeSeeds = false }),
            NullLogger<ReviewCheckCatalogue>.Instance);
        using var services = new ServiceCollection()
            .AddSingleton(new CodeHostRouter([host], Options.Create(hosts)))
            .AddSingleton(catalogue)
            .BuildServiceProvider();
        var workflow = ReviewWorkflowYaml.LoadDefault();
        var run = new ReviewRun { Subject = new ReviewSubject { Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 1 } };
        var iteration = new ReviewIteration { Iteration = 1, BaseSha = baseSha, HeadSha = headSha };
        var walk = new ReviewWalk(services, null!, null!, run, iteration, workflow, TimeProvider.System);
        var result = await ReviewRegexChecks.CheckAsync(
            walk, workflow.Node("regex-checks").ShouldNotBeNull(), new ReviewNodeExecution(), CancellationToken.None);
        return (result, walk.Warnings);
    }
}
