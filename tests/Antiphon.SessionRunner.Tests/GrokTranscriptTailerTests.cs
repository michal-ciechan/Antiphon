using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// File-driven coverage of <see cref="GrokTranscriptTailer"/> + <see cref="GrokTranscriptNormalizer"/>
/// (CARD-0080 S2). The row constants below are REAL rows captured verbatim from a real grok 1.0.5
/// session's <c>updates.jsonl</c> (<c>01a01178-bfe3-7493-b326-1785d2ebf7db</c>, the session that
/// built <c>5754e02</c>) — not invented shapes; the cancelled turn_completed is reconstructed from
/// the S1 canary's measured Esc shape (<c>GrokCanaryTests.Esc_interrupt_shape_in_updates_jsonl</c>:
/// stop_reason "cancelled", NO usage block, cancelTrigger esc), whose live capture was a pruned
/// temp session.
/// </summary>
public class GrokTranscriptTailerTests
{
    private const string Sid = "01a01178-bfe3-7493-b326-1785d2ebf7db";
    private const string PromptId = "fb469fb0-6940-476a-bc78-fdf757090144";

    private const string UserChunkRow =
        """{"timestamp":1786999676,"method":"session/update","params":{"sessionId":"01a01178-bfe3-7493-b326-1785d2ebf7db","update":{"sessionUpdate":"user_message_chunk","content":{"type":"text","text":"check antiphon if it supports grok, if not create a plan and make it support grok as a tui. and verify al ltests (same as against claude) including having a fake grok in tests which mimics real grok executable. and test"},"_meta":{"modelId":"grok-4.6","promptIndex":0}},"_meta":{"eventId":"01a01178-bfe3-7493-b326-1785d2ebf7db-2","agentTimestampMs":1786999655763}}}""";

    private const string ThoughtChunkRow =
        """{"timestamp":1786999679,"method":"session/update","params":{"sessionId":"01a01178-bfe3-7493-b326-1785d2ebf7db","update":{"sessionUpdate":"agent_thought_chunk","content":{"type":"text","text":"The user wants me to check if Antiphon supports Grok as a TUI (terminal UI agent), and if not, create a plan and implement support for Grok as a TUI. They also want tests similar to those against Clau..."}},"_meta":{"totalTokens":29277,"eventId":"01a01178-bfe3-7493-b326-1785d2ebf7db-50","agentTimestampMs":1786999677112,"promptId":"fb469fb0-6940-476a-bc78-fdf757090144","streamStartMs":1786999674711,"turnStartMs":1786999655767,"updateType":"AgentThoughtChunk","chunkId":48}}}""";

    private const string AgentChunkRow =
        """{"timestamp":1786999681,"method":"session/update","params":{"sessionId":"01a01178-bfe3-7493-b326-1785d2ebf7db","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"I'll start by checking how Antiphon currently treats agent TUIs and whether Grok is already in the picture, then plan and implement support to match Claude's test coverage."}},"_meta":{"totalTokens":29277,"eventId":"01a01178-bfe3-7493-b326-1785d2ebf7db-84","agentTimestampMs":1786999680267,"promptId":"fb469fb0-6940-476a-bc78-fdf757090144","streamStartMs":1786999674711,"turnStartMs":1786999655767,"updateType":"AgentMessageChunk","chunkId":82}}}""";

    // The second message chunk of the same turn: the real row with only text/eventId/timestamp
    // varied, proving per-promptId coalescing over more than one chunk.
    private const string AgentChunkRow2 =
        """{"timestamp":1786999682,"method":"session/update","params":{"sessionId":"01a01178-bfe3-7493-b326-1785d2ebf7db","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":" SECOND-CHUNK tail."}},"_meta":{"totalTokens":29280,"eventId":"01a01178-bfe3-7493-b326-1785d2ebf7db-85","agentTimestampMs":1786999681900,"promptId":"fb469fb0-6940-476a-bc78-fdf757090144","streamStartMs":1786999674711,"turnStartMs":1786999655767,"updateType":"AgentMessageChunk","chunkId":83}}}""";

    private const string ToolCallRow =
        """{"timestamp":1786999681,"method":"session/update","params":{"sessionId":"01a01178-bfe3-7493-b326-1785d2ebf7db","update":{"sessionUpdate":"tool_call","toolCallId":"call-bb331df7-4505-47df-822e-d2e29fd0a19c-0","title":"read_file","rawInput":{"target_file":"C:\\src\\Antiphon\\docs\\project-context.md","limit":150},"_meta":{"x.ai/tool":{"version":1,"name":"read_file","kind":"read","namespace":"grok_build","label":"Read","read_only":true}}},"_meta":{"totalTokens":40754,"eventId":"01a01178-bfe3-7493-b326-1785d2ebf7db-86","agentTimestampMs":1786999681651,"promptId":"fb469fb0-6940-476a-bc78-fdf757090144","streamStartMs":1786999674711,"turnStartMs":1786999655767,"updateType":"ToolCall","updateParams":{"toolCallId":"call-bb331df7-4505-47df-822e-d2e29fd0a19c-0","title":"read_file","kind":"Other","status":"Pending"}}}}""";

    private const string ToolCallUpdateRow =
        """{"timestamp":1786999681,"method":"session/update","params":{"sessionId":"01a01178-bfe3-7493-b326-1785d2ebf7db","update":{"sessionUpdate":"tool_call_update","toolCallId":"call-bb331df7-4505-47df-822e-d2e29fd0a19c-0","kind":"read","title":"Read `C:\\src\\Antiphon\\docs\\project-context.md`","locations":[{"path":"C:\\src\\Antiphon\\docs\\project-context.md"}],"rawInput":{"variant":"ReadFile","target_file":"C:\\src\\Antiphon\\docs\\project-context.md","limit":150},"_meta":{"x.ai/tool":{"version":1,"name":"read_file","kind":"read","namespace":"grok_build","label":"Read","read_only":true,"input":{"path":"C:\\src\\Antiphon\\docs\\project-context.md","limit":150}}}},"_meta":{"totalTokens":40754,"eventId":"01a01178-bfe3-7493-b326-1785d2ebf7db-87","agentTimestampMs":1786999681651,"promptId":"fb469fb0-6940-476a-bc78-fdf757090144","streamStartMs":1786999674711,"turnStartMs":1786999655767,"updateType":"ToolCallUpdate","updateParams":{"toolCallId":"call-bb331df7-4505-47df-822e-d2e29fd0a19c-0","status":null}}}}""";

    // CARD-0241: incident session 53a16758 lines 86 / 87 / 91, verbatim (not the 818 KB file).
    private const string AskUserQuestionToolCallRow =
        """{"timestamp":1787507827,"method":"session/update","params":{"sessionId":"53a16758-ab46-4f19-b955-3dc705680206","update":{"sessionUpdate":"tool_call","toolCallId":"call-1a938f13-b2cd-422d-940c-a3f9d273d2de-25","title":"ask_user_question","rawInput":{"questions":[{"question":"CARD-0158 build is clear from the plan. Proceeding with S1 (disarm Debug EscalateAfterMinutes) + S2 (historical fixture pin tests). Any preference before I start?","options":[{"label":"Proceed as planned (Recommended)","description":"Implement S1+S2 exactly as the plan writes; rebase/merge/restart/close yourself."},{"label":"Hold - I have a change","description":"Wait; I will clarify scope before you edit."}]}]},"_meta":{"x.ai/tool":{"version":1,"name":"ask_user_question","kind":"ask_user","namespace":"grok_build","label":"Ask User","read_only":true}}},"_meta":{"totalTokens":83185,"eventId":"53a16758-ab46-4f19-b955-3dc705680206-380","agentTimestampMs":1787507827170,"promptId":"08600b09-c208-4059-b5dc-c4042f2133db","streamStartMs":1787507816149,"turnStartMs":1787507754053,"updateType":"ToolCall","updateParams":{"toolCallId":"call-1a938f13-b2cd-422d-940c-a3f9d273d2de-25","title":"ask_user_question","kind":"Other","status":"Pending"}}}}""";

    private const string AskUserQuestionRenderingUpdateRow =
        """{"timestamp":1787507827,"method":"session/update","params":{"sessionId":"53a16758-ab46-4f19-b955-3dc705680206","update":{"sessionUpdate":"tool_call_update","toolCallId":"call-1a938f13-b2cd-422d-940c-a3f9d273d2de-25","kind":"other","title":"Ask: CARD-0158 build is clear from the plan. Proceeding with S1 (disarm Debug EscalateAfterMinutes) + S2 (historical fixture pin tests). Any preference before I start?","locations":[],"rawInput":{"variant":"AskUserQuestion","questions":[{"question":"CARD-0158 build is clear from the plan. Proceeding with S1 (disarm Debug EscalateAfterMinutes) + S2 (historical fixture pin tests). Any preference before I start?","options":[{"label":"Proceed as planned (Recommended)","description":"Implement S1+S2 exactly as the plan writes; rebase/merge/restart/close yourself."},{"label":"Hold - I have a change","description":"Wait; I will clarify scope before you edit."}],"multiSelect":null}]},"_meta":{"x.ai/tool":{"version":1,"name":"ask_user_question","kind":"ask_user","namespace":"grok_build","label":"Ask User","read_only":true}}},"_meta":{"totalTokens":83185,"eventId":"53a16758-ab46-4f19-b955-3dc705680206-381","agentTimestampMs":1787507827170,"promptId":"08600b09-c208-4059-b5dc-c4042f2133db","streamStartMs":1787507816149,"turnStartMs":1787507754053,"updateType":"ToolCallUpdate","updateParams":{"toolCallId":"call-1a938f13-b2cd-422d-940c-a3f9d273d2de-25","status":null}}}}""";

    private const string AskUserQuestionCompletedUpdateRow =
        """{"timestamp":1787509580,"method":"session/update","params":{"sessionId":"53a16758-ab46-4f19-b955-3dc705680206","update":{"sessionUpdate":"tool_call_update","toolCallId":"call-1a938f13-b2cd-422d-940c-a3f9d273d2de-25","status":"completed","content":[{"type":"content","content":{"type":"text","text":"User has answered your questions: \"CARD-0158 build is clear from the plan. Proceeding with S1 (disarm Debug EscalateAfterMinutes) + S2 (historical fixture pin tests). Any preference before I start?\"=\"Proceed as planned (Recommended)\". You can now continue with the user's answers in mind."}}],"rawOutput":{"type":"AskUserQuestion","UserAnswered":{"message":"User has answered your questions: \"CARD-0158 build is clear from the plan. Proceeding with S1 (disarm Debug EscalateAfterMinutes) + S2 (historical fixture pin tests). Any preference before I start?\"=\"Proceed as planned (Recommended)\". You can now continue with the user's answers in mind."}}},"_meta":{"totalTokens":87307,"eventId":"53a16758-ab46-4f19-b955-3dc705680206-385","agentTimestampMs":1787509579151,"promptId":"08600b09-c208-4059-b5dc-c4042f2133db","streamStartMs":1787507816149,"turnStartMs":1787507754053,"updateType":"ToolCallUpdate","updateParams":{"toolCallId":"call-1a938f13-b2cd-422d-940c-a3f9d273d2de-25","status":"Completed"}}}}""";

    // Measured completed-update shape of a non-question tool (incident lines 88–90): status=completed,
    // file-body content. CARD-2449: an ordinary ToolResult (ToolName null). Its _meta now sits inside params, where
    // every real row carries eventId (it was at the root, so the row had no uuid).
    private const string ReadFileCompletedUpdateRow =
        """{"timestamp":1786999682,"method":"session/update","params":{"sessionId":"01a01178-bfe3-7493-b326-1785d2ebf7db","update":{"sessionUpdate":"tool_call_update","toolCallId":"call-bb331df7-4505-47df-822e-d2e29fd0a19c-0","status":"completed","content":[{"type":"content","content":{"type":"text","text":"# project-context.md\nAntiphon agent context"}}]},"_meta":{"eventId":"01a01178-bfe3-7493-b326-1785d2ebf7db-90","agentTimestampMs":1786999682651,"promptId":"fb469fb0-6940-476a-bc78-fdf757090144"}}}""";

    private const string SessionRecapRow =
        """{"timestamp":1787002204,"method":"_x.ai/session/update","params":{"sessionId":"01a01178-bfe3-7493-b326-1785d2ebf7db","update":{"sessionUpdate":"session_recap","summary":"We added Grok as a first-class Antiphon TUI (`AgentKind.Grok`, `RunnerGrokAdapter`, FakeGrok tests) and pushed `5754e02` to master.","auto":true},"_meta":{"eventId":"01a01178-bfe3-7493-b326-1785d2ebf7db-5518","agentTimestampMs":1787002204891}}}""";

    private const string TaskBackgroundedRow =
        """{"timestamp":1787000865,"method":"_x.ai/session/update","params":{"sessionId":"01a01178-bfe3-7493-b326-1785d2ebf7db","update":{"sessionUpdate":"task_backgrounded","tool_call_id":"call-ef3457af-19ef-4cf2-84bb-20262c0a0d6f-208","task_id":"call-ef3457af-19ef-4cf2-84bb-20262c0a0d6f-208","command":"dotnet build","cwd":"C:\\src\\Antiphon","output_file":"C:\\Users\\lndco\\.grok\\sessions\\x\\terminal\\t.log","description":"Build test projects isolated"},"_meta":{"eventId":"01a01178-bfe3-7493-b326-1785d2ebf7db-2753","agentTimestampMs":1787000865617}}}""";

    private const string TurnCompletedRow =
        """{"timestamp":1787001911,"method":"_x.ai/session/update","params":{"sessionId":"01a01178-bfe3-7493-b326-1785d2ebf7db","update":{"sessionUpdate":"turn_completed","prompt_id":"fb469fb0-6940-476a-bc78-fdf757090144","stop_reason":"end_turn","usage":{"inputTokens":18747424,"outputTokens":70713,"totalTokens":18818137,"cachedReadTokens":18482432,"cacheCreationTokens":0,"reasoningTokens":62843,"modelCalls":103,"apiDurationMs":1273834,"costUsdTicks":26753525600,"modelUsage":{"grok-4.6-build":{"inputTokens":18747424,"outputTokens":70713,"totalTokens":18818137,"cachedReadTokens":18482432,"cacheCreationTokens":0,"reasoningTokens":62843,"modelCalls":103,"apiDurationMs":1273834,"costUsdTicks":26753525600}},"numTurns":103}},"_meta":{"eventId":"01a01178-bfe3-7493-b326-1785d2ebf7db-5081","agentTimestampMs":1787001911643}}}""";

    // The measured Esc shape (S1): stop_reason "cancelled", NO usage, cancelTrigger esc — and the
    // measured file-order hazard: a trailing agent chunk (eventId N-46) was written AFTER this row
    // (N-47) with an EARLIER agentTimestampMs.
    private const string CancelledTurnCompletedRow =
        """{"timestamp":1786999900,"method":"_x.ai/session/update","params":{"sessionId":"01a01178-bfe3-7493-b326-1785d2ebf7db","update":{"sessionUpdate":"turn_completed","prompt_id":"fb469fb0-6940-476a-bc78-fdf757090144","stop_reason":"cancelled","_meta":{"cancelTrigger":"esc","cancellationCategory":"MidTurnAbort"}},"_meta":{"eventId":"01a01178-bfe3-7493-b326-1785d2ebf7db-47","agentTimestampMs":1786999900500}}}""";

    private const string TrailingChunkAfterCancelRow =
        """{"timestamp":1786999900,"method":"session/update","params":{"sessionId":"01a01178-bfe3-7493-b326-1785d2ebf7db","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"a fragment that streamed past the cancel"}},"_meta":{"totalTokens":123,"eventId":"01a01178-bfe3-7493-b326-1785d2ebf7db-46","agentTimestampMs":1786999900100,"promptId":"fb469fb0-6940-476a-bc78-fdf757090144","streamStartMs":1786999890000,"turnStartMs":1786999880000,"updateType":"AgentMessageChunk","chunkId":46}}}""";

    [Test]
    public async Task Real_turn_rows_normalize_to_UserPrompt_ToolCall_coalesced_text_and_TurnEnd()
    {
        var (dir, path) = TempUpdatesPath();
        var hub = new SessionRunnerEventHub();
        var sessionId = Guid.NewGuid();
        var tailer = new GrokTranscriptTailer(
            sessionId, path, hub, NullLogger.Instance, pollInterval: TimeSpan.FromMilliseconds(50));
        tailer.Start();
        try
        {
            // The file is created lazily at the first submit (measured ~1.1s after Enter) — the
            // tailer must start against a missing file and pick it up when it appears.
            await Task.Delay(150);
            tailer.Snapshot().Entries.ShouldBeEmpty("no file yet — nothing to ingest");

            await AppendRowsAsync(path,
                UserChunkRow, ThoughtChunkRow, AgentChunkRow, ToolCallRow, ToolCallUpdateRow,
                TaskBackgroundedRow, AgentChunkRow2, TurnCompletedRow, SessionRecapRow);

            var entries = await PollForEntriesAsync(tailer, want: 6, TimeSpan.FromSeconds(10));
            entries.Select(e => e.Kind).ShouldBe(
            [
                TranscriptKinds.UserPrompt,   // immediate
                TranscriptKinds.Thinking,     // CARD-0159 S4: tool_call closes the current segment
                TranscriptKinds.AssistantText,
                TranscriptKinds.ToolCall,
                TranscriptKinds.AssistantText, // post-tool segment, flushed by turn_completed
                TranscriptKinds.TurnEnd,
            ]);

            var user = entries[0];
            user.Text.ShouldStartWith("check antiphon if it supports grok");
            user.Uuid.ShouldBe($"{Sid}-2");
            user.Role.ShouldBe("user");
            user.Timestamp.ShouldBe(DateTimeOffset.FromUnixTimeMilliseconds(1786999655763));

            var tool = entries[3];
            tool.ToolName.ShouldBe("read_file");
            tool.ToolUseId.ShouldBe("call-bb331df7-4505-47df-822e-d2e29fd0a19c-0");
            tool.ToolInput.ShouldNotBeNull();
            tool.ToolInput.ShouldContain("project-context.md");

            var firstText = entries[2];
            firstText.Text.ShouldBe(
                "I'll start by checking how Antiphon currently treats agent TUIs and whether Grok is "
                + "already in the picture, then plan and implement support to match Claude's test "
                + "coverage.");
            firstText.Uuid.ShouldBe($"{Sid}-84", "the coalesced part keeps the FIRST chunk's eventId");
            firstText.ApiCallId.ShouldBe($"{PromptId}:0");

            var lastText = entries[4];
            lastText.Text.ShouldBe(" SECOND-CHUNK tail.");
            lastText.ApiCallId.ShouldBe($"{PromptId}:1");

            var end = entries[5];
            end.StopReason.ShouldBe("end_turn");
            end.Uuid.ShouldBe($"{Sid}-5081");
            end.ApiCallId.ShouldBe($"{PromptId}:1",
                "turn_completed stamps the LAST segment's id so CARD-0046's final message is the closing response");
            lastText.ApiCallId.ShouldBe(end.ApiCallId);
            end.InputTokens.ShouldBe(18747424);
            end.OutputTokens.ShouldBe(70713);
            end.CacheReadTokens.ShouldBe(18482432);
            end.CacheCreationTokens.ShouldBe(0);
            end.ModelCalls.ShouldBe(103);
            end.Model.ShouldBe("grok-4.6-build");

            // The lockstep working rule reads this turn as proven idle.
            TranscriptWorkingState.IsProvenIdle(entries).ShouldBeTrue();
        }
        finally
        {
            await tailer.DisposeAsync();
            BestEffortDelete(dir);
        }
    }

    [Test]
    public void Incident_ask_user_question_opening_is_a_ToolCall_named_ask_user_question()
    {
        var n = new GrokTranscriptNormalizer();
        var parts = n.Normalize(AskUserQuestionToolCallRow);
        var call = parts.ShouldHaveSingleItem();
        call.Kind.ShouldBe(TranscriptKinds.ToolCall);
        call.ToolName.ShouldBe(GrokQuestionTool.AskUserQuestionName);
        call.ToolUseId.ShouldBe("call-1a938f13-b2cd-422d-940c-a3f9d273d2de-25");
    }

    [Test]
    public void Incident_ask_user_question_rendering_update_emits_nothing()
    {
        var n = new GrokTranscriptNormalizer();
        n.Normalize(AskUserQuestionToolCallRow);
        n.Normalize(AskUserQuestionRenderingUpdateRow).ShouldBeEmpty();
    }

    [Test]
    public void Incident_completed_question_update_is_a_ToolResult_containing_the_option_label()
    {
        var n = new GrokTranscriptNormalizer();
        n.Normalize(AskUserQuestionToolCallRow);
        n.Normalize(AskUserQuestionRenderingUpdateRow);
        var parts = n.Normalize(AskUserQuestionCompletedUpdateRow);
        var result = parts.ShouldHaveSingleItem();
        result.Kind.ShouldBe(TranscriptKinds.ToolResult);
        result.ToolName.ShouldBe(GrokQuestionTool.AskUserQuestionName);
        result.ToolUseId.ShouldBe("call-1a938f13-b2cd-422d-940c-a3f9d273d2de-25");
        var text = result.Text.ShouldNotBeNull();
        text.ShouldContain("Proceed as planned (Recommended)");
        text.ShouldStartWith(GrokQuestionTool.CompletedAnswerPrefix);
    }

    // ------------------------------------------------------------------ CARD-2449 ordinary tool results

    // FX-6: server2 /state/grok/sessions/%2Fwork%2Fworktrees%2Fws-11/4c16baef-13db-49b6-b179-099476d7d201/updates.jsonl
    // lines 97 (the opening tool_call) and 105 (its failed update), verbatim.
    private const string ListDirToolCallRow =
        """{"timestamp":1796887292,"method":"session/update","params":{"sessionId":"4c16baef-13db-49b6-b179-099476d7d201","update":{"sessionUpdate":"tool_call","toolCallId":"call-0f4afe9d-64fa-4e67-bdc9-cee541f85c69-19","title":"list_dir","rawInput":{"target_directory":"/work/worktrees/ws-11/docs/cards"},"_meta":{"x.ai/tool":{"version":1,"name":"list_dir","kind":"list","namespace":"grok_build","label":"List Files","read_only":true}}},"_meta":{"totalTokens":64613,"eventId":"4c16baef-13db-49b6-b179-099476d7d201-455","agentTimestampMs":1796887283697,"promptId":"835b9f06-a16e-4a52-a85a-0849f1d2499d","streamStartMs":1796887279525,"turnStartMs":1796887149711,"updateType":"ToolCall","updateParams":{"toolCallId":"call-0f4afe9d-64fa-4e67-bdc9-cee541f85c69-19","title":"list_dir","kind":"Other","status":"Pending"}}}}""";

    private const string ListDirFailedUpdateRow =
        """{"timestamp":1796887292,"method":"session/update","params":{"sessionId":"4c16baef-13db-49b6-b179-099476d7d201","update":{"sessionUpdate":"tool_call_update","toolCallId":"call-0f4afe9d-64fa-4e67-bdc9-cee541f85c69-19","status":"failed","rawOutput":{"type":"ListDir","NotFound":"Error: /work/worktrees/ws-11/docs/cards does not exist.\nNote: your current working directory is /work/worktrees/ws-11"}},"_meta":{"totalTokens":64613,"eventId":"4c16baef-13db-49b6-b179-099476d7d201-464","agentTimestampMs":1796887284106,"promptId":"835b9f06-a16e-4a52-a85a-0849f1d2499d","streamStartMs":1796887279525,"turnStartMs":1796887149711,"updateType":"ToolCallUpdate","updateParams":{"toolCallId":"call-0f4afe9d-64fa-4e67-bdc9-cee541f85c69-19","status":"Failed"}}}}""";

    private const string ReadFileCallIdA = "call-bb331df7-4505-47df-822e-d2e29fd0a19c-0";
    private const string ReadFileCallIdB = "call-bb331df7-4505-47df-822e-d2e29fd0a19c-1";
    private const string C2449TruncationMarker = "…[truncated]";

    // Call B: the real read_file rows with only the toolCallId and eventId varied.
    private static string ToolCallRowB() => ToolCallRow
        .Replace(ReadFileCallIdA, ReadFileCallIdB, StringComparison.Ordinal)
        .Replace($"{Sid}-86", $"{Sid}-87", StringComparison.Ordinal);

    private static string ReadFileCompletedUpdateRowB() => ReadFileCompletedUpdateRow
        .Replace(ReadFileCallIdA, ReadFileCallIdB, StringComparison.Ordinal)
        .Replace($"{Sid}-90", $"{Sid}-91", StringComparison.Ordinal);

    private static string ReadFileCompletedUpdateWithText(string text)
    {
        var row = JsonNode.Parse(ReadFileCompletedUpdateRow)!;
        row["params"]!["update"]!["content"]![0]!["content"]!["text"] = text;
        return row.ToJsonString();
    }

    /// <summary>CARD-2449 V-6 (replaces Completed_read_file_update_is_not_a_ToolResult): an ordinary completed update is a ToolResult.</summary>
    [Test]
    public void C2449_Grok_completed_read_file_update_is_a_ToolResult()
    {
        var n = new GrokTranscriptNormalizer();
        n.Normalize(ToolCallRow).Select(p => p.Kind).ShouldBe([TranscriptKinds.ToolCall]);

        var result = n.Normalize(ReadFileCompletedUpdateRow).ShouldHaveSingleItem();
        result.Kind.ShouldBe(TranscriptKinds.ToolResult);
        result.ToolUseId.ShouldBe(ReadFileCallIdA);
        result.Text.ShouldBe("# project-context.md\nAntiphon agent context");
        result.ToolName.ShouldBeNull();
        result.ToolIsError.ShouldBe(false);
        result.Uuid.ShouldBe($"{Sid}-90");
        result.Role.ShouldBe("user");
    }

    /// <summary>CARD-2449 V-7 (FX-6): a failed update is an error ToolResult carrying the raw output.</summary>
    [Test]
    public void C2449_Grok_failed_update_is_an_error_ToolResult()
    {
        var n = new GrokTranscriptNormalizer();
        n.Normalize(ListDirToolCallRow).Select(p => p.Kind).ShouldBe([TranscriptKinds.ToolCall]);

        var result = n.Normalize(ListDirFailedUpdateRow).ShouldHaveSingleItem();
        result.Kind.ShouldBe(TranscriptKinds.ToolResult);
        result.ToolIsError.ShouldBe(true);
        result.Text.ShouldNotBeNull().ShouldContain("does not exist");
        result.ToolUseId.ShouldBe("call-0f4afe9d-64fa-4e67-bdc9-cee541f85c69-19");
    }

    /// <summary>
    /// CARD-2449 V-8: a result is held while another call of the turn is still open, so the deadline tail stays a
    /// ToolCall; the last completion emits the held results first, in arrival order.
    /// </summary>
    [Test]
    public void C2449_Grok_result_is_held_while_another_call_is_open()
    {
        var n = new GrokTranscriptNormalizer();
        n.Normalize(ToolCallRow);
        n.Normalize(ToolCallRowB());

        n.Normalize(ReadFileCompletedUpdateRow).ShouldBeEmpty("A completes while B is still open");

        var parts = n.Normalize(ReadFileCompletedUpdateRowB());
        parts.Select(p => (p.Kind, p.ToolUseId, p.Uuid)).ShouldBe(
        [
            (TranscriptKinds.ToolResult, ReadFileCallIdA, $"{Sid}-90"),
            (TranscriptKinds.ToolResult, ReadFileCallIdB, $"{Sid}-91"),
        ]);
    }

    /// <summary>
    /// CARD-2449 V-9: turn_completed emits a held result before its TurnEnd, and a result arriving after the turn
    /// ended (its call no longer open) emits nothing.
    /// </summary>
    [Test]
    public void C2449_Grok_held_result_precedes_TurnEnd_and_a_late_result_is_dropped()
    {
        var n = new GrokTranscriptNormalizer();
        n.Normalize(ToolCallRow);
        n.Normalize(ToolCallRowB());
        n.Normalize(ReadFileCompletedUpdateRow);

        var end = n.Normalize(TurnCompletedRow).ToList();
        var result = end.Where(p => p.Kind == TranscriptKinds.ToolResult).ShouldHaveSingleItem();
        result.ToolUseId.ShouldBe(ReadFileCallIdA);
        end.IndexOf(result).ShouldBeLessThan(end.FindIndex(p => p.Kind == TranscriptKinds.TurnEnd));

        n.Normalize(ReadFileCompletedUpdateRowB()).ShouldBeEmpty("B completes after its turn ended");
    }

    /// <summary>CARD-2449 V-10a: ordinary result text is capped at 4,000 characters plus the marker, as Claude's is.</summary>
    [Test]
    public void C2449_Grok_result_text_is_capped_like_Claude()
    {
        var n = new GrokTranscriptNormalizer();
        n.Normalize(ToolCallRow);

        var result = n.Normalize(ReadFileCompletedUpdateWithText(new string('x', 10_000))).ShouldHaveSingleItem();
        var text = result.Text.ShouldNotBeNull();
        text.ShouldEndWith(C2449TruncationMarker);
        text.Length.ShouldBe(4_000 + C2449TruncationMarker.Length);
    }

    /// <summary>CARD-2449 V-10b: ordinary output that starts with the answer prefix can never be a confirm candidate.</summary>
    [Test]
    public void C2449_Grok_result_starting_with_the_answer_prefix_cannot_confirm()
    {
        var n = new GrokTranscriptNormalizer();
        n.Normalize(ToolCallRow);

        var result = n.Normalize(ReadFileCompletedUpdateWithText(GrokQuestionTool.CompletedAnswerPrefix + " ls"))
            .ShouldHaveSingleItem();
        result.Kind.ShouldBe(TranscriptKinds.ToolResult);
        result.Text.ShouldNotBeNull().ShouldContain(" ls");
        GrokQuestionTool.IsConfirmingResult(result.ToolName, result.Text).ShouldBeFalse();
    }

    [Test]
    public void Completed_question_update_without_an_opening_call_is_skipped()
    {
        // The completed row has empty title / no _meta; without the map it cannot be recognized.
        new GrokTranscriptNormalizer()
            .Normalize(AskUserQuestionCompletedUpdateRow)
            .ShouldBeEmpty();
    }

    [Test]
    public void a_tool_call_closes_the_message_segment()
    {
        var n = new GrokTranscriptNormalizer();
        var parts = new List<TranscriptPart>();
        foreach (var row in new[] { UserChunkRow, AgentChunkRow, ToolCallRow, AgentChunkRow2, TurnCompletedRow })
            parts.AddRange(n.Normalize(row));

        var texts = parts.Where(p => p.Kind == TranscriptKinds.AssistantText).ToList();
        texts.Count.ShouldBe(2, "text → tool → text are two segments, not one coalesced row");
        texts[0].ApiCallId.ShouldBe($"{PromptId}:0");
        texts[1].ApiCallId.ShouldBe($"{PromptId}:1");
        texts[0].Text.ShouldNotContain("SECOND-CHUNK");
        texts[1].Text.ShouldContain("SECOND-CHUNK");
    }

    [Test]
    public void turn_completed_carries_the_last_segments_id()
    {
        var n = new GrokTranscriptNormalizer();
        TranscriptPart? end = null;
        foreach (var row in new[] { UserChunkRow, AgentChunkRow, ToolCallRow, AgentChunkRow2, TurnCompletedRow })
        {
            foreach (var part in n.Normalize(row))
            {
                if (part.Kind == TranscriptKinds.TurnEnd)
                    end = part;
            }
        }

        end.ShouldNotBeNull();
        end.Value.ApiCallId.ShouldBe($"{PromptId}:1");
        end.Value.InputTokens.ShouldBe(18747424, "usage stays on the TurnEnd row");
    }

    [Test]
    public void Regular_turn_completed_TurnEnd_is_strictly_later_than_its_immediate_activity()
    {
        // CARD-0267: Grok emits turn end at a timestamp strictly later than preceding activity,
        // unlike Claude's same-record pair. A future format change that collapsed this to equal
        // timestamps would reopen the CARD-0264 equal-timestamp defeat shape.
        var n = new GrokTranscriptNormalizer();
        var parts = new List<TranscriptPart>();
        foreach (var row in new[] { UserChunkRow, AgentChunkRow, ToolCallRow, AgentChunkRow2, TurnCompletedRow })
            parts.AddRange(n.Normalize(row));

        var endIndex = parts.FindIndex(p => p.Kind == TranscriptKinds.TurnEnd);
        endIndex.ShouldBeGreaterThan(0);
        var previous = parts[endIndex - 1];
        previous.Kind.ShouldBe(TranscriptKinds.AssistantText);
        parts[endIndex].Timestamp.ShouldNotBeNull();
        previous.Timestamp.ShouldNotBeNull();
        parts[endIndex].Timestamp!.Value.ShouldBeGreaterThan(
            previous.Timestamp!.Value,
            "TurnEnd timestamp must be strictly later than the preceding AssistantText, not merely >=");
    }

    [Test]
    public async Task Cancelled_turn_is_a_TurnEnd_and_a_trailing_out_of_order_chunk_still_lands()
    {
        var (dir, path) = TempUpdatesPath();
        var hub = new SessionRunnerEventHub();
        var tailer = new GrokTranscriptTailer(
            Guid.NewGuid(), path, hub, NullLogger.Instance, pollInterval: TimeSpan.FromMilliseconds(50));
        tailer.Start();
        try
        {
            // Measured file order of an interrupted turn: the cancelled turn_completed lands
            // BEFORE a final agent chunk of the same turn (eventIds N-47 then N-46).
            await AppendRowsAsync(path,
                UserChunkRow, CancelledTurnCompletedRow, TrailingChunkAfterCancelRow);

            var entries = await PollForEntriesAsync(tailer, want: 3, TimeSpan.FromSeconds(10));
            entries.Select(e => e.Kind).ShouldBe(
                [TranscriptKinds.UserPrompt, TranscriptKinds.TurnEnd, TranscriptKinds.AssistantText]);

            var end = entries[1];
            end.StopReason.ShouldBe("cancelled", "an Esc interrupt is an EXPLICIT turn end for Grok");
            end.InputTokens.ShouldBeNull("a cancelled stop carries no usage block");
            end.ModelCalls.ShouldBeNull();
            end.Model.ShouldBeNull();

            // The trailing chunk is emitted rather than held for a flush that never comes, and its
            // own timestamp PRECEDES the TurnEnd's — which is what the server/client working rules'
            // timestamp override ranks, so the session still reads idle despite the sequence order.
            var trailing = entries[2];
            trailing.Text.ShouldBe("a fragment that streamed past the cancel");
            trailing.ApiCallId.ShouldBe(PromptId);
            trailing.Timestamp!.Value.ShouldBeLessThan(end.Timestamp!.Value);

            // Documented, deliberate divergence: the runner-side mirror is sequence-only (no
            // timestamp override), so it reads NOT-proven-idle here. That is the conservative
            // direction — its only consumer, the CPU watchdog, WITHHOLDS a kill it cannot prove.
            TranscriptWorkingState.IsProvenIdle(entries).ShouldBeFalse();
        }
        finally
        {
            await tailer.DisposeAsync();
            BestEffortDelete(dir);
        }
    }

    [Test]
    public async Task A_half_written_trailing_line_is_held_until_its_newline_arrives()
    {
        var (dir, path) = TempUpdatesPath();
        var hub = new SessionRunnerEventHub();
        var tailer = new GrokTranscriptTailer(
            Guid.NewGuid(), path, hub, NullLogger.Instance, pollInterval: TimeSpan.FromMilliseconds(50));
        tailer.Start();
        try
        {
            Directory.CreateDirectory(dir);
            var split = UserChunkRow.Length / 2;
            await File.AppendAllTextAsync(path, UserChunkRow[..split]);
            await Task.Delay(300);
            tailer.Snapshot().Entries.ShouldBeEmpty("a row grok is still appending is not ours to read yet");

            await File.AppendAllTextAsync(path, UserChunkRow[split..] + "\n");
            var entries = await PollForEntriesAsync(tailer, want: 1, TimeSpan.FromSeconds(10));
            entries[0].Kind.ShouldBe(TranscriptKinds.UserPrompt);
            entries[0].Text.ShouldStartWith("check antiphon");
        }
        finally
        {
            await tailer.DisposeAsync();
            BestEffortDelete(dir);
        }
    }

    [Test]
    public async Task A_retail_from_offset_zero_reproduces_identical_sequences_and_uuids()
    {
        var (dir, path) = TempUpdatesPath();
        var hub = new SessionRunnerEventHub();
        var sessionId = Guid.NewGuid();
        await AppendRowsAsync(path,
            UserChunkRow, ThoughtChunkRow, AgentChunkRow, ToolCallRow, AgentChunkRow2, TurnCompletedRow);

        try
        {
            IReadOnlyList<RunnerTranscriptEvent> first, second;
            await using (var tailer = new GrokTranscriptTailer(
                sessionId, path, hub, NullLogger.Instance, pollInterval: TimeSpan.FromMilliseconds(50)))
            {
                tailer.Start();
                first = await PollForEntriesAsync(tailer, want: 5, TimeSpan.FromSeconds(10));
            }

            // A runner restart re-tails from offset 0; the server dedupes on (SessionId, Uuid),
            // which only works if the replay is byte-for-byte deterministic.
            await using (var retailer = new GrokTranscriptTailer(
                sessionId, path, hub, NullLogger.Instance, pollInterval: TimeSpan.FromMilliseconds(50)))
            {
                retailer.Start();
                second = await PollForEntriesAsync(retailer, want: 5, TimeSpan.FromSeconds(10));
            }

            second.Select(e => (e.Sequence, e.Kind, e.Uuid, e.Text))
                .ShouldBe(first.Select(e => (e.Sequence, e.Kind, e.Uuid, e.Text)));
        }
        finally
        {
            BestEffortDelete(dir);
        }
    }

    [Test]
    public async Task Child_exit_flushes_streamed_text_without_synthesizing_a_TurnEnd()
    {
        var (dir, path) = TempUpdatesPath();
        var hub = new SessionRunnerEventHub();
        var tailer = new GrokTranscriptTailer(
            Guid.NewGuid(), path, hub, NullLogger.Instance, pollInterval: TimeSpan.FromMilliseconds(50));
        tailer.Start();
        try
        {
            // A turn that died mid-stream: chunks, no turn_completed, then the child exits.
            await AppendRowsAsync(path, UserChunkRow, AgentChunkRow);
            await PollForEntriesAsync(tailer, want: 1, TimeSpan.FromSeconds(10));

            tailer.NotifyChildExited();

            // ChildExitSettle is 3s; the flush emits the accumulated text but NO TurnEnd — ending
            // an abandoned turn is the relaunch path's SessionRestartBoundary's job.
            var entries = await PollForEntriesAsync(tailer, want: 2, TimeSpan.FromSeconds(10));
            entries.Select(e => e.Kind).ShouldBe(
                [TranscriptKinds.UserPrompt, TranscriptKinds.AssistantText]);
            entries.ShouldNotContain(e => e.Kind == TranscriptKinds.TurnEnd);
        }
        finally
        {
            await tailer.DisposeAsync();
            BestEffortDelete(dir);
        }
    }

    // Verbatim rows from session 1636e434-b4bc-4743-ae39-9381bd83a2cc (grok 1.0.5, CARD-0157).
    private const string CompactSid = "1636e434-b4bc-4743-ae39-9381bd83a2cc";
    private const string CompactionCheckpointRow =
        """{"timestamp":1787167460,"method":"_x.ai/session/update","params":{"sessionId":"1636e434-b4bc-4743-ae39-9381bd83a2cc","update":{"sessionUpdate":"compaction_checkpoint","checkpoint_id":"8016d019-65b3-4023-9882-52aa2b88e92f","prompt_index_at_compaction":1,"checkpoint_file":"compaction_checkpoints/8016d019-65b3-4023-9882-52aa2b88e92f.json","schema_version":1,"created_at":"2026-08-19T19:24:20.583418700+00:00"},"_meta":{"eventId":"1636e434-b4bc-4743-ae39-9381bd83a2cc-1549","agentTimestampMs":1787167460583}}}""";
    private const string AutoCompactCompletedRow =
        """{"timestamp":1787167460,"method":"_x.ai/session/update","params":{"sessionId":"1636e434-b4bc-4743-ae39-9381bd83a2cc","update":{"sessionUpdate":"auto_compact_completed","tokens_before":106112,"tokens_after":34833,"summary_preview":null},"_meta":{"eventId":"1636e434-b4bc-4743-ae39-9381bd83a2cc-1550","agentTimestampMs":1787167460583}}}""";
    private const string AutoCompactCompletedNoTokensRow =
        """{"timestamp":1787167460,"method":"_x.ai/session/update","params":{"sessionId":"1636e434-b4bc-4743-ae39-9381bd83a2cc","update":{"sessionUpdate":"auto_compact_completed","summary_preview":null},"_meta":{"eventId":"1636e434-b4bc-4743-ae39-9381bd83a2cc-1550","agentTimestampMs":1787167460583}}}""";
    // Same pair fakegrok emits for a typed /compact (CARD-0157 S2).
    private const string FakeGrokCheckpointRow =
        """{"timestamp":1787167460,"method":"_x.ai/session/update","params":{"sessionId":"fakegrok-compact","update":{"sessionUpdate":"compaction_checkpoint","checkpoint_id":"aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee","prompt_index_at_compaction":1,"checkpoint_file":"compaction_checkpoints/aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee.json","schema_version":1,"created_at":"2026-08-19T19:24:20.0000000+00:00"},"_meta":{"eventId":"fakegrok-compact-1","agentTimestampMs":1787167460583}}}""";
    private const string FakeGrokAutoCompactRow =
        """{"timestamp":1787167460,"method":"_x.ai/session/update","params":{"sessionId":"fakegrok-compact","update":{"sessionUpdate":"auto_compact_completed","tokens_before":106112,"tokens_after":34833,"summary_preview":null},"_meta":{"eventId":"fakegrok-compact-2","agentTimestampMs":1787167460583}}}""";

    [Test]
    public async Task Real_auto_compact_completed_is_a_usage_bearing_auto_CompactBoundary()
    {
        var (dir, path) = TempUpdatesPath();
        var tailer = new GrokTranscriptTailer(
            Guid.NewGuid(), path, new SessionRunnerEventHub(), NullLogger.Instance,
            pollInterval: TimeSpan.FromMilliseconds(50));
        tailer.Start();
        try
        {
            await AppendRowsAsync(path, AutoCompactCompletedRow);
            var entries = await PollForEntriesAsync(tailer, want: 1, TimeSpan.FromSeconds(10));
            entries.ShouldHaveSingleItem();
            var boundary = entries[0];
            boundary.Kind.ShouldBe(TranscriptKinds.CompactBoundary);
            var text = boundary.Text.ShouldNotBeNull();
            text.ShouldContain("(auto)");
            text.ShouldContain("106112 -> 34833");
            text.ShouldNotContain("(manual)");
            boundary.InputTokens.ShouldBe(34833);
            boundary.OutputTokens.ShouldBeNull();
            boundary.CacheReadTokens.ShouldBeNull();
            boundary.CacheCreationTokens.ShouldBeNull();
            boundary.Uuid.ShouldBe($"{CompactSid}-1550");
            boundary.Timestamp.ShouldBe(DateTimeOffset.FromUnixTimeMilliseconds(1787167460583));
            entries.ShouldNotContain(e => e.Kind == TranscriptKinds.TurnEnd);
            TranscriptKinds.IsManualCompactBoundary(boundary.Kind, boundary.Text).ShouldBeFalse();
        }
        finally
        {
            await tailer.DisposeAsync();
            BestEffortDelete(dir);
        }
    }

    [Test]
    public async Task Real_compaction_checkpoint_emits_zero_parts()
    {
        var (dir, path) = TempUpdatesPath();
        var tailer = new GrokTranscriptTailer(
            Guid.NewGuid(), path, new SessionRunnerEventHub(), NullLogger.Instance,
            pollInterval: TimeSpan.FromMilliseconds(50));
        tailer.Start();
        try
        {
            await AppendRowsAsync(path, CompactionCheckpointRow);
            await Task.Delay(400);
            tailer.Snapshot().Entries.ShouldBeEmpty();
        }
        finally
        {
            await tailer.DisposeAsync();
            BestEffortDelete(dir);
        }
    }

    [Test]
    public async Task Tokens_less_auto_compact_completed_is_a_plain_boundary()
    {
        var (dir, path) = TempUpdatesPath();
        var tailer = new GrokTranscriptTailer(
            Guid.NewGuid(), path, new SessionRunnerEventHub(), NullLogger.Instance,
            pollInterval: TimeSpan.FromMilliseconds(50));
        tailer.Start();
        try
        {
            await AppendRowsAsync(path, AutoCompactCompletedNoTokensRow);
            var entries = await PollForEntriesAsync(tailer, want: 1, TimeSpan.FromSeconds(10));
            entries.ShouldHaveSingleItem();
            entries[0].Kind.ShouldBe(TranscriptKinds.CompactBoundary);
            entries[0].Text.ShouldBe("Context compacted (auto)");
            entries[0].InputTokens.ShouldBeNull();
        }
        finally
        {
            await tailer.DisposeAsync();
            BestEffortDelete(dir);
        }
    }

    [Test]
    public async Task Auto_compact_boundary_after_a_completed_turn_is_housekeeping_not_activity()
    {
        var (dir, path) = TempUpdatesPath();
        var tailer = new GrokTranscriptTailer(
            Guid.NewGuid(), path, new SessionRunnerEventHub(), NullLogger.Instance,
            pollInterval: TimeSpan.FromMilliseconds(50));
        tailer.Start();
        try
        {
            await AppendRowsAsync(path, UserChunkRow, TurnCompletedRow, AutoCompactCompletedRow);
            var entries = await PollForEntriesAsync(tailer, want: 3, TimeSpan.FromSeconds(10));
            entries.Select(e => e.Kind).ShouldBe(
            [
                TranscriptKinds.UserPrompt,
                TranscriptKinds.TurnEnd,
                TranscriptKinds.CompactBoundary,
            ]);
            TranscriptWorkingState.IsProvenIdle(entries).ShouldBeTrue();
            TranscriptKinds.IsManualCompactBoundary(entries[2].Kind, entries[2].Text).ShouldBeFalse();
        }
        finally
        {
            await tailer.DisposeAsync();
            BestEffortDelete(dir);
        }
    }

    [Test]
    public async Task Fakegrok_compact_pair_normalizes_the_same_as_the_measured_shape()
    {
        var (dir, path) = TempUpdatesPath();
        var tailer = new GrokTranscriptTailer(
            Guid.NewGuid(), path, new SessionRunnerEventHub(), NullLogger.Instance,
            pollInterval: TimeSpan.FromMilliseconds(50));
        tailer.Start();
        try
        {
            await AppendRowsAsync(path, FakeGrokCheckpointRow, FakeGrokAutoCompactRow);
            var entries = await PollForEntriesAsync(tailer, want: 1, TimeSpan.FromSeconds(10));
            entries.ShouldHaveSingleItem();
            entries[0].Kind.ShouldBe(TranscriptKinds.CompactBoundary);
            var text = entries[0].Text.ShouldNotBeNull();
            text.ShouldContain("(auto)");
            text.ShouldContain("106112 -> 34833");
            entries[0].InputTokens.ShouldBe(34833);
            entries[0].Uuid.ShouldBe("fakegrok-compact-2");
            entries.ShouldNotContain(e => e.Kind == TranscriptKinds.TurnEnd);
        }
        finally
        {
            await tailer.DisposeAsync();
            BestEffortDelete(dir);
        }
    }

    [Test]
    public void ResolveUpdatesPath_matches_groks_session_store_layout()
    {
        var cwd = OperatingSystem.IsWindows() ? @"C:\src\Antiphon" : "/src/Antiphon";
        var sessionId = Guid.Parse(Sid);

        // The launch env's GROK_HOME wins — that is the environment the child actually sees.
        var fromEnv = GrokTranscriptTailer.ResolveUpdatesPath(
            new Dictionary<string, string> { ["GROK_HOME"] = Path.Combine(Path.GetTempPath(), "gh") },
            cwd, sessionId);
        fromEnv.ShouldBe(Path.Combine(
            Path.GetTempPath(), "gh", "sessions", Uri.EscapeDataString(Path.GetFullPath(cwd)),
            Sid, "updates.jsonl"));

        // Verified real layout (grok 1.0.5): the cwd segment is Uri.EscapeDataString of the FULL
        // path — "C:\src\Antiphon" becomes "C%3A%5Csrc%5CAntiphon".
        if (OperatingSystem.IsWindows())
            fromEnv.ShouldContain("C%3A%5Csrc%5CAntiphon");

        // No env anywhere: ~/.grok, the real default.
        var fallback = GrokTranscriptTailer.ResolveUpdatesPath(null, cwd, sessionId);
        if (Environment.GetEnvironmentVariable("GROK_HOME") is null)
            fallback.ShouldStartWith(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".grok"));
    }

    [Test]
    public void TryLocateSessionDirectory_finds_the_guid_under_a_foreign_cwd_encoding()
    {
        var root = Path.Combine(Path.GetTempPath(), $"antiphon-grok-locate-{Guid.NewGuid():N}");
        var nativeId = Guid.NewGuid();
        var encoded = Uri.EscapeDataString(@"D:\src\OTHER-machine\repo");
        var sessionDir = Path.Combine(root, "sessions", encoded, nativeId.ToString("D"));
        Directory.CreateDirectory(sessionDir);
        try
        {
            var found = GrokTranscriptTailer.TryLocateSessionDirectory(root, nativeId);
            found.ShouldBe(sessionDir);
            GrokTranscriptTailer.EncodedCwdOf(found!).ShouldBe(encoded);
            GrokTranscriptTailer.TryLocateSessionDirectory(root, Guid.NewGuid()).ShouldBeNull();
        }
        finally
        {
            BestEffortDelete(root);
        }
    }

    [Test]
    public void Transport_fixture_stamps_transport_class_no_status_and_retry_count()
    {
        var parts = NormalizeFixture("grok-transport-error.jsonl");
        parts.Count.ShouldBe(2, "exactly UserPrompt + TurnEnd; retry_state emits nothing");
        parts[0].Kind.ShouldBe(TranscriptKinds.UserPrompt);
        var end = parts[1];
        end.Kind.ShouldBe(TranscriptKinds.TurnEnd);
        end.StopReason.ShouldBe(TranscriptKinds.StopReasons.Error);
        end.IsApiError.ShouldBe(true);
        end.ApiErrorClass.ShouldBe("transport");
        end.ApiErrorStatus.ShouldBeNull();
        end.Text.ShouldNotBeNull();
        end.Text.ShouldContain("error sending request for url (http://localhost:10746/v1/chat/completions)");
        end.Text.ShouldEndWith("[after 15 retries]");
        parts.ShouldNotContain(p => p.Kind == TranscriptKinds.AssistantText);
        parts.ShouldNotContain(p => p.Kind == TranscriptKinds.Thinking);
    }

    [Test]
    public void Blank_agent_result_falls_back_to_the_last_retry_state_message()
    {
        var parts = NormalizeFixture("grok-transport-error-blank.jsonl");
        var end = parts.Single(p => p.Kind == TranscriptKinds.TurnEnd);
        end.IsApiError.ShouldBe(true);
        end.ApiErrorClass.ShouldBe("transport");
        end.ApiErrorStatus.ShouldBeNull();
        end.Text.ShouldNotBeNull();
        end.Text.ShouldContain("error sending request for url (http://localhost:10746/v1/chat/completions)");
        end.Text.ShouldEndWith("[after 2 retries]");
        parts.ShouldNotContain(p => p.Kind == TranscriptKinds.AssistantText);
    }

    [Test]
    public void Status_bearing_agent_result_never_gets_the_transport_class()
    {
        var n = new GrokTranscriptNormalizer();
        var row =
            """{"timestamp":1,"method":"_x.ai/session/update","params":{"sessionId":"x","update":{"sessionUpdate":"turn_completed","prompt_id":"p","stop_reason":"error","agent_result":"API error (status 504 Gateway Timeout): upstream timed out"},"_meta":{"eventId":"x-1","agentTimestampMs":1}}}""";
        var end = n.Normalize(row).ShouldHaveSingleItem();
        end.IsApiError.ShouldBe(true);
        end.ApiErrorStatus.ShouldBe(504);
        end.ApiErrorClass.ShouldBe("gateway_timeout");
        end.Text.ShouldBe("upstream timed out");
    }

    [Test]
    public void Error_402_fixture_text_is_unchanged_by_the_retry_suffix()
    {
        var parts = NormalizeFixture("grok-api-error-402.jsonl");
        var end = parts.ShouldHaveSingleItem();
        end.Text.ShouldBe("Grok Build usage balance exhausted");
        end.Text.ShouldNotContain("[after");
        end.ApiErrorStatus.ShouldBe(402);
        end.ApiErrorClass.ShouldBe("payment_required");
    }

    [Test]
    public void Error_402_fixture_stamps_IsApiError_status_class_text_and_usage()
    {
        var parts = NormalizeFixture("grok-api-error-402.jsonl");
        var end = parts.ShouldHaveSingleItem();
        end.Kind.ShouldBe(TranscriptKinds.TurnEnd);
        end.StopReason.ShouldBe(TranscriptKinds.StopReasons.Error);
        end.IsApiError.ShouldBe(true);
        end.ApiErrorStatus.ShouldBe(402);
        end.ApiErrorClass.ShouldBe("payment_required");
        end.Text.ShouldBe("Grok Build usage balance exhausted");
        end.InputTokens.ShouldBe(18747424);
        end.Model.ShouldBe("grok-4.6-build");
        end.ModelCalls.ShouldBe(103);
        parts.ShouldNotContain(p => p.Kind == TranscriptKinds.AssistantText);
    }

    [Test]
    public void Error_403_fixture_stamps_IsApiError_with_forbidden_class()
    {
        // Wording unverified — pinned from the card text until the other deployment's
        // updates.jsonl row is copied in. Parser keys on status 403 + reason phrase.
        var parts = NormalizeFixture("grok-api-error-403.jsonl");
        var end = parts.ShouldHaveSingleItem();
        end.Kind.ShouldBe(TranscriptKinds.TurnEnd);
        end.IsApiError.ShouldBe(true);
        end.ApiErrorStatus.ShouldBe(403);
        end.ApiErrorClass.ShouldBe("forbidden");
        end.Text.ShouldContain("exhausted its credits");
        end.Model.ShouldBe("grok-4.6-build");
    }

    [Test]
    public void Unparseable_agent_result_still_stamps_IsApiError_with_null_class_and_status()
    {
        var n = new GrokTranscriptNormalizer();
        var row =
            """{"timestamp":1,"method":"_x.ai/session/update","params":{"sessionId":"x","update":{"sessionUpdate":"turn_completed","prompt_id":"p","stop_reason":"error","agent_result":"something the grammar does not match"},"_meta":{"eventId":"x-1","agentTimestampMs":1}}}""";
        var end = n.Normalize(row).ShouldHaveSingleItem();
        end.IsApiError.ShouldBe(true);
        end.ApiErrorClass.ShouldBeNull();
        end.ApiErrorStatus.ShouldBeNull();
        end.Text.ShouldBe("something the grammar does not match");
        end.StopReason.ShouldBe(TranscriptKinds.StopReasons.Error);
    }

    [Test]
    public void Retrying_retry_state_rows_emit_nothing()
    {
        var n = new GrokTranscriptNormalizer();
        var retrying =
            """{"timestamp":1,"method":"_x.ai/session/update","params":{"sessionId":"x","update":{"sessionUpdate":"retry_state","type":"retrying","attempt":3,"max_retries":15,"reason":"API error (status 500 Internal Server Error): The model is currently at capacity"},"_meta":{"eventId":"x-1","agentTimestampMs":1}}}""";
        n.Normalize(retrying).ShouldBeEmpty();
    }

    [Test]
    public void Failed_retry_state_rows_emit_nothing()
    {
        var n = new GrokTranscriptNormalizer();
        var failed =
            """{"timestamp":1,"method":"_x.ai/session/update","params":{"sessionId":"x","update":{"sessionUpdate":"retry_state","type":"failed","error_type":"api","message":"API error (status 402 Payment Required): Grok Build usage balance exhausted"},"_meta":{"eventId":"x-1","agentTimestampMs":1}}}""";
        n.Normalize(failed).ShouldBeEmpty("failed duplicates agent_result on the following turn_completed");
    }

    [Test]
    public void End_turn_rows_still_have_null_IsApiError()
    {
        var n = new GrokTranscriptNormalizer();
        var parts = new List<TranscriptPart>();
        foreach (var row in new[] { UserChunkRow, AgentChunkRow, TurnCompletedRow })
            parts.AddRange(n.Normalize(row));

        var end = parts.Single(p => p.Kind == TranscriptKinds.TurnEnd);
        end.StopReason.ShouldBe("end_turn");
        end.IsApiError.ShouldBeNull();
        end.ApiErrorClass.ShouldBeNull();
        end.ApiErrorStatus.ShouldBeNull();
        end.Text.ShouldBeNull();
    }

    [Test]
    public void Error_agent_result_is_bounded_to_600_chars()
    {
        var n = new GrokTranscriptNormalizer();
        var longDetail = new string('x', 800);
        var agentResult = $"API error (status 402 Payment Required): {longDetail}";
        var escaped = agentResult.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var row =
            "{\"timestamp\":1,\"method\":\"_x.ai/session/update\",\"params\":{\"sessionId\":\"x\","
            + "\"update\":{\"sessionUpdate\":\"turn_completed\",\"prompt_id\":\"p\",\"stop_reason\":\"error\","
            + "\"agent_result\":\"" + escaped + "\"},\"_meta\":{\"eventId\":\"x-1\",\"agentTimestampMs\":1}}}";
        var end = n.Normalize(row).ShouldHaveSingleItem();
        end.Text.ShouldNotBeNull();
        end.Text!.Length.ShouldBe(601); // 600 + ellipsis
        end.Text.ShouldEndWith("…");
        end.ApiErrorStatus.ShouldBe(402);
    }

    [Test]
    public void Native_1_0_13_auto_compactions_keep_five_distinct_identities_without_ending_the_turn()
    {
        var parts = NormalizeFixture("grok-1.0.13-auto-compaction.jsonl");
        var boundaries = parts.Where(p => p.Kind == TranscriptKinds.CompactBoundary).ToArray();
        boundaries.Select(p => p.Uuid).ShouldBe(new[] { 9, 16, 23, 30, 37 }
            .Select(n => $"b4988433-4595-40c9-84ad-8c6cb63fe1e2-{n}").ToArray());
        var lastBoundary = parts.FindLastIndex(p => p.Kind == TranscriptKinds.CompactBoundary);
        parts.Take(lastBoundary + 1).ShouldNotContain(p => p.Kind == TranscriptKinds.TurnEnd);
        parts.Skip(lastBoundary + 1).ShouldContain(p => p.Kind == TranscriptKinds.TurnEnd);
    }

    // CARD-0376: a capacity retry with no attempt. The text, URL and provider ids must stay out of the log.
    private const string C0376CapacityPrompt =
        """{"timestamp":1757000200,"method":"_x.ai/session/update","params":{"sessionId":"grok-session-should-stay-out","update":{"sessionUpdate":"user_message_chunk","content":{"type":"text","text":"https://example.invalid/secret-conversation-token ping the private thread"}},"_meta":{"eventId":"evt-prompt-should-stay-out","agentTimestampMs":1757000200000}}}""";

    private const string C0376CapacityRetry =
        """{"timestamp":1757000201,"method":"_x.ai/session/update","params":{"sessionId":"grok-session-should-stay-out","update":{"sessionUpdate":"retry_state","type":"retrying","max_retries":15,"reason":"API error (status 500 Internal Server Error): The model is currently at capacity https://example.invalid/secret-conversation-token"},"_meta":{"eventId":"evt-should-stay-out","agentTimestampMs":1757000201000}}}""";

    [Test]
    public async Task C0376_First_live_retry_logs_one_safe_connection_event_and_keeps_the_turn()
    {
        var lines = ReadFixtureLines("grok-transport-error.jsonl");
        var firstRetry = Array.FindIndex(lines, line => line.Contains("\"type\":\"retrying\"", StringComparison.Ordinal));
        firstRetry.ShouldBeGreaterThan(0);
        var (dir, path) = TempUpdatesPath();
        var log = new CaptureLogger();
        var sessionId = Guid.NewGuid();
        var tailer = new GrokTranscriptTailer(
            sessionId, path, new SessionRunnerEventHub(), log, pollInterval: TimeSpan.FromMilliseconds(50));
        tailer.Start();
        try
        {
            // The prompt has to be ingested before the retry is appended. Bytes already in the
            // file at the first poll are silent history, so the onset would be missed.
            await AppendRowsAsync(path, lines[..firstRetry]);
            var prompted = await PollForEntriesAsync(tailer, want: 1, TimeSpan.FromSeconds(5));
            prompted.Count.ShouldBe(1);
            prompted[0].Kind.ShouldBe(TranscriptKinds.UserPrompt);

            await AppendRowsAsync(path, lines[firstRetry]);
            var onset = await PollRetryLinesAsync(log, want: 1, TimeSpan.FromSeconds(5));
            onset.Count.ShouldBe(1, "CARD-0376 observation is missing");
            onset[0].ShouldBe(ExpectedRetryLine(sessionId, attempt: 1, kind: "connection"));

            await AppendRowsAsync(path, lines[(firstRetry + 1)..]);
            var entries = await PollForEntriesAsync(tailer, want: 2, TimeSpan.FromSeconds(5));
            RetryLines(log).ShouldBe([ExpectedRetryLine(sessionId, attempt: 1, kind: "connection")]);
            entries.Count.ShouldBe(2, "retry rows still emit no transcript part");
            entries[0].Kind.ShouldBe(TranscriptKinds.UserPrompt);
            entries[0].Uuid.ShouldBe("card-0360-transport-0");
            entries[0].Sequence.ShouldBe(1);
            entries[1].Kind.ShouldBe(TranscriptKinds.TurnEnd);
            entries[1].Uuid.ShouldBe("card-0360-transport-end");
            entries[1].Sequence.ShouldBe(2);
            entries[1].Text.ShouldEndWith("[after 15 retries]");
        }
        finally
        {
            await tailer.DisposeAsync();
            BestEffortDelete(dir);
        }
    }

    [Test]
    public async Task C0376_Replayed_history_is_silent_and_a_capacity_retry_without_attempt_logs_one_safe_event()
    {
        var (dir, path) = TempUpdatesPath();
        Directory.CreateDirectory(dir);
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "grok-transport-error.jsonl");
        File.Exists(fixture).ShouldBeTrue(fixture);
        await File.WriteAllBytesAsync(path, await File.ReadAllBytesAsync(fixture));

        var log = new CaptureLogger();
        var sessionId = Guid.NewGuid();
        var tailer = new GrokTranscriptTailer(
            sessionId, path, new SessionRunnerEventHub(), log, pollInterval: TimeSpan.FromMilliseconds(50));
        tailer.Start();
        try
        {
            var replayed = await PollForEntriesAsync(tailer, want: 2, TimeSpan.FromSeconds(5));
            replayed.Count.ShouldBe(2);
            RetryLines(log).ShouldBeEmpty("a retry already in the file at the first poll stays silent");

            await AppendRowsAsync(path, C0376CapacityPrompt);
            var prompted = await PollForEntriesAsync(tailer, want: 3, TimeSpan.FromSeconds(5));
            prompted.Count.ShouldBe(3);

            await AppendRowsAsync(path, C0376CapacityRetry);
            var fresh = await PollRetryLinesAsync(log, want: 1, TimeSpan.FromSeconds(5));
            fresh.Count.ShouldBe(1, "CARD-0376 observation is missing");
            fresh[0].ShouldBe(ExpectedRetryLine(sessionId, attempt: null, kind: "provider"));
            fresh[0].ShouldNotContain("http");
            fresh[0].ShouldNotContain("capacity");
            fresh[0].ShouldNotContain("grok-session");
            fresh[0].ShouldNotContain("evt-");
            fresh[0].ShouldNotContain("attempt");

            var entries = tailer.Snapshot().Entries;
            entries.Count.ShouldBe(3, "the capacity retry emits no transcript part");
            entries[0].Uuid.ShouldBe("card-0360-transport-0");
            entries[0].Sequence.ShouldBe(1);
            entries[1].Uuid.ShouldBe("card-0360-transport-end");
            entries[1].Sequence.ShouldBe(2);
            entries[1].Text.ShouldEndWith("[after 15 retries]");
            entries[2].Kind.ShouldBe(TranscriptKinds.UserPrompt);
            entries[2].Sequence.ShouldBe(3);
            entries[2].Text.ShouldContain("https://example.invalid/secret-conversation-token");
        }
        finally
        {
            await tailer.DisposeAsync();
            BestEffortDelete(dir);
        }
    }

    private static string ExpectedRetryLine(Guid sessionId, int? attempt, string kind) =>
        attempt is int n
            ? $"GrokRetryObserved session {sessionId:D} attempt {n} kind {kind}"
            : $"GrokRetryObserved session {sessionId:D} kind {kind}";

    private static string[] ReadFixtureLines(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", fileName);
        File.Exists(path).ShouldBeTrue(path);
        return File.ReadAllLines(path).Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
    }

    private static List<string> RetryLines(CaptureLogger log) =>
        log.Lines.Where(line => line.Contains("GrokRetryObserved", StringComparison.Ordinal)).ToList();

    private static async Task<List<string>> PollRetryLinesAsync(CaptureLogger log, int want, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        var seen = RetryLines(log);
        while (seen.Count < want && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
            seen = RetryLines(log);
        }

        return seen;
    }

    private sealed class CaptureLogger : ILogger
    {
        private readonly object _gate = new();
        private readonly List<string> _lines = new();

        public IReadOnlyList<string> Lines
        {
            get
            {
                lock (_gate)
                    return _lines.ToArray();
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var rendered = formatter(state, exception);
            lock (_gate)
                _lines.Add(rendered);
        }
    }

    private static List<TranscriptPart> NormalizeFixture(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", fileName);
        File.Exists(path).ShouldBeTrue($"fixture missing at {path}");
        var n = new GrokTranscriptNormalizer();
        var parts = new List<TranscriptPart>();
        foreach (var line in File.ReadAllLines(path))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            parts.AddRange(n.Normalize(line));
        }
        return parts;
    }

    private static (string Dir, string Path) TempUpdatesPath()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"antiphon-grok-tailer-{Guid.NewGuid():N}");
        return (dir, Path.Combine(dir, "updates.jsonl"));
    }

    private static async Task AppendRowsAsync(string path, params string[] rows)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.AppendAllTextAsync(path, string.Join("\n", rows) + "\n");
    }

    private static async Task<IReadOnlyList<RunnerTranscriptEvent>> PollForEntriesAsync(
        GrokTranscriptTailer tailer, int want, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var snapshot = tailer.Snapshot();
            if (snapshot.Entries.Count >= want)
                return snapshot.Entries;
            await Task.Delay(100);
        }
        return tailer.Snapshot().Entries;
    }

    private static void BestEffortDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
    }
}
