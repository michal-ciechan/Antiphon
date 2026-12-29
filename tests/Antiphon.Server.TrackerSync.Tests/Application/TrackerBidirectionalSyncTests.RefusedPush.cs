using System.Net;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>CARD-2879: a full sync remembers that GitHub will not close or open an issue. Real GitHub adapter.</summary>
public partial class TrackerBidirectionalSyncTests
{
    [Test]
    [Arguments(401, "not signed in")]
    [Arguments(403, "no permission")]
    [Arguments(404, "not found")]
    [Arguments(410, "no longer there")]
    [Arguments(422, "not valid")]
    public async Task A_lasting_refusal_is_kept_with_the_time_of_the_first_one(int status, string reason)
    {
        await using var world = await GoneWorld.CreateAsync(1, 2);
        await world.FinishCardAsync(1);
        world.Write = () => Refusal(status);

        var result = await world.SyncAsync();
        var first = world.Now;
        await world.SyncAsync();

        result.Error.ShouldBeNull();
        result.Skips.ShouldHaveSingleItem().ShouldStartWith("#1 not closed: ");
        result.Refused.ShouldHaveSingleItem().Reason.ShouldBe(reason);
        (await world.RefusalAsync(1)).ShouldBe((first, reason));
        (await world.RefusalAsync(2)).ShouldBe((null, null));

        world.Write = () => Refusal(status == 403 ? 404 : 403);
        await world.SyncAsync();
        (await world.RefusalAsync(1)).ShouldBe((first, status == 403 ? "not found" : "no permission"));
    }

    /// <summary>What passes by itself is no refusal, and it says nothing about an earlier one either.</summary>
    [Test]
    [Arguments(429, null, null, "{}")]
    [Arguments(500, null, null, "{}")]
    [Arguments(503, null, null, "{}")]
    [Arguments(0, null, null, "{}")] // no answer in time
    [Arguments(403, "Retry-After", "60", "{}")]
    [Arguments(403, "x-ratelimit-remaining", "0", "{}")]
    [Arguments(403, null, null, """{"message":"You have exceeded a secondary rate limit."}""")]
    public async Task What_passes_by_itself_is_not_a_refusal(int status, string? header, string? value, string body)
    {
        await using var world = await GoneWorld.CreateAsync(1);
        await world.FinishCardAsync(1);
        world.Write = Passing;

        (await world.SyncAsync()).Refused.ShouldBeEmpty();
        (await world.RefusalAsync(1)).ShouldBe((null, null));

        world.Write = () => Refusal(403);
        await world.SyncAsync();
        var refused = await world.RefusalAsync(1);
        refused.Reason.ShouldBe("no permission");
        world.Write = Passing;
        (await world.SyncAsync()).Refused.ShouldBeEmpty();
        (await world.RefusalAsync(1)).ShouldBe(refused);

        HttpResponseMessage Passing()
        {
            if (status == 0)
                throw new TaskCanceledException("timeout");
            var answer = Refusal(status, body);
            if (header is not null)
                answer.Headers.TryAddWithoutValidation(header, value);
            return answer;
        }
    }

    /// <summary>A 403 that carries the ordinary rate limit headers is a refusal like any other.</summary>
    [Test]
    public async Task A_refusal_with_requests_left_is_one()
    {
        await using var world = await GoneWorld.CreateAsync(1);
        await world.FinishCardAsync(1);
        world.Write = () =>
        {
            var answer = Refusal(403);
            answer.Headers.TryAddWithoutValidation("x-ratelimit-remaining", "4990");
            return answer;
        };

        await world.SyncAsync();

        (await world.RefusalAsync(1)).Reason.ShouldBe("no permission");
    }

    [Test]
    [Arguments("pushed")]
    [Arguments("moved back")]
    [Arguments("closed on GitHub")]
    [Arguments("gone")]
    public async Task A_refusal_ends_when_there_is_nothing_left_to_push(string end)
    {
        await using var world = await GoneWorld.CreateAsync(1);
        await world.FinishCardAsync(1);
        world.Write = () => Refusal(403);
        await world.SyncAsync();
        (await world.RefusalAsync(1)).Reason.ShouldBe("no permission");

        switch (end)
        {
            case "pushed": world.Write = null; break;
            case "moved back": await world.ReopenCardAsync(1); break;
            case "closed on GitHub": world.Issues[1] = () => GoneWorld.Issue(1, "closed"); break;
            case "gone": world.Issues[1] = () => GoneWorld.Status(HttpStatusCode.Gone); break;
        }

        var result = await world.SyncAsync();

        result.Error.ShouldBeNull();
        result.Refused.ShouldBeEmpty();
        (await world.RefusalAsync(1)).ShouldBe((null, null));
        (await world.CardsAsync()).Single().State.ShouldBe(end is "pushed" or "closed on GitHub" ? "closed" : "open");
    }

    /// <summary>The way back: the card was reopened, and GitHub will not open its closed issue.</summary>
    [Test]
    public async Task A_refused_reopen_is_kept_until_the_issue_opens()
    {
        await using var world = await GoneWorld.CreateAsync(1);
        await world.FinishCardAsync(1);
        world.Write = null;
        await world.SyncAsync();
        await world.ReopenCardAsync(1);
        world.Write = () => Refusal(403);

        (await world.SyncAsync()).Skips.ShouldHaveSingleItem().ShouldStartWith("#1 not opened: ");
        var first = world.Now;
        await world.SyncAsync();
        (await world.RefusalAsync(1)).ShouldBe((first, "no permission"));
        (await world.CardsAsync()).ShouldBe([(1, CardStatus.Backlog, "closed")]);

        world.Write = null;
        await world.SyncAsync();
        (await world.RefusalAsync(1)).ShouldBe((null, null));
        (await world.CardsAsync()).ShouldBe([(1, CardStatus.Backlog, "open")]);
    }

    /// <summary>The refusal comes, but the same run has read that the issue is closed already: no row may say "still open".</summary>
    [Test]
    public async Task A_refused_close_of_a_closed_issue_is_no_refusal()
    {
        await using var world = await GoneWorld.CreateAsync(1);
        await world.FinishCardAsync(1);
        world.Write = () => Refusal(403);
        world.Issues[1] = () => GoneWorld.Issue(1, "closed");

        var result = await world.SyncAsync();

        (result.Refused.Count, result.Skips.Count).ShouldBe((0, 0));
        (await world.RefusalAsync(1)).ShouldBe((null, null));
        (await world.CardsAsync()).ShouldBe([(1, CardStatus.Done, "closed")]);
        world.Requests.Clear();
        await world.SyncAsync();
        world.Requests.ShouldAllBe(r => r.StartsWith("GET "));
    }

    /// <summary>The mirror: the first list fails, so only the second one of the run shows that the issue is open.</summary>
    [Test]
    public async Task A_refused_reopen_of_an_open_issue_is_no_refusal()
    {
        await using var world = await GoneWorld.CreateAsync(1);
        await RefuseReopenAsync(world);
        world.Issues[1] = () => GoneWorld.Issue(1, "open");
        world.ListingFailures = 1;

        var result = await world.SyncAsync();

        (result.Refused.Count, result.Skips.Count).ShouldBe((0, 0));
        (await world.RefusalAsync(1)).ShouldBe((null, null));
        (await world.CardsAsync()).ShouldBe([(1, CardStatus.Backlog, "open")]);
    }

    /// <summary>Somebody opened the issue by hand. The row goes also when the list of open issues is too long to show it.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_refused_reopen_ends_when_the_issue_is_opened_on_GitHub(bool listed)
    {
        await using var world = await GoneWorld.CreateAsync(1);
        await RefuseReopenAsync(world);
        world.Issues[1] = () => GoneWorld.Issue(1, "open");
        if (!listed)
            world.NotListed.Add(1);

        var result = await world.SyncAsync();

        (result.Refused.Count, result.Skips.Count).ShouldBe((0, 0));
        (await world.RefusalAsync(1)).ShouldBe((null, null));
        (await world.CardsAsync()).ShouldBe([(1, CardStatus.Backlog, "open")]);
    }

    /// <summary>Reopened here and opened on GitHub before the first sync, and not listed: nothing to push, so nothing to refuse.</summary>
    [Test]
    public async Task An_unlisted_issue_that_is_open_already_is_not_opened_again()
    {
        await using var world = await GoneWorld.CreateAsync(1);
        await world.FinishCardAsync(1);
        world.Write = null;
        await world.SyncAsync();
        await world.ReopenCardAsync(1);
        world.Issues[1] = () => GoneWorld.Issue(1, "open");
        world.NotListed.Add(1);
        world.Write = () => Refusal(403);

        (await world.SyncAsync()).Refused.ShouldBeEmpty();

        (await world.RefusalAsync(1)).ShouldBe((null, null));
        (await world.CardsAsync()).ShouldBe([(1, CardStatus.Backlog, "open")]);
    }

    /// <summary>A refused close stands while the issue is open, listed or not.</summary>
    [Test]
    public async Task A_refused_close_of_an_issue_that_is_not_listed_stands()
    {
        await using var world = await GoneWorld.CreateAsync(1);
        await world.FinishCardAsync(1);
        world.Write = () => Refusal(403);
        await world.SyncAsync();
        var first = world.Now;
        world.NotListed.Add(1);

        (await world.SyncAsync()).Refused.ShouldHaveSingleItem();

        (await world.RefusalAsync(1)).ShouldBe((first, "no permission"));
    }

    /// <summary>Close refused, closed by hand, reopened here, and that refused too: another change, so another beginning.</summary>
    [Test]
    public async Task A_refusal_in_the_other_direction_has_its_own_time()
    {
        await using var world = await GoneWorld.CreateAsync(1);
        await world.FinishCardAsync(1);
        world.Write = () => Refusal(403);
        await world.SyncAsync();
        world.Issues[1] = () => GoneWorld.Issue(1, "closed");
        await world.ReopenCardAsync(1);

        await world.SyncAsync();

        (await world.CardsAsync()).ShouldBe([(1, CardStatus.Backlog, "closed")]);
        (await world.RefusalAsync(1)).ShouldBe((world.Now, "no permission"));
    }

    /// <summary>The issue was closed by a push, the card is reopened, and GitHub refuses to open the issue.</summary>
    private static async Task RefuseReopenAsync(GoneWorld world)
    {
        await world.FinishCardAsync(1);
        world.Write = null;
        await world.SyncAsync();
        await world.ReopenCardAsync(1);
        world.Write = () => Refusal(403);
        await world.SyncAsync();
        (await world.RefusalAsync(1)).Reason.ShouldBe("no permission");
    }

    /// <summary>The board fails at the second issue. What the first one was told is known all the same.</summary>
    [Test]
    public async Task A_refusal_outlives_a_run_that_fails_later()
    {
        await using var world = await GoneWorld.CreateAsync(1, 2);
        await world.FinishCardAsync(1);
        await world.FinishCardAsync(2);
        var writes = 0;
        world.Write = () => writes++ == 0 ? Refusal(403) : throw new TaskCanceledException("timeout");

        (await world.SyncAsync()).Error.ShouldNotBeNull();

        new[] { (await world.RefusalAsync(1)).Reason, (await world.RefusalAsync(2)).Reason }
            .ShouldBe(["no permission", null], ignoreOrder: true);
    }

    /// <summary>GitHub's answer can name something private. None of it reaches the link.</summary>
    private static HttpResponseMessage Refusal(int status, string body = """{"message":"Resource of secret-org is not accessible"}""") =>
        new((HttpStatusCode)status) { Content = new StringContent(body), ReasonPhrase = "secret-org says no" };

    private sealed partial class GoneWorld
    {
        public DateTime Now => clock.GetUtcNow().UtcDateTime;

        public async Task<(DateTime? At, string? Reason)> RefusalAsync(int number)
        {
            await using var db = Open();
            var issueRef = await db.ExternalIssueRefs.AsNoTracking().SingleAsync(r => r.ExternalKey == $"#{number}");
            return (issueRef.PushRefusedAt, issueRef.PushRefusal);
        }

        public async Task ReopenCardAsync(int number)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            await using var db = Open();
            var card = await db.Cards.SingleAsync(c => c.ExternalIssueRef!.ExternalKey == $"#{number}");
            card.BoardColumnId = (await db.BoardColumns.SingleAsync(c => c.CardStatus == CardStatus.Backlog)).Id;
            card.Status = CardStatus.Backlog;
            card.CompletedAt = null;
            AddEchoRevision(db, card, clock, CardRevisionKind.Reopen);
            await db.SaveChangesAsync();
        }
    }
}
