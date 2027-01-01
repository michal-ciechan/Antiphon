using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>Keys and passwords do not leave in a session's transcript, by the route or the live push.</summary>
[Category("Unit")]
public sealed class SessionTranscriptRedactionTests
{
    private static readonly string Pat = "ghp_" + new string('a', 36);

    [Test]
    [Arguments("""{"a":1,"a":2,"command":"GH_TOKEN=sample"}""", """{"a":1,"a":2,"command":"GH_TOKEN=***"}""")]
    [Arguments("""{"text":"\uD800","command":"GH_TOKEN=sample"}""", """{"text":"\uD800","command":"GH_TOKEN=***"}""")]
    [Arguments("""{"env":{"GH_TOKEN":"$GH_TOKEN"}}""", """{"env":{"GH_TOKEN":"$GH_TOKEN"}}""")]
    public void Stored_tool_input_keeps_references_and_unrelated_fields(string input, string expected)
    {
        var entry = new SessionRunnerTranscriptEvent(Guid.NewGuid(), 1, "ToolCall", "u", null, null, "assistant",
            null, "Bash", input, "t1", null, null);
        TranscriptEnvironment.ForStorage(entry).ToolInput.ShouldBe(expected);
    }

    [Test]
    [Arguments("export ANTIPHON_TASK_TOKEN=example; echo ok", "export ANTIPHON_TASK_TOKEN=***; echo ok")]
    [Arguments("ANTIPHON_TASK_TOKEN    example\r\nHOME    here", "ANTIPHON_TASK_TOKEN    ***\r\nHOME    here")]
    [Arguments("api_token: 'some words'", "api_token: '***'")]
    [Arguments("ANTIPHON_OPERATOR_TOKEN=partial…[truncated]", "ANTIPHON_OPERATOR_TOKEN=***…[truncated]")]
    [Arguments("""{"env":{"SERVICE_API_KEY":"a\"b","PORT":"123"}}""", """{"env":{"SERVICE_API_KEY":"***","PORT":"123"}}""")]
    [Arguments("""{"command":"ANTIPHON_TASK_TOKEN=example\nls"}""", """{"command":"ANTIPHON_TASK_TOKEN=***\nls"}""")]
    [Arguments("Use ANTIPHON_TASK_TOKEN in the environment", "Use ANTIPHON_TASK_TOKEN in the environment")]
    [Arguments("ANTIPHON_TASK_TOKEN=$ANTIPHON_TASK_TOKEN", "ANTIPHON_TASK_TOKEN=$ANTIPHON_TASK_TOKEN")]
    public void Existing_transcript_text_hides_environment_values_and_keeps_references(string text, string expected) =>
        SessionTranscriptRedaction.Mask(text).ShouldBe(expected);

    [Test]
    public void A_key_is_hidden_in_the_text_and_the_tool_input_and_the_rest_of_the_entry_is_kept()
    {
        var entry = new TranscriptEntryDto(7, "ToolUse", "u", null, null, "assistant", $"using {Pat} now", "Bash",
            $$"""{"command":"gh auth login --with {{Pat}}","password":"hunter2"}""", "t1", null, null);
        var masked = SessionTranscriptRedaction.Mask(entry);
        masked.Text.ShouldBe("using ghp_*** now");
        using var input = JsonDocument.Parse(masked.ToolInput!);
        input.RootElement.GetProperty("command").GetString().ShouldBe("gh auth login --with ghp_***");
        input.RootElement.GetProperty("password").GetString().ShouldBe("***");
        (masked with { Text = entry.Text, ToolInput = entry.ToolInput }).ShouldBe(entry);
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("{ \"command\" : \"ls -la\" }")]
    [Arguments("[12:01:02] INF ready")]
    [Arguments("The token count is 12 and the password field is empty.")]
    public void Text_without_a_secret_is_the_same_text(string? text) => SessionTranscriptRedaction.Mask(text).ShouldBe(text);

    [Test]
    public void A_cut_text_keeps_its_marker_and_hides_a_field_that_no_longer_parses()
    {
        const string cut = "…[truncated]";
        SessionTranscriptRedaction.Mask("curl -H 'Authorization: Bearer abc.def" + cut).ShouldBe("curl -H 'Authorization: Bearer ***" + cut);
        SessionTranscriptRedaction.Mask("""{"user":"db","Password": "hunt\"er2","note":"long""" + cut)
            .ShouldBe("""{"user":"db","Password": "***","note":"long""" + cut);
        SessionTranscriptRedaction.Mask("""{"token":"half-a-tok""" + cut).ShouldBe("""{"token":"***""" + "\"" + cut);
    }

    [Test]
    public void A_password_hides_its_own_line_and_not_what_follows()
    {
        SessionTranscriptRedaction.Mask("Host=db;Password=hunter2\nMigration applied; 3 rows\nDone")
            .ShouldBe("Host=db;Password=***\nMigration applied; 3 rows\nDone");
    }

    [Test]
    public void The_live_push_hides_the_same_things()
    {
        var pushed = JsonSerializer.Serialize(AgentSessionRuntime.ToTranscriptPayload(new SessionRunnerTranscriptEvent(
            Guid.NewGuid(), 1, "ToolUse", "u", null, null, "assistant", $"using {Pat}", "Bash", """{"token":"abc123"}""", "t1", null, null)));
        pushed.ShouldNotContain(Pat);
        pushed.ShouldNotContain("abc123");
        pushed.ShouldContain("ghp_***");
    }
}
