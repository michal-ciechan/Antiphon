using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #95: an image bump is reviewed as the source range it ships.</summary>
[Category("Unit")]
public class ReviewShippedChangesTests
{
    private const string Base = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Head = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private static readonly ReviewShippedSource Orders = new()
    {
        Files = ["tenants/**/values.yaml"],
        Keys = ["**.image.tag"],
        SourceRepo = "acme/orders",
        RefTemplate = "v{version}",
    };

    [Test]
    public async Task A_changed_tag_under_a_configured_key_is_a_bump_with_refs_from_the_template()
    {
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true };
        const string path = "tenants/orders/prod/values.yaml";
        host.FileContents[(Base, path)] = "orders:\n  image:\n    repository: registry/orders\n    tag: 1.2.100\n  replicas: 2\n";
        host.FileContents[(Head, path)] = "orders:\n  image:\n    repository: registry/orders\n    tag: 1.2.150\n  replicas: 3\n";
        var target = new CodeHostTarget("github", ReviewHost.GitHub, "acme/deployments", 7);

        var bumps = await ReviewShippedChanges.DetectAsync(host, target, new CodeHostRange(Base, Head),
            [new(path, CodeHostFileStatus.Modified, 2, 2), new("README.md", CodeHostFileStatus.Modified, 1, 1)], [Orders], CancellationToken.None);

        bumps.ShouldBe([new ShippedBump(path, "orders.image.tag", "1.2.100", "1.2.150", "acme/orders", "v1.2.100", "v1.2.150")],
            "replicas is not a configured key, and README.md is outside the files");
    }

    [Test]
    public void The_section_lists_the_range_with_migrations_first_and_says_when_nothing_resolved()
    {
        var bump = new ShippedBump("tenants/orders/values.yaml", "image.tag", "1.2.100", "1.2.150", "acme/orders", "v1.2.100", "v1.2.150");
        var comparison = new CodeHostComparison("v1.2.100", "v1.2.150", "", 12, 0,
        [
            new("src/Orders/Publisher.cs", CodeHostFileStatus.Modified, 20, 5),
            new("src/Orders/Migrations/20261101_AddOutbox.cs", CodeHostFileStatus.Added, 80, 0),
        ]);
        var diff = "diff --git a/src/Orders/Publisher.cs b/src/Orders/Publisher.cs\n--- a/src/Orders/Publisher.cs\n+++ b/src/Orders/Publisher.cs\n@@ -1 +1 @@\n-a\n+b\n";
        var resolved = new ShippedRange(bump, comparison, diff, null);
        var missing = new ShippedRange(bump with { ToRef = "v9.9.9", To = "9.9.9" }, null, null, "Not Found");

        var section = ReviewShippedChanges.Section([resolved, missing], 24_000);

        section.ShouldContain("## Shipped changes");
        section.ShouldContain("acme/orders v1.2.100..v1.2.150: 12 commits, 2 files.");
        section.ShouldContain("Migrations and schema files: src/Orders/Migrations/20261101_AddOutbox.cs");
        section.IndexOf("A src/Orders/Migrations", StringComparison.Ordinal).ShouldBeLessThan(section.IndexOf("M src/Orders/Publisher.cs", StringComparison.Ordinal));
        section.ShouldContain("+++ b/src/Orders/Publisher.cs");
        section.ShouldContain("Source range not resolved: Not Found");
        section.ShouldNotContain("Commit subjects", Case.Sensitive, "a range with no commit list adds no commit lines");
        section.ShouldNotContain("Commits:", Case.Sensitive);
        resolved.Note.ShouldBe("reviewed bump 1.2.100 -> 1.2.150 = acme/orders v1.2.100..v1.2.150 (12 commits, 2 files)");
        missing.Note.ShouldContain("source range not resolved (Not Found)");
        ReviewShippedChanges.Section([], 24_000).ShouldBe("");
    }

    private static readonly CodeHostTarget Deployments = new("github", ReviewHost.GitHub, "acme/deployments", 7);

    private static ScriptedCodeHost ReadingHost()
    {
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true };
        return host;
    }

    private static CodeHostRouter Router(ICodeHost host, bool configured = true)
    {
        var settings = new ReviewCodeHostSettings();
        if (configured)
            settings.Hosts[ReviewCodeHostSettings.DefaultGitHubHostId] = new ReviewCodeHost { Kind = ReviewHost.GitHub };
        return new CodeHostRouter([host], Options.Create(settings));
    }

    private static ShippedBump Bump(string from, string to, string template = "release/{version}") =>
        new("tenants/orders/values.yaml", "image.tag", from, to, "acme/orders", template.Replace("{version}", from), template.Replace("{version}", to));

    private static Task<IReadOnlyList<ShippedBump>> Detect(ScriptedCodeHost host, params CodeHostChangedFile[] files) =>
        ReviewShippedChanges.DetectAsync(host, Deployments, new CodeHostRange(Base, Head), files, [Orders], CancellationToken.None);

    [Test]
    public async Task Only_a_modified_readable_YAML_file_with_both_values_set_gives_a_bump()
    {
        var host = ReadingHost();
        const string added = "tenants/new/values.yaml", unreadable = "tenants/gone/values.yaml", text = "tenants/text/values.yaml";
        const string keyAdded = "tenants/keyadded/values.yaml", keyRemoved = "tenants/keyremoved/values.yaml", nulled = "tenants/null/values.yaml";
        const string retagged = "tenants/retagged/values.yaml";
        host.FileContents[(Head, added)] = "image:\n  tag: 1.2.150\n";
        host.FileContents[(Base, text)] = "image: [unclosed";
        host.FileContents[(Head, text)] = "image:\n  tag: 1.2.150\n";
        host.FileContents[(Base, keyAdded)] = "image:\n  repository: registry/orders\n";
        host.FileContents[(Head, keyAdded)] = "image:\n  repository: registry/orders\n  tag: 1.2.150\n";
        host.FileContents[(Base, keyRemoved)] = "image:\n  repository: registry/orders\n  tag: 1.2.100\n";
        host.FileContents[(Head, keyRemoved)] = "image:\n  repository: registry/orders\n";
        host.FileContents[(Base, nulled)] = "image:\n  tag: 1.2.100\n";
        host.FileContents[(Head, nulled)] = "image:\n  tag:\n";
        host.FileContents[(Base, retagged)] = "image:\n  tag: 1.2.100\n";
        host.FileContents[(Head, retagged)] = "image:\n  tag: \"1.2.100\"\n";

        var bumps = await Detect(host,
            new(added, CodeHostFileStatus.Added, 2, 0), new(unreadable, CodeHostFileStatus.Modified, 1, 1), new(text, CodeHostFileStatus.Modified, 1, 1),
            new(keyAdded, CodeHostFileStatus.Modified, 1, 0), new(keyRemoved, CodeHostFileStatus.Modified, 0, 1), new(nulled, CodeHostFileStatus.Modified, 1, 1),
            new(retagged, CodeHostFileStatus.Modified, 1, 1));

        bumps.ShouldBeEmpty("an added, unreadable or non-YAML file, a value set on one side only, and a quoting-only change are no bump");
    }

    [Test]
    public async Task The_same_bump_in_two_tenant_files_is_one_range()
    {
        var host = ReadingHost();
        foreach (var path in new[] { "tenants/orders/eu/values.yaml", "tenants/orders/us/values.yaml" })
        {
            host.FileContents[(Base, path)] = "image:\n  tag: 1.2.100\n";
            host.FileContents[(Head, path)] = "image:\n  tag: 1.2.150\n";
        }

        var bumps = await Detect(host,
            new("tenants/orders/eu/values.yaml", CodeHostFileStatus.Modified, 1, 1), new("tenants/orders/us/values.yaml", CodeHostFileStatus.Modified, 1, 1));

        bumps.ShouldHaveSingleItem().File.ShouldBe("tenants/orders/eu/values.yaml");
    }

    [Test]
    public async Task Resolve_reports_an_unrouted_repo_or_a_missing_range_and_keeps_the_file_list_without_a_diff()
    {
        var host = new ScriptedCodeHost();
        var comparison = new CodeHostComparison("release/1.2.100", "release/1.2.150", "", 3, 0, [new("src/Orders/Publisher.cs", CodeHostFileStatus.Modified, 2, 1)]);
        host.SourceComparisons[("acme/orders", "release/1.2.100", "release/1.2.150")] = comparison;

        var unrouted = (await ReviewShippedChanges.ResolveAsync(Router(host, configured: false), ReviewHost.GitHub, [Bump("1.2.100", "1.2.150")],
            CancellationToken.None)).ShouldHaveSingleItem();
        unrouted.Failure.ShouldNotBeNull().ShouldContain("not configured");
        host.SourceReads.ShouldBeEmpty("an unrouted repo is never read");

        var ranges = await ReviewShippedChanges.ResolveAsync(Router(host), ReviewHost.GitHub, [Bump("1.2.100", "1.2.150"), Bump("1.2.100", "9.9.9")],
            CancellationToken.None);

        var kept = ranges[0];
        kept.Comparison.ShouldBeSameAs(comparison);
        kept.Diff.ShouldBeNull("a diff the host will not render still leaves the file list");
        kept.Failure.ShouldBeNull();
        ranges[1].Failure.ShouldBe("Not Found");
        ranges[1].Note.ShouldBe("bump 1.2.100 -> 9.9.9 in tenants/orders/values.yaml: source range not resolved (Not Found)");
        host.SourceReads.ToList().ShouldBe(
        [
            ("compare", "acme/orders", "release/1.2.100", "release/1.2.150"), ("diff", "acme/orders", "release/1.2.100", "release/1.2.150"),
            ("compare", "acme/orders", "release/1.2.100", "release/9.9.9"),
        ], "a release/{version} ref reaches the code host unchanged");
    }

    [Test]
    public async Task At_most_five_bumps_are_resolved_and_the_rest_are_listed()
    {
        // Each resolved bump costs two code-host calls and adds up to 2,000 characters and 100 file lines to every pack.
        var host = new ScriptedCodeHost();
        var bumps = Enumerable.Range(1, 7).Select(i => Bump("1.0.0", $"1.0.{i}")).ToList();
        foreach (var bump in bumps)
        {
            host.SourceComparisons[(bump.SourceRepo, bump.FromRef, bump.ToRef)] =
                new CodeHostComparison(bump.FromRef, bump.ToRef, "", 1, 0, [new($"src/{bump.To}.cs", CodeHostFileStatus.Modified, 1, 1)]);
            host.SourceDiffs[(bump.SourceRepo, bump.FromRef, bump.ToRef)] = $"diff --git a/src/{bump.To}.cs b/src/{bump.To}.cs\n";
        }

        var ranges = await ReviewShippedChanges.ResolveAsync(Router(host), ReviewHost.GitHub, bumps, CancellationToken.None);

        ranges.Count.ShouldBe(7);
        host.SourceReads.Count(r => r.Kind == "compare").ShouldBe(5);
        ranges.Take(5).ShouldAllBe(r => r.Failure == null);
        ranges.Skip(5).ShouldAllBe(r => r.Comparison == null && r.Failure!.Contains("over the cap of 5"));
        var section = ReviewShippedChanges.Section(ranges, 24_000);
        section.ShouldContain("1.0.0 -> 1.0.6");
        section.ShouldContain("1.0.0 -> 1.0.7");
        section.ShouldNotContain("src/1.0.6.cs");
    }

    [Test]
    public async Task A_values_file_past_the_YAML_depth_or_node_cap_is_skipped_not_walked()
    {
        // CARD-2214 (GitHub #95, CARD-2200 cap): acyclic YAML that nests past 64 levels, or whose aliases multiply past
        // 20,000 nodes, is refused by the walk, so the image-bump path gives no bump for that file and never walks it.
        var host = ReadingHost();
        const string deep = "tenants/deep/values.yaml";
        const string bomb = "tenants/bomb/values.yaml";
        const string fine = "tenants/fine/values.yaml";
        var nested = new string('[', 70) + "x" + new string(']', 70);
        host.FileContents[(Base, deep)] = $"image:\n  tag: 1.0.0\nextra: {nested}\n";
        host.FileContents[(Head, deep)] = $"image:\n  tag: 1.0.1\nextra: {nested}\n";
        const string aliases = "a: &a [1, 1, 1, 1, 1, 1, 1, 1, 1, 1]\nb: &b [*a, *a, *a, *a, *a, *a, *a, *a, *a, *a]\n"
            + "c: &c [*b, *b, *b, *b, *b, *b, *b, *b, *b, *b]\nd: &d [*c, *c, *c, *c, *c, *c, *c, *c, *c, *c]\ne: [*d, *d, *d, *d, *d, *d, *d, *d, *d, *d]\n";
        host.FileContents[(Base, bomb)] = aliases + "image:\n  tag: 1.0.0\n";
        host.FileContents[(Head, bomb)] = aliases + "image:\n  tag: 1.0.1\n";
        host.FileContents[(Base, fine)] = "image:\n  tag: 1.0.0\n";
        host.FileContents[(Head, fine)] = "image:\n  tag: 1.0.1\n";

        Should.Throw<YamlDotNet.Core.YamlException>(() => ReviewSimpleChange.ChangedValues(host.FileContents[(Base, deep)]!, host.FileContents[(Head, deep)]!))
            .Message.ShouldContain("deeper than 64 levels");
        Should.Throw<YamlDotNet.Core.YamlException>(() => ReviewSimpleChange.ChangedValues(host.FileContents[(Base, bomb)]!, host.FileContents[(Head, bomb)]!))
            .Message.ShouldContain("more than 20000 nodes");

        var bumps = await ReviewShippedChanges.DetectAsync(host, Deployments, new CodeHostRange(Base, Head),
            [new(deep, CodeHostFileStatus.Modified, 1, 1), new(bomb, CodeHostFileStatus.Modified, 1, 1), new(fine, CodeHostFileStatus.Modified, 1, 1)],
            [Orders], CancellationToken.None);

        bumps.ShouldBe([new ShippedBump(fine, "image.tag", "1.0.0", "1.0.1", "acme/orders", "v1.0.0", "v1.0.1")],
            "only the file within the cap is read as a bump");
    }

    private static CodeHostCommit Commit(string sha, string message, int parents = 1) =>
        new(sha, Enumerable.Range(0, parents).Select(i => new string((char)('c' + i), 40)).ToList(), message);

    private static async Task<string> SectionFor(ScriptedCodeHost host, ShippedBump bump, int aheadBy, IReadOnlyList<CodeHostCommit>? commits, CancellationToken ct)
    {
        host.SourceComparisons[(bump.SourceRepo, bump.FromRef, bump.ToRef)] =
            new CodeHostComparison(bump.FromRef, bump.ToRef, "", aheadBy, 0, [new("src/Orders/Publisher.cs", CodeHostFileStatus.Modified, 2, 1)]);
        host.RangeCommits[(bump.SourceRepo, bump.FromRef, bump.ToRef)] = commits;
        var range = (await ReviewShippedChanges.ResolveAsync(Router(host), ReviewHost.GitHub, [bump], ct)).ShouldHaveSingleItem();
        range.Failure.ShouldBeNull();
        return ReviewShippedChanges.Section([range], 24_000);
    }

    [Test]
    [Timeout(20_000)]
    public async Task The_section_lists_commit_subjects_from_the_source_repo(CancellationToken ct)
    {
        // CARD-2418 S1 (GitHub #95, D-1): the source repo's commit subjects, from ListCommitsAsync on the bump's refs.
        var host = new ScriptedCodeHost();
        var section = await SectionFor(host, Bump("1.2.100", "1.2.150", "v{version}"), 2,
        [
            Commit("1111111111111111111111111111111111111111", "ship the outbox\nsecret body line"),
            Commit("2222222222222222222222222222222222222222", "merge me\n\nfrom a branch", parents: 2),
        ], ct);

        section.ShouldContain("1111111 ship the outbox", Case.Sensitive);
        section.ShouldContain("Commits:", Case.Sensitive);
        section.ShouldNotContain("secret body line", Case.Sensitive, "a message body is not listed");
        section.ShouldNotContain("merge me", Case.Sensitive, "a merge commit's subject is not listed");
        section.ShouldContain("Merge commits omitted: 1.", Case.Sensitive);
        section.ShouldNotContain("Host listed", Case.Sensitive, "the host listed every commit");

        var many = Enumerable.Range(0, 41).Select(i => Commit(i.ToString("x40"),
            i == 0 ? "oldest subject" : i == 40 ? "newest subject" : $"middle subject {i}")).ToList();
        var capped = await SectionFor(host, Bump("1.2.150", "1.2.191", "v{version}"), 41, many, ct);
        capped.ShouldContain("newest subject", Case.Sensitive);
        capped.ShouldNotContain("oldest subject", Case.Sensitive, "past 40 subjects the oldest are left out");
        capped.ShouldContain("and 1 older commit subjects.", Case.Sensitive);

        var shortList = await SectionFor(host, Bump("1.2.191", "1.3.0", "v{version}"), 300,
            [Commit("3333333333333333333333333333333333333333", "first"), Commit("4444444444444444444444444444444444444444", "second")], ct);
        shortList.ShouldContain("Host listed 2 of 300 commits.", Case.Sensitive);
        shortList.ShouldContain("4444444 second", Case.Sensitive);

        var none = await SectionFor(host, Bump("1.3.0", "1.3.1", "v{version}"), 0, [], ct);
        none.ShouldContain("Commit subjects: none.", Case.Sensitive);
    }

    [Test]
    [Timeout(20_000)]
    public async Task A_commit_list_failure_keeps_the_resolved_range(CancellationToken ct)
    {
        // CARD-2418 S1 (D-1): a failed commit list is not a failed compare; the file list and diff stay.
        var host = new ScriptedCodeHost();
        var bump = Bump("1.2.100", "1.2.150", "v{version}");
        host.SourceComparisons[(bump.SourceRepo, bump.FromRef, bump.ToRef)] =
            new CodeHostComparison(bump.FromRef, bump.ToRef, "", 2, 0, [new("src/Orders/Outbox.cs", CodeHostFileStatus.Modified, 4, 1)]);
        host.SourceDiffs[(bump.SourceRepo, bump.FromRef, bump.ToRef)] = "diff --git a/src/Orders/Outbox.cs b/src/Orders/Outbox.cs\n--- a/src/Orders/Outbox.cs\n+++ b/src/Orders/Outbox.cs\n@@ -1 +1 @@\n-a\n+b\n";
        host.ListCommitsFailure = _ => new CodeHostException(CodeHostFailureKind.Rejected, "commit list rejected");

        var range = (await ReviewShippedChanges.ResolveAsync(Router(host), ReviewHost.GitHub, [bump], ct)).ShouldHaveSingleItem();

        range.Failure.ShouldBeNull("the compare succeeded");
        range.Comparison.ShouldNotBeNull();
        range.Commits.ShouldBeNull();
        range.CommitListFailure.ShouldBe("commit list rejected");
        var section = ReviewShippedChanges.Section([range], 24_000);
        section.ShouldContain("Commit subjects were not listed: commit list rejected", Case.Sensitive);
        section.ShouldContain("M src/Orders/Outbox.cs", Case.Sensitive);
        section.ShouldContain("+++ b/src/Orders/Outbox.cs", Case.Sensitive);
        range.Note.ShouldBe("reviewed bump 1.2.100 -> 1.2.150 = acme/orders v1.2.100..v1.2.150 (2 commits, 1 files)");
    }

    [Test]
    [Timeout(20_000)]
    public async Task A_gitlink_with_both_shas_is_a_bump_without_a_ref_template(CancellationToken ct)
    {
        // CARD-2418 S4 (GitHub #95, D-4): a submodule gitlink's two SHAs, from the patch the host returned, are the bump refs.
        // The repo is the configured source for the submodule path; RefTemplate and Keys do not apply, and no YAML is read.
        const string from = "0123456789abcdef0123456789abcdef01234567", to = "89abcdef0123456789abcdef0123456789abcdef";
        const string path = "vendor/orders";
        var source = new ReviewShippedSource { Files = ["vendor/*"], Keys = ["**.image.tag"], SourceRepo = "acme/orders", RefTemplate = "v{version}" };
        var host = ReadingHost();
        var reads = new System.Collections.Concurrent.ConcurrentQueue<string>();
        host.BeforeRead = (read, _) =>
        {
            reads.Enqueue(read);
            return Task.CompletedTask;
        };
        Task<IReadOnlyList<ShippedBump>> DetectGitLinks(params CodeHostChangedFile[] files) =>
            ReviewShippedChanges.DetectAsync(host, Deployments, new CodeHostRange(Base, Head), files, [source], ct);

        var bumps = await DetectGitLinks(new CodeHostChangedFile(path, CodeHostFileStatus.Modified, 1, 1, null, from, to));

        bumps.ShouldBe([new ShippedBump(path, "gitlink", from, to, "acme/orders", from, to)],
            "the refs are the two gitlink SHAs, with no v prefix from RefTemplate");
        reads.ShouldNotContain(path, "a gitlink is not read as YAML");

        (await DetectGitLinks(new CodeHostChangedFile(path, CodeHostFileStatus.Modified, 1, 1))).ShouldBeEmpty("a gitlink without SHAs is not a bump");
        (await DetectGitLinks(
            new CodeHostChangedFile(path, CodeHostFileStatus.Added, 1, 0, null, from, to),
            new CodeHostChangedFile(path, CodeHostFileStatus.Deleted, 0, 1, null, from, to),
            new CodeHostChangedFile(path, CodeHostFileStatus.Modified, 1, 1, null, from, from),
            new CodeHostChangedFile(path, CodeHostFileStatus.Modified, 1, 1, null, from.ToUpperInvariant(), to),
            new CodeHostChangedFile(path, CodeHostFileStatus.Modified, 1, 1, null, from, to[..39]),
            new CodeHostChangedFile(path, CodeHostFileStatus.Modified, 1, 1, null, from, null),
            new CodeHostChangedFile("other/orders", CodeHostFileStatus.Modified, 1, 1, null, from, to)))
            .ShouldBeEmpty("an added, deleted or unchanged gitlink, a SHA that is not 40 lowercase hex, one SHA, or a path outside Files is no bump");
    }

    [Test]
    [Timeout(20_000)]
    public async Task A_mapped_chart_name_and_a_kustomize_pair_are_bumps(CancellationToken ct)
    {
        // CARD-2418 S5 (GitHub #95, D-5): one Chart.yaml or kustomization names several artefacts; each sequence entry is keyed by
        // name (kustomize: newName when set) and mapped to its own source repo. Nothing in the file is requested.
        const string chart = "charts/orders/Chart.yaml", kustomization = "deploy/overlays/prod/kustomization.yaml";
        var helm = new ReviewShippedNamedSource
        {
            Files = ["charts/*/Chart.yaml"],
            Repos = { ["redis"] = new() { SourceRepo = "acme/redis", RefTemplate = "v{version}" } },
        };
        var kustomize = new ReviewShippedNamedSource
        {
            Files = ["deploy/**/kustomization.yaml"],
            Sequence = "images",
            NameField = "name",
            VersionField = "newTag",
            PairField = "newName",
            Repos =
            {
                ["ghcr.io/acme/orders"] = new() { SourceRepo = "acme/orders", RefTemplate = "v{version}" },
                ["ghcr.io/acme/orders-migrator"] = new() { SourceRepo = "acme/migrator" },
                ["worker"] = new() { SourceRepo = "acme/worker-by-name" },
            },
        };
        var host = ReadingHost();
        var reads = new System.Collections.Concurrent.ConcurrentQueue<string>();
        host.BeforeRead = (read, _) =>
        {
            reads.Enqueue(read);
            return Task.CompletedTask;
        };
        host.FileContents[(Base, chart)] = "apiVersion: v2\nname: orders\nversion: 0.1.0\ndependencies:\n"
            + "  - name: redis\n    version: 17.11.2\n    repository: https://charts.bitnami.com/bitnami\n"
            + "  - name: postgresql\n    version: 12.1.0\n    repository: https://charts.example/acme\n";
        host.FileContents[(Head, chart)] = "apiVersion: v2\nname: orders\nversion: 0.1.1\ndependencies:\n"
            + "  - name: postgresql\n    version: 12.1.1\n    repository: https://charts.example/acme\n"
            + "  - name: redis\n    version: 17.11.3\n    repository: https://charts.bitnami.com/bitnami\n";
        host.FileContents[(Base, kustomization)] = "kind: Kustomization\nresources:\n  - ../../base\nimages:\n"
            + "  - name: orders\n    newName: ghcr.io/acme/orders\n    newTag: 1.4.0\n"
            + "  - name: worker\n    newName: ghcr.io/acme/unmapped\n    newTag: 2.0.0\n"
            + "  - name: ghcr.io/acme/orders-migrator\n    newTag: 1.4.0\n";
        host.FileContents[(Head, kustomization)] = "kind: Kustomization\nresources:\n  - ../../base\nimages:\n"
            + "  - name: orders\n    newName: ghcr.io/acme/orders\n    newTag: 1.4.1\n"
            + "  - name: worker\n    newName: ghcr.io/acme/unmapped\n    newTag: 2.0.1\n"
            + "  - name: ghcr.io/acme/orders-migrator\n    newTag: \"1.4.0\"\n";
        Task<IReadOnlyList<ShippedBump>> DetectNamed(params CodeHostChangedFile[] files) =>
            ReviewShippedChanges.DetectAsync(host, Deployments, new CodeHostRange(Base, Head), files, [], [helm, kustomize], ct);

        var chartBumps = await DetectNamed(new CodeHostChangedFile(chart, CodeHostFileStatus.Modified, 3, 3));

        chartBumps.ShouldContain(new ShippedBump(chart, "dependencies[redis].version", "17.11.2", "17.11.3", "acme/redis", "v17.11.2", "v17.11.3"),
            "redis is mapped to acme/redis, keyed by its name, not by its index in the sequence");
        chartBumps.ShouldNotContain(b => b.Key.Contains("postgresql"), "a name absent from Repos yields no bump");
        chartBumps.Count.ShouldBe(1, "the chart's own version is not a dependency");

        var imageBumps = await DetectNamed(new CodeHostChangedFile(kustomization, CodeHostFileStatus.Modified, 2, 2));
        imageBumps.ShouldBe([new ShippedBump(kustomization, "images[ghcr.io/acme/orders].newTag", "1.4.0", "1.4.1", "acme/orders", "v1.4.0", "v1.4.1")],
            "the pair is keyed by newName; the unmapped image and the worker name behind it yield none, and a quoting-only newTag ships nothing");
        imageBumps.ShouldNotContain(b => b.SourceRepo == "acme/worker-by-name", "newName, when set, is the key instead of name");

        host.SourceReads.ShouldBeEmpty("detection compares nothing");
        reads.Where(r => !r.Contains(chart, StringComparison.Ordinal) && !r.Contains(kustomization, StringComparison.Ordinal))
            .ShouldBeEmpty("only the changed files are read; a chart repository URL is never requested");

        const string edge = "charts/edge/Chart.yaml";
        void Edge(string before, string after)
        {
            host.FileContents[(Base, edge)] = before;
            host.FileContents[(Head, edge)] = after;
        }

        Edge("dependencies:\n  - name: other\n    version: 1.0.0\n", "dependencies:\n  - name: other\n    version: 1.0.0\n  - name: redis\n    version: 17.11.3\n");
        (await DetectNamed(new CodeHostChangedFile(edge, CodeHostFileStatus.Modified, 2, 0))).ShouldBeEmpty("an added dependency is not a from..to bump");
        Edge("dependencies:\n  - name: redis\n    version: 17.11.2\n  - name: redis\n    version: 17.11.2\n",
            "dependencies:\n  - name: redis\n    version: 17.11.3\n  - name: redis\n    version: 17.11.2\n");
        (await DetectNamed(new CodeHostChangedFile(edge, CodeHostFileStatus.Modified, 1, 1))).ShouldBeEmpty("a name listed twice on one side is ambiguous");
        Edge("dependencies:\n  - name: redis\n    version: 17.11.2\n", "dependencies:\n  - name: redis\n    version: 17.11.3 extra\n");
        (await DetectNamed(new CodeHostChangedFile(edge, CodeHostFileStatus.Modified, 1, 1))).ShouldBeEmpty("a version with whitespace is not a ref");
        Edge("dependencies:\n  - name: redis\n    version: [17]\n", "dependencies:\n  - name: redis\n    version: [18]\n");
        (await DetectNamed(new CodeHostChangedFile(edge, CodeHostFileStatus.Modified, 1, 1))).ShouldBeEmpty("a version that is not a scalar is no bump");
        Edge("dependencies: [unclosed", "dependencies:\n  - name: redis\n    version: 17.11.3\n");
        (await DetectNamed(new CodeHostChangedFile(edge, CodeHostFileStatus.Added, 1, 0), new CodeHostChangedFile(edge, CodeHostFileStatus.Modified, 1, 1)))
            .ShouldBeEmpty("an added file and a file that is not YAML yield none");
    }

    [Test]
    [Timeout(20_000)]
    public async Task A_workflow_hit_compares_shas_and_a_miss_does_not_compare_the_template(CancellationToken ct)
    {
        // CARD-2418 S6 (GitHub #95, D-6): with Workflow set, each version maps to the head SHA of the workflow run that built it,
        // and the range is those two SHAs. A version with no run, or a lookup that fails, leaves the range unresolved: the
        // RefTemplate refs are not compared in its place, even when the host could compare them.
        const string fromSha = "1010101010101010101010101010101010101010", toSha = "2020202020202020202020202020202020202020";
        const string path = "tenants/orders/prod/values.yaml";
        var source = new ReviewShippedSource
        {
            Files = ["tenants/**/values.yaml"], Keys = ["**.image.tag"], SourceRepo = "acme/orders", RefTemplate = "v{version}", Workflow = "release.yml",
        };
        var host = ReadingHost();
        host.FileContents[(Base, path)] = "image:\n  tag: 1.2.100\n";
        host.FileContents[(Head, path)] = "image:\n  tag: 1.2.150\n";
        host.WorkflowRuns[("acme/orders", "release.yml", "1.2.100")] = fromSha;
        host.WorkflowRuns[("acme/orders", "release.yml", "1.2.150")] = toSha;
        host.SourceComparisons[("acme/orders", fromSha, toSha)] =
            new CodeHostComparison(fromSha, toSha, "", 3, 0, [new("src/Orders/Outbox.cs", CodeHostFileStatus.Modified, 4, 1)]);
        host.SourceDiffs[("acme/orders", fromSha, toSha)] = "diff --git a/src/Orders/Outbox.cs b/src/Orders/Outbox.cs\n";
        foreach (var (from, to) in new[] { ("v1.2.100", "v1.2.150"), ("v1.2.150", "v1.2.200") })
            host.SourceComparisons[("acme/orders", from, to)] = new CodeHostComparison(from, to, "", 9, 0, [new("src/Template.cs", CodeHostFileStatus.Modified, 1, 1)]);

        var bump = (await ReviewShippedChanges.DetectAsync(host, Deployments, new CodeHostRange(Base, Head),
            [new(path, CodeHostFileStatus.Modified, 1, 1)], [source], ct)).ShouldHaveSingleItem();
        var hit = (await ReviewShippedChanges.ResolveAsync(Router(host), ReviewHost.GitHub, [bump], ct)).ShouldHaveSingleItem();

        host.SourceReads.ShouldContain(("compare", "acme/orders", fromSha, toSha), "the workflow runs' head SHAs are the compared range");
        hit.Failure.ShouldBeNull();
        host.SourceReads.ShouldNotContain(r => r.From.StartsWith('v') || r.To.StartsWith('v'), "a workflow hit does not compare the template refs");
        host.WorkflowReads.ToList().ShouldBe([("acme/orders", "release.yml", "1.2.100", "v1.2.100"), ("acme/orders", "release.yml", "1.2.150", "v1.2.150")],
            "one lookup per version, with the RefTemplate branch for a run that names the branch");
        var hitSection = ReviewShippedChanges.Section([hit], 24_000);
        hitSection.ShouldContain($"acme/orders {fromSha}..{toSha}: 3 commits, 1 files.", Case.Sensitive);
        hitSection.ShouldContain($"Built by workflow release.yml: 1.2.100 at {fromSha}, 1.2.150 at {toSha}.", Case.Sensitive);
        hitSection.ShouldContain("M src/Orders/Outbox.cs", Case.Sensitive);
        hitSection.ShouldNotContain("src/Template.cs", Case.Sensitive);

        // The newer version has no run: unresolved, and the template refs v1.2.150..v1.2.200 (scripted above) are not compared.
        var reads = host.SourceReads.Count;
        var miss = (await ReviewShippedChanges.ResolveAsync(Router(host), ReviewHost.GitHub,
            [Bump("1.2.150", "1.2.200", "v{version}") with { Workflow = "release.yml" }], ct)).ShouldHaveSingleItem();
        miss.Failure.ShouldNotBeNull().ShouldContain("no workflow run named 1.2.200");
        miss.Comparison.ShouldBeNull();
        host.SourceReads.Count.ShouldBe(reads, "a version with no workflow run compares nothing, the template refs included");
        var missSection = ReviewShippedChanges.Section([hit, miss], 24_000);
        missSection.ShouldContain("Source range not resolved: no workflow run named 1.2.200 in release.yml", Case.Sensitive);
        foreach (var leak in new[] { "Bearer", "Authorization", "actions/workflows", "https://" })
            missSection.ShouldNotContain(leak, Case.Insensitive, "the section names the workflow and the SHAs, never a credential or the request");

        // A failed lookup is unresolved too, and its message (which carries the request path) stays out of the section.
        host.WorkflowFailure = _ => new CodeHostException(CodeHostFailureKind.Rejected,
            "GitHub GET repos/acme/orders/actions/workflows/release.yml/runs?per_page=30: 401 Bearer tok-leak", 401);
        var failed = (await ReviewShippedChanges.ResolveAsync(Router(host), ReviewHost.GitHub, [bump], ct)).ShouldHaveSingleItem();
        failed.Failure.ShouldNotBeNull().ShouldContain("release.yml");
        failed.Failure.ShouldNotContain("tok-leak");
        failed.Failure.ShouldNotContain("actions/workflows");
        host.SourceReads.Count.ShouldBe(reads, "a failed lookup compares nothing");
        host.WorkflowFailure = null;

        // A workflow that is not one file name or id is never looked up.
        var lookups = host.WorkflowReads.Count;
        foreach (var bad in new[] { "..", ".", "a/b", "release.yml?x=1", "release yml", new string('a', 300) })
        {
            var refused = (await ReviewShippedChanges.ResolveAsync(Router(host), ReviewHost.GitHub, [bump with { Workflow = bad }], ct)).ShouldHaveSingleItem();
            refused.Failure.ShouldNotBeNull(bad);
        }

        host.WorkflowReads.Count.ShouldBe(lookups, "an invalid workflow name makes no request");
        host.SourceReads.Count.ShouldBe(reads);

        // R-6: Workflow null keeps the RefTemplate compare.
        var plain = (await ReviewShippedChanges.ResolveAsync(Router(host), ReviewHost.GitHub, [Bump("1.2.150", "1.2.200", "v{version}")], ct))
            .ShouldHaveSingleItem();
        plain.Failure.ShouldBeNull();
        host.SourceReads.ShouldContain(("compare", "acme/orders", "v1.2.150", "v1.2.200"));
        host.WorkflowReads.Count.ShouldBe(lookups, "no workflow configured, no lookup");
    }

    /// <summary>CARD-2418 (D-7): a scripted image revision reader, by (registry, repository, tag); every read is recorded in call order.</summary>
    private sealed class ScriptedImageReader : IImageRevisionReader
    {
        public Dictionary<(string Registry, string Repository, string Tag), ImageRevision> Revisions { get; } = [];

        public List<(string Registry, string Repository, string Tag)> Reads { get; } = [];

        public Task<ImageRevision> ReadRevisionAsync(string registry, string repository, string tag, CancellationToken ct)
        {
            Reads.Add((registry, repository, tag));
            return Task.FromResult(Revisions.TryGetValue((registry, repository, tag), out var revision) ? revision : ImageRevision.Missing);
        }
    }

    [Test]
    [Timeout(20_000)]
    public async Task An_oci_label_compares_shas_and_a_failed_read_does_not(CancellationToken ct)
    {
        // CARD-2418 S7 (GitHub #95, D-7): with ImageRegistry and ImageRepository set, each version is read as a tag of that image and its
        // org.opencontainers.image.revision label is the commit compared. A missing label falls back to the RefTemplate refs (the landed
        // path); a failed read leaves the range unresolved and the template refs are not compared in its place.
        const string registry = "https://registry.example", image = "acme/orders-image";
        const string fromSha = "1010101010101010101010101010101010101010", toSha = "2020202020202020202020202020202020202020";
        const string path = "tenants/orders/prod/values.yaml";
        var source = new ReviewShippedSource
        {
            Files = ["tenants/**/values.yaml"], Keys = ["**.image.tag"], SourceRepo = "acme/orders", RefTemplate = "v{version}",
            ImageRegistry = registry, ImageRepository = image,
        };
        var host = ReadingHost();
        host.FileContents[(Base, path)] = "image:\n  repository: other.example/evil\n  tag: 1.2.100\n";
        host.FileContents[(Head, path)] = "image:\n  repository: other.example/evil\n  tag: 1.2.150\n";
        host.SourceComparisons[("acme/orders", fromSha, toSha)] =
            new CodeHostComparison(fromSha, toSha, "", 3, 0, [new("src/Orders/Outbox.cs", CodeHostFileStatus.Modified, 4, 1)]);
        foreach (var (from, to) in new[] { ("v1.2.100", "v1.2.150"), ("v1.2.150", "v1.2.200") })
            host.SourceComparisons[("acme/orders", from, to)] = new CodeHostComparison(from, to, "", 9, 0, [new("src/Template.cs", CodeHostFileStatus.Modified, 1, 1)]);
        var reader = new ScriptedImageReader();
        reader.Revisions[(registry, image, "1.2.100")] = ImageRevision.Found(fromSha);
        reader.Revisions[(registry, image, "1.2.150")] = ImageRevision.Found(toSha);

        var bump = (await ReviewShippedChanges.DetectAsync(host, Deployments, new CodeHostRange(Base, Head),
            [new(path, CodeHostFileStatus.Modified, 1, 1)], [source], ct)).ShouldHaveSingleItem();
        var found = (await ReviewShippedChanges.ResolveAsync(Router(host), ReviewHost.GitHub, [bump], ct, reader)).ShouldHaveSingleItem();

        host.SourceReads.ShouldContain(("compare", "acme/orders", fromSha, toSha), "the two revision labels are the compared range");
        found.Failure.ShouldBeNull();
        host.SourceReads.ShouldNotContain(r => r.From.StartsWith('v') || r.To.StartsWith('v'), "a found pair does not compare the template refs");
        reader.Reads.ShouldBe([(registry, image, "1.2.100"), (registry, image, "1.2.150")],
            "the configured registry and image, never the repository written in the values file");
        var foundSection = ReviewShippedChanges.Section([found], 24_000);
        foundSection.ShouldContain($"acme/orders {fromSha}..{toSha}: 3 commits, 1 files.", Case.Sensitive);
        foundSection.ShouldContain($"Image {image} revision labels: 1.2.100 at {fromSha}, 1.2.150 at {toSha}.", Case.Sensitive);
        foundSection.ShouldNotContain("src/Template.cs", Case.Sensitive);

        // The newer tag has no label: the landed RefTemplate compare.
        reader.Revisions[(registry, image, "1.2.200")] = ImageRevision.Missing;
        var missing = (await ReviewShippedChanges.ResolveAsync(Router(host), ReviewHost.GitHub,
            [Bump("1.2.150", "1.2.200", "v{version}") with { ImageRegistry = registry, ImageRepository = image }], ct, reader)).ShouldHaveSingleItem();
        missing.Failure.ShouldBeNull();
        missing.FromSha.ShouldBeNull();
        host.SourceReads.ShouldContain(("compare", "acme/orders", "v1.2.150", "v1.2.200"), "a missing label falls back to the template refs");

        // The newer tag's read fails: unresolved, and the template refs (scripted above) are not compared.
        reader.Revisions[(registry, image, "1.2.200")] = ImageRevision.Failed("HTTP 500");
        var reads = host.SourceReads.Count;
        var failed = (await ReviewShippedChanges.ResolveAsync(Router(host), ReviewHost.GitHub,
            [Bump("1.2.150", "1.2.200", "v{version}") with { ImageRegistry = registry, ImageRepository = image }], ct, reader)).ShouldHaveSingleItem();
        failed.Failure.ShouldNotBeNull().ShouldContain("1.2.200");
        failed.Failure.ShouldContain("HTTP 500");
        failed.Comparison.ShouldBeNull();
        host.SourceReads.Count.ShouldBe(reads, "a failed read compares nothing, the template refs included");
        ReviewShippedChanges.Section([failed], 24_000).ShouldContain("Source range not resolved: ", Case.Sensitive);

        // A failed older read is not followed by a read of the newer tag.
        reader.Revisions[(registry, image, "1.2.100")] = ImageRevision.Failed("no response within 10 s");
        var readsBefore = reader.Reads.Count;
        (await ReviewShippedChanges.ResolveAsync(Router(host), ReviewHost.GitHub, [bump], ct, reader)).ShouldHaveSingleItem()
            .Failure.ShouldNotBeNull().ShouldContain("no response within 10 s");
        reader.Reads.Count.ShouldBe(readsBefore + 1);
        host.SourceReads.Count.ShouldBe(reads);
        reader.Revisions[(registry, image, "1.2.100")] = ImageRevision.Found(fromSha);

        // A label the reader called found but that is not a full lowercase commit SHA is not compared.
        reader.Revisions[(registry, image, "1.2.150")] = ImageRevision.Found(toSha.ToUpperInvariant().Replace('0', 'A'));
        (await ReviewShippedChanges.ResolveAsync(Router(host), ReviewHost.GitHub, [bump], ct, reader)).ShouldHaveSingleItem()
            .Failure.ShouldNotBeNull();
        host.SourceReads.Count.ShouldBe(reads);
        reader.Revisions[(registry, image, "1.2.150")] = ImageRevision.Found(toSha);

        // A registry that is not allowlisted, and a server with no reader, compare the template refs.
        reader.Revisions[(registry, image, "1.2.100")] = ImageRevision.NotAllowed;
        (await ReviewShippedChanges.ResolveAsync(Router(host), ReviewHost.GitHub, [bump], ct, reader)).ShouldHaveSingleItem().Failure.ShouldBeNull();
        host.SourceReads.ShouldContain(("compare", "acme/orders", "v1.2.100", "v1.2.150"));
        reads = host.SourceReads.Count;
        (await ReviewShippedChanges.ResolveAsync(Router(host), ReviewHost.GitHub, [bump], ct)).ShouldHaveSingleItem().Failure.ShouldBeNull();
        host.SourceReads.Count.ShouldBe(reads + 2, "the compare and diff of the template refs");

        // A Workflow wins over the image, and a source without ImageRepository carries no image.
        readsBefore = reader.Reads.Count;
        await ReviewShippedChanges.ResolveAsync(Router(host), ReviewHost.GitHub, [bump with { Workflow = "release.yml" }], ct, reader);
        reader.Reads.Count.ShouldBe(readsBefore, "a workflow source is not read from the registry");
        source.ImageRepository = " ";
        (await ReviewShippedChanges.DetectAsync(host, Deployments, new CodeHostRange(Base, Head),
            [new(path, CodeHostFileStatus.Modified, 1, 1)], [source], ct)).ShouldHaveSingleItem().ImageRegistry.ShouldBeNull();
    }

    /// <summary>Forwards the scripted host and counts the deployment lists the soak note asks for (SourceReads does not record them).</summary>
    private sealed class CountingDeployments(ScriptedCodeHost inner) : ICodeHost
    {
        public int DeploymentLists { get; private set; }

        public CodeHostException? DeploymentsFailure { get; set; }

        /// <summary>Answers null, as a host with no deployments API does (the <see cref="ICodeHost"/> default).</summary>
        public bool NoDeploymentsApi { get; set; }

        public Task<IReadOnlyList<CodeHostDeployment>?> ListDeploymentsAsync(CodeHostTarget target, string environment, int max, CancellationToken ct)
        {
            DeploymentLists++;
            if (DeploymentsFailure is { } failure)
                throw failure;
            return NoDeploymentsApi ? Task.FromResult<IReadOnlyList<CodeHostDeployment>?>(null) : inner.ListDeploymentsAsync(target, environment, max, ct);
        }

        public bool Serves(ReviewHost kind) => inner.Serves(kind);

        public CodeHostCapabilities Capabilities => inner.Capabilities;

        public Task<CodeHostPullRequest> GetPullRequestAsync(CodeHostTarget target, CancellationToken ct) => inner.GetPullRequestAsync(target, ct);

        public Task<IReadOnlyList<CodeHostChangedFile>> ListChangedFilesAsync(CodeHostTarget target, CodeHostRange range, CancellationToken ct) =>
            inner.ListChangedFilesAsync(target, range, ct);

        public Task<string> GetDiffAsync(CodeHostTarget target, CodeHostRange range, CancellationToken ct) => inner.GetDiffAsync(target, range, ct);

        public Task<CodeHostComparison> CompareAsync(CodeHostTarget target, string fromRef, string toRef, CancellationToken ct) =>
            inner.CompareAsync(target, fromRef, toRef, ct);

        public Task<CodeHostBranchState> GetBranchStateAsync(CodeHostTarget target, string baseRef, string headSha, CancellationToken ct) =>
            inner.GetBranchStateAsync(target, baseRef, headSha, ct);

        public Task<IReadOnlyList<string>> ListFilesAsync(CodeHostTarget target, string sha, string directory, CancellationToken ct) =>
            inner.ListFilesAsync(target, sha, directory, ct);

        public Task<string?> ReadFileAsync(CodeHostTarget target, string sha, string path, CancellationToken ct) => inner.ReadFileAsync(target, sha, path, ct);

        public Task<CodeHostPostedReview> PostReviewAsync(CodeHostTarget target, CodeHostReview review, CancellationToken ct) =>
            inner.PostReviewAsync(target, review, ct);

        public Task<CodeHostThreadReply> ReplyToThreadAsync(CodeHostTarget target, string commentId, string body, CancellationToken ct) =>
            inner.ReplyToThreadAsync(target, commentId, body, ct);

        public Task ResolveThreadAsync(CodeHostTarget target, string threadId, CancellationToken ct) => inner.ResolveThreadAsync(target, threadId, ct);

        public Task SetCommitStatusAsync(CodeHostTarget target, string sha, CodeHostCommitStatus status, CancellationToken ct) =>
            inner.SetCommitStatusAsync(target, sha, status, ct);

        public Task ApproveAsync(CodeHostTarget target, string headSha, string body, CancellationToken ct) => inner.ApproveAsync(target, headSha, body, ct);

        public Task<CodeHostBranchUpdate> UpdateBranchAsync(CodeHostTarget target, string expectedHeadSha, CancellationToken ct) =>
            inner.UpdateBranchAsync(target, expectedHeadSha, ct);

        public Task<CodeHostMerge> MergeAsync(CodeHostTarget target, string expectedHeadSha, string method, CancellationToken ct) =>
            inner.MergeAsync(target, expectedHeadSha, method, ct);

        public Task<IReadOnlyList<CodeHostOpenPullRequest>> ListOpenPullRequestsAsync(CodeHostTarget target, CancellationToken ct) =>
            inner.ListOpenPullRequestsAsync(target, ct);

        public Task<IReadOnlyList<CodeHostConversationComment>> ListConversationCommentsAsync(CodeHostTarget target, DateTime since, CancellationToken ct) =>
            inner.ListConversationCommentsAsync(target, since, ct);

        public Task<CodeHostThreadReply> PostConversationCommentAsync(CodeHostTarget target, string body, CancellationToken ct) =>
            inner.PostConversationCommentAsync(target, body, ct);

        public Task AddCommentReactionAsync(CodeHostTarget target, string commentId, string reaction, CancellationToken ct) =>
            inner.AddCommentReactionAsync(target, commentId, reaction, ct);

        public Task<IReadOnlyList<CodeHostCommit>?> ListCommitsAsync(CodeHostTarget target, string baseSha, string headSha, CancellationToken ct) =>
            inner.ListCommitsAsync(target, baseSha, headSha, ct);
    }

    [Test]
    [Timeout(20_000)]
    public async Task The_section_names_rollback_and_the_other_deployment_notes(CancellationToken ct)
    {
        // CARD-2418 S9 (GitHub #95, D-9): deployment notes on a resolved range. Rollback, config keys, same build, rollout strategy and
        // soak are pack lines; IsSchemaOrMigration and NormalReason are unchanged.
        const string migration = "src/Orders/Migrations/20261101_AddOutbox.cs";
        const string toSha = "dddddddddddddddddddddddddddddddddddddddd";
        var bump = Bump("1.2.100", "1.2.150", "v{version}");
        var comparison = new CodeHostComparison("cccccccccccccccccccccccccccccccccccccccc", toSha, "", 2, 0,
        [
            new("src/Orders/Publisher.cs", CodeHostFileStatus.Modified, 20, 5),
            new(migration, CodeHostFileStatus.Added, 80, 0),
            new("src/Orders/Migrations/20261102_IndexOutbox.cs", CodeHostFileStatus.Added, 10, 0),
        ]);
        var section = ReviewShippedChanges.Section([new ShippedRange(bump, comparison, null, null)], 24_000);

        section.ShouldContain($"Rollback: {migration} is in the range; a rollback has to undo that migration.", Case.Sensitive);
        section.ShouldNotContain("20261102_IndexOutbox.cs is in the range", Case.Sensitive, "only the first migration path is named");
        section.ShouldContain("Soak: no lower environment is configured.", Case.Sensitive);
        section.ShouldContain("Deployment strategy: not named in tenants/orders/values.yaml.", Case.Sensitive);
        section.ShouldNotContain("Config keys", Case.Sensitive, "a bump that read no keys names none");
        section.ShouldNotContain("Same build", Case.Sensitive, "no other bump ships 1.2.150");
        section.IndexOf("Rollback:", StringComparison.Ordinal).ShouldBeLessThan(section.IndexOf("Migrations and schema files:", StringComparison.Ordinal),
            "the notes follow the range line, before the file list");
        ReviewShippedChanges.Section([new ShippedRange(bump, comparison with { Files = [new("src/Orders/Publisher.cs", CodeHostFileStatus.Modified, 1, 1)] },
            null, null)], 24_000).ShouldNotContain("Rollback:", Case.Sensitive, "a range with no migration path has no rollback line");

        // An empty SoakEnvironment is never read.
        var host = new ScriptedCodeHost();
        var counting = new CountingDeployments(host);
        host.SourceComparisons[(bump.SourceRepo, bump.FromRef, bump.ToRef)] = comparison;
        var unsoaked = (await ReviewShippedChanges.ResolveAsync(Router(counting), ReviewHost.GitHub, [bump], ct)).ShouldHaveSingleItem();
        counting.DeploymentLists.ShouldBe(0, "no lower environment is configured");
        unsoaked.Failure.ShouldBeNull();
        ReviewShippedChanges.Section([unsoaked], 24_000).ShouldContain("Soak: no lower environment is configured.", Case.Sensitive);

        // Config keys and rollout keys come from the deployment file at detect.
        var reading = ReadingHost();
        const string path = "tenants/orders/prod/values.yaml";
        reading.FileContents[(Base, path)] = "image:\n  tag: 1.2.100\nreplicas: 2\nstrategy:\n  type: RollingUpdate\nlegacyQueue: orders-v1\nblank: x\n";
        reading.FileContents[(Head, path)] = "image:\n  tag: 1.2.150\nreplicas: 3\nstrategy:\n  type: Recreate\noutbox:\n  enabled: true\nblank: \"\"\n";
        var source = new ReviewShippedSource
        {
            Files = ["tenants/**/values.yaml"], Keys = ["**.image.tag"], SourceRepo = "acme/orders", RefTemplate = "v{version}", SoakEnvironment = "staging",
        };
        var detected = (await ReviewShippedChanges.DetectAsync(reading, Deployments, new CodeHostRange(Base, Head),
            [new(path, CodeHostFileStatus.Modified, 4, 4)], [source], ct)).ShouldHaveSingleItem();
        detected.ShouldBe(new ShippedBump(path, "image.tag", "1.2.100", "1.2.150", "acme/orders", "v1.2.100", "v1.2.150") { SoakEnvironment = "staging" },
            "the notes read from the file are not part of the bump's identity");
        detected.KeysAdded.ShouldBe(["outbox.enabled"]);
        detected.KeysRemoved.ShouldBe(["blank", "legacyQueue"]);
        detected.RolloutChanges.ShouldBe(["replicas=3", "strategy.type=Recreate"]);

        // A set SoakEnvironment reads it once; another bump to the same build is named.
        host.Deployments[("acme/orders", "staging")] =
        [
            new("41", toSha, "v1.2.150", "staging", "ci", new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), "success", null, null, null, null),
        ];
        var billing = new ShippedBump("tenants/billing/values.yaml", "image.tag", "1.2.140", "1.2.150", "acme/billing", "v1.2.140", "v1.2.150");
        var ranges = await ReviewShippedChanges.ResolveAsync(Router(counting), ReviewHost.GitHub, [detected, billing], ct);
        counting.DeploymentLists.ShouldBe(1, "one list for the soaked bump; the billing bump has no environment and did not resolve");
        ranges[0].Failure.ShouldBeNull();
        var notes = ReviewShippedChanges.Section(ranges, 24_000);
        notes.ShouldContain("Config keys added: outbox.enabled.", Case.Sensitive);
        notes.ShouldContain("Config keys removed: blank, legacyQueue.", Case.Sensitive);
        notes.ShouldContain("Same build 1.2.150 also changes image.tag in tenants/billing/values.yaml.", Case.Sensitive);
        notes.ShouldContain("Deployment: replicas=3.", Case.Sensitive);
        notes.ShouldContain("Deployment: strategy.type=Recreate.", Case.Sensitive);
        notes.ShouldNotContain("Deployment strategy: not named", Case.Sensitive);
        notes.ShouldContain($"Soak: staging has {toSha} (success).", Case.Sensitive);

        // A deployment that did not succeed, and a failed read, keep the range resolved.
        host.Deployments[("acme/orders", "staging")][0] = host.Deployments[("acme/orders", "staging")][0] with { State = "failure" };
        var failedDeploy = (await ReviewShippedChanges.ResolveAsync(Router(counting), ReviewHost.GitHub, [detected], ct)).ShouldHaveSingleItem();
        ReviewShippedChanges.Section([failedDeploy], 24_000).ShouldContain($"Soak: staging has no successful deployment of {toSha}.", Case.Sensitive);
        counting.DeploymentsFailure = new CodeHostException(CodeHostFailureKind.Unavailable, "GET https://api.github.com/repos/acme/orders/deployments failed", 502);
        var unread = (await ReviewShippedChanges.ResolveAsync(Router(counting), ReviewHost.GitHub, [detected], ct)).ShouldHaveSingleItem();
        unread.Failure.ShouldBeNull("a soak read that fails leaves the range resolved");
        var unreadSection = ReviewShippedChanges.Section([unread], 24_000);
        unreadSection.ShouldContain("Soak: staging was not read (Unavailable, HTTP 502).", Case.Sensitive);
        unreadSection.ShouldNotContain("api.github.com", Case.Sensitive, "the request is not named");
        counting.DeploymentLists.ShouldBe(3);

        // A host with no deployments API (null) is not an empty list: the range stays resolved and the line says so.
        counting.DeploymentsFailure = null;
        counting.NoDeploymentsApi = true;
        var noApi = (await ReviewShippedChanges.ResolveAsync(Router(counting), ReviewHost.GitHub, [detected], ct)).ShouldHaveSingleItem();
        noApi.Failure.ShouldBeNull("a host with no deployments API leaves the range resolved");
        var noApiSection = ReviewShippedChanges.Section([noApi], 24_000);
        noApiSection.ShouldContain("Soak: staging was not read (the host has no deployments API).", Case.Sensitive);
        noApiSection.ShouldNotContain("has no successful deployment", Case.Sensitive, "null is not an empty deployments list");
        counting.DeploymentLists.ShouldBe(4);
    }
}
