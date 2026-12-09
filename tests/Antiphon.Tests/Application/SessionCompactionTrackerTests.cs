using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// Idle, cooldown, and fullness folded as rows are stored. Queue rows move the newest activity
/// and do not supply text or tokens. The reconstructed rows match <see cref="SessionContextUsage.Compute"/>
/// on the same non-queue transcript.
/// </summary>
[Category("Unit")]
public sealed class SessionCompactionTrackerTests
{
    private static readonly DateTime Now = new(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
    private static readonly ContextWindowSettings Window = new();

    [Test]
    public async Task A_queue_row_updates_activity_only_and_its_text_is_not_read()
    {
        var facts = new SessionCompactionFacts();
        var at = Now.AddHours(-3);
        SessionCompactionTracker.Apply(facts, Ingest(
            8, TranscriptKinds.QueueEnqueue, at, inputTokens: 9_999_999, text: () => throw new InvalidOperationException("queue text")));

        facts.NewestActivityAt.ShouldBe(at);
        facts.CoveredThroughSequence.ShouldBe(8);
        facts.CooldownSignalAt.ShouldBeNull();
        facts.AdditiveSequence.ShouldBeNull();
        facts.TurnSumSequence.ShouldBeNull();
        facts.SequenceInvalidatorSequence.ShouldBeNull();
    }

    [Test]
    public async Task A_compact_prompt_reads_text_and_records_the_cooldown_time()
    {
        var facts = new SessionCompactionFacts();
        var read = false;
        var at = Now.AddHours(-2);
        SessionCompactionTracker.Apply(facts, Ingest(
            4, TranscriptKinds.UserPrompt, at, text: () => { read = true; return "/compact Focus the summary"; }));

        read.ShouldBeTrue();
        facts.CooldownSignalAt.ShouldBe(at);
        facts.AdditiveSequence.ShouldBeNull();
    }

    [Test]
    public async Task Folded_facts_match_compute_for_each_stored_shape()
    {
        var claude = ProviderContractCatalog.For(AgentKind.ClaudeCode).ContextWindowUsage;
        var grok = ProviderContractCatalog.For(AgentKind.Grok).ContextWindowUsage;
        var cases = new (string Name, bool Grok, TranscriptContextRow[] Rows)[]
        {
            ("fullness below", false, [Usage(1, 10_000, Now.AddHours(-4)), End(2, Now.AddHours(-4)), Queue(3, Now.AddHours(-3))]),
            ("fullness at or above", false, [Usage(1, 120_000, Now.AddHours(-4)), End(2, Now.AddHours(-4)), Queue(3, Now.AddHours(-3))]),
            ("compact inside cooldown", false, [Usage(1, 120_000, Now.AddHours(-4)), Prompt(2, "/compact Focus the summary", Now.AddHours(-2))]),
            ("later clear", false, [Usage(1, 120_000, Now.AddHours(-4)), Prompt(2, "<command-name>/clear</command-name>", Now.AddHours(-3))]),
            ("later compact boundary", false, [Usage(1, 120_000, Now.AddHours(-4)), Boundary(2, "Context compacted (manual)", Now.AddHours(-3))]),
            ("grok later clear", true, [Usage(1, 300_000, Now.AddHours(-5), modelCalls: 1), Prompt(2, "<command-name>/clear</command-name>", Now.AddHours(-4))]),
            ("grok older replay does not replace the winner", true,
            [
                Usage(2, 300_000, Now.AddHours(-4), modelCalls: 1),
                Usage(1, 400_000, Now.AddHours(-6), modelCalls: 1),
            ]),
            ("additive highest sequence", false,
            [
                Usage(1, 100_000, Now.AddHours(-1), modelCalls: 1),
                Usage(3, 120_000, Now.AddHours(-5), modelCalls: 1),
            ]),
            ("turn-sum latest time", true,
            [
                Usage(1, 100_000, Now.AddHours(-1), modelCalls: 1),
                Usage(3, 120_000, Now.AddHours(-5), modelCalls: 1),
            ]),
        };

        foreach (var (name, useGrok, rows) in cases)
        {
            var facts = Fold(rows);
            var contract = useGrok ? grok : claude;
            var direct = SessionContextUsage.Compute(rows.Where(r => !SessionCompactionTracker.IsQueueKind(r.Kind)).ToList(), null, Window, NullLogger.Instance, contract);
            var via = SessionContextUsage.Compute(SessionCompactionTracker.ToContextRows(facts), null, Window, NullLogger.Instance, contract);
            via.State.ShouldBe(direct.State, name);
            via.Fullness.ShouldBe(direct.Fullness, name);
            if (rows.Any(r => SessionCompactionTracker.IsQueueKind(r.Kind)))
                facts.NewestActivityAt.ShouldBe(rows.Max(r => r.Timestamp), name);
        }
    }

    private static SessionCompactionFacts Fold(IEnumerable<TranscriptContextRow> rows)
    {
        var facts = new SessionCompactionFacts();
        foreach (var row in rows)
        {
            var queue = SessionCompactionTracker.IsQueueKind(row.Kind);
            SessionCompactionTracker.Apply(facts, Ingest(
                row.Sequence, row.Kind, row.Timestamp ?? Now, row.InputTokens, row.OutputTokens, row.CacheReadTokens,
                row.CacheCreationTokens, row.Model, row.IsApiError, row.ModelCalls,
                queue ? () => throw new InvalidOperationException("queue text") : () => row.Text));
        }
        return facts;
    }

    private static SessionCompactionTracker.Ingest Ingest(
        long sequence, string kind, DateTime at, int? inputTokens = null, int? outputTokens = null,
        int? cacheReadTokens = null, int? cacheCreationTokens = null, string? model = null, bool? isApiError = null,
        int? modelCalls = null, Func<string?>? text = null) =>
        new(sequence, kind, at, at, inputTokens, outputTokens, cacheReadTokens, cacheCreationTokens, model, isApiError, modelCalls, text);

    private static TranscriptContextRow Usage(long sequence, int tokens, DateTime at, int? modelCalls = null) =>
        new(sequence, TranscriptKinds.AssistantText, "usage", tokens, 0, 0, 0, "m", null, modelCalls, at);

    private static TranscriptContextRow End(long sequence, DateTime at) =>
        new(sequence, TranscriptKinds.TurnEnd, null, null, null, null, null, null, null, null, at);

    private static TranscriptContextRow Queue(long sequence, DateTime at) =>
        new(sequence, TranscriptKinds.QueueEnqueue, "queue secret", 9_999_999, 0, 0, 0, null, null, null, at);

    private static TranscriptContextRow Prompt(long sequence, string text, DateTime at) =>
        new(sequence, TranscriptKinds.UserPrompt, text, null, null, null, null, null, null, null, at);

    private static TranscriptContextRow Boundary(long sequence, string text, DateTime at) =>
        new(sequence, TranscriptKinds.CompactBoundary, text, null, null, null, null, null, null, null, at);
}
