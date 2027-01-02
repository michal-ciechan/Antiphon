using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0135: <see cref="TranscriptPromptSpan"/> counts <c>QueuedUserPrompt</c> alongside
/// <c>UserPrompt</c>. The cases below pin the bound, the sequence order (the S2.4 trap does not
/// transfer), the housekeeping filter, and <see cref="TranscriptPromptSpan.PromptRow.Kind"/>.
/// Settlement and the delivery watchdog share this type; they cannot disagree.
/// </summary>
[Category("Unit")]
public sealed class TranscriptPromptSpanUnitTests : ITranscriptPromptSpanStore
{
    private static readonly DateTime DispatchTime = new(2026, 8, 21, 17, 50, 0, DateTimeKind.Utc);
    private readonly InMemoryUnitOfWork _work = new InMemoryDatabase().OpenUnitOfWork();
    private readonly List<StoredTranscriptPrompt> _rows = [];
    private readonly List<string> _asked = [];
    private readonly List<Guid> _rulesIds = [];
    private AgentKind _kind = AgentKind.ClaudeCode;

    private const string Wrapper =
        "<command-name>/compact</command-name>\n            <command-message>compact</command-message>\n"
        + "            <command-args>Keep only what serves the new task.</command-args>";

    [Test]
    public async Task a_queued_row_after_dispatch_is_a_turn_prompt()
    {
        var sessionId = Guid.NewGuid();
        var dispatchedAt = DispatchTime;
        SeedEntry(TranscriptKinds.QueuedUserPrompt, "the drained brief",
            sequence: 1, timestamp: dispatchedAt.AddMinutes(1));

        var span = await TranscriptPromptSpan.LoadAsync(this, _work, sessionId, dispatchedAt, CancellationToken.None);
        var queued = span.TurnPrompts.ShouldHaveSingleItem();
        queued.Text.ShouldBe("the drained brief");
        queued.Kind.ShouldBe(TranscriptKinds.QueuedUserPrompt);
        (await TranscriptPromptSpan.HasTurnPromptSinceAsync(this, _work, sessionId, dispatchedAt, CancellationToken.None))
            .ShouldBeTrue();
    }

    [Test]
    public async Task a_queued_row_enqueued_before_dispatch_is_excluded_even_with_a_later_sequence()
    {
        // D2: the bound is the enqueue clock. A body typed before this task existed cannot be
        // its brief, however late it drains (and however high its sequence).
        var sessionId = Guid.NewGuid();
        var dispatchedAt = DispatchTime;
        SeedEntry(TranscriptKinds.UserPrompt, "inherited history",
            sequence: 1, timestamp: dispatchedAt.AddMinutes(-20));
        SeedEntry(TranscriptKinds.QueuedUserPrompt, "queued before this dispatch",
            sequence: 2, timestamp: dispatchedAt.AddMinutes(-1));

        var span = await TranscriptPromptSpan.LoadAsync(this, _work, sessionId, dispatchedAt, CancellationToken.None);
        span.TurnPrompts.ShouldBeEmpty();
    }

    [Test]
    public async Task a_queued_row_with_a_null_timestamp_is_kept()
    {
        var sessionId = Guid.NewGuid();
        var dispatchedAt = DispatchTime;
        SeedEntry(TranscriptKinds.QueuedUserPrompt, "untimestamped queued brief",
            sequence: 1, timestamp: null);

        var span = await TranscriptPromptSpan.LoadAsync(this, _work, sessionId, dispatchedAt, CancellationToken.None);
        span.TurnPrompts.ShouldHaveSingleItem().Kind.ShouldBe(TranscriptKinds.QueuedUserPrompt);
    }

    [Test]
    public async Task the_s24_timestamp_skew_does_not_reorder_the_span()
    {
        // Verbatim from tests/Antiphon.Tests/Agents/Fixtures/queued-command.jsonl: a queued
        // attachment stamped 17:58:06.291Z sits at a higher sequence than a typed user record
        // stamped 17:58:37.774Z. CARD-0132 S2.4's trap is ranking those two against each other
        // by timestamp; this type orders by Sequence, so the typed row stays first. Goes red
        // the day someone adds a timestamp-based ordering here.
        var dispatchedAt = new DateTime(2026, 8, 21, 17, 50, 0, DateTimeKind.Utc);
        var sessionId = Guid.NewGuid();
        SeedEntry(TranscriptKinds.UserPrompt, "tool_result that arrived first in file order",
            sequence: 1, timestamp: new DateTime(2026, 8, 21, 17, 58, 37, 774, DateTimeKind.Utc));
        SeedEntry(TranscriptKinds.QueuedUserPrompt,
            "The complete completion note that Claude queued while it was busy.",
            sequence: 2, timestamp: new DateTime(2026, 8, 21, 17, 58, 6, 291, DateTimeKind.Utc));

        var span = await TranscriptPromptSpan.LoadAsync(this, _work, sessionId, dispatchedAt, CancellationToken.None);
        span.TurnPrompts.Count.ShouldBe(2);
        span.TurnPrompts[0].Kind.ShouldBe(TranscriptKinds.UserPrompt);
        span.TurnPrompts[0].Sequence.ShouldBe(1);
        span.TurnPrompts[1].Kind.ShouldBe(TranscriptKinds.QueuedUserPrompt);
        span.TurnPrompts[1].Sequence.ShouldBe(2);
        span.TurnPrompts[0].Timestamp.ShouldNotBeNull();
        span.TurnPrompts[1].Timestamp.ShouldNotBeNull();
        span.TurnPrompts[0].Timestamp!.Value.ShouldBeGreaterThan(span.TurnPrompts[1].Timestamp!.Value);
    }

    [Test]
    public async Task a_queued_row_with_housekeeping_text_is_filtered_the_same_as_typed()
    {
        var sessionId = Guid.NewGuid();
        var dispatchedAt = DispatchTime;
        var at = dispatchedAt.AddMinutes(1);
        SeedEntry(TranscriptKinds.QueuedUserPrompt, Wrapper, 1, at);
        SeedEntry(TranscriptKinds.QueuedUserPrompt,
            TranscriptKinds.CompactionContinuationPromptPrefix + " that ran out of context.",
            2, at);
        SeedEntry(TranscriptKinds.QueuedUserPrompt,
            "<task-notification>\n<summary>done</summary>\n</task-notification>",
            3, at);
        SeedEntry(TranscriptKinds.QueuedUserPrompt, "a real queued brief",
            4, at);

        var span = await TranscriptPromptSpan.LoadAsync(this, _work, sessionId, dispatchedAt, CancellationToken.None);
        span.TurnPrompts.ShouldHaveSingleItem().Text.ShouldBe("a real queued brief");
        span.Notifications.ShouldHaveSingleItem().Text.ShouldContain("<task-notification>");
    }

    [Test]
    public async Task prompt_row_kind_reports_the_rows_real_kind_on_both()
    {
        var sessionId = Guid.NewGuid();
        var dispatchedAt = DispatchTime;
        var at = dispatchedAt.AddMinutes(1);
        SeedEntry(TranscriptKinds.UserPrompt, "typed brief", 1, at);
        SeedEntry(TranscriptKinds.QueuedUserPrompt, "queued brief", 2, at);

        var span = await TranscriptPromptSpan.LoadAsync(this, _work, sessionId, dispatchedAt, CancellationToken.None);
        span.TurnPrompts.Count.ShouldBe(2);
        span.TurnPrompts[0].Kind.ShouldBe(TranscriptKinds.UserPrompt);
        span.TurnPrompts[1].Kind.ShouldBe(TranscriptKinds.QueuedUserPrompt);
    }

    [Test]
    public async Task queue_operation_rows_are_invisible_to_the_prompt_span()
    {
        // CARD-0292 S3: enqueue is still not a prompt. The span is UserPrompt + QueuedUserPrompt
        // only — ChannelReplyDispatcher owning-prompt / window-cap reads the same two kinds.
        var sessionId = Guid.NewGuid();
        var dispatchedAt = DispatchTime;
        var at = dispatchedAt.AddMinutes(1);
        SeedEntry(TranscriptKinds.QueueEnqueue, "Hi", 1, at);
        SeedEntry(TranscriptKinds.QueueDequeue, "Hi", 2, at);
        SeedEntry(TranscriptKinds.QueueRemove, "Hi", 3, at);

        var span = await TranscriptPromptSpan.LoadAsync(this, _work, sessionId, dispatchedAt, CancellationToken.None);
        span.TurnPrompts.ShouldBeEmpty();
        (await TranscriptPromptSpan.HasTurnPromptSinceAsync(this, _work, sessionId, dispatchedAt, CancellationToken.None))
            .ShouldBeFalse();
    }

    // CARD-2582 V-2 / R-3: the transcript receipt that outranks a stale Pending brief row.
    private static string C2582Body(Guid taskId) =>
        DelegationReportFormatter.TaskMarker(taskId) + "\n\n"
        + string.Concat(Enumerable.Repeat("Read the brief in full before you start. ", 10));

    [Test]
    public async Task C2582_a_complete_user_prompt_after_dispatch_is_a_receipt()
    {
        var body = C2582Body(Guid.NewGuid());
        SeedEntry(TranscriptKinds.UserPrompt, body, 1, DispatchTime.AddMinutes(1));

        var span = await TranscriptPromptSpan.LoadAsync(this, _work, Guid.NewGuid(), DispatchTime, CancellationToken.None);
        TranscriptPromptSpan.HasCompleteReceipt(span, body).ShouldBeTrue();
    }

    [Test]
    public async Task C2582_a_truncated_user_prompt_is_not_a_receipt()
    {
        var body = C2582Body(Guid.NewGuid());
        var truncated = body[..(body.Length / 2)];
        // Precondition: identity holds and completeness does not, so the case separates the two.
        PromptSubmissionMatch.IsConfirmedBy(body, truncated).ShouldBeTrue();
        PromptSubmissionMatch.IsCompleteIn(body, truncated).ShouldBeFalse();
        SeedEntry(TranscriptKinds.UserPrompt, truncated, 1, DispatchTime.AddMinutes(1));

        var span = await TranscriptPromptSpan.LoadAsync(this, _work, Guid.NewGuid(), DispatchTime, CancellationToken.None);
        TranscriptPromptSpan.HasCompleteReceipt(span, body).ShouldBeFalse();
    }

    [Test]
    public async Task C2582_a_complete_queued_prompt_is_not_a_receipt()
    {
        var body = C2582Body(Guid.NewGuid());
        SeedEntry(TranscriptKinds.QueuedUserPrompt, body, 1, DispatchTime.AddMinutes(1));

        var span = await TranscriptPromptSpan.LoadAsync(this, _work, Guid.NewGuid(), DispatchTime, CancellationToken.None);
        span.TurnPrompts.ShouldHaveSingleItem().Kind.ShouldBe(TranscriptKinds.QueuedUserPrompt);
        TranscriptPromptSpan.HasCompleteReceipt(span, body).ShouldBeFalse();
    }

    [Test]
    public async Task C2582_another_tasks_complete_brief_is_not_a_receipt()
    {
        var body = C2582Body(Guid.NewGuid());
        SeedEntry(TranscriptKinds.UserPrompt, C2582Body(Guid.NewGuid()), 1, DispatchTime.AddMinutes(1));

        var span = await TranscriptPromptSpan.LoadAsync(this, _work, Guid.NewGuid(), DispatchTime, CancellationToken.None);
        span.TurnPrompts.ShouldHaveSingleItem();
        TranscriptPromptSpan.HasCompleteReceipt(span, body).ShouldBeFalse();
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("Continue.")]
    public async Task C2582_a_null_or_short_body_is_not_a_receipt(string? typedBody)
    {
        // IsCompleteIn is vacuously true for an unidentifiable body; a receipt needs identity.
        SeedEntry(TranscriptKinds.UserPrompt, "Continue.", 1, DispatchTime.AddMinutes(1));

        var span = await TranscriptPromptSpan.LoadAsync(this, _work, Guid.NewGuid(), DispatchTime, CancellationToken.None);
        span.TurnPrompts.ShouldHaveSingleItem();
        TranscriptPromptSpan.HasCompleteReceipt(span, typedBody).ShouldBeFalse();
    }

    /// <summary>
    /// CARD-2941. case: every settlement pass asked for the session's provider and its rules messages, although only a
    /// prompt of the matching shape can use the answer. mutation: ask always, or never. red: the reads, or a housekeeping
    /// prompt counts as the task's prompt.
    /// </summary>
    [Test]
    [Arguments("brief", "", 1)]
    [Arguments("grok-completion", "kind", 0)]
    [Arguments("claude-notification", "kind", 0)]
    [Arguments("backed-rules", "rules", 0)]
    [Arguments("unbacked-rules", "rules", 1)]
    public async Task C2941_the_provider_and_the_rules_messages_are_read_only_for_a_prompt_that_needs_them(
        string shape, string reads, int turnPrompts)
    {
        var rules = Guid.NewGuid();
        _kind = shape == "grok-completion" ? AgentKind.Grok : AgentKind.ClaudeCode;
        if (shape == "backed-rules") _rulesIds.Add(rules);
        var text = shape switch
        {
            "grok-completion" => "\r\n " + Card0714Transcript.Reminder,
            "claude-notification" => "<task-notification>\n<tool-use-id>toolu_1</tool-use-id>\n</task-notification>",
            "backed-rules" or "unbacked-rules" => $"[antiphon-grok-rules:{rules:N}]\nRead the rules again.",
            _ => "The task's brief.",
        };
        TaskReportHousekeeping.IsMeasuredCompletionEnvelope(text).ShouldBe(shape == "grok-completion");
        SeedEntry(TranscriptKinds.UserPrompt, text, 1, DispatchTime.AddMinutes(1));

        var span = await TranscriptPromptSpan.LoadAsync(this, _work, Guid.NewGuid(), DispatchTime, CancellationToken.None);

        string.Join(",", _asked).ShouldBe(reads);
        span.TurnPrompts.Count.ShouldBe(turnPrompts);
    }

    private T Asked<T>(string what, T answer)
    {
        _asked.Add(what);
        return answer;
    }

    private void SeedEntry(string kind, string? text, long sequence, DateTime? timestamp) =>
        _rows.Add(new StoredTranscriptPrompt(Guid.NewGuid(), sequence, text, timestamp, kind));

    object? ITranscriptPromptSpanStore.CacheIdentity => null;

    Task<AgentKind?> ITranscriptPromptSpanStore.FindSessionKindAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult<AgentKind?>(Asked("kind", _kind));

    Task<List<Guid>> ITranscriptPromptSpanStore.ListRulesIdsAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult(Asked("rules", _rulesIds));

    Task<List<StoredTranscriptPrompt>> ITranscriptPromptSpanStore.ReadRowsAsync(
        Guid sessionId, long? after, CancellationToken ct) =>
        Task.FromResult(_rows.Where(r => r.Kind is TranscriptKinds.UserPrompt or TranscriptKinds.QueuedUserPrompt)
            .Where(r => after is null || r.Sequence > after)
            .OrderBy(r => r.Sequence).ToList());

    Task<(PromptSpanStamp Stamp, long PrefixCount, Guid? AnchorId)> ITranscriptPromptSpanStore.ReadStampAsync(
        Guid sessionId, long? anchor, CancellationToken ct) =>
        throw new InvalidOperationException("This store has no cache identity.");
}
