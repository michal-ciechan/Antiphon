using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Cache;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #177: the per-item provenance lock of layer overrides (prompt anchors, workflow nodes, checks and their fields) in
/// <c>sources.lock</c>, the drift states (current, drifted-clean, drifted-touched, conflict), what a run does about each (the new
/// upstream, the last merged result, the last good result), the per-kind hashes on the stamp and in the model-call cache key, and the
/// layers report behind <c>GET /api/review-layers</c>.
/// </summary>
[Category("Unit")]
public partial class ReviewLayerDriftTests
{
    private const string OrgPin = "a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0";
    private const string OrgTip = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1";
    private const string TeamPin = "b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1";
    private const string BillingPin = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";
    private const string BaseSha = "d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3";

    private static readonly WorkflowDefinition Default = ReviewWorkflowYaml.LoadDefault();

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

    private const string TeamBullet = "- Generated client code under `**/Generated/**`.";

    private static readonly Dictionary<string, string> TeamOverrides = new()
    {
        ["prompts/append.patch.md"] = $"---\npatches: reviewer\n---\n@append do-not-flag\n{TeamBullet}\n",
        ["prompts/replace.patch.md"] = "---\npatches: reviewer\n---\n@replace severity-rubric\n## Severity\nBlocker only for data loss.\n",
    };

    [Test]
    public void A_lock_written_by_Antiphon_round_trips_its_items_texts_merges_and_the_system_version()
    {
        var orgFiles = new Dictionary<string, string> { ["prompts/reviewer.md"] = OrgReviewer };
        var teamFiles = new Dictionary<string, string>(TeamOverrides)
        {
            ["workflow.yaml"] = "extends: pr-review\nset:\n  \"verify.onFailure\": stop\n",
            ["checks.patch.yaml"] = "change:\n  SEED-0001: { severity: minor }\n",
        };
        var upstream = ReviewLayerUpstream.Of("org", orgFiles, new ReviewLayerSystem(Default, Seeds()));
        var (items, texts) = ReviewLayerDrift.Lock(teamFiles, upstream);
        var text = ReviewBundleLock.Write(new Dictionary<string, ReviewBundlePin> { ["org"] = new("acme/review-config", "company", "main", OrgPin) },
            "org", OrgPin, OrgTip, "agent", "top-tier", 0.92, "auto", previous: ReviewLayerLock.Parse(
                "merges:\n  - { parent: org, from: x, to: y, method: agent, confidence: 0.9, approvedBy: \"auto\" }\n"), items: items, texts: texts);

        var parsed = ReviewLayerLock.Parse(text);

        parsed.Parents["org"].Sha.ShouldBe(OrgTip, "the parent moves to the commit merged onto");
        parsed.SystemVersion.ShouldNotBeNullOrWhiteSpace();
        parsed.Merges.Select(m => (m.From, m.To)).ShouldBe([("x", "y"), (OrgPin, OrgTip)], "earlier merges are kept");
        parsed.Merges[1].Confidence.ShouldBe(0.92);
        parsed.Items.Keys.ShouldBe(["checks.patch.yaml", "prompts/append.patch.md", "prompts/replace.patch.md", "workflow.yaml"]);

        var append = parsed.Item("prompts/append.patch.md").ShouldNotBeNull();
        (append.Kind, append.Patches, append.BaseLayer).ShouldBe((ReviewLockItem.PromptKind, "reviewer", "org"));
        append.Parts.Keys.ShouldBe(["do-not-flag"]);
        parsed.Text(append.Parts["do-not-flag"]).ShouldNotBeNull().ReplaceLineEndings("\n")
            .ShouldBe("## Do not flag\n- Missing XML docs.\n\n", "the section as last merged, for a run to keep");
        append.ResolvedHash.ShouldNotBeNull();

        var workflow = parsed.Item("workflow.yaml").ShouldNotBeNull();
        workflow.Parts.Keys.ShouldBe(["verify"]);
        workflow.BaseHash.ShouldBe(ReviewLayerDrift.GraphHash(Default));
        ReviewLayerDrift.NodeFromText(parsed.Text(workflow.Parts["verify"])!).ShouldNotBeNull().Id.ShouldBe("verify");

        var checks = parsed.Item("checks.patch.yaml").ShouldNotBeNull();
        checks.Parts.Keys.ShouldBe(["SEED-0001"]);
        checks.Part("seed-0001").ShouldBe(checks.Parts["SEED-0001"], "check ids match case-insensitively");

        // The lock writes back to the same text, and GitHub #176's per-anchor map is still read.
        parsed.Write().ShouldBe(text);
        ReviewLayerLock.Parse("anchors:\n  \"reviewer#do-not-flag\": ABC\n").AnchorHash("reviewer", "do-not-flag").ShouldBe("abc");
        ReviewLayerLock.Parse("not: [valid").ShouldBe(ReviewLayerLock.Empty);
    }

    [Test]
    public async Task Upstream_changing_only_untouched_sections_is_drifted_clean_and_runs_use_the_new_upstream_text()
    {
        var team = LockedTeam(new Dictionary<string, string> { ["prompts/reviewer.md"] = OrgReviewer });

        // Nothing moved: every item is current.
        var same = Bundle(ReviewLayerKinds.Org, "org", OrgPin, new() { ["prompts/reviewer.md"] = OrgReviewer });
        var current = (await Instructions([same, team])).Prompt.ShouldNotBeNull();
        current.Items.Select(i => (i.File, i.State)).ShouldBe(
            [("prompts/append.patch.md", ReviewDriftStates.Current), ("prompts/replace.patch.md", ReviewDriftStates.Current)]);

        // The org rewords legacy-hints, which no patch touches: drifted-clean, and the run uses the new upstream text.
        var reworded = Bundle(ReviewLayerKinds.Org, "org", OrgTip, new() { ["prompts/reviewer.md"] = OrgReviewer.Replace("Old hints.", "New hints.", StringComparison.Ordinal) });
        var instructions = await Instructions([reworded, team]);
        var prompt = instructions.Prompt.ShouldNotBeNull();
        prompt.Items.ShouldAllBe(i => i.State == ReviewDriftStates.DriftedClean && i.Action == ReviewDriftStates.AppliedToNew);
        prompt.Items.SelectMany(i => i.Parts).ShouldAllBe(p => p.State == ReviewLayerItemPart.Same);
        var section = instructions.Section.ReplaceLineEndings("\n");
        section.ShouldContain("New hints.");
        section.ShouldContain($"- Missing XML docs.\n{TeamBullet}\n");
        section.ShouldContain("Blocker only for data loss.");

        var stamp = ReviewConfigBundleStamp.Of([reworded, team], "acme/payments", [], []).WithPrompt(prompt);
        stamp.Items.ShouldNotBeNull().Count.ShouldBe(2);
        stamp.Drift.ShouldBeNull("drifted-clean does not flag the run");
        stamp.DriftLine().ShouldBeEmpty();
    }

    [Test]
    public async Task Upstream_changing_patched_sections_is_drifted_touched_runs_keep_the_last_merged_text_and_a_re_merge_is_requested()
    {
        var team = LockedTeam(new Dictionary<string, string> { ["prompts/reviewer.md"] = OrgReviewer });
        // The org rewrites do-not-flag (the team appends to it) and severity-rubric (the team replaces it).
        var changed = Bundle(ReviewLayerKinds.Org, "org", OrgTip, new()
        {
            ["prompts/reviewer.md"] = OrgReviewer.Replace("- Missing XML docs.", "- Missing XML docs or comments.", StringComparison.Ordinal)
                .Replace("Blocker for anything that breaks the build.", "Blocker for any outage.", StringComparison.Ordinal),
        });

        var instructions = await Instructions([changed, team]);

        var prompt = instructions.Prompt.ShouldNotBeNull();
        var append = prompt.Items.Single(i => i.File == "prompts/append.patch.md");
        append.State.ShouldBe(ReviewDriftStates.DriftedTouched);
        append.Parts.ShouldHaveSingleItem().State.ShouldBe(ReviewLayerItemPart.Changed);
        append.Action.ShouldNotBeNull().ShouldStartWith(ReviewDriftStates.KeptLastMerged);
        prompt.Items.Single(i => i.File == "prompts/replace.patch.md").State.ShouldBe(ReviewDriftStates.DriftedTouched);
        prompt.Patches.Single(p => p.Anchor == "do-not-flag").KeptLastMerged.ShouldBe(true);

        // The run keeps the last merged text of the touched section until a merge is accepted.
        var section = instructions.Section.ReplaceLineEndings("\n");
        section.ShouldContain($"## Do not flag\n- Missing XML docs.\n{TeamBullet}\n");
        section.ShouldNotContain("or comments");
        section.ShouldContain("Blocker only for data loss.");
        section.ShouldNotContain("Blocker for any outage.");

        // The stamp flags the run and names the watched upstream whose re-merge it requests.
        var stamp = ReviewConfigBundleStamp.Of([changed, team], "acme/payments", [], []).WithPrompt(prompt);
        var flagged = stamp.Items.ShouldNotBeNull().Where(i => ReviewDriftStates.Flags(i.State)).ToList();
        flagged.Count.ShouldBe(2);
        flagged.ShouldAllBe(i => i.ReMerge == "layer-team-acme-payments-from-org");
        stamp.Drift.ShouldNotBeNull().Count.ShouldBe(2);
        stamp.DriftLine().ShouldContain("drifted-touched [do-not-flag changed]");
        ReviewConfigBundleStamp.Read(stamp.ToJson()).ShouldNotBeNull().Items.ShouldNotBeNull().Count.ShouldBe(2, "the items are on the stored stamp");

        // With no last merged text in the lock (a GitHub #176 anchors-only lock) the patch applies to the new upstream and says so.
        var anchorsOnly = Bundle(ReviewLayerKinds.Team, "acme/payments", TeamPin, new(TeamOverrides)
        {
            ["sources.lock"] = ReviewBundleLock.Write(new Dictionary<string, ReviewBundlePin> { ["org"] = new("acme/review-config", "company", "main", OrgPin) },
                "org", OrgPin, OrgPin, "agent", null, 1, "auto",
                ReviewPromptLockHashes.Of(TeamOverrides, new Dictionary<string, string> { ["prompts/reviewer.md"] = OrgReviewer })),
        });
        var fallback = await Instructions([changed, anchorsOnly]);
        fallback.Prompt!.Items.Single(i => i.File == "prompts/append.patch.md").Action.ShouldBe(ReviewDriftStates.NoLastMerged);
        fallback.Section.ShouldContain("or comments");

        // The org removes the anchor: a conflict; the run keeps the last good prompt (as GitHub #176) and is flagged.
        var removed = Bundle(ReviewLayerKinds.Org, "org", OrgTip, new()
        {
            ["prompts/reviewer.md"] = OrgReviewer.Replace("<!-- @section: do-not-flag -->\n", "", StringComparison.Ordinal)
                .Replace("<!-- @section: do-not-flag -->\r\n", "", StringComparison.Ordinal),
        });
        var conflicted = await Instructions([removed, team]);
        var gone = conflicted.Prompt!.Items.Single(i => i.File == "prompts/append.patch.md");
        (gone.State, gone.Action).ShouldBe((ReviewDriftStates.Conflict, ReviewDriftStates.LastGood));
        gone.Parts.Single().State.ShouldBe(ReviewLayerItemPart.Gone);
        conflicted.Section.ShouldNotContain(TeamBullet);
    }

    [Test]
    public void Upstream_removing_a_node_a_repo_overlay_overrides_is_a_conflict_and_runs_use_the_last_good_graph()
    {
        const string repoLabel = "repo@d3d3d3d3d3d3";
        const string orgLabel = "org org@a1a1a1a1a1a1";
        const string repoOverlay = "extends: pr-review\nset:\n  \"verify.repoTag\": repo\n  \"conventions.onFailure\": continue\n";
        var texts = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var item = ReviewLayerDrift.WorkflowLock(repoOverlay, Default, "org", texts);
        var repoLock = new ReviewLayerLock(new Dictionary<string, ReviewBundlePin>(), new Dictionary<string, ReviewLockItem> { ["workflow.yaml"] = item },
            [], new Dictionary<string, string>(), texts);
        var locks = new Dictionary<string, ReviewLayerLock> { [repoLabel] = repoLock };

        // Nothing upstream changed: current, applied.
        var same = ReviewWorkflowOverlay.ApplyStack(Default, [(repoLabel, repoOverlay)], locks: locks);
        same.Items.ShouldHaveSingleItem().State.ShouldBe(ReviewDriftStates.Current);
        same.Effective.Node("verify")!.StringParam("repoTag").ShouldBe("repo");

        // The org tunes another node: drifted-clean, the overlay applies to the new upstream.
        var clean = ReviewWorkflowOverlay.ApplyStack(Default,
            [(orgLabel, "extends: pr-review\nset:\n  \"categorise.description\": \"Org categorise.\"\n"), (repoLabel, repoOverlay)], locks: locks);
        var cleanItem = clean.Items.Single(i => i.Layer == repoLabel);
        (cleanItem.State, cleanItem.Action).ShouldBe((ReviewDriftStates.DriftedClean, ReviewDriftStates.AppliedToNew));
        clean.Items.Single(i => i.Layer == orgLabel).State.ShouldBe(ReviewDriftStates.Unlocked, "the org's overlay has no lock");
        clean.Effective.Node("categorise")!.Description.ShouldBe("Org categorise.");

        // The org changes verify, which the repo overlay sets a field of: drifted-touched, verify stays as last merged plus the override.
        var touched = ReviewWorkflowOverlay.ApplyStack(Default,
            [(orgLabel, "extends: pr-review\nset:\n  \"verify.description\": \"Org verify.\"\n"), (repoLabel, repoOverlay)], locks: locks);
        var touchedItem = touched.Items.Single(i => i.Layer == repoLabel);
        touchedItem.State.ShouldBe(ReviewDriftStates.DriftedTouched);
        touchedItem.Parts.Single(p => p.Name == "verify").State.ShouldBe(ReviewLayerItemPart.Changed);
        touchedItem.Action.ShouldNotBeNull().ShouldContain("nodes verify");
        var verify = touched.Effective.Node("verify").ShouldNotBeNull();
        verify.Description.ShouldBe(Default.Node("verify")!.Description, "the last merged definition of the touched node");
        verify.StringParam("repoTag").ShouldBe("repo");
        touched.StoppedAt.ShouldBeNull();

        // The org removes conventions, which the repo overlay overrides: a conflict; the run uses the last good graph and shows it.
        var removed = ReviewWorkflowOverlay.ApplyStack(Default,
            [(orgLabel, "extends: pr-review\nskip: [conventions]\n"), (repoLabel, repoOverlay)], locks: locks);
        removed.StoppedAt.ShouldBe(repoLabel);
        var conflict = removed.Items.Single(i => i.Layer == repoLabel);
        conflict.State.ShouldBe(ReviewDriftStates.Conflict);
        conflict.Parts.Single(p => p.Name == "conventions").State.ShouldBe(ReviewLayerItemPart.Gone);
        conflict.Action.ShouldNotBeNull().ShouldStartWith(ReviewDriftStates.LastGood);
        removed.Effective.Node("conventions").ShouldBeNull("the org's change applies");
        removed.Effective.Node("verify")!.Params.ContainsKey("repoTag").ShouldBeFalse("the repo overlay is left out: the last good graph");
        removed.Notes.Last().ShouldContain("was left out");

        // On the run's stamp: flagged, with the line the intake step shows. The repo layer is not watched, so no re-merge is named.
        var stamp = new ReviewConfigBundleStamp([new ReviewConfigBundleEntry("repo", "acme/widgets", ReviewHost.GitHub, "acme/widgets", ".antiphon/review",
            BaseSha, true, null, "h", 1)], null, [], [], "h").WithItems(removed.Items);
        stamp.DriftLine().ShouldContain($"{repoLabel}: workflow.yaml: conflict [conventions gone]");
        stamp.Items!.Single(i => i.Layer == repoLabel).ReMerge.ShouldBeNull();

        // Without locks the stack is exactly GitHub #174's.
        ReviewWorkflowOverlay.ApplyStack(Default, [(repoLabel, repoOverlay)]).Items.ShouldBeEmpty();
    }

    [Test]
    public async Task A_checks_patch_drifts_per_field_and_a_gone_check_is_a_conflict()
    {
        var catalogue = new ReviewCheckCatalogue(Options.Create(new ReviewSettings()), NullLogger<ReviewCheckCatalogue>.Instance);
        var binding = new CodeHostBinding(new ScriptedCodeHost(), new CodeHostTarget("github", ReviewHost.GitHub, "acme/widgets", 7));
        const string teamPatch = "change:\n  SEED-0001: { severity: minor }\n";
        var item = ReviewLayerDrift.ChecksLock(ReviewChecksPatch.Parse(teamPatch, "team", [])!, Seeds(), "org");
        var lockText = new ReviewLayerLock(new Dictionary<string, ReviewBundlePin>(), new Dictionary<string, ReviewLockItem> { ["checks.patch.yaml"] = item },
            [], new Dictionary<string, string>(), new Dictionary<string, string>()).Write();
        var team = Bundle(ReviewLayerKinds.Team, "acme/payments", TeamPin, new() { ["checks.patch.yaml"] = teamPatch, ["sources.lock"] = lockText });

        async Task<(ReviewLayerItemState Item, ReviewCheck Check)> Load(string? orgPatch)
        {
            var org = Bundle(ReviewLayerKinds.Org, "org", OrgTip, orgPatch is null ? new() { ["prompts/reviewer.md"] = "x" } : new() { ["checks.patch.yaml"] = orgPatch });
            var set = await catalogue.LoadAsync(binding, BaseSha, CancellationToken.None, bundles: [org, team]);
            return (set.LayerItems.Single(i => i.Layer == team.Label), set.Checks.Single(c => c.Id == "SEED-0001"));
        }

        (await Load(null)).Item.State.ShouldBe(ReviewDriftStates.Current);
        var clean = await Load("change:\n  SEED-0001: { requiresHuman: true }\n");
        clean.Item.State.ShouldBe(ReviewDriftStates.DriftedClean, "the org changed a field the team does not set");
        clean.Check.RequiresHuman.ShouldBeTrue();
        var touched = await Load("change:\n  SEED-0001: { severity: blocker }\n");
        touched.Item.State.ShouldBe(ReviewDriftStates.DriftedTouched);
        touched.Item.Action.ShouldNotBeNull().ShouldContain("keep the override's values");
        touched.Check.Severity.ShouldBe(ReviewSeverity.Minor, "the patched field keeps its last merged value");
        var other = await Load("disable: [SEED-0002]\n");
        other.Item.State.ShouldBe(ReviewDriftStates.Current, "a change to a check the patch does not name is not drift for it");

        var missing = Bundle(ReviewLayerKinds.Team, "acme/payments", TeamPin, new() { ["checks.patch.yaml"] = "change:\n  NOPE-0001: { severity: minor }\n" });
        var set = await catalogue.LoadAsync(binding, BaseSha, CancellationToken.None, bundles: [missing]);
        var conflict = set.LayerItems.ShouldHaveSingleItem();
        (conflict.State, conflict.Parts.Single().State).ShouldBe((ReviewDriftStates.Conflict, ReviewLayerItemPart.Gone));
    }

    [Test]
    public void Per_kind_hashes_are_on_the_stamp_and_enter_the_model_cache_key_only_for_the_kinds_a_call_reads()
    {
        var org = Bundle(ReviewLayerKinds.Org, "org", OrgPin, new() { ["prompts/reviewer.md"] = "Org rule.", ["workflow.yaml"] = "extends: pr-review\n" });
        var workflowOnly = Bundle(ReviewLayerKinds.Org, "org", OrgTip, new() { ["prompts/reviewer.md"] = "Org rule.", ["workflow.yaml"] = "extends: pr-review\nskip: [conventions]\n" });
        var promptChange = Bundle(ReviewLayerKinds.Org, "org", OrgTip, new() { ["prompts/reviewer.md"] = "Org rule, reworded.", ["workflow.yaml"] = "extends: pr-review\n" });

        var stamp = ReviewConfigBundleStamp.Of([org], null, [], []);
        stamp.Kinds.ShouldNotBeNull().Keys.ShouldBe(ReviewConfigBundleStamp.KindNames);
        stamp.ConfigHash.ShouldNotBeNull().Length.ShouldBe(64);
        var workflowStamp = ReviewConfigBundleStamp.Of([workflowOnly], null, [], []);
        var promptStamp = ReviewConfigBundleStamp.Of([promptChange], null, [], []);
        workflowStamp.ConfigHash.ShouldNotBe(stamp.ConfigHash);
        workflowStamp.Kinds!["prompts"].ShouldBe(stamp.Kinds["prompts"]);
        promptStamp.Kinds!["prompts"].ShouldNotBe(stamp.Kinds["prompts"]);

        string Key(IReadOnlyDictionary<string, string>? kinds, IReadOnlyList<string> read) =>
            ReviewModelCacheKey.Hash(ReviewModelCacheKey.WithConfig(new JsonObject { ["kind"] = "reviewer", ["request"] = "same" }, kinds, read));

        Key(stamp.Kinds, ReviewModelCacheKey.ReviewerKinds).ShouldBe(Key(workflowStamp.Kinds, ReviewModelCacheKey.ReviewerKinds), "a workflow change still hits");
        Key(stamp.Kinds, ReviewModelCacheKey.ReviewerKinds).ShouldNotBe(Key(promptStamp.Kinds, ReviewModelCacheKey.ReviewerKinds), "a prompt change misses");
        Key(stamp.Kinds, ReviewModelCacheKey.PromptKinds).ShouldNotBe(Key(promptStamp.Kinds, ReviewModelCacheKey.PromptKinds));
        Key(null, ReviewModelCacheKey.ReviewerKinds).ShouldBe(ReviewModelCacheKey.Hash(new JsonObject { ["kind"] = "reviewer", ["request"] = "same" }),
            "a run with no bundles keeps today's keys");
        ReviewModelCacheManifest.Build(ReviewModelCacheKey.WithConfig(new JsonObject { ["kind"] = "reviewer" }, stamp.Kinds, ReviewModelCacheKey.ReviewerKinds))
            .Select(c => c.Name).ShouldBe(["config.prompts", "kind"], "GitHub #390: a reviewer is keyed on its own checks, not the checks layer");
    }

    [Test]
    public async Task The_layers_report_lists_bundles_pins_items_and_drift_states_proposes_a_lock_and_asks_for_the_re_merge()
    {
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true };
        host.RefComparisons[("acme/review-config", "main", "main")] = new CodeHostComparison("main", OrgTip, OrgTip, 0, 0, []);
        host.RefComparisons[("acme/review-config", OrgPin, "main")] = new CodeHostComparison(OrgPin, OrgTip, OrgPin, 1, 0,
            [new("company/prompts/reviewer.md", CodeHostFileStatus.Modified, 1, 1)]);
        host.RangeDiffs[("acme/review-config", OrgPin, OrgTip)] = "diff --git a/company/prompts/reviewer.md b/company/prompts/reviewer.md\n";
        host.FileContents[(OrgTip, "company/prompts/reviewer.md")] = OrgReviewer.Replace("- Missing XML docs.", "- Missing XML docs or comments.", StringComparison.Ordinal);
        foreach (var (path, text) in LockedTeam(new Dictionary<string, string> { ["prompts/reviewer.md"] = OrgReviewer }).Files)
            host.FileContents[(TeamPin, "teams/payments/" + path)] = text;
        host.FileContents[(BillingPin, "teams/billing/workflow.yaml")] = "extends: pr-review\nset:\n  \"verify.onFailure\": stop\n";
        var settings = new ReviewSettings
        {
            Layers = new ReviewLayerSettings
            {
                Org = new ReviewBundleSourceSettings { Repo = "acme/review-config", Path = "company", Ref = "main" },
                Teams = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["acme/payments"] = new ReviewBundleSourceSettings { Repo = "acme/review-config", Path = "teams/payments", Sha = TeamPin },
                    ["acme/billing"] = new ReviewBundleSourceSettings { Repo = "acme/review-config", Path = "teams/billing", Sha = BillingPin },
                },
            },
        };
        using var services = Services(host);
        await using var scope = services.CreateAsyncScope();
        var router = scope.ServiceProvider.GetRequiredService<CodeHostRouter>();

        var report = await new ReviewLayerReportService(settings, router, new ReviewLayerSystem(Default, Seeds()), null, TimeProvider.System)
            .ReportAsync(CancellationToken.None);

        report.Bundles.Select(b => (b.Kind, b.Name)).ShouldBe([("org", "org"), ("team", "acme/billing"), ("team", "acme/payments")]);
        var payments = report.Bundles.Single(b => b.Name == "acme/payments");
        payments.State.ShouldBe(ReviewDriftStates.DriftedTouched, "the org's floating ref moved a section the team appends to");
        payments.Locked.ShouldBeTrue();
        payments.SystemVersion.ShouldNotBeNullOrWhiteSpace();
        var pin = payments.Pins.Single(p => p.Parent == "org");
        (pin.LockedSha, pin.UpstreamSha).ShouldBe((OrgPin, OrgTip));
        var append = payments.Items.Single(i => i.File == "prompts/append.patch.md");
        (append.State, append.ReMerge).ShouldBe((ReviewDriftStates.DriftedTouched, "layer-team-acme-payments-from-org"));
        payments.Items.Single(i => i.File == "prompts/replace.patch.md").State.ShouldBe(ReviewDriftStates.DriftedClean, "its own section did not change");
        payments.ProposedLock.ShouldBeNull("a touched drift needs a re-merge, not a new lock");

        // A bundle Antiphon has not locked yet: its overrides are unlocked and the report proposes the lock to commit.
        var billing = report.Bundles.Single(b => b.Name == "acme/billing");
        (billing.State, billing.Locked).ShouldBe((ReviewDriftStates.Unlocked, false));
        var proposed = ReviewLayerLock.Parse(billing.ProposedLock.ShouldNotBeNull());
        proposed.Item("workflow.yaml").ShouldNotBeNull().Parts.Keys.ShouldBe(["verify"]);
        proposed.Parents["org"].Sha.ShouldBe(OrgTip);

        // The watcher runs the same check on its schedule: the flagged item asks for the re-merge, and GET /api/review-sources shows it.
        var watcher = new ReviewSourceWatcher(services.GetRequiredService<IServiceScopeFactory>(), Options.Create(settings), TimeProvider.System,
            NullLogger<ReviewSourceWatcher>.Instance);
        var status = (await watcher.CheckAsync(CancellationToken.None)).Single(s => s.Name == "layer-team-acme-payments-from-org");
        status.State.ShouldBe("moved");
        var scheduled = await watcher.CheckLayersAsync(CancellationToken.None);
        watcher.LayerReport.ShouldBeSameAs(scheduled);
        watcher.ReMergeRequests.Keys.ShouldContain("layer-team-acme-payments-from-org");
        var shown = watcher.Status.Single(s => s.Name == "layer-team-acme-payments-from-org");
        shown.LayerDrift.ShouldNotBeNull().ShouldHaveSingleItem().ShouldContain("prompts/append.patch.md");
        shown.ReMergeRequest.ShouldNotBeNull();
    }

    /// <summary>
    /// GitHub #177 follow-up (found on a live instance): an org and a team bundle registered with a floating <c>Ref</c> (<c>master</c>, no
    /// <c>Sha</c>) were listed and stamped as <c>sha: master</c>. The code host answers the compare of the ref with itself the way GitHub did
    /// (the base commit and merge base are the tip, the head is the ref's name): the ref is resolved to the commit at intake, the run's stamp
    /// (which the effective config shows) and the layers report carry that commit with the ref alongside, the run re-reads the same commit,
    /// and the lock the report proposes pins the org parent to it.
    /// </summary>
    [Test]
    public async Task A_floating_ref_is_resolved_to_its_commit_at_intake_and_stamped_with_the_ref_alongside()
    {
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true };
        host.RefComparisons[("acme/review-config", "master", "master")] = new CodeHostComparison(OrgTip, "master", OrgTip, 0, 0, []);
        host.FileContents[(OrgTip, "company/prompts/reviewer.md")] = OrgReviewer;
        host.FileContents[(OrgTip, "teams/payments/prompts/append.patch.md")] = TeamOverrides["prompts/append.patch.md"];
        var settings = new ReviewSettings
        {
            Layers = new ReviewLayerSettings
            {
                Org = new ReviewBundleSourceSettings { Repo = "acme/review-config", Path = "company", Ref = "master" },
                Teams = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["acme/payments"] = new ReviewBundleSourceSettings { Repo = "acme/review-config", Path = "teams/payments", Ref = "master" },
                },
            },
        };
        using var services = Services(host);
        await using var scope = services.CreateAsyncScope();
        var router = scope.ServiceProvider.GetRequiredService<CodeHostRouter>();

        // Intake: the run's stamp records the commit read, with the ref it floats on.
        var resolver = new ReviewLayerResolver(Options.Create(settings), router, facetSelector: new NoReviewFacetSelector());
        var layers = await resolver.ResolveAsync(new ReviewLayerResolver.Context(ReviewHost.GitHub, "acme/widgets", null, 7, null, null, null, ["src/Pay.cs"],
            Team: "acme/payments"), CancellationToken.None);
        var stamp = layers.Stamp.ShouldNotBeNull();
        stamp.Problems.ShouldBeEmpty();
        stamp.Bundles.Select(b => (b.Kind, b.Sha, b.Ref, b.Pinned)).ShouldBe([("org", OrgTip, "master", false), ("team", OrgTip, "master", false)]);
        stamp.Bundles.Select(ReviewConfigBundleStamp.Label).ShouldBe([$"org org@{OrgTip[..12]}", $"team acme/payments@{OrgTip[..12]}"]);
        var read = ReviewConfigBundleStamp.Read(stamp.ToJson()).ShouldNotBeNull();
        read.Bundles.Select(b => (b.Sha, b.Ref)).ShouldBe([(OrgTip, "master"), (OrgTip, "master")]);
        var problems = new List<string>();
        var again = await resolver.LoadAsync(read, router.Resolve(ReviewHost.GitHub, "acme/widgets", 7, null, null), "", problems, CancellationToken.None);
        problems.ShouldBeEmpty("the run reads its bundles again at the stamped commit, not at wherever the branch is later");
        again.Select(b => b.Hash).ShouldBe(layers.Bundles.Select(b => b.Hash));

        // GET /api/review-layers: each bundle's commit with its ref, the team's org upstream at that commit, and the lock it proposes.
        var report = await new ReviewLayerReportService(settings, router, new ReviewLayerSystem(Default, Seeds()), null, TimeProvider.System)
            .ReportAsync(CancellationToken.None);
        report.Problems.ShouldBeEmpty();
        report.Bundles.Select(b => (b.Kind, b.Ref, b.Sha, b.Pinned)).ShouldBe([("org", "master", OrgTip, false), ("team", "master", OrgTip, false)]);
        var team = report.Bundles.Single(b => b.Kind == ReviewLayerKinds.Team);
        team.State.ShouldBe(ReviewDriftStates.Unlocked);
        var proposed = ReviewLayerLock.Parse(team.ProposedLock.ShouldNotBeNull());
        (proposed.Parents["org"].Ref, proposed.Parents["org"].Sha).ShouldBe(("master", OrgTip));

        // A host that names no commit for the ref: still read at the ref, and said so.
        host.RefComparisons[("acme/review-config", "master", "master")] = new CodeHostComparison("master", "master", "", 0, 0, []);
        var unresolved = await resolver.ResolveAsync(new ReviewLayerResolver.Context(ReviewHost.GitHub, "acme/widgets", null, 7, null, null, null, [],
            Team: "acme/payments"), CancellationToken.None);
        unresolved.Stamp!.Problems.ShouldContain(p => p.Contains("did not resolve Ref master to a commit", StringComparison.Ordinal));
    }

    /// <summary>The team bundle with its overrides and the lock Antiphon writes for them against <paramref name="orgFiles"/> (the org at <see cref="OrgPin"/>).</summary>
    private static ReviewBundle LockedTeam(Dictionary<string, string> orgFiles)
    {
        var (items, texts) = ReviewLayerDrift.Lock(TeamOverrides, ReviewLayerUpstream.Of("org", orgFiles, ReviewLayerSystem.None));
        return Bundle(ReviewLayerKinds.Team, "acme/payments", TeamPin, new(TeamOverrides)
        {
            ["sources.lock"] = ReviewBundleLock.Write(new Dictionary<string, ReviewBundlePin> { ["org"] = new("acme/review-config", "company", "main", OrgPin) },
                "org", OrgPin, OrgPin, "agent", null, 1, "auto", items: items, texts: texts),
        });
    }

    private static IReadOnlyDictionary<string, ReviewCheck> Seeds() =>
        new ReviewCheckCatalogue(Options.Create(new ReviewSettings()), NullLogger<ReviewCheckCatalogue>.Instance).LoadLocal().Checks
            .ToDictionary(c => c.Id, c => c, StringComparer.OrdinalIgnoreCase);

    private static Task<ReviewerInstructions> Instructions(IReadOnlyList<ReviewBundle> bundles) =>
        ReviewReviewerInstructions.LoadAsync(null, new ScriptedCodeHost(), new CodeHostTarget("github", ReviewHost.GitHub, "acme/widgets"), "",
            CancellationToken.None,
            bundleLayers: bundles.Where(b => b.Kind != ReviewLayerKinds.Repo)
                .Select(b => (ReviewReviewerInstructions.BundlePrefix + b.Label, b.File(ReviewBundleLayout.ReviewerPrompt) ?? "")).ToList(),
            patches: ReviewPromptPatchSet.From(bundles));

    private static ReviewBundle Bundle(string kind, string name, string sha, Dictionary<string, string> files) =>
        new(kind, name, ReviewHost.GitHub, "acme/review-config", kind, sha, true, null, files, []);

    private static ServiceProvider Services(ScriptedCodeHost host) =>
        new ServiceCollection()
            .AddSingleton<ICodeHost>(host)
            .AddSingleton(Options.Create(new ReviewCodeHostSettings
            {
                Hosts = new(StringComparer.OrdinalIgnoreCase) { [ReviewCodeHostSettings.DefaultGitHubHostId] = new ReviewCodeHost() },
            }))
            .AddScoped<CodeHostRouter>()
            .BuildServiceProvider();
}
