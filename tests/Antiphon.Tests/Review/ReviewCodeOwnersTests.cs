using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Review;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #75: CODEOWNERS matching (last match wins, gitignore patterns), owner handles and the catalog fallback.</summary>
[Category("Unit")]
public class ReviewCodeOwnersTests
{
    private const string CodeOwners = """
        # Default owners
        *                       @acme/platform
        *.md                    docs-lead
        /server/                @acme/backend alice
        server/Migrations/**    @acme/dba
        client/**/*.tsx         @acme/web   # the UI
        /server/Generated.cs
        """;

    /// <summary>
    /// GitHub #75: CODEOWNERS is repository text, so stacked <c>**</c> segments must not let one intake backtrack without
    /// bound. Each rule matches under a 100 ms timeout, and a rule that times out counts as no match: an earlier rule
    /// that does match still decides the owners.
    /// </summary>
    [Test]
    [Arguments("/server/", "tools/server/a.cs", false)]
    [Arguments("server/", "tools/server/a.cs", true)]
    [Arguments("docs/*", "docs/nested/a.md", false)]
    [Arguments("docs/**", "docs/nested/a.md", true)]
    [Arguments("*.md", "nested/a.md", true)]
    public void Trigger_patterns_use_the_codeowners_matcher(string pattern, string path, bool matches)
    {
        var rule = new ReviewTriggerRule(Guid.NewGuid(),
            new(ReviewTriggerScope.Repo, "test", "database"),
            new() { Paths = [new() { Match = [pattern] }] });
        var compiled = ReviewTriggerPaths.CompileRule(rule).ShouldHaveSingleItem();
        compiled.Matches(path, null).ShouldBe(matches);
    }

    [Test]
    public void Trigger_patterns_treat_a_timeout_as_no_match()
    {
        var pattern = string.Concat(Enumerable.Repeat("**/", 12)) + "Lease.cs";
        var rule = new ReviewTriggerRule(Guid.NewGuid(),
            new(ReviewTriggerScope.Repo, "test", "database"),
            new() { Paths = [new() { Match = [pattern] }] });
        var compiled = ReviewTriggerPaths.CompileRule(rule).ShouldHaveSingleItem();
        compiled.Patterns!.ShouldHaveSingleItem().Match.MatchTimeout.ShouldBe(ReviewCodeOwners.MatchTimeout);
        compiled.Matches(string.Join("/", Enumerable.Repeat("a", 64)) + "/Other.cs", null).ShouldBeFalse();
    }

    [Test]
    public void GH75_Stacked_double_star_patterns_time_out_as_no_match()
    {
        var stacked = string.Concat(Enumerable.Repeat("**/", 12)) + "Lease.cs";
        var rules = ReviewCodeOwners.Parse("*.cs @acme/backend\n" + stacked + " @acme/leases\n");
        var bound = TimeSpan.FromMilliseconds(100);
        rules.Select(r => r.Match.MatchTimeout).ShouldAllBe(t => t == bound);

        var deep = string.Join("/", Enumerable.Repeat("a", 64));
        var total = System.Diagnostics.Stopwatch.StartNew();
        ReviewCodeOwners.OwnersOf(rules, "src/Lease.cs").ShouldBe(["@acme/leases"], "the stacked rule still matches its own file");
        ReviewCodeOwners.OwnersOf(rules, deep + "/Other.cx").ShouldBeEmpty("neither rule matches a .cx file");
        var timed = System.Diagnostics.Stopwatch.StartNew();
        ReviewCodeOwners.OwnersOf(rules, deep + "/Other.cs").ShouldBe(["@acme/backend"],
            "the stacked rule times out as no match, so the earlier rule decides");
        timed.Elapsed.ShouldBeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(90), "the stacked rule ran into its timeout");
        total.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
    }

    [Test]
    public void The_last_matching_line_wins_and_a_line_without_owners_clears()
    {
        var rules = ReviewCodeOwners.Parse(CodeOwners);
        rules.Count.ShouldBe(6);

        ReviewCodeOwners.OwnersOf(rules, "README.md").ShouldBe(["docs-lead"]);
        ReviewCodeOwners.OwnersOf(rules, "deep/nested/notes.md").ShouldBe(["docs-lead"], "a pattern with no slash matches at any depth");
        ReviewCodeOwners.OwnersOf(rules, "server/Api/Lease.cs").ShouldBe(["@acme/backend", "alice"]);
        ReviewCodeOwners.OwnersOf(rules, "server/Migrations/2026/Init.cs").ShouldBe(["@acme/dba"]);
        ReviewCodeOwners.OwnersOf(rules, "client/src/features/App.tsx").ShouldBe(["@acme/web"]);
        ReviewCodeOwners.OwnersOf(rules, "client/src/app.ts").ShouldBe(["@acme/platform"]);
        ReviewCodeOwners.OwnersOf(rules, "server/Generated.cs").ShouldBeEmpty("an owner-less line clears ownership");
        ReviewCodeOwners.OwnersOf(rules, "tools/server/x.cs").ShouldBe(["@acme/platform"], "/server/ is anchored at the root");
    }

    /// <summary>
    /// GitHub CODEOWNERS: <c>docs/*</c> matches the files directly in <c>docs/</c> but not further nested files, while
    /// <c>docs/</c>, <c>/docs/</c>, <c>docs</c> and <c>docs/**</c> cover everything under it.
    /// </summary>
    [Test]
    public void A_single_star_last_segment_stays_in_its_folder_as_GitHub_documents()
    {
        var rules = ReviewCodeOwners.Parse("docs/*  @acme/docs\napps/  @acme/apps\n/build/logs/  @acme/build\nlib/**  @acme/lib\n");
        ReviewCodeOwners.OwnersOf(rules, "docs/getting-started.md").ShouldBe(["@acme/docs"]);
        ReviewCodeOwners.OwnersOf(rules, "docs/build-app/troubleshooting.md").ShouldBeEmpty("GitHub: docs/* does not match nested files");
        ReviewCodeOwners.OwnersOf(rules, "docs/a/b.md").ShouldBeEmpty();
        ReviewCodeOwners.OwnersOf(rules, "src/apps/x/y.cs").ShouldBe(["@acme/apps"], "apps/ matches a folder at any depth");
        ReviewCodeOwners.OwnersOf(rules, "build/logs/2026/run.log").ShouldBe(["@acme/build"]);
        ReviewCodeOwners.OwnersOf(rules, "lib/a/b/c.cs").ShouldBe(["@acme/lib"]);
        ReviewCodeOwners.OwnersOf(ReviewCodeOwners.Parse("*  @acme/all\n"), "a/b/c.cs").ShouldBe(["@acme/all"], "a lone * still matches everything");
    }

    [Test]
    public void Handles_split_into_teams_and_users_and_emails_are_dropped()
    {
        var (teams, users) = ReviewCodeOwners.Split(["@acme/backend", "@alice", "bob", "carol@example.com", "@acme/Backend"]);
        teams.ShouldBe(["@acme/backend"]);
        users.ShouldBe(["alice", "bob"]);
    }

    [Test]
    public void A_catalog_owner_maps_group_to_team_and_user_to_login()
    {
        ReviewCodeOwners.CatalogOwner("apiVersion: backstage.io/v1alpha1\nkind: Component\nspec:\n  owner: group:default/payments\n")
            .ShouldBe("@payments");
        ReviewCodeOwners.CatalogOwner("spec:\n  owner: user:jdoe\n").ShouldBe("jdoe");
        ReviewCodeOwners.CatalogOwner("spec:\n  owner: platform-team\n").ShouldBe("@platform-team");
        ReviewCodeOwners.CatalogOwner("kind: Location\n---\nspec:\n  owner: group:orders\n").ShouldBe("@orders", "the first document with an owner");
        ReviewCodeOwners.CatalogOwner("spec: [unclosed").ShouldBeNull();
        ReviewCodeOwners.CatalogOwner("spec:\n  type: service\n").ShouldBeNull();
    }
}

/// <summary>GitHub #75 acceptance: a CODEOWNERS match, no match, no file with a fallback, and nothing configured.</summary>
[Category("Unit")]
public class ReviewCodeOwnersResolveTests
{
    private const string Base = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly IReadOnlyList<Antiphon.Server.Application.Interfaces.CodeHostChangedFile> Changed =
        [new("server/Lease.cs", Antiphon.Server.Application.Interfaces.CodeHostFileStatus.Modified, 3, 1)];

    private static (ScriptedCodeHost Host, CodeHostBinding Binding) Host()
    {
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true };
        return (host, new CodeHostBinding(host, new Antiphon.Server.Application.Interfaces.CodeHostTarget("github",
            Antiphon.Server.Domain.Enums.ReviewHost.GitHub, "acme/widgets", 1)));
    }

    [Test]
    public async Task CODEOWNERS_wins_then_fallbacks_in_order_and_the_source_says_why()
    {
        var settings = new Antiphon.Server.Application.Settings.ReviewOwnerSettings
        {
            Fallbacks = ["catalog", "fixed"],
            Repos = { ["acme/widgets"] = new() { Owners = ["@acme/widgets-team", "dana"] } },
        };

        var (host, binding) = Host();
        host.FileContents[(Base, ".github/CODEOWNERS")] = "/server/ @acme/backend alice\n";
        var matched = await ReviewCodeOwners.ResolveAsync(binding, "acme/widgets", Base, Changed, settings, CancellationToken.None);
        matched.Teams.ShouldBe(["@acme/backend"]);
        matched.Users.ShouldBe(["alice"]);
        matched.Source.ShouldBe("CODEOWNERS (.github/CODEOWNERS)");

        host.FileContents[(Base, ".github/CODEOWNERS")] = "/client/ @acme/web\n";
        host.FileContents[(Base, "catalog-info.yaml")] = "spec:\n  owner: group:default/payments\n";
        var catalog = await ReviewCodeOwners.ResolveAsync(binding, "acme/widgets", Base, Changed, settings, CancellationToken.None);
        catalog.Teams.ShouldBe(["@payments"]);
        catalog.Source.ShouldBe(".github/CODEOWNERS matched none of the changed files; fallback: catalog owner (catalog-info.yaml)");

        var (_, bare) = Host();
        var fixedOwners = await ReviewCodeOwners.ResolveAsync(bare, "acme/widgets", Base, Changed, settings, CancellationToken.None);
        fixedOwners.Teams.ShouldBe(["@acme/widgets-team"], "no file is readable, so the catalog gives nothing");
        fixedOwners.Users.ShouldBe(["dana"]);
        fixedOwners.Source.ShouldBe("no CODEOWNERS; fallback: Review:Owners:Repos:acme/widgets");

        var nothing = await ReviewCodeOwners.ResolveAsync(bare, "acme/widgets", Base, Changed,
            new Antiphon.Server.Application.Settings.ReviewOwnerSettings(), CancellationToken.None);
        nothing.Any.ShouldBeFalse();
        nothing.Source.ShouldBe("no CODEOWNERS and no fallback configured");
    }

    [Test]
    public async Task A_repo_fallback_order_replaces_the_instance_order()
    {
        var settings = new Antiphon.Server.Application.Settings.ReviewOwnerSettings
        {
            Fallbacks = ["fixed", "catalog"],
            Repos = { ["acme/widgets"] = new() { Owners = ["dana"], Fallbacks = ["catalog", "fixed"] } },
        };
        var (host, binding) = Host();
        host.FileContents[(Base, "catalog-info.yaml")] = "spec:\n  owner: group:default/payments\n";

        var resolved = await ReviewCodeOwners.ResolveAsync(binding, "acme/widgets", Base, Changed, settings, CancellationToken.None);
        resolved.Teams.ShouldBe(["@payments"], "the repo's order puts catalog first");
        resolved.Users.ShouldBeEmpty();
        resolved.Source.ShouldBe("no CODEOWNERS; fallback: catalog owner (catalog-info.yaml)",
            "the instance order (fixed first) would have given dana");
    }

    [Test]
    public async Task No_fallback_that_gives_an_owner_says_which_were_tried()
    {
        var settings = new Antiphon.Server.Application.Settings.ReviewOwnerSettings { Fallbacks = ["catalog", "fixed"] };
        var (host, binding) = Host();
        host.FileContents[(Base, "catalog-info.yaml")] = "spec:\n  type: service\n";

        var resolved = await ReviewCodeOwners.ResolveAsync(binding, "acme/widgets", Base, Changed, settings, CancellationToken.None);
        resolved.Any.ShouldBeFalse();
        resolved.Source.ShouldBe("no CODEOWNERS, and no fallback (catalog, fixed) gave an owner");
    }

    [Test]
    [Arguments("CODEOWNERS")]
    [Arguments("docs/CODEOWNERS")]
    public async Task A_root_or_docs_CODEOWNERS_alone_is_read(string location)
    {
        var (host, binding) = Host();
        host.FileContents[(Base, location)] = "/server/ @acme/backend\n";

        var resolved = await ReviewCodeOwners.ResolveAsync(binding, "acme/widgets", Base, Changed,
            new Antiphon.Server.Application.Settings.ReviewOwnerSettings(), CancellationToken.None);
        resolved.Teams.ShouldBe(["@acme/backend"]);
        resolved.Source.ShouldBe($"CODEOWNERS ({location})");
    }

    [Test]
    public async Task The_first_CODEOWNERS_found_decides_even_when_it_matches_nothing()
    {
        var (host, binding) = Host();
        host.FileContents[(Base, ".github/CODEOWNERS")] = "/client/ @acme/web\n";
        host.FileContents[(Base, "CODEOWNERS")] = "/server/ @acme/backend\n";

        var resolved = await ReviewCodeOwners.ResolveAsync(binding, "acme/widgets", Base, Changed,
            new Antiphon.Server.Application.Settings.ReviewOwnerSettings(), CancellationToken.None);
        resolved.Any.ShouldBeFalse("GitHub uses only the first CODEOWNERS it finds, so the root file is not consulted");
        resolved.Source.ShouldBe(".github/CODEOWNERS matched none of the changed files and no fallback configured");
    }

    [Test]
    public async Task A_code_host_failure_while_reading_counts_as_no_file()
    {
        var (host, binding) = Host();
        host.FileContents[(Base, ".github/CODEOWNERS")] = "/server/ @acme/github-file\n";
        host.FileContents[(Base, "CODEOWNERS")] = "/server/ @acme/backend\n";
        host.ReadFailure = path => path == ".github/CODEOWNERS"
            ? new Antiphon.Server.Application.Interfaces.CodeHostException(
                Antiphon.Server.Application.Interfaces.CodeHostFailureKind.Unavailable, "502 from the host", 502)
            : null;

        var resolved = await ReviewCodeOwners.ResolveAsync(binding, "acme/widgets", Base, Changed,
            new Antiphon.Server.Application.Settings.ReviewOwnerSettings(), CancellationToken.None);
        resolved.Teams.ShouldBe(["@acme/backend"]);
        resolved.Source.ShouldBe("CODEOWNERS (CODEOWNERS)");
    }

    [Test]
    public async Task A_renamed_file_is_owned_by_its_new_path_only()
    {
        var (host, binding) = Host();
        host.FileContents[(Base, ".github/CODEOWNERS")] = "/server/ @acme/backend\n/client/ @acme/web\n";
        IReadOnlyList<Antiphon.Server.Application.Interfaces.CodeHostChangedFile> renamed =
            [new("client/Lease.ts", Antiphon.Server.Application.Interfaces.CodeHostFileStatus.Renamed, 0, 0, "server/Lease.cs")];

        var resolved = await ReviewCodeOwners.ResolveAsync(binding, "acme/widgets", Base, renamed,
            new Antiphon.Server.Application.Settings.ReviewOwnerSettings(), CancellationToken.None);
        resolved.Teams.ShouldBe(["@acme/web"]);
    }
}
