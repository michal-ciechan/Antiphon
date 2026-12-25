using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="ChannelOutboundTerminalTranscript.CatchUpAsync"/> over an in-memory
/// <see cref="IChannelOutboundTerminalTranscriptStore"/> (CARD-1729 Phase 9): no session, or a session that is not
/// Stopped or Failed, is unknown after one session read; a terminal session without a runner client or session runtime
/// is unknown without reading stored rows. The runner-backed proof stays in the channel recovery classes on PostgreSQL;
/// Phase9ChannelOutboundTerminalTranscriptStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class ChannelOutboundTerminalTranscriptUnitTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task A_missing_session_is_unknown_after_one_read()
    {
        var store = new FakeStore();

        var proof = await ChannelOutboundTerminalTranscript.CatchUpAsync(store, Services(withRunner: true), Guid.NewGuid(), default);

        proof.ShouldBeNull();
        store.Calls.ShouldBe(["session"]);
    }

    [Test]
    [Arguments(SessionStatus.Running)]
    [Arguments(SessionStatus.Stopping)]
    [Arguments(SessionStatus.Created)]
    public async Task A_live_session_is_unknown_after_one_read(SessionStatus status)
    {
        var store = new FakeStore { Session = new AgentSession { Id = Guid.NewGuid(), Status = status, StartedAt = At } };

        var proof = await ChannelOutboundTerminalTranscript.CatchUpAsync(store, Services(withRunner: true), store.Session.Id, default);

        proof.ShouldBeNull();
        store.Calls.ShouldBe(["session"]);
    }

    [Test]
    [Arguments(SessionStatus.Stopped)]
    [Arguments(SessionStatus.Failed)]
    public async Task A_terminal_session_without_a_runner_or_runtime_reads_no_stored_rows(SessionStatus status)
    {
        var store = new FakeStore { Session = new AgentSession { Id = Guid.NewGuid(), Status = status, StartedAt = At } };

        (await ChannelOutboundTerminalTranscript.CatchUpAsync(store, Services(withRunner: false), store.Session.Id, default))
            .ShouldBeNull();
        (await ChannelOutboundTerminalTranscript.CatchUpAsync(store, Services(withRunner: true), store.Session.Id, default))
            .ShouldBeNull();

        store.Calls.ShouldBe(["session", "session"]);
    }

    private static IServiceProvider Services(bool withRunner)
    {
        var services = new ServiceCollection();
        if (withRunner)
        {
            services.AddSingleton<ISessionRunnerClient>(new FakeSessionRunnerClient());
        }
        return services.BuildServiceProvider();
    }

    private sealed class FakeStore : IChannelOutboundTerminalTranscriptStore
    {
        public AgentSession? Session { get; init; }
        public List<string> Calls { get; } = [];

        public Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct)
        {
            Calls.Add("session");
            return Task.FromResult(Session?.Id == sessionId ? Session : null);
        }

        public Task<List<TranscriptEntry>> ListStoredEntriesAsync(Guid sessionId, string[] uuids, long[] sequences,
            CancellationToken ct)
        {
            Calls.Add("stored");
            return Task.FromResult(new List<TranscriptEntry>());
        }

        public Task<bool> IsStillTerminalAsync(Guid sessionId, DateTime startedAt, CancellationToken ct)
        {
            Calls.Add("terminal");
            return Task.FromResult(false);
        }
    }
}
