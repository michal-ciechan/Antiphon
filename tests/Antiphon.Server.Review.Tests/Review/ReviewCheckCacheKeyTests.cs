using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Abf;
using Antiphon.Server.Application.Review.Cache;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #390 (an A/B that added three own-group checks re-ran every reviewer call of a 45-case golden suite for $123.48 while the
/// preview estimated $12.64): a reviewer call is keyed on its own checks' prompt hashes, not on the hash of the whole checks layer, so
/// adding a check, editing another one or editing a check's maintainer notes leaves the other reviewer keys alone; and the eval start's
/// cache preview counts the steps a start's layer files change as misses, prices checks only the start holds as an upper bound, and
/// compares the estimate with <c>Review:Evals:MaxSuiteUsd</c>.
/// </summary>
[Category("Unit")]
public sealed class ReviewCheckCacheKeyTests
{
    private const string Check = """
        ---
        id: SEC-0042
        title: No secrets in logs
        severity: major
        flags: []
        status: active
        requiresHuman: false
        triggers: {}
        ---
        # @model: Selector
        Does this change write values to a log?
        # @model: Prompt
        Flag a log line that writes a credential, token or key.
        # @humans: Why this check exists
        Leaked keys in logs were an incident.
        # @maintainers: Rationale
        Written after the audit.
        """;

    private static readonly string MaintainersEdit = Check.Replace("Written after the audit.", "Written after the audit; reviewed in December.");
    private static readonly string HumansEdit = Check.Replace("were an incident.", "were an incident twice.");
    private static readonly string PromptEdit = Check.Replace("credential, token or key.", "credential, token, key or password.");
    private static readonly string SelectorEdit = Check.Replace("write values to a log?", "write values to a log or a trace?");

    private static ReviewCheck Parse(string text) => ReviewCheckParser.Parse(text, "layer:org/checks/sec-0042.md").Check.ShouldNotBeNull();

    [Test]
    public void C390_a_reviewer_key_carries_its_own_checks_prompt_hashes_and_no_hash_of_the_whole_checks_layer()
    {
        var settings = new ReviewAgentSettings { Transport = ReviewAgentTransports.Cli };
        var cli = new ReviewerAgent(new ReviewerCliAgent("claude-code", "2.1.0", "sonnet"), HasCheckout: true);
        var request = new ReviewAgentRequest(Guid.NewGuid(), 1, 1, "SEC-0042", "# pack\nthe diff", "abc123", ["SEC-0042"], "acme/widgets", 7,
            new string('a', 40), 1);
        ReviewAgentRequest With(string checkText) => request with
        {
            CheckHashes = ReviewModelCacheKey.CheckHashes(["SEC-0042", "GONE-0001"], new Dictionary<string, ReviewCheck> { ["SEC-0042"] = Parse(checkText) }),
        };
        string Key(ReviewAgentRequest r) => ReviewModelCacheKey.Hash(ReviewModelCacheKey.Reviewer("1", settings, r, cli));
        var baseline = Key(With(Check));

        With(Check).CheckHashes.ShouldNotBeNull().Keys.ShouldBe(["SEC-0042"], "a check the catalogue does not hold gets no hash");
        Key(With(MaintainersEdit)).ShouldBe(baseline, "no model reads a check's maintainer notes");
        Key(With(HumansEdit)).ShouldBe(baseline, "nor its notes for people");
        Key(With(PromptEdit)).ShouldNotBe(baseline, "the reviewer reads the prompt");
        Key(With(SelectorEdit)).ShouldNotBe(baseline, "the selector is a model section too");
        Key(request).ShouldNotBe(baseline, "a check with no hash is keyed on its id alone");

        // The checks layer's hash no longer enters a reviewer key, so adding or editing another check file still hits; prompts still miss.
        ReviewModelCacheKey.ReviewerKinds.ShouldBe(["prompts"]);
        ReviewModelCacheKey.PromptKinds.ShouldNotContain("checks", "a decision (the select step included) never read the checks layer");
        JsonObject Scoped(string checks, string prompts) => ReviewModelCacheKey.WithConfig(ReviewModelCacheKey.Reviewer("1", settings, With(Check), cli),
            new Dictionary<string, string> { ["checks"] = checks, ["prompts"] = prompts }, ReviewModelCacheKey.ReviewerKinds);
        ReviewModelCacheKey.Hash(Scoped("c1", "p1")).ShouldBe(ReviewModelCacheKey.Hash(Scoped("c2", "p1")));
        ReviewModelCacheKey.Hash(Scoped("c1", "p1")).ShouldNotBe(ReviewModelCacheKey.Hash(Scoped("c1", "p2")));

        // Each check's hash is its own manifest component, so a miss names the check whose prompt changed.
        var manifest = ReviewModelCacheManifest.Build(ReviewModelCacheKey.Reviewer("1", settings, With(Check), cli));
        manifest.Single(c => c.Name == "check.SEC-0042").Label.ShouldBe(Parse(Check).PromptHash[..12]);
        var edited = ReviewModelCacheManifest.Build(ReviewModelCacheKey.Reviewer("1", settings, With(PromptEdit), cli));
        ReviewModelCacheManifest.Diff(edited, manifest).Select(c => c.Name).ShouldBe(["check.SEC-0042"]);
        ReviewModelCacheManifest.Build(ReviewModelCacheKey.Reviewer("1", settings, request, cli))
            .Single(c => c.Name == "check.SEC-0042").Label.ShouldBe("(no prompt hash)");
    }

    private static ReviewEvalCacheStep Step(string node, decimal cost, params string[] checks) =>
        new(node, $"key-{node}-{string.Join("-", checks)}", Usable: true, cost, 0m) { Checks = checks.Length == 0 ? null : checks };

    /// <summary>An earlier case run: categorise, select, two reviewers (one rated SEC-0042) and verify; $1.08 in all.</summary>
    private static ReviewEvalCaseHistory Earlier(string name, ReviewRunOverrides? overrides = null) => new(name, 1, Guid.NewGuid(), null,
        [Step("categorise", 0.02m), Step("select", 0.01m), Step("reviewer", 0.40m, "SEED-0001"), Step("reviewer", 0.60m, "SEC-0042", "SEC-0043"),
         Step("verify", 0.05m)])
    {
        RunOverridesJson = overrides?.ToJson(),
    };

    private static ReviewRunOverrides Files(params (string Path, string Text)[] files) =>
        new() { Files = files.Select(f => new ReviewLayerFileOverride { Layer = "org", Path = f.Path, Text = f.Text }).ToList() };

    private static ReviewEvalCachePreview Preview(ReviewRunOverrides? start, decimal? cap = null, params ReviewEvalCaseHistory[] earlier) =>
        ReviewEvalCachePreviews.Estimate(earlier.Select(h => (h.Case, 1)).ToList(), earlier, cacheOn: true, "use", [], start: start, maxSuiteUsd: cap);

    [Test]
    public void C390_a_check_file_the_start_changes_misses_only_the_reviewer_steps_that_rated_it_and_a_maintainer_edit_misses_nothing()
    {
        var variant = Files(("checks/sec-0042.md", Check));

        var anew = Preview(variant, null, Earlier("lease"));
        (anew.Steps, anew.ExpectedHits, anew.ExpectedMisses, anew.EstimatedUsd).ShouldBe((5, 4, 1, 0.60m));
        (anew.StepsByLayerChange, anew.LayerChangeUsd).ShouldBe((1, 0.60m));
        anew.AddedChecks.ShouldBeEmpty("an earlier reviewer rated SEC-0042, so the start's file replaces a check that run had");
        anew.Warning.ShouldNotBeNull().ShouldContain("This start changes check SEC-0042 (read by the reviewer steps that rated it) against earlier "
            + "runs: 1 cached step is counted as a miss ($0.60 of the estimate).");
        anew.Warning.ShouldContain("The select step of a case where a changed check is a candidate misses too and is not counted.");
        anew.Nodes.Single(n => n.Node == "reviewer").ShouldBe(new ReviewEvalCachePreviewNode("reviewer", "use", 2, 1, 1, 0.60m));

        foreach (var (text, why) in new[] { (Check, "the same file"), (MaintainersEdit, "a maintainer note"), (HumansEdit, "a note for people") })
        {
            var same = Preview(Files(("checks/sec-0042.md", text)), null, Earlier("lease", variant));
            (same.ExpectedHits, same.ExpectedMisses, same.StepsByLayerChange, same.Warning).ShouldBe((5, 0, 0, (string?)null), why);
        }

        foreach (var (text, why) in new[] { (PromptEdit, "the prompt"), (SelectorEdit, "the selector") })
        {
            var edited = Preview(Files(("checks/sec-0042.md", text)), null, Earlier("lease", variant));
            (edited.ExpectedMisses, edited.EstimatedUsd, edited.StepsByLayerChange).ShouldBe((1, 0.60m, 1), why);
        }

        var dropped = Preview(null, null, Earlier("lease", variant));
        (dropped.ExpectedMisses, dropped.EstimatedUsd).ShouldBe((1, 0.60m), "a baseline start after a variant run drops the variant's check file");
    }

    [Test]
    public void C390_a_variant_file_replacing_a_check_the_earlier_run_read_elsewhere_is_compared_with_the_prompt_hash_its_reviewer_was_keyed_on()
    {
        // The earlier run had no variant: it read SEC-0042 from the org bundle, so no earlier file is there to compare with. Its reviewer's
        // key held that check's prompt hash, kept in the key manifest beside the reviewer's answer.
        var settings = new ReviewAgentSettings { Transport = ReviewAgentTransports.Cli };
        var cli = new ReviewerAgent(new ReviewerCliAgent("claude-code", "2.1.0", "sonnet"), HasCheckout: true);
        var request = new ReviewAgentRequest(Guid.NewGuid(), 1, 1, "SEC-0042", "# pack\nthe diff", "abc123", ["SEC-0042", "SEC-0043"], "acme/widgets",
            7, new string('a', 40), 1)
        {
            CheckHashes = ReviewModelCacheKey.CheckHashes(["SEC-0042"], new Dictionary<string, ReviewCheck> { ["SEC-0042"] = Parse(Check) }),
        };
        var stored = new ReviewModelCacheStored("hit", "reviewer", "key-1", ReviewModelCacheManifest.Build(ReviewModelCacheKey.Reviewer("1", settings, request, cli)),
            null, [], []);
        var answer = ReviewWalk.ToJson(new ReviewerOutput([],
            [new AbfCheckStatus("SEC-0042", "pass", null, [], 1), new AbfCheckStatus("SEC-0043", "pass", null, [], 2)], "Reviewed.", []));
        var keyed = ReviewEvalCacheStep.KeyedCheckHashes(ReviewModelCacheRecord.Attach(answer, stored)).ShouldNotBeNull();
        keyed.Keys.Order(StringComparer.Ordinal).ToList().ShouldBe(["SEC-0042", "SEC-0043"], customMessage: "a check keyed on its id alone is kept too, and never matches a file");
        ReviewEvalCacheStep.KeyedCheckHashes(answer).ShouldBeNull("a reviewer answer that kept no key manifest");
        ReviewEvalCacheStep.KeyedCheckHashes(null).ShouldBeNull();

        ReviewEvalCaseHistory Keyed(string name) => new(name, 1, Guid.NewGuid(), null,
            [Step("categorise", 0.02m), Step("select", 0.01m), Step("reviewer", 0.40m, "SEED-0001"),
             Step("reviewer", 0.60m, "SEC-0042", "SEC-0043") with { CheckHashes = keyed }, Step("verify", 0.05m)]);

        foreach (var (text, why) in new[] { (Check, "the same file"), (MaintainersEdit, "a maintainer note"), (HumansEdit, "a note for people") })
        {
            var same = Preview(Files(("checks/sec-0042.md", text)), null, Keyed("lease"));
            (same.ExpectedHits, same.ExpectedMisses, same.StepsByLayerChange, same.LayerChangeUsd, same.Warning).ShouldBe((5, 0, 0, 0m, (string?)null), why);
            same.AddedChecks.ShouldBeEmpty(why);
        }

        foreach (var (text, why) in new[] { (PromptEdit, "the prompt"), (SelectorEdit, "the selector") })
        {
            var edited = Preview(Files(("checks/sec-0042.md", text)), null, Keyed("lease"));
            (edited.ExpectedMisses, edited.EstimatedUsd, edited.StepsByLayerChange, edited.LayerChangeUsd).ShouldBe((1, 0.60m, 1, 0.60m), why);
            edited.Warning.ShouldNotBeNull().ShouldContain("This start changes check SEC-0042 (read by the reviewer steps that rated it)", customMessage: why);
        }

        var unkeyed = Preview(Files(("checks/sec-0043.md", Check.Replace("SEC-0042", "SEC-0043"))), null, Keyed("lease"));
        (unkeyed.ExpectedMisses, unkeyed.StepsByLayerChange).ShouldBe((1, 1), "the earlier key held no prompt hash for SEC-0043");
    }

    [Test]
    public void C390_a_check_only_the_start_holds_is_priced_apart_as_an_upper_bound_and_a_prompts_file_or_other_bundles_miss_every_step()
    {
        var added = Preview(Files(("checks/new-0001.md", Check.Replace("SEC-0042", "NEW-0001"))), null, Earlier("lease"), Earlier("ledger"));
        (added.ExpectedHits, added.ExpectedMisses, added.EstimatedUsd, added.StepsByLayerChange).ShouldBe((10, 0, 0m, 0),
            "every reviewer of the earlier runs keeps its key");
        added.AddedChecks.ShouldBe(["NEW-0001"]);
        added.AddedChecksUpToUsd.ShouldBe(1.00m, "one reviewer call per run at the run's mean reviewer cost of $0.50");
        added.Warning.ShouldNotBeNull().ShouldContain("This start adds check NEW-0001, which no earlier run reviewed");
        added.Warning.ShouldContain("$1.00");

        var prompts = Preview(Files(("prompts/reviewer.md", "Be terse.")), null, Earlier("lease"));
        (prompts.ExpectedHits, prompts.ExpectedMisses, prompts.EstimatedUsd, prompts.StepsByLayerChange, prompts.LayerChangeUsd)
            .ShouldBe((0, 5, 1.08m, 5, 1.08m));
        prompts.Warning.ShouldNotBeNull().ShouldContain("prompt files or candidate bundles (read by every model step)");

        var bundles = Preview(new ReviewRunOverrides { Bundles = [new ReviewBundleOverride { Layer = "org", Ref = "candidate" }] }, null, Earlier("lease"));
        (bundles.ExpectedMisses, bundles.StepsByLayerChange).ShouldBe((5, 5), "another layer bundle can change any prompt");

        var patch = Preview(Files((ReviewBundleLayout.ChecksPatchFile, "change:\n  SEC-0042: { severity: minor }\n")), null, Earlier("lease"));
        (patch.ExpectedMisses, patch.EstimatedUsd).ShouldBe((2, 1.00m), "a checks patch can change any check, so every reviewer misses");

        var policy = Preview(Files((ReviewBundleLayout.PolicyFile, "minConfidence: 0.9\n")), null, Earlier("lease"));
        (policy.ExpectedHits, policy.StepsByLayerChange).ShouldBe((5, 0));
        policy.Warning.ShouldNotBeNull().ShouldContain("This start also changes policy files against earlier runs");
    }

    [Test]
    public void C390_the_estimate_is_compared_with_the_suites_spend_ceiling()
    {
        var over = Preview(Files(("prompts/reviewer.md", "Be terse.")), 1.00m, Earlier("lease"));
        over.MaxSuiteUsd.ShouldBe(1.00m);
        over.Warning.ShouldNotBeNull().ShouldContain("The estimate ($1.08) is over Review:Evals:MaxSuiteUsd ($1.00)");

        var upTo = Preview(Files(("checks/new-0001.md", Check.Replace("SEC-0042", "NEW-0001"))), 0.25m, Earlier("lease"));
        upTo.Warning.ShouldNotBeNull().ShouldContain("The estimate ($0.00, up to $0.50 with the added checks) is over Review:Evals:MaxSuiteUsd ($0.25)");

        Preview(Files(("prompts/reviewer.md", "Be terse.")), 2.00m, Earlier("lease")).Warning.ShouldNotBeNull().ShouldNotContain("MaxSuiteUsd");
        Preview(null, 0.01m, Earlier("lease")).Warning.ShouldBeNull("every step hits: nothing to pay");
    }

    [Test]
    public void C390_a_reviewer_steps_checks_are_read_from_its_stored_answer()
    {
        var answer = ReviewWalk.ToJson(new ReviewerOutput([],
            [new AbfCheckStatus("SEED-0001", "pass", null, [], 1), new AbfCheckStatus("SEC-0042", "finding", null, ["F1"], 2)], "Reviewed.", []));

        ReviewEvalCacheStep.ReviewerChecks(answer).ShouldBe(["SEED-0001", "SEC-0042"]);
        ReviewEvalCacheStep.ReviewerChecks("""{"groups":[{"key":"a","checks":[]}]}""").ShouldBeNull("not a reviewer answer");
        ReviewEvalCacheStep.ReviewerChecks("""not json "checks" """).ShouldBeNull();
        ReviewEvalCacheStep.ReviewerChecks(null).ShouldBeNull();
    }
}
