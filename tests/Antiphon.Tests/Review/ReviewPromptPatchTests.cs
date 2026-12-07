using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Abf;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #176: anchored prompt patches: named section anchors in the reviewer brief, the reviewer instructions, checks and state
/// templates; a layer's <c>prompts/*.patch.md</c> appends, prepends, replaces or removes a section in layer order; a missing or locked
/// anchor is a recorded conflict that keeps the last good prompt; per-section provenance; per-anchor hashes in <c>sources.lock</c>
/// so only a change to the patched section reads as drift. With no patch every prompt is byte for byte what it was.
/// </summary>
[Category("Unit")]
public class ReviewPromptPatchTests
{
    private const string OrgSha = "a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0";
    private const string TeamSha = "b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1";
    private const string FacetSha = "c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2c2";

    private const string OrgReviewer = """
        Org rules for every reviewer.
        <!-- @section: do-not-flag -->
        ## Do not flag
        - Missing XML docs.

        <!-- @section: severity-rubric -->
        ## Severity
        Blocker for anything that breaks the build.

        <!-- @section: legacy-hints -->
        ## Legacy
        Old hints.
        """;

    private const string TeamPatch = """
        ---
        patches: reviewer
        ---
        @append do-not-flag
        - Generated client code under `**/Generated/**`.

        @replace severity-rubric
        ## Severity
        Blocker only for data loss or a security boundary crossed.

        @remove legacy-hints
        """;

    private const string Bullet = "- Generated client code under `**/Generated/**`.";

    [Test]
    public void With_no_patch_the_brief_the_instructions_and_checks_are_byte_identical_and_anchors_never_render()
    {
        foreach (var hasCheckout in new[] { true, false })
        {
            var request = Request();
            var brief = DelegationReviewAgentRunner.Brief(request, new ReviewAgentSettings(), int.MaxValue, hasCheckout);
            brief.ShouldStartWith(OldBriefHead(request, hasCheckout).ReplaceLineEndings("\n") + "--- context pack ---\n");
            DelegationReviewAgentRunner.Brief(request with { BriefPatches = [] }, new ReviewAgentSettings(), int.MaxValue, hasCheckout).ShouldBe(brief);
        }

        const string plain = "No anchors here.\n<!-- an ordinary comment -->\n";
        ReferenceEquals(ReviewPromptAnchors.Strip(plain), plain).ShouldBeTrue();
        ReviewPromptAnchors.Strip("A\n<!-- @section: x -->\nB\n{{!-- @section: y --}}\nC\n<!-- @end -->\nD").ShouldBe("A\nB\nC\nD");

        var layers = new List<(string, string)> { ("instance", "Instance rule."), ("layer org org@a0a0", "Org rule.") };
        var before = ReviewReviewerInstructions.Compose(layers);
        var after = ReviewReviewerInstructions.Compose(layers, ReviewPromptPatchSet.Empty);
        after.Section.ShouldBe(before.Section);
        after.Hash.ShouldBe(before.Hash);
        after.SectionSpans.ShouldBeNull();
        after.Prompt.ShouldBeNull();

        // Anchors in a layer's text render as the same text without them.
        var anchored = ReviewReviewerInstructions.Compose([("instance", OrgReviewer)]);
        anchored.Section.ShouldNotContain("@section");
        anchored.Section.ShouldBe(ReviewReviewerInstructions.Compose([("instance", ReviewPromptAnchors.Strip(OrgReviewer))]).Section);
        anchored.SectionSpans.ShouldNotBeNull().Select(s => s.Source).ShouldBe(
            ["policy#do-not-flag instance", "policy#severity-rubric instance", "policy#legacy-hints instance"]);

        // A check with anchors parses to the same sections and prompt hash as without them.
        var withMarkers = ReviewCheckParser.Parse(Check("Flag float money.\n<!-- @section: rounding -->\nFlag rounding.\n"), "x.md").Check.ShouldNotBeNull();
        var withoutMarkers = ReviewCheckParser.Parse(Check("Flag float money.\nFlag rounding.\n"), "x.md").Check.ShouldNotBeNull();
        withMarkers.PromptHash.ShouldBe(withoutMarkers.PromptHash);
        withMarkers.Section(ReviewCheck.ModelAudience, "Prompt")!.Body.ShouldBe("Flag float money.\nFlag rounding.");
    }

    [Test]
    public async Task A_team_patch_appends_replaces_and_removes_by_anchor_and_the_rest_of_the_upstream_stays()
    {
        var org = Bundle(ReviewLayerKinds.Org, "org", OrgSha, new() { ["prompts/reviewer.md"] = OrgReviewer });
        var team = Bundle(ReviewLayerKinds.Team, "acme/payments", TeamSha, new() { ["prompts/team.patch.md"] = TeamPatch });
        var set = ReviewPromptPatchSet.From([org, team]);

        var instructions = await Instructions([org, team], set);

        var section = instructions.Section.ReplaceLineEndings("\n");
        section.ShouldContain($"## Layer org org@{OrgSha[..12]}\nOrg rules for every reviewer.\n## Do not flag\n- Missing XML docs.\n{Bullet}\n\n## Severity\n"
            + "Blocker only for data loss or a security boundary crossed.\n");
        section.ShouldNotContain("Blocker for anything that breaks the build.");
        section.ShouldNotContain("Old hints.");
        section.ShouldNotContain("@section");
        instructions.Layers.ShouldBe([$"layer org org@{OrgSha[..12]}"], "the team has no reviewer prompt of its own; its patch changes the org's");

        // Point 4: provenance per section, on the stamp and in the pack's spans.
        var prompt = instructions.Prompt.ShouldNotBeNull();
        prompt.Conflict.ShouldBeFalse();
        var doNotFlag = prompt.Sections.Single(s => s.Anchor == "do-not-flag");
        (doNotFlag.Layer, doNotFlag.PatchedBy.Single()).ShouldBe((org.Label, $"append by {team.Label}"));
        prompt.Patches.Select(p => (p.Op, p.Anchor, p.Outcome, p.AnchorLayer)).ShouldBe(
        [
            ("append", "do-not-flag", ReviewPromptPatchRecord.Applied, org.Label),
            ("replace", "severity-rubric", ReviewPromptPatchRecord.Applied, org.Label),
            ("remove", "legacy-hints", ReviewPromptPatchRecord.Applied, org.Label),
        ]);
        prompt.Patches[0].AnchorHash.ShouldBe(ReviewPromptAnchors.Hash("## Do not flag\n- Missing XML docs.\n"));
        var span = instructions.SectionSpans.ShouldNotBeNull().Single(s => s.Source.StartsWith("policy#do-not-flag", StringComparison.Ordinal));
        span.Source.ShouldBe($"policy#do-not-flag {org.Label}; append by {team.Label}");
        instructions.Section.Substring(span.Start, span.Length).ReplaceLineEndings("\n").ShouldBe($"## Do not flag\n- Missing XML docs.\n{Bullet}\n\n");

        // The packs step lays the spans over the pack's policy part, in order and without gaps.
        var packSpans = PolicySpans(instructions);
        packSpans.Sum(s => s.Length).ShouldBe(instructions.Section.Length);
        packSpans.Zip(packSpans.Skip(1)).ShouldAllBe(pair => pair.First.Start + pair.First.Length == pair.Second.Start);

        // The same patch of the built-in brief: the bullet lands in its empty do-not-flag section; the rest of the brief is unchanged.
        var briefPatch = ReviewPromptPatchFile.Parse("---\npatches: reviewer-brief\n---\n@append do-not-flag\n" + Bullet + "\n", team.Label, 1, "prompts/brief.patch.md");
        briefPatch.Problem.ShouldBeNull();
        var plain = DelegationReviewAgentRunner.Brief(Request(), new ReviewAgentSettings(), int.MaxValue);
        var patched = DelegationReviewAgentRunner.Brief(Request() with { BriefPatches = [briefPatch] }, new ReviewAgentSettings(), int.MaxValue);
        patched.ShouldContain("assigned checks follow the context pack.\n\n" + Bullet + "\n\nYour final message must contain the answer:");
        patched.Replace(Bullet + "\n\n", "", StringComparison.Ordinal).ShouldBe(plain);
    }

    [Test]
    public async Task Rewording_another_section_is_not_drift_and_a_removed_anchor_is_a_conflict_that_keeps_the_last_good_prompt()
    {
        var orgV1 = new Dictionary<string, string> { ["prompts/reviewer.md"] = OrgReviewer };
        var teamFiles = new Dictionary<string, string> { ["prompts/team.patch.md"] = "---\npatches: reviewer\n---\n@append do-not-flag\n" + Bullet + "\n" };

        // Point 5: Antiphon records the hash of each patched anchor in the team's sources.lock when it merges onto the org.
        var anchors = ReviewPromptLockHashes.Of(teamFiles, orgV1);
        anchors.Keys.ShouldBe(["reviewer#do-not-flag"]);
        var lockText = ReviewBundleLock.Write(new Dictionary<string, ReviewBundlePin> { ["org"] = new("acme/review-config", "company", "main", OrgSha) },
            "org", OrgSha, OrgSha, "agent", null, 1, "auto", anchors);
        ReviewBundleLock.Anchors(lockText).ShouldBe(anchors);
        ReviewBundleLock.Parents(lockText)["org"].Sha.ShouldBe(OrgSha);
        teamFiles["sources.lock"] = lockText;
        var team = Bundle(ReviewLayerKinds.Team, "acme/payments", TeamSha, teamFiles);
        var facet = Bundle(ReviewLayerKinds.Facet, "csharp", FacetSha, new()
        {
            ["prompts/csharp.patch.md"] = "---\npatches: reviewer\n---\n@append do-not-flag\n- Facet rule.\n",
        });

        // The org rewords severity-rubric: the team's patch still applies and is not drifted.
        var reworded = Bundle(ReviewLayerKinds.Org, "org", OrgSha, new()
        {
            ["prompts/reviewer.md"] = OrgReviewer.Replace("Blocker for anything that breaks the build.", "Blocker when the build or the release breaks.", StringComparison.Ordinal),
        });
        var current = (await Instructions([reworded, team], ReviewPromptPatchSet.From([reworded, team]))).Prompt.ShouldNotBeNull();
        var applied = current.Patches.ShouldHaveSingleItem();
        (applied.Outcome, applied.LockedHash, applied.Drifted).ShouldBe((ReviewPromptPatchRecord.Applied, anchors["reviewer#do-not-flag"], (bool?)false));

        // The org rewords do-not-flag itself: still applied, now drifted.
        var changed = Bundle(ReviewLayerKinds.Org, "org", OrgSha, new()
        {
            ["prompts/reviewer.md"] = OrgReviewer.Replace("- Missing XML docs.", "- Missing XML docs or comments.", StringComparison.Ordinal),
        });
        (await Instructions([changed, team], ReviewPromptPatchSet.From([changed, team]))).Prompt!.Patches.Single().Drifted.ShouldBe(true);

        // The org removes the do-not-flag anchor: a conflict, drifted; the run keeps the last good prompt and later patches wait.
        var removed = Bundle(ReviewLayerKinds.Org, "org", OrgSha, new()
        {
            ["prompts/reviewer.md"] = OrgReviewer.Replace("<!-- @section: do-not-flag -->\n", "", StringComparison.Ordinal)
                .Replace("<!-- @section: do-not-flag -->\r\n", "", StringComparison.Ordinal),
        });
        var bundles = new[] { removed, team, facet };
        var instructions = await Instructions(bundles, ReviewPromptPatchSet.From(bundles));
        var prompt = instructions.Prompt.ShouldNotBeNull();
        prompt.Conflict.ShouldBeTrue();
        var conflict = prompt.Patches[0];
        (conflict.Outcome, conflict.Anchor, conflict.Drifted).ShouldBe((ReviewPromptPatchRecord.Conflict, "do-not-flag", (bool?)true));
        conflict.Problem.ShouldNotBeNull().ShouldContain("anchor 'do-not-flag' is not in reviewer");
        prompt.Patches[1].Outcome.ShouldBe(ReviewPromptPatchRecord.Skipped, "the facet's patch comes after the conflict");
        instructions.Section.ShouldNotContain(Bullet);
        instructions.Section.ShouldNotContain("Facet rule.");
        instructions.Section.ReplaceLineEndings("\n").ShouldContain("## Do not flag\n- Missing XML docs.", Case.Sensitive, "the upstream prompt stays as it is");

        // The run is flagged: its stamp lists the conflict.
        var stamp = ReviewConfigBundleStamp.Of([removed, team], null, [], []).WithPrompt(prompt);
        stamp.PromptConflicts.ShouldNotBeNull().ShouldHaveSingleItem().ShouldContain("reviewer: team acme/payments@");
        var read = ReviewConfigBundleStamp.Read(stamp.ToJson()).ShouldNotBeNull();
        read.Prompts.ShouldNotBeNull().Single().Patches[0].Outcome.ShouldBe(ReviewPromptPatchRecord.Conflict);
        read.WithPrompt(prompt with { Patches = [], Conflict = false }).PromptConflicts.ShouldBeNull();
    }

    [Test]
    public async Task Locked_anchors_take_appends_not_replaces_extends_needs_no_anchor_and_bad_patch_files_are_reported()
    {
        // Point 6: the org locks severity-rubric; the team may append to it, not replace it.
        var org = Bundle(ReviewLayerKinds.Org, "org", OrgSha, new()
        {
            ["layer.yaml"] = "name: org\nguards:\n  lockAnchors: [severity-rubric]\n",
            ["prompts/reviewer.md"] = OrgReviewer,
        });
        org.Layer().LockAnchors.ShouldBe(["severity-rubric"]);
        var team = Bundle(ReviewLayerKinds.Team, "acme/payments", TeamSha, new()
        {
            ["prompts/a.patch.md"] = "---\npatches: reviewer\n---\n@append severity-rubric\nAlso: money rounding is major.\n",
            ["prompts/b.patch.md"] = "---\npatches: reviewer-instructions\n---\n@replace severity-rubric\nEverything is a nit.\n",
        });
        var instructions = await Instructions([org, team], ReviewPromptPatchSet.From([org, team]));
        instructions.Section.ShouldContain("Also: money rounding is major.");
        instructions.Section.ShouldContain("Blocker for anything that breaks the build.");
        instructions.Section.ShouldNotContain("Everything is a nit.");
        // GitHub #179: a guard refuses the one operation (not a conflict): the prompt is not flagged as conflicted.
        var locked = instructions.Prompt!.Patches.Single(p => p.Outcome == ReviewPromptPatchRecord.Refused);
        locked.Problem.ShouldNotBeNull().ShouldContain($"locked by {org.Label}");
        (locked.Guard, locked.GuardLayer).ShouldBe(("lockAnchors severity-rubric", org.Label));
        instructions.Prompt.Conflict.ShouldBeFalse();

        // An instance lock applies to every layer; the brief's answer format is locked by Antiphon itself.
        var instanceLocked = ReviewPromptPatchSet.From([org, team], ["reviewer#do-not-flag"]);
        instanceLocked.LockOf(ReviewPromptTargets.Reviewer, "do-not-flag", 0).ShouldNotBeNull().Layer.ShouldBe("instance");
        instanceLocked.LockOf(ReviewPromptTargets.ReviewerBrief, "do-not-flag", 0).ShouldBeNull();
        var brief = new ReviewPromptResolution(ReviewPromptTargets.ReviewerBrief, ReviewPromptPatchSet.Empty);
        brief.Add(ReviewPromptAnchors.BuiltIn, DelegationReviewAgentRunner.CanonicalBrief());
        brief.Apply(ReviewPromptPatchFile.Parse("---\npatches: reviewer-brief\n---\n@replace answer-format\nAnswer however you like.\n", team.Label, 1, "p.patch.md"));
        brief.Conflicted.ShouldBeFalse();
        brief.Records.Single().Outcome.ShouldBe(ReviewPromptPatchRecord.Refused);
        brief.Records.Single().Problem.ShouldNotBeNull().ShouldContain("locked by built-in");
        brief.Documents[0].Doc.Render().ShouldContain(AbfTemplates.ReviewFindings[..40]);

        // A whole-file extends for a prompt without anchors.
        var plain = await ReviewReviewerInstructions.LoadAsync(null, new ScriptedCodeHost(), Target(), "", CancellationToken.None,
            bundleLayers: [(ReviewReviewerInstructions.BundlePrefix + org.Label, "Plain org rule.")],
            patches: ReviewPromptPatchSet.From([Bundle(ReviewLayerKinds.Org, "org", OrgSha, new() { ["prompts/reviewer.md"] = "Plain org rule." }),
                Bundle(ReviewLayerKinds.Team, "acme/payments", TeamSha, new() { ["prompts/x.patch.md"] = "---\nextends: reviewer\n---\nTeam addition.\n" })]));
        plain.Section.ReplaceLineEndings("\n").ShouldContain("Plain org rule.\n\nTeam addition.");
        plain.Prompt!.Patches.Single().Op.ShouldBe("extends");

        // Patch files that cannot apply are reported, never ignored.
        ReviewPromptPatchFile.Parse("@append x\ny\n", "team t@1", 1, "a.patch.md").Problem.ShouldNotBeNull().ShouldContain("front matter");
        ReviewPromptPatchFile.Parse("---\npatches: nonsense\n---\n@append x\ny\n", "team t@1", 1, "b.patch.md").Problem.ShouldNotBeNull().ShouldContain("not a prompt");
        ReviewPromptPatchFile.Parse("---\npatches: reviewer\n---\n@remove x\ny\n", "team t@1", 1, "c.patch.md").Problem.ShouldNotBeNull().ShouldContain("takes no text");
        ReviewPromptPatchFile.Parse("---\npatches: reviewer\n---\nstray\n@append x\ny\n", "team t@1", 1, "d.patch.md").Problem.ShouldNotBeNull().ShouldContain("before the first operation");
        var unknown = ReviewPromptPatchFile.Parse("---\npatches: check:SEED-0001\n---\n@prepend prompt\nFirst.\n", "team t@1", 1, "e.patch.md");
        (unknown.Target, unknown.Ops.Single().Op, unknown.Problem).ShouldBe(("check:SEED-0001", "prepend", null));

        // Settings: the instance lock list is checked at startup.
        ReviewLayerSettings.IsLockAnchor("do-not-flag").ShouldBeTrue();
        ReviewLayerSettings.IsLockAnchor("reviewer-brief#severity-rubric").ShouldBeTrue();
        ReviewLayerSettings.IsLockAnchor("check:SEED-0001#prompt").ShouldBeTrue();
        new ReviewLayerSettings { LockAnchors = ["bogus#x", "../x"] }.Problems().Count.ShouldBe(2);
    }

    [Test]
    public async Task Check_patches_apply_by_section_anchor_in_layer_order_and_a_template_copy_replaces_what_is_below_it()
    {
        const string payCheck = """
            ---
            id: PAY-0001
            title: Money is never a float
            severity: major
            ---
            # @model: Selector
            Does the change handle money amounts?
            # @model: Prompt
            Flag float or double money amounts.
            # @humans: Why
            Money.
            """;
        var org = Bundle(ReviewLayerKinds.Org, "org", OrgSha, new() { ["checks/payments/PAY-0001.md"] = payCheck });
        var team = Bundle(ReviewLayerKinds.Team, "acme/payments", TeamSha, new()
        {
            ["prompts/pay.patch.md"] = "---\npatches: check:PAY-0001\n---\n@append prompt\nAlso flag rounding without MidpointRounding.\n",
            ["prompts/seed.patch.md"] = "---\npatches: check:seed-0001\n---\n@prepend prompt\nTeam first: read the money path.\n",
            ["prompts/missing.patch.md"] = "---\npatches: check:NOPE-0001\n---\n@append prompt\nx\n",
        });
        var catalogue = new ReviewCheckCatalogue(Options.Create(new ReviewSettings()), NullLogger<ReviewCheckCatalogue>.Instance);
        var binding = new CodeHostBinding(new ScriptedCodeHost(), new CodeHostTarget("github", ReviewHost.GitHub, "acme/widgets", 7));
        var unpatched = (await catalogue.LoadAsync(binding, OrgSha, CancellationToken.None, bundles: [org])).Checks.ToDictionary(c => c.Id);

        var set = await catalogue.LoadAsync(binding, OrgSha, CancellationToken.None, bundles: [org, team]);

        var pay = set.Checks.Single(c => c.Id == "PAY-0001");
        pay.Section(ReviewCheck.ModelAudience, "Prompt")!.Body.ReplaceLineEndings("\n")
            .ShouldBe("Flag float or double money amounts.\nAlso flag rounding without MidpointRounding.");
        pay.Section(ReviewCheck.ModelAudience, "Selector")!.Body.ShouldBe("Does the change handle money amounts?");
        pay.PromptHash.ShouldNotBe(unpatched["PAY-0001"].PromptHash);
        pay.PatchedBy.ShouldNotBeNull().ShouldContain($"prompt patched by {team.Label} (append prompt)");
        var seed = set.Checks.Single(c => c.Id == "SEED-0001");
        seed.Section(ReviewCheck.ModelAudience, "Prompt")!.Body.ShouldStartWith("Team first: read the money path.");
        seed.Section(ReviewCheck.ModelAudience, "Examples")!.Body.ShouldBe(unpatched["SEED-0001"].Section(ReviewCheck.ModelAudience, "Examples")!.Body);
        set.Problems.ShouldContain(p => p.Contains("check:NOPE-0001") && p.Contains("not defined"));
        set.Prompts.Select(p => (p.Target, p.Conflict)).ShouldBe([("check:NOPE-0001", true), ("check:PAY-0001", false), ("check:seed-0001", false)]);
        set.Prompts.Single(p => p.Target == "check:PAY-0001").Sections.Single(s => s.Anchor == "prompt").PatchedBy.ShouldBe([$"append by {team.Label}"]);
        set.Sources.ShouldContain("patched by layers");

        // A state template: the instance's, replaced whole by the org's copy, then patched by the team (in layer order).
        var resolution = new ReviewPromptResolution(ReviewPromptTargets.Template("packs"), ReviewPromptPatchSet.From([org,
            Bundle(ReviewLayerKinds.Team, "acme/payments", TeamSha, new() { ["prompts/packs.patch.md"] = "---\npatches: template:packs\n---\n@append notes\nTeam note.\n" })]));
        resolution.Add("instance", ReviewPromptAnchors.Parse("Instance {{pr.title}}\n{{!-- @section: notes --}}\nInstance note.\n", "instance"));
        resolution.Replace(org.Label, ReviewPromptAnchors.Parse("Org {{pr.title}}\n{{!-- @section: notes --}}\nOrg note.\n", org.Label));
        resolution.ApplyRemaining();
        var template = resolution.Documents.Single().Doc;
        ReviewPromptAnchors.Strip(template.RenderMarked()).ShouldBe("Org {{pr.title}}\nOrg note.\nTeam note.\n");
        template.RenderMarked().ShouldContain("{{!-- @section: notes --}}", Case.Sensitive, "the resolved template keeps its anchors; rendering drops them");
    }

    private static Task<ReviewerInstructions> Instructions(IReadOnlyList<ReviewBundle> bundles, ReviewPromptPatchSet set) =>
        ReviewReviewerInstructions.LoadAsync(null, new ScriptedCodeHost(), Target(), "", CancellationToken.None,
            bundleLayers: bundles.Where(b => b.Kind != ReviewLayerKinds.Repo)
                .Select(b => (ReviewReviewerInstructions.BundlePrefix + b.Label, b.File(ReviewBundleLayout.ReviewerPrompt) ?? "")).ToList(),
            patches: set);

    /// <summary>The policy part of a pack's spans as the packs step lays them (gaps are plain <c>policy</c>).</summary>
    private static List<ReviewPromptSpan> PolicySpans(ReviewerInstructions instructions)
    {
        var spans = new List<ReviewPromptSpan>();
        var cursor = 0;
        foreach (var span in instructions.SectionSpans!.OrderBy(s => s.Start))
        {
            if (span.Start > cursor)
                spans.Add(new("policy", cursor, span.Start - cursor));
            spans.Add(span);
            cursor = span.Start + span.Length;
        }

        if (instructions.Section.Length > cursor)
            spans.Add(new("policy", cursor, instructions.Section.Length - cursor));
        return spans;
    }

    private static CodeHostTarget Target() => new("github", ReviewHost.GitHub, "acme/widgets");

    private static string Check(string prompt) => "---\nid: X-0001\ntitle: X\nseverity: minor\n---\n# @model: Prompt\n" + prompt;

    private static ReviewAgentRequest Request() => new(Guid.Parse("11111111-2222-3333-4444-555555555555"), 2, 1, "correctness", "the pack", "abcdef0123456789",
        ["SEED-0001"], "acme/widgets", 7, new string('b', 40), 1);

    private static ReviewBundle Bundle(string kind, string name, string sha, Dictionary<string, string> files) =>
        new(kind, name, ReviewHost.GitHub, "acme/review-config", kind, sha, true, null, files, []);

    /// <summary>The brief ahead of the pack exactly as it was built before GitHub #176.</summary>
    private static string OldBriefHead(ReviewAgentRequest request, bool hasCheckout)
    {
        var subject = request.PrNumber is { } n ? $"{request.Repo} PR #{n}" : request.Repo;
        return new StringBuilder()
            .Append("Review ").Append(subject).Append(" at ").Append(request.HeadSha).Append(" for the Antiphon review engine (run ")
            .Append(request.RunId.ToString("D")).Append(", iteration ").Append(request.Iteration).Append(", round ").Append(request.Round)
            .AppendLine(").")
            .AppendLine()
            .AppendLine(hasCheckout
                ? "This is a read-only code review. Your worktree is checked out at the reviewed head. Do not edit, commit or push,"
                : "This is a read-only code review. No checkout of the repository is available: your folder is empty and the context pack below is all you have. Do not edit, commit or push,")
            .AppendLine("do not build or run tests, and do not delegate. The pipeline review rules about checkpoints, review evidence and")
            .AppendLine("landing do not apply to this task: its only output is the review-findings document described below.")
            .AppendLine()
            .AppendLine("Read the context pack: the PR, the diff, the outstanding findings, and your group's checks with their prompts.")
            .AppendLine(hasCheckout
                ? "Open any file in the worktree you need, and list each one you read beyond the pack in the context record."
                : "Review from the pack alone and leave the context record out; mark a check unverified when it needs code the pack does not show.")
            .AppendLine("Anchor each finding on one line copied verbatim from the file at the reviewed head. Do not re-report the")
            .AppendLine("outstanding findings the pack lists. Your reviewer group and its assigned checks follow the context pack.")
            .AppendLine()
            .AppendLine("Your final message must contain the answer:")
            .AppendLine(AbfTemplates.ReviewFindings)
            .AppendLine("After `=== end` you may add the usual report ending; nothing before the document is read.")
            .AppendLine()
            .ToString();
    }
}
