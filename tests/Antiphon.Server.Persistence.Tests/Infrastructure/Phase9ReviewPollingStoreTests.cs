using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ReviewPollingStoreTests
{
    [Test]
    public async Task Joined_claim_writes_roll_back_together_and_only_pending_replies_can_take_an_attempt()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        await using var reader = new AppDbContext(options);
        var store = new ReviewPollingStore(db);
        var reads = new ReviewPollingStore(reader);
        var work = new EfUnitOfWork(db);
        var now = DateTime.UtcNow;
        const string repo = "github:42";
        const string comment = "comment-1";
        const string reply = "Queued.";

        await using (await work.BeginAsync(default))
        {
            (await store.TryClaimAsync(repo, comment, 1, now, default)).ShouldBeTrue();
            await using var joinedDb = new AppDbContext(options);
            var joined = new ReviewPollingStore(joinedDb);
            await joined.JoinClaimAsync(store, default);
            await joined.SetReplyAsync(repo, comment, reply, default);
            (await store.PendingAcknowledgementsAsync(repo, 1, 10, default)).Single().Reply.ShouldBe(reply);
            (await reads.PendingAcknowledgementsAsync(repo, 1, 10, default)).ShouldBeEmpty();
        }

        await using (var claim = await work.BeginAsync(default))
        {
            (await store.TryClaimAsync(repo, comment, 1, now, default)).ShouldBeTrue();
            (await store.TryClaimAsync(repo, comment, 1, now, default)).ShouldBeFalse();
            (await store.TryBeginAcknowledgementAsync(repo, comment, 1, default)).ShouldBeFalse();
            await store.SetReplyAsync(repo, comment, reply, default);
            await claim.CommitAsync(default);
        }

        await using (var ack = await work.BeginAsync(default))
        {
            (await store.TryBeginAcknowledgementAsync(repo, comment, 1, default)).ShouldBeTrue();
            (await store.AcknowledgementAttemptsAsync(repo, comment, default)).ShouldBe(1);
            (await store.TryBeginAcknowledgementAsync(repo, comment, 1, default)).ShouldBeFalse();
            await store.MarkAcknowledgedAsync(repo, comment, now, onlyPending: false, default);
            await ack.CommitAsync(default);
        }

        await store.MarkAcknowledgedAsync(repo, comment, now.AddMinutes(1), onlyPending: true, default);
        (await reads.PendingAcknowledgementsAsync(repo, 2, 10, default)).ShouldBeEmpty();
        (await reads.TryBeginAcknowledgementAsync(repo, comment, 2, default)).ShouldBeFalse();
    }
}
