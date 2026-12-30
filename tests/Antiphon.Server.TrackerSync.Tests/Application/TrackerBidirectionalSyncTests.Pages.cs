using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.IssueTrackers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>CARD-2882: the open list is every page GitHub links, and a short or failed list does not close cards.</summary>
public partial class TrackerBidirectionalSyncTests
{
    [Test]
    public async Task A_linked_issue_on_a_later_page_keeps_its_new_name()
    {
        await using var world = await GoneWorld.CreateAsync(1);
        world.PullRequestPad = 200;
        world.Issues[1] = () => GoneWorld.Issue(1, "open", title: "Renamed from GitHub");

        var result = await world.SyncAsync();

        result.Error.ShouldBeNull();
        (await world.TitleAsync(1)).ShouldBe("Renamed from GitHub");
        world.Requests.ShouldContain(request => request.Contains("page=3", StringComparison.Ordinal));
        world.Requests.ShouldNotContain(request => request.Contains("/issues/1", StringComparison.Ordinal));
    }

    [Test]
    public async Task A_failed_later_page_leaves_the_linked_issue_as_it_is()
    {
        await using var world = await GoneWorld.CreateAsync(1);
        world.PullRequestPad = 1;
        world.FailListPage = 2;
        world.Issues[1] = () => GoneWorld.Issue(1, "closed");
        var title = await world.TitleAsync(1);

        var result = await world.SyncAsync();

        result.Error.ShouldBeNull();
        result.Skips.ShouldContain(skip => skip.Contains("incomplete", StringComparison.Ordinal) && skip.Contains("502", StringComparison.Ordinal));
        (await world.CardsAsync()).ShouldBe([(1, CardStatus.Backlog, "open")]);
        (await world.TitleAsync(1)).ShouldBe(title);
    }

    [Test]
    public async Task The_page_limit_is_told_and_an_unlisted_issue_is_still_read_by_number()
    {
        await using var world = await GoneWorld.CreateAsync(1);
        world.RepeatNext = true;
        world.Issues[1] = () => GoneWorld.Issue(1, "open");

        var result = await world.SyncAsync();

        result.Error.ShouldBeNull();
        result.Skips.ShouldContain(skip => skip.Contains($"limit of {GitHubIssuesTracker.MaxIssueListPages} pages", StringComparison.Ordinal));
        world.Requests.Count(request => request.Contains("state=open", StringComparison.Ordinal))
            .ShouldBe(GitHubIssuesTracker.MaxIssueListPages * 2);
        world.Requests.ShouldContain(request => request.Contains("/issues/1", StringComparison.Ordinal));
        (await world.CardsAsync()).ShouldBe([(1, CardStatus.Backlog, "open")]);
    }

    /// <summary>Forty-nine open issues are one page. The run still asks for that page twice, once to read and once before the push, and not for each issue.</summary>
    [Test]
    public async Task Forty_nine_open_issues_cost_two_list_calls_and_no_per_issue_read()
    {
        var numbers = Enumerable.Range(1, 49).ToArray();
        await using var world = await GoneWorld.CreateAsync(numbers);

        var result = await world.SyncAsync();

        result.Error.ShouldBeNull();
        result.Skips.ShouldBeEmpty();
        world.Requests.Count(request => request.Contains("state=open", StringComparison.Ordinal)).ShouldBe(2);
        world.Requests.ShouldNotContain(request => System.Text.RegularExpressions.Regex.IsMatch(request, @"/issues/\d+"));
        (await world.CardsAsync()).Count.ShouldBe(49);
    }

    [Test]
    public async Task Linked_issues_past_the_per_run_limit_are_left_unchanged()
    {
        var total = ExternalTrackerSyncService.MaxLinkedReadsPerRun + 1;
        var numbers = Enumerable.Range(1, total).ToArray();
        await using var world = await GoneWorld.CreateAsync(numbers);
        foreach (var number in numbers)
            world.Issues[number] = () => GoneWorld.Issue(number, "closed");
        var excluded = numbers
            .Select(number => $"acme/app#{number}")
            .OrderBy(id => id, StringComparer.Ordinal)
            .Skip(ExternalTrackerSyncService.MaxLinkedReadsPerRun)
            .Single();
        var excludedNumber = int.Parse(excluded.Split('#')[1], System.Globalization.CultureInfo.InvariantCulture);
        var takenNumber = numbers
            .Select(number => $"acme/app#{number}")
            .OrderBy(id => id, StringComparer.Ordinal)
            .Select(id => int.Parse(id.Split('#')[1], System.Globalization.CultureInfo.InvariantCulture))
            .First();

        var result = await world.SyncAsync();

        result.Error.ShouldBeNull();
        result.Skips.ShouldContain(skip => skip.Contains($"stopped at {ExternalTrackerSyncService.MaxLinkedReadsPerRun}", StringComparison.Ordinal));
        var cards = await world.CardsAsync();
        cards.Single(card => card.Number == excludedNumber).Status.ShouldBe(CardStatus.Backlog);
        cards.Single(card => card.Number == takenNumber).Status.ShouldBe(CardStatus.Done);
        world.Requests.ShouldNotContain(request => request.Contains($"/issues/{excludedNumber}", StringComparison.Ordinal));
    }

    private sealed partial class GoneWorld
    {
        public async Task<string> TitleAsync(int number)
        {
            await using var db = Open();
            return await db.Cards.Where(card => card.ExternalIssueRef!.ExternalKey == $"#{number}")
                .Select(card => card.Title)
                .SingleAsync();
        }
    }
}
