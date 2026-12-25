using System.Data;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="RemoteSpillCourier"/>'s durable recovery over an in-memory <see cref="IRemoteSpillCourierStore"/>
/// (CARD-1729 Phase 9). The frozen Completion batches and the runner receipts stay in DurableRunnerSpillReceiptTests
/// and ChannelPromptCorrelationTests; Phase9RemoteSpillCourierStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class RemoteSpillCourierUnitTests
{
    [Test]
    public async Task A_short_or_unmatched_pointer_is_not_a_receipt_and_a_complete_user_prompt_is()
    {
        var store = new Store();
        var sessionId = Guid.NewGuid();
        const string typed = "Read .antiphon/inbox/0000-pointer-file.md in full before you do anything else.";
        (await RemoteSpillCourier.HasCompleteMatchingUserPromptAsync(store, sessionId, "hi", default)).ShouldBeFalse();
        store.Calls.ShouldBeEmpty();

        store.Prompts.Add("something else entirely, long enough to be compared");
        (await RemoteSpillCourier.HasCompleteMatchingUserPromptAsync(store, sessionId, typed, default)).ShouldBeFalse();
        store.Prompts.Add(typed);
        (await RemoteSpillCourier.HasCompleteMatchingUserPromptAsync(store, sessionId, typed, default)).ShouldBeTrue();
        store.Calls.ShouldBe([$"prompts:{sessionId}", $"prompts:{sessionId}"]);
    }

    [Test]
    public async Task A_head_without_a_frozen_note_is_not_frozen_and_a_note_without_members_is_incomplete()
    {
        var store = new Store();
        (await RemoteSpillCourier.TryComposeFrozenSpillAsync(store, new SessionQueuedMessage(), default))
            .Kind.ShouldBe(FrozenSpillCompose.NotFrozen);
        store.Calls.ShouldBeEmpty();

        var noteId = Guid.NewGuid();
        var head = new SessionQueuedMessage { Id = Guid.NewGuid(), SourceLandNotificationId = noteId };
        (await RemoteSpillCourier.TryComposeFrozenSpillAsync(store, head, default)).Kind.ShouldBe(FrozenSpillCompose.NotFrozen);
        store.Notes[noteId] = "{}";
        var incomplete = await RemoteSpillCourier.TryComposeFrozenSpillAsync(store, head, default);
        incomplete.Kind.ShouldBe(FrozenSpillCompose.Incomplete);
        incomplete.MemberIds.ShouldBeEmpty();
        store.Calls.ShouldBe([$"note:{noteId}", $"note:{noteId}"]);
    }

    [Test]
    public async Task Cancel_marks_the_other_members_and_the_head_and_saves_once()
    {
        var store = new Store();
        var work = new CountingWork();
        var head = new SessionQueuedMessage { Id = Guid.NewGuid(), Status = QueuedMessageStatus.Pending };
        var member = new SessionQueuedMessage { Id = Guid.NewGuid(), Status = QueuedMessageStatus.Pending };
        store.Messages.Add(member);

        await RemoteSpillCourier.CancelUndeliverableAsync(store, work, head, [head.Id, member.Id, member.Id], default);

        foreach (var row in new[] { head, member })
        {
            row.Status.ShouldBe(QueuedMessageStatus.Canceled);
            row.DeliveryVerdict.ShouldBe(DeliveryVerdict.SpillBodyMissing);
        }
        store.Calls.ShouldBe([$"messages:{member.Id}"]);
        work.Saves.ShouldBe(1);

        await RemoteSpillCourier.CancelUndeliverableAsync(store, work, head, [], default);
        store.Calls.Count.ShouldBe(1, "no other member means no read");
        work.Saves.ShouldBe(2);
    }

    [Test]
    public async Task FindDurable_reads_the_named_row_and_its_runner_cwd_from_the_courier_scope()
    {
        var store = new Store();
        var work = new CountingWork();
        var services = new ServiceCollection();
        services.AddScoped<IRemoteSpillCourierStore>(_ => store);
        services.AddScoped<IUnitOfWork>(_ => work);
        var courier = new RemoteSpillCourier(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
        var sessionId = Guid.NewGuid();
        var row = new SessionQueuedMessage { Id = Guid.NewGuid(), AgentSessionId = sessionId, RemoteSpillBody = "the body" };
        store.Messages.Add(row);
        var pointer = $"Read {TypedBodySpill.InboxRelativePath(row.Id.ToString("D"))} now.";

        (await courier.FindDurableAsync(sessionId, "no pointer here", default)).ShouldBeNull();
        store.Calls.ShouldBeEmpty();
        await Should.ThrowAsync<InvalidOperationException>(() => courier.FindDurableAsync(sessionId, pointer, default));

        store.RunnerCwd = "/srv/work";
        var staged = await courier.FindDurableAsync(sessionId, pointer, default);
        staged!.RunnerCwd.ShouldBe("/srv/work");
        staged.Spill.Body.ShouldBe("the body");
        staged.Spill.MessageId.ShouldBe(row.Id);
        (await courier.FindDurableAsync(Guid.NewGuid(), pointer, default)).ShouldBeNull("the row belongs to another session");
        work.Saves.ShouldBe(0);
    }

    private sealed class Store : IRemoteSpillCourierStore
    {
        public List<SessionQueuedMessage> Messages { get; } = [];
        public List<string> Prompts { get; } = [];
        public Dictionary<Guid, string?> Notes { get; } = [];
        public List<string> Calls { get; } = [];
        public string? RunnerCwd { get; set; }

        public Task<SessionQueuedMessage?> FindQueuedMessageAsync(Guid messageId, Guid sessionId, CancellationToken ct) =>
            Task.FromResult(Messages.SingleOrDefault(m => m.Id == messageId && m.AgentSessionId == sessionId));

        public Task<List<SessionQueuedMessage>> ListQueuedMessagesAsync(Guid[] messageIds, CancellationToken ct)
        {
            Calls.Add("messages:" + string.Join(",", messageIds));
            return Task.FromResult(Messages.Where(m => messageIds.Contains(m.Id)).ToList());
        }

        public Task<string?> ReadRunnerCwdAsync(Guid sessionId, CancellationToken ct) => Task.FromResult(RunnerCwd);

        public Task<List<string>> ListUserPromptTextsAsync(Guid sessionId, CancellationToken ct)
        {
            Calls.Add($"prompts:{sessionId}");
            return Task.FromResult(Prompts.ToList());
        }

        public Task<string?> ReadCompletionDeliveryJsonAsync(Guid? notificationId, CancellationToken ct)
        {
            Calls.Add($"note:{notificationId}");
            return Task.FromResult(notificationId is Guid id ? Notes.GetValueOrDefault(id) : null);
        }

        public Task<List<SpillMemberSource>> ListMemberSourcesAsync(IReadOnlyList<Guid> messageIds, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<List<SpillNoteDelivery>> ListCompletionDeliveriesAsync(List<Guid> notificationIds, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class CountingWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => false;
        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true) =>
            throw new NotSupportedException();
        public Task SaveAsync(CancellationToken ct)
        {
            Saves++;
            return Task.CompletedTask;
        }
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) => throw new NotSupportedException();
        public void Discard() => throw new NotSupportedException();
    }
}
