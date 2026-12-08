using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="BootPromptDeliveryHistory"/> over an in-memory <see cref="IBootPromptDeliveryHistoryStore"/> (CARD-1729
/// Phase 9): a dispatch brief's attempt and composer failure are added with the row's prefix and a discard removes the
/// unwritten attempt by that prefix; a row that is not a dispatch brief touches nothing; the description counts the
/// history read from the queue time with the row's prefix. Phase9BootPromptDeliveryHistoryStoreTests covers the store on
/// PostgreSQL.
/// </summary>
[Category("Unit")]
public sealed class BootPromptDeliveryHistoryUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 14, 0, 0, DateTimeKind.Utc);

    [Test]
    public void A_dispatch_brief_adds_and_discards_by_its_prefix_and_another_row_touches_nothing()
    {
        var store = new FakeStore();
        var brief = Brief();
        var prefix = $"boot-prompt queue={brief.Id:D} ";

        BootPromptDeliveryHistory.RecordAttempt(store, brief, Now);
        BootPromptDeliveryHistory.DiscardUnwrittenAttempt(store, brief);
        BootPromptDeliveryHistory.RecordComposerFailure(store, brief, Now, refunded: true);

        store.Added.Select(a => (a.EventType, a.CreatedAt, a.Summary)).ShouldBe([
            (AuditEventType.BootPromptDelivery, Now, prefix + "delivery attempt started"),
            (AuditEventType.BootPromptDelivery, Now, prefix + BootPromptDeliveryHistory.MissingComposerEvidence + ", attempt refunded")]);
        store.Removed.ShouldBe([prefix + "delivery attempt started"]);

        var other = Brief();
        other.Origin = QueuedMessageOrigin.Ui;
        var untouched = new FakeStore();
        BootPromptDeliveryHistory.RecordAttempt(untouched, other, Now);
        BootPromptDeliveryHistory.DiscardUnwrittenAttempt(untouched, other);
        BootPromptDeliveryHistory.RecordComposerFailure(untouched, other, Now, refunded: false);
        untouched.Added.ShouldBeEmpty();
        untouched.Removed.ShouldBeEmpty();
    }

    [Test]
    public async Task Describe_counts_the_history_read_with_the_row_prefix_from_the_queue_time()
    {
        var rowId = Guid.NewGuid();
        var prefix = $"boot-prompt queue={rowId:D} ";
        var store = new FakeStore
        {
            History =
            [
                new(Now, prefix + "delivery attempt started"),
                new(Now.AddMinutes(1), prefix + "delivery attempt started after earlier attempt evidence"),
                new(Now.AddMinutes(2), prefix + BootPromptDeliveryHistory.MissingComposerEvidence + ", attempt refunded"),
            ],
        };

        var detail = await BootPromptDeliveryHistory.DescribeAsync(store, rowId, Now.AddMinutes(-5), 1, null, null, default);

        detail.ShouldBe($"attempted 2 times, first attempt at {Now:O}, and the last composer-evidence failure reported that "
            + $"{BootPromptDeliveryHistory.MissingComposerEvidence}, with 1 attempt refunded");
        store.HistoryReads.ShouldBe([(prefix, Now.AddMinutes(-5))]);
        (await BootPromptDeliveryHistory.DescribeAsync(new FakeStore(), rowId, Now, 0, null, null, default)).ShouldBeNull();
    }

    private static SessionQueuedMessage Brief()
    {
        var taskId = Guid.NewGuid();
        return new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), Origin = QueuedMessageOrigin.Delegation, ExecutionTaskId = taskId,
            Body = "Do the work. " + DelegationReportFormatter.TaskMarker(taskId),
        };
    }

    private sealed class FakeStore : IBootPromptDeliveryHistoryStore
    {
        public List<BootPromptHistoryEntry> History { get; init; } = [];
        public List<AuditRecord> Added { get; } = [];
        public List<string> Removed { get; } = [];
        public List<(string Prefix, DateTime Since)> HistoryReads { get; } = [];

        public void AddAudit(AuditRecord record) => Added.Add(record);

        public void RemoveLocalAudit(string summaryPrefix) => Removed.Add(summaryPrefix);

        public Task<List<BootPromptHistoryEntry>> ListHistoryAsync(string summaryPrefix, DateTime since, CancellationToken ct)
        {
            HistoryReads.Add((summaryPrefix, since));
            return Task.FromResult(History.ToList());
        }
    }
}
