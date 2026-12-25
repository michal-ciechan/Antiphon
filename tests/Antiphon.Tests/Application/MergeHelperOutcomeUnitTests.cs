using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="MergeHelperOutcome"/> over an in-memory <see cref="IMergeHelperOutcomeStore"/> (CARD-1729 Phase 9): which
/// helpers are considered, the owner and request reads, and the staged warning, conflict event and conflict note.
/// AgentTaskLandRequestTests keeps the real-land case on PostgreSQL; Phase9MergeHelperOutcomeStoreTests covers the reads.
/// </summary>
[Category("Unit")]
public sealed class MergeHelperOutcomeUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    [Arguments(AgentTaskRole.Code, AgentTaskStatus.Failed, true)]
    [Arguments(AgentTaskRole.Merge, AgentTaskStatus.Succeeded, true)]
    [Arguments(AgentTaskRole.Merge, AgentTaskStatus.Failed, false)]
    public async Task Only_a_failed_or_canceled_merge_helper_with_a_parent_reads_anything(AgentTaskRole role,
        AgentTaskStatus status, bool hasParent)
    {
        var store = new FakeStore();
        var helper = Helper(hasParent ? Guid.NewGuid() : null, role, status);

        await MergeHelperOutcome.RecordUnresolvedAsync(store, helper, Now, default);

        store.Reads.ShouldBeEmpty();
        store.Staged.ShouldBeEmpty();
    }

    [Test]
    public async Task No_blocked_owner_or_no_unresolved_request_stages_nothing()
    {
        var parent = Guid.NewGuid();
        var store = new FakeStore();
        await MergeHelperOutcome.RecordUnresolvedAsync(store, Helper(parent), Now, default);
        store.Reads.ShouldBe([$"owner:{parent}"]);

        var requestId = Guid.NewGuid();
        store = new FakeStore { Owner = new AgentTask { Id = parent, CurrentLandRequestId = requestId } };
        await MergeHelperOutcome.RecordUnresolvedAsync(store, Helper(parent, status: AgentTaskStatus.Canceled), Now, default);
        store.Reads.ShouldBe([$"owner:{parent}", $"request:{requestId}"]);
        store.Staged.ShouldBeEmpty();
    }

    [Test]
    public async Task An_unresolved_land_stages_a_warning_a_conflict_and_its_note()
    {
        var parent = Guid.NewGuid();
        var request = new AgentTaskLandRequest { Id = Guid.NewGuid(), TaskId = parent, State = LandRequestState.NeedsResolution, IsPending = true };
        var store = new FakeStore { Owner = new AgentTask { Id = parent, CurrentLandRequestId = request.Id }, Request = request };
        var helper = Helper(parent);

        await MergeHelperOutcome.RecordUnresolvedAsync(store, helper, Now, default);

        var events = store.Staged.OfType<AgentTaskEvent>().ToList();
        events.Select(e => e.Type).ShouldBe([AgentTaskEventType.Warning, AgentTaskEventType.Conflicted]);
        events.ShouldAllBe(e => e.AgentTaskId == parent && e.At == Now);
        events[0].Detail.ShouldBe(events[1].Detail);
        events[0].Detail!.ShouldContain($"land request {request.Id:N} stays NeedsResolution");
        events[0].LandRequestId.ShouldBeNull();
        events[1].LandRequestId.ShouldBe(request.Id);
        var note = store.Staged.OfType<AgentTaskLandNotification>().ShouldHaveSingleItem();
        note.Kind.ShouldBe(LandNotificationKind.Conflict);
        note.RequestId.ShouldBe(request.Id);
        note.SourceEventId.ShouldBe(events[1].Id);
        store.Staged.Count.ShouldBe(3);
    }

    private static AgentTask Helper(Guid? parent, AgentTaskRole role = AgentTaskRole.Merge,
        AgentTaskStatus status = AgentTaskStatus.Failed) =>
        new() { Id = Guid.NewGuid(), ParentTaskId = parent, Role = role, Status = status };

    private sealed class FakeStore : IMergeHelperOutcomeStore
    {
        public AgentTask? Owner { get; init; }
        public AgentTaskLandRequest? Request { get; init; }
        public List<string> Reads { get; } = [];
        public List<object> Staged { get; } = [];

        public Task<AgentTask?> FindBlockedOwnerAsync(Guid ownerId, CancellationToken ct)
        {
            Reads.Add($"owner:{ownerId}");
            return Task.FromResult(Owner);
        }

        public Task<AgentTaskLandRequest?> FindUnresolvedRequestAsync(Guid requestId, CancellationToken ct)
        {
            Reads.Add($"request:{requestId}");
            return Task.FromResult(Request);
        }

        public void AddEvent(AgentTaskEvent taskEvent) => Staged.Add(taskEvent);

        public void AddLandNotification(AgentTaskLandNotification note) => Staged.Add(note);
    }
}
