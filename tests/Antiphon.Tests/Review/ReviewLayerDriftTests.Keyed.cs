using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2338 S3: keyed files (<c>policy.yaml</c>, <c>models.yaml</c>) and whole copies of a parent check or template are lock items too.
/// The recorded lock is the authority for what the layer was written against; the parent at the historical commit only fills an entry the
/// lock does not record.
/// </summary>
public partial class ReviewLayerDriftTests
{
    private const string KeyedTeamRoot = "teams/payments";
    private const string KeyedReMerge = "layer-team-acme-payments-from-org";

    /// <summary>
    /// V-3: three distinct values for one overridden policy part: 0.7 as the lock records it, 0.75 at the historical parent commit and 0.9 in the new
    /// parent. The merge request carries the recorded text, the report and the request name the same part, and the proposed lock round-trips.
    /// </summary>
    [Test]
    public async Task C2338_Recorded_part_beats_reconstructed_parent()
    {
        var recorded = ReviewLayerDrift.Sha("0.7");
        var host = KeyedHost(
            orgAtPin: "approval:\n  blockMinConfidence: 0.75\n  other: x\n",
            orgAtTip: "approval:\n  blockMinConfidence: 0.9\n  other: x\n",
            team: new()
            {
                ["policy.yaml"] = "approval:\n  blockMinConfidence: 0.6\n",
                ["sources.lock"] = "parents:\n"
                    + $"  org: {{ repo: acme/review-config, path: company, ref: main, sha: {OrgPin} }}\n"
                    + "items:\n"
                    + "  policy.yaml:\n"
                    + $"    base: {{ layer: org, hash: {ReviewLayerDrift.Sha("org policy as merged")}, keys: {{ approval.blockMinConfidence: {recorded} }} }}\n"
                    + "texts:\n"
                    + $"  {recorded}: \"0.7\"\n",
            });
        var agent = new KeyedMergeAgent(new ReviewLayerMergeProposal(new Dictionary<string, string> { ["policy.yaml"] = "approval:\n  blockMinConfidence: 0.65\n" },
            0.95, [], "Kept the team's stricter bar below the new org value."));
        var settings = KeyedSettings();
        using var services = KeyedServices(host, agent);
        var watcher = new ReviewSourceWatcher(services.GetRequiredService<IServiceScopeFactory>(), Options.Create(settings), TimeProvider.System,
            NullLogger<ReviewSourceWatcher>.Instance);
        (await watcher.CheckAsync(CancellationToken.None)).Single(s => s.Name == KeyedReMerge).State.ShouldBe("moved");

        var draft = await watcher.ReMergeAsync(KeyedReMerge, CancellationToken.None);

        var item = agent.Requests.ShouldHaveSingleItem().Items.ShouldHaveSingleItem();
        (item.File, item.Kind, item.State).ShouldBe(("policy.yaml", "keyed", ReviewDriftStates.DriftedTouched));
        var part = item.Parts.ShouldHaveSingleItem();
        part.Name.ShouldBe("approval.blockMinConfidence");
        part.LockedText.ShouldBe("0.7", "the old text the lock records wins over the parent at the historical commit (0.75)");
        part.LockedHash.ShouldBe(recorded);
        (part.NewHash, part.NewText).ShouldBe((ReviewLayerDrift.Sha("0.9"), "0.9"));
        item.Override.ShouldBe("approval:\n  blockMinConfidence: 0.6\n");

        // The layers report reads the same lock against the org now and names the same part.
        await using var scope = services.CreateAsyncScope();
        var report = await new ReviewLayerReportService(settings, scope.ServiceProvider.GetRequiredService<CodeHostRouter>(), ReviewLayerSystem.None, null,
            TimeProvider.System).ReportAsync(CancellationToken.None);
        var reported = report.Bundles.Single(b => b.Name == "acme/payments").Items.Single(i => i.File == "policy.yaml");
        (reported.Kind, reported.State).ShouldBe(("keyed", ReviewDriftStates.DriftedTouched));
        reported.Parts.Select(p => (p.Name, p.Locked, p.Now)).ShouldBe([("approval.blockMinConfidence", recorded, ReviewLayerDrift.Sha("0.9"))]);

        // The proposal's lock records the part against the new parent with its text, and Antiphon writes the same bytes back.
        var lockText = draft.Files.ShouldNotBeNull()["sources.lock"];
        var written = ReviewLayerLock.Parse(lockText);
        written.Parents["org"].Sha.ShouldBe(OrgTip);
        var keyed = written.Item("policy.yaml").ShouldNotBeNull();
        (keyed.Kind, keyed.BaseLayer).ShouldBe(("keyed", "org"));
        keyed.Parts.Keys.ShouldBe(item.Parts.Select(p => p.Name).ToList(), "report, request and lock agree on the part identities");
        keyed.Parts["approval.blockMinConfidence"].ShouldBe(ReviewLayerDrift.Sha("0.9"));
        written.Text(keyed.Parts["approval.blockMinConfidence"]).ShouldBe("0.9");
        written.Write().ShouldBe(lockText);
        ReviewLayerLock.Parse(written.Write()).Write().ShouldBe(lockText);
    }

    /// <summary>
    /// G-8: a part id quotes a literal key with a dot or a glob, so a nested <c>a: { b }</c> beside a literal <c>"a.b"</c> is its own part; values
    /// compare canonically (key order, line endings, <c>1.0</c> for <c>1</c>, a route mapping's field order, a category's case), and Antiphon
    /// writes the same lock bytes for a byte-equivalent parent.
    /// </summary>
    [Test]
    public void C2338_Lock_escapes_literal_keys_and_normalizes_canonical_values()
    {
        const string policyV1 = "\"a.b\": 1\na:\n  b: 2\nskip:\n  paths: [\"docs/**\"]\n";
        const string modelsV1 = "paths:\n  \"src/**\": { tier: cheap, fallback: cheap }\ncategories:\n  security: cheap\n";
        var team = new Dictionary<string, string>
        {
            ["policy.yaml"] = "\"a.b\": 5\nskip:\n  paths: [\"gen/**\"]\n",
            ["models.yaml"] = "paths:\n  \"src/**\": deep\ncategories:\n  Security: deep\n",
        };

        var (items, texts) = ReviewLayerDrift.Lock(team, KeyedUpstream(new() { ["policy.yaml"] = policyV1, ["models.yaml"] = modelsV1 }));
        var lockText = KeyedLock(items, texts);
        var locks = ReviewLayerLock.Parse(lockText);

        var policy = locks.Item("policy.yaml").ShouldNotBeNull();
        policy.Kind.ShouldBe(ReviewLockItem.KeyedKind);
        policy.Parts.Keys.ShouldBe(["\"a.b\"", "skip.paths"], "the literal dotted key is quoted, apart from any nested a.b");
        locks.Text(policy.Parts["\"a.b\""]).ShouldBe("1");
        locks.Text(policy.Parts["skip.paths"]).ShouldBe("[\"docs/**\"]", "a sequence is one value");
        var models = locks.Item("models.yaml").ShouldNotBeNull();
        models.Parts.Keys.ShouldBe(["categories.security", "paths.\"src/**\""]);
        locks.Text(models.Parts["paths.\"src/**\""]).ShouldBe("{\"fallback\":\"cheap\",\"tier\":\"cheap\"}", "a model route is one canonical value");
        lockText.ShouldContain("\"\\\"a.b\\\"\": ");
        locks.Write().ShouldBe(lockText, "the lock writes back to the same bytes");

        // The org changes the nested a.b and adds a route under a longer glob: neither is a part the team sets, so both items are drifted-clean.
        var moved = ReviewLayerDrift.Detect("team", team, KeyedUpstream(new()
        {
            ["policy.yaml"] = policyV1.Replace("  b: 2", "  b: 3", StringComparison.Ordinal),
            ["models.yaml"] = "paths:\n  \"src/**\": { tier: cheap, fallback: cheap }\n  \"src/**/*.cs\": deep\ncategories:\n  security: cheap\n",
        }), locks);
        moved.Select(i => (i.File, i.State)).ShouldBe([("policy.yaml", ReviewDriftStates.DriftedClean), ("models.yaml", ReviewDriftStates.DriftedClean)]);
        moved.SelectMany(i => i.Parts).ShouldAllBe(p => p.State == ReviewLayerItemPart.Same);

        // A byte-equivalent parent (CRLF, reordered keys, 1.0, a reordered route, an upper-case category) is current and locks to the same bytes.
        var equivalent = new Dictionary<string, string>
        {
            ["policy.yaml"] = "skip:\r\n  paths: [ \"docs/**\" ]\r\na:\r\n  b: 2.0\r\n\"a.b\": 1.0\r\n",
            ["models.yaml"] = "categories:\r\n  SECURITY: cheap\r\npaths:\r\n  'src/**': {fallback: cheap, tier: cheap}\r\n",
        };
        ReviewLayerDrift.Detect("team", team, KeyedUpstream(equivalent), locks).ShouldAllBe(i => i.State == ReviewDriftStates.Current);
        var (sameItems, sameTexts) = ReviewLayerDrift.Lock(team, KeyedUpstream(equivalent));
        KeyedLock(sameItems, sameTexts).ShouldBe(lockText);
    }

    /// <summary>
    /// Alias and count entries are parts of <c>models.yaml</c>: an org change to a route the team does not set is drifted-clean, while an org change
    /// to the team's reviewer count, or an org alias the team's alias now collides with (recorded absent), is touched.
    /// </summary>
    [Test]
    public void C2338_Changed_alias_or_count_is_touched_and_a_parent_only_change_is_clean()
    {
        var team = new Dictionary<string, string> { ["models.yaml"] = "tiers:\n  audit: deep\nreviewerCounts:\n  deep: 2\n" };
        const string orgV1 = "reviewerCounts:\n  deep: 1\ncategories:\n  security: deep\n";
        var (items, texts) = ReviewLayerDrift.Lock(team, KeyedUpstream(new() { ["models.yaml"] = orgV1 }));
        items["models.yaml"].Parts.ShouldBe(new Dictionary<string, string>
        {
            ["reviewerCounts.deep"] = ReviewLayerDrift.Sha("1"), ["tiers.audit"] = ReviewLockItem.Absent,
        });
        var locks = ReviewLayerLock.Parse(KeyedLock(items, texts));

        ReviewLayerItemState Against(string org) =>
            ReviewLayerDrift.Detect("team", team, KeyedUpstream(new() { ["models.yaml"] = org }), locks).ShouldHaveSingleItem();

        Against(orgV1).State.ShouldBe(ReviewDriftStates.Current);
        Against(orgV1.Replace("security: deep", "security: cheap", StringComparison.Ordinal)).State.ShouldBe(ReviewDriftStates.DriftedClean);
        var count = Against(orgV1.Replace("deep: 1", "deep: 3", StringComparison.Ordinal));
        count.State.ShouldBe(ReviewDriftStates.DriftedTouched);
        count.Parts.Single(p => p.State == ReviewLayerItemPart.Changed).Name.ShouldBe("reviewerCounts.deep");
        var alias = Against(orgV1 + "tiers:\n  Audit: cheap\n");
        alias.State.ShouldBe(ReviewDriftStates.DriftedTouched);
        alias.Parts.Single(p => p.State == ReviewLayerItemPart.Changed).ShouldBe(
            new ReviewLayerItemPart("tiers.audit", ReviewLayerItemPart.Changed, ReviewLockItem.Absent, ReviewLayerDrift.Sha("\"cheap\"")));
    }

    /// <summary>
    /// G-9: the lock records that the org had no <c>approval.blockMinConfidence</c>. The parent at the historical commit, as read now, has 0.75, and so
    /// does the org now: the recorded absence wins, so the new overlap is touched with no old text. A lock that never recorded the key is filled only
    /// from the historical parent; the report, which has none, reads it as unlocked, never current; and with no historical value either the
    /// comparison is incomplete.
    /// </summary>
    [Test]
    public void C2338_Recorded_absence_does_not_fall_back_to_the_old_parent()
    {
        var team = new Dictionary<string, string> { ["policy.yaml"] = "approval:\n  blockMinConfidence: 0.6\n" };
        var (items, texts) = ReviewLayerDrift.Lock(team, KeyedUpstream(new() { ["policy.yaml"] = "selectThreshold: 0.4\n" }));
        var recorded = KeyedLock(items, texts);
        recorded.ShouldContain("keys: { approval.blockMinConfidence: absent }");
        var withOrg = new Dictionary<string, string> { ["policy.yaml"] = "approval:\n  blockMinConfidence: 0.75\nselectThreshold: 0.4\n" };

        var problems = new List<string>();
        var item = ReviewLayerMergeInputs.Items("team", new Dictionary<string, string>(team) { ["sources.lock"] = recorded }, withOrg, withOrg, "org",
            ReviewLayerSystem.None, problems).ShouldHaveSingleItem();

        item.State.ShouldBe(ReviewDriftStates.DriftedTouched, "the org introduced a key the team sets after the lock recorded it absent");
        var part = item.Parts.ShouldHaveSingleItem();
        (part.State, part.LockedHash, part.LockedText, part.NewText).ShouldBe((ReviewLayerItemPart.Changed, ReviewLockItem.Absent, (string?)null, "0.75"));
        problems.ShouldBeEmpty();

        // An older lock that records the item but not the key: only the parent at the historical commit fills it.
        var shortLock = "items:\n  policy.yaml:\n    base: { layer: org, hash: " + ReviewLayerDrift.Sha("older") + ", keys: {  } }\n";
        var filled = ReviewLayerMergeInputs.Items("team", new Dictionary<string, string>(team) { ["sources.lock"] = shortLock }, withOrg, withOrg, "org",
            ReviewLayerSystem.None, problems).ShouldHaveSingleItem();
        filled.Parts.ShouldHaveSingleItem().ShouldBe(new ReviewLayerMergePart("approval.blockMinConfidence", ReviewLayerItemPart.Same, ReviewLayerDrift.Sha("0.75"),
            ReviewLayerDrift.Sha("0.75"), "0.75", "0.75"));
        filled.State.ShouldBe(ReviewDriftStates.DriftedClean);
        problems.ShouldBeEmpty();

        // The report has no historical parent: a key the lock does not record is unlocked, and an empty or missing lock is never current.
        var upstream = KeyedUpstream(withOrg);
        ReviewLayerDrift.Detect("team", team, upstream, ReviewLayerLock.Parse(shortLock)).ShouldHaveSingleItem().State.ShouldBe(ReviewDriftStates.Unlocked);
        ReviewLayerDrift.Detect("team", team, upstream, ReviewLayerLock.Parse("")).ShouldHaveSingleItem().State.ShouldBe(ReviewDriftStates.Unlocked);
        ReviewLayerDrift.Detect("team", team, upstream, ReviewLayerLock.Parse(recorded)).ShouldHaveSingleItem().State.ShouldBe(ReviewDriftStates.DriftedTouched);

        // With the historical parent unreadable as well, nothing supplies the old value: the comparison is incomplete.
        var unreadable = new Dictionary<string, string> { ["policy.yaml"] = "approval: [0.75" };
        var incomplete = ReviewLayerMergeInputs.Items("team", new Dictionary<string, string>(team) { ["sources.lock"] = shortLock }, unreadable, withOrg, "org",
            ReviewLayerSystem.None, problems).ShouldHaveSingleItem();
        incomplete.State.ShouldBe(ReviewDriftStates.Unlocked);
        problems.ShouldHaveSingleItem().ShouldContain("the lock records no old value for approval.blockMinConfidence");
    }

    /// <summary>
    /// G-10: a whole copy is identified by what it replaces: a check copy by its check id (here at another path than the parent's file) and a
    /// template by its path. Removing a locked counterpart, or a key the lock records, is a conflict naming the recorded identity; a file with no
    /// counterpart is the layer's own; a changed counterpart is touched and the merge gets both counterpart texts; line endings do not matter.
    /// </summary>
    [Test]
    public void C2338_Removed_part_or_copy_is_a_conflict()
    {
        const string check = "---\nid: SEC-0001\ntitle: SQL injection\nseverity: major\ncategory: security\nstatus: active\n---\n# @model: Prompt\nFlag string-built SQL.\n";
        var org = new Dictionary<string, string>
        {
            ["checks/security.md"] = check, ["prompts/summary.tpl"] = "Summarise {{diff}}.\n", ["policy.yaml"] = "approval:\n  blockMinConfidence: 0.75\n",
        };
        var team = new Dictionary<string, string>
        {
            ["checks/mine.md"] = check.Replace("Flag string-built SQL.", "Flag string-built SQL and raw ORM queries.", StringComparison.Ordinal),
            ["prompts/summary.tpl"] = "Summarise {{diff}} briefly.\n",
            ["prompts/own.tpl"] = "Our own template.\n",
            ["policy.yaml"] = "approval:\n  blockMinConfidence: 0.6\n",
        };
        var (items, texts) = ReviewLayerDrift.Lock(team, KeyedUpstream(org));
        items.Keys.ShouldBe(["checks/mine.md", "policy.yaml", "prompts/summary.tpl"], "prompts/own.tpl replaces nothing in the parent");
        var copy = items["checks/mine.md"];
        (copy.Kind, copy.Parts.Keys.Single()).ShouldBe((ReviewLockItem.CopyKind, "SEC-0001"), "the copy replaces the parent's check by id");
        texts[copy.Parts["SEC-0001"]].ShouldBe(check.TrimEnd());
        var lockText = KeyedLock(items, texts);
        var locks = ReviewLayerLock.Parse(lockText);
        var withLock = new Dictionary<string, string>(team) { ["sources.lock"] = lockText };

        // CRLF counterparts are the same counterparts.
        ReviewLayerDrift.Detect("team", team, KeyedUpstream(org.ToDictionary(f => f.Key, f => f.Value.ReplaceLineEndings("\r\n"))), locks)
            .Select(i => (i.File, i.State)).ShouldBe([("policy.yaml", ReviewDriftStates.Current), ("checks/mine.md", ReviewDriftStates.Current),
                ("prompts/summary.tpl", ReviewDriftStates.Current)]);

        // The org removes the check, the template and the key: each is a conflict that names what the lock recorded.
        var gone = ReviewLayerDrift.Detect("team", team, KeyedUpstream(new() { ["policy.yaml"] = "selectThreshold: 0.4\n" }), locks);
        gone.Select(i => (i.File, i.Kind, i.State)).ShouldBe([("policy.yaml", ReviewLockItem.KeyedKind, ReviewDriftStates.Conflict),
            ("checks/mine.md", ReviewLockItem.CopyKind, ReviewDriftStates.Conflict), ("prompts/summary.tpl", ReviewLockItem.CopyKind, ReviewDriftStates.Conflict)]);
        gone.Select(i => (i.Parts.Single().Name, i.Parts.Single().State, i.Parts.Single().Locked)).ShouldBe([
            ("approval.blockMinConfidence", ReviewLayerItemPart.Gone, ReviewLayerDrift.Sha("0.75")),
            ("SEC-0001", ReviewLayerItemPart.Gone, copy.Parts["SEC-0001"]),
            ("prompts/summary.tpl", ReviewLayerItemPart.Gone, items["prompts/summary.tpl"].Parts["prompts/summary.tpl"]),
        ]);

        // The org changes its check: the copy is touched and the merge reads the counterpart as locked and as it is now.
        var changed = new Dictionary<string, string>(org) { ["checks/security.md"] = check.Replace("severity: major", "severity: blocker", StringComparison.Ordinal) };
        var problems = new List<string>();
        var merge = ReviewLayerMergeInputs.Items("team", withLock, org, changed, "org", ReviewLayerSystem.None, problems);
        var item = merge.Single(i => i.File == "checks/mine.md");
        (item.Kind, item.State).ShouldBe((ReviewLockItem.CopyKind, ReviewDriftStates.DriftedTouched));
        var part = item.Parts.ShouldHaveSingleItem();
        part.LockedText.ShouldBe(check.TrimEnd());
        part.NewText.ShouldNotBeNull().ShouldContain("severity: blocker");
        merge.Where(i => i.File != "checks/mine.md").ShouldAllBe(i => i.State == ReviewDriftStates.Current);
        merge.ShouldNotContain(i => i.File == "prompts/own.tpl");
        problems.ShouldBeEmpty();
    }

    /// <summary>
    /// G-12: a keyed file that does not read (here, the team's <c>models.yaml</c>) is a problem on the bundle and the report proposes no lock, while a
    /// bundle whose keyed files read gets a proposed lock with them. An unreadable parent file, and the re-merge input, report the same problem.
    /// </summary>
    [Test]
    public async Task C2338_Incomplete_keyed_comparison_withholds_the_lock()
    {
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true };
        host.RefComparisons[("acme/review-config", "main", "main")] = new CodeHostComparison("main", OrgTip, OrgTip, 0, 0, []);
        host.FileContents[(OrgTip, "company/policy.yaml")] = "approval:\n  blockMinConfidence: 0.8\n";
        const string overlay = "extends: pr-review\nset:\n  \"verify.onFailure\": stop\n";
        host.FileContents[(TeamPin, "teams/payments/workflow.yaml")] = overlay;
        host.FileContents[(TeamPin, "teams/payments/models.yaml")] = "tiers: [audit\n";
        host.FileContents[(BillingPin, "teams/billing/workflow.yaml")] = overlay;
        host.FileContents[(BillingPin, "teams/billing/models.yaml")] = "reviewerCounts:\n  deep: 2\n";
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

        var report = await new ReviewLayerReportService(settings, scope.ServiceProvider.GetRequiredService<CodeHostRouter>(),
            new ReviewLayerSystem(Default, Seeds()), null, TimeProvider.System).ReportAsync(CancellationToken.None);

        var payments = report.Bundles.Single(b => b.Name == "acme/payments");
        payments.Problems.ShouldContain(p => p.Contains("models.yaml could not be compared with its parent (it is not valid YAML)", StringComparison.Ordinal));
        payments.Items.Select(i => (i.File, i.State)).ShouldBe([("workflow.yaml", ReviewDriftStates.Unlocked)]);
        payments.ProposedLock.ShouldBeNull("an incomplete keyed comparison withholds the lock refresh");
        var billing = report.Bundles.Single(b => b.Name == "acme/billing");
        billing.Problems.ShouldBeEmpty();
        var proposed = ReviewLayerLock.Parse(billing.ProposedLock.ShouldNotBeNull());
        proposed.Item("models.yaml").ShouldNotBeNull().Parts.ShouldBe(new Dictionary<string, string> { ["reviewerCounts.deep"] = ReviewLockItem.Absent });
        proposed.Item("workflow.yaml").ShouldNotBeNull();

        var parentProblems = new List<string>();
        ReviewLayerDrift.Detect("team", new Dictionary<string, string> { ["policy.yaml"] = "a: 1\n" },
            KeyedUpstream(new() { ["policy.yaml"] = "a: [1\n" }), ReviewLayerLock.Empty, parentProblems).ShouldBeEmpty();
        parentProblems.ShouldHaveSingleItem().ShouldContain("could not be compared with org's policy.yaml (it is not valid YAML)");
        var mergeProblems = new List<string>();
        ReviewLayerMergeInputs.Items("team", new Dictionary<string, string> { ["models.yaml"] = "tiers: [audit\n" }, new Dictionary<string, string>(),
            new Dictionary<string, string>(), "org", ReviewLayerSystem.None, mergeProblems).ShouldBeEmpty();
        mergeProblems.ShouldHaveSingleItem().ShouldContain("models.yaml could not be compared with its parent");
    }

    /// <summary>
    /// D-3 (Review finding on S3): a copied check is locked by the whole content of the parent's check, not by its definition hash. A parent edit to
    /// the check's flags alone, or to an <c>@humans</c> section alone, leaves id, severity, triggers and the <c>@model</c> prompt hash as they were,
    /// yet the copy replaces that text: the copy is touched in the report and in the re-merge, which goes to the merge agent and never takes
    /// <see cref="ReviewLayerReMerge.LockRefresh"/>.
    /// </summary>
    [Test]
    [Arguments("flags")]
    [Arguments("humans")]
    public async Task C2338_Copied_check_whole_content_edit_is_touched(string edit)
    {
        const string check = "---\nid: SEC-0001\ntitle: SQL injection\nseverity: major\ncategory: security\nstatus: active\nflags: [owasp]\n---\n"
            + "# @model: Prompt\nFlag string-built SQL.\n\n# @humans: Why this check exists\nInjection is our top incident class.\n";
        var changed = edit == "flags"
            ? check.Replace("flags: [owasp]", "flags: [owasp, pci]", StringComparison.Ordinal)
            : check.Replace("Injection is our top incident class.", "Injection was our top incident class in 2025.", StringComparison.Ordinal);
        changed.ShouldNotBe(check);
        var orgAtPin = new Dictionary<string, string> { ["checks/security.md"] = check };
        var orgAtTip = new Dictionary<string, string> { ["checks/security.md"] = changed };
        var mine = check.Replace("Flag string-built SQL.", "Flag string-built SQL and raw ORM queries.", StringComparison.Ordinal);
        var (items, texts) = ReviewLayerDrift.Lock(new Dictionary<string, string> { ["checks/mine.md"] = mine }, KeyedUpstream(orgAtPin));
        items.Keys.ShouldBe(["checks/mine.md"]);
        var lockText = new ReviewLayerLock(new Dictionary<string, ReviewBundlePin> { ["org"] = new("acme/review-config", "company", "main", OrgPin) },
            items, [], new Dictionary<string, string>(), texts).Write();
        var team = new Dictionary<string, string> { ["checks/mine.md"] = mine, ["sources.lock"] = lockText };

        // The report: the copy is touched against the org now.
        var reported = ReviewLayerDrift.Detect("team", team, KeyedUpstream(orgAtTip), ReviewLayerLock.Parse(lockText)).ShouldHaveSingleItem();
        (reported.File, reported.Kind, reported.State).ShouldBe(("checks/mine.md", ReviewLockItem.CopyKind, ReviewDriftStates.DriftedTouched),
            $"a {edit}-only parent edit changes the text the copy replaces");

        // The re-merge: the copy is a merge item, so the agent is asked and the lock is never refreshed without a person or the agent.
        var host = KeyedHost(null, null, team, orgAtPin, orgAtTip);
        var agent = new KeyedMergeAgent(new ReviewLayerMergeProposal(new Dictionary<string, string>(), 0.5, [], "Kept the team's wider prompt."));
        using var services = KeyedServices(host, agent);
        var watcher = new ReviewSourceWatcher(services.GetRequiredService<IServiceScopeFactory>(), Options.Create(KeyedSettings()), TimeProvider.System,
            NullLogger<ReviewSourceWatcher>.Instance);
        (await watcher.CheckAsync(CancellationToken.None)).Single(s => s.Name == KeyedReMerge).State.ShouldBe("moved");

        var draft = await watcher.ReMergeAsync(KeyedReMerge, CancellationToken.None);

        draft.MergeMethod.ShouldNotBe(ReviewLayerReMerge.LockRefresh, $"a {edit}-only parent edit to a copied check must not lock-refresh");
        draft.ApprovalRule.ShouldNotBe(ReviewLayerReMerge.RuleLockRefresh);
        var item = agent.Requests.ShouldHaveSingleItem().Items.ShouldHaveSingleItem();
        (item.File, item.Kind, item.State).ShouldBe(("checks/mine.md", ReviewLockItem.CopyKind, ReviewDriftStates.DriftedTouched));
        var part = item.Parts.ShouldHaveSingleItem();
        (part.LockedText, part.NewText).ShouldBe((check.TrimEnd(), changed.TrimEnd()));
    }

    private static ReviewLayerUpstream KeyedUpstream(Dictionary<string, string> orgFiles) => ReviewLayerUpstream.Of("org", orgFiles, ReviewLayerSystem.None);

    private static string KeyedLock(IReadOnlyDictionary<string, ReviewLockItem> items, IReadOnlyDictionary<string, string> texts) =>
        new ReviewLayerLock(new Dictionary<string, ReviewBundlePin>(), items, [], new Dictionary<string, string>(), texts).Write();

    private static ReviewSettings KeyedSettings(Action<ReviewLayerSettings>? configure = null)
    {
        var layers = new ReviewLayerSettings
        {
            Org = new ReviewBundleSourceSettings { Repo = "acme/review-config", Path = "company", Ref = "main" },
            Teams = new(StringComparer.OrdinalIgnoreCase)
            {
                ["acme/payments"] = new ReviewBundleSourceSettings { Repo = "acme/payments-review", Path = KeyedTeamRoot, Sha = TeamPin },
            },
        };
        configure?.Invoke(layers);
        return new ReviewSettings { Layers = layers };
    }

    /// <summary>The org bundle at <see cref="OrgPin"/> and <see cref="OrgTip"/> (its <c>policy.yaml</c>) and the team bundle at <see cref="TeamPin"/>.</summary>
    private static ScriptedCodeHost KeyedHost(string? orgAtPin, string? orgAtTip, Dictionary<string, string> team, Dictionary<string, string>? orgFilesAtPin = null,
        Dictionary<string, string>? orgFilesAtTip = null)
    {
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true };
        host.FileContents[(TeamPin, $"{KeyedTeamRoot}/layer.yaml")] = "name: payments\nparent: org\n";
        foreach (var (path, text) in team)
            host.FileContents[(TeamPin, $"{KeyedTeamRoot}/{path}")] = text;
        if (orgAtPin is not null)
            host.FileContents[(OrgPin, "company/policy.yaml")] = orgAtPin;
        if (orgAtTip is not null)
            host.FileContents[(OrgTip, "company/policy.yaml")] = orgAtTip;
        foreach (var (path, text) in orgFilesAtPin ?? [])
            host.FileContents[(OrgPin, $"company/{path}")] = text;
        foreach (var (path, text) in orgFilesAtTip ?? [])
            host.FileContents[(OrgTip, $"company/{path}")] = text;
        host.RefComparisons[("acme/review-config", "main", "main")] = new CodeHostComparison("main", OrgTip, OrgTip, 0, 0, []);
        host.RefComparisons[("acme/review-config", OrgPin, "main")] = new CodeHostComparison(OrgPin, OrgTip, OrgPin, 1, 0,
            [new("company/policy.yaml", CodeHostFileStatus.Modified, 1, 1)]);
        host.RefComparisons[("acme/review-config", OrgTip, "main")] = new CodeHostComparison(OrgTip, OrgTip, OrgTip, 0, 0, []);
        host.RangeDiffs[("acme/review-config", OrgPin, OrgTip)] = "diff --git a/company/policy.yaml b/company/policy.yaml\n";
        return host;
    }

    private static ServiceProvider KeyedServices(ScriptedCodeHost host, IReviewLayerMergeAgent agent) =>
        new ServiceCollection()
            .AddSingleton<ICodeHost>(host)
            .AddSingleton(Options.Create(new ReviewCodeHostSettings
            {
                Hosts = new(StringComparer.OrdinalIgnoreCase) { [ReviewCodeHostSettings.DefaultGitHubHostId] = new ReviewCodeHost() },
            }))
            .AddScoped<CodeHostRouter>()
            .AddSingleton(agent)
            .AddSingleton<IReviewSourcePinStore>(new ReviewLayerReMergeTests.MemoryPinStore())
            .BuildServiceProvider();

    private sealed class KeyedMergeAgent(ReviewLayerMergeProposal proposal) : IReviewLayerMergeAgent
    {
        public List<ReviewLayerMergeRequest> Requests { get; } = [];

        public Task<ReviewLayerMergeProposal> MergeAsync(ReviewLayerMergeRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(proposal with { Model = "top-tier", PromptVersion = "layer-merge@test" });
        }
    }
}
