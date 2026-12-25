using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="DelegationCapabilityService"/> over an in-memory <see cref="IDelegationCapabilityStore"/> and a recording
/// <see cref="IUnitOfWork"/> (CARD-1729 Phase 9): invalid names, roots and root counts are refused before any read or
/// add (moved from DelegationCapabilityTests, where it ran on PostgreSQL); a taken name or a missing board is refused
/// before any add; an issue adds the row and its Issued event and saves once; a failed save is a capability conflict
/// only for the store's save failures; a revoked capability is not rotated and is revoked only once.
/// DelegationCapabilityTests keeps the bearer and create cases on PostgreSQL; Phase9DelegationCapabilityStoreTests
/// covers the queries.
/// </summary>
[Category("Unit")]
public sealed class DelegationCapabilityServiceUnitTests
{
    [Test]
    public async Task issue_validation_rejects_name_filesystem_root_and_root_count()
    {
        var store = new FakeStore();
        var work = new RecordingWork();
        var caps = Service(store, work);
        var first = Directory.CreateTempSubdirectory("cap-first").FullName;
        try
        {
            await Should.ThrowAsync<ValidationException>(
                () => caps.IssueAsync(new IssueDelegationCapabilityRequest("bad name", [first]), CancellationToken.None));
            await Should.ThrowAsync<ValidationException>(
                () => caps.IssueAsync(new IssueDelegationCapabilityRequest("root-cap", [@"C:\"]), CancellationToken.None));
            await Should.ThrowAsync<ValidationException>(
                () => caps.IssueAsync(new IssueDelegationCapabilityRequest("zero", []), CancellationToken.None));

            var nine = Enumerable.Range(0, 9)
                .Select(_ => Directory.CreateTempSubdirectory("cap-nine").FullName)
                .ToArray();
            try
            {
                await Should.ThrowAsync<ValidationException>(
                    () => caps.IssueAsync(new IssueDelegationCapabilityRequest("nine", nine), CancellationToken.None));
            }
            finally
            {
                foreach (var dir in nine)
                {
                    try { Directory.Delete(dir, true); } catch (IOException) { }
                }
            }

            await Should.ThrowAsync<ValidationException>(
                () => caps.IssueAsync(
                    new IssueDelegationCapabilityRequest("missing", [Path.Combine(first, "no-such-dir")]),
                    CancellationToken.None));
        }
        finally
        {
            try { Directory.Delete(first, true); } catch (IOException) { }
        }

        store.Calls.ShouldBeEmpty();
        store.Capabilities.ShouldBeEmpty();
        work.Saves.ShouldBe(0);
    }

    [Test]
    public async Task A_taken_name_or_a_missing_board_is_refused_before_any_add()
    {
        var root = Directory.CreateTempSubdirectory("cap-root").FullName;
        try
        {
            var board = Guid.NewGuid();
            var store = new FakeStore { Boards = [], TakenNames = ["taken"] };
            var work = new RecordingWork();
            var caps = Service(store, work);

            await Should.ThrowAsync<ValidationException>(() => caps.IssueAsync(
                new IssueDelegationCapabilityRequest("cap", [root], board), CancellationToken.None));
            store.Calls.ShouldBe(["board:" + board]);

            store.Calls.Clear();
            var conflict = await Should.ThrowAsync<ConflictException>(() => caps.IssueAsync(
                new IssueDelegationCapabilityRequest("taken", [root]), CancellationToken.None));
            conflict.Code.ShouldBe("capability_name_conflict");
            store.Calls.ShouldBe(["taken:taken"]);
            store.Capabilities.ShouldBeEmpty();
            work.Saves.ShouldBe(0);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public async Task An_issue_adds_the_row_and_its_event_and_saves_once()
    {
        var root = Directory.CreateTempSubdirectory("cap-root").FullName;
        try
        {
            var project = Guid.NewGuid();
            var store = new FakeStore { Projects = [project] };
            var work = new RecordingWork();

            var issued = await Service(store, work).IssueAsync(
                new IssueDelegationCapabilityRequest(" cap-one ", [root], null, project), CancellationToken.None);

            store.Calls.ShouldBe(["project:" + project, "taken:cap-one", "add", "event:Issued"]);
            var row = store.Capabilities.ShouldHaveSingleItem();
            (row.Id, row.Name, row.ProjectId, row.TokenHash).ShouldBe((issued.Id, "cap-one", (Guid?)project, AgentTaskService.HashToken(issued.Token)));
            store.Events.ShouldHaveSingleItem().Detail.ShouldContain("name=cap-one");
            work.Saves.ShouldBe(1);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public async Task A_failed_save_is_a_conflict_only_for_the_stores_save_failures()
    {
        var row = Capability();
        var store = new FakeStore { Tracked = row };
        var caps = Service(store, new RecordingWork { Failure = new SaveFailure() });

        (await Should.ThrowAsync<ConflictException>(() => caps.RevokeAsync(row.Id, CancellationToken.None)))
            .Code.ShouldBe("capability_conflict");

        row.RevokedAt = null;
        var other = Service(store, new RecordingWork { Failure = new InvalidOperationException("boom") });
        await Should.ThrowAsync<InvalidOperationException>(() => other.RevokeAsync(row.Id, CancellationToken.None));
    }

    [Test]
    public async Task A_revoked_capability_is_not_rotated_and_is_revoked_once()
    {
        var row = Capability();
        row.RevokedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var store = new FakeStore { Tracked = row };
        var work = new RecordingWork();
        var caps = Service(store, work);

        (await Should.ThrowAsync<ConflictException>(() => caps.RotateAsync(row.Id, CancellationToken.None)))
            .Code.ShouldBe("capability_revoked");
        (await caps.RevokeAsync(row.Id, CancellationToken.None)).RevokedAt.ShouldBe(row.RevokedAt);
        var missing = Guid.NewGuid();
        await Should.ThrowAsync<NotFoundException>(() => caps.RevokeAsync(missing, CancellationToken.None));

        store.Events.ShouldBeEmpty();
        work.Saves.ShouldBe(0);
        store.Calls.ShouldBe(["tracked:" + row.Id, "tracked:" + row.Id, "tracked:" + missing]);
    }

    [Test]
    public async Task A_revoke_that_loses_the_race_appends_no_event()
    {
        // CARD-2315 V-11: the row loaded active, but a concurrent revoke committed first, so the conditional update
        // changed nothing. The loser appends no event, saves nothing and answers with the winner's RevokedAt.
        var row = Capability();
        var winnersRevokedAt = new DateTime(2026, 12, 18, 23, 59, 0, DateTimeKind.Utc);
        var readBack = Capability();
        readBack.Id = row.Id;
        readBack.RevokedAt = winnersRevokedAt;
        var store = new FakeStore { Tracked = row, Untracked = readBack, RevokeWins = false };
        var work = new RecordingWork();

        var dto = await Service(store, work).RevokeAsync(row.Id, CancellationToken.None);

        store.Events.ShouldBeEmpty();
        work.Saves.ShouldBe(0);
        dto.RevokedAt.ShouldBe(winnersRevokedAt);
        store.Calls.ShouldBe(["tracked:" + row.Id, "try-revoke:" + row.Id, "find:" + row.Id]);
    }

    private static DelegationCapability Capability() => new()
    {
        Id = Guid.NewGuid(), Name = "cap", TokenHash = "hash", RootsJson = "[]",
        CreatedAt = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc),
    };

    private static DelegationCapabilityService Service(FakeStore store, RecordingWork work) =>
        new(store, work, TimeProvider.System, NullLogger<DelegationCapabilityService>.Instance);

    private sealed class SaveFailure : Exception;

    private sealed class FakeStore : IDelegationCapabilityStore
    {
        public HashSet<Guid> Boards { get; init; } = [];
        public HashSet<Guid> Projects { get; init; } = [];
        public HashSet<string> TakenNames { get; init; } = [];
        public DelegationCapability? Tracked { get; init; }
        public DelegationCapability? Untracked { get; init; }
        public bool RevokeWins { get; init; } = true;
        public List<DelegationCapability> Capabilities { get; } = [];
        public List<DelegationCapabilityEvent> Events { get; } = [];
        public List<string> Calls { get; } = [];

        public Task<bool> IsNameTakenAsync(string name, CancellationToken ct)
        {
            Calls.Add("taken:" + name);
            return Task.FromResult(TakenNames.Contains(name));
        }

        public Task<bool> BoardExistsAsync(Guid boardId, CancellationToken ct)
        {
            Calls.Add("board:" + boardId);
            return Task.FromResult(Boards.Contains(boardId));
        }

        public Task<bool> ProjectExistsAsync(Guid projectId, CancellationToken ct)
        {
            Calls.Add("project:" + projectId);
            return Task.FromResult(Projects.Contains(projectId));
        }

        public void AddCapability(DelegationCapability capability)
        {
            Calls.Add("add");
            Capabilities.Add(capability);
        }

        public void AddEvent(DelegationCapabilityEvent capabilityEvent)
        {
            Calls.Add("event:" + capabilityEvent.Type);
            Events.Add(capabilityEvent);
        }

        public Task<DelegationCapability?> FindTrackedAsync(Guid id, CancellationToken ct)
        {
            Calls.Add("tracked:" + id);
            return Task.FromResult(Tracked?.Id == id ? Tracked : null);
        }

        public Task<DelegationCapability?> FindAsync(Guid id, CancellationToken ct)
        {
            Calls.Add("find:" + id);
            var row = Untracked ?? Tracked;
            return Task.FromResult(row?.Id == id ? row : null);
        }

        public Task<bool> TryRevokeAsync(Guid id, DateTime now, CancellationToken ct)
        {
            Calls.Add("try-revoke:" + id);
            return Task.FromResult(RevokeWins && Tracked?.Id == id && Tracked.RevokedAt is null);
        }

        public Task<List<DelegationCapability>> ListAsync(CancellationToken ct)
        {
            Calls.Add("list");
            return Task.FromResult(Capabilities.ToList());
        }

        public bool IsSaveFailure(Exception exception) => exception is SaveFailure;
    }

    private sealed class RecordingWork : IUnitOfWork
    {
        public Exception? Failure { get; init; }
        public int Saves { get; private set; }
        public bool InTransaction => false;
        public int Commits { get; private set; }
        public Task<ITransactionScope> BeginAsync(CancellationToken ct, System.Data.IsolationLevel? isolation = null,
            bool joinExisting = true) => Task.FromResult<ITransactionScope>(new Scope(this));
        public Task SaveAsync(CancellationToken ct)
        {
            if (Failure is not null) throw Failure;
            Saves++;
            return Task.CompletedTask;
        }
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new NotSupportedException();
        public void Discard() => throw new NotSupportedException();

        private sealed class Scope(RecordingWork work) : ITransactionScope
        {
            public bool Owned => true;
            public Task CommitAsync(CancellationToken ct)
            {
                work.Commits++;
                return Task.CompletedTask;
            }
            public Task RollbackAsync(CancellationToken ct) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
