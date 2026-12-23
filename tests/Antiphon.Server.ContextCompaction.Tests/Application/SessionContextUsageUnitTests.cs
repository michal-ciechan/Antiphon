using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0082 / CARD-0157 fullness loading and the Check probe's context diagnostic over an in-memory
/// <see cref="ISessionContextUsageStore"/> (CARD-1729 Phase 9). The calculation itself is SessionContextUsageTests;
/// Phase9SessionContextUsageStoreTests covers the transcript filters, the generation check and the row limit on PostgreSQL.
/// </summary>
[Category("Unit")]
public sealed class SessionContextUsageUnitTests
{
    private static readonly DateTime T0 = new(2026, 12, 6, 7, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Fullness_groups_the_store_rows_per_session_and_computes_each_with_its_own_kind_and_model()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var silent = Guid.NewGuid();
        var store = new Store();
        store.Rows.Add((a, Usage(1, 40_000)));
        store.Rows.Add((b, Usage(1, 90_000)));
        store.Rows.Add((a, Usage(2, 60_000)));
        var settings = new ContextWindowSettings();

        var usage = await SessionContextUsage.LoadFullnessAsync(store,
            [(a, "claude-opus-4-1", AgentKind.ClaudeCode), (b, "claude-opus-4-1", AgentKind.ClaudeCode), (a, "ignored", AgentKind.Grok),
                (silent, null, AgentKind.ClaudeCode)],
            settings, null, default);

        store.Asked.ShouldHaveSingleItem().ShouldBe([a, b, silent]);
        var contract = ProviderContractCatalog.For(AgentKind.ClaudeCode).ContextWindowUsage;
        var expectedA = SessionContextUsage.Compute([Usage(1, 40_000), Usage(2, 60_000)], "claude-opus-4-1", settings, null, contract);
        usage[a].ShouldBe((expectedA.Fullness, expectedA.State), "the first entry for a session supplies its kind and model");
        var expectedB = SessionContextUsage.Compute([Usage(1, 90_000)], "claude-opus-4-1", settings, null, contract);
        usage[b].ShouldBe((expectedB.Fullness, expectedB.State));
        usage[silent].State.ShouldBe(SessionContextUsage.Compute([], null, settings, null, contract).State);
    }

    [Test]
    public async Task No_sessions_read_nothing()
    {
        var store = new Store();

        (await SessionContextUsage.LoadFullnessAsync(store, [], new ContextWindowSettings(), null, default)).ShouldBeEmpty();

        store.Asked.ShouldBeEmpty();
    }

    [Test]
    public async Task The_diagnostic_is_unavailable_when_the_generation_is_gone_past_the_row_limit_or_the_read_fails()
    {
        var session = Session(SessionStatus.Running);
        var settings = new ContextWindowSettings();

        var gone = await SessionContextUsage.LoadDiagnosticAsync(new Store { Diagnostic = null }, session, settings, default);
        var tooMany = await SessionContextUsage.LoadDiagnosticAsync(new Store
        {
            Diagnostic = Enumerable.Range(0, SessionContextQueries.DiagnosticRowLimit + 1).Select(i => Usage(i, 1_000)).ToList(),
        }, session, settings, default);
        var failed = await SessionContextUsage.LoadDiagnosticAsync(new Store { Throw = true }, session, settings, default);

        foreach (var diagnostic in new[] { gone, tooMany, failed })
            diagnostic.ShouldBe(new SessionContextDiagnostic(AgentKind.ClaudeCode, UnavailableReason: "lookup unavailable"));
    }

    [Test]
    public async Task A_stopped_session_diagnostic_is_historical_and_passes_the_turn_sum_flag_for_its_provider()
    {
        var session = Session(SessionStatus.Stopped);
        var store = new Store { Diagnostic = [Usage(2, 50_000), Usage(1, 20_000)] };

        var diagnostic = await SessionContextUsage.LoadDiagnosticAsync(store, session, new ContextWindowSettings(), default);

        diagnostic.Historical.ShouldBeTrue();
        diagnostic.State.ShouldBe(ContextFullnessState.Known);
        diagnostic.UsageAt.ShouldBe(T0.AddMinutes(2));
        store.DiagnosticAsked.ShouldBe([(session, ProviderContractCatalog.For(AgentKind.ClaudeCode).ContextWindowUsage!.UsageAccounting
            == ProviderUsageAccounting.TurnSumInclusiveCache)]);
    }

    private static ContextDiagnosticSession Session(SessionStatus status) =>
        new(Guid.NewGuid(), AgentKind.ClaudeCode, "claude-opus-4-1", status, T0, null,
            status == SessionStatus.Stopped ? T0.AddHours(1) : null);

    private static TranscriptContextRow Usage(long sequence, int input) =>
        new(sequence, TranscriptKinds.AssistantText, null, input, 10, 0, 0, "claude-opus-4-1", ModelCalls: 1,
            Timestamp: T0.AddMinutes(sequence));

    private sealed class Store : ISessionContextUsageStore
    {
        public List<(Guid SessionId, TranscriptContextRow Row)> Rows { get; } = [];
        public List<List<Guid>> Asked { get; } = [];
        public List<TranscriptContextRow>? Diagnostic { get; init; }
        public bool Throw { get; init; }
        public List<(ContextDiagnosticSession, bool)> DiagnosticAsked { get; } = [];

        public Task<List<TranscriptContextRow>?> LoadDiagnosticRowsAsync(ContextDiagnosticSession session, bool usesTurnSums, CancellationToken ct)
        {
            DiagnosticAsked.Add((session, usesTurnSums));
            if (Throw)
                throw new InvalidOperationException("database unavailable");
            return Task.FromResult(Diagnostic?.ToList());
        }

        public Task<List<(Guid SessionId, TranscriptContextRow Row)>> LoadFullnessRowsAsync(List<Guid> sessionIds, CancellationToken ct)
        {
            Asked.Add([.. sessionIds]);
            return Task.FromResult(Rows.Where(r => sessionIds.Contains(r.SessionId)).ToList());
        }
    }
}
