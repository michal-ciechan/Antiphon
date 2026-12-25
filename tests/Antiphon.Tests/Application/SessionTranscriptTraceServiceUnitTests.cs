using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using System.Text.Json;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// The session trace export over an in-memory <see cref="ISessionTranscriptTraceStore"/> (CARD-1729 Phase 9). The route,
/// its callers and the mapped spans stay on PostgreSQL in <c>ReviewTranscriptTraceApiTests</c>.
/// </summary>
[Category("Unit")]
public sealed class SessionTranscriptTraceServiceUnitTests
{
    private static readonly DateTime Start = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task An_unknown_session_is_not_found_before_any_row_read()
    {
        var store = new Store(null);

        await Should.ThrowAsync<NotFoundException>(() =>
            new SessionTranscriptTraceService(store, new FakeTimeProvider()).ExportAsync(Guid.NewGuid(), null, false, default));
        store.RowReads.ShouldBeEmpty();
    }

    [Test]
    [Arguments(null, false, "application/json", ".otlp.json")]
    [Arguments("jsonl", true, "application/x-ndjson", ".jsonl")]
    public async Task The_rows_are_read_once_one_past_the_cap_with_text_only_on_request(
        string? format, bool content, string contentType, string suffix)
    {
        var header = new SessionTraceHeader(Guid.NewGuid(), "", AgentKind.ClaudeCode, SessionStatus.Stopped, Start, Start,
            Start.AddMinutes(5), "claude-opus-4");
        var store = new Store(header);

        var document = await new SessionTranscriptTraceService(store, new FakeTimeProvider())
            .ExportAsync(header.Id, format, content, default);

        store.RowReads.ShouldBe([(header.Id, SessionTranscriptTraceService.MaxRows + 1, content)]);
        document.ContentType.ShouldBe(contentType);
        document.FileName.ShouldBe($"session-{header.Id:N}{suffix}");
        document.Content.ShouldContain(header.Id.ToString("N"));
    }

    // CARD-2449 V-11 FX-1: server2 /state/codex/sessions/2026/12/19/
    // rollout-2026-12-19T03-37-52-01a28c60-9ebf-7d40-8a5c-b15cd1a861c6.jsonl, file line 1036 ("ordinal":1035), verbatim.
    private const string CodexCommandRow =
        """{"timestamp":"2026-12-19T04:21:17.978Z","ordinal":1035,"type":"event_msg","payload":{"type":"item_completed","thread_id":"01a28c60-9ebf-7d40-8a5c-b15cd1a861c6","turn_id":"01a28c60-baca-7b53-9a04-b749068ac8d9","item":{"type":"CommandExecution","id":"exec-a92fe0a4-f71a-4e76-9bfb-24f37fde6716","process_id":"80954","command":["/bin/sh","-lc","scripts/antiphon checkpoints stop 20261219-041948-2341"],"cwd":"file:///work/worktrees/ws-05-d2","parsed_cmd":[{"type":"unknown","cmd":"scripts/antiphon checkpoints stop 20261219-041948-2341"}],"source":"unified_exec_startup","status":"completed","aggregated_output":"TOOL CLEANUP Removed path=/work/worktrees/ws-05-d2/.antiphon/checkpoints/20261219-041948-2341/tool reason=identity-dead\nstopped 20261219-041948-2341\n","exit_code":0,"duration":{"secs":4,"nanos":152993852}},"started_at_ms":1797654073825,"completed_at_ms":1797654077978}}""";

    // CARD-2449 V-12 FX-5: GrokTranscriptTailerTests.ToolCallRow and ReadFileCompletedUpdateRow, copied verbatim (private there; CARD-2449 moved its _meta into params).
    private const string GrokToolCallRow =
        """{"timestamp":1786999681,"method":"session/update","params":{"sessionId":"01a01178-bfe3-7493-b326-1785d2ebf7db","update":{"sessionUpdate":"tool_call","toolCallId":"call-bb331df7-4505-47df-822e-d2e29fd0a19c-0","title":"read_file","rawInput":{"target_file":"C:\\src\\Antiphon\\docs\\project-context.md","limit":150},"_meta":{"x.ai/tool":{"version":1,"name":"read_file","kind":"read","namespace":"grok_build","label":"Read","read_only":true}}},"_meta":{"totalTokens":40754,"eventId":"01a01178-bfe3-7493-b326-1785d2ebf7db-86","agentTimestampMs":1786999681651,"promptId":"fb469fb0-6940-476a-bc78-fdf757090144","streamStartMs":1786999674711,"turnStartMs":1786999655767,"updateType":"ToolCall","updateParams":{"toolCallId":"call-bb331df7-4505-47df-822e-d2e29fd0a19c-0","title":"read_file","kind":"Other","status":"Pending"}}}}""";

    private const string GrokReadFileCompletedUpdateRow =
        """{"timestamp":1786999682,"method":"session/update","params":{"sessionId":"01a01178-bfe3-7493-b326-1785d2ebf7db","update":{"sessionUpdate":"tool_call_update","toolCallId":"call-bb331df7-4505-47df-822e-d2e29fd0a19c-0","status":"completed","content":[{"type":"content","content":{"type":"text","text":"# project-context.md\nAntiphon agent context"}}]},"_meta":{"eventId":"01a01178-bfe3-7493-b326-1785d2ebf7db-90","agentTimestampMs":1786999682651,"promptId":"fb469fb0-6940-476a-bc78-fdf757090144"}}}""";

    /// <summary>CARD-2449 V-11: a normalized Codex command is one execute_tool span whose output is the command output.</summary>
    [Test]
    public async Task C2449_Codex_command_yields_one_tool_span_with_output()
    {
        var normalizer = new CodexTranscriptNormalizer();
        var span = await SingleToolSpanAsync(AgentKind.Codex, normalizer.Normalize(CodexCommandRow), "execute_tool CommandExecution");

        span.ShouldContain("identity-dead");
        span.ShouldNotContain("unrecorded");
    }

    /// <summary>CARD-2449 V-12: a normalized Grok read_file call plus its result is one execute_tool span with output.</summary>
    [Test]
    public async Task C2449_Grok_read_file_yields_one_tool_span_with_output()
    {
        var normalizer = new GrokTranscriptNormalizer();
        var parts = normalizer.Normalize(GrokToolCallRow).Concat(normalizer.Normalize(GrokReadFileCompletedUpdateRow)).ToList();
        var span = await SingleToolSpanAsync(AgentKind.Grok, parts, "execute_tool read_file");

        span.ShouldContain("Antiphon agent context");
        span.ShouldNotContain("unrecorded");
    }

    private static async Task<string> SingleToolSpanAsync(AgentKind kind, IReadOnlyList<TranscriptPart> parts, string spanName)
    {
        var rows = parts.Select((p, i) => new ReviewerTranscriptRow(
            i + 1, p.Kind, (p.Timestamp ?? new DateTimeOffset(Start)).UtcDateTime, p.Uuid, p.ApiCallId, p.Model, p.StopReason,
            p.ToolName, p.ToolUseId, p.ToolIsError, p.Kind == TranscriptKinds.ToolCall ? p.ToolInput : null, p.Text?.Length ?? 0, null,
            p.InputTokens, p.OutputTokens, p.CacheReadTokens, p.CacheCreationTokens,
            p.IsApiError, p.ApiErrorClass, p.ApiErrorStatus, p.Text)).ToList();
        var header = new SessionTraceHeader(Guid.NewGuid(), "", kind, SessionStatus.Stopped, Start, Start, Start.AddMinutes(5), null);

        var document = await new SessionTranscriptTraceService(new Store(header, rows), new FakeTimeProvider())
            .ExportAsync(header.Id, "jsonl", true, default);

        var toolSpans = document.Content.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line =>
            {
                using var json = JsonDocument.Parse(line);
                return json.RootElement.TryGetProperty("name", out var name)
                    && name.GetString()?.StartsWith("execute_tool", StringComparison.Ordinal) == true;
            })
            .ToList();
        var span = toolSpans.ShouldHaveSingleItem();
        span.ShouldContain($"\"name\":\"{spanName}\"");
        return span;
    }

    private sealed class Store(SessionTraceHeader? header, List<ReviewerTranscriptRow>? rows = null) : ISessionTranscriptTraceStore
    {
        public List<(Guid SessionId, int Take, bool IncludeText)> RowReads { get; } = [];

        public Task<SessionTraceHeader?> FindSessionAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(header?.Id == sessionId ? header : null);

        public Task<List<ReviewerTranscriptRow>> ListRowsAsync(Guid sessionId, int take, bool includeText, CancellationToken ct)
        {
            RowReads.Add((sessionId, take, includeText));
            return Task.FromResult(rows ?? new List<ReviewerTranscriptRow>
            {
                new(1, "UserPrompt", Start.AddMinutes(1), "u1", null, null, null, null, null, null, null, 5, null,
                    null, null, null, null, null, null, null, includeText ? "hello" : null),
            });
        }
    }
}
