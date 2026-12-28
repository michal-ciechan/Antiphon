using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0727 D-9 drain validation and mirroring over the in-memory <see cref="IRunnerStateStore"/> (CARD-1729 Phase 9).
/// Phase9RunnerStateStoreTests covers the database store; the phone-home drain routes stay on PostgreSQL.
/// </summary>
[Category("Unit")]
public sealed class RunnerStateServiceUnitTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task A_drain_saves_the_row_then_mirrors_it_and_keeps_the_first_drain_time()
    {
        var (service, store, directory, clock) = Build("server2");

        await service.DrainAsync("server2", "  rollout  ", " ", retireWhenIdle: true, default);
        clock.Advance(TimeSpan.FromMinutes(5));
        await service.DrainAsync("server2", "again", null, retireWhenIdle: false, default);

        var row = (await store.FindAsync("server2", default)).ShouldNotBeNull();
        row.Draining.ShouldBeTrue();
        row.DrainedAt.ShouldBe(Start, "a second drain keeps the first drain time");
        row.DrainReason.ShouldBe("again");
        row.RedirectTo.ShouldBeNull("a blank redirect is no redirect");
        row.RetireWhenIdle.ShouldBeFalse();
        row.UpdatedAt.ShouldBe(Start.AddMinutes(5));
        directory.Applied.Count.ShouldBe(2);
        directory.Applied[^1].ShouldBe(("server2", RunnerStateService.ToState(row)));
    }

    [Test]
    public async Task Clear_resets_every_drain_and_retire_field_and_records_the_task()
    {
        var (service, store, directory, _) = Build("server2");
        await store.SaveAsync(new SessionRunnerState
        {
            RunnerId = "server2", Draining = true, DrainedAt = Start, RedirectTo = "other", RetireWhenIdle = true,
            IdleObservedAt = Start, RetiredAt = Start, RetireReason = "idle",
        }, default);
        var task = Guid.NewGuid();

        await service.ClearAsync("server2", "back", task, default);

        var row = (await store.FindAsync("server2", default)).ShouldNotBeNull();
        (row.Draining, row.DrainedAt, row.RedirectTo, row.RetireWhenIdle, row.IdleObservedAt, row.RetiredAt, row.RetireReason)
            .ShouldBe((false, (DateTimeOffset?)null, (string?)null, false, (DateTimeOffset?)null, (DateTimeOffset?)null, (string?)null));
        row.DrainReason.ShouldBe("back");
        row.UpdatedByTaskId.ShouldBe(task);
        directory.Applied.ShouldHaveSingleItem().State.Draining.ShouldBeFalse();
    }

    [Test]
    public async Task Unknown_desktop_and_blank_runners_are_not_found_and_save_nothing()
    {
        var (service, store, directory, _) = Build("server2");

        await Should.ThrowAsync<NotFoundException>(() => service.DrainAsync("nope", "r", null, false, default));
        await Should.ThrowAsync<NotFoundException>(() => service.DrainAsync(PhoneHomeProtocol.LocalRunnerId, "r", null, false, default));
        await Should.ThrowAsync<NotFoundException>(() => service.ClearAsync(" ", "r", null, default));

        (await store.FindAsync("nope", default)).ShouldBeNull();
        directory.Applied.ShouldBeEmpty();
    }

    [Test]
    public async Task A_missing_or_overlong_reason_and_a_redirect_to_itself_are_refused()
    {
        var (service, store, directory, _) = Build("server2");

        await Should.ThrowAsync<BadRequestException>(() => service.DrainAsync("server2", "  ", null, false, default));
        await Should.ThrowAsync<BadRequestException>(() =>
            service.DrainAsync("server2", new string('x', RunnerStateService.MaxReasonLength + 1), null, false, default));
        var conflict = await Should.ThrowAsync<ConflictException>(() => service.DrainAsync("server2", "r", "server2", false, default));
        conflict.Code.ShouldBe(PhoneHomeProblemTypes.RedirectInvalid);

        (await store.FindAsync("server2", default)).ShouldBeNull();
        directory.Applied.ShouldBeEmpty();
    }

    private static (RunnerStateService Service, MemoryRunnerStateStore Store, Directory Directory, FakeTimeProvider Clock) Build(
        params string[] runners)
    {
        var store = new MemoryRunnerStateStore();
        var directory = new Directory(runners);
        var clock = new FakeTimeProvider(Start);
        var service = new RunnerStateService(store, directory, Options.Create(new PhoneHomeRunnerSettings()), clock);
        return (service, store, directory, clock);
    }

    private sealed class Directory(IReadOnlyList<string> runners) : IPhoneHomeRunnerDirectory
    {
        public List<(string RunnerId, RunnerState State)> Applied { get; } = [];
        public IReadOnlyList<string> KnownRunnerIds => runners;
        public DateTimeOffset CodexCliEvidenceNow => DateTimeOffset.UnixEpoch;
        public void ApplyState(string runnerId, RunnerState state) => Applied.Add((runnerId, state));

        public Task<RunnerDescriptor?> DescribeAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
        public int? DeclaredCapacity(string runnerId) => throw new NotSupportedException();
        public ISessionRunnerClient Local => throw new NotSupportedException();
        public ISessionRunnerClient Resolve(string? runnerId) => throw new NotSupportedException();
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
        public Guid? GetLiveStoreId(string? runnerId) => throw new NotSupportedException();
        public PhoneHomeRunnerStatusDto Status(string runnerId) => throw new NotSupportedException();
        public int? KnownLiveSessionCount(string runnerId) => throw new NotSupportedException();
        public IPhoneHomeRunnerClient? TryGetLiveClient(string runnerId) => throw new NotSupportedException();
    }
}
