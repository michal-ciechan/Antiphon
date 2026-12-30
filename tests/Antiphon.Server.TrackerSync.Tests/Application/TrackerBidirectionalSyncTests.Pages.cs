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
        result.Skips.ShouldHaveSingleItem().ShouldBe("GitHub issue list stopped on page 2: 502. This run is incomplete, so issues that were not listed were left as they are.");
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

    /// <summary>The run reads the list twice. When only the first one stops, nothing was pulled, and the result says so.</summary>
    [Test]
    public async Task A_list_that_stops_only_once_in_a_run_is_told()
    {
        await using var world = await GoneWorld.CreateAsync(1);
        world.PullRequestPad = 1;
        world.FailListPage = 2;
        world.FailListPageTimes = 1;

        var result = await world.SyncAsync();

        result.Skips.ShouldHaveSingleItem().ShouldContain("stopped on page 2: 502");
        (await world.SyncAsync()).Skips.ShouldBeEmpty();
    }

    /// <summary>A board collects issues that are closed on both sides. They do not use up the reads of an open card's issue,
    /// and that they were not all read is nothing to tell run after run.</summary>
    [Test]
    public async Task Finished_issues_do_not_delay_the_close_of_an_active_one()
    {
        var finished = ExternalTrackerSyncService.MaxLinkedReadsPerRun + 5;
        await using var world = await GoneWorld.CreateAsync(Enumerable.Range(1, finished + 1).ToArray());
        for (var number = 1; number <= finished; number++)
        {
            var closed = number;
            world.Issues[closed] = () => GoneWorld.Issue(closed, "closed");
        }

        await world.FinishBothSidesAsync(finished);
        var active = finished + 1;
        world.Issues[active] = () => GoneWorld.Issue(active, "closed");

        var result = await world.SyncAsync();

        result.Skips.ShouldBeEmpty();
        (await world.CardsAsync()).Single(card => card.Number == active).ShouldBe((active, CardStatus.Done, "closed"));
        world.Requests.Count(request => System.Text.RegularExpressions.Regex.IsMatch(request, @"/issues/\d+$"))
            .ShouldBe(ExternalTrackerSyncService.MaxLinkedReadsPerRun);
    }

    /// <summary>The issues read in one run stay unfinished: they are gone. The next run starts with the one that was left.</summary>
    [Test]
    public async Task The_next_run_reads_the_linked_issue_this_one_left()
    {
        var numbers = Enumerable.Range(1, ExternalTrackerSyncService.MaxLinkedReadsPerRun + 1).ToArray();
        await using var world = await GoneWorld.CreateAsync(numbers);
        foreach (var number in numbers)
            world.Issues[number] = () => GoneWorld.Status(System.Net.HttpStatusCode.NotFound);
        var last = numbers.OrderBy(number => $"acme/app#{number}", StringComparer.Ordinal).Last();
        world.Issues[last] = () => GoneWorld.Issue(last, "closed");

        await world.SyncAsync();
        (await world.CardsAsync()).Single(card => card.Number == last).Status.ShouldBe(CardStatus.Backlog);
        await world.SyncAsync();

        (await world.CardsAsync()).Where(card => card.Status == CardStatus.Done).ShouldBe([(last, CardStatus.Done, "closed")]);
    }

    private sealed partial class GoneWorld
    {
        /// <summary>Cards 1 to <paramref name="last"/> are done and their issues are known to be closed, read longest ago.</summary>
        public async Task FinishBothSidesAsync(int last)
        {
            await using var db = Open();
            var terminal = (await db.BoardColumns.SingleAsync(column => column.IsTerminal)).Id;
            foreach (var card in await db.Cards.Include(card => card.ExternalIssueRef).ToListAsync())
            {
                if (int.Parse(card.ExternalIssueRef!.ExternalKey[1..], System.Globalization.CultureInfo.InvariantCulture) > last)
                    continue;
                card.BoardColumnId = terminal;
                card.Status = CardStatus.Done;
                card.CompletedAt = card.ExternalIssueRef.LastSyncedAt;
                card.ExternalIssueRef.LastKnownExternalState = "closed";
                card.ExternalIssueRef.LastSyncedAt = card.ExternalIssueRef.LastSyncedAt.AddDays(-1);
            }

            await db.SaveChangesAsync();
        }

        public async Task<string> TitleAsync(int number)
        {
            await using var db = Open();
            return await db.Cards.Where(card => card.ExternalIssueRef!.ExternalKey == $"#{number}")
                .Select(card => card.Title)
                .SingleAsync();
        }
    }
}
