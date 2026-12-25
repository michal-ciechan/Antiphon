using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #232: a change that relies on a first-party package's behaviour is reviewed with that package's source at the version the
/// change resolves: mapped by id prefix to its repo and tag, offered to the groups that name it, listed with the newer versions'
/// notes and commits, and read by the verifier for a finding that names it.
/// </summary>
[Category("Unit")]
public class ReviewPackageSourcesTests
{
    private const string Base = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Head = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string Tag153 = "c153c153c153c153c153c153c153c153c153c153";
    private const string Tag160 = "c160c160c160c160c160c160c160c160c160c160";
    private const string Tag170 = "c170c170c170c170c170c170c170c170c170c170";
    private static readonly CodeHostTarget Target = new("github", ReviewHost.GitHub, "acme/orders", 7);

    private static readonly ReviewPackageSource Identity = new() { IdPrefix = "Acme.Identity", Repo = "acme/identity", Paths = ["src"] };

    private static string Lock(params (string Id, string Version)[] packages) =>
        "{\"version\":1,\"dependencies\":{\"net9.0\":{" + string.Join(",", packages.Select(p =>
            $"\"{p.Id}\":{{\"type\":\"Direct\",\"requested\":\"[{p.Version}, )\",\"resolved\":\"{p.Version}\",\"dependencies\":{{}}}}")) + "}}}";

    private static ScriptedCodeHost IdentityHost()
    {
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true };
        foreach (var sha in new[] { Base, Head })
        {
            host.FileContents[(sha, "src/Orders/Orders.csproj")] = "<Project Sdk=\"Microsoft.NET.Sdk.Web\"></Project>";
            host.FileContents[(sha, "src/Orders/packages.lock.json")] = Lock(("Acme.Identity.AspNetCore", "1.5.3"), ("Grpc.AspNetCore", "2.66.0"));
        }

        host.Tags["acme/identity"] =
        [
            new("v1.7.0", Tag170), new("v1.6.0", Tag160), new("nightly", "ffff"), new("v1.5.3", Tag153), new("v1.5.2", "c152"),
        ];
        host.Releases["acme/identity"] =
        [
            new("v1.7.0", "1.7.0", "Let a validly signed token through when the userinfo call fails (#41).", null),
            new("v1.6.0", "1.6.0", "Cache userinfo responses.", null),
        ];
        host.RangeCommits[("acme/identity", "v1.5.3", "v1.7.0")] =
        [
            new("1111111aaaa", ["0"], "Cache userinfo responses"),
            new("2222222bbbb", ["1111111aaaa"], "Let a validly signed token through when userinfo fails\n\nDetails."),
        ];
        return host;
    }

    private static readonly IReadOnlyList<CodeHostChangedFile> Changed = [new("src/Orders/Grpc/StreamEndpoint.cs", CodeHostFileStatus.Added, 40, 0)];

    [Test]
    public async Task A_mapped_package_resolves_to_its_tag_with_the_newer_versions_notes_and_commits()
    {
        var host = IdentityHost();

        var packages = await ReviewPackageSources.ResolveAsync(host, Target, Head, Base, Changed, [Identity], CancellationToken.None);

        var package = packages.ShouldHaveSingleItem("Grpc.AspNetCore has no configured prefix");
        (package.PackageId, package.Version, package.Repo, package.Tag, package.Sha, package.Problem, package.Bumped)
            .ShouldBe(("Acme.Identity.AspNetCore", "1.5.3", "acme/identity", "v1.5.3", Tag153, (string?)null, false));
        package.Projects.ShouldBe(["src/Orders/Orders.csproj"], "the project nearest the changed file");
        package.Paths.ShouldBe(["src"]);
        package.Folder.ShouldBe(".antiphon-packages/Acme.Identity.AspNetCore@1.5.3");
        package.Newer.Select(n => (n.Version, n.Tag)).ShouldBe([("1.6.0", "v1.6.0"), ("1.7.0", "v1.7.0")], "nightly is not a version; older tags are left out");
        package.Newer[^1].Notes.ShouldBe("Let a validly signed token through when the userinfo call fails (#41).");
        package.CommitRange.ShouldBe("v1.5.3..v1.7.0");
        package.Commits.ShouldBe(["1111111 Cache userinfo responses", "2222222 Let a validly signed token through when userinfo fails"]);
    }

    [Test]
    public async Task Every_changed_project_file_is_read_before_a_sibling_and_a_folder_counts_once_against_the_cap()
    {
        // GitHub #245: eight changed project files, one folder also holding a stray backup project file. Listing every project file of
        // that folder pushed the eighth changed one, the only project referencing Acme.Common.AspNetCore, past the cap, and the reviewer
        // read the library at Acme.Testing's version instead.
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true };
        var changed = new List<CodeHostChangedFile>();
        foreach (var name in new[] { "Acme.Service.Tests", "Acme.Service.Worker.Tests", "Acme.Service.Data.Tests", "Acme.Service.Jobs.Tests",
                     "Acme.Service.Data", "Acme.Service.Jobs", "Acme.Service.Api.Tests" })
        {
            host.FileContents[(Head, $"{name}/{name}.csproj")] =
                "<Project><ItemGroup><PackageReference Include=\"Acme.Testing\" Version=\"1.4.1449\" /></ItemGroup></Project>";
            changed.Add(new($"{name}/{name}.csproj", CodeHostFileStatus.Modified, 1, 1));
            changed.Add(new($"{name}/Widget.cs", CodeHostFileStatus.Modified, 4, 2));
        }

        host.FileContents[(Head, "Acme.Service.Tests/Acme - Backup.Service.Tests.csproj")] =
            "<Project><ItemGroup><PackageReference Include=\"Acme.Testing\" Version=\"1.0.0\" /></ItemGroup></Project>";
        host.FileContents[(Head, "Acme.Service.Api/Acme.Service.Api.csproj")] =
            "<Project><ItemGroup><PackageReference Include=\"Acme.Common.AspNetCore\" Version=\"1.5.347\" /></ItemGroup></Project>";
        changed.Add(new("Acme.Service.Api/Acme.Service.Api.csproj", CodeHostFileStatus.Modified, 1, 1));
        host.Tags["acme/common"] = [new("v1.5.347", "d347")];
        host.Tags["acme/testing"] = [new("v1.4.1449", "d1449"), new("v1.0.0", "d100")];
        ReviewPackageSource[] sources = [new() { IdPrefix = "Acme.Common", Repo = "acme/common" }, new() { IdPrefix = "Acme.Testing", Repo = "acme/testing" }];
        var warnings = new List<string>();

        var packages = await ReviewPackageSources.ResolveAsync(host, Target, Head, null, changed, sources, CancellationToken.None, warnings);

        var common = packages.Single(p => p.PackageId == "Acme.Common.AspNetCore");
        (common.Version, common.Tag, common.Sha).ShouldBe(("1.5.347", "v1.5.347", (string?)"d347"));
        common.Projects.ShouldBe(["Acme.Service.Api/Acme.Service.Api.csproj"]);
        packages.ShouldNotContain(p => p.Version == "1.0.0", "the folder's changed project file stands for it; the stray sibling is not read");
        warnings.ShouldBeEmpty();
    }

    [Test]
    public void Projects_past_the_folder_cap_are_left_out_and_named()
    {
        var names = Enumerable.Range(1, ReviewPackageSources.MaxProjects + 2).Select(i => $"src/P{i:D2}/P{i:D2}.csproj").ToList();
        string[] changed = [.. names.Select(n => n[..n.LastIndexOf('/')] + "/Code.cs")];
        string[] tree = [.. names, "src/P01/P01.Backup.csproj"];

        var (read, leftOut) = ReviewPackageSources.SelectProjects(changed, tree);

        read.Count.ShouldBe(ReviewPackageSources.MaxProjects + 1, "a folder counts once: P01's two project files take one slot");
        read.ShouldContain("src/P01/P01.Backup.csproj");
        leftOut.ShouldBe([names[^2], names[^1]]);
    }

    [Test]
    public async Task A_missing_tag_names_the_nearest_lower_and_a_range_or_bump_is_recorded()
    {
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true };
        host.FileContents[(Head, "Directory.Packages.props")] =
            "<Project><ItemGroup><PackageVersion Include=\"Acme.Billing\" Version=\"2.0.1\" /><PackageVersion Include=\"Acme.Flags\" Version=\"1.*\" /></ItemGroup></Project>";
        host.FileContents[(Base, "Directory.Packages.props")] =
            "<Project><ItemGroup><PackageVersion Include=\"Acme.Billing\" Version=\"2.0.0\" /><PackageVersion Include=\"Acme.Flags\" Version=\"1.*\" /></ItemGroup></Project>";
        foreach (var sha in new[] { Base, Head })
            host.FileContents[(sha, "src/Pay/Pay.csproj")] = "<Project><ItemGroup><PackageReference Include=\"Acme.Billing\" /></ItemGroup></Project>";
        host.Tags["acme/billing"] = [new("release-2.1.0", "e210"), new("release-2.0.0", "e200")];
        host.RangeCommits[("acme/billing", "release-2.0.0", "release-2.1.0")] = [new("3333333cccc", ["0"], "Retry refunds")];
        ReviewPackageSource[] sources =
        [
            new() { IdPrefix = "Acme.", Repo = "acme/platform" },
            new() { IdPrefix = "Acme.Billing", Repo = "acme/billing", TagPattern = "release-{version}" },
        ];

        var packages = await ReviewPackageSources.ResolveAsync(host, Target, Head, Base, [new("src/Pay/Refunds.cs", CodeHostFileStatus.Modified, 3, 1)],
            sources, CancellationToken.None);

        var billing = packages.Single(p => p.PackageId == "Acme.Billing");
        billing.Repo.ShouldBe("acme/billing", "the longest matching prefix wins");
        billing.Sha.ShouldBeNull();
        billing.Problem.ShouldBe("acme/billing has no tag release-2.0.1 (the nearest lower is release-2.0.0)");
        billing.Bumped.ShouldBeTrue("the base resolved 2.0.0");
        billing.Newer.Select(n => n.Version).ShouldBe(["2.1.0"]);
        billing.CommitRange.ShouldBe("release-2.0.0..release-2.1.0", "with no exact tag the log starts at the nearest lower one");
        var flags = packages.Single(p => p.PackageId == "Acme.Flags");
        flags.Problem!.ShouldContain("declared as 1.*");
        flags.Bumped.ShouldBeFalse();
    }

    [Test]
    public async Task A_package_is_offered_to_groups_whose_checks_name_it_or_whose_pack_references_it_and_a_bump_to_all()
    {
        var package = (await ReviewPackageSources.ResolveAsync(IdentityHost(), Target, Head, Base, Changed, [Identity], CancellationToken.None)).Single();
        var unresolved = package with { PackageId = "Acme.Identity.Clients", Sha = null, Problem = "acme/identity has no tag v9.0.0", Newer = [], CommitRange = null, Commits = [] };
        var bumped = package with { PackageId = "Contoso.Tools", Bumped = true, Newer = [], CommitRange = null, Commits = [] };
        var check = new ReviewCheck("ORG-0001", "Machine callers through a user authentication pipeline", "security", ReviewSeverity.Major, [], "active",
            false, ReviewCheckTriggers.None, [], [new ReviewCheckSection("reviewer", "Body", "Read how Acme.Identity.* validates tokens.")], "h", "org");

        var offered = ReviewPackageSources.Offer([package, unresolved, bumped],
        [
            ("security", "## Diff\n+ using Acme.Identity.AspNetCore;\n", []),
            ("style", "## Diff\n+ var x = 1;\n", []),
            ("auth", "## Diff\n+ var y = 2;\n", [check]),
        ]);

        offered[0].Groups.ShouldBe(["security", "auth"], "the pack references the package, and the check names its namespace");
        offered[2].Groups.ShouldBe(["security", "style", "auth"], "a package the change bumps goes to every group");
        ReviewPackageSources.Checkouts(offered).Select(c => (c.Repo, c.Folder))
            .ShouldBe([("acme/identity", ".antiphon-packages/Acme.Identity.AspNetCore@1.5.3"), ("acme/identity", ".antiphon-packages/Contoso.Tools@1.5.3")],
                "only an offered package whose tag resolved is checked out");
        ReviewPackageSources.Section(offered, "style").ShouldContain("Contoso.Tools 1.5.3 (changed by this pull request)");
        ReviewPackageSources.Section(offered, "style").ShouldNotContain("Acme.Identity.AspNetCore");
        var section = ReviewPackageSources.Section(offered, "security");
        section.ShouldContain("## First-party package sources");
        section.ShouldContain("acme/identity at tag v1.5.3 (c153c15), in `.antiphon-packages/Acme.Identity.AspNetCore@1.5.3/` (the package source is under `src/`)");
        section.ShouldContain("Acme.Identity.Clients 1.5.3, used by src/Orders/Orders.csproj: source not checked out: acme/identity has no tag v9.0.0");
        section.ShouldContain("Newer versions: 1.6.0, 1.7.0 (newest last).");
        section.ShouldContain("Release notes 1.7.0: Let a validly signed token through when the userinfo call fails (#41).");
        section.ShouldContain("Commits v1.5.3..v1.7.0:\n  - 1111111 Cache userinfo responses\n");
        section.ShouldContain("raise no finding on its own code");
        ReviewPackageSources.Section(offered, "nobody").ShouldBe("");
        ReviewPackageSources.Notes(offered).ShouldContain("Acme.Identity.AspNetCore 1.5.3 -> acme/identity v1.5.3, offered to 2 groups, newest 1.7.0");
    }

    [Test]
    public async Task The_verifier_gets_the_package_units_holding_the_identifiers_a_finding_names()
    {
        var host = IdentityHost();
        var package = (await ReviewPackageSources.ResolveAsync(host, Target, Head, Base, Changed, [Identity], CancellationToken.None)).Single();
        host.FileContents[(Tag153, "src/Acme.Identity.AspNetCore/UserInfoEvents.cs")] = """
            namespace Acme.Identity.AspNetCore;

            public sealed class UserInfoEvents
            {
                public async Task OnTokenValidated(TokenValidatedContext context)
                {
                    var roles = await userInfo.GetRolesAsync(context.SecurityToken);
                    if (roles.Count == 0)
                        context.Fail("no role claims from userinfo");
                }

                public string Describe() => "events";
            }
            """;
        host.FileContents[(Tag153, "src/Acme.Identity.AspNetCore/Options.cs")] = "namespace Acme.Identity.AspNetCore;\npublic sealed class IdentityOptions { public string Authority { get; set; } = \"\"; }\n";
        host.FileContents[(Tag153, "tests/UserInfoEventsTests.cs")] = "public class UserInfoEventsTests { void OnTokenValidated() { } }";
        host.FileContents[(Tag153, "docs/OnTokenValidated.md")] = "OnTokenValidated";
        var named = Candidate("F1", "Machine callers fail in Acme.Identity.AspNetCore's OnTokenValidated",
            "The package's OnTokenValidated event calls userinfo and calls context.Fail when no roles come back.");
        var unrelated = Candidate("F2", "The retry loop never ends", "RetryLoop has no exit.");

        var contexts = await ReviewPackageSources.VerifyContextsAsync(host, Target, [package], [named, unrelated],
            [new ReviewCSharpUnitSplitter()], CancellationToken.None);

        var context = contexts.ShouldHaveSingleItem("only the finding that names the package gets its source");
        context.Selection.CandidateId.ShouldBe("F1");
        context.Selection.Scorer.ShouldBe(ReviewPackageSources.Scorer);
        context.Selection.Units.ShouldAllBe(u => u.Path == "acme/identity@v1.5.3/src/Acme.Identity.AspNetCore/UserInfoEvents.cs");
        context.Text.ShouldContain("context.Fail(\"no role claims from userinfo\")");
        context.Text.ShouldNotContain("UserInfoEventsTests", Case.Sensitive, "tests and files outside the package paths are not read");
        context.Text.ShouldNotContain("IdentityOptions");
    }

    // GitHub #253: an eval case on the Local code host (a pinned commit pair in a local clone) has no credential for another repo, so
    // the package repo is read on its own host: github by default, or the host the entry or the repo's code-host row names.
    private static readonly CodeHostTarget LocalTarget = new("local", ReviewHost.Local, "acme/orders", null, "C:/clones/orders");

    private static CodeHostRouter Router(ICodeHost github, params ReviewCodeHostRepo[] repos)
    {
        var settings = new ReviewCodeHostSettings { Repos = [.. repos] };
        settings.Hosts["ghe"] = new ReviewCodeHost { Kind = ReviewHost.GitHub };
        settings.ApplyDefaults();
        return new CodeHostRouter([github], Options.Create(settings));
    }

    /// <summary>The Local case's own host: it reads the change's files, but lists no package repo's tags.</summary>
    private static ScriptedCodeHost LocalCaseHost()
    {
        var host = IdentityHost();
        host.Tags.Clear();
        host.Releases.Clear();
        host.RangeCommits.Clear();
        return host;
    }

    [Test]
    public async Task A_local_eval_case_reads_the_package_repo_on_github_like_a_live_run()
    {
        var local = LocalCaseHost();
        var github = IdentityHost();
        var reviewed = new CodeHostBinding(local, LocalTarget);
        var router = Router(github);

        var before = (await ReviewPackageSources.ResolveAsync(local, LocalTarget, Head, Base, Changed, [Identity], CancellationToken.None)).Single();
        before.Sha.ShouldBeNull("without a binder the local host lists no tags of another repo (the defect)");
        before.Problem.ShouldBe("the tags of acme/identity could not be read on code host 'local' with its credential");

        var package = (await ReviewPackageSources.ResolveAsync(local, LocalTarget, Head, Base, Changed, [Identity], CancellationToken.None,
            repoHost: (repo, hostId) => router.ResolveRelatedRepo(repo, hostId, reviewed))).Single();

        (package.Sha, package.Problem, package.Host).ShouldBe((Tag153, (string?)null, "github"));
        package.Newer.Select(n => n.Tag).ShouldBe(["v1.6.0", "v1.7.0"]);
        package.CommitRange.ShouldBe("v1.5.3..v1.7.0");
    }

    [Test]
    public async Task A_local_eval_case_verifier_reads_the_package_units_on_the_package_host()
    {
        var local = LocalCaseHost();
        var github = IdentityHost();
        var reviewed = new CodeHostBinding(local, LocalTarget);
        var router = Router(github);
        ReviewPackageSources.PackageRepoBinder binder = (repo, hostId) => router.ResolveRelatedRepo(repo, hostId, reviewed);
        var package = (await ReviewPackageSources.ResolveAsync(local, LocalTarget, Head, Base, Changed, [Identity], CancellationToken.None, repoHost: binder)).Single();
        github.FileContents[(Tag153, "src/Acme.Identity.AspNetCore/UserInfoEvents.cs")] =
            "namespace Acme.Identity.AspNetCore;\npublic sealed class UserInfoEvents { public void OnTokenValidated(object context) { Fail(); } void Fail() { } }\n";
        var named = Candidate("F1", "Machine callers fail in Acme.Identity.AspNetCore's OnTokenValidated", "OnTokenValidated fails the call.");

        var contexts = await ReviewPackageSources.VerifyContextsAsync(local, LocalTarget, [package], [named], [new ReviewCSharpUnitSplitter()],
            CancellationToken.None, binder);

        contexts.ShouldHaveSingleItem().Text.ShouldContain("OnTokenValidated");
    }

    [Test]
    public void A_related_repo_is_read_on_the_named_host_its_code_host_row_or_the_reviewed_host()
    {
        var github = IdentityHost();
        var router = Router(github,
            new ReviewCodeHostRepo { Repo = "acme/billing", Host = "ghe" },
            new ReviewCodeHostRepo { Repo = "acme/tools", LocalPath = "C:/clones/tools" });
        var localReviewed = new CodeHostBinding(LocalCaseHost(), LocalTarget);

        var byDefault = router.ResolveRelatedRepo("acme/identity", null, localReviewed);
        byDefault.Host.ShouldBeSameAs(github);
        byDefault.Target.ShouldBe(new CodeHostTarget("github", ReviewHost.GitHub, "acme/identity"));
        router.ResolveRelatedRepo("acme/identity", "ghe", localReviewed).Target.HostId.ShouldBe("ghe", "the entry's Host wins");
        router.ResolveRelatedRepo("acme/billing", null, localReviewed).Target.HostId.ShouldBe("ghe", "then the repo's code-host row");
        var localRepo = router.ResolveRelatedRepo("acme/tools", "local", localReviewed);
        localRepo.Host.ShouldBeSameAs(localReviewed.Host, "a repo on the case's own local host keeps its adapter");
        localRepo.Target.LocalPath.ShouldBe("C:/clones/tools");

        // A GitHub-hosted review keeps today's behaviour: its own adapter (a dry run's recorder included) and host id.
        var recorder = IdentityHost();
        var githubReviewed = new CodeHostBinding(recorder, new CodeHostTarget("ghe", ReviewHost.GitHub, "acme/orders", 7, null, "main", "feature"));
        var same = router.ResolveRelatedRepo("acme/identity", null, githubReviewed);
        same.Host.ShouldBeSameAs(recorder);
        same.Target.ShouldBe(new CodeHostTarget("ghe", ReviewHost.GitHub, "acme/identity"));

        Should.Throw<CodeHostException>(() => router.ResolveRelatedRepo("acme/identity", "nope", localReviewed))
            .Message.ShouldBe("Code host 'nope' for acme/identity is not configured (Review:CodeHosts:Hosts).");
    }

    [Test]
    public async Task A_package_host_that_is_not_configured_is_named_on_the_package()
    {
        var local = LocalCaseHost();
        var router = Router(IdentityHost());
        var reviewed = new CodeHostBinding(local, LocalTarget);
        var misnamed = new ReviewPackageSource { IdPrefix = "Acme.Identity", Repo = "acme/identity", Host = "gitlab" };

        var package = (await ReviewPackageSources.ResolveAsync(local, LocalTarget, Head, Base, Changed, [misnamed], CancellationToken.None,
            repoHost: (repo, hostId) => router.ResolveRelatedRepo(repo, hostId, reviewed))).Single();

        package.Sha.ShouldBeNull();
        package.Problem.ShouldBe("the tags of acme/identity could not be read: Code host 'gitlab' for acme/identity is not configured (Review:CodeHosts:Hosts).");
    }

    [Test]
    public void Versions_compare_as_semantic_versions_and_only_exact_ones_map_to_a_tag()
    {
        PackageVersion.Parse("1.10.0")!.CompareTo(PackageVersion.Parse("1.9.3")).ShouldBeGreaterThan(0);
        PackageVersion.Parse("2.0.0")!.CompareTo(PackageVersion.Parse("2.0.0-rc.2")).ShouldBeGreaterThan(0);
        PackageVersion.Parse("2.0.0-rc.10")!.CompareTo(PackageVersion.Parse("2.0.0-rc.2")).ShouldBeGreaterThan(0);
        PackageVersion.Parse("1.5")!.CompareTo(PackageVersion.Parse("1.5.0")).ShouldBe(0);
        ReviewPackageSources.Exact("[1.5.3]").ShouldBe("1.5.3");
        ReviewPackageSources.Exact("1.5.*").ShouldBeNull();
        ReviewPackageSources.Exact("[1.5,2.0)").ShouldBeNull();
        ReviewPackageSources.TagFor(new ReviewPackageSource { TagPattern = "{id}/{version}" }, "Acme.Auth", "[2.1.0]").ShouldBe("Acme.Auth/2.1.0");
    }

    private static FindingCandidate Candidate(string cid, string title, string body) =>
        new(cid, "security", "ORG-0001", ReviewSeverity.Major, 0.5, "src/Orders/Program.cs", 12, null, false, "AddAcmeIdentity()", title, body, null, [], null);
}
