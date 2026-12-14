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

    private static CodeHostRouter Router(ScriptedCodeHost host, bool configured = true)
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
}
