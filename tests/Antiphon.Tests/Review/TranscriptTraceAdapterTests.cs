using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.TranscriptTrace;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #147: the transcript adapters on synthetic fixtures (a Claude Code session with a sidechain and a compaction, a
/// one-shot stream-json with a result event, a Codex rollout and exec stream, a Grok session), each mapped to OTel GenAI
/// <c>chat</c>/<c>execute_tool</c>/<c>invoke_agent</c> spans and finished (error roll-up, usage once).
/// </summary>
[Category("Unit")]
public sealed class TranscriptTraceAdapterTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Space = Guid.Parse("6f4f2e8a-3c1d-4d55-9f0e-0a1b2c3d4e5f");

    private const string ClaudeMain = """
        {"type":"user","uuid":"u1","parentUuid":null,"sessionId":"sess-1","timestamp":"2026-12-01T10:00:00Z","message":{"role":"user","content":"Review the change"}}
        {"type":"assistant","uuid":"a1","sessionId":"sess-1","timestamp":"2026-12-01T10:00:02Z","message":{"id":"msg_1","model":"claude-opus-4","role":"assistant","content":[{"type":"thinking","thinking":"Plan the review"}],"usage":{"input_tokens":100,"output_tokens":20,"cache_read_input_tokens":5000,"cache_creation_input_tokens":300}}}
        {"type":"assistant","uuid":"a2","sessionId":"sess-1","timestamp":"2026-12-01T10:00:03Z","message":{"id":"msg_1","model":"claude-opus-4","role":"assistant","content":[{"type":"tool_use","id":"toolu_task","name":"Task","input":{"description":"scan","prompt":"Find secrets","subagent_type":"Explore"}}],"usage":{"input_tokens":100,"output_tokens":20,"cache_read_input_tokens":5000,"cache_creation_input_tokens":300}}}
        {"type":"user","uuid":"u2","sessionId":"sess-1","timestamp":"2026-12-01T10:00:30Z","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_task","content":[{"type":"text","text":"No secrets found"}]}]},"toolUseResult":{"status":"completed","agentId":"agent42","totalDurationMs":25000,"totalTokens":900,"totalToolUseCount":1}}
        {"type":"assistant","uuid":"a3","sessionId":"sess-1","timestamp":"2026-12-01T10:00:31Z","message":{"id":"msg_2","model":"claude-opus-4","role":"assistant","content":[{"type":"tool_use","id":"toolu_edit","name":"Edit","input":{"file_path":"a.cs","old_string":"x","new_string":"y","api_key":"live-key-0123456789"}}],"usage":{"input_tokens":200,"output_tokens":30}}}
        {"type":"user","uuid":"u3","sessionId":"sess-1","timestamp":"2026-12-01T10:00:32Z","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_edit","content":"Updated a.cs"}]},"toolUseResult":{"filePath":"a.cs","structuredPatch":[{"oldStart":1,"oldLines":1,"newStart":1,"newLines":1,"lines":["-x","+y"]}]}}
        {"type":"assistant","uuid":"a4","sessionId":"sess-1","timestamp":"2026-12-01T10:00:33Z","message":{"id":"msg_3","model":"claude-opus-4","role":"assistant","content":[{"type":"tool_use","id":"toolu_bash","name":"Bash","input":{"command":"make test"}}],"usage":{"input_tokens":250,"output_tokens":10}}}
        {"type":"user","uuid":"u4","sessionId":"sess-1","timestamp":"2026-12-01T10:00:40Z","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_bash","content":"make: *** [test] Error 2","is_error":true}]}}
        {"type":"system","subtype":"compact_boundary","content":"Conversation compacted","sessionId":"sess-1","timestamp":"2026-12-01T10:01:00Z","compactMetadata":{"trigger":"auto","preTokens":150000}}
        {"type":"user","uuid":"u5","isCompactSummary":true,"sessionId":"sess-1","timestamp":"2026-12-01T10:01:01Z","message":{"role":"user","content":"This session is being continued from a previous conversation."}}
        {"type":"assistant","uuid":"a5","sessionId":"sess-1","timestamp":"2026-12-01T10:01:05Z","message":{"id":"msg_4","model":"claude-opus-4","role":"assistant","content":[{"type":"text","text":"Looks clean."}],"stop_reason":"end_turn","usage":{"input_tokens":50,"output_tokens":5}}}
        """;

    private const string ClaudeSidechain = """
        {"type":"user","isSidechain":true,"agentId":"agent42","sessionId":"sess-1","timestamp":"2026-12-01T10:00:04Z","message":{"role":"user","content":"Find secrets"}}
        {"type":"assistant","isSidechain":true,"agentId":"agent42","sessionId":"sess-1","timestamp":"2026-12-01T10:00:10Z","message":{"id":"msg_s1","model":"claude-haiku-4","role":"assistant","content":[{"type":"tool_use","id":"toolu_grep","name":"Grep","input":{"pattern":"password"}}],"usage":{"input_tokens":80,"output_tokens":8}}}
        {"type":"user","isSidechain":true,"agentId":"agent42","sessionId":"sess-1","timestamp":"2026-12-01T10:00:12Z","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_grep","content":"no matches"}]}}
        {"type":"assistant","isSidechain":true,"agentId":"agent42","sessionId":"sess-1","timestamp":"2026-12-01T10:00:20Z","message":{"id":"msg_s2","model":"claude-haiku-4","role":"assistant","content":[{"type":"text","text":"No secrets found"}],"usage":{"input_tokens":90,"output_tokens":6}}}
        """;

    internal const string StreamJson = """
        {"type":"system","subtype":"init","session_id":"s-2","model":"claude-sonnet-4","claude_code_version":"2.1.0","tools":["Read","Task"]}
        {"type":"assistant","session_id":"s-2","parent_tool_use_id":null,"message":{"id":"msg_a","model":"claude-sonnet-4","content":[{"type":"thinking","thinking":"Consider the diff"},{"type":"tool_use","id":"toolu_r","name":"Read","input":{"file_path":"b.cs"}}],"usage":{"input_tokens":10,"output_tokens":3}}}
        {"type":"user","session_id":"s-2","parent_tool_use_id":null,"message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_r","content":"class B {}"}]}}
        {"type":"assistant","session_id":"s-2","parent_tool_use_id":null,"message":{"id":"msg_b","model":"claude-sonnet-4","content":[{"type":"tool_use","id":"toolu_t","name":"Task","input":{"prompt":"Check tests","subagent_type":"tester"}}],"usage":{"input_tokens":12,"output_tokens":4}}}
        {"type":"user","session_id":"s-2","parent_tool_use_id":"toolu_t","message":{"role":"user","content":[{"type":"text","text":"Check tests"}]}}
        {"type":"assistant","session_id":"s-2","parent_tool_use_id":"toolu_t","message":{"id":"msg_sub","model":"claude-haiku-4","content":[{"type":"text","text":"Tests pass"}],"usage":{"input_tokens":5,"output_tokens":2}}}
        {"type":"user","session_id":"s-2","parent_tool_use_id":null,"message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_t","content":"Tests pass"}]}}
        {"type":"assistant","session_id":"s-2","parent_tool_use_id":null,"message":{"id":"msg_c","model":"claude-sonnet-4","content":[{"type":"text","text":"{\"findings\":[]}"}],"stop_reason":"end_turn","usage":{"input_tokens":20,"output_tokens":6}}}
        {"type":"result","subtype":"success","is_error":false,"duration_ms":9000,"duration_api_ms":7000,"num_turns":3,"result":"{\"findings\":[]}","session_id":"s-2","total_cost_usd":0.0123,"usage":{"input_tokens":47,"output_tokens":15,"cache_read_input_tokens":100,"cache_creation_input_tokens":0},"modelUsage":{"claude-sonnet-4":{"inputTokens":42,"outputTokens":13,"costUSD":0.011},"claude-haiku-4":{"inputTokens":5,"outputTokens":2,"costUSD":0.0013}}}
        """;

    private const string CodexRollout = """
        {"timestamp":"2026-12-01T10:00:00.000Z","type":"session_meta","payload":{"id":"cdx-1","cli_version":"0.160.0","originator":"codex_exec","model_provider":"openai"}}
        {"timestamp":"2026-12-01T10:00:00.100Z","type":"turn_context","payload":{"model":"gpt-5-codex"}}
        {"timestamp":"2026-12-01T10:00:00.200Z","type":"event_msg","payload":{"type":"task_started","turn_id":"t1"}}
        {"timestamp":"2026-12-01T10:00:00.300Z","type":"event_msg","payload":{"type":"user_message","message":"Review the diff"}}
        {"timestamp":"2026-12-01T10:00:01.000Z","type":"event_msg","payload":{"type":"agent_reasoning","text":"Look at the files"}}
        {"timestamp":"2026-12-01T10:00:01.500Z","type":"response_item","payload":{"type":"function_call","name":"shell","arguments":"{\"command\":[\"git\",\"diff\"]}","call_id":"call_1"}}
        {"timestamp":"2026-12-01T10:00:01.600Z","type":"event_msg","payload":{"type":"token_count","info":{"last_token_usage":{"input_tokens":1000,"cached_input_tokens":200,"output_tokens":50,"reasoning_output_tokens":10}}}}
        {"timestamp":"2026-12-01T10:00:02.000Z","type":"response_item","payload":{"type":"function_call_output","call_id":"call_1","output":"{\"output\":\"fatal: bad revision\",\"metadata\":{\"exit_code\":128}}"}}
        {"timestamp":"2026-12-01T10:00:03.000Z","type":"event_msg","payload":{"type":"agent_message","message":"Nothing to review."}}
        {"timestamp":"2026-12-01T10:00:03.100Z","type":"event_msg","payload":{"type":"token_count","info":{"last_token_usage":{"input_tokens":1100,"cached_input_tokens":0,"output_tokens":20}}}}
        {"timestamp":"2026-12-01T10:00:03.200Z","type":"compacted","payload":{"message":"summary"}}
        {"timestamp":"2026-12-01T10:00:03.300Z","type":"event_msg","payload":{"type":"task_complete","turn_id":"t1","last_agent_message":"Nothing to review."}}
        """;

    private const string CodexExec = """
        {"type":"thread.started","thread_id":"01a21d07-2f88-7e43-ae73-9e82362e42a1"}
        {"type":"turn.started"}
        {"type":"item.started","item":{"id":"item_0","type":"command_execution","command":"git status","status":"in_progress"}}
        {"type":"item.completed","item":{"id":"item_0","type":"command_execution","command":"git status","aggregated_output":"clean","exit_code":0,"status":"completed"}}
        {"type":"item.completed","item":{"id":"item_1","type":"agent_message","text":"All good."}}
        {"type":"turn.completed","usage":{"input_tokens":500,"cached_input_tokens":100,"output_tokens":12}}
        """;

    private const string Grok = """
        {"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"g-1","update":{"sessionUpdate":"user_message_chunk","content":{"type":"text","text":"Review "}},"_meta":{"eventId":"e1","promptId":"p1","agentTimestampMs":1764583200000}}}
        {"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"g-1","update":{"sessionUpdate":"user_message_chunk","content":{"type":"text","text":"this"}},"_meta":{"eventId":"e2","promptId":"p1","agentTimestampMs":1764583200010}}}
        {"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"g-1","update":{"sessionUpdate":"agent_thought_chunk","content":{"type":"text","text":"thinking about it"}},"_meta":{"eventId":"e3","promptId":"p1","agentTimestampMs":1764583201000}}}
        {"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"g-1","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Checking."}},"_meta":{"eventId":"e4","promptId":"p1","agentTimestampMs":1764583201500}}}
        {"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"g-1","update":{"sessionUpdate":"tool_call","toolCallId":"tc1","title":"Read file","kind":"read","rawInput":{"path":"a.cs"},"_meta":{"x.ai/tool":{"name":"read_file","kind":"read"}}},"_meta":{"eventId":"e5","promptId":"p1","agentTimestampMs":1764583202000}}}
        {"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"g-1","update":{"sessionUpdate":"tool_call_update","toolCallId":"tc1","status":"completed","content":[{"type":"content","content":{"type":"text","text":"class A {}"}}]},"_meta":{"eventId":"e6","promptId":"p1","agentTimestampMs":1764583202500}}}
        {"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"g-1","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Looks fine."}},"_meta":{"eventId":"e7","promptId":"p1","agentTimestampMs":1764583203000}}}
        {"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"g-1","update":{"sessionUpdate":"turn_completed","stop_reason":"end_turn","usage":{"inputTokens":300,"outputTokens":40,"cachedReadTokens":100,"modelUsage":{"grok-4.6-build":{"inputTokens":300}}}},"_meta":{"eventId":"e8","promptId":"p1","agentTimestampMs":1764583203500}}}
        {"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"g-1","update":{"sessionUpdate":"auto_compact_completed","tokens_before":200000,"tokens_after":20000},"_meta":{"eventId":"e9","agentTimestampMs":1764583204000}}}
        """;

    [Test]
    public void Detects_each_format_from_its_first_rows()
    {
        TranscriptTraceAdapters.Detect(Lines(ClaudeMain)).ShouldBe(TranscriptFormat.ClaudeSession);
        TranscriptTraceAdapters.Detect(Lines(StreamJson)).ShouldBe(TranscriptFormat.ClaudeStreamJson);
        TranscriptTraceAdapters.Detect(Lines(CodexRollout)).ShouldBe(TranscriptFormat.CodexRollout);
        TranscriptTraceAdapters.Detect(Lines(CodexExec)).ShouldBe(TranscriptFormat.CodexExecJson);
        TranscriptTraceAdapters.Detect(Lines(Grok)).ShouldBe(TranscriptFormat.Grok);
        TranscriptTraceAdapters.Detect(["""{"type":"antiphon_transcript_snapshot","status":"final"}""", "not json"])
            .ShouldBe(TranscriptFormat.Unknown);
    }

    [Test]
    public void Claude_session_nests_the_sidechain_under_its_Task_span_and_marks_compaction_and_the_failed_tool()
    {
        var (spans, root) = Run(TranscriptTraceOptions.Off, (ctx, parent) =>
            ClaudeTranscriptAdapter.MapSession(ctx, parent, Lines(ClaudeMain),
                new Dictionary<string, IReadOnlyList<string>> { ["agent-agent42"] = Lines(ClaudeSidechain) }));

        Children(spans, root).Select(s => s.Name).ShouldBe(
        [
            "chat claude-opus-4", "execute_tool Task", "chat claude-opus-4", "execute_tool Edit", "chat claude-opus-4",
            "execute_tool Bash", "chat claude-opus-4",
        ]);
        var task = Named(spans, "execute_tool Task");
        Attr(task, "antiphon.subagent.id").ShouldBe("agent42");
        var subAgent = Children(spans, task).Single();
        subAgent.Name.ShouldBe("invoke_agent Explore");
        Attr(subAgent, "gen_ai.operation.name").ShouldBe("invoke_agent");
        Children(spans, subAgent).Select(s => s.Name).ShouldBe(["chat claude-haiku-4", "execute_tool Grep", "chat claude-haiku-4"]);
        task.End.ShouldBeGreaterThanOrEqualTo(subAgent.End, "the Task span covers its sub-agent");

        var first = Children(spans, root)[0];
        Attr(first, "gen_ai.usage.input_tokens").ShouldBe(100L, "one call's repeated usage counts once");
        Attr(first, "gen_ai.usage.cache_read.input_tokens").ShouldBe(5000L);
        Attr(first, "antiphon.thinking.chars").ShouldBe((long)"Plan the review".Length);
        first.Events.Select(e => e.Name).ShouldContain("antiphon.thinking");
        Attr(first, "gen_ai.provider.name").ShouldBe("anthropic");
        Attr(first, "gen_ai.system").ShouldBe("anthropic");
        Attr(first, "antiphon.timing").ShouldBe("recorded");

        var edit = Named(spans, "execute_tool Edit");
        Attr(edit, "antiphon.tool.diff.hunks").ShouldBe(1L);
        Attr(edit, TranscriptTraceKeys.ToolDiff).ShouldBeNull("content is off by default");
        Attr(edit, TranscriptTraceKeys.InputValue).ShouldBeNull();

        var bash = Named(spans, "execute_tool Bash");
        bash.StatusCode.ShouldBe(ReviewTraceMapper.StatusError);
        Attr(bash, "error.type").ShouldBe("tool_error");
        Attr(root, TranscriptTraceKeys.ToolErrors).ShouldBe(1L, "the failed tool call rolls up to the root");
        Attr(root, TranscriptTraceKeys.DescendantErrors).ShouldBe(1L);

        root.Events.Select(e => e.Name).ShouldContain("antiphon.compaction");
        root.Events.Select(e => e.Name).ShouldContain("antiphon.compaction.summary");
        var compaction = root.Events.Single(e => e.Name == "antiphon.compaction");
        EventAttr(compaction, "antiphon.compaction.trigger").ShouldBe("auto");
        EventAttr(compaction, "antiphon.compaction.tokens_before").ShouldBe(150000L);

        Attr(root, "gen_ai.conversation.id").ShouldBe("sess-1");
        Attr(root, "gen_ai.usage.input_tokens").ShouldBeNull("chat spans carry the usage, so the root keeps roll-ups only");
        Attr(root, "antiphon.usage.input_tokens").ShouldBe(100L + 200 + 250 + 50 + 80 + 90);
        spans.SelectMany(s => s.Attributes).Select(a => a.Key).ShouldNotContain(TranscriptTraceKeys.OutputValue);
    }

    [Test]
    public void Claude_session_with_content_exports_redacted_inputs_diffs_and_thinking()
    {
        var (spans, root) = Run(TranscriptTraceOptions.On, (ctx, parent) =>
            ClaudeTranscriptAdapter.MapSession(ctx, parent, Lines(ClaudeMain),
                new Dictionary<string, IReadOnlyList<string>> { ["agent-agent42"] = Lines(ClaudeSidechain) }));

        var edit = Named(spans, "execute_tool Edit");
        ((string)Attr(edit, TranscriptTraceKeys.ToolDiff)!).ShouldContain("@@ -1,1 +1,1 @@\n-x\n+y");
        var input = (string)Attr(edit, TranscriptTraceKeys.InputValue)!;
        input.ShouldContain("\"api_key\":\"***\"");
        input.ShouldNotContain("live-key-0123456789");
        Attr(edit, TranscriptTraceKeys.InputMimeType).ShouldBe("application/json");
        Attr(edit, TranscriptTraceKeys.OutputValue).ShouldBe("Updated a.cs");
        Attr(Children(spans, root)[0], TranscriptTraceKeys.ThinkingText).ShouldBe("Plan the review");
        Attr(Children(spans, root)[0], TranscriptTraceKeys.InputValue).ShouldBe("Review the change");
        Attr(Children(spans, root)[^1], TranscriptTraceKeys.OutputValue).ShouldBe("Looks clean.");
        Attr(root, TranscriptTraceKeys.InputValue).ShouldBe("Review the change");
        var subAgent = Named(spans, "invoke_agent Explore");
        Attr(subAgent, TranscriptTraceKeys.InputValue).ShouldBe("Find secrets");
    }

    [Test]
    public void Stream_json_takes_totals_from_the_result_event_and_derives_times_from_event_order()
    {
        var capturedAt = T0.AddSeconds(10);
        var (spans, root) = Run(TranscriptTraceOptions.On, (ctx, parent) =>
        {
            var result = ClaudeTranscriptAdapter.MapStreamJson(ctx, parent, Lines(StreamJson), capturedAt);
            TranscriptTraceAdapters.ApplyResult(parent, result);
            return result;
        });

        Children(spans, root).Select(s => s.Name).ShouldBe(
            ["chat claude-sonnet-4", "execute_tool Read", "chat claude-sonnet-4", "execute_tool Task", "chat claude-sonnet-4"]);
        var task = Named(spans, "execute_tool Task");
        var tester = Children(spans, task).Single();
        tester.Name.ShouldBe("invoke_agent tester");
        Children(spans, tester).Select(s => s.Name).ShouldBe(["chat claude-haiku-4"]);

        var first = Children(spans, root)[0];
        Attr(first, TranscriptTraceKeys.ThinkingText).ShouldBe("Consider the diff", "thinking is folded into the chat span");
        Attr(first, "antiphon.timing").ShouldBe("derived");
        spans.Where(s => s.SpanId != root.SpanId).ShouldAllBe(s => s.Start >= T0.AddSeconds(1) && s.End <= capturedAt,
            "times are spread from capturedAt minus duration_ms to capturedAt");

        Attr(root, "gen_ai.conversation.id").ShouldBe("s-2");
        Attr(root, "antiphon.cli.version").ShouldBe("2.1.0");
        Attr(root, "gen_ai.usage.cost").ShouldBe(0.0123, "no chat span carries cost, so the root keeps it");
        Attr(root, "antiphon.cost_usd").ShouldBe(0.0123);
        Attr(root, "antiphon.usage.input_tokens").ShouldBe(47L, "the result event's totals win over the sum of calls");
        Attr(root, "antiphon.duration_ms").ShouldBe(9000L);
        Attr(root, "antiphon.turns").ShouldBe(3L);
        ((string)Attr(root, "antiphon.model_usage")!).ShouldContain("claude-haiku-4");
        Attr(root, "antiphon.usage.source").ShouldBe("result");
        Attr(Children(spans, root)[^1], TranscriptTraceKeys.OutputValue).ShouldBe("{\"findings\":[]}");
    }

    [Test]
    public void Codex_rollout_maps_calls_by_token_count_and_pairs_tool_outputs_by_call_id()
    {
        var (spans, root) = Run(TranscriptTraceOptions.On, (ctx, parent) => CodexTranscriptAdapter.MapRollout(ctx, parent, Lines(CodexRollout)));

        Children(spans, root).Select(s => s.Name).ShouldBe(["chat gpt-5-codex", "execute_tool shell", "chat gpt-5-codex"]);
        var calls = Children(spans, root).Where(s => s.Name.StartsWith("chat")).ToList();
        Attr(calls[0], "gen_ai.usage.input_tokens").ShouldBe(1000L);
        Attr(calls[0], "gen_ai.usage.cache_read.input_tokens").ShouldBe(200L);
        Attr(calls[0], "antiphon.usage.reasoning_tokens").ShouldBe(10L);
        Attr(calls[0], TranscriptTraceKeys.ThinkingText).ShouldBe("Look at the files");
        Attr(calls[0], TranscriptTraceKeys.InputValue).ShouldBe("Review the diff");
        Attr(calls[0], "gen_ai.provider.name").ShouldBe("openai");
        Attr(calls[1], "gen_ai.usage.output_tokens").ShouldBe(20L);
        Attr(calls[1], TranscriptTraceKeys.OutputValue).ShouldBe("Nothing to review.");

        var shell = Named(spans, "execute_tool shell");
        shell.StatusCode.ShouldBe(ReviewTraceMapper.StatusError, "a non-zero exit code fails the call");
        Attr(shell, "gen_ai.tool.call.id").ShouldBe("call_1");
        Attr(shell, TranscriptTraceKeys.OutputValue).ShouldBe("fatal: bad revision");
        Attr(root, TranscriptTraceKeys.ToolErrors).ShouldBe(1L);
        root.Events.Select(e => e.Name).ShouldBe(["antiphon.user_prompt", "antiphon.compaction", "antiphon.turn_end"]);
    }

    [Test]
    public void Codex_exec_stream_maps_one_chat_per_turn_and_its_command_items()
    {
        var (spans, root) = Run(TranscriptTraceOptions.Off, (ctx, parent) => TranscriptTraceAdapters.Map(ctx, parent, Lines(CodexExec)));

        Children(spans, root).Select(s => s.Name).ShouldBe(["chat model", "execute_tool shell"]);
        var chat = Children(spans, root)[0];
        Attr(chat, "gen_ai.usage.input_tokens").ShouldBe(500L);
        Attr(chat, "gen_ai.usage.cache_read.input_tokens").ShouldBe(100L);
        Named(spans, "execute_tool shell").StatusCode.ShouldBe(ReviewTraceMapper.StatusOk);
        Attr(root, "antiphon.transcript.format").ShouldBe("codex-exec-json");
    }

    [Test]
    public void Grok_session_coalesces_chunks_into_segments_and_puts_turn_usage_on_the_last_segment()
    {
        var (spans, root) = Run(TranscriptTraceOptions.On, (ctx, parent) => GrokTranscriptAdapter.Map(ctx, parent, Lines(Grok)));

        Children(spans, root).Select(s => s.Name).ShouldBe(["chat grok-4.6-build", "execute_tool read_file", "chat grok-4.6-build"]);
        var segments = Children(spans, root).Where(s => s.Name.StartsWith("chat")).ToList();
        Attr(segments[0], TranscriptTraceKeys.ThinkingText).ShouldBe("thinking about it");
        Attr(segments[0], TranscriptTraceKeys.InputValue).ShouldBe("Review this");
        Attr(segments[0], "gen_ai.usage.input_tokens").ShouldBeNull();
        Attr(segments[1], "gen_ai.usage.input_tokens").ShouldBe(300L);
        Attr(segments[1], "gen_ai.usage.cache_read.input_tokens").ShouldBe(100L);
        Attr(segments[1], TranscriptTraceKeys.OutputValue).ShouldBe("Looks fine.");
        Attr(segments[1], "gen_ai.provider.name").ShouldBe("x_ai");

        var tool = Named(spans, "execute_tool read_file");
        tool.StatusCode.ShouldBe(ReviewTraceMapper.StatusOk);
        Attr(tool, TranscriptTraceKeys.OutputValue).ShouldBe("class A {}");
        tool.Start.ShouldBe(DateTimeOffset.FromUnixTimeMilliseconds(1764583202000).UtcDateTime);
        root.Events.Select(e => e.Name).ShouldBe(["antiphon.user_prompt", "antiphon.turn_end", "antiphon.compaction"]);
        EventAttr(root.Events[0], "antiphon.prompt.chars").ShouldBe((long)"Review this".Length);
    }

    [Test]
    public void One_shot_output_headers_parse_in_both_shapes()
    {
        var reviewer = OneShotOutputHeader.Parse(
            "Provider: claude-cli\nTransport: OneShot\nModel: claude-sonnet-4\nCLI: claude 2.1.0\nDuration: 9123 ms\n"
            + "Exit code: 1\nTokens: 47 in, 15 out\nReported cost USD: 0.0123\nStatus: failed\nError: exit 1\n\n"
            + "Stderr:\nboom\n\nParsed answer:\n{\"findings\":[]}")!;
        reviewer.HasHeader.ShouldBeTrue();
        reviewer.Provider.ShouldBe("claude-cli");
        reviewer.CliName.ShouldBe("claude");
        reviewer.CliVersion.ShouldBe("2.1.0");
        reviewer.DurationMs.ShouldBe(9123);
        reviewer.ExitCode.ShouldBe(1);
        reviewer.InputTokens.ShouldBe(47);
        reviewer.OutputTokens.ShouldBe(15);
        reviewer.CostUsd.ShouldBe(0.0123);
        reviewer.Status.ShouldBe("failed");
        reviewer.Error.ShouldBe("exit 1");
        reviewer.Stderr.ShouldBe("boom");
        reviewer.Answer.ShouldBe("{\"findings\":[]}");

        var decision = OneShotOutputHeader.Parse(
            "{\"kind\":\"decision\",\"provider\":\"openrouter\",\"transport\":\"Http\",\"model\":\"m-1\",\"durationMs\":812.5,\"HttpStatus\":200}"
            + "\n\nHTTP body\n{\"choices\":[]}\n\nParsed result\n{\"answer\":\"yes\"}")!;
        decision.Kind.ShouldBe("decision");
        decision.Transport.ShouldBe("Http");
        decision.DurationMs.ShouldBe(812.5);
        decision.HttpStatus.ShouldBe(200);
        decision.HttpBody.ShouldBe("{\"choices\":[]}");
        decision.Answer.ShouldBe("{\"answer\":\"yes\"}");

        var plain = OneShotOutputHeader.Parse("@abf review-findings/1\nsummary: clean")!;
        plain.HasHeader.ShouldBeFalse();
        plain.Answer.ShouldBe("@abf review-findings/1\nsummary: clean");
    }

    [Test]
    public void Snapshot_header_becomes_transcript_attributes()
    {
        var (header, lines) = TranscriptTraceAdapters.Split(
            "{\"type\":\"antiphon_transcript_snapshot\",\"status\":\"timed_out\",\"final\":true,\"capturedAt\":\"2026-12-01T10:00:10Z\","
            + "\"eventOffset\":9,\"truncated\":true,\"sessionId\":\"s-2\",\"omittedToolSummaries\":2}\n" + StreamJson);
        header.ShouldNotBeNull();
        lines.Count.ShouldBe(9);
        var span = new TraceSpanDraft("0000000000000001", null, "invoke_agent claude", ReviewTraceMapper.KindInternal, T0);
        header.ApplyTo(span, "transcript");
        span.Get("antiphon.transcript.status").ShouldBe("timed_out");
        span.Get("antiphon.transcript.truncated").ShouldBe(true);
        span.Get("antiphon.transcript.event_offset").ShouldBe(9L);
        span.Get("antiphon.transcript.omitted_tool_summaries").ShouldBe(2L);
        span.Get("gen_ai.conversation.id").ShouldBe("s-2");
        header.CapturedAt.ShouldBe(T0.AddSeconds(10));
    }

    [Test]
    public void Span_ids_are_deterministic_and_unique()
    {
        var (first, _) = Run(TranscriptTraceOptions.Off, (ctx, parent) => ClaudeTranscriptAdapter.MapStreamJson(ctx, parent, Lines(StreamJson)));
        var (second, _) = Run(TranscriptTraceOptions.Off, (ctx, parent) => ClaudeTranscriptAdapter.MapStreamJson(ctx, parent, Lines(StreamJson)));
        first.Select(s => s.SpanId).ShouldBe(second.Select(s => s.SpanId));
        first.Select(s => s.SpanId).Distinct().Count().ShouldBe(first.Count);
        first.ShouldAllBe(s => s.SpanId.Length == 16);
    }

    internal static (List<ReviewTraceSpan> Spans, ReviewTraceSpan Root) Run(TranscriptTraceOptions options,
        Func<TranscriptTraceContext, TraceSpanDraft, TranscriptMapResult> map)
    {
        var ctx = new TranscriptTraceContext(Space, "test", options, T0, T0.AddMinutes(5));
        var root = ctx.Add("root", null, "invoke_agent reviewer", ReviewTraceMapper.KindInternal, T0);
        root.Set("gen_ai.operation.name", "invoke_agent");
        var result = map(ctx, root);
        TranscriptTraceAdapters.ApplyResult(root, result);
        var spans = TranscriptTraceFinisher.Finish(ctx.Spans, root.SpanId, options);
        return (spans, spans.Single(s => s.SpanId == root.SpanId));
    }

    internal static IReadOnlyList<string> Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    internal static List<ReviewTraceSpan> Children(IReadOnlyList<ReviewTraceSpan> spans, ReviewTraceSpan parent) =>
        spans.Where(s => s.ParentSpanId == parent.SpanId).ToList();

    internal static ReviewTraceSpan Named(IReadOnlyList<ReviewTraceSpan> spans, string name) => spans.Single(s => s.Name == name);

    internal static object? Attr(ReviewTraceSpan span, string key) =>
        span.Attributes.Where(a => a.Key == key).Select(a => a.Value).FirstOrDefault();

    internal static object? EventAttr(ReviewTraceEvent item, string key) =>
        item.Attributes.Where(a => a.Key == key).Select(a => a.Value).FirstOrDefault();
}
