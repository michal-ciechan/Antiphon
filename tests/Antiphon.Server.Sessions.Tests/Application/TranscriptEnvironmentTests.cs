using System.Text.Json;
using Antiphon.Server.Application.Services;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class TranscriptEnvironmentTests
{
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
        env.GetProperty("api_key").GetString().ShouldBe("***");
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
