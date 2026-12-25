using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="RemoteControlModalWatchService"/>'s candidate selection over an in-memory
/// <see cref="IRemoteControlModalWatchStore"/> (CARD-1729 Phase 9). The observe and dismiss paths stay in the
/// RemoteControlRecoveryHarness classes; Phase9RemoteControlModalWatchStoreTests covers the read.
/// </summary>
[Category("Unit")]
public sealed class RemoteControlModalWatchServiceUnitTests
{
    [Test]
    public async Task A_disabled_watch_reads_neither_the_runner_nor_the_store()
    {
        var runner = new FakeSessionRunnerClient { ListOverride = _ => throw new InvalidOperationException("not asked") };
        var store = new Store();

        (await Watch(store, runner, s => s.RcModalWatch.Enabled = false).TickAsync(default)).ShouldBe(0);
        (await Watch(store, runner, s => s.Enabled = false).TickAsync(default)).ShouldBe(0);
        store.Asked.ShouldBeEmpty();
    }

    [Test]
    public async Task An_unavailable_runner_skips_the_tick_without_a_read()
    {
        var store = new Store();
        var runner = new FakeSessionRunnerClient { ListOverride = _ => throw new HttpRequestException("down") };

        (await Watch(store, runner).TickAsync(default)).ShouldBe(0);
        store.Asked.ShouldBeEmpty();
    }

    [Test]
    public async Task The_store_is_asked_for_the_runner_sessions_and_a_kind_without_remote_control_is_skipped()
    {
        var listed = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var store = new Store
        {
            Sessions = { new AgentSession { Id = listed[0], AgentKind = (AgentKind)999, Status = SessionStatus.Running } },
        };
        var runner = new FakeSessionRunnerClient
        {
            ListOverride = _ => Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>(listed
                .Select(id => new SessionRunnerSessionDto(id, null, DateTime.UtcNow, "Running", null, default, 0)).ToList()),
        };

        (await Watch(store, runner).TickAsync(default)).ShouldBe(0);
        store.Asked.ShouldHaveSingleItem().OrderBy(id => id).ShouldBe(listed.OrderBy(id => id));
    }

    private static RemoteControlModalWatchService Watch(
        Store store, FakeSessionRunnerClient runner, Action<SupervisionSettings>? configure = null)
    {
        var settings = new SupervisionSettings();
        configure?.Invoke(settings);
        // Neither the recovery service nor the queue is reached by these cases.
        return new RemoteControlModalWatchService(store, runner, null!, null!, Options.Create(settings),
            NullLogger<RemoteControlModalWatchService>.Instance);
    }

    private sealed class Store : IRemoteControlModalWatchStore
    {
        public List<AgentSession> Sessions { get; } = [];
        public List<HashSet<Guid>> Asked { get; } = [];

        public Task<List<AgentSession>> ListLiveSessionsAsync(HashSet<Guid> runnerSessionIds, CancellationToken ct)
        {
            Asked.Add([.. runnerSessionIds]);
            return Task.FromResult(Sessions.Where(s => runnerSessionIds.Contains(s.Id)).ToList());
        }
    }
}
