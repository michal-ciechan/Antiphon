using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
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
/// GitHub #175: team and language/framework facet bundles selected per run: the team from the run, the explicit repo-to-team
/// map (per path for a monorepo) or the layer team; facets from their layer.yaml selectors against the PR's production files,
/// forced or excluded by the run or eval variant, in facetOrder; and both decisions stamped on the run.
/// </summary>
[Category("Unit")]
public class ReviewLayerSelectionTests
{
    private const string FacetsTip = "f1f1f1f1f1f1f1f1f1f1f1f1f1f1f1f1f1f1f1f1";
    private const string FacetsMoved = "f2f2f2f2f2f2f2f2f2f2f2f2f2f2f2f2f2f2f2f2";
    private const string TeamPin = "b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1b1";
    private const string BaseSha = "d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3d3";

    private const string PayCheck = """
        ---
        id: PAY-0001
        title: Money is never a float
        severity: major
        ---
        # @model: Selector
        Does the change handle money amounts?
        # @model: Prompt
        Flag float or double money amounts.
        """;

    [Test]
    public async Task A_csharp_only_pr_gets_the_csharp_facet_and_not_the_k8s_facet_and_the_run_shows_both_decisions()
    {
        var host = FacetHost();
        var settings = FacetSettings();
        using var services = Services(host);
        await using var scope = services.CreateAsyncScope();
        var resolver = new ReviewLayerResolver(Options.Create(settings), scope.ServiceProvider.GetRequiredService<CodeHostRouter>());
        var context = new ReviewLayerResolver.Context(ReviewHost.GitHub, "acme/widgets", null, 7, null, null, BaseSha,
            ["src/Pay.cs", "src/Pay.csproj", "tests/PayTests.cs", "README.md"], Team: "acme/payments");

        var layers = await resolver.ResolveAsync(context, CancellationToken.None);

        var stamp = layers.Stamp.ShouldNotBeNull();
        var csharp = stamp.Facets.ShouldHaveSingleItem();
        (csharp.Name, csharp.Selected, csharp.Files, csharp.Of).ShouldBe(("csharp", true, 2, 2), "tests and docs are not production files");
        csharp.Reason.ShouldBe("2 of 2 production files match languages csharp");
        var k8s = stamp.SkippedFacets.Single(f => f.Name == "k8s");
        (k8s.Selected, k8s.Files, k8s.Of).ShouldBe((false, 0, 2));
        k8s.Reason.ShouldBe("0 of 2 production files match globs **/kustomization.yaml, **/kustomization.yml");
        stamp.SkippedFacets.Single(f => f.Name == "notes").Reason.ShouldContain("declares no selectors");

        // The chosen facet applies from every bundle that holds it, lowest first: the facets source, then the team's own.
        var facets = layers.Bundles.Where(b => b.Kind == ReviewLayerKinds.Facet).ToList();
        facets.Select(b => (b.Repo, b.Root)).ShouldBe([("acme/review-config", "facets/csharp"), ("acme/payments-review", "facets/csharp")]);
        facets[0].File(ReviewBundleLayout.ReviewerPrompt).ShouldBe("C# rule: no async void.");
        facets[1].File(ReviewBundleLayout.ReviewerPrompt).ShouldBe("Payments C# rule: decimal for money.");
        layers.Bundles.Select(b => b.Kind).ShouldBe([ReviewLayerKinds.Team, ReviewLayerKinds.Facet, ReviewLayerKinds.Facet]);

        // A floating ref is resolved and stamped; the pinned team bundle is read at its pin.
        var shared = stamp.Bundles.Single(b => b.Kind == ReviewLayerKinds.Facet && b.Repo == "acme/review-config");
        (shared.Sha, shared.Pinned, shared.Ref).ShouldBe((FacetsTip, false, "main"));
        shared.Selected.ShouldBe("facet csharp: 2 of 2 production files match languages csharp");
        stamp.Bundles.Single(b => b.Kind == ReviewLayerKinds.Team).Sha.ShouldBe(TeamPin);
        stamp.Explain().ShouldBe("Layers: team acme/payments (given); facet csharp (2 of 2 production files match languages csharp); "
            + "not k8s (0 of 2 production files match globs **/kustomization.yaml, **/kustomization.yml); "
            + "not notes (declares no selectors (layer.yaml selectors: globs or languages) and is not a known language).");
        var read = ReviewConfigBundleStamp.Read(stamp.ToJson()).ShouldNotBeNull();
        read.SkippedFacets.Select(f => (f.Name, f.Selected, f.Files)).ShouldBe(stamp.SkippedFacets.Select(f => (f.Name, f.Selected, f.Files)));
        read.Facets.ShouldHaveSingleItem().Selected.ShouldBeTrue();

        // A PR touching only kustomization files gets k8s and not csharp.
        var deploy = await resolver.ResolveAsync(context with { ChangedPaths = ["deploy/prod/kustomization.yaml"] }, CancellationToken.None);
        deploy.Stamp!.Facets.Select(f => f.Name).ShouldBe(["k8s"]);
        deploy.Stamp.SkippedFacets.Single(f => f.Name == "csharp").Reason.ShouldBe("0 of 1 production files match languages csharp");

        // Reproducible: the ref moves, a new run reads the new commit, and the first run still reads what it stamped.
        host.RefComparisons[("acme/review-config", "main", "main")] = new CodeHostComparison("main", FacetsMoved, FacetsMoved, 0, 0, []);
        host.FileContents[(FacetsMoved, "facets/csharp/layer.yaml")] = "name: csharp\nselectors: { languages: [csharp] }\n";
        host.FileContents[(FacetsMoved, "facets/csharp/prompts/reviewer.md")] = "C# rule, reworded.";
        var later = await resolver.ResolveAsync(context, CancellationToken.None);
        later.Stamp!.Bundles.Single(b => b.Kind == ReviewLayerKinds.Facet && b.Repo == "acme/review-config").Sha.ShouldBe(FacetsMoved);
        var problems = new List<string>();
        var again = await resolver.LoadAsync(read, scope.ServiceProvider.GetRequiredService<CodeHostRouter>()
            .Resolve(ReviewHost.GitHub, "acme/widgets", 7, null, null), BaseSha, problems, CancellationToken.None);
        problems.ShouldBeEmpty();
        again.Where(b => b.Kind == ReviewLayerKinds.Facet).Select(b => b.Hash).ShouldBe(facets.Select(b => b.Hash));
        again.First(b => b.Kind == ReviewLayerKinds.Facet).File(ReviewBundleLayout.ReviewerPrompt).ShouldBe("C# rule: no async void.");
    }

    [Test]
    public async Task The_run_and_eval_variant_force_and_exclude_facets_in_the_declared_facet_order()
    {
        var host = FacetHost();
        host.FileContents[(TeamPin, "layer.yaml")] = "name: payments\nfacetOrder: [k8s, csharp]\n";
        using var services = Services(host);
        await using var scope = services.CreateAsyncScope();
        var resolver = new ReviewLayerResolver(Options.Create(FacetSettings()), scope.ServiceProvider.GetRequiredService<CodeHostRouter>());
        var context = new ReviewLayerResolver.Context(ReviewHost.GitHub, "acme/widgets", null, 7, null, null, BaseSha,
            ["src/Pay.cs", "deploy/kustomization.yaml"], Team: "acme/payments");

        var both = await resolver.ResolveAsync(context, CancellationToken.None);
        both.Stamp!.Facets.Select(f => f.Name).ShouldBe(["k8s", "csharp"], "the team's layer.yaml facetOrder");

        var chosen = await resolver.ResolveAsync(context with
        {
            ChangedPaths = ["src/Pay.cs"],
            Selection = new ReviewLayerSelection { Facets = ["k8s"] },
            VariantSelection = new ReviewLayerSelection { ExcludeFacets = ["csharp", "k8s"] },
        }, CancellationToken.None);
        var stamp = chosen.Stamp!;
        stamp.Facets.ShouldHaveSingleItem().Reason.ShouldBe("forced by the run; 0 of 1 production files match globs **/kustomization.yaml, **/kustomization.yml");
        stamp.SkippedFacets.Single(f => f.Name == "csharp").Reason.ShouldBe("excluded by the eval variant; 1 of 1 production files match languages csharp");
        chosen.Bundles.Where(b => b.Kind == ReviewLayerKinds.Facet).Select(b => b.Name).ShouldBe(["k8s"]);

        // A forced facet no bundle holds is applied by nobody and said so.
        var missing = await resolver.ResolveAsync(context with { Selection = new ReviewLayerSelection { Facets = ["terraform"] } }, CancellationToken.None);
        missing.Stamp!.Problems.ShouldContain("Facet terraform was chosen but no bundle holds it.");

        // The selector on its own: a facet named after a known language selects it; a tests-only PR counts its changed files.
        var selector = new ReviewFacetSelector();
        var testsOnly = selector.Select(new ReviewFacetSelectionContext("acme/widgets", ["tests/PayTests.cs"], ["go", "csharp"]));
        testsOnly.Select(d => (d.Name, d.Selected)).ShouldBe([("csharp", true), ("go", false)]);
        testsOnly[0].Reason.ShouldBe("1 of 1 changed files (none is production) match languages csharp");
        selector.Select(new ReviewFacetSelectionContext("acme/widgets", ["svc/main.go", "go.mod"], ["go"])).ShouldHaveSingleItem().Files.ShouldBe(2);
    }

    [Test]
    public async Task A_repo_mapped_to_a_team_gets_its_checks_prompts_and_check_patch_and_a_repo_of_another_team_does_not()
    {
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true };
        host.FileContents[(TeamPin, "teams/payments/checks/payments/PAY-0001.md")] = PayCheck;
        host.FileContents[(TeamPin, "teams/payments/prompts/reviewer.md")] = "Payments rule: amounts are decimal.";
        host.FileContents[(TeamPin, "teams/payments/checks.patch.yaml")] = "disable: [SEED-0002]\n";
        host.FileContents[(TeamPin, "teams/platform/prompts/reviewer.md")] = "Platform rule: log the request id.";
        var settings = new ReviewSettings
        {
            Layers = new ReviewLayerSettings
            {
                Teams = new(StringComparer.OrdinalIgnoreCase)
                {
                    [ReviewLayerSettings.DefaultTeam] = new ReviewBundleSourceSettings { Repo = "acme/review-config", Path = "teams/{team}", Sha = TeamPin },
                },
                RepoTeams =
                [
                    new ReviewLayerRepoTeamSettings { Repos = ["acme/*"], Team = "acme/platform" },
                    new ReviewLayerRepoTeamSettings { Repos = ["acme/widgets", "acme/billing"], Team = "acme/payments" },
                    new ReviewLayerRepoTeamSettings
                    {
                        Repos = ["acme/mono"], Team = "acme/platform",
                        Paths = new(StringComparer.Ordinal) { ["services/payments/**"] = "acme/payments", ["services/**"] = "acme/core" },
                    },
                ],
            },
        };
        settings.Layers.Problems().ShouldBeEmpty();
        using var services = Services(host);
        await using var scope = services.CreateAsyncScope();
        var resolver = new ReviewLayerResolver(Options.Create(settings), scope.ServiceProvider.GetRequiredService<CodeHostRouter>());
        ReviewLayerResolver.Context For(string repo, params string[] paths) =>
            new(ReviewHost.GitHub, repo, null, 7, null, null, BaseSha, paths.Length == 0 ? ["src/Pay.cs"] : paths);

        var widgets = await resolver.ResolveAsync(For("acme/widgets"), CancellationToken.None);
        var ledger = await resolver.ResolveAsync(For("acme/ledger"), CancellationToken.None);

        (widgets.Stamp!.Team, widgets.Stamp.TeamReason).ShouldBe(("acme/payments", "Review:Layers:RepoTeams acme/widgets"));
        (ledger.Stamp!.Team, ledger.Stamp.TeamReason).ShouldBe(("acme/platform", "Review:Layers:RepoTeams acme/*"));
        var payments = widgets.Bundles.ShouldHaveSingleItem();
        payments.Selected.ShouldBe("team acme/payments (Review:Layers:RepoTeams acme/widgets)");
        payments.File(ReviewBundleLayout.ReviewerPrompt).ShouldBe("Payments rule: amounts are decimal.");
        ledger.Bundles.ShouldHaveSingleItem().File(ReviewBundleLayout.ReviewerPrompt).ShouldBe("Platform rule: log the request id.");

        // The team's checks and its checks.patch.yaml reach its own repos only.
        var catalogue = new ReviewCheckCatalogue(Options.Create(new ReviewSettings()), NullLogger<ReviewCheckCatalogue>.Instance);
        var binding = new CodeHostBinding(new ScriptedCodeHost(), new CodeHostTarget("github", ReviewHost.GitHub, "acme/widgets", 7));
        var paymentsChecks = (await catalogue.LoadAsync(binding, BaseSha, CancellationToken.None, bundles: widgets.Bundles)).Checks.ToDictionary(c => c.Id);
        var ledgerChecks = (await catalogue.LoadAsync(binding, BaseSha, CancellationToken.None, bundles: ledger.Bundles)).Checks.ToDictionary(c => c.Id);
        paymentsChecks.ShouldContainKey("PAY-0001");
        ledgerChecks.ShouldNotContainKey("PAY-0001");
        paymentsChecks["SEED-0002"].Status.ShouldBe(ReviewChecksPatch.DisabledStatus);
        paymentsChecks["SEED-0002"].IsActive.ShouldBeFalse();
        ledgerChecks["SEED-0002"].IsActive.ShouldBeTrue("the patch is the payments team's, not the platform team's");

        // A monorepo: the team owning most changed files wins (the longest matching glob owns a path; the rest is the repo's team).
        var mono = await resolver.ResolveAsync(For("acme/mono", "services/payments/Pay.cs", "services/payments/Refund.cs", "services/search/Find.cs", "build.cs"),
            CancellationToken.None);
        (mono.Stamp!.Team, mono.Stamp.TeamReason).ShouldBe(("acme/payments", "Review:Layers:RepoTeams acme/mono: owns 2 of 4 changed files (services/payments/**)"));
        var platformSide = await resolver.ResolveAsync(For("acme/mono", "build.cs", "tools/x.cs", "services/payments/Pay.cs"), CancellationToken.None);
        platformSide.Stamp!.Team.ShouldBe("acme/platform");

        // The run's own team wins over the map.
        var chosen = await resolver.ResolveAsync(For("acme/widgets") with { Selection = new ReviewLayerSelection { Team = "acme/platform" } },
            CancellationToken.None);
        (chosen.Stamp!.Team, chosen.Stamp.TeamReason).ShouldBe(("acme/platform", "chosen by the run"));
    }

    [Test]
    public void Layer_selections_and_repo_team_settings_are_validated_and_an_eval_variant_carries_its_selection()
    {
        new ReviewLayerSelection { Team = "payments" }.Problem().ShouldNotBeNull().ShouldContain("not org/team");
        new ReviewLayerSelection { Facets = ["../x"] }.Problem().ShouldNotBeNull().ShouldContain("not a facet name");
        new ReviewLayerSelection { Facets = ["csharp"], ExcludeFacets = [" csharp "] }.Problem().ShouldNotBeNull().ShouldContain("forces and excludes");
        new ReviewLayerSelection { Team = "@acme/payments", Facets = ["csharp"] }.Problem().ShouldBeNull();
        new ReviewLayerSelection { Facets = ["csharp"] }.NarrowsReview.ShouldBeFalse("forcing a facet only adds to the review");
        new ReviewLayerSelection { ExcludeFacets = ["csharp"] }.NarrowsReview.ShouldBeTrue();

        var (team, by, force, exclude) = ReviewLayerSelection.Merge(new ReviewLayerSelection { Facets = ["k8s"] },
            new ReviewLayerSelection { Team = "acme/core", ExcludeFacets = ["k8s", "csharp"] });
        (team, by).ShouldBe(("acme/core", "chosen by the eval variant"));
        force.ShouldBe(new Dictionary<string, string> { ["k8s"] = "the run" });
        exclude.ShouldBe(new Dictionary<string, string> { ["csharp"] = "the eval variant" });

        var layers = new ReviewLayerSettings
        {
            FacetOrder = ["csharp", "bad/name"],
            RepoTeams = [new ReviewLayerRepoTeamSettings { Repos = [], Team = "payments", Paths = new() { ["/abs/**"] = "acme/x" } }],
        };
        var problems = layers.Problems();
        problems.ShouldContain(p => p.Contains("FacetOrder:1"));
        problems.ShouldContain(p => p.Contains("RepoTeams:0 needs at least one entry in Repos"));
        problems.ShouldContain(p => p.Contains("RepoTeams:0:Team 'payments' is not org/team"));
        problems.ShouldContain(p => p.Contains("'/abs/**' is not a repo-relative glob"));

        var variant = new ReviewEvalVariantDefinition { LayerSelection = new ReviewLayerSelection { Team = " acme/core ", Facets = ["k8s", "k8s", " "] } };
        var overrides = ReviewEvalVariantDefinition.Read(variant.ToJson()).RunOverrides().ShouldNotBeNull();
        var selection = ReviewRunOverrides.Read(overrides.ToJson())!.LayerSelection.ShouldNotBeNull();
        selection.Team.ShouldBe("acme/core");
        selection.Facets.ShouldBe(["k8s"]);
        selection.ExcludeFacets.ShouldBeNull();
        variant.ToJson().ShouldNotContain("narrowsReview");
    }

    [Test]
    public async Task A_changed_path_reads_one_repo_path_bundle_after_the_repo_root()
    {
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true };
        host.FileContents[(BaseSha, ".antiphon/review/layer.yaml")] = """
            paths:
              - name: services
                match: ["services/**"]
              - name: payments
                match: ["services/payments/**"]
            """;
        host.FileContents[(BaseSha, ".antiphon/review/checks/pay/PAY-0001.md")] =
            PayCheck.Replace("title: Money is never a float", "title: Root amounts", StringComparison.Ordinal);
        host.FileContents[(BaseSha, ".antiphon/review/paths/payments/checks/pay/PAY-0001.md")] =
            PayCheck.Replace("title: Money is never a float", "title: Path amounts", StringComparison.Ordinal);
        host.FileContents[(BaseSha, ".antiphon/review/paths/payments/prompts/reviewer.md")] = "Payments path rule.";
        host.FileContents[(BaseSha, ".antiphon/review/paths/services/prompts/reviewer.md")] = "Services path rule.";
        var settings = new ReviewSettings { Layers = new ReviewLayerSettings { RepoBundle = true } };
        using var services = Services(host);
        await using var scope = services.CreateAsyncScope();
        var resolver = new ReviewLayerResolver(Options.Create(settings), scope.ServiceProvider.GetRequiredService<CodeHostRouter>());
        var context = new ReviewLayerResolver.Context(ReviewHost.GitHub, "acme/widgets", null, 7, null, null, BaseSha,
            ["services/payments/Pay.cs"]);

        var layers = await resolver.ResolveAsync(context, CancellationToken.None);

        layers.Stamp!.Bundles.Select(b => (b.Kind, b.Path)).ShouldBe([
            (ReviewLayerKinds.Repo, ReviewBundleLayout.RepoRoot),
            ("path", ".antiphon/review/paths/payments"),
        ]);
        settings.Layers.Problems().ShouldBeEmpty();
        var path = layers.Stamp.Bundles[1];
        (path.Sha, path.Pinned, path.Ref, path.Selected).ShouldBe((
            BaseSha, true, null, "path payments (owns 1 of 1 changed files (services/payments/**))"));
        layers.Bundles.Single(b => b.Kind == "path").File(ReviewBundleLayout.ReviewerPrompt).ShouldBe("Payments path rule.");

        var problems = new List<string>();
        var again = await resolver.LoadAsync(layers.Stamp, scope.ServiceProvider.GetRequiredService<CodeHostRouter>()
            .Resolve(ReviewHost.GitHub, "acme/widgets", 7, null, null), BaseSha, problems, CancellationToken.None);
        problems.ShouldBeEmpty();
        again.Single(b => b.Kind == "path").File(ReviewBundleLayout.ReviewerPrompt).ShouldBe("Payments path rule.");

        var catalogue = new ReviewCheckCatalogue(Options.Create(new ReviewSettings()), NullLogger<ReviewCheckCatalogue>.Instance);
        var binding = new CodeHostBinding(host, new CodeHostTarget("github", ReviewHost.GitHub, "acme/widgets", 7));
        var checks = await catalogue.LoadAsync(binding, BaseSha, CancellationToken.None, bundles: layers.Bundles);
        checks.Checks.Single(c => c.Id == "PAY-0001").Title.ShouldBe("Path amounts");

        var tie = await resolver.ResolveAsync(context with
        {
            ChangedPaths = ["services/payments/Pay.cs", "services/search/Find.cs"],
        }, CancellationToken.None);
        tie.Stamp!.Bundles.Select(b => b.Path).ShouldBe([ReviewBundleLayout.RepoRoot, ".antiphon/review/paths/services"]);
        tie.Bundles.Single(b => b.Kind == "path").File(ReviewBundleLayout.ReviewerPrompt).ShouldBe("Services path rule.");

        var none = await resolver.ResolveAsync(context with { ChangedPaths = ["README.md"] }, CancellationToken.None);
        none.Stamp!.Bundles.Select(b => (b.Kind, b.Path)).ShouldBe([(ReviewLayerKinds.Repo, ReviewBundleLayout.RepoRoot)]);
    }

    /// <summary>
    /// CARD-2338 S4: the repo root's lock context is the ordered org, team and facet identities the run reads below it: a commit advance keeps
    /// it, a reordering changes it. A repo lock recording another context is no lock (it supplies no history); a lock recording this one, or a
    /// legacy lock recording none, is read; a run's stamp reloads the repo root under the same context.
    /// </summary>
    [Test]
    public async Task C2338_Repo_lock_context_follows_the_ordered_layers_not_their_commits()
    {
        const string movedPin = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";
        var host = FacetHost();
        host.FileContents[(movedPin, "prompts/reviewer.md")] = "Payments team rule.";
        host.FileContents[(movedPin, "facets/csharp/prompts/reviewer.md")] = "Payments C# rule: decimal for money.";
        host.FileContents[(BaseSha, ".antiphon/review/layer.yaml")] = "name: widgets\n";
        var settings = FacetSettings();
        using var services = Services(host);
        await using var scope = services.CreateAsyncScope();
        var router = scope.ServiceProvider.GetRequiredService<CodeHostRouter>();
        var resolver = new ReviewLayerResolver(Options.Create(settings), router);
        var context = new ReviewLayerResolver.Context(ReviewHost.GitHub, "acme/widgets", null, 7, null, null, BaseSha,
            ["src/Pay.cs", "deploy/kustomization.yaml"], Team: "acme/payments");

        var first = await resolver.ResolveAsync(context, CancellationToken.None);
        var stamp = first.Stamp.ShouldNotBeNull();
        stamp.Facets.Select(f => f.Name).ShouldBe(["csharp", "k8s"]);
        var identity = ReviewLayerLock.ContextOf(stamp.Bundles);
        first.Bundles.Single(b => b.Kind == ReviewLayerKinds.Repo).LockContext.ShouldBe(identity);

        // The team's commit moves: the identities below the root do not, so the context stays.
        settings.Layers!.Teams["acme/payments"].Sha = movedPin;
        var moved = await resolver.ResolveAsync(context, CancellationToken.None);
        moved.Stamp!.Bundles.Single(b => b.Kind == ReviewLayerKinds.Team).Sha.ShouldBe(movedPin);
        ReviewLayerLock.ContextOf(moved.Stamp.Bundles).ShouldBe(identity);

        // The team orders its facets the other way: another context.
        host.FileContents[(movedPin, "layer.yaml")] = "name: payments\nfacetOrder: [k8s, csharp]\n";
        var reordered = await resolver.ResolveAsync(context, CancellationToken.None);
        reordered.Stamp!.Facets.Select(f => f.Name).ShouldBe(["k8s", "csharp"]);
        var other = ReviewLayerLock.ContextOf(reordered.Stamp.Bundles);
        other.ShouldNotBe(identity);

        // A lock written for the first context is read there and is no lock in the reordered one; a legacy lock is read in both.
        var locked = new ReviewLayerLock(new Dictionary<string, ReviewBundlePin>(), new Dictionary<string, ReviewLockItem>
            {
                ["policy.yaml"] = new(ReviewLockItem.KeyedKind) { BaseLayer = "facet", BaseHash = "abc", Parts = new Dictionary<string, string> { ["a"] = "def" } },
            }, [], new Dictionary<string, string>(), new Dictionary<string, string>()) { Context = identity };
        host.FileContents[(BaseSha, ".antiphon/review/sources.lock")] = locked.Write();
        settings.Layers.Teams["acme/payments"].Sha = TeamPin;
        var mine = await resolver.ResolveAsync(context, CancellationToken.None);
        mine.Bundles.Single(b => b.Kind == ReviewLayerKinds.Repo).Lock.Item("policy.yaml").ShouldNotBeNull().Part("a").ShouldBe("def");
        host.FileContents[(TeamPin, "layer.yaml")] = "name: payments\nfacetOrder: [k8s, csharp]\n";
        var foreign = await resolver.ResolveAsync(context, CancellationToken.None);
        foreign.Bundles.Single(b => b.Kind == ReviewLayerKinds.Repo).Lock.IsEmpty.ShouldBeTrue("a lock written for other layers supplies no history");
        host.FileContents[(BaseSha, ".antiphon/review/sources.lock")] = (locked with { Context = null }).Write();
        (await resolver.ResolveAsync(context, CancellationToken.None)).Bundles.Single(b => b.Kind == ReviewLayerKinds.Repo).Lock.IsEmpty
            .ShouldBeFalse("a legacy lock without a context is still read");

        // Stamp reuse: the run's later steps reload the repo root under the context its stamp records.
        host.FileContents.TryRemove((TeamPin, "layer.yaml"), out _);
        host.FileContents[(BaseSha, ".antiphon/review/sources.lock")] = locked.Write();
        var problems = new List<string>();
        var reloaded = await resolver.LoadAsync(mine.Stamp!, router.Resolve(ReviewHost.GitHub, "acme/widgets", 7, null, null), BaseSha, problems,
            CancellationToken.None);
        problems.ShouldBeEmpty();
        var repo = reloaded.Single(b => b.Kind == ReviewLayerKinds.Repo);
        (repo.LockContext, repo.Lock.IsEmpty).ShouldBe((identity, false));
    }

    /// <summary>
    /// CARD-2338 S4: the export reloads a run's org, team and facet bundles exactly as stamped (at the stamped commits, with the stamped hashes,
    /// resolving no ref) or not at all: a changed read, a candidate layer and a pin that is no full commit each refuse the whole result.
    /// </summary>
    [Test]
    public async Task C2338_Stamped_upstream_reloads_exactly_or_not_at_all()
    {
        var host = FacetHost();
        using var services = Services(host);
        await using var scope = services.CreateAsyncScope();
        var resolver = new ReviewLayerResolver(Options.Create(FacetSettings()), scope.ServiceProvider.GetRequiredService<CodeHostRouter>());
        var context = new ReviewLayerResolver.Context(ReviewHost.GitHub, "acme/widgets", null, 7, null, null, BaseSha,
            ["src/Pay.cs", "deploy/kustomization.yaml"], Team: "acme/payments");
        var stamp = (await resolver.ResolveAsync(context, CancellationToken.None)).Stamp.ShouldNotBeNull();
        var resolved = host.SourceReads.Count;

        var problems = new List<string>();
        var lower = (await resolver.LoadStampedUpstreamAsync(stamp, "acme/widgets", problems, CancellationToken.None)).ShouldNotBeNull();
        problems.ShouldBeEmpty();
        lower.Select(b => (b.Kind, b.Repo, b.Root, b.Sha, b.Hash)).ShouldBe(stamp.Bundles.Where(e => ReviewLayerKinds.AboveRepo(e.Kind))
            .Select(e => (e.Kind, e.Repo, e.Path, e.Sha, e.Hash)));
        host.SourceReads.Count.ShouldBe(resolved, "the stamped commits are read; no floating ref is resolved again");

        // The shared csharp facet reads differently at its stamped commit: no partial result.
        host.FileContents[(FacetsTip, "facets/csharp/prompts/reviewer.md")] = "C# rule, rewritten in place.";
        problems.Clear();
        (await resolver.LoadStampedUpstreamAsync(stamp, "acme/widgets", problems, CancellationToken.None)).ShouldBeNull();
        problems.ShouldHaveSingleItem().ShouldContain("reads differently from the run's stamp");
        host.FileContents[(FacetsTip, "facets/csharp/prompts/reviewer.md")] = "C# rule: no async void.";

        var candidate = stamp with { Bundles = stamp.Bundles.Select(e => e.Kind == ReviewLayerKinds.Team ? e with { Candidate = true } : e).ToList() };
        problems.Clear();
        (await resolver.LoadStampedUpstreamAsync(candidate, "acme/widgets", problems, CancellationToken.None)).ShouldBeNull();
        problems.ShouldHaveSingleItem().ShouldContain("eval candidate");

        var shortPin = stamp with { Bundles = stamp.Bundles.Select(e => e.Kind == ReviewLayerKinds.Team ? e with { Sha = e.Sha[..12] } : e).ToList() };
        problems.Clear();
        (await resolver.LoadStampedUpstreamAsync(shortPin, "acme/widgets", problems, CancellationToken.None)).ShouldBeNull();
        problems.ShouldHaveSingleItem().ShouldContain("no full commit");
    }

    /// <summary>A facets source (floating <c>main</c>) with csharp, k8s and a selector-less facet, and a pinned payments team bundle with its own csharp facet.</summary>
    private static ScriptedCodeHost FacetHost()
    {
        var host = new ScriptedCodeHost();
        host.Capabilities = host.Capabilities with { CanReadFiles = true };
        host.RefComparisons[("acme/review-config", "main", "main")] = new CodeHostComparison("main", FacetsTip, FacetsTip, 0, 0, []);
        host.FileContents[(FacetsTip, "facets/csharp/layer.yaml")] = "name: csharp\nselectors: { languages: [csharp] }\n";
        host.FileContents[(FacetsTip, "facets/csharp/prompts/reviewer.md")] = "C# rule: no async void.";
        host.FileContents[(FacetsTip, "facets/k8s/layer.yaml")] = "name: k8s\nselectors:\n  globs: [\"**/kustomization.yaml\", \"**/kustomization.yml\"]\n";
        host.FileContents[(FacetsTip, "facets/k8s/checks/K8S-0001.md")] = PayCheck.Replace("PAY-0001", "K8S-0001", StringComparison.Ordinal);
        host.FileContents[(FacetsTip, "facets/notes/prompts/reviewer.md")] = "Notes.";
        host.FileContents[(TeamPin, "prompts/reviewer.md")] = "Payments team rule.";
        host.FileContents[(TeamPin, "facets/csharp/prompts/reviewer.md")] = "Payments C# rule: decimal for money.";
        return host;
    }

    private static ReviewSettings FacetSettings() => new()
    {
        Layers = new ReviewLayerSettings
        {
            Teams = new(StringComparer.OrdinalIgnoreCase)
            {
                ["acme/payments"] = new ReviewBundleSourceSettings { Repo = "acme/payments-review", Path = ".", Sha = TeamPin },
            },
            Facets = new ReviewBundleSourceSettings { Repo = "acme/review-config", Path = "facets/{facet}", Ref = "main" },
        },
    };

    private static ServiceProvider Services(ScriptedCodeHost host) => new ServiceCollection()
        .AddSingleton<ICodeHost>(host)
        .AddSingleton(Options.Create(new ReviewCodeHostSettings
        {
            Hosts = new(StringComparer.OrdinalIgnoreCase) { [ReviewCodeHostSettings.DefaultGitHubHostId] = new ReviewCodeHost() },
        }))
        .AddScoped<CodeHostRouter>()
        .BuildServiceProvider();
}
