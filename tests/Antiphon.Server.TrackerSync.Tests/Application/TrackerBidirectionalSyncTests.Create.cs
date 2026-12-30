using System.Text.Json;
using Antiphon.Server.Domain.Entities;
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
        incomplete.Skips.ShouldHaveSingleItem().ShouldContain(pageLimit ? "limit" : "page 2: 502");
        (await world.LinkAsync(cardId)).ShouldBeNull();

        world.RepeatNext = false;
        world.FailListPage = 0;
        (await world.SyncAsync()).Error.ShouldBeNull();
        (await world.LinkAsync(cardId)).ShouldBe("acme/app#1");
        world.Issues.Keys.ShouldBe([1]);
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
        public async Task<Guid> EnableExportAsync()
        {
            Write = null;
            await using var db = Open();
            var board = await db.Boards.Include(b => b.Columns).Include(b => b.WorkflowDefinitions).SingleAsync();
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

        private async Task<HttpResponseMessage> CreateIssueAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var number = Issues.Count + 1;
            var title = payload.RootElement.GetProperty("title").GetString();
            var body = payload.RootElement.GetProperty("body").GetString()!;
            var created = Payload(number, "open", Repository, title, body);
            Issues.Add(number, () => Json(created));
            return Json(created);
        }
    }
}
