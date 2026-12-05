using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class CardThreadCorrelationUnitTests
{
    [Test]
    public async Task A_task_that_names_the_card_in_its_title_is_on_the_thread()
    {
        var scenario = new Scenario("CARD-0701");
        var task = scenario.AddTask(
            title: "CARD-0701 - the reply route out of an agent", goal: "Make the route durable.");

        var thread = await scenario.ThreadAsync();

        var row = thread.Tasks.Single();
        row.Id.ShouldBe(task);
        row.MatchedOn.ShouldBe("title");
        thread.Identifier.ShouldBe("CARD-0701");
        thread.Card.Identifier.ShouldBe("CARD-0701");
    }

    [Test]
    public async Task A_citation_in_the_goal_alone_still_correlates_and_the_row_says_where()
    {
        // A goal often names OTHER cards as context, so which field carried the citation is a real
        // difference in confidence and belongs on the row rather than being flattened away.
        var scenario = new Scenario("CARD-0702");
        var goalOnly = scenario.AddTask(
            title: "durable channel replies", goal: "Implement slices 1-3 of CARD-0702 and report.");
        var both = scenario.AddTask(
            title: "CARD-0702 slice 4", goal: "Finish CARD-0702.");

        var rows = (await scenario.ThreadAsync()).Tasks;

        rows.Single(r => r.Id == goalOnly).MatchedOn.ShouldBe("goal");
        rows.Single(r => r.Id == both).MatchedOn.ShouldBe("both");
    }

    [Test]
    public async Task A_longer_identifier_is_never_mistaken_for_this_one()
    {
        // THE test. With no foreign key anywhere, a substring match is the only thing standing
        // between this thread and another card's work, and nothing downstream would notice. Both
        // decoys are seeded as candidates, so this proves the
        // boundary guard after candidate selection.
        var scenario = new Scenario("CARD-0705");
        var real = scenario.AddTask(title: "CARD-0705 - the real one", goal: "work");
        var longerCanonical = scenario.AddTask(
            title: "CARD-07050 - a different card entirely", goal: "work");
        var longerDisplay = scenario.AddTask(title: "#7051 - also not this card", goal: "work");

        var thread = await scenario.ThreadAsync();
        var ids = thread.Tasks.Select(t => t.Id).ToList();

        thread.Tasks.Single().Id.ShouldBe(real);
        ids.ShouldNotContain(longerCanonical, "CARD-0705 must not be read out of CARD-07050");
        ids.ShouldNotContain(longerDisplay, "#705 must not be read out of #7051");
    }

    [Test]
    public async Task A_card_with_no_repository_says_nobody_asked_rather_than_reporting_nothing()
    {
        // The runnerConsulted distinction (CARD-0035 slice 1): "no commits cite this card" and "the
        // checkout is gone" are different answers, and a client that collapses them shows a
        // confident empty timeline over a broken lookup.
        var scenario = new Scenario("CARD-0709");
        scenario.AddTask(title: "CARD-0709 - work with no checkout", goal: "work");

        var thread = await scenario.ThreadAsync();

        thread.ReposConsulted.ShouldBeFalse();
        thread.RepoRoot.ShouldBeNull();
        thread.Commits.ShouldBeEmpty();
        thread.Plans.ShouldBeEmpty();
        thread.Tasks.Count.ShouldBe(1, "the task half still works with no repository");
    }

    private sealed class Scenario(string identifier)
    {
        private readonly Guid _id = Guid.NewGuid();
        private readonly List<AgentTask> _tasks = [];

        public Guid AddTask(string title, string goal)
        {
            var id = Guid.NewGuid();
            _tasks.Add(new AgentTask { Id = id, RootTaskId = id, Title = title, Goal = goal });
            return id;
        }

        public Task<CardThreadDto> ThreadAsync()
        {
            var card = new Card { Id = _id, Identifier = identifier, Title = identifier };
            var git = new GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance);
            var service = new CardThreadService(new SeededStore(card, _tasks), new UnchangedContextUsage(),
                new PlanCatalogService(TimeProvider.System, NullLogger<PlanCatalogService>.Instance, git),
                git, TimeProvider.System, NullLogger<CardThreadService>.Instance);
            return service.GetAsync(_id, CancellationToken.None);
        }
    }

    private sealed class SeededStore(Card card, List<AgentTask> candidates) : ICardThreadStore
    {
        public Task<Card?> FindCardAsync(Guid cardId, CancellationToken ct) =>
            Task.FromResult<Card?>(cardId == card.Id ? card : null);

        // Seed the candidate query's output. The Postgres store test covers ILIKE.
        public Task<List<AgentTask>> FindCandidatesAsync(string first, string? second, string? third, CancellationToken ct) =>
            Task.FromResult(candidates.ToList());

        public Task<List<AgentTask>> LoadFamilyAsync(IReadOnlyList<Guid> rootIds, CancellationToken ct) =>
            Task.FromResult(candidates.Where(task => rootIds.Contains(task.RootTaskId)).ToList());

        public Task<List<CardThreadCheckEvent>> LoadChecksAsync(IReadOnlyList<Guid> taskIds, CancellationToken ct) =>
            Task.FromResult(new List<CardThreadCheckEvent>());
    }

    private sealed class UnchangedContextUsage : ICardContextUsageReader
    {
        public Task<CardDto> AttachAsync(CardDto card, ContextWindowSettings settings, ILogger? logger, CancellationToken ct) =>
            Task.FromResult(card);
    }
}
