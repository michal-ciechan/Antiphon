using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #127: a delegated reviewer's session transcript mapped to <c>chat</c> and <c>execute_tool</c> spans under its
/// <c>invoke_agent</c> span (pure mapping from <see cref="TranscriptEntry"/> lists), the deterministic ids, the caps, and
/// the export service's <c>sessions</c> flag over the in-memory store (read scope and task window).
/// </summary>
[Category("Unit")]
public sealed class ReviewTraceSessionSpansTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = T0.AddMinutes(30);

    [Test]
    public void Claude_session_maps_one_chat_span_per_api_call_and_one_tool_span_per_tool_call()
    {
        var (run, reviewer) = SampleRun();
        var session = Session(reviewer,
        [
            Entry(1, TranscriptKinds.UserPrompt, 0, text: "review this change"),
            Entry(2, TranscriptKinds.Thinking, 2, api: "msg_1", text: "let me look", usage: (100, 20, 5000, 300), model: "claude-opus-4"),
            Entry(3, TranscriptKinds.AssistantText, 3, api: "msg_1", text: "Reading the diff.", usage: (100, 20, 5000, 300), model: "claude-opus-4"),
            Entry(4, TranscriptKinds.ToolCall, 4, api: "msg_1", tool: "Bash", toolUseId: "toolu_1",
                input: """{"command":"git diff","token":"sk-ant0123456789abcdef"}""", usage: (100, 20, 5000, 300), model: "claude-opus-4"),
            Entry(5, TranscriptKinds.ToolCall, 4, api: "msg_1", tool: "Read", toolUseId: "toolu_2", input: """{"file_path":"a.cs"}""",
                usage: (100, 20, 5000, 300), model: "claude-opus-4"),
            Entry(6, TranscriptKinds.ToolResult, 6, toolUseId: "toolu_1", text: "diff --git a/a.cs b/a.cs"),
            Entry(7, TranscriptKinds.ToolResult, 7, toolUseId: "toolu_2", text: "no such file", isError: true),
            Entry(8, TranscriptKinds.CompactBoundary, 8, text: "Context compacted (auto)"),
            Entry(9, TranscriptKinds.AssistantText, 10, api: "msg_2", text: "Clean.", usage: (40, 10, null, null), model: "claude-opus-4"),
            Entry(10, TranscriptKinds.TurnEnd, 10, api: "msg_2", stop: "end_turn", usage: (40, 10, null, null), model: "claude-opus-4"),
        ]);

        var trace = ReviewTraceMapper.Map(run, Now, sessions: [session]);
        var agent = SpanOf(trace, reviewer);
        var children = trace.Spans.Where(s => s.ParentSpanId == agent.SpanId).ToList();
        children.Select(s => s.Name).ShouldBe(["chat claude-opus-4", "execute_tool Bash", "execute_tool Read", "chat claude-opus-4"]);

        var first = children[0];
        first.Kind.ShouldBe(ReviewTraceMapper.KindClient);
        first.SpanId.ShouldBe(ReviewTraceIds.SessionChat(run.Id, reviewer.Id, "msg_1"));
        first.Start.ShouldBe(T0, "the call starts at the prompt that triggered it");
        first.End.ShouldBe(T0.AddMinutes(4));
        first.StatusCode.ShouldBe(ReviewTraceMapper.StatusOk);
        Attr(first, "gen_ai.operation.name").ShouldBe("chat");
        Attr(first, "gen_ai.usage.input_tokens").ShouldBe(100L, "usage is counted once per API call, not per row");
        Attr(first, "gen_ai.usage.output_tokens").ShouldBe(20L);
        Attr(first, "gen_ai.usage.cache_read.input_tokens").ShouldBe(5000L);
        Attr(first, "gen_ai.usage.cache_creation.input_tokens").ShouldBe(300L);
        Attr(first, "gen_ai.response.model").ShouldBe("claude-opus-4");
        Attr(first, "gen_ai.response.id").ShouldBe("msg_1");
        Attr(first, "gen_ai.provider.name").ShouldBe("anthropic");
        Attr(first, "antiphon.transcript.session_id").ShouldBe(session.SessionId.ToString());
        Attr(first, "antiphon.transcript.sequence_from").ShouldBe(2L);
        Attr(first, "antiphon.transcript.sequence_to").ShouldBe(5L);
        Attr(first, "antiphon.agent_task.id").ShouldBe(session.TaskId.ToString());
        first.Events.Select(e => e.Name).ShouldBe(["antiphon.thinking"]);
        Attr(first.Events[0], "antiphon.thinking.chars").ShouldBe((long)"let me look".Length);
        Values(first.Events[0].Attributes).ShouldNotContain("let me look", Case.Sensitive, "thinking text is never exported");

        var bash = children[1];
        bash.SpanId.ShouldBe(ReviewTraceIds.SessionTool(run.Id, reviewer.Id, "toolu_1"));
        bash.Start.ShouldBe(T0.AddMinutes(4));
        bash.End.ShouldBe(T0.AddMinutes(6), "a tool span runs from its call to its result");
        bash.StatusCode.ShouldBe(ReviewTraceMapper.StatusOk);
        Attr(bash, "gen_ai.operation.name").ShouldBe("execute_tool");
        Attr(bash, "gen_ai.tool.name").ShouldBe("Bash");
        Attr(bash, "gen_ai.tool.call.id").ShouldBe("toolu_1");
        var arguments = (string)Attr(bash, "gen_ai.tool.call.arguments");
        arguments.ShouldContain("sk-***");
        arguments.ShouldNotContain("sk-ant0123456789abcdef");
        Attr(bash, "antiphon.tool.result_chars").ShouldBe((long)"diff --git a/a.cs b/a.cs".Length);
        Values(bash.Attributes).ShouldNotContain("diff --git", Case.Sensitive, "result text is never exported");

        var read = children[2];
        read.StatusCode.ShouldBe(ReviewTraceMapper.StatusError, "an error result makes the tool span an error");
        Attr(read, "error.type").ShouldBe("tool_error");

        var second = children[3];
        second.Start.ShouldBe(T0.AddMinutes(7), "the next call starts at the tool result that triggered it");
        ((string[])Attr(second, "gen_ai.response.finish_reasons")).Single().ShouldBe("end_turn");
        second.Events.Select(e => e.Name).ShouldBe(["antiphon.turn_end"]);

        // Thinking and compaction without a call land on the reviewer span; the reviewer's own usage becomes a roll-up.
        agent.Events.Select(e => e.Name).ShouldContain("antiphon.compaction");
        Attr(agent.Events.Single(e => e.Name == "antiphon.compaction"), "antiphon.compaction.trigger").ShouldBe("auto");
        agent.Events.Select(e => e.Name).ShouldContain("antiphon.user_prompt");
        agent.Events.Select(e => e.Name).ShouldContain("antiphon.agent_session");
        Has(agent, "gen_ai.usage.input_tokens").ShouldBeFalse("usage only on leaves: the chat spans carry it now");
        Has(agent, "llm.token_count.total").ShouldBeFalse();
        Attr(agent, "antiphon.usage.input_tokens").ShouldBe(1000L);
        Attr(agent, "gen_ai.request.model").ShouldBe("claude-opus", "the reviewer keeps its model and provider");
    }

    [Test]
    public void Span_ids_are_deterministic_and_the_default_trace_is_unchanged()
    {
        var (run, reviewer) = SampleRun();
        var session = Session(reviewer,
        [
            Entry(1, TranscriptKinds.UserPrompt, 0, text: "go"),
            Entry(2, TranscriptKinds.ToolCall, 1, api: "msg_1", tool: "Grep", toolUseId: "toolu_1", usage: (10, 1, null, null)),
            Entry(3, TranscriptKinds.ToolResult, 2, toolUseId: "toolu_1", text: "hit"),
        ]);

        var first = ReviewTraceMapper.Map(run, Now, sessions: [session]);
        var again = ReviewTraceMapper.Map(run, Now.AddHours(1), sessions: [session]);
        again.Spans.Select(s => s.SpanId).ShouldBe(first.Spans.Select(s => s.SpanId));
        first.Spans.Select(s => s.SpanId).Distinct().Count().ShouldBe(first.Spans.Count);
        ReviewTraceIds.SessionChat(run.Id, reviewer.Id, "msg_1").ShouldBe(ReviewTraceIds.SessionChat(run.Id, reviewer.Id, "msg_1"));
        ReviewTraceIds.SessionChat(run.Id, reviewer.Id, "msg_1").ShouldNotBe(ReviewTraceIds.SessionTool(run.Id, reviewer.Id, "msg_1"));
        ReviewTraceIds.SessionChat(run.Id, reviewer.Id, "msg_1").ShouldNotBe(ReviewTraceIds.SessionChat(Guid.NewGuid(), reviewer.Id, "msg_1"));

        var plain = ReviewTraceMapper.Map(run, Now);
        var empty = ReviewTraceMapper.Map(run, Now, sessions: []);
        ReviewTraceWriter.ToJsonLines(empty).ShouldBe(ReviewTraceWriter.ToJsonLines(plain), "no sessions means the #112 export, byte for byte");
        first.Spans.Count.ShouldBe(plain.Spans.Count + 2);
    }

    [Test]
    public void Repeated_call_ids_across_sessions_get_distinct_spans()
    {
        var (run, reviewer) = SampleRun();
        var one = Session(reviewer, [Entry(1, TranscriptKinds.TurnEnd, 1, api: "turn-1", stop: "end_turn", usage: (5, 1, null, null))], attempt: 1);
        var two = Session(reviewer, [Entry(1, TranscriptKinds.TurnEnd, 3, api: "turn-1", stop: "end_turn", usage: (6, 2, null, null))], attempt: 2);

        var trace = ReviewTraceMapper.Map(run, Now, sessions: [two, one]);
        var chats = trace.Spans.Where(s => s.Name.StartsWith("chat ", StringComparison.Ordinal) && s.ParentSpanId == SpanOf(trace, reviewer).SpanId).ToList();
        chats.Count.ShouldBe(2);
        chats[0].SpanId.ShouldBe(ReviewTraceIds.SessionChat(run.Id, reviewer.Id, "turn-1"), "attempts map in order");
        chats[1].SpanId.ShouldBe(ReviewTraceIds.SessionChat(run.Id, reviewer.Id, "turn-1#2"));
    }

    [Test]
    public void Spans_past_the_cap_become_a_remainder_event()
    {
        var (run, reviewer) = SampleRun();
        var rows = new List<TranscriptEntry>();
        for (var index = 0; index < ReviewTraceMapper.MaxSessionSpansPerReviewer + 500; index++)
            rows.Add(Entry(index + 1, TranscriptKinds.ToolCall, 1, tool: "Read", toolUseId: $"toolu_{index}"));
        var session = Session(reviewer, rows);

        var trace = ReviewTraceMapper.Map(run, Now, sessions: [session]);
        var agent = SpanOf(trace, reviewer);
        trace.Spans.Count(s => s.ParentSpanId == agent.SpanId).ShouldBe(ReviewTraceMapper.MaxSessionSpansPerReviewer);
        var remainder = agent.Events.Single(e => e.Name == "antiphon.session.truncated");
        Attr(remainder, "antiphon.session.spans_omitted").ShouldBe(500L);
        Has(agent, "gen_ai.usage.input_tokens").ShouldBeTrue("no chat span was emitted, so the reviewer keeps its usage");
    }

    [Test]
    public void Events_past_the_cap_are_counted()
    {
        var (run, reviewer) = SampleRun();
        var rows = Enumerable.Range(1, ReviewTraceMapper.MaxSessionEventsPerReviewer + 10)
            .Select(index => Entry(index, TranscriptKinds.QueueEnqueue, 1)).ToList();

        var trace = ReviewTraceMapper.Map(run, Now, sessions: [Session(reviewer, rows)]);
        var agent = SpanOf(trace, reviewer);
        agent.Events.Count(e => e.Name == "antiphon.queue.enqueue").ShouldBe(ReviewTraceMapper.MaxSessionEventsPerReviewer);
        Attr(agent.Events.Single(e => e.Name == "antiphon.session.truncated"), "antiphon.session.events_omitted").ShouldBe(10L);
    }

    [Test]
    public void Api_error_stub_is_an_error_chat_span()
    {
        var (run, reviewer) = SampleRun();
        var stub = Entry(2, TranscriptKinds.AssistantText, 2, text: "API Error: 529 overloaded");
        stub.IsApiError = true;
        stub.ApiErrorClass = "server_error";
        stub.Uuid = "stub-uuid";
        var end = Entry(3, TranscriptKinds.TurnEnd, 2, stop: "stop_sequence");
        end.IsApiError = true;
        end.ApiErrorClass = "server_error";
        end.Uuid = "stub-uuid";

        var trace = ReviewTraceMapper.Map(run, Now, sessions: [Session(reviewer, [Entry(1, TranscriptKinds.UserPrompt, 0, text: "go"), stub, end])]);
        var chat = trace.Spans.Single(s => s.Name.StartsWith("chat ", StringComparison.Ordinal) && s.ParentSpanId == SpanOf(trace, reviewer).SpanId);
        chat.StatusCode.ShouldBe(ReviewTraceMapper.StatusError);
        chat.StatusMessage.ShouldBe("server_error");
        Attr(chat, "error.type").ShouldBe("server_error");
        Has(chat, "gen_ai.response.id").ShouldBeFalse("a stub has no API call id");
    }

    [Test]
    public void Codex_turn_is_one_chat_span_and_unattributed_reasoning_is_a_reviewer_event()
    {
        var (run, reviewer) = SampleRun();
        reviewer.Provider = "delegate-codex";
        reviewer.Model = "gpt-5";
        var session = Session(reviewer,
        [
            Entry(1, TranscriptKinds.UserPrompt, 0, text: "review"),
            Entry(2, TranscriptKinds.Thinking, 1, text: "reasoning"),
            Entry(3, TranscriptKinds.AssistantText, 2, text: "commentary"),
            Entry(4, TranscriptKinds.AssistantText, 5, api: "turn-abc", text: "final answer"),
            Entry(5, TranscriptKinds.TurnEnd, 5, api: "turn-abc", stop: "end_turn", usage: (900, 120, 800, null)),
        ], kind: AgentKind.Codex);

        var trace = ReviewTraceMapper.Map(run, Now, sessions: [session]);
        var agent = SpanOf(trace, reviewer);
        var chat = trace.Spans.Single(s => s.ParentSpanId == agent.SpanId);
        chat.Name.ShouldBe("chat gpt-5");
        chat.Start.ShouldBe(T0, "the turn starts at its prompt");
        chat.End.ShouldBe(T0.AddMinutes(5));
        Attr(chat, "gen_ai.provider.name").ShouldBe("openai");
        Attr(chat, "gen_ai.usage.input_tokens").ShouldBe(900L);
        Attr(chat, "gen_ai.usage.cache_read.input_tokens").ShouldBe(800L);
        Attr(chat, "antiphon.output.chars").ShouldBe((long)"final answer".Length);
        agent.Events.Select(e => e.Name).ShouldContain("antiphon.thinking");
    }

    [Test]
    public void Tool_call_without_a_result_ends_at_the_next_row_or_stays_open()
    {
        var (run, reviewer) = SampleRun();
        var finished = Session(reviewer,
        [
            Entry(1, TranscriptKinds.ToolCall, 1, tool: "read_file", toolUseId: "call-1"),
            Entry(2, TranscriptKinds.TurnEnd, 4, api: "p1", stop: "end_turn"),
        ], kind: AgentKind.Grok);
        var open = Session(reviewer, [Entry(1, TranscriptKinds.ToolCall, 6, tool: "grep", toolUseId: "call-2")], kind: AgentKind.Grok,
            attempt: 2, open: true);

        var trace = ReviewTraceMapper.Map(run, Now, sessions: [finished, open]);
        var tools = trace.Spans.Where(s => s.Name.StartsWith("execute_tool", StringComparison.Ordinal)).ToList();
        tools[0].End.ShouldBe(T0.AddMinutes(4));
        Attr(tools[0], "antiphon.tool.result").ShouldBe("unrecorded");
        tools[0].StatusCode.ShouldBe(ReviewTraceMapper.StatusUnset);
        tools[1].End.ShouldBe(Now, "an open task's last tool call runs to export time");
        Attr(tools[1], "antiphon.in_progress").ShouldBe(true);
    }

    [Test]
    public void One_shot_reviewer_gets_no_session_spans()
    {
        var (run, reviewer) = SampleRun();
        reviewer.Transport = ReviewTransport.OneShot;
        var session = Session(reviewer, [Entry(1, TranscriptKinds.TurnEnd, 1, api: "x", usage: (1, 1, null, null))]);

        ReviewTraceMapper.Map(run, Now, sessions: [session]).Spans.Count.ShouldBe(ReviewTraceMapper.Map(run, Now).Spans.Count);
    }

    [Test]
    public async Task Service_reads_sessions_only_with_the_flag_through_the_run_scope_and_the_task_window()
    {
        var store = new InMemoryReviewStore();
        var (granted, reviewer) = SampleRun(Granted);
        var (hidden, hiddenReviewer) = SampleRun(Other);
        store.Runs.AddRange(granted, hidden);
        var session = new AgentSession
        {
            Id = Guid.NewGuid(), DefinitionName = "reviewer", AgentKind = AgentKind.ClaudeCode, Status = SessionStatus.Stopped,
            CreatedAt = T0, StartedAt = T0, Cwd = "/tmp",
        };
        store.Sessions.Add(session);
        store.Tasks.Add(ReviewerTask(granted, reviewer, session, dispatched: T0.AddMinutes(10), completed: T0.AddMinutes(20)));
        store.Tasks.Add(ReviewerTask(hidden, hiddenReviewer, session, dispatched: T0.AddMinutes(10), completed: T0.AddMinutes(20)));
        // A pooled session: the earlier task's call, this task's call, and a later task's call.
        store.Transcripts.Add(Stored(session, Entry(1, TranscriptKinds.TurnEnd, 5, api: "before", usage: (1, 1, null, null))));
        store.Transcripts.Add(Stored(session, Entry(2, TranscriptKinds.TurnEnd, 15, api: "mine", usage: (2, 2, null, null))));
        store.Transcripts.Add(Stored(session, Entry(3, TranscriptKinds.TurnEnd, 25, api: "after", usage: (3, 3, null, null))));
        var service = new ReviewTraceExportService(store, Reads(store), Outsider, TimeProvider.System,
            Options.Create(new ReviewDecisionSettings()), Options.Create(new ReviewCompletionSettings()));

        var plain = await service.ExportAsync(granted.Id, "jsonl", CancellationToken.None);
        plain.Content.ShouldNotContain("antiphon.transcript.session_id");
        var withSessions = await service.ExportAsync(granted.Id, "jsonl", sessions: true, CancellationToken.None);
        withSessions.Content.ShouldContain("\"gen_ai.response.id\":\"mine\"");
        withSessions.Content.ShouldNotContain("\"before\"", Case.Sensitive, "the pooled session's earlier task is outside the window");
        withSessions.Content.ShouldNotContain("\"after\"", Case.Sensitive, "the pooled session's later task is outside the window");
        (await service.ExportAsync(granted.Id, null, sessions: true, CancellationToken.None)).Content.ShouldContain("\"resourceSpans\"");
        await Should.ThrowAsync<Antiphon.Server.Application.Exceptions.MaskedNotFoundException>(
            () => service.ExportAsync(hidden.Id, "jsonl", sessions: true, CancellationToken.None));

        var scope = new ReviewRunScope([Granted]);
        (await store.ReviewerSessionsAsync(scope, hidden.Id, 10, 10, CancellationToken.None)).ShouldBeEmpty(
            "a run outside the scope reads no session");
        (await store.ReviewerSessionsAsync(scope, granted.Id, 10, 0, CancellationToken.None)).Single().RowsTruncated.ShouldBeTrue();
    }

    private const string Granted = "https://github.example/api/v3/|1";
    private const string Other = "https://github.example/api/v3/|2";
    private static readonly ReviewViewer Outsider = new("outsider", null, [], new HashSet<string>(StringComparer.Ordinal) { Granted });

    private static ReviewReadScope Reads(IReviewStore store) => new(store,
        Options.Create(new ReviewSettings { Auth = { Mode = ReviewAuthModes.GitHub } }),
        new CodeHostRouter([], Options.Create(new ReviewCodeHostSettings())));

    private static (ReviewRun Run, ReviewNodeExecution Reviewer) SampleRun(string repositoryKey = Granted)
    {
        var runId = Guid.NewGuid();
        var fanOut = Node(runId, "review", ReviewNodeKind.FanOut, 1, null);
        var reviewer = Node(runId, "reviewer", ReviewNodeKind.Agent, 2, "security");
        reviewer.Provider = "delegate-claudecode";
        reviewer.Model = "claude-opus";
        reviewer.Transport = ReviewTransport.Seat;
        reviewer.InputTokens = 1000;
        reviewer.OutputTokens = 200;
        reviewer.CostUsd = 0.5m;
        reviewer.OutputJson = ReviewWalk.ToJson(new ReviewerOutput([], [], "clean", [], null, 2));
        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "octo/repo", ProviderRepositoryKey = repositoryKey, PrNumber = 7,
            Title = "change", AuthorLogin = "octocat", BaseSha = "base", HeadSha = "head", CreatedAt = T0,
        };
        var run = new ReviewRun
        {
            Id = runId, SubjectId = subject.Id, Subject = subject, Status = ReviewRunStatus.Closed, Stage = ReviewStage.Done,
            StartedAt = T0, UpdatedAt = T0.AddMinutes(25),
            Iterations = [new ReviewIteration { Id = Guid.NewGuid(), RunId = runId, Iteration = 1, Round = 1, Trigger = "opened", StartedAt = T0 }],
            Nodes = [fanOut, reviewer],
        };
        return (run, reviewer);
    }

    private static ReviewNodeExecution Node(Guid runId, string nodeId, ReviewNodeKind kind, int sequence, string? item) => new()
    {
        Id = Guid.NewGuid(), RunId = runId, NodeId = nodeId, Iteration = 1, Sequence = sequence, Kind = kind,
        Status = ReviewNodeStatus.Succeeded, ItemKey = item, Summary = $"{nodeId} done",
        StartedAt = T0, CompletedAt = T0.AddMinutes(25),
    };

    private static AgentTask ReviewerTask(ReviewRun run, ReviewNodeExecution reviewer, AgentSession session, DateTime dispatched, DateTime completed)
    {
        var id = ReviewPackTaskIdentity.ForAttempt(run.Id, 1, "security", reviewer.Id, 1);
        return new AgentTask
        {
            Id = id, RootTaskId = id, Goal = "review", Title = "Security review", Role = AgentTaskRole.Review,
            Status = AgentTaskStatus.Succeeded, WorkingDirectory = "/tmp", CreatedAt = dispatched, DispatchedAt = dispatched,
            CompletedAt = completed, ReviewerRunId = run.Id, ReviewerNodeId = reviewer.Id, ReviewerAttempt = 1, AgentSessionId = session.Id,
        };
    }

    private static ReviewerSessionTranscript Session(ReviewNodeExecution reviewer, IReadOnlyList<TranscriptEntry> entries,
        AgentKind kind = AgentKind.ClaudeCode, int attempt = 1, bool open = false)
    {
        DateTime? completed = open ? null : T0.AddMinutes(20);
        var sessionId = new Guid(attempt, 0, 0, [0, 0, 0, 0, 0, 0, 0, (byte)kind]);
        return new ReviewerSessionTranscript(reviewer.Id, ReviewPackTaskIdentity.ForAttempt(reviewer.RunId, 1, "security", reviewer.Id, attempt),
            attempt, sessionId, kind, completed is not null, completed, entries.Select(ReviewerTranscriptRow.From).ToList(), RowsTruncated: false);
    }

    private static TranscriptEntry Entry(long sequence, string kind, int minute, string? api = null, string? text = null,
        (int? Input, int? Output, int? CacheRead, int? CacheCreation)? usage = null, string? model = null, string? tool = null,
        string? toolUseId = null, string? input = null, bool? isError = null, string? stop = null) => new()
    {
        Id = Guid.NewGuid(), Sequence = sequence, Kind = kind, Timestamp = T0.AddMinutes(minute), CreatedAt = T0.AddMinutes(minute),
        ApiCallId = api, Text = text, Model = model, ToolName = tool, ToolUseId = toolUseId, ToolInput = input, ToolIsError = isError,
        StopReason = stop, InputTokens = usage?.Input, OutputTokens = usage?.Output, CacheReadTokens = usage?.CacheRead,
        CacheCreationTokens = usage?.CacheCreation,
    };

    private static TranscriptEntry Stored(AgentSession session, TranscriptEntry entry)
    {
        entry.AgentSessionId = session.Id;
        return entry;
    }

    private static ReviewTraceSpan SpanOf(ReviewTrace trace, ReviewNodeExecution node) =>
        trace.Spans.Single(s => s.Attributes.Any(a => a.Key == "antiphon.node.execution_id" && (string)a.Value == node.Id.ToString()));

    private static bool Has(ReviewTraceSpan span, string key) => span.Attributes.Any(a => a.Key == key);

    private static string Values(IEnumerable<KeyValuePair<string, object>> attributes) =>
        string.Join("|", attributes.Select(a => a.Value is string[] items ? string.Join(",", items) : a.Value.ToString()));

    private static object Attr(ReviewTraceSpan span, string key) => span.Attributes.Single(a => a.Key == key).Value;

    private static object Attr(ReviewTraceEvent item, string key) => item.Attributes.Single(a => a.Key == key).Value;
}
