using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public partial class TrackerBidirectionalSyncTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_incomplete_list_does_not_create_a_second_issue_after_a_lost_link_save(bool pageLimit)
    {
        await using var world = await GoneWorld.CreateAsync();
        var cardId = await world.EnableExportAsync();
        await LoseCreatedIssueLinkAsync(world, cardId);

        world.RepeatNext = pageLimit;
        world.FailListPage = pageLimit ? 0 : 2;
        var incomplete = await world.SyncAsync();

        world.Issues.Keys.ShouldHaveSingleItem().ShouldBe(1, "the first POST succeeded even though its link was lost");
        incomplete.Error.ShouldBeNull();
        incomplete.Creates.ShouldBe(0);
        incomplete.Skips.ShouldHaveSingleItem().ShouldContain(pageLimit ? "limit" : "page 2: 502");
        (await world.LinkAsync(cardId)).ShouldBeNull();

        world.RepeatNext = false;
        world.FailListPage = 0;
        (await world.SyncAsync()).Error.ShouldBeNull();
        (await world.LinkAsync(cardId)).ShouldBe("acme/app#1");
        world.Issues.Keys.ShouldBe([1]);
    }

    [Test]
    [Arguments(1, 0, 2)]
    [Arguments(1, 1, 2)]
    [Arguments(2, 0, 2)]
    [Arguments(1, 0, 1)]
    public async Task An_incomplete_list_defers_a_fresh_export_until_the_next_run(
        int failedLists, int completeListsFirst, int failedPage)
    {
        await using var world = await GoneWorld.CreateAsync();
        var cardId = await world.EnableExportAsync();
        world.FailListPage = failedPage;
        world.FailListPageTimes = failedLists;
        world.CompleteListsBeforeFailure = completeListsFirst;

        var incomplete = await world.SyncAsync();

        incomplete.Error.ShouldBeNull();
        incomplete.Skips.ShouldHaveSingleItem().ShouldContain("GitHub issue creation skipped");
        world.Issues.ShouldBeEmpty();
        (await world.LinkAsync(cardId)).ShouldBeNull();

        world.FailListPage = 0;
        var complete = await world.SyncAsync();
        complete.Skips.ShouldBeEmpty();
        complete.Creates.ShouldBe(1);
        (await world.LinkAsync(cardId)).ShouldBe("acme/app#1");
    }

    [Test]
    public async Task A_durable_attempt_is_visible_before_post_and_the_closed_issue_is_recovered_by_marker()
    {
        await using var world = await GoneWorld.CreateAsync();
        var cardId = await world.EnableExportAsync();
        var attemptVisibleAtPost = false;
        world.OnCreate = async () => attemptVisibleAtPost = await world.CreationAttemptExistsAsync(cardId);
        await LoseCreatedIssueLinkAsync(world, cardId);
        attemptVisibleAtPost.ShouldBeTrue();
        world.CloseCreatedIssue();

        var recovered = await world.SyncAsync();

        recovered.Error.ShouldBeNull();
        recovered.Creates.ShouldBe(0);
        recovered.Skips.ShouldBeEmpty();
        (await world.LinkAsync(cardId)).ShouldBe("acme/app#1");
        world.Issues.Keys.ShouldBe([1]);
    }

    [Test]
    public async Task An_unconfirmed_create_is_reported_and_held_while_the_marker_cannot_be_found()
    {
        await using var world = await GoneWorld.CreateAsync();
        var cardId = await world.EnableExportAsync();
        world.LoseCreateResponse = true;
        var attempted = await world.SyncAsync();
        attempted.Skips.ShouldHaveSingleItem().ShouldContain("creation could not be confirmed");
        (await world.LinkAsync(cardId)).ShouldBeNull();
        world.NotListed.Add(1);

        var unseen = await world.SyncAsync();

        unseen.Error.ShouldBeNull();
        unseen.Skips.ShouldHaveSingleItem().ShouldContain("creation is unconfirmed");
        world.Issues.Keys.ShouldBe([1]);
        (await world.LinkAsync(cardId)).ShouldBeNull();

        world.Confirm = () => GoneWorld.Status(System.Net.HttpStatusCode.BadGateway);
        var failedLookup = await world.SyncAsync();
        failedLookup.Skips.ShouldHaveSingleItem().ShouldContain("recovery list failed");
        world.Issues.Keys.ShouldBe([1]);

        world.Confirm = null;
        world.NotListed.Clear();
        (await world.SyncAsync()).Skips.ShouldBeEmpty();
        (await world.LinkAsync(cardId)).ShouldBe("acme/app#1");
        world.Issues.Keys.ShouldBe([1]);
    }

    /// <summary>The claim outlives a refusal, an outage and a stop before the POST. It must not hold the card for ever.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_attempt_that_left_no_issue_is_tried_again_after_the_wait(bool longHistory)
    {
        await using var world = await GoneWorld.CreateAsync();
        var cardId = await world.EnableExportAsync();
        world.LongHistory = longHistory;
        world.Write = () => GoneWorld.Status(System.Net.HttpStatusCode.UnprocessableEntity);
        var refused = await world.SyncAsync();
        world.Write = null;

        var early = await world.SyncAsync();
        early.Skips.ShouldHaveSingleItem().ShouldContain("creation is unconfirmed");
        early.Creates.ShouldBe(0);
        world.Issues.ShouldBeEmpty();

        await world.SyncAsync();
        await world.SyncAsync();
        var late = await world.SyncAsync();

        late.Error.ShouldBeNull();
        late.Skips.ShouldBeEmpty();
        (await world.LinkAsync(cardId)).ShouldBe("acme/app#1");
        world.Issues.Keys.ShouldBe([1]);
        refused.Skips.ShouldHaveSingleItem().ShouldContain("422");
    }

    [Test]
    public async Task A_failed_attempt_save_sends_no_create_request()
    {
        await using var world = await GoneWorld.CreateAsync();
        var cardId = await world.EnableExportAsync();
        var stop = new ThrowOnceSaveInterceptor(when: context =>
            context.ChangeTracker.Entries<AuditRecord>().Any(e => e.State == EntityState.Added
                && e.Entity.Id == cardId && e.Entity.EventType == AuditEventType.TrackerIssueCreationAttempt));

        (await world.SyncAsync(stop)).Error.ShouldNotBeNull();

        world.Issues.ShouldBeEmpty();
        (await world.CreationAttemptExistsAsync(cardId)).ShouldBeFalse();
        (await world.SyncAsync()).Creates.ShouldBe(1);
        (await world.LinkAsync(cardId)).ShouldBe("acme/app#1");
    }

    private static async Task LoseCreatedIssueLinkAsync(GoneWorld world, Guid cardId)
    {
        var stop = new ThrowOnceSaveInterceptor(when: context =>
            context.ChangeTracker.Entries<ExternalIssueRef>().Any(e => e.State == EntityState.Added));
        var first = await world.SyncAsync(stop);
        first.Error.ShouldNotBeNull();
        world.Issues.Keys.ShouldBe([1]);
        (await world.LinkAsync(cardId)).ShouldBeNull();
    }

    private sealed partial class GoneWorld
    {
        private bool ExportEnabled { get; set; }
        private string _createdBody = "";
        public bool LoseCreateResponse { get; set; }
        /// <summary>The list of all issues never ends, so the reader stops at its page limit.</summary>
        public bool LongHistory { get; set; }
        public Func<Task>? OnCreate { get; set; }

        public async Task<Guid> EnableExportAsync()
        {
            Write = null;
            ExportEnabled = true;
            await using var db = Open();
            var board = await db.Boards.Include(b => b.Project).Include(b => b.Columns)
                .Include(b => b.WorkflowDefinitions).SingleAsync();
            var workflow = board.WorkflowDefinitions.Single();
            workflow.Content = workflow.Content.Replace("sync_out_create: false", "sync_out_create: true", StringComparison.Ordinal);
            var card = NewCard(new Graph(board.Project, board, board.Columns.Single(c => c.StateKey == "backlog"),
                board.Columns.Single(c => c.StateKey == "in_progress"), board.Columns.Single(c => c.StateKey == "done"), null!),
                Clock.GetUtcNow().UtcDateTime);
            db.Cards.Add(card);
            await db.SaveChangesAsync();
            return card.Id;
        }

        public async Task<string?> LinkAsync(Guid cardId)
        {
            await using var db = Open();
            return await db.ExternalIssueRefs.Where(r => r.CardId == cardId).Select(r => r.ExternalId).SingleOrDefaultAsync();
        }

        public async Task<bool> CreationAttemptExistsAsync(Guid cardId)
        {
            await using var db = Open();
            return await db.AuditRecords.AnyAsync(r => r.Id == cardId && r.EventType == AuditEventType.TrackerIssueCreationAttempt);
        }

        public void CloseCreatedIssue() => Issues[1] = () => Json(Payload(1, "closed", Repository, body: _createdBody));

        private async Task<HttpResponseMessage> CreateIssueAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (OnCreate is not null)
                await OnCreate();
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var number = Issues.Count + 1;
            var title = payload.RootElement.GetProperty("title").GetString();
            _createdBody = payload.RootElement.GetProperty("body").GetString()!;
            var created = Payload(number, "open", Repository, title, _createdBody);
            Issues.Add(number, () => Json(created));
            return LoseCreateResponse ? Status(System.Net.HttpStatusCode.BadGateway) : Json(created);
        }
    }
}
