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
}
