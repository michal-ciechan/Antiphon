using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #280: the named filter chips a viewer is offered (instance, then the org and team layers of their teams) and their own saved
/// filters and toggles.
/// </summary>
[Category("Unit")]
public sealed class ReviewQueueFilterServiceTests
{
    private static readonly ReviewViewer Lee = new("lee", null, ["@acme/payments", "Acme/Infra"]);

    [Test]
    public async Task The_org_and_team_layers_of_the_viewers_teams_add_replace_and_delete_the_instance_chips_by_name()
    {
        var instance = new ReviewPolicySettings
        {
            QueueFilters =
            [
                new() { Name = "Hide bots", Query = "-author:*[bot]", Default = "on", Icon = "robot" },
                new() { Name = "Stale", Query = "age:>7d" },
            ],
        };
        var layers = new Layers(
            Layer("org", "acme", """{ "queueFilters": [ { "name": "Hide bots", "query": "-author:*[bot] -author:ci-*", "default": "on" } ] }"""),
            Layer("org", "other", """{ "queueFilters": [ { "name": "Not mine", "query": "org:other" } ] }"""),
            Layer("team", "acme/payments", """{ "queueFilters": [ { "name": "Stale", "$delete": true }, { "name": "Blockers", "query": "blocker:>0", "icon": "alert" } ] }"""),
            Layer("team", "acme/infra", """{ "queueFilters": [ { "name": "Broken", "query": "nope:1" }, { "name": "Drafts", "query": "draft:true", "default": true } ] }"""),
            Layer("team", "acme/other", """{ "queueFilters": [ { "name": "Other team", "query": "open:>0" } ] }"""));
        var service = Service(instance, new Preferences(), layers);

        var chips = await service.ConfiguredAsync(CancellationToken.None);

        chips.Select(c => (c.Name, c.Query, c.DefaultOn, c.Icon, c.Source)).ShouldBe(
        [
            ("Hide bots", "-author:*[bot] -author:ci-*", true, null, "org:acme"),
            ("Blockers", "blocker:>0", false, "alert", "team:acme/payments"),
        ], "a layer replaces a row of the same name, $delete removes one, a broken row is skipped, other orgs and teams are not the viewer's");
    }

    /// <summary>
    /// GitHub #302: the org bundle and the team bundles (<c>Review:Layers</c>) add chips too, each after the stored layer at its scope, as a
    /// run's policy reads them; a viewer with no teams still gets the org bundle's chips.
    /// </summary>
    [Test]
    public async Task GH302_bundle_layers_add_chips_after_the_stored_layer_at_their_scope_and_the_org_bundle_reaches_viewers_without_teams()
    {
        var instance = new ReviewPolicySettings { QueueFilters = [new() { Name = "Hide bots", Query = "-author:*[bot]", Default = "on" }] };
        var layers = new Layers(
            Layer("org", "acme", """{ "queueFilters": [ { "name": "Stale", "query": "age:>7d" } ] }"""),
            Layer("team", "acme/payments", """{ "queueFilters": [ { "name": "Blockers", "query": "blocker:>0" } ] }"""));
        var bundles = new Bundles(
            """{ "queueFilters": [ { "name": "Stale", "query": "age:>14d" }, { "name": "Drafts", "query": "draft:true" } ] }""",
            new() { ["acme/payments"] = """{ "queueFilters": [ { "name": "Blockers", "query": "blocker:>1", "default": "on" } ] }""" });
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));

        var chips = await new ReviewQueueFilterService(Options.Create(instance), Lee, new Preferences(), time, layers, bundles: bundles)
            .ConfiguredAsync(CancellationToken.None);

        chips.Select(c => (c.Name, c.Query, c.DefaultOn, c.Source)).ShouldBe(
        [
            ("Hide bots", "-author:*[bot]", true, "instance"),
            ("Stale", "age:>14d", false, "org bundle"),
            ("Drafts", "draft:true", false, "org bundle"),
            ("Blockers", "blocker:>1", true, "team:acme/payments bundle"),
        ], "stored org, then the org bundle; stored team, then its bundle (acme/infra's bundle sets nothing)");
        bundles.TeamsRead.ShouldBe(["acme/payments", "acme/infra"]);

        var alone = await new ReviewQueueFilterService(Options.Create(instance), new ReviewViewer("solo", null, []), new Preferences(), time, layers,
            bundles: bundles).ConfiguredAsync(CancellationToken.None);
        alone.Select(c => c.Name).ShouldBe(["Hide bots", "Stale", "Drafts"], "no teams: no stored layer and no team bundle, but the org bundle applies");
    }

    [Test]
    public async Task A_replace_directive_starts_the_list_over()
    {
        var instance = new ReviewPolicySettings { QueueFilters = [new() { Name = "Hide bots", Query = "-author:*[bot]", Default = "on" }] };
        var layers = new Layers(Layer("team", "acme/payments", """{ "queueFilters": { "$replace": [ { "name": "Mine", "query": "waiting:me", "default": "on" } ] } }"""));

        var chips = await Service(instance, new Preferences(), layers).ConfiguredAsync(CancellationToken.None);

        chips.ShouldHaveSingleItem().Name.ShouldBe("Mine");
    }

    [Test]
    public async Task A_viewers_own_filters_and_toggles_are_checked_kept_and_read_back()
    {
        var preferences = new Preferences();
        var service = Service(new ReviewPolicySettings { QueueFilters = [new() { Name = "Hide bots", Query = "-author:*[bot]", Default = "on" }] }, preferences);

        (await Should.ThrowAsync<BadRequestException>(() => service.SetAsync(new([new() { Name = "Mine", Query = "nope:1" }]), CancellationToken.None)))
            .Message.ShouldContain("Unknown qualifier 'nope:'");
        preferences.Saved.ShouldBeNull("nothing is kept from a refused write");

        var saved = await service.SetAsync(new([new() { Name = " Mine ", Query = " waiting:me " }], new Dictionary<string, bool> { ["Hide bots"] = false }),
            CancellationToken.None);
        saved.Saved.ShouldHaveSingleItem().ShouldBe(new ReviewQueueFilterDto("Mine", "waiting:me", false, null, "mine"));
        saved.On.ShouldBe(new Dictionary<string, bool> { ["Hide bots"] = false });
        saved.Filters.ShouldHaveSingleItem().Name.ShouldBe("Hide bots");
        saved.Qualifiers.Count.ShouldBe(ReviewRunQuery.Reference.Count);

        var toggledOnly = await service.SetAsync(new(On: new Dictionary<string, bool> { ["hide bots"] = true }), CancellationToken.None);
        toggledOnly.Saved.ShouldHaveSingleItem().Name.ShouldBe("Mine", "leaving saved out keeps the stored filters");
        (await service.GetAsync(CancellationToken.None)).On["Hide bots"].ShouldBeTrue("toggles are read case-insensitively");

        await service.SetAsync(new([], new Dictionary<string, bool>()), CancellationToken.None);
        preferences.Saved.ShouldBeNull("nothing left to keep clears the stored value");
    }

    private static ReviewQueueFilterService Service(ReviewPolicySettings policy, Preferences preferences, Layers? layers = null) =>
        new(Options.Create(policy), Lee, preferences, new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero)), layers);

    private static ReviewPolicyLayer Layer(string scope, string key, string json) => new() { Scope = scope, Key = key, PolicyJson = json };

    private sealed class Bundles(string? org, Dictionary<string, string>? teams = null) : Antiphon.Server.Application.Review.Layers.IReviewBundlePolicies
    {
        public List<string> TeamsRead { get; } = [];

        public Task<System.Text.Json.Nodes.JsonObject?> OrgAsync(CancellationToken ct) =>
            Task.FromResult(org is null ? null : System.Text.Json.Nodes.JsonNode.Parse(org)!.AsObject());

        public Task<System.Text.Json.Nodes.JsonObject?> TeamAsync(string team, CancellationToken ct)
        {
            TeamsRead.Add(team);
            return Task.FromResult(teams?.GetValueOrDefault(team) is { } json ? System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject() : null);
        }

        public IReadOnlyList<string> NamedTeams() => teams?.Keys.ToList() ?? [];
    }

    private sealed class Layers(params ReviewPolicyLayer[] layers) : IReviewPolicyStore
    {
        public Task<IReadOnlyList<ReviewPolicyLayer>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ReviewPolicyLayer>>(layers);

        public Task<ReviewPolicyLayer?> FindAsync(string scope, string key, CancellationToken ct) => throw new NotSupportedException();

        public Task<ReviewPolicyLayer?> WriteAsync(string scope, string key, string? policyJson, string actor, string? reason, DateTime now, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<ReviewPolicyLayerRevision>> RevisionsAsync(string scope, string key, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Preferences : IReviewUserPreferenceStore
    {
        public string? Saved { get; private set; }

        public Task<ReviewUserPreference?> FindAsync(string login, CancellationToken ct) =>
            Task.FromResult<ReviewUserPreference?>(new ReviewUserPreference { Login = login, QueueFilters = Saved });

        public Task<ReviewUserPreference> SetDeckGenerationAsync(string login, string? deckGeneration, DateTime now, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ReviewUserPreference> SetSummaryLayoutAsync(string login, string? summaryLayout, DateTime now, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ReviewUserPreference> SetQueueFiltersAsync(string login, string? queueFilters, DateTime now, CancellationToken ct)
        {
            Saved = queueFilters;
            return Task.FromResult(new ReviewUserPreference { Login = login, QueueFilters = queueFilters, UpdatedAt = now });
        }

        public Task<ReviewUserPreference> SetQueueSectionsAsync(string login, string? queueSections, DateTime now, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ReviewUserPreference> SetPeopleDisplayAsync(string login, string? peopleDisplay, DateTime now, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
