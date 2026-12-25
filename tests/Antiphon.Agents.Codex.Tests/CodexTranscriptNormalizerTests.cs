using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.SessionRunner.Contracts;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// CARD-0099 S1: <see cref="CodexTranscriptNormalizer"/> driven over REAL captured Codex rollouts.
///
/// <para><b>The fixtures are real files, not shapes written from memory of the schema.</b> Each was
/// captured on 2026-08-20 from <c>~/.codex/sessions/...</c> with codex-cli 0.147.0 and is verbatim
/// apart from one documented reduction: <c>world_state</c> rows are removed (52 KB per row of this
/// machine's skills/environment state, which the normalizer ignores anyway), and the multi-turn
/// capture also drops <c>response_item</c> rows (encrypted reasoning blobs). Nothing that reaches
/// the normalizer's switch was edited, reordered or invented.</para>
///
/// <list type="bullet">
/// <item><c>codex-tui-turn.jsonl</c> — session <c>01a01fbe-bb3c…</c>, driven through a real modern
/// ConPTY by the S1 probe: the launch shape Antiphon actually uses (<c>codex --no-alt-screen
/// --dangerously-bypass-approvals-and-sandbox</c>). This is the <b>thread-item</b> dialect.</item>
/// <item><c>codex-exec-turn.jsonl</c> — session <c>01a01d76-d22f…</c>, a <c>codex exec</c> run.
/// The <b>flat</b> dialect.</item>
/// <item><c>codex-tui-multi-turn.jsonl</c> — session <c>01a01189-2109…</c>, an operator's real
/// interactive session: three turns, one of which FAILED with an HTTP 400 (an unsupported model on
/// a ChatGPT account) and one of which spent seven API calls. The cumulative-usage arithmetic and
/// the errored-turn shape both come from here.</item>
/// </list>
/// </summary>
public class CodexTranscriptNormalizerTests
{
    [Test]
    public void C907_thread_item_dialect_is_not_selected_by_originator()
    {
        // Derived from the historical 0.147 TUI fixture. This is a grammar/originator
        // control, not a recovered 0.160 native exec rollout or usage measurement.
        foreach (var originator in new[] { "codex-tui", "codex_exec" })
        {
            var normalizer = new CodexTranscriptNormalizer();
            var parts = new List<TranscriptPart>();
            var metadataRows = 0;
            foreach (var line in ReadFixtureLines("codex-tui-turn.jsonl"))
            {
                var row = JsonNode.Parse(line)!;
                if (row["type"]!.GetValue<string>() == "session_meta")
                {
                    row["payload"]!["originator"] = originator;
                    metadataRows++;
                    parts.AddRange(normalizer.Normalize(row.ToJsonString()));
                }
                else parts.AddRange(normalizer.Normalize(line));
            }
            metadataRows.ShouldBe(1, "C907 originator control reached");
            parts.Select(p => p.Kind).ShouldBe(new[]
                { TranscriptKinds.UserPrompt, TranscriptKinds.AssistantText, TranscriptKinds.TurnEnd },
                "C907 " + originator + " thread items accepted");
            parts[0].Text.ShouldBe("b2526831 and nothing else.");
            parts[0].Uuid.ShouldBe("01a01fbe-c3da-7a12-9dc1-7bfd06fa928f");
            parts[1].Text.ShouldBe("b2526831");
            parts[1].Uuid.ShouldBe("msg_0c20db1efa54bf9e016a871a51e6d087d0845621d814a9ca6f");
            parts[1].ApiCallId.ShouldBe("01a01fbe-be6d-74f3-b1a1-a99e5e82ed3b");
            parts[2].ApiCallId.ShouldBe("01a01fbe-be6d-74f3-b1a1-a99e5e82ed3b");
            parts[2].StopReason.ShouldBe("end_turn");
            parts[2].InputTokens.ShouldBe(12565);
            parts[2].OutputTokens.ShouldBe(44);
            parts[2].CacheReadTokens.ShouldBe(0);
            parts[2].CacheCreationTokens.ShouldBe(0);
        }
    }

    /// <summary>
    /// The shape an Antiphon-launched Codex session actually produces. The plan's section 2 said
    /// <c>event_msg/user_message</c> and <c>event_msg/agent_message</c>; the TUI writes NEITHER —
    /// it writes <c>item_completed</c> thread items — so a normalizer built to the plan's letter
    /// would ingest zero content from every real delegate session.
    /// </summary>
    [Test]
    public async Task Real_TUI_rollout_yields_UserPrompt_AssistantText_and_a_TurnEnd()
    {
        var parts = NormalizeFixture("codex-tui-turn.jsonl");

        parts.Select(p => p.Kind).ShouldBe(
        [
            TranscriptKinds.UserPrompt,
            TranscriptKinds.AssistantText,
            TranscriptKinds.TurnEnd,
        ]);

        parts[0].Text.ShouldBe("b2526831 and nothing else.");
        parts[0].Role.ShouldBe("user");
        parts[1].Text.ShouldBe("b2526831");
        parts[1].Role.ShouldBe("assistant");

        // TUI AgentMessage.final_answer and task_complete carry the same turn_id. This is the
        // identity the generic delegate-report gate requires to select the true final answer.
        parts[1].ApiCallId.ShouldBe(parts[2].ApiCallId);
        parts[1].Text.ShouldBe(LastAgentMessage("codex-tui-turn.jsonl"));

        // The item's own id is preferred over a positional key — it is what a response_item
        // cross-reference uses and it survives any change to how rows are numbered.
        parts[0].Uuid.ShouldBe("01a01fbe-c3da-7a12-9dc1-7bfd06fa928f");
        parts[1].Uuid.ShouldBe("msg_0c20db1efa54bf9e016a871a51e6d087d0845621d814a9ca6f");

        // Every timestamp is the row's own ISO-8601 stamp.
        parts[0].Timestamp.ShouldNotBeNull();
        parts[2].Timestamp!.Value.ShouldBeGreaterThan(parts[0].Timestamp!.Value);

        await Assert.That(parts[2].StopReason).IsEqualTo("end_turn");
    }

    /// <summary>
    /// CARD-0267: Codex emits each <c>task_complete</c> TurnEnd at a timestamp strictly later than
    /// the preceding activity, unlike Claude's same-record pair. A future format change that
    /// collapsed this to equal timestamps would reopen the CARD-0264 equal-timestamp defeat shape.
    /// Do not weaken to turn identity or <c>&gt;=</c>.
    /// </summary>
    [Test]
    public async Task Task_complete_TurnEnd_is_strictly_later_than_its_immediate_activity()
    {
        foreach (var fixture in new[] { "codex-tui-turn.jsonl", "codex-exec-turn.jsonl" })
        {
            var parts = NormalizeFixture(fixture);
            var seen = 0;
            for (var i = 0; i < parts.Count; i++)
            {
                if (parts[i].Kind != TranscriptKinds.TurnEnd)
                    continue;

                seen++;
                i.ShouldBeGreaterThan(0, $"{fixture}: TurnEnd is not the first part");
                var previous = parts[i - 1];
                previous.Kind.ShouldNotBe(
                    TranscriptKinds.TurnEnd, $"{fixture}: TurnEnd must immediately follow activity");
                parts[i].Timestamp.ShouldNotBeNull($"{fixture}: TurnEnd timestamp");
                previous.Timestamp.ShouldNotBeNull($"{fixture}: preceding activity timestamp");
                parts[i].Timestamp!.Value.ShouldBeGreaterThan(
                    previous.Timestamp!.Value,
                    $"{fixture}: TurnEnd timestamp must be strictly later than the preceding activity");
            }

            seen.ShouldBeGreaterThan(0, $"{fixture}: expected at least one task_complete TurnEnd");
        }

        await Task.CompletedTask;
    }

    /// <summary>
    /// Codex has no <c>stop_reason</c>. <c>AgentSessionRuntime.IsTurnBoundary</c> keys on the
    /// literal string <c>end_turn</c>, so the normalizer must synthesize it — this is the single
    /// assertion the whole card rests on. Without it there is no turn-end queue flush, no report
    /// extraction and no task settlement, and a Codex delegate hangs at InProgress forever.
    /// </summary>
    [Test]
    public async Task TurnEnd_carries_the_stop_reason_the_turn_boundary_rule_keys_on()
    {
        foreach (var fixture in new[] { "codex-tui-turn.jsonl", "codex-exec-turn.jsonl" })
        {
            var end = NormalizeFixture(fixture).Single(p => p.Kind == TranscriptKinds.TurnEnd);
            end.StopReason.ShouldBe("end_turn", $"{fixture}: the turn-boundary rule matches this exact string");
            end.ApiCallId.ShouldNotBeNullOrWhiteSpace($"{fixture}: turn_id is the usage-rollup grouping key");
        }

        await Task.CompletedTask;
    }

    /// <summary>
    /// CARD-0242: Codex persists a live interrupt as <c>event_msg</c> / <c>turn_aborted</c>.
    /// That row is one <c>TurnEnd</c> whose <c>StopReason</c> is exactly <c>cancelled</c>, so
    /// the existing idle-not-report path flushes the queue and leaves the task Working.
    /// <c>end_turn</c> would settle the partial narration as Succeeded (CARD-0159).
    /// <c>turn_id</c> is optional; <c>IsApiError</c> stays unset because an API failure is
    /// still <c>task_complete.error</c>.
    /// </summary>
    [Test]
    public async Task Turn_aborted_is_a_cancelled_boundary_and_not_end_turn()
    {
        var withTurn = new CodexTranscriptNormalizer().Normalize(
            """{"timestamp":"2026-08-13T15:24:10.773Z","type":"event_msg","payload":{"type":"turn_aborted","turn_id":"01a0abort","reason":"interrupted","duration_ms":865}}""");
        var aborted = withTurn.ShouldHaveSingleItem();
        aborted.Kind.ShouldBe(TranscriptKinds.TurnEnd);
        aborted.StopReason.ShouldBe("cancelled");
        aborted.ApiCallId.ShouldBe("01a0abort");
        aborted.IsApiError.ShouldNotBe(true);

        var withoutTurn = new CodexTranscriptNormalizer().Normalize(
            """{"timestamp":"2026-08-13T15:24:11.000Z","type":"event_msg","payload":{"type":"turn_aborted","reason":"interrupted"}}""");
        var omitted = withoutTurn.ShouldHaveSingleItem();
        omitted.Kind.ShouldBe(TranscriptKinds.TurnEnd);
        omitted.StopReason.ShouldBe("cancelled");
        omitted.ApiCallId.ShouldBeNull();
        omitted.IsApiError.ShouldNotBe(true);

        await Task.CompletedTask;
    }

    [Test]
    public void token_count_keeps_its_timestamp_and_emits_no_transcript_part()
    {
        var normalizer = new CodexTranscriptNormalizer();
        const string firstAt = "2026-10-28T16:03:58.832Z";
        const string olderAt = "2026-10-28T15:45:44.870Z";
        const string newerAt = "2026-10-28T16:09:01.372Z";

        var first = normalizer.Normalize(TokenCountLine(firstAt, 10, 2));
        first.ShouldBeEmpty("token_count is usage state, not a transcript row");
        normalizer.LastTokenCountAt.ShouldBe(DateTimeOffset.Parse(firstAt));

        var older = normalizer.Normalize(TokenCountLine(olderAt, 11, 3));
        older.ShouldBeEmpty();
        normalizer.LastTokenCountAt.ShouldBe(DateTimeOffset.Parse(firstAt),
            "an older row must not walk the heartbeat backwards");

        var newer = normalizer.Normalize(TokenCountLine(newerAt, 12, 4));
        newer.ShouldBeEmpty();
        normalizer.LastTokenCountAt.ShouldBe(DateTimeOffset.Parse(newerAt));
    }

    private static string TokenCountLine(string timestamp, int input, int output) =>
        "{\"timestamp\":\"" + timestamp
        + "\",\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"info\":{\"total_token_usage\":{\"input_tokens\":"
        + input + ",\"cached_input_tokens\":0,\"cache_write_input_tokens\":0,\"output_tokens\":" + output
        + "},\"last_token_usage\":{\"input_tokens\":1,\"cached_input_tokens\":0,\"cache_write_input_tokens\":0,\"output_tokens\":1}}}}";

    [Test]
    public void C1322_Abort_consumes_usage_once()
    {
        // Synthetic cumulative snapshots qualify boundary accounting, not native replacement
        // ordering. The resumed baseline is 1000 input / 400 cached / 10 cache-write / 100 output.
        string[] lines =
        [
            """{"type":"session_meta","payload":{"id":"c1322-resumed"}}""",
            """{"type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":1100,"cached_input_tokens":440,"cache_write_input_tokens":12,"output_tokens":110},"last_token_usage":{"input_tokens":100,"cached_input_tokens":40,"cache_write_input_tokens":2,"output_tokens":10}}}}""",
            """{"type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":1400,"cached_input_tokens":560,"cache_write_input_tokens":18,"output_tokens":150}}}}""",
            """{"type":"event_msg","payload":{"type":"turn_aborted","turn_id":"aborted-turn","reason":"interrupted","error":{"message":"401 Unauthorized","codex_error_info":"other"}}}""",
            """{"type":"event_msg","payload":{"type":"turn_aborted"}}""",
            """{"type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":1650,"cached_input_tokens":650,"cache_write_input_tokens":21,"output_tokens":175}}}}""",
            """{"type":"event_msg","payload":{"type":"task_complete","turn_id":"completed-turn"}}""",
            """{"type":"event_msg","payload":{"type":"task_complete","turn_id":"no-count-turn"}}""",
            // A changed containment rule or decreasing counter must never emit negative usage.
            """{"type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":1660,"cached_input_tokens":680,"cache_write_input_tokens":20,"output_tokens":170}}}}""",
            """{"type":"event_msg","payload":{"type":"turn_aborted","reason":"replaced"}}""",
            """{"type":"event_msg","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":1650,"cached_input_tokens":670,"cache_write_input_tokens":19,"output_tokens":160}}}}""",
            """{"type":"event_msg","payload":{"type":"task_complete","turn_id":"decreased-counters"}}""",
        ];
        (int? Input, int? Output, int? Cached, int? CacheWrite)[] expectedUsage =
        [
            (240, 50, 160, 8),
            (null, null, null, null),
            (160, 25, 90, 3),
            (null, null, null, null),
            (0, 0, 30, 0),
            (0, 0, 0, 0),
        ];

        var normalizer = new CodexTranscriptNormalizer(apiErrorTimeZoneId: "UTC");
        var parts = lines.SelectMany(normalizer.Normalize).ToArray();
        parts.Length.ShouldBe(6);
        parts.ShouldAllBe(p => p.Kind == TranscriptKinds.TurnEnd && p.Role == "assistant");
        parts.Select(p => p.StopReason).ShouldBe(new[]
            { "cancelled", "cancelled", "end_turn", "end_turn", "cancelled", "end_turn" });
        parts.Select(p => p.ApiCallId).ShouldBe(new string?[]
            { "aborted-turn", null, "completed-turn", "no-count-turn", null, "decreased-counters" });
        parts.Select(p => TranscriptKinds.IsReportBoundary(p.Kind, p.StopReason))
            .ShouldBe(new[] { false, false, true, true, false, true });
        parts.ShouldAllBe(p => p.IsApiError == null && p.ApiErrorClass == null
            && p.ApiErrorStatus == null && p.ApiErrorTimeZoneId == null && p.Text == null);
        parts.Select(p => (p.InputTokens, p.OutputTokens, p.CacheReadTokens, p.CacheCreationTokens))
            .ShouldBe(expectedUsage, "each boundary consumes only its observed spend; abort usage cannot roll into completion");

        var replay = new CodexTranscriptNormalizer(apiErrorTimeZoneId: "UTC");
        var replayed = lines.SelectMany(replay.Normalize).ToArray();
        replayed.Select(p => (p.InputTokens, p.OutputTokens, p.CacheReadTokens, p.CacheCreationTokens))
            .ShouldBe(expectedUsage);
        replayed.ShouldBe(parts, "re-tailing the same bytes preserves every part and its synthesized identity");
        parts.Select(p => p.Uuid).ShouldBe(new[]
            { "c1322-resumed#3", "c1322-resumed#4", "c1322-resumed#6", "c1322-resumed#7", "c1322-resumed#9", "c1322-resumed#11" });
    }

    /// <summary>The other dialect: <c>codex exec</c> (and the Desktop app) write flat rows.</summary>
    [Test]
    public async Task Real_exec_rollout_yields_the_same_normalized_rows_from_the_flat_dialect()
    {
        var parts = NormalizeFixture("codex-exec-turn.jsonl");

        parts.Select(p => p.Kind).ShouldBe(
        [
            TranscriptKinds.UserPrompt,
            TranscriptKinds.AssistantText,
            TranscriptKinds.TurnEnd,
        ]);
        parts[0].Text.ShouldBe("Reply with exactly the word OK and nothing else.");
        parts[1].Text.ShouldBe("OK");
        parts[1].ApiCallId.ShouldBeNull("the flat dialect supplies no turn_id on agent_message");
        parts[2].ApiCallId.ShouldNotBeNullOrWhiteSpace();

        // No `ordinal` on an exec rollout (measured: only codex-tui stamps one), so the row's
        // position stands in — still stable under a re-tail from offset 0.
        parts[0].Uuid.ShouldBe("01a01d76-d22f-78a1-a94b-8f9431fae11a#6");

        await Assert.That(parts[0].Uuid!.Length).IsLessThanOrEqualTo(64);
    }

    /// <summary>
    /// The TUI uses the same AgentMessage item type for narration and final answers. Only the
    /// final_answer phase may share task_complete's turn identity; commentary must remain outside
    /// the final-report join.
    /// </summary>
    [Test]
    public async Task TUI_final_answers_share_their_turn_identity_while_commentary_stays_unattributed()
    {
        var parts = NormalizeFixture("codex-tui-multi-turn.jsonl");
        var texts = parts.Where(p => p.Kind == TranscriptKinds.AssistantText).ToArray();
        var ends = parts.Where(p => p.Kind == TranscriptKinds.TurnEnd).ToArray();

        texts.Length.ShouldBe(3);
        ends.Length.ShouldBe(3);
        texts[0].ApiCallId.ShouldBe(ends[1].ApiCallId);
        texts[1].Text.ShouldStartWith("I’ll check the current Codex guidance");
        texts[1].ApiCallId.ShouldBeNull("commentary is narration, never the delegate's final report");
        texts[2].ApiCallId.ShouldBe(ends[2].ApiCallId);
        texts[2].ApiCallId.ShouldNotBe(texts[0].ApiCallId, "each final_answer belongs to its own turn");
        texts[2].Text.ShouldBe(LastAgentMessage("codex-tui-multi-turn.jsonl"));

        await Task.CompletedTask;
    }

    /// <summary>
    /// <c>response_item{message, role:user}</c> repeats the prompt verbatim one line before the
    /// <c>item_completed</c>/<c>user_message</c> row. Mapping response_items too would emit every
    /// prompt twice — and a duplicate UserPrompt is not cosmetic, it moves the CARD-0055 confirm
    /// baseline and the reply-dispatch turn window.
    /// </summary>
    [Test]
    public async Task Response_items_that_repeat_the_prompt_are_not_emitted_twice()
    {
        foreach (var fixture in new[] { "codex-tui-turn.jsonl", "codex-exec-turn.jsonl" })
        {
            var prompts = NormalizeFixture(fixture).Where(p => p.Kind == TranscriptKinds.UserPrompt).ToArray();
            prompts.Length.ShouldBe(1, $"{fixture}: the rollout carries the prompt on a response_item too");
        }

        await Task.CompletedTask;
    }

    /// <summary>
    /// Per-turn usage is the DELTA of the session-cumulative <c>total_token_usage</c>, and the
    /// cached portion is subtracted out of <c>InputTokens</c> because
    /// <c>DelegationCost.TotalInputTokens</c> sums the three fields and Codex's
    /// <c>cached_input_tokens</c> is a SUBSET of <c>input_tokens</c>.
    ///
    /// Turn 3 of the real session spent seven API calls; its last <c>token_count</c> reports
    /// 25,080 input tokens for that ONE call. Stamping that would under-report the turn by 113,369.
    /// </summary>
    [Test]
    public async Task Per_turn_usage_is_the_cumulative_delta_with_cached_input_de_overlapped()
    {
        var ends = NormalizeFixture("codex-tui-multi-turn.jsonl")
            .Where(p => p.Kind == TranscriptKinds.TurnEnd)
            .ToArray();
        ends.Length.ShouldBe(3);

        // Turn 1 failed before any token_count was written: no usage to claim, so none is claimed.
        ends[0].InputTokens.ShouldBeNull();
        ends[0].OutputTokens.ShouldBeNull();

        // Turn 2: total (18,609 in / 11,008 cached / 13 out) and it is the file's first usage row,
        // so the baseline starts at that call's own numbers subtracted out — i.e. zero.
        ends[1].InputTokens.ShouldBe(18_609 - 11_008);
        ends[1].CacheReadTokens.ShouldBe(11_008);
        ends[1].CacheCreationTokens.ShouldBe(0);
        ends[1].OutputTokens.ShouldBe(13);

        // Turn 3: cumulative moved 18,609 -> 157,058 input and 11,008 -> 138,240 cached.
        ends[2].InputTokens.ShouldBe((157_058 - 18_609) - (138_240 - 11_008));
        ends[2].CacheReadTokens.ShouldBe(138_240 - 11_008);
        ends[2].OutputTokens.ShouldBe(529 - 13);

        // The three stay disjoint, so the rollup's sum is the turn's real prompt spend and not
        // the cached tokens counted twice.
        (ends[2].InputTokens + ends[2].CacheReadTokens + ends[2].CacheCreationTokens)
            .ShouldBe(157_058 - 18_609);

        // Not the last call's 25,080 — the whole turn's 138,449.
        await Assert.That(ends[2].InputTokens + ends[2].CacheReadTokens).IsEqualTo(138_449);
    }

    /// <summary>
    /// A turn that ends in an API error still ENDS. Codex reports it on <c>task_complete</c> — the
    /// same record a successful turn uses — so the TurnEnd keeps <c>end_turn</c> (the queue must
    /// flush; a delegate whose model was rejected must not hang) and the failure rides the
    /// API-error fields instead. The measured shape nests a JSON document inside the message
    /// string, so the status and class are re-parsed out of it.
    /// </summary>
    [Test]
    public async Task An_errored_task_complete_is_still_a_turn_end_and_carries_the_error()
    {
        var ends = NormalizeFixture("codex-tui-multi-turn.jsonl")
            .Where(p => p.Kind == TranscriptKinds.TurnEnd)
            .ToArray();

        ends[0].StopReason.ShouldBe("end_turn");
        ends[0].IsApiError.ShouldBe(true);
        ends[0].ApiErrorStatus.ShouldBe(400);
        ends[0].ApiErrorClass.ShouldBe("invalid_request_error");
        ends[0].Text.ShouldNotBeNullOrWhiteSpace();
        ends[0].Text.ShouldContain("model is not supported");

        // A healthy turn claims no error at all rather than claiming "no error".
        ends[1].IsApiError.ShouldBeNull();
        await Assert.That(ends[1].ApiErrorStatus).IsNull();
    }

    [Test]
    public async Task A_literal_401_task_complete_preserves_status_and_diagnostic_text()
    {
        var normalizer = new CodexTranscriptNormalizer();
        const string line =
            """{"timestamp":"2026-08-31T12:00:00.000Z","type":"event_msg","payload":{"type":"task_complete","turn_id":"turn_401_literal","error":{"message":"401 Unauthorized: LiteLLM Virtual Key expected","codex_error_info":"other"}}}""";

        var part = normalizer.Normalize(line).ShouldHaveSingleItem();
        part.Kind.ShouldBe(TranscriptKinds.TurnEnd);
        part.StopReason.ShouldBe("end_turn");
        part.IsApiError.ShouldBe(true);
        part.ApiErrorStatus.ShouldBe(401);
        part.Text.ShouldBe("401 Unauthorized: LiteLLM Virtual Key expected");
        await Task.CompletedTask;
    }

    [Test]
    public async Task A_wrapped_401_task_complete_preserves_status_class_and_diagnostic_text()
    {
        var normalizer = new CodexTranscriptNormalizer();
        const string line =
            """{"timestamp":"2026-08-31T12:00:00.000Z","type":"event_msg","payload":{"type":"task_complete","turn_id":"turn_401_wrapped","error":{"message":"{\"type\":\"error\",\"status\":401,\"error\":{\"type\":\"invalid_request_error\",\"message\":\"401 Unauthorized: LiteLLM Virtual Key expected\"}}","codex_error_info":"other"}}}""";

        var part = normalizer.Normalize(line).ShouldHaveSingleItem();
        part.Kind.ShouldBe(TranscriptKinds.TurnEnd);
        part.StopReason.ShouldBe("end_turn");
        part.IsApiError.ShouldBe(true);
        part.ApiErrorStatus.ShouldBe(401);
        part.ApiErrorClass.ShouldBe("invalid_request_error");
        part.Text.ShouldBe("401 Unauthorized: LiteLLM Virtual Key expected");
        await Task.CompletedTask;
    }

    [Test]
    public async Task Assistant_text_containing_401_is_not_an_api_error()
    {
        var normalizer = new CodexTranscriptNormalizer();
        const string line =
            """{"timestamp":"2026-08-31T12:00:00.000Z","type":"event_msg","payload":{"type":"agent_message","message":"401 Unauthorized: LiteLLM Virtual Key expected"}}""";

        var part = normalizer.Normalize(line).ShouldHaveSingleItem();
        part.Kind.ShouldBe(TranscriptKinds.AssistantText);
        part.IsApiError.ShouldBeNull();
        part.ApiErrorStatus.ShouldBeNull();
        await Task.CompletedTask;
    }

    /// <summary>
    /// Everything v1 deliberately drops, asserted against the real file rather than by inspection:
    /// <c>task_started</c>, <c>turn_context</c>, <c>thread_settings_applied</c>, and <c>Reasoning</c>
    /// items whose <c>summary_text</c> is empty — the TUI writes those with the content only in the
    /// encrypted response_item. CARD-2449: the one <c>Extension</c> (web search) item, inside its
    /// still-open turn, now maps to a ToolCall and its ToolResult.
    /// </summary>
    [Test]
    public async Task Rows_v1_does_not_map_produce_nothing()
    {
        var parts = NormalizeFixture("codex-tui-multi-turn.jsonl");

        parts.Count(p => p.Kind == TranscriptKinds.UserPrompt).ShouldBe(3);
        parts.Count(p => p.Kind == TranscriptKinds.AssistantText).ShouldBe(3);
        parts.Count(p => p.Kind == TranscriptKinds.TurnEnd).ShouldBe(3);
        var call = parts.Where(p => p.Kind == TranscriptKinds.ToolCall).ShouldHaveSingleItem();
        call.ToolUseId.ShouldBe("exec-16aaff78-7db9-47bd-ac6d-ba1c77ba4451");
        call.ToolName.ShouldBe("web.search");
        parts.Where(p => p.Kind == TranscriptKinds.ToolResult).ShouldHaveSingleItem()
            .ToolUseId.ShouldBe("exec-16aaff78-7db9-47bd-ac6d-ba1c77ba4451");
        parts.ShouldAllBe(p =>
            p.Kind == TranscriptKinds.UserPrompt
            || p.Kind == TranscriptKinds.AssistantText
            || p.Kind == TranscriptKinds.TurnEnd
            || p.Kind == TranscriptKinds.ToolCall
            || p.Kind == TranscriptKinds.ToolResult);

        await Assert.That(parts.Count).IsEqualTo(11);
    }

    /// <summary>
    /// The dialect latch. A file whose TUI thread items are followed by flat rows for the same
    /// content must not emit both — a duplicated UserPrompt moves the CARD-0055 baseline and a
    /// duplicated AssistantText duplicates a delegate's report.
    /// </summary>
    [Test]
    public async Task A_second_dialect_in_the_same_file_cannot_double_emit()
    {
        var normalizer = new CodexTranscriptNormalizer();
        var parts = new List<TranscriptPart>();

        // Real thread-item rows first (the TUI dialect), then flat rows carrying the same text.
        foreach (var line in ReadFixtureLines("codex-tui-turn.jsonl"))
            parts.AddRange(normalizer.Normalize(line));

        parts.Count(p => p.Kind == TranscriptKinds.UserPrompt).ShouldBe(1);

        const string flatUser =
            """{"timestamp":"2026-08-20T15:16:35.000Z","type":"event_msg","payload":{"type":"user_message","message":"b2526831 and nothing else.","images":[]}}""";
        const string flatAgent =
            """{"timestamp":"2026-08-20T15:16:35.100Z","type":"event_msg","payload":{"type":"agent_message","message":"b2526831","phase":"final_answer"}}""";

        parts.AddRange(normalizer.Normalize(flatUser));
        parts.AddRange(normalizer.Normalize(flatAgent));

        parts.Count(p => p.Kind == TranscriptKinds.UserPrompt)
            .ShouldBe(1, "the user latch took the thread-item dialect and the flat row is ignored");
        await Assert.That(parts.Count(p => p.Kind == TranscriptKinds.AssistantText)).IsEqualTo(1);
    }

    /// <summary>
    /// Re-tailing the same bytes must reproduce the same parts with the same uuids — that is what
    /// the server's (Uuid, Kind) dedup relies on when a restarted tailer re-reads from offset 0.
    /// </summary>
    [Test]
    public async Task A_re_tail_from_offset_zero_reproduces_identical_parts()
    {
        var first = NormalizeFixture("codex-tui-multi-turn.jsonl");
        var second = NormalizeFixture("codex-tui-multi-turn.jsonl");

        second.Select(p => (p.Kind, p.Uuid, p.Text, p.ApiCallId, p.InputTokens))
            .ShouldBe(first.Select(p => (p.Kind, p.Uuid, p.Text, p.ApiCallId, p.InputTokens)));

        await Assert.That(first.Select(p => p.Uuid).Distinct().Count()).IsEqualTo(first.Count);
    }

    /// <summary>
    /// CARD-0714: compaction, response_item and unknown metadata inserted around a captured TUI
    /// turn are synthetic controls. They must not create a prompt or change the real identities.
    /// </summary>
    [Test]
    public async Task C714_Metadata_cannot_create_a_housekeeping_prompt()
    {
        var baseline = NormalizeFixture("codex-tui-turn.jsonl")
            .Where(p => p.Kind is TranscriptKinds.UserPrompt or TranscriptKinds.AssistantText or TranscriptKinds.TurnEnd)
            .Select(p => (p.Kind, p.Uuid, p.Text, p.ApiCallId))
            .ToList();
        var lines = ReadFixtureLines("codex-tui-turn.jsonl").ToList();
        lines.InsertRange(2,
        [
            """{"timestamp":"2026-08-20T15:16:31.000Z","type":"event_msg","payload":{"type":"context_compacted","synthetic":"C714-control"}}""",
            """{"timestamp":"2026-08-20T15:16:31.100Z","type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"synthetic duplicate user C714-control"}]}}""",
            """{"timestamp":"2026-08-20T15:16:31.200Z","type":"compacted","payload":{"synthetic":"C714-control"}}""",
            """{"timestamp":"2026-08-20T15:16:31.300Z","type":"unknown_metadata","payload":{"synthetic":"C714-control"}}""",
            """{"timestamp":"2026-08-20T15:16:31.400Z","type":"event_msg","payload":{"type":"task_started","synthetic":"C714-control"}}""",
            """{"timestamp":"2026-08-20T15:16:31.500Z","type":"turn_context","payload":{"synthetic":"C714-control"}}""",
        ]);

        var normalizer = new CodexTranscriptNormalizer();
        var parts = new List<TranscriptPart>();
        foreach (var line in lines)
            parts.AddRange(normalizer.Normalize(line));

        parts.Where(p => p.Kind is TranscriptKinds.UserPrompt or TranscriptKinds.AssistantText or TranscriptKinds.TurnEnd)
            .Select(p => (p.Kind, p.Uuid, p.Text, p.ApiCallId))
            .ShouldBe(baseline);
        parts.ShouldNotContain(p => p.Text != null && p.Text.Contains("C714-control", StringComparison.Ordinal));
        await Task.CompletedTask;
    }

    /// <summary>A half-written line while Codex appends is normal, not an error.</summary>
    [Test]
    public async Task Malformed_and_empty_lines_are_skipped_without_throwing()
    {
        var normalizer = new CodexTranscriptNormalizer();
        normalizer.Normalize("").ShouldBeEmpty();
        normalizer.Normalize("   ").ShouldBeEmpty();
        normalizer.Normalize("{\"timestamp\":\"2026-08-20T15:16:2").ShouldBeEmpty();
        normalizer.Normalize("[1,2,3]").ShouldBeEmpty();
        await Assert.That(normalizer.Normalize("""{"type":"event_msg"}""")).IsEmpty();
    }

    // ------------------------------------------------------------------ CARD-2449 tool results

    // FX-1: server2 /state/codex/sessions/2026/12/19/
    // rollout-2026-12-19T03-37-52-01a28c60-9ebf-7d40-8a5c-b15cd1a861c6.jsonl, file line 1036 ("ordinal":1035), verbatim.
    private const string C2449CommandRow =
        """{"timestamp":"2026-12-19T04:21:17.978Z","ordinal":1035,"type":"event_msg","payload":{"type":"item_completed","thread_id":"01a28c60-9ebf-7d40-8a5c-b15cd1a861c6","turn_id":"01a28c60-baca-7b53-9a04-b749068ac8d9","item":{"type":"CommandExecution","id":"exec-a92fe0a4-f71a-4e76-9bfb-24f37fde6716","process_id":"80954","command":["/bin/sh","-lc","scripts/antiphon checkpoints stop 20261219-041948-2341"],"cwd":"file:///work/worktrees/ws-05-d2","parsed_cmd":[{"type":"unknown","cmd":"scripts/antiphon checkpoints stop 20261219-041948-2341"}],"source":"unified_exec_startup","status":"completed","aggregated_output":"TOOL CLEANUP Removed path=/work/worktrees/ws-05-d2/.antiphon/checkpoints/20261219-041948-2341/tool reason=identity-dead\nstopped 20261219-041948-2341\n","exit_code":0,"duration":{"secs":4,"nanos":152993852}},"started_at_ms":1797654073825,"completed_at_ms":1797654077978}}""";

    private const string C2449CommandId = "exec-a92fe0a4-f71a-4e76-9bfb-24f37fde6716";
    private const string C2449CommandTurnId = "01a28c60-baca-7b53-9a04-b749068ac8d9";

    // FX-3: server2 /state/codex/sessions/2026/12/19/
    // rollout-2026-12-19T00-34-18-01a28bb8-91f2-7422-9f79-2a2d7ba466a8.jsonl, "ordinal":505, verbatim.
    private const string C2449FileChangeRow =
        """{"timestamp":"2026-12-19T00:59:02.140Z","ordinal":505,"type":"event_msg","payload":{"type":"item_completed","thread_id":"01a28bb8-91f2-7422-9f79-2a2d7ba466a8","turn_id":"01a28bb8-9cab-78a0-af1d-17dd8f1a23a8","item":{"type":"FileChange","id":"exec-58fe55aa-61be-4d1f-97ca-bfe589db9ad5","changes":{"/work/worktrees/ws-04-d4/src/Antiphon.SessionRunner/RunnerWorkspaceSlotPool.cs":{"type":"update","unified_diff":"@@ -1494,2 +1494,6 @@\n         var record = state.Slot(slotId)!;\n+        if (record.State == WorkspaceSlotStates.Rehoming)\n+            _logger?.LogWarning(\n+                \"Workspace slot re-home failed on runner {Runner} slot {Slot} generation {Generation} task {Task} reason={Reason}\",\n+                RunnerId, slotId, record.LeaseGeneration, record.TaskId, detail);\n         if (record.TaskId is { } task)\n","move_path":null}},"status":"completed","stdout":"Success. Updated the following files:\nM src/Antiphon.SessionRunner/RunnerWorkspaceSlotPool.cs\n","stderr":""},"started_at_ms":1797641942136,"completed_at_ms":1797641942140}}""";

    // FX-4: the shape of the fixture's task_complete rows, closing FX-1's turn (a documented derivation).
    private const string C2449TaskCompleteRow =
        """{"timestamp":"2026-12-19T04:21:15.000Z","type":"event_msg","payload":{"type":"task_complete","turn_id":"01a28c60-baca-7b53-9a04-b749068ac8d9","last_agent_message":null}}""";

    private const string C2449TruncationMarker = "…[truncated]";

    private static string C2449WithOutput(string output)
    {
        var row = JsonNode.Parse(C2449CommandRow)!;
        row["payload"]!["item"]!["aggregated_output"] = output;
        return row.ToJsonString();
    }

    private static TranscriptPart C2449SingleResult(IReadOnlyList<TranscriptPart> parts)
    {
        var results = parts.Where(p => p.Kind == TranscriptKinds.ToolResult).ToList();
        results.Count.ShouldBe(1, "one ToolResult for the command item");
        return results[0];
    }

    /// <summary>CARD-2449 V-1: a CommandExecution thread item is one ToolCall plus its paired ToolResult.</summary>
    [Test]
    public async Task C2449_Codex_command_execution_yields_a_paired_call_and_result()
    {
        var parts = new CodexTranscriptNormalizer().Normalize(C2449CommandRow);

        parts.Select(p => p.Kind).ShouldBe(new[] { TranscriptKinds.ToolCall, TranscriptKinds.ToolResult });
        var call = parts[0];
        call.ToolUseId.ShouldBe(C2449CommandId);
        call.ToolName.ShouldBe("CommandExecution");
        call.ToolInput.ShouldNotBeNull().ShouldContain("checkpoints stop");
        call.Role.ShouldBe("assistant");
        call.Timestamp.ShouldBe(DateTimeOffset.FromUnixTimeMilliseconds(1797654073825));

        var result = parts[1];
        result.ToolUseId.ShouldBe(C2449CommandId);
        result.Text.ShouldBe(
            "TOOL CLEANUP Removed path=/work/worktrees/ws-05-d2/.antiphon/checkpoints/20261219-041948-2341/tool reason=identity-dead\n"
            + "stopped 20261219-041948-2341\n");
        result.ToolIsError.ShouldBe(false);
        result.ToolName.ShouldBeNull();
        result.Role.ShouldBe("user");
        result.Uuid.ShouldBe(C2449CommandId + ":result");
        await Assert.That(result.Timestamp).IsEqualTo(DateTimeOffset.FromUnixTimeMilliseconds(1797654077978));
    }

    /// <summary>CARD-2449 V-2 (FX-2, FX-1 with status failed and exit code 1): the result is an error.</summary>
    [Test]
    public async Task C2449_Codex_failed_command_result_is_an_error()
    {
        var failed = C2449CommandRow
            .Replace("\"status\":\"completed\"", "\"status\":\"failed\"", StringComparison.Ordinal)
            .Replace("\"exit_code\":0", "\"exit_code\":1", StringComparison.Ordinal);
        failed.ShouldNotBe(C2449CommandRow);

        var result = C2449SingleResult(new CodexTranscriptNormalizer().Normalize(failed));

        result.ToolIsError.ShouldBe(true);
        await Assert.That(result.ToolUseId).IsEqualTo(C2449CommandId);
    }

    /// <summary>CARD-2449 V-3: a FileChange item is a paired call (the changed path in its input) and result (stdout).</summary>
    [Test]
    public async Task C2449_Codex_file_change_yields_a_paired_call_and_result()
    {
        var parts = new CodexTranscriptNormalizer().Normalize(C2449FileChangeRow);

        parts.Select(p => p.Kind).ShouldBe(new[] { TranscriptKinds.ToolCall, TranscriptKinds.ToolResult });
        parts[0].ToolName.ShouldBe("FileChange");
        parts[0].ToolInput.ShouldNotBeNull().ShouldContain("RunnerWorkspaceSlotPool.cs");
        parts[1].ToolUseId.ShouldBe(parts[0].ToolUseId);
        parts[1].ToolIsError.ShouldBe(false);
        await Assert.That(parts[1].Text)
            .IsEqualTo("Success. Updated the following files:\nM src/Antiphon.SessionRunner/RunnerWorkspaceSlotPool.cs\n");
    }

    /// <summary>CARD-2449 V-4a: result text is capped at 4,000 characters plus the marker, as Claude's is.</summary>
    [Test]
    public async Task C2449_Codex_result_text_is_capped_like_Claude()
    {
        var result = C2449SingleResult(new CodexTranscriptNormalizer().Normalize(C2449WithOutput(new string('x', 10_000))));

        var text = result.Text.ShouldNotBeNull();
        text.ShouldEndWith(C2449TruncationMarker);
        await Assert.That(text.Length).IsEqualTo(4_000 + C2449TruncationMarker.Length);
    }

    /// <summary>CARD-2449 V-4b: ordinary output that starts with the answer prefix can never be a confirm candidate.</summary>
    [Test]
    public async Task C2449_Codex_result_starting_with_the_answer_prefix_cannot_confirm()
    {
        var result = C2449SingleResult(
            new CodexTranscriptNormalizer().Normalize(C2449WithOutput(GrokQuestionTool.CompletedAnswerPrefix + " ls")));

        result.Text.ShouldNotBeNull().ShouldContain(" ls");
        await Assert.That(GrokQuestionTool.IsConfirmingResult(result.ToolName, result.Text)).IsFalse();
    }

    /// <summary>
    /// CARD-2449 V-5: a tool item written after its own turn ended (measured: 37 commands after their task_complete)
    /// emits nothing, so it cannot flip an idle session back to Working. The control comes first.
    /// </summary>
    [Test]
    public async Task C2449_Codex_item_after_its_turn_completed_emits_nothing()
    {
        // 1. Control: a different turn's end leaves FX-1's turn open, so both parts are emitted.
        var control = new CodexTranscriptNormalizer();
        control.Normalize(C2449TaskCompleteRow.Replace(C2449CommandTurnId, "01a28c60-0000-7000-8000-000000000000", StringComparison.Ordinal));
        control.Normalize(C2449CommandRow).Select(p => p.Kind)
            .ShouldBe(new[] { TranscriptKinds.ToolCall, TranscriptKinds.ToolResult }, "control: open turn emits");

        // 2. FX-4: task_complete for FX-1's own turn, then FX-1.
        var completed = new CodexTranscriptNormalizer();
        completed.Normalize(C2449TaskCompleteRow).Select(p => p.Kind).ShouldBe(new[] { TranscriptKinds.TurnEnd });
        completed.Normalize(C2449CommandRow).ShouldBeEmpty("late item after task_complete");

        // 3. The turn_aborted twin.
        var aborted = new CodexTranscriptNormalizer();
        aborted.Normalize(C2449TaskCompleteRow.Replace("\"task_complete\"", "\"turn_aborted\"", StringComparison.Ordinal))
            .Select(p => p.Kind).ShouldBe(new[] { TranscriptKinds.TurnEnd });
        await Assert.That(aborted.Normalize(C2449CommandRow)).IsEmpty();
    }

    // ---------------------------------------------------------------------------- test plumbing

    private static IReadOnlyList<TranscriptPart> NormalizeFixture(string name)
    {
        var normalizer = new CodexTranscriptNormalizer();
        var parts = new List<TranscriptPart>();
        foreach (var line in ReadFixtureLines(name))
            parts.AddRange(normalizer.Normalize(line));
        return parts;
    }

    internal static string FixturePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    internal static string[] ReadFixtureLines(string name)
    {
        var path = FixturePath(name);
        File.Exists(path).ShouldBeTrue($"captured Codex rollout fixture missing: {path}");
        return File.ReadAllLines(path).Where(l => l.Length > 0).ToArray();
    }

    private static string? LastAgentMessage(string fixture)
    {
        string? lastAgentMessage = null;
        foreach (var line in ReadFixtureLines(fixture))
        {
            using var document = JsonDocument.Parse(line);
            if (!document.RootElement.TryGetProperty("payload", out var payload)
                || !payload.TryGetProperty("type", out var type)
                || type.GetString() != "task_complete")
            {
                continue;
            }

            lastAgentMessage = payload.GetProperty("last_agent_message").GetString() ?? lastAgentMessage;
        }

        return lastAgentMessage;
    }
}
