using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class TranscriptEnvironmentTests
{
    [Test]
    [Arguments(TranscriptKinds.UserPrompt, 0)]
    [Arguments(TranscriptKinds.UserPrompt, 610)]
    [Arguments(TranscriptKinds.QueuedUserPrompt, 0)]
    [Arguments(TranscriptKinds.QueuedUserPrompt, 610)]
    [Arguments(TranscriptKinds.ToolResult, 0)]
    public async Task Environment_assignment_in_a_receipt_confirms_one_delivery(string kind, int padding)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await BridgeQueueHarness.CreateAsync(new()
        {
            ConnectionString = schema.ConnectionString, AlwaysOn = true, ClaudeDialogObservation = true,
            TimeProvider = QueueTestClock.SkippingDelays()
        });
        await h.InsertTurnAsync("earlier question", "earlier answer");
        var body = new string('a', padding) +
            "Run it with ANTHROPIC_API_KEY=abc docker compose up, then report the exit code and the last line.";
        string Record(string submitted) => kind == TranscriptKinds.ToolResult
            ? $"{GrokQuestionTool.CompletedAnswerPrefix} \"q\"=\"{submitted}\"" : submitted;
        // The harness normally inserts directly into the database, bypassing ingestion.
        h.Adapter.OnSubmitted = submitted => h.Runtime.PersistTranscriptAsync(h.SessionId,
            [new(h.SessionId, 4, kind, "receipt", null, h.Clock.GetUtcNow(), "user", Record(submitted),
                null, null, null, null, null)]);

        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, CancellationToken.None);

        await using var db = h.CreateObserverContext();
        var message = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId);
        message.DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
        message.Status.ShouldBe(QueuedMessageStatus.Sent);
        h.Adapter.SubmittedBodies.ShouldBe([body]);
        h.Adapter.Killed.ShouldBeFalse();
        var row = await db.TranscriptEntries.SingleAsync(t => t.AgentSessionId == h.SessionId && t.Uuid == "receipt");
        row.Text.ShouldBe(Record(body));
        SessionTranscriptRedaction.Mask(row.Text).ShouldNotBeNull().ShouldContain("ANTHROPIC_API_KEY=***");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Recovery_matches_the_stored_payload_and_rejects_another_command(bool terminal)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await BridgeQueueHarness.CreateAsync(new() { ConnectionString = schema.ConnectionString });
        await using var db = h.CreateObserverContext();
        var generation = await db.AgentSessions.Where(s => s.Id == h.SessionId).Select(s => s.StartedAt).SingleAsync();
        var call = new SessionRunnerTranscriptEvent(h.SessionId, 1, TranscriptKinds.ToolCall, null, null,
            h.Clock.GetUtcNow(), "assistant", "GH_TOKEN=example", "Bash", """{"command":"GH_TOKEN=example ls"}""",
            "call", null, null);
        await h.Runtime.PersistTranscriptAsync(h.SessionId, [call]);
        if (terminal)
            await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Stopped));

        async Task<bool> MatchesAsync(SessionRunnerTranscriptEvent source)
        {
            h.Runner.SetTranscript(new(h.SessionId, [source], 1, AcceptedStartedAt: generation, TerminalComplete: terminal));
            if (terminal)
                return await ChannelOutboundTerminalTranscript.CatchUpAsync(new ChannelOutboundTerminalTranscriptStore(db),
                    h.Provider, h.SessionId, default) is not null;
            return (await h.Runtime.ProbeWorkingTranscriptAsync(h.SessionId, default)).Outcome == TranscriptRecoveryOutcome.CheckedWorking;
        }

        (await MatchesAsync(call)).ShouldBeTrue();
        (await MatchesAsync(call with { ToolInput = """{"command":"GH_TOKEN=example pwd"}""" })).ShouldBeFalse();
    }

    [Test]
    [Arguments("""{"command":"env | grep GH_TOKEN=","description":"Find the token"}""")]
    [Arguments("""{"pattern":"API_KEY=","path":"src"}""")]
    [Arguments("""{"file_path":"src/a.js","old_string":"let next_token = ","new_string":"let next = "}""")]
    public async Task Empty_assignment_keeps_all_tool_fields(string input)
    {
        await using var f = await SessionStateTestFixture.CreateAsync();
        await f.Runtime.PersistTranscriptAsync(f.SessionId, [f.Event(1, "ToolUse") with { ToolInput = input }]);
        var stored = (await f.RowsAsync()).Single().ToolInput;
        JsonNode.DeepEquals(JsonNode.Parse(stored!), JsonNode.Parse(input)).ShouldBeTrue();
    }

    [Test]
    public async Task Tool_values_are_masked_after_decoding_and_clipped_input_falls_back_to_text()
    {
        await using var f = await SessionStateTestFixture.CreateAsync();
        var call = f.Event(1, "ToolUse") with
        {
            ToolInput = """{"args":["GH_TOKEN\u003dexample","echo ok",3,true,null],"env":{"API_KEY":"","OTHER_TOKEN":false,"GH_TOKEN":"example"},"path":"src"}"""
        };
        var clipped = f.Event(2, "ToolUse") with { ToolInput = "{\"command\":\"GH_TOKEN=sample…[truncated]" };
        await f.Runtime.PersistTranscriptAsync(f.SessionId, [call, clipped]);
        var rows = await f.RowsAsync();
        var expected = JsonNode.Parse("""{"args":["GH_TOKEN=***","echo ok",3,true,null],"env":{"API_KEY":"","OTHER_TOKEN":false,"GH_TOKEN":"***"},"path":"src"}""");
        JsonNode.DeepEquals(JsonNode.Parse(rows[0].ToolInput!), expected).ShouldBeTrue();
        rows[1].ToolInput.ShouldBe("{\"command\":\"GH_TOKEN=***…[truncated]");
    }

    [Test]
    public async Task Stored_code_prose_and_references_are_unchanged()
    {
        const string text = """
            let next_token = tokens[0];
            has_external_api_key=false
            ANTIPHON_TASK_TOKEN: never print it
            GH_TOKEN  is set
            GH_TOKEN=$GH_TOKEN
            GH_TOKEN=
            GH_TOKEN=''
            """;
        await using var f = await SessionStateTestFixture.CreateAsync();
        await f.Runtime.PersistTranscriptAsync(f.SessionId, [f.Event(1, "AssistantText", text: text)]);
        (await f.RowsAsync()).Single().Text.ShouldBe(text);
    }

    [Test]
    public async Task Unset_values_keep_valid_json_and_cut_quoted_values_keep_the_runner_marker()
    {
        await using var f = await SessionStateTestFixture.CreateAsync();
        var call = f.Event(1, "ToolUse", text: "ANTIPHON_TASK_TOKEN=\"sample…[truncated]") with
        {
            ToolInput = """{"env":{"ANTIPHON_TASK_TOKEN":null,"SERVICE_TOKEN":"sample"}}"""
        };
        await f.Runtime.PersistTranscriptAsync(f.SessionId, [call]);
        var row = (await f.RowsAsync()).Single();
        row.ToolInput.ShouldBe("""{"env":{"ANTIPHON_TASK_TOKEN":null,"SERVICE_TOKEN":"***"}}""");
        row.Text.ShouldBe("ANTIPHON_TASK_TOKEN=\"***…[truncated]");
    }

    [Test]
    public async Task Stored_rows_and_deferred_display_omit_values_without_changing_replay_identity()
    {
        await using var f = await SessionStateTestFixture.CreateAsync();
        var output = f.Event(1, "ToolResult", text: "ANTIPHON_TASK_TOKEN=sample-one\r\nPATH=here\nGH_TOKEN=sample-two")
            with { Uuid = null };
        var call = f.Event(2, "ToolUse") with
        {
            ToolInput = """{"env":{"ANTIPHON_TASK_TOKEN":"sample-three","api_key":"sample-four","MODE":"ok"},"command":"export OTHER_SECRET='some words'"}"""
        };
        var prompt = f.Event(3, "UserPrompt", text: "Use $ANTIPHON_TASK_TOKEN and read ANTIPHON_TASK_TOKEN_FILE=path");
        await f.Runtime.PersistTranscriptAsync(f.SessionId, [output, call, prompt]);
        await f.Runtime.PersistTranscriptAsync(f.SessionId, [output with { Sequence = 11 }, call, prompt]);
        var rows = await f.RowsAsync();
        rows.Count.ShouldBe(3);
        rows[0].Text.ShouldBe("ANTIPHON_TASK_TOKEN=***\r\nPATH=here\nGH_TOKEN=***");
        using var input = JsonDocument.Parse(rows[1].ToolInput!);
        var env = input.RootElement.GetProperty("env");
        env.GetProperty("ANTIPHON_TASK_TOKEN").GetString().ShouldBe("***");
        env.GetProperty("api_key").GetString().ShouldBe("sample-four");
        SessionTranscriptRedaction.Mask(rows[1].ToolInput).ShouldNotBeNull().ShouldNotContain("sample-four");
        env.GetProperty("MODE").GetString().ShouldBe("ok");
        input.RootElement.GetProperty("command").GetString().ShouldBe("export OTHER_SECRET='***'");
        rows[2].Text.ShouldBe(prompt.Text);
        await using var db = f.Db();
        var actions = await db.SessionRuntimeActions.Where(a => a.AgentSessionId == f.SessionId).ToListAsync();
        foreach (var row in rows)
        {
            var restored = SessionRuntimeActionCoordinator.RestoreTranscriptPayload(row,
                actions.Single(a => a.TranscriptEntryId == row.Id));
            restored.Text.ShouldBe(row.Text);
            restored.ToolInput.ShouldBe(row.ToolInput);
        }
    }
}
