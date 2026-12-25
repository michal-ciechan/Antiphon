using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class DispatchBaseWarningIntentUnitTests
{
    [Test]
    public async Task C508_IntentCaptureBinding()
    {
        var store = new CaptureStore();
        var owner = new AgentTask { Id = Guid.NewGuid() };
        var stranger = Dispatch(Guid.NewGuid());
        var wrongKind = Dispatch(owner.Id);
        wrongKind.Type = AgentTaskEventType.Held;
        var service = CreateService(store, out var work);
        DispatchWarningDraft[] drafts = [new(DispatchBaseNotificationPayload.MismatchKey, "detail")];

        await Should.ThrowAsync<ValidationException>(
            () => service.CaptureAsync(owner, stranger, drafts, default));
        await Should.ThrowAsync<ValidationException>(
            () => service.CaptureAsync(owner, wrongKind, drafts, default));
        await work.SaveAsync(default);
        store.Saved.ShouldBeEmpty();

        var ids = await service.CaptureAsync(owner, Dispatch(owner.Id),
            [new("", "detail"), new("k", "  ")], default);
        await work.SaveAsync(default);
        ids.ShouldBeEmpty();
        store.Saved.ShouldBeEmpty();
    }

    [Test]
    public async Task C508_IntentAttemptIdentity()
    {
        var store = new CaptureStore();
        var task = new AgentTask { Id = Guid.NewGuid() };
        var first = Dispatch(task.Id);
        var service = CreateService(store, out var work);
        var a = new DispatchWarningDraft(DispatchBaseNotificationPayload.SiblingKey(Guid.NewGuid()), "sibling detail");
        var b = new DispatchWarningDraft(DispatchBaseNotificationPayload.MismatchKey, "mismatch detail");

        var original = await service.CaptureAsync(task, first, [a, b], default);
        // The current claim must see drafts staged before its save.
        (await service.CaptureAsync(task, first, [a], default)).ShouldBe([original[0]]);
        store.Saved.ShouldBeEmpty();
        await work.SaveAsync(default);
        var replay = await service.CaptureAsync(task, first, [b, a], default);
        await work.SaveAsync(default);
        replay.ShouldBe([original[1], original[0]]);
        store.Saved.Count.ShouldBe(2);

        var fresh = await service.CaptureAsync(task, Dispatch(task.Id), [a, b], default);
        await work.SaveAsync(default);
        fresh.ShouldNotContain(original[0]);
        fresh.ShouldNotContain(original[1]);
        store.Saved.Count.ShouldBe(4);
        store.Saved.Select(i => i.Id).Distinct().Count().ShouldBe(4);
        store.Saved.Select(i => i.NotificationId).Distinct().Count().ShouldBe(4);
    }

    private static AgentTaskEvent Dispatch(Guid owner) => new()
    {
        Id = Guid.NewGuid(), AgentTaskId = owner, Type = AgentTaskEventType.Dispatched,
        At = new DateTime(2026, 9, 14, 9, 0, 0, DateTimeKind.Utc),
    };

    private static DispatchBaseWarningIntentService CreateService(CaptureStore store, out InMemoryUnitOfWork work)
    {
        work = new InMemoryDatabase().OpenUnitOfWork();
        work.Participate(store.Flush, store.Discard);
        return new(store, work, new InMemoryRowLocks(work), TimeProvider.System);
    }

    // Capture uses tracked drafts and committed rows. Projection behavior stays in the PostgreSQL suite.
    private sealed class CaptureStore : IDispatchBaseWarningIntentStore
    {
        private readonly List<AgentTaskDispatchWarningIntent> _staged = [];
        public List<AgentTaskDispatchWarningIntent> Saved { get; } = [];

        public void Flush()
        {
            Saved.AddRange(_staged);
            _staged.Clear();
        }

        public void Discard() => _staged.Clear();

        public Task<AgentTaskDispatchWarningIntent?> FindCapturedAsync(Guid dispatchEventId, string warningKey, CancellationToken ct) =>
            Task.FromResult(_staged.Concat(Saved)
                .FirstOrDefault(i => i.DispatchEventId == dispatchEventId && i.WarningKey == warningKey));

        public void AddIntent(AgentTaskDispatchWarningIntent intent) => _staged.Add(intent);
        public Task<AgentTaskDispatchWarningIntent> ReloadAsync(Guid intentId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Guid?> FindDispatchOwnerAsync(Guid dispatchEventId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> WarningExistsAsync(Guid warningId, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> NotificationExistsAsync(Guid notificationId, CancellationToken ct) => throw new NotSupportedException();
        public void AddProjection(AgentTaskEvent warning, AgentTaskLandNotification notification) => throw new NotSupportedException();
    }
}
