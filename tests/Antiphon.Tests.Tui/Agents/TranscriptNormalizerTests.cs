using Antiphon.Server.Application.Services;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Agents;

/// <summary>
/// Verifies the Claude Code JSONL transcript normalizer against the real record shapes observed in a
/// live session (assistant text/thinking/tool_use, stop_reason, user string prompts, tool_result blocks,
/// ai-title, isMeta).
/// </summary>
[Category("Unit")]
public class TranscriptNormalizerTests
{
    [Test]
    public void C2889_Claude_2_1_354_records_the_same_refinement_at_enqueue_remove_and_delivery()
    {
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Agents", "Fixtures", "claude-2.1.354-refinements.jsonl"));
        lines.Length.ShouldBe(6);
        var parts = lines.SelectMany(TranscriptNormalizer.Normalize).ToArray();
        parts.Length.ShouldBe(6);
        foreach (var i in new[] { 0, 3 })
        {
            using var json = System.Text.Json.JsonDocument.Parse(lines[i]);
            var recorded = json.RootElement.GetProperty("content").GetString()!;
            var body = recorded[(recorded.IndexOf('\n') + 1)..recorded.LastIndexOf('\n')];
            body.ShouldStartWith("[antiphon-task:529ee60b] REFINEMENT");
            PromptSubmissionMatch.Normalize(body).Length.ShouldBe(i == 0 ? 793 : 656);
            parts[i..(i + 3)].Select(p => p.Kind).ShouldBe(
                [TranscriptKinds.QueueEnqueue, TranscriptKinds.QueueRemove, TranscriptKinds.QueuedUserPrompt]);
            foreach (var part in parts[i..(i + 3)])
                part.Text.ShouldBe(body);
        }
    }

    [Test]
    [Arguments("e72b", true)]
    [Arguments("0fd8", true)]
    [Arguments("E72B", false)]
    [Arguments("e72", false)]
    [Arguments("e72b0", false)]
    [Arguments("e72g", false)]
    public void C2889_Claude_frame_ids_are_four_hexadecimal_characters(string id, bool frame)
    {
        var prompt = $"<pasted_content id=\"{id}\">\nbody\n</pasted_content id=\"{id}\">";
        var line = System.Text.Json.JsonSerializer.Serialize(new { type = "attachment", attachment = new { type = "queued_command", prompt } });
        TranscriptNormalizer.Normalize(line).ShouldHaveSingleItem().Text.ShouldBe(frame ? "body" : prompt);
    }

    [Test]
    [Arguments("quoted {0}")]
    [Arguments("{0} after")]
    [Arguments("{0}\n")]
    [Arguments("{0}\n{0}")]
    [Arguments("<pasted_content id=\"6768\">\nliteral\n</pasted_content id=\"6769\">")]
    [Arguments("<pasted_content id=\"word\">\nliteral\n</pasted_content id=\"word\">")]
    [Arguments("<pasted_content id=\"6768\">\nliteral")]
    public void C2889_Claude_preserves_literal_tags_and_surrounding_text(string format)
    {
        var text = string.Format(format, "<pasted_content id=\"6768\">\nliteral\n</pasted_content id=\"6768\">");
        var line = System.Text.Json.JsonSerializer.Serialize(new { type = "attachment", attachment = new { type = "queued_command", prompt = text } });
        TranscriptNormalizer.Normalize(line).ShouldHaveSingleItem().Text.ShouldBe(text);
    }

    [Test]
    public void C2889_Literal_user_and_inner_paste_text_are_preserved()
    {
        const string literal = "<pasted_content id=\"1234\">\nexample\n</pasted_content id=\"1234\">";
        var user = System.Text.Json.JsonSerializer.Serialize(new { type = "user", message = new { content = literal } });
        TranscriptNormalizer.Normalize(user).ShouldHaveSingleItem().Text.ShouldBe(literal);
        var prompt = $"<pasted_content id=\"6768\">\n{literal}\n</pasted_content id=\"6768\">";
        var queued = System.Text.Json.JsonSerializer.Serialize(new { type = "attachment", attachment = new { type = "queued_command", prompt } });
        TranscriptNormalizer.Normalize(queued).ShouldHaveSingleItem().Text.ShouldBe(literal);
    }

    // The compact-boundary fixture is the single source of truth for the record shape (captured
    // from real claude by ClaudeCompactionCanaryTests; fakeclaude mirrors it).
    private static string CompactBoundaryFixtureLine() =>
        File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Agents", "Fixtures", "compact-boundary.jsonl"))
            .First(l => !string.IsNullOrWhiteSpace(l));

    [Test]
    public void Compact_boundary_line_normalizes_to_CompactBoundary_kind()
    {
        var parts = TranscriptNormalizer.Normalize(CompactBoundaryFixtureLine());

        var part = parts.ShouldHaveSingleItem();
        part.Kind.ShouldBe(TranscriptKinds.CompactBoundary);
        part.Text.ShouldBe("Context compacted (manual)");
        part.Uuid.ShouldNotBeNull();
        part.Timestamp.ShouldNotBeNull();
    }

    // At the NORMALIZER level only: no TurnEnd part, no StopReason. The working/idle rules DO rank
    // a manual boundary as a turn end (CARD-0041) — they key on the "(manual)" trigger in the text
    // pinned above, not on a stop reason. Both statements are true and neither replaces the other.
    [Test]
    public void Compact_boundary_is_not_a_turn_end()
    {
        var parts = TranscriptNormalizer.Normalize(CompactBoundaryFixtureLine());

        parts.ShouldNotContain(p => p.Kind == TranscriptKinds.TurnEnd);
        parts.Single().StopReason.ShouldBeNull();
    }

    // CARD-0041: the working rules read the TRIGGER out of the boundary's normalized text, so the
    // normalizer↔rule seam is load-bearing in both directions — a boundary that lost its trigger
    // would silently stop ending turns, and an auto boundary that gained "(manual)" would end them
    // when it must not. The fixture is the manual one; the auto shape is asserted alongside.
    [Test]
    public void Manual_and_auto_boundaries_are_distinguishable_by_the_working_rules()
    {
        var manual = TranscriptNormalizer.Normalize(CompactBoundaryFixtureLine()).ShouldHaveSingleItem();
        TranscriptKinds.IsManualCompactBoundary(manual.Kind, manual.Text).ShouldBeTrue();

        const string autoLine =
            """{"type":"system","subtype":"compact_boundary","uuid":"u-auto","timestamp":"2026-08-11T10:54:04.124Z","compactMetadata":{"trigger":"auto","preTokens":1000,"postTokens":100}}""";
        var auto = TranscriptNormalizer.Normalize(autoLine).ShouldHaveSingleItem();
        auto.Text.ShouldBe("Context compacted (auto)");
        TranscriptKinds.IsManualCompactBoundary(auto.Kind, auto.Text)
            .ShouldBeFalse("an auto compaction lands MID-turn — it must never rank as a turn end");
    }

    // The other half of CARD-0041: compaction's synthetic continuation record. It normalizes to a
    // plain UserPrompt (nothing structural survives), which is exactly why the rule matches by text.
    [Test]
    public void Compaction_continuation_record_normalizes_to_an_excludable_user_prompt()
    {
        const string line =
            """{"type":"user","uuid":"u-cont","timestamp":"2026-08-11T10:53:54.816Z","isCompactSummary":true,"message":{"role":"user","content":"This session is being continued from a previous conversation that ran out of context. The conversation is summarized below:\nAnalysis: ..."}}""";

        var part = TranscriptNormalizer.Normalize(line).ShouldHaveSingleItem();
        part.Kind.ShouldBe(TranscriptKinds.UserPrompt);
        TranscriptKinds.IsCompactionContinuationPrompt(part.Kind, part.Text).ShouldBeTrue();
        part.Text.ShouldStartWith("This session is being continued from a previous conversation that ran out of context.");
    }

    [Test]
    public void Compact_summary_flag_recognises_invented_text_ahead_of_the_sentence()
    {
        const string line =
            """{"type":"user","uuid":"u-new","timestamp":"2026-12-20T10:00:00.000Z","isCompactSummary":true,"message":{"role":"user","content":"Invented preamble the newer CLI wrote ahead of the summary."}}""";

        var part = TranscriptNormalizer.Normalize(line).ShouldHaveSingleItem();
        part.Kind.ShouldBe(TranscriptKinds.UserPrompt);
        TranscriptKinds.IsCompactionContinuationPrompt(part.Kind, part.Text).ShouldBeTrue();
        part.Text.ShouldStartWith(TranscriptKinds.CompactionContinuationPromptPrefix + "\nInvented preamble");
    }

    [Test]
    public void Compact_summary_flag_on_a_text_block_recognises_invented_text()
    {
        const string line =
            """{"type":"user","uuid":"u-block","timestamp":"2026-12-20T10:00:00.000Z","isCompactSummary":true,"message":{"role":"user","content":[{"type":"text","text":"Invented block ahead of the summary."}]}}""";

        var part = TranscriptNormalizer.Normalize(line).ShouldHaveSingleItem();
        part.Kind.ShouldBe(TranscriptKinds.UserPrompt);
        TranscriptKinds.IsCompactionContinuationPrompt(part.Kind, part.Text).ShouldBeTrue();
    }

    // The caveat record compaction writes alongside the command wrapper: isMeta, so it is dropped
    // here and never reaches a working rule at all (which is why no rule mentions it).
    [Test]
    public void Compaction_caveat_meta_record_is_dropped()
    {
        const string line =
            """{"type":"user","uuid":"u-caveat","isMeta":true,"message":{"role":"user","content":"Caveat: The messages below were generated by the user while running local commands."}}""";

        TranscriptNormalizer.Normalize(line).ShouldBeEmpty();
    }

    // The two verbatim JSONL lines of ONE API response: session 7f9d06a5 (task ff320d72),
    // msg_011Ce2Xog1xCJs9P, whose thinking record is stamped 11:05:43 and whose 5 850-char report is
    // stamped 11:06:01 — written to the file together at the end of the response.
    private static string[] SplitFinalResponseFixtureLines() =>
        File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Agents", "Fixtures", "split-final-response.jsonl"))
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToArray();

    /// <summary>
    /// The shape the whole of CARD-0046 rests on. A thinking record whose <c>thinking</c> string is
    /// EMPTY (signature only — true of all 1 936 thinking blocks measured on this machine) produces
    /// no Thinking part, so the record yields exactly ONE part: a bare <c>TurnEnd</c>. It carries the
    /// response's ApiCallId, and that is the only handle anything has on "is this response finished
    /// speaking?".
    ///
    /// If this ever produced a Thinking part as well, the DB would hold Thinking rows (it holds
    /// zero against 1 366 TurnEnd rows) and settlement's same-id check would have to change with it.
    /// </summary>
    [Test]
    public void A_signature_only_thinking_record_yields_exactly_one_bare_turn_end()
    {
        var part = TranscriptNormalizer.Normalize(SplitFinalResponseFixtureLines()[0]).ShouldHaveSingleItem();

        part.Kind.ShouldBe(TranscriptKinds.TurnEnd);
        part.StopReason.ShouldBe("end_turn");
        part.Text.ShouldBeNull("there is no text on this record — which is exactly the problem");
        part.ApiCallId.ShouldNotBeNull("the id is what identifies the response that ended the turn");
    }

    /// <summary>
    /// And the second record of the same response: the report, plus its OWN TurnEnd (every record of
    /// the response carries the stop_reason). All three parts share one message.id — the identity
    /// settlement now waits on, and the reason the acted-on boundary is always the earlier bare one.
    /// </summary>
    [Test]
    public void Both_records_of_one_response_carry_its_stop_reason_and_its_id()
    {
        var lines = SplitFinalResponseFixtureLines();
        lines.Length.ShouldBe(2);

        var parts = lines.SelectMany(TranscriptNormalizer.Normalize).ToList();

        var text = parts.Where(p => p.Kind == TranscriptKinds.AssistantText).ShouldHaveSingleItem();
        text.Text!.Length.ShouldBe(5_850, "the report that was discarded, verbatim");
        parts.Count(p => p.Kind == TranscriptKinds.TurnEnd)
            .ShouldBe(2, "the thinking record announces the end; the text record repeats it");
        parts.ShouldAllBe(p => p.ApiCallId == text.ApiCallId);
    }

    /// <summary>
    /// The provider-normalizer contract consumed by generic settlement: the response's own text
    /// shares an identity with every TurnEnd it emits. This is deliberately not a Claude branch in
    /// the settlement service; a dropped normalizer stamp must fail here instead.
    /// </summary>
    [Test]
    public void Claudes_turn_ending_response_text_shares_its_ApiCallId_with_the_TurnEnd()
    {
        var parts = SplitFinalResponseFixtureLines().SelectMany(TranscriptNormalizer.Normalize).ToList();
        var text = parts.Where(p => p.Kind == TranscriptKinds.AssistantText).ShouldHaveSingleItem();
        var ends = parts.Where(p => p.Kind == TranscriptKinds.TurnEnd).ToArray();

        ends.ShouldNotBeEmpty();
        text.ApiCallId.ShouldNotBeNullOrWhiteSpace();
        ends.ShouldAllBe(end => end.ApiCallId == text.ApiCallId);
    }

    // Verbatim real records (CARD-0072 sweep): one line per measured error/status combination,
    // line 0 being the exact wall stub that killed delegate task ee0a18a5 on 2026-08-17, plus the
    // benign "No response requested." synthetic (isApiErrorMessage:FALSE) as the negative §6.6
    // pins — a collision between the benign shape and the stub flag must fail loudly here.
    private static string[] ApiErrorFixtureLines() =>
        File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Agents", "Fixtures", "api-error-stubs.jsonl"))
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToArray();

    private static string FableLimitFixtureLine() =>
        File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Agents", "Fixtures", "api-error-fable-limit.jsonl"))
            .First(l => !string.IsNullOrWhiteSpace(l));

    private static string[] QueuedCommandFixtureLines() =>
        File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Agents", "Fixtures", "queued-command.jsonl"))
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToArray();

    // CARD-0282: two verbatim lines of one fable response (session ea371170, msg_011CeZ3VPvBbeuz1bhmFqSYi)
    // stamped stop_reason "end_turn" on every record of a parallel tool batch. Line 0 is the
    // signature-only thinking sibling (bare TurnEnd residual); line 1 is the ToolSearch tool_use
    // record (the same-record phantom this card suppresses).
    private static string[] FableToolUseEndTurnFixtureLines() =>
        File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Agents", "Fixtures", "fable-tool-use-end-turn.jsonl"))
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToArray();

    /// <summary>
    /// The S1 carriage itself (CARD-0072): a wall stub's top-level error/isApiErrorMessage/
    /// apiErrorStatus — discarded entirely before this change — land on BOTH of the stub's parts.
    /// The stub also carries its own ordinary TurnEnd, which is why detection is a consumer-side
    /// predicate and no working/idle rule changes: the session already reads idle.
    /// </summary>
    [Test]
    public void A_wall_stub_stamps_the_api_error_fields_on_both_its_parts()
    {
        var parts = TranscriptNormalizer.Normalize(ApiErrorFixtureLines()[0]);

        parts.Count.ShouldBe(2);
        parts[0].Kind.ShouldBe(TranscriptKinds.AssistantText);
        parts[0].Text.ShouldBe("You've hit your session limit · resets 6:10pm (Europe/London)");
        parts[1].Kind.ShouldBe(TranscriptKinds.TurnEnd);
        parts[1].StopReason.ShouldBe("stop_sequence", "the stub ends its turn like any other record");
        foreach (var part in parts)
        {
            part.IsApiError.ShouldBe(true);
            part.ApiErrorClass.ShouldBe("rate_limit");
            part.ApiErrorStatus.ShouldBe(429);
            part.Model.ShouldBeNull("the stub's message.model is <synthetic> — not a ceiling key");
            TranscriptKinds.IsApiErrorStub(part.Kind, part.IsApiError).ShouldBeTrue();
        }
    }

    // Each measured class, verbatim: the status is OPTIONAL on the real records (auth and the
    // connection drop carry none), so null status must survive the carriage as null, not 0.
    [Test]
    public void Every_measured_stub_class_carries_its_fields_and_trips_the_predicate()
    {
        var lines = ApiErrorFixtureLines();
        var expected = new (string Class, int? Status)[]
        {
            ("rate_limit", 429),
            ("server_error", 529),
            ("server_error", null), // connection drop
            ("authentication_failed", null),
            ("model_not_found", 404),
        };

        for (var i = 0; i < expected.Length; i++)
        {
            var text = TranscriptNormalizer.Normalize(lines[i])
                .Where(p => p.Kind == TranscriptKinds.AssistantText)
                .ShouldHaveSingleItem($"fixture line {i}");
            text.IsApiError.ShouldBe(true, $"fixture line {i}");
            text.ApiErrorClass.ShouldBe(expected[i].Class, $"fixture line {i}");
            text.ApiErrorStatus.ShouldBe(expected[i].Status, $"fixture line {i}");
            TranscriptKinds.IsApiErrorStub(text.Kind, text.IsApiError).ShouldBeTrue($"fixture line {i}");
        }
    }

    /// <summary>
    /// The benign synthetic (§6.6's assumed-disjoint shape, pinned as a negative): it shares the
    /// stub's synthetic model and stop_sequence but carries <c>isApiErrorMessage:FALSE</c> and no
    /// error — so the raw false is carried (not laundered to null) and the predicate stays cold.
    /// This is also why stop_reason was rejected as the signal: this record would trip it.
    /// </summary>
    [Test]
    public void The_benign_no_response_synthetic_is_not_a_stub()
    {
        var parts = TranscriptNormalizer.Normalize(ApiErrorFixtureLines()[5]);

        var text = parts.Where(p => p.Kind == TranscriptKinds.AssistantText).ShouldHaveSingleItem();
        text.Text.ShouldBe("No response requested.");
        text.IsApiError.ShouldBe(false);
        text.ApiErrorClass.ShouldBeNull();
        text.ApiErrorStatus.ShouldBeNull();
        parts.ShouldAllBe(p => !TranscriptKinds.IsApiErrorStub(p.Kind, p.IsApiError));
    }

    [Test]
    public void A_fable_5_cap_stub_stamps_the_api_error_fields_and_keeps_the_incident_text()
    {
        var parts = TranscriptNormalizer.Normalize(FableLimitFixtureLine());

        parts.Count.ShouldBe(2);
        var text = parts.Where(p => p.Kind == TranscriptKinds.AssistantText).ShouldHaveSingleItem();
        text.Text.ShouldBe(UsageLimitWallParser.FableModelCapIncidentText);
        foreach (var part in parts)
        {
            part.IsApiError.ShouldBe(true);
            part.ApiErrorClass.ShouldBe("rate_limit");
            part.ApiErrorStatus.ShouldBe(429);
            part.Model.ShouldBeNull("the stub's message.model is <synthetic> — not a hold key");
            TranscriptKinds.IsApiErrorStub(part.Kind, part.IsApiError).ShouldBeTrue();
        }
    }

    // Text matching is REJECTED as the signal (spec §D1): an agent legitimately writing about
    // these errors — as the spec itself does — must never trip detection. An ordinary assistant
    // record whose text IS the limit message has no stub fields, and stays invisible.
    [Test]
    public void An_agent_merely_writing_the_limit_message_never_trips_the_predicate()
    {
        const string line =
            """{"type":"assistant","uuid":"u-talk","message":{"role":"assistant","stop_reason":"end_turn","content":[{"type":"text","text":"You've hit your session limit · resets 6:10pm (Europe/London) — that is the stub text this spec is about."}]}}""";

        var parts = TranscriptNormalizer.Normalize(line);

        parts.Count.ShouldBe(2);
        foreach (var part in parts)
        {
            part.IsApiError.ShouldBeNull("an ordinary record never carried the flag");
            TranscriptKinds.IsApiErrorStub(part.Kind, part.IsApiError).ShouldBeFalse();
        }
    }

    // The predicate is structural in BOTH directions: the flag without a stub-bearing kind (a
    // hypothetical flagged UserPrompt) is not a stub row either.
    [Test]
    public void The_predicate_requires_a_stub_bearing_kind()
    {
        TranscriptKinds.IsApiErrorStub(TranscriptKinds.AssistantText, true).ShouldBeTrue();
        TranscriptKinds.IsApiErrorStub(TranscriptKinds.TurnEnd, true).ShouldBeTrue();
        TranscriptKinds.IsApiErrorStub(TranscriptKinds.UserPrompt, true).ShouldBeFalse();
        TranscriptKinds.IsApiErrorStub(TranscriptKinds.AssistantText, false).ShouldBeFalse();
        TranscriptKinds.IsApiErrorStub(TranscriptKinds.AssistantText, null).ShouldBeFalse();
        TranscriptKinds.IsApiErrorStub(null, true).ShouldBeFalse();
    }

    [Test]
    public void Other_system_records_are_still_skipped()
    {
        const string line = """{"type":"system","subtype":"info","content":"something else","uuid":"u9"}""";
        TranscriptNormalizer.Normalize(line).ShouldBeEmpty();
    }

    [Test]
    public void Assistant_text_plus_tool_use_with_tool_use_stop_reason_yields_no_turn_end()
    {
        const string line = """{"type":"assistant","uuid":"u1","parentUuid":"p0","timestamp":"2026-06-11T21:23:32.934Z","message":{"role":"assistant","model":"claude-opus-4-8","stop_reason":"tool_use","content":[{"type":"text","text":"Let me check."},{"type":"tool_use","id":"toolu_1","name":"Bash","input":{"command":"npm run dev"}}]}}""";

        var parts = TranscriptNormalizer.Normalize(line);

        parts.Count.ShouldBe(2);
        parts[0].Kind.ShouldBe(TranscriptKinds.AssistantText);
        parts[0].Text.ShouldBe("Let me check.");
        parts[0].Uuid.ShouldBe("u1");
        parts[0].Model.ShouldBe("claude-opus-4-8");
        parts[1].Kind.ShouldBe(TranscriptKinds.ToolCall);
        parts[1].ToolName.ShouldBe("Bash");
        parts[1].Model.ShouldBe("claude-opus-4-8");
        parts[1].ToolUseId.ShouldBe("toolu_1");
        parts[1].ToolInput.ShouldNotBeNull();
        parts[1].ToolInput!.ShouldContain("npm run dev");
        parts.ShouldNotContain(p => p.Kind == TranscriptKinds.TurnEnd);
    }

    [Test]
    public void Assistant_end_turn_emits_turn_end_marker()
    {
        const string line = """{"type":"assistant","uuid":"u2","message":{"role":"assistant","stop_reason":"end_turn","content":[{"type":"text","text":"Committed and pushed."}]}}""";

        var parts = TranscriptNormalizer.Normalize(line);

        parts.Count.ShouldBe(2);
        parts[0].Kind.ShouldBe(TranscriptKinds.AssistantText);
        parts[1].Kind.ShouldBe(TranscriptKinds.TurnEnd);
        parts[1].StopReason.ShouldBe("end_turn");
    }

    [Test]
    public void Assistant_thinking_block_is_captured()
    {
        const string line = """{"type":"assistant","message":{"role":"assistant","stop_reason":"tool_use","content":[{"type":"thinking","thinking":"weighing options"}]}}""";

        var parts = TranscriptNormalizer.Normalize(line);

        parts.Count.ShouldBe(1);
        parts[0].Kind.ShouldBe(TranscriptKinds.Thinking);
        parts[0].Text.ShouldBe("weighing options");
    }

    [Test]
    public void User_string_content_is_a_prompt()
    {
        const string line = """{"type":"user","message":{"role":"user","content":"run the app"}}""";

        var parts = TranscriptNormalizer.Normalize(line);

        parts.Count.ShouldBe(1);
        parts[0].Kind.ShouldBe(TranscriptKinds.UserPrompt);
        parts[0].Text.ShouldBe("run the app");
    }

    [Test]
    public void User_tool_result_is_extracted_with_error_flag()
    {
        const string line = """{"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_1","is_error":true,"content":"boom"}]}}""";

        var parts = TranscriptNormalizer.Normalize(line);

        parts.Count.ShouldBe(1);
        parts[0].Kind.ShouldBe(TranscriptKinds.ToolResult);
        parts[0].ToolUseId.ShouldBe("toolu_1");
        parts[0].ToolIsError.ShouldBe(true);
        parts[0].Text.ShouldBe("boom");
    }

    [Test]
    public void Ai_title_becomes_turn_title()
    {
        const string line = """{"type":"ai-title","aiTitle":"Run the app"}""";

        var parts = TranscriptNormalizer.Normalize(line);

        parts.Count.ShouldBe(1);
        parts[0].Kind.ShouldBe(TranscriptKinds.TurnTitle);
        parts[0].Text.ShouldBe("Run the app");
    }

    [Test]
    public void Assistant_message_model_is_stamped_on_every_assistant_part()
    {
        const string line = """{"type":"assistant","uuid":"u1","message":{"role":"assistant","model":"claude-fable-5","stop_reason":"end_turn","content":[{"type":"thinking","thinking":"hm"},{"type":"text","text":"Done."}]}}""";

        var parts = TranscriptNormalizer.Normalize(line);

        parts.Count.ShouldBe(3); // thinking + text + turn end
        parts.ShouldAllBe(p => p.Model == "claude-fable-5");
    }

    [Test]
    public void A_synthetic_api_error_stub_carries_no_model()
    {
        var parts = TranscriptNormalizer.Normalize(ApiErrorFixtureLines()[0]);

        parts.ShouldNotBeEmpty();
        parts.ShouldAllBe(p => p.Model == null);
    }

    [Test]
    public void Assistant_usage_and_message_id_are_attached_to_every_part()
    {
        // Real shape (observed 2026-07-30): message.id + message.usage repeated on every JSONL line
        // of the same API call; the extra usage sub-objects (cache_creation, server_tool_use) are ignored.
        const string line = """{"type":"assistant","uuid":"u5","timestamp":"2026-07-30T10:00:05.000Z","message":{"id":"msg_011abc","role":"assistant","stop_reason":"end_turn","usage":{"input_tokens":2,"cache_creation_input_tokens":43688,"cache_read_input_tokens":12000,"output_tokens":372,"service_tier":"standard","cache_creation":{"ephemeral_1h_input_tokens":43688,"ephemeral_5m_input_tokens":0}},"content":[{"type":"thinking","thinking":"hm"},{"type":"text","text":"Done."}]}}""";

        var parts = TranscriptNormalizer.Normalize(line);

        parts.Count.ShouldBe(3); // thinking + text + turn end
        foreach (var part in parts)
        {
            part.ApiCallId.ShouldBe("msg_011abc");
            part.InputTokens.ShouldBe(2);
            part.OutputTokens.ShouldBe(372);
            part.CacheReadTokens.ShouldBe(12000);
            part.CacheCreationTokens.ShouldBe(43688);
        }
    }

    [Test]
    public void Assistant_without_usage_yields_null_token_fields()
    {
        const string line = """{"type":"assistant","uuid":"u6","message":{"role":"assistant","stop_reason":"end_turn","content":[{"type":"text","text":"ok"}]}}""";

        var parts = TranscriptNormalizer.Normalize(line);

        parts.Count.ShouldBe(2);
        parts[0].ApiCallId.ShouldBeNull();
        parts[0].InputTokens.ShouldBeNull();
        parts[0].OutputTokens.ShouldBeNull();
        parts[0].CacheReadTokens.ShouldBeNull();
        parts[0].CacheCreationTokens.ShouldBeNull();
    }

    [Test]
    public void User_records_never_carry_usage()
    {
        const string line = """{"type":"user","message":{"role":"user","content":"run the app"}}""";

        var part = TranscriptNormalizer.Normalize(line).ShouldHaveSingleItem();
        part.ApiCallId.ShouldBeNull();
        part.OutputTokens.ShouldBeNull();
    }

    [Test]
    public void Meta_user_records_are_skipped()
    {
        const string line = """{"type":"user","isMeta":true,"message":{"role":"user","content":[{"type":"text","text":"<system>"}]}}""";

        TranscriptNormalizer.Normalize(line).ShouldBeEmpty();
    }

    [Test]
    public void Invalid_blank_and_metadata_only_lines_yield_nothing()
    {
        TranscriptNormalizer.Normalize("not json").ShouldBeEmpty();
        TranscriptNormalizer.Normalize("").ShouldBeEmpty();
        TranscriptNormalizer.Normalize("""{"type":"file-history-snapshot"}""").ShouldBeEmpty();
        TranscriptNormalizer.Normalize("""{"type":"last-prompt","lastPrompt":"x"}""").ShouldBeEmpty();
    }

    // CARD-0132: only the attachment proves Claude drained the body into the conversation. The
    // queue-operation records are present as HOUSEKEEPING (CARD-0292 S3) — visible so the
    // swallowed-input watchdog can see an enqueue that never converted — but excluded from
    // activity and never confirmation: enqueue proves only that the composer accepted it, while
    // remove is ambiguous between delivery and discard.
    [Test]
    public void Queued_command_attachment_normalizes_to_a_distinct_queued_user_prompt()
    {
        var lines = QueuedCommandFixtureLines();
        var parts = lines.SelectMany(TranscriptNormalizer.Normalize).ToList();

        var queued = parts.Where(p => p.Kind == TranscriptKinds.QueuedUserPrompt).ShouldHaveSingleItem();
        queued.Text.ShouldBe("The complete completion note that Claude queued while it was busy.");
        queued.Uuid.ShouldBe("queued-command-1");
        queued.ParentUuid.ShouldBe("tool-result-1");
        queued.Timestamp.ShouldBe(DateTimeOffset.Parse("2026-08-21T17:58:06.291Z"));
        queued.Role.ShouldBe("user");

        var enqueue = TranscriptNormalizer.Normalize(lines[0])
            .ShouldHaveSingleItem("enqueue is housekeeping now, not invisible");
        enqueue.Kind.ShouldBe(TranscriptKinds.QueueEnqueue);
        var remove = TranscriptNormalizer.Normalize(lines[2]).ShouldHaveSingleItem();
        remove.Kind.ShouldBe(TranscriptKinds.QueueRemove);
        TranscriptNormalizer.Normalize(lines[4]).ShouldBeEmpty("metadata attachments stay excluded");
    }

    /// <summary>
    /// CARD-0292 S3: queue-operation records normalize to inert housekeeping rows. The wire shape
    /// (measured; fixture queued-command.jsonl and the incident session 70eb4c2d) carries no uuid
    /// — the sequence-dedupe arm handles persistence — and the timestamp is the operation's own
    /// (for enqueue, composer-accept time). CARD-0132 S2.2's rule stands: none of these is proof
    /// of submit; they exist so the non-proof is visible.
    /// </summary>
    [Test]
    [Arguments("enqueue", TranscriptKinds.QueueEnqueue)]
    [Arguments("dequeue", TranscriptKinds.QueueDequeue)]
    [Arguments("remove", TranscriptKinds.QueueRemove)]
    public void Queue_operation_records_normalize_to_housekeeping_kinds(string operation, string expectedKind)
    {
        var line =
            $$"""{"type":"queue-operation","operation":"{{operation}}","content":"Hi","timestamp":"2026-09-01T08:01:33.000Z"}""";

        var part = TranscriptNormalizer.Normalize(line).ShouldHaveSingleItem();

        part.Kind.ShouldBe(expectedKind);
        part.Text.ShouldBe("Hi");
        part.Uuid.ShouldBeNull("the wire records carry no uuid");
        part.Timestamp.ShouldBe(DateTimeOffset.Parse("2026-09-01T08:01:33.000Z"));
        part.Role.ShouldBeNull();
    }

    [Test]
    public void An_unknown_queue_operation_yields_nothing()
    {
        TranscriptNormalizer.Normalize(
                """{"type":"queue-operation","operation":"defrag","content":"x"}""")
            .ShouldBeEmpty("only the measured operations are modelled");
    }

    /// <summary>
    /// CARD-0282 pin: a fable tool_use record wrongly stamped <c>end_turn</c> is not a turn end.
    /// The tool result is still to come. Exactly one ToolCall part; no TurnEnd.
    /// </summary>
    [Test]
    public void A_tool_use_record_stamped_end_turn_yields_a_ToolCall_and_no_TurnEnd()
    {
        var parts = TranscriptNormalizer.Normalize(FableToolUseEndTurnFixtureLines()[1]);

        var call = parts.ShouldHaveSingleItem();
        call.Kind.ShouldBe(TranscriptKinds.ToolCall);
        call.ToolName.ShouldBe("ToolSearch");
        call.ApiCallId.ShouldBe("msg_011CeZ3VPvBbeuz1bhmFqSYi");
        parts.ShouldNotContain(p => p.Kind == TranscriptKinds.TurnEnd);
    }

    /// <summary>
    /// The guard must not over-trigger: a genuine terminal record with no tool_use still emits
    /// both AssistantText and TurnEnd, sharing the ApiCallId — same as before CARD-0282.
    /// </summary>
    [Test]
    [Arguments("end_turn")]
    [Arguments("stop_sequence")]
    public void A_genuine_end_of_turn_record_still_yields_a_TurnEnd(string stopReason)
    {
        var line =
            $$$"""{"type":"assistant","uuid":"u-genuine","message":{"id":"msg_genuine","role":"assistant","stop_reason":"{{{stopReason}}}","content":[{"type":"text","text":"Committed and pushed."}]}}""";

        var parts = TranscriptNormalizer.Normalize(line);

        parts.Count.ShouldBe(2);
        parts[0].Kind.ShouldBe(TranscriptKinds.AssistantText);
        parts[1].Kind.ShouldBe(TranscriptKinds.TurnEnd);
        parts[1].StopReason.ShouldBe(stopReason);
        parts[0].ApiCallId.ShouldBe("msg_genuine");
        parts[1].ApiCallId.ShouldBe(parts[0].ApiCallId);
    }

    /// <summary>
    /// CARD-0282 scoping: a max_tokens truncation mid-tool-call is a genuinely dead turn (the
    /// tool input is truncated, the tool never runs, no result will ever arrive). Suppressing
    /// ITS TurnEnd would strand the session as "working" forever — the CARD-0041 failure class.
    /// The guard is therefore end_turn-only; this record still yields ToolCall AND TurnEnd.
    /// </summary>
    [Test]
    public void A_max_tokens_truncation_mid_tool_call_still_yields_a_TurnEnd()
    {
        const string line =
            """{"type":"assistant","uuid":"u-trunc","message":{"id":"msg_trunc","role":"assistant","stop_reason":"max_tokens","content":[{"type":"tool_use","id":"toolu_trunc","name":"Bash","input":{"command":"echo truncated"}}]}}""";

        var parts = TranscriptNormalizer.Normalize(line);

        parts.Count.ShouldBe(2);
        parts[0].Kind.ShouldBe(TranscriptKinds.ToolCall);
        parts[0].ToolName.ShouldBe("Bash");
        parts[1].Kind.ShouldBe(TranscriptKinds.TurnEnd);
        parts[1].StopReason.ShouldBe("max_tokens");
        parts.ShouldAllBe(p => p.ApiCallId == "msg_trunc");
    }

    /// <summary>
    /// Accepted residual of CARD-0282 option A: the signature-only thinking sibling of a
    /// mis-stamped tool batch still yields a bare TurnEnd. Per-record it is indistinguishable
    /// from CARD-0046's legitimate split-final shape, so a future option-C (DB-level) fix has
    /// a measured base and nobody "fixes" it here by accident.
    /// </summary>
    [Test]
    public void The_sibling_thinking_record_of_a_mis_stamped_response_still_yields_a_bare_TurnEnd()
    {
        var part = TranscriptNormalizer.Normalize(FableToolUseEndTurnFixtureLines()[0]).ShouldHaveSingleItem();

        part.Kind.ShouldBe(TranscriptKinds.TurnEnd);
        part.StopReason.ShouldBe("end_turn");
        part.Text.ShouldBeNull();
        part.ApiCallId.ShouldBe("msg_011CeZ3VPvBbeuz1bhmFqSYi");
    }
}
