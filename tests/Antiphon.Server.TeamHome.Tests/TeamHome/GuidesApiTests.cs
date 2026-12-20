using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Orchestration;
using Antiphon.Tests.Review;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TeamHome;

/// <summary>
/// GitHub #241: the Guides page. <c>GET /api/guides</c> lists every configuration guide with the repos Antiphon follows (declared flows,
/// the built-in flow, environments); <c>GET /api/guides/{id}/prompt</c> writes the copy prompt with what Antiphon knows about the repo,
/// read through the scripted code host (never GitHub). Every guide is served as Markdown at <c>/byoa/{id}.md</c> and names only
/// registered routes. GitHub #243: a sign-in that reaches only reviews gets the repos it may push to, and their facts in a prompt.
/// GitHub #244: the home page's Set up checklist ticks itself, and a dismissal is kept per person.
/// </summary>
[NotInParallel]
[ClassDataSource<GuidesApiTests.Factory>(Shared = SharedType.PerClass)]
[Category("Integration")]
public sealed class GuidesApiTests(GuidesApiTests.Factory factory)
{
    private const string BaseSha = "a241a241a241a241a241a241a241a241a241a241";
    private const string EmptySha = "e243e243e243e243e243e243e243e243e243e243";
    private const string Plain = "th241/plain";
    private const string Shop = "th241/shop";
    private const string Newer = "th243/newer";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private static readonly Regex RouteMention = new(
        @"\b(GET|POST|PUT|PATCH|DELETE)\s+(?:\{\{BASE_URL\}\})?(/api/[^\s`?,|)]+)", RegexOptions.CultureInvariant);

    private static readonly Regex Parameter = new(@"\{[^}]*\}", RegexOptions.CultureInvariant);

    [Test]
    public async Task The_guides_list_every_guide_and_each_followed_repo_with_its_flows_and_environments()
    {
        await SeedAsync();
        using var client = Client();
        var guides = await client.GetFromJsonAsync<GuidesDto>("/api/guides", Json);

        guides!.Guides.Select(g => g.Id).ShouldBe(ConfigGuides.All.Select(g => g.Id).ToList());
        guides.Guides.ShouldAllBe(g => g.MarkdownUrl.EndsWith($"/byoa/{g.Id}.md") && g.PagePath == $"/guides/{g.Id}" && g.When.Length > 0);
        guides.Guides.Single(g => g.Id == "flows").RepoScoped.ShouldBeTrue();
        guides.Guides.Single(g => g.Id == "notifications").RepoScoped.ShouldBeFalse();
        guides.CanSeeRepos.ShouldBeTrue();

        var plain = guides.Repos.Single(r => r.Repo == Plain);
        plain.Flows.ShouldBe(GuideFlowStates.Builtin);
        plain.Environments.ShouldBe(0);
        var shop = guides.Repos.Single(r => r.Repo == Shop);
        shop.Flows.ShouldBe(GuideFlowStates.Declared);
        shop.FlowProblem.ShouldBe("broken.yaml: unknown key 'colour'");
        shop.Environments.ShouldBe(1);
    }

    [Test]
    public async Task The_flows_prompt_carries_the_repos_flows_and_problems_how_to_check_and_no_secret()
    {
        await SeedAsync();
        using var client = Client();
        var prompt = await client.GetFromJsonAsync<GuidePromptDto>($"/api/guides/flows/prompt?repo={Shop}", Json);

        prompt!.Repo.ShouldBe(Shop);
        prompt.Known.ShouldContain(k => k.StartsWith("Flow default (default) from .antiphon/flows/default.yaml") && k.Contains("stages build, code, merge"));
        prompt.Known.ShouldContain(k => k.StartsWith("Problems Antiphon reports:") && k.Contains("colour"));
        prompt.Prompt.ShouldContain("/byoa/flows.md");
        prompt.Prompt.ShouldContain("/api/config/check with {\"file\": \".antiphon/flows/<name>.yaml\"");
        prompt.Prompt.ShouldContain($"/api/flows?repo={Shop}&sha=<your branch's commit> must list no problems too.");
        prompt.Prompt.ShouldContain("Open it as a pull request on a new branch");
        Regex.IsMatch(prompt.Prompt, "byoa_[A-Za-z0-9_-]{43}").ShouldBeFalse();

        var after = await client.GetFromJsonAsync<GuidePromptDto>($"/api/guides/after-merge/prompt?repo={Shop}", Json);
        after!.Known.ShouldContain("Environments Antiphon has read: production (deploy, deployer ci).");

        var add = await client.GetFromJsonAsync<GuidePromptDto>($"/api/guides/add-a-repo/prompt?repo={Shop}", Json);
        add!.Known[0].ShouldBe($"Antiphon already follows {Shop}: it has changes or environments there.");
        var unseen = await client.GetFromJsonAsync<GuidePromptDto>("/api/guides/add-a-repo/prompt?repo=th241/new", Json);
        unseen!.Known[0].ShouldBe("Antiphon has seen no change on th241/new in the last 30 days.");
    }

    [Test]
    public async Task The_screens_prompt_reads_screens_yaml_at_the_default_branch_and_a_person_guide_says_who_you_are()
    {
        using var client = Client();
        var screens = await client.GetFromJsonAsync<GuidePromptDto>($"/api/guides/screens/prompt?repo={Plain}", Json);
        screens!.Known.Skip(1).ShouldBe(
        [
            ".antiphon/screens.yaml at a241a241a241: workdir client, stories src/**/*.stories.{ts,tsx,js,jsx}, viewports desktop 1440x900, scenario book src/scenarios/**/*.stories.{ts,tsx}.",
            "Antiphon reports no problem in it.",
        ]);

        // GitHub #243: every repo prompt starts with whether Antiphon follows the repo.
        await SeedAsync();
        var followed = await client.GetFromJsonAsync<GuidePromptDto>($"/api/guides/screens/prompt?repo={Plain}", Json);
        followed!.Known[0].ShouldBe($"Antiphon already follows {Plain}: it has changes or environments there.");

        var person = await client.GetFromJsonAsync<GuidePromptDto>($"/api/guides/notifications/prompt?repo={Plain}", Json);
        person!.Repo.ShouldBeNull();
        person.Known.ShouldBe(["I am th241.alice on Antiphon (no team Antiphon knows of; not an operator)."]);
        person.Prompt.ShouldContain("/byoa/notifications.md");

        (await client.GetAsync("/api/guides/secrets/prompt")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await client.GetAsync("/api/guides/flows/prompt?repo=not-a-repo")).StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
    }

    [Test]
    public async Task A_sign_in_that_reaches_only_reviews_is_offered_its_own_repos_and_a_prompt_for_one_reads_it()
    {
        await SeedAsync();
        const string issuer = "https://api.github.com/";
        var shopKey = $"{issuer}|243001";
        var newerKey = $"{issuer}|243002";
        await using var scope = ReviewSystemViewer.CreateScope(
            factory.Services.GetRequiredService<IServiceScopeFactory>(), "guides-test");
        // Shop is named by the review trigger repositories (a webhook saw it); Newer only by a review subject.
        await scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>().ObserveRepositoryAsync(
            new(ReviewHost.GitHub, shopKey, Shop, "th241", false), default);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.ReviewSubjects.Where(s => s.ProviderRepositoryKey == newerKey).ExecuteDeleteAsync();
        db.ReviewSubjects.AddRange(
            new ReviewSubject { Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "th243/old-name", ProviderRepositoryKey = newerKey, PrNumber = 1, Title = "Old", CreatedAt = DateTime.UtcNow.AddDays(-2) },
            new ReviewSubject { Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = Newer, ProviderRepositoryKey = newerKey, PrNumber = 2, Title = "New", CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        await factory.Services.GetRequiredService<ReviewTriggerSnapshot>().ReloadAsync(default);

        // The session's repository keys, as ReviewSignInService wrote them: a key Antiphon has no name for is left out.
        var viewer = new ReviewViewer("th243.bob", null, [], new HashSet<string>([shopKey, newerKey]))
        {
            LoginSource = "code-host sign-in",
            WritableRepositoryKeys = new HashSet<string>([shopKey, newerKey, $"{issuer}|243999"]),
        };
        var guides = scope.ServiceProvider.GetRequiredService<GuidesService>();
        var list = await guides.ListAsync(viewer, "http://antiphon.test", default);
        list.CanSeeRepos.ShouldBeFalse();
        list.Repos.ShouldBeEmpty();
        list.YourRepos.ShouldBe([new GuideOwnRepoDto(Shop, true, GuideFlowStates.Declared), new GuideOwnRepoDto(Newer, false, GuideFlowStates.Unknown)]);

        // A repo of yours is read for you: whether it is followed, its flow files and their problems.
        var shop = await guides.PromptAsync("flows", Shop, ReviewHost.GitHub, viewer, "http://antiphon.test", default);
        shop.Known[0].ShouldBe($"Antiphon already follows {Shop}: it has changes or environments there.");
        shop.Known.ShouldContain(k => k.StartsWith("Flow default (default) from .antiphon/flows/default.yaml"));
        shop.Known.ShouldContain(k => k.StartsWith("Problems Antiphon reports:") && k.Contains("colour"));
        var newer = await guides.PromptAsync("flows", Newer.ToUpperInvariant(), ReviewHost.GitHub, viewer, "http://antiphon.test", default);
        newer.Known.ShouldBe(
        [
            $"Antiphon has seen no change on {Newer.ToUpperInvariant()} in the last 30 days.",
            "No flow file at the default branch: the built-in flow (build, code, merge) applies.",
            "Antiphon reports no problem in the flows.",
        ]);
        newer.Prompt.ShouldContain("No flow file at the default branch");

        // Not yours: no facts, and the prompt says why.
        var plain = await guides.PromptAsync("flows", Plain, ReviewHost.GitHub, viewer, "http://antiphon.test", default);
        plain.Known.ShouldBe([$"Antiphon did not look at the repo: this sign-in reaches only reviews, and {Plain} is not among the repos it may push to."]);

        // An operator's list is unchanged, with no repos of their own (their sign-in reaches every repo).
        using var client = Client();
        var operatorList = await client.GetFromJsonAsync<GuidesDto>("/api/guides", Json);
        operatorList!.CanSeeRepos.ShouldBeTrue();
        operatorList.YourRepos.ShouldBeEmpty();
    }

    [Test]
    public async Task The_setup_checklist_ticks_itself_from_what_Antiphon_knows_and_a_dismissal_is_kept_per_person()
    {
        await SeedAsync();
        // A login of its own each run, so nothing another test (or an earlier run) made counts.
        var login = $"th244.{Guid.NewGuid():N}"[..20];
        var shopKey = $"https://api.github.com/|244{Random.Shared.Next(100_000, 999_999)}";
        var newcomer = new ReviewViewer(login, null, [], new HashSet<string>())
        {
            LoginSource = "code-host sign-in",
            WritableRepositoryKeys = new HashSet<string>(),
        };
        await using var scope = ReviewSystemViewer.CreateScope(
            factory.Services.GetRequiredService<IServiceScopeFactory>(), "guides-test");
        var setup = scope.ServiceProvider.GetRequiredService<GuideSetupService>();

        // A new GitHub sign-in: four unticked items, each linking its guide.
        var first = await setup.GetAsync(newcomer, "http://antiphon.test", default);
        first.Items.Select(i => i.Id).ShouldBe([GuideSetupItems.Repo, GuideSetupItems.Flows, GuideSetupItems.Notifications, GuideSetupItems.Byoa]);
        first.Items.ShouldAllBe(i => !i.Done);
        first.Items.Select(i => i.GuidePath).ShouldBe(["/guides/add-a-repo", "/guides/flows", "/guides/notifications", "/guides/agents-and-runners"]);
        first.Dismissed.ShouldBeFalse();

        // After following a repo with flows (Shop, now one of theirs), the first two tick on reload.
        await scope.ServiceProvider.GetRequiredService<IReviewTriggerStore>().ObserveRepositoryAsync(
            new(ReviewHost.GitHub, shopKey, Shop, "th241", false), default);
        await factory.Services.GetRequiredService<ReviewTriggerSnapshot>().ReloadAsync(default);
        var owner = newcomer with { WritableRepositoryKeys = new HashSet<string>([shopKey]) };
        var reload = await setup.GetAsync(owner, "http://antiphon.test", default);
        reload.Items[0].Done.ShouldBeTrue();
        reload.Items[0].Detail.ShouldBe($"Antiphon follows {Shop}.");
        reload.Items[1].Done.ShouldBeTrue();
        reload.Items[1].Detail.ShouldBe($"{Shop} has its own flows.");
        reload.Items[2].Done.ShouldBeFalse();
        reload.Items[3].Done.ShouldBeFalse();

        // Notifications: a push subscription (the login in any case). BYOA: a key the person made.
        await scope.ServiceProvider.GetRequiredService<ITeamHomeStore>().UpsertPushSubscriptionAsync(new PushSubscription
        {
            Id = Guid.NewGuid(), Login = login.ToUpperInvariant(), Endpoint = $"https://push.example.test/{Guid.NewGuid():N}", P256dh = "p256dh",
            Auth = "auth", CreatedAt = DateTime.UtcNow,
        }, default);
        using var client = Client(login);
        var made = await client.PostAsJsonAsync("/api/byoa/keys", new { name = "setup checklist", scopes = new[] { "reviews.read" } });
        made.StatusCode.ShouldBe(HttpStatusCode.Created);
        var done = await setup.GetAsync(owner, "http://antiphon.test", default);
        done.Items.ShouldAllBe(i => i.Done);
        done.Items[2].Detail.ShouldBe("Browser push is on.");
        done.Items[3].Detail.ShouldBe("You made a BYOA key.");

        // The person hides it; that is kept for them (a fresh scope reads it back) and for no one else.
        (await setup.SetDismissedAsync(owner, new GuideSetupRequest(true), "http://antiphon.test", default)).Dismissed.ShouldBeTrue();
        await using (var other = ReviewSystemViewer.CreateScope(
            factory.Services.GetRequiredService<IServiceScopeFactory>(), "guides-setup"))
        {
            var again = other.ServiceProvider.GetRequiredService<GuideSetupService>();
            (await again.GetAsync(owner, "http://antiphon.test", default)).Dismissed.ShouldBeTrue();
            (await again.GetAsync(newcomer with { Login = login + "x" }, "http://antiphon.test", default)).Dismissed.ShouldBeFalse();
        }

        // Over HTTP, for the same person: read, show again, and a body that says neither is refused.
        (await client.GetFromJsonAsync<GuideSetupDto>("/api/guides/setup", Json))!.Dismissed.ShouldBeTrue();
        (await client.PutAsJsonAsync("/api/guides/setup", new { dismissed = false })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.GetFromJsonAsync<GuideSetupDto>("/api/guides/setup", Json))!.Dismissed.ShouldBeFalse();
        (await client.PutAsJsonAsync("/api/guides/setup", new { })).StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
    }

    [Test]
    public async Task Every_configuration_guide_is_served_as_markdown_and_names_only_registered_routes()
    {
        using var client = factory.CreateClient();
        var registered = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? []).Select(m => $"{m} {Shape(e.RoutePattern)}"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var index = await client.GetStringAsync("/byoa/index.md");
        var missing = new List<string>();
        foreach (var guide in ConfigGuides.All)
        {
            var response = await client.GetAsync($"/byoa/{guide.Id}.md");
            response.StatusCode.ShouldBe(HttpStatusCode.OK, guide.Id);
            response.Content.Headers.ContentType!.MediaType.ShouldBe("text/markdown");
            var text = await response.Content.ReadAsStringAsync();
            text.ShouldContain("## How to use this guide", customMessage: guide.Id);
            text.ShouldNotContain(ByoaGuides.BaseUrlPlaceholder, customMessage: guide.Id);
            Regex.IsMatch(text, "byoa_[A-Za-z0-9_-]{43}").ShouldBeFalse(guide.Id);
            index.ShouldContain($"/byoa/{guide.Id}.md", customMessage: "the BYOA index lists every configuration guide");
            (await client.GetAsync($"/api/byoa/guides/{guide.Id}")).StatusCode.ShouldBe(HttpStatusCode.OK, guide.Id);

            foreach (Match match in RouteMention.Matches(guide.Body + "\n" + ConfigGuides.Common))
            {
                var route = $"{match.Groups[1].Value} {Parameter.Replace(match.Groups[2].Value.TrimEnd('/'), "{}")}";
                if (!registered.Contains(route))
                    missing.Add($"{guide.Id}: {route}");
            }
        }

        missing.ShouldBeEmpty();
    }

    private HttpClient Client(string viewer = "th241.alice")
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(ReviewViewer.HeaderName, viewer);
        return client;
    }

    private async Task SeedAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Set<ChangeFlow>().Where(f => f.Repo == Plain || f.Repo == Shop).ExecuteDeleteAsync();
        await db.Set<DeployEnvironment>().Where(e => e.Repo == Shop).ExecuteDeleteAsync();
        var now = DateTime.UtcNow;
        db.Set<ChangeFlow>().AddRange(
            new ChangeFlow
            {
                Id = Guid.NewGuid(), Repo = Plain, PrNumber = 1, Title = "Fix the typo", FlowName = "default", Layer = "builtin", Location = "(built in)",
                Revision = "builtin", Source = "default", Reason = "no flow", Active = true, CreatedAt = now, UpdatedAt = now,
            },
            new ChangeFlow
            {
                Id = Guid.NewGuid(), Repo = Shop, PrNumber = 2, Title = "Add checkout", FlowName = "default", Layer = "repo",
                Location = ".antiphon/flows/default.yaml", Revision = "r1", Source = "default", Reason = "default", Active = true,
                Problems = "broken.yaml: unknown key 'colour'", CreatedAt = now, UpdatedAt = now,
            });
        db.Set<DeployEnvironment>().Add(new DeployEnvironment
        {
            Id = Guid.NewGuid(), Repo = Shop, Key = "production", Label = "Production", Kind = DeployEnvironment.KindDeploy,
            Deployer = DeployEnvironment.DeployerCi, Declared = true, CreatedAt = now, UpdatedAt = now,
        });
        await db.SaveChangesAsync();
    }

    private static string Shape(RoutePattern pattern) =>
        "/" + string.Join("/", pattern.PathSegments.Select(segment => string.Concat(segment.Parts.Select(part => part switch
        {
            RoutePatternLiteralPart literal => literal.Content,
            RoutePatternSeparatorPart separator => separator.Content,
            RoutePatternParameterPart => "{}",
            _ => string.Empty,
        }))));

    public sealed class Factory : AntiphonWebAppFactory
    {
        public ScriptedCodeHost Host { get; } = CreateHost();

        private static ScriptedCodeHost CreateHost()
        {
            var host = new ScriptedCodeHost();
            host.Capabilities = host.Capabilities with { CanReadFiles = true };
            host.FileContents[(BaseSha, ".antiphon/flows/default.yaml")] = """
                name: default
                default: true
                stages: [build, code, merge]
                """;
            host.FileContents[(BaseSha, ".antiphon/flows/broken.yaml")] = """
                name: broken
                colour: red
                stages: [build]
                """;
            host.FileContents[(BaseSha, ".antiphon/screens.yaml")] = """
                workdir: client
                viewports:
                  - { name: desktop, width: 1440, height: 900 }
                book: true
                """;
            host.TemplateEvidence = (_, kind, _) => kind == CodeHostTemplateEvidence.DefaultBranch ? new[] { "main" } : null;
            // GitHub #243: Newer has no .antiphon/ file at its default branch.
            host.RepositoryBranch = (target, _) => string.Equals(target.Repo, Newer, StringComparison.OrdinalIgnoreCase)
                ? new CodeHostBranchState(EmptySha, EmptySha, 0, 0)
                : new CodeHostBranchState(BaseSha, BaseSha, 0, 0);
            return host;
        }

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.PostConfigure<ReviewSettings>(s =>
            {
                s.AllowViewerHeader = true;
                s.DefaultViewerLogin = null;
            });
            services.PostConfigure<TeamHomeSettings>(s => s.Flows.CacheMinutes = 0);
            // Flow files and screens.yaml come from the scripted host, never GitHub; no sweep runs beside the requests.
            services.RemoveAll<ICodeHost>();
            services.AddSingleton<ICodeHost>(Host);
            foreach (var hosted in services.Where(d => d.ServiceType == typeof(IHostedService)
                         && (d.ImplementationType == typeof(FlowHostedService) || d.ImplementationType == typeof(ScreensHostedService)
                             || d.ImplementationType == typeof(AfterMergeHostedService))).ToList())
                services.Remove(hosted);
        }
    }
}
