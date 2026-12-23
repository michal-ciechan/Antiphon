using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #281: the runs list's and queue's sections for a viewer (built-in, configured at the instance, org and team layers, and their
/// own), their checks, and where runs are placed: the first matching section, every repeat one, and the built-in ones for the rest.
/// </summary>
[Category("Unit")]
public sealed class ReviewQueueSectionServiceTests
{
    private static readonly ReviewViewer Lee = new("lee", null, ["@acme/payments", "acme/infra"]);
    private static readonly DateTime Now = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task The_built_in_sections_take_their_configured_rows_and_the_layers_add_sections_in_order()
    {
        var instance = new ReviewPolicySettings
        {
            QueueSections =
            [
                new() { Name = "Service accounts", Query = "bot:true", Collapsed = true, Order = 90 },
                new() { Name = "Mine first", BuiltIn = "me", Order = 5 },
                new() { Name = "Others", BuiltIn = "anyone", Hidden = true },
            ],
        };
        var layers = new Layers(
            Layer("org", "acme", """{ "queueSections": [ { "name": "Production", "query": "repo:acme/deployments", "order": 20 } ] }"""),
            Layer("team", "acme/payments", """{ "queueSections": [ { "name": "For me", "builtIn": "me", "order": 1 } ] }"""),
            Layer("team", "acme/infra", """{ "queueSections": [ { "name": "Broken", "query": "nope:1" }, { "name": "Twice", "builtIn": "rest", "query": "bot:true" } ] }"""),
            Layer("team", "acme/other", """{ "queueSections": [ { "name": "Not mine", "query": "open:>0" } ] }"""));

        var sections = await Service(instance, new Preferences(), layers).SectionsAsync(CancellationToken.None);

        sections.Select(s => (s.Key, s.Name, s.BuiltIn, s.Order, s.Collapsed, s.Hidden, s.Source)).ShouldBe(
        [
            ("me", "For me", "me", 1, false, false, "team:acme/payments"),
            ("my-prs", "Mine: waiting for approval", "my-prs", 20, false, false, "built-in"),
            ("s:production", "Production", null, 20, false, false, "org:acme"),
            ("teams", "Waiting for my teams", "teams", 30, false, false, "built-in"),
            ("other-teams", "Waiting for other teams", "other-teams", 35, true, false, "built-in"),
            ("anyone", "Others", "anyone", 40, false, true, "instance"),
            ("fixes", "Awaiting fixes", "fixes", 70, true, false, "built-in"),
            ("running", "Running", "running", 72, true, false, "built-in"),
            ("queued", "Queued", "queued", 74, true, false, "built-in"),
            ("failed", "Failed", "failed", 76, false, false, "built-in"),
            ("evals", "Evals and dry runs", "evals", 90, true, false, "built-in"),
            ("s:service accounts", "Service accounts", null, 90, true, false, "instance"),
            ("rest", "Everything else", "rest", 100, true, false, "built-in"),
            ("finished", "Finished", "finished", 110, true, false, "built-in"),
        ], "a later row for the same built-in replaces it whatever its name; rows that fail their check and other teams' layers are left out");
    }

    [Test]
    public async Task A_viewers_own_sections_and_choices_are_checked_kept_and_read_back()
    {
        var preferences = new Preferences();
        var service = Service(new ReviewPolicySettings { QueueSections = [new() { Name = "Service accounts", Query = "bot:true" }] }, preferences);

        foreach (var (section, problem) in new (ReviewQueueSectionSettings, string)[]
                 {
                     (new() { Name = "Mine", BuiltIn = "me" }, "a person's own section is a query"),
                     (new() { Name = "Broken", Query = "nope:1" }, "Unknown qualifier 'nope:'"),
                     (new() { Name = "a,b", Query = "bot:true" }, "has a comma"),
                 })
        {
            (await Should.ThrowAsync<BadRequestException>(() => service.SetAsync(new([section]), CancellationToken.None))).Message.ShouldContain(problem);
        }
        (await Should.ThrowAsync<BadRequestException>(() => service.SetAsync(
                new(Enumerable.Range(0, 31).Select(i => new ReviewQueueSectionSettings { Name = $"S{i}", Query = "bot:true" }).ToList()), CancellationToken.None)))
            .Message.ShouldContain("At most 30");
        preferences.Saved.ShouldBeNull("nothing is kept from a refused write");

        var saved = await service.SetAsync(new([new() { Name = " Large ", Query = " size:L,XL ", Repeat = true }],
            new Dictionary<string, ReviewQueueSectionStateDto> { ["S:Service Accounts"] = new(Hidden: true), ["rest"] = new() }), CancellationToken.None);

        saved.Sections.Select(s => s.Key).ShouldBe(["me", "my-prs", "teams", "other-teams", "anyone", "s:service accounts", "my:large", "fixes", "running", "queued",
            "failed", "evals", "rest", "finished"]);
        saved.Sections.Single(s => s.Key == "my:large").ShouldBe(new ReviewQueueSectionDto("my:large", "Large", "size:L,XL", null, 60, false, false, true, "mine"));
        saved.State.ShouldBe(new Dictionary<string, ReviewQueueSectionStateDto> { ["s:service accounts"] = new(Hidden: true) },
            "keys are lower-cased; a choice with nothing set is dropped");

        var choicesOnly = await service.SetAsync(new(State: new Dictionary<string, ReviewQueueSectionStateDto> { ["me"] = new(Collapsed: true) }), CancellationToken.None);
        choicesOnly.Sections.ShouldContain(s => s.Key == "my:large", "leaving the sections out keeps them");
        (await service.GetAsync(CancellationToken.None)).State["ME"].Collapsed.ShouldBe(true, "choices are read case-insensitively");

        await service.SetAsync(new([], new Dictionary<string, ReviewQueueSectionStateDto>()), CancellationToken.None);
        preferences.Saved.ShouldBeNull("nothing left to keep clears the stored value");
    }

    [Test]
    public async Task Runs_go_to_their_first_matching_section_or_every_repeat_one_and_the_rest_to_the_built_in_sections()
    {
        var preferences = new Preferences();
        var service = Service(new ReviewPolicySettings
        {
            QueueSections =
            [
                new() { Name = "Service accounts", Query = "bot:true", Order = 90, Collapsed = true },
                new() { Name = "Widgets", Query = "repo:acme/widgets", Order = 20, Repeat = true },
            ],
        }, preferences);
        await service.SetAsync(new([new() { Name = "Infra", Query = "repo:acme/infra", Order = 95 }],
            new Dictionary<string, ReviewQueueSectionStateDto> { ["s:service accounts"] = new(Hidden: true), ["team:acme/payments"] = new(Collapsed: true) }),
            CancellationToken.None);
        var gate = new ReviewOpenGateDto(Guid.NewGuid(), ReviewGateKind.ApprovalGate, null, "Approval", null, Now);
        var bot = ReviewRunQueryTests.Run(ReviewRunQueryTests.Subject(1, "renovate[bot]", "acme/infra", "Bump"), ReviewRunStatus.AtGate, gate: gate);
        var mine = ReviewRunQueryTests.Run(ReviewRunQueryTests.Subject(2, "dana", "acme/widgets", "Lease"), ReviewRunStatus.AtGate,
            gate: gate with { AssigneeLogin = "lee" });
        var team = ReviewRunQueryTests.Run(ReviewRunQueryTests.Subject(3, "dana", "other/pool", "Pool") with
            { Owners = [new ReviewOwnerDto("Team", "@acme/payments")] }, ReviewRunStatus.AtGate, gate: gate);
        var anyone = ReviewRunQueryTests.Run(ReviewRunQueryTests.Subject(4, "dana", "other/tools", "Cut"), ReviewRunStatus.AtGate, gate: gate);
        var running = ReviewRunQueryTests.Run(ReviewRunQueryTests.Subject(5, "dana", "other/tools", "Draft"), ReviewRunStatus.Running);
        var infra = ReviewRunQueryTests.Run(ReviewRunQueryTests.Subject(6, "dana", "acme/infra", "Pool size"), ReviewRunStatus.Running);
        ReviewRunSummaryDto[] runs = [bot, mine, team, anyone, running, infra];

        var groups = await service.GroupAsync(runs, CancellationToken.None);

        groups.Select(g => (g.Key, g.Kind, g.Collapsed, g.Hidden, string.Join(",", g.RunIds.Select(Number)))).ShouldBe(
        [
            ("me", "me", false, false, "2"),
            ("my-prs", "my-prs", false, false, ""),
            ("s:widgets", "section", false, false, "2"),
            ("team:acme/payments", "team", true, false, "3"),
            ("anyone", "anyone", false, false, "4"),
            ("fixes", "fixes", true, false, ""),
            ("running", "running", true, false, "5"),
            ("queued", "queued", true, false, ""),
            ("failed", "failed", false, false, ""),
            ("evals", "evals", true, false, ""),
            ("s:service accounts", "section", true, true, "1"),
            ("my:infra", "section", false, false, "6"),
            ("rest", "rest", true, false, ""),
            ("finished", "finished", true, false, ""),
        ], "Widgets repeats, so #2 also reaches Waiting for me; the bot's #1 matches Infra too, but Service accounts (90) comes before Infra (95) "
           + "and takes it; a hidden section keeps its runs; the running #5 is in Running (GitHub #285)");
        bot.Sections.ShouldBe(["s:service accounts", "my:infra"], "each run is tagged with every section it matches, in section order");
        groups.Single(g => g.Kind == "team").Name.ShouldBe("Waiting for @acme/payments");

        int Number(Guid id) => runs.Single(r => r.Id == id).Subject.PrNumber!.Value;
    }

    [Test]
    public void The_policy_check_names_each_section_that_would_not_work()
    {
        var problems = ReviewPolicySettingsValidator.QueueSectionProblems("Review:Policy:QueueSections",
        [
            new() { Name = "Service accounts", Query = "bot:true", Collapsed = true, Order = 90 },
            new() { Name = "service ACCOUNTS", Query = "bot:false" },
            new() { Name = "Mine", BuiltIn = "me", Query = "waiting:me", Repeat = true },
            new() { Name = "Again", BuiltIn = "me" },
            new() { Name = "Odd", BuiltIn = "later" },
            new() { Name = "", Order = 2000 },
        ]).ToList();

        problems.ShouldBe(
        [
            "Review:Policy:QueueSections:1:Name 'service ACCOUNTS' is used by an earlier section.",
            "Review:Policy:QueueSections:2 sets both BuiltIn and Query; a built-in section takes the runs no other section took.",
            "Review:Policy:QueueSections:2:Repeat is set on a built-in section, which takes only the runs left over.",
            "Review:Policy:QueueSections:3:BuiltIn 'me' is set by an earlier section.",
            "Review:Policy:QueueSections:4:BuiltIn 'later' is not me, my-prs, teams, other-teams, anyone, fixes, running, queued, failed, evals, rest, finished.",
            "Review:Policy:QueueSections:5:Name is required.",
            "Review:Policy:QueueSections:5:Query is required (or BuiltIn: me, my-prs, teams, other-teams, anyone, fixes, running, queued, failed, evals, rest, finished).",
            "Review:Policy:QueueSections:5:Order 2000 is not between -1000 and 1000.",
        ]);
        ReviewPolicySettingsValidator.QueueSectionProblems("personal", [new() { Name = "Mine", BuiltIn = "me" }], personal: true)
            .ShouldBe(["personal:0:BuiltIn is set; a person's own section is a query."]);
    }

    private static ReviewQueueSectionService Service(ReviewPolicySettings policy, Preferences preferences, Layers? layers = null)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(Now));
        return new(Options.Create(policy), Lee, preferences, time, new ReviewRunQueryService(Lee, time), layers);
    }

    private static ReviewPolicyLayer Layer(string scope, string key, string json) => new() { Scope = scope, Key = key, PolicyJson = json };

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
            Task.FromResult<ReviewUserPreference?>(new ReviewUserPreference { Login = login, QueueSections = Saved });

        public Task<ReviewUserPreference> SetDeckGenerationAsync(string login, string? deckGeneration, DateTime now, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ReviewUserPreference> SetSummaryLayoutAsync(string login, string? summaryLayout, DateTime now, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ReviewUserPreference> SetQueueFiltersAsync(string login, string? queueFilters, DateTime now, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ReviewUserPreference> SetQueueSectionsAsync(string login, string? queueSections, DateTime now, CancellationToken ct)
        {
            Saved = queueSections;
            return Task.FromResult(new ReviewUserPreference { Login = login, QueueSections = queueSections, UpdatedAt = now });
        }

        public Task<ReviewUserPreference> SetPeopleDisplayAsync(string login, string? peopleDisplay, DateTime now, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
