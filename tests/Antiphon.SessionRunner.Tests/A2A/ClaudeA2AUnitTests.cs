using Antiphon.SessionRunner.Agent2Agent;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests.Agent2Agent;

/// <summary>
/// Claude A2A agent (GitHub #369, docs/session-runner-a2a.md): stream-json lines captured from Claude Code 2.1.354, turn
/// arguments, the access mapping, settings, the environment, sign-in failures, the store-mismatch retry and the timeout,
/// with a fake claude process.
/// </summary>
[Category("Unit")]
public class ClaudeA2AUnitTests
{
    private const string Sid = "6f1c2d3e-0000-4000-8000-000000000001";

    [Test]
    public void Parses_the_captured_stream_json_lines()
    {
        var init = ClaudeStreamParser.Parse(ClaudeLines.Init()).ShouldHaveSingleItem().ShouldBeOfType<ClaudeStreamEvent.Init>();
        (init.SessionId, init.Model).ShouldBe((ClaudeLines.Session, "claude-opus-5-6"));
        ClaudeStreamParser.Parse(ClaudeLines.Text("Let me look.")).ShouldBe(new ClaudeStreamEvent[] { new ClaudeStreamEvent.Text("Let me look.") });
        var glob = ClaudeStreamParser.Parse(ClaudeLines.CapturedGlobCall).ShouldHaveSingleItem().ShouldBeOfType<ClaudeStreamEvent.ToolUse>();
        (glob.Id, glob.Name).ShouldBe(("toolu_fake1", "Glob"));
        ClaudeStreamParser.Summarize(glob).ShouldBe("searched: *.md");
        ClaudeStreamParser.Parse(ClaudeLines.ToolResult("toolu_fake1", "README.md"))
            .ShouldBe(new ClaudeStreamEvent[] { new ClaudeStreamEvent.ToolResult("toolu_fake1", false) });
        ClaudeStreamParser.Parse(ClaudeLines.ToolResult("toolu_2", "boom", isError: true))
            .ShouldBe(new ClaudeStreamEvent[] { new ClaudeStreamEvent.ToolResult("toolu_2", true) });
        ClaudeStreamParser.Parse(ClaudeLines.Denied("toolu_3", "Bash"))
            .ShouldBe(new ClaudeStreamEvent[] { new ClaudeStreamEvent.PermissionDenied("toolu_3", "Bash") });
        ClaudeStreamParser.Parse(ClaudeLines.ApiRetry(2, 529, "overloaded"))
            .ShouldBe(new ClaudeStreamEvent[] { new ClaudeStreamEvent.ApiRetry(2, 10, 529, "overloaded") });

        var result = ClaudeStreamParser.Parse(ClaudeLines.Result("OK")).ShouldHaveSingleItem().ShouldBeOfType<ClaudeStreamEvent.Result>();
        (result.Subtype, result.IsError, result.Answer, result.SessionId).ShouldBe(("success", false, "OK", ClaudeLines.Session));
        result.Errors.ShouldBeEmpty();
        var usage = result.Usage.ShouldNotBeNull();
        usage.GetProperty("num_turns").GetInt32().ShouldBe(2);
        usage.GetProperty("total_cost_usd").GetDouble().ShouldBe(0.0003);
        usage.GetProperty("usage").GetProperty("output_tokens").GetInt32().ShouldBe(7);
        usage.GetProperty("modelUsage").GetProperty("claude-opus-5-6").GetProperty("outputTokens").GetInt32().ShouldBe(7);
        usage.GetProperty("duration_ms").GetInt32().ShouldBe(1270);
        usage.TryGetProperty("session_id", out _).ShouldBeFalse();
        usage.TryGetProperty("permission_denials", out _).ShouldBeFalse();

        var missing = ClaudeStreamParser.Parse(ClaudeLines.CapturedNoConversation).ShouldHaveSingleItem().ShouldBeOfType<ClaudeStreamEvent.Result>();
        (missing.Subtype, missing.IsError, missing.Answer).ShouldBe(("error_during_execution", true, null));
        missing.Errors.ShouldHaveSingleItem().ShouldStartWith("No conversation found with session ID");

        // An assistant line with several blocks gives them in order; thinking is not reported.
        ClaudeStreamParser.Parse(
                """{"type":"assistant","message":{"content":[{"type":"thinking","thinking":"hm"},{"type":"text","text":"a"},{"type":"tool_use","id":"t","name":"Read","input":{"file_path":"x.cs"}}]},"parent_tool_use_id":null}""")
            .Select(item => item.GetType().Name).ShouldBe(new[] { "Text", "ToolUse" });
        ClaudeStreamParser.Parse(ClaudeLines.Thinking("Look first.")).ShouldBeEmpty();
        // A subagent's lines are not the turn's own progress.
        ClaudeStreamParser.Parse(ClaudeLines.Text("from a subagent", parent: "toolu_9")).ShouldBeEmpty();

        ClaudeStreamParser.Parse("").ShouldBeEmpty();
        ClaudeStreamParser.Parse("Error: Session ID 1 is already in use.").ShouldBeEmpty();
        ClaudeStreamParser.Parse("""{"no":"type"}""").ShouldBeEmpty();
        ClaudeStreamParser.Parse("""{"type":"stream_event","event":{}}""").ShouldBeEmpty();
        ClaudeStreamParser.Parse("""{"type":"system","subtype":"hook_started"}""").ShouldBeEmpty();
    }

    [Test]
    public void Summarizes_tool_calls_by_name()
    {
        Summary("Bash", new { command = "dotnet test" }).ShouldBe("ran: dotnet test");
        Summary("PowerShell", new { command = "Get-ChildItem" }).ShouldBe("ran: Get-ChildItem");
        Summary("Edit", new { file_path = "a.cs" }).ShouldBe("edited: a.cs");
        Summary("Write", new { file_path = "b.cs" }).ShouldBe("edited: b.cs");
        Summary("NotebookEdit", new { notebook_path = "n.ipynb" }).ShouldBe("edited: n.ipynb");
        Summary("Read", new { file_path = "README.md" }).ShouldBe("read: README.md");
        Summary("Grep", new { pattern = "TODO" }).ShouldBe("searched: TODO");
        Summary("WebSearch", new { query = "a2a protocol" }).ShouldBe("searched: a2a protocol");
        Summary("WebFetch", new { url = "https://a2a-protocol.org" }).ShouldBe("fetched: https://a2a-protocol.org");
        Summary("mcp__github__get_issue", new { number = 369 }).ShouldBe("tool: mcp__github__get_issue");
        Summary("Bash", new { command = "echo a\necho b" + new string('x', 300) }).Length.ShouldBe(203);
    }

    [Test]
    public void Builds_new_and_resumed_turn_arguments_without_the_prompt()
    {
        var settings = new RunnerA2ASettings { ClaudeModel = "opus", ClaudeEffort = "xhigh", ClaudeMaxTurns = 40 };
        ClaudeTurnArguments.Build(settings, new("secret prompt", "C:/w", Sid, Resume: false)).ShouldBe(new[]
        {
            "-p", "--output-format", "stream-json", "--verbose", "--session-id", Sid, "--permission-mode", "dontAsk",
            "--model", "opus", "--effort", "xhigh", "--max-turns", "40",
        });
        ClaudeTurnArguments.Build(new RunnerA2ASettings(), new("secret prompt", "C:/w", Sid, Resume: true)).ShouldBe(new[]
        {
            "-p", "--output-format", "stream-json", "--verbose", "--resume", Sid, "--permission-mode", "dontAsk",
        });
    }

    [Test]
    public void Maps_the_sandbox_setting_to_a_claude_permission_mode()
    {
        ClaudeTurnArguments.PermissionMode(new RunnerA2ASettings { Sandbox = "read-only" }).ShouldBe("dontAsk");
        ClaudeTurnArguments.PermissionMode(new RunnerA2ASettings { Sandbox = "workspace-write" }).ShouldBe("acceptEdits");
        ClaudeTurnArguments.PermissionMode(new RunnerA2ASettings { Sandbox = "danger-full-access" }).ShouldBe("bypassPermissions");
    }

    [Test]
    public void Settings_serve_claude_by_default_and_validate_its_options()
    {
        var root = Path.GetTempPath();
        new RunnerA2ASettings().Serves(RunnerA2ASettings.ClaudeAgent).ShouldBeTrue();
        new RunnerA2ASettings { Enabled = true, WorkspaceRoot = root, Agents = "claude", DefaultAgent = "Claude", ClaudeEffort = "max" }.Validate();
        Should.Throw<InvalidOperationException>(() =>
                new RunnerA2ASettings { Enabled = true, WorkspaceRoot = root, ClaudeEffort = "ultra" }.Validate())
            .Message.ShouldContain("ClaudeEffort must be one of low, medium, high, xhigh, max");
        Should.Throw<InvalidOperationException>(() =>
                new RunnerA2ASettings { Enabled = true, WorkspaceRoot = root, ClaudeEffort = "High" }.Validate())
            .Message.ShouldContain("ClaudeEffort");
        Should.Throw<InvalidOperationException>(() =>
                new RunnerA2ASettings { Enabled = true, WorkspaceRoot = root, ClaudeMaxTurns = 0 }.Validate())
            .Message.ShouldContain("ClaudeMaxTurns");
        Should.Throw<InvalidOperationException>(() =>
                new RunnerA2ASettings { Enabled = true, WorkspaceRoot = root, ClaudeExecutable = " " }.Validate())
            .Message.ShouldContain("ClaudeExecutable");
        // Not served, the executable is not needed.
        new RunnerA2ASettings { Enabled = true, WorkspaceRoot = root, Agents = "grok", ClaudeExecutable = " " }.Validate();
    }

    [Test]
    public async Task The_prompt_goes_on_stdin_and_api_keys_are_not_inherited()
    {
        var launcher = new FakeTurnLauncher();
        launcher.Script(ClaudeLines.Turn("ok"), ClaudeLines.Turn("ok"));
        var plain = new ClaudeTurnRunner(new RunnerA2ASettings(), launcher, TimeProvider.System);
        (await plain.RunAsync(new("summarise it", "C:/w", Sid, Resume: false), _ => ValueTask.CompletedTask, CancellationToken.None))
            .Succeeded.ShouldBeTrue();
        var configured = new ClaudeTurnRunner(new RunnerA2ASettings { ClaudeConfigDir = "D:/claude-a2a", ClaudeExecutable = "C:/bin/claude.exe" },
            launcher, TimeProvider.System);
        (await configured.RunAsync(new("again", "C:/w", Sid, Resume: true), _ => ValueTask.CompletedTask, CancellationToken.None))
            .Succeeded.ShouldBeTrue();

        var starts = launcher.Starts.ToArray();
        starts[0].Executable.ShouldBe("claude");
        starts[0].Stdin.ShouldBe("summarise it");
        starts[0].Arguments.ShouldNotContain("summarise it");
        starts[0].WorkingDirectory.ShouldBe("C:/w");
        starts[0].RemovedEnvironment.ShouldNotBeNull().ShouldBe(new[] { "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN" });
        starts[0].Environment["DISABLE_AUTOUPDATER"].ShouldBe("1");
        starts[0].Environment.ContainsKey("CLAUDE_CONFIG_DIR").ShouldBeFalse();
        starts[1].Executable.ShouldBe("C:/bin/claude.exe");
        starts[1].Environment["CLAUDE_CONFIG_DIR"].ShouldBe("D:/claude-a2a");
    }

    [Test]
    public async Task A_resume_of_a_session_claude_never_stored_starts_it_instead()
    {
        var launcher = new FakeTurnLauncher();
        launcher.Script(new FakeTurn([ClaudeLines.CapturedNoConversation], ExitCode: 1,
            Stderr: $"No conversation found with session ID: {Sid}"), ClaudeLines.Turn("fresh"));
        var updates = new List<ClaudeTurnUpdate>();
        var runner = new ClaudeTurnRunner(new RunnerA2ASettings(), launcher, TimeProvider.System);

        var result = await runner.RunAsync(new("hi", "C:/w", Sid, Resume: true), Collect(updates), CancellationToken.None);

        result.Succeeded.ShouldBeTrue();
        result.FinalMessage.ShouldBe("fresh");
        result.SessionStarted.ShouldBeTrue();
        var starts = launcher.Starts.ToArray();
        starts.Length.ShouldBe(2);
        Flag(starts[0], "--resume").ShouldBe(Sid);
        Flag(starts[1], "--session-id").ShouldBe(Sid);
        updates.OfType<ClaudeTurnUpdate.SessionStarted>().ShouldHaveSingleItem();
    }

    [Test]
    public async Task A_new_session_id_claude_already_holds_is_resumed_instead()
    {
        var launcher = new FakeTurnLauncher();
        launcher.Script(new FakeTurn([], ExitCode: 1, Stderr: $"Error: Session ID {Sid} is already in use."), ClaudeLines.Turn("resumed"));
        var runner = new ClaudeTurnRunner(new RunnerA2ASettings(), launcher, TimeProvider.System);

        var result = await runner.RunAsync(new("hi", "C:/w", Sid, Resume: false), _ => ValueTask.CompletedTask, CancellationToken.None);

        result.Succeeded.ShouldBeTrue();
        result.SessionStarted.ShouldBeTrue();
        var starts = launcher.Starts.ToArray();
        Flag(starts[0], "--session-id").ShouldBe(Sid);
        Flag(starts[1], "--resume").ShouldBe(Sid);
    }

    [Test]
    public async Task Not_logged_in_fails_with_the_sign_in_remedy_and_keeps_the_stored_session()
    {
        var launcher = new FakeTurnLauncher();
        launcher.Script(new FakeTurn([
            ClaudeLines.Init("default"),
            ClaudeLines.Text("Not logged in \u00b7 Please run /login"),
            ClaudeLines.Result("Not logged in \u00b7 Please run /login", isError: true),
        ], ExitCode: 1));
        var runner = new ClaudeTurnRunner(new RunnerA2ASettings(), launcher, TimeProvider.System);

        var result = await runner.RunAsync(new("hi", "C:/w", Sid, Resume: false), _ => ValueTask.CompletedTask, CancellationToken.None);

        result.Error.ShouldBe(ClaudeTurnRunner.SignInRemedy);
        result.FinalMessage.ShouldBeNull();
        // Claude stored the session before it found no credential (measured), so the next turn resumes it.
        result.SessionStarted.ShouldBeTrue();
    }

    [Test]
    public async Task A_rejected_credential_stops_at_the_first_retry_instead_of_ten()
    {
        var launcher = new FakeTurnLauncher();
        var retrying = new FakeTurn([ClaudeLines.Init(), ClaudeLines.ApiRetry(1, 401, "authentication_failed")], Block: true);
        launcher.Script(retrying);
        var runner = new ClaudeTurnRunner(new RunnerA2ASettings(), launcher, TimeProvider.System);

        var result = await runner.RunAsync(new("hi", "C:/w", Sid, Resume: false), _ => ValueTask.CompletedTask, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        retrying.Killed.ShouldBeTrue();
        result.Error.ShouldBe(ClaudeTurnRunner.SignInRemedy);
    }

    [Test]
    public async Task Other_api_retries_are_progress_and_the_turn_goes_on()
    {
        var launcher = new FakeTurnLauncher();
        launcher.Script(new FakeTurn([ClaudeLines.Init(), ClaudeLines.ApiRetry(1, 529, "overloaded"), ClaudeLines.Text("done"), ClaudeLines.Result("done")]));
        var updates = new List<ClaudeTurnUpdate>();
        var runner = new ClaudeTurnRunner(new RunnerA2ASettings(), launcher, TimeProvider.System);

        var result = await runner.RunAsync(new("hi", "C:/w", Sid, Resume: false), Collect(updates), CancellationToken.None);

        result.Succeeded.ShouldBeTrue();
        updates.OfType<ClaudeTurnUpdate.Step>().Select(step => step.Summary).ShouldBe(new[] { "API retry 1/10: overloaded" });
    }

    [Test]
    public async Task Max_turns_and_crashes_fail_with_the_reason()
    {
        var launcher = new FakeTurnLauncher();
        launcher.Script(
            new FakeTurn([ClaudeLines.Init(), ClaudeLines.Text("Let me look."),
                ClaudeLines.Result(null, "error_max_turns", isError: true, ["Reached maximum number of turns (1)"])], ExitCode: 1),
            new FakeTurn([ClaudeLines.Init(), ClaudeLines.Text("half")], ExitCode: 3, Stderr: "FATAL ERROR: heap out of memory"),
            new FakeTurn([ClaudeLines.Init(), ClaudeLines.Result(null, "error_during_execution", isError: true)], ExitCode: 1));
        var runner = new ClaudeTurnRunner(new RunnerA2ASettings(), launcher, TimeProvider.System);

        var capped = await runner.RunAsync(new("one", "C:/w", Sid, Resume: false), _ => ValueTask.CompletedTask, CancellationToken.None);
        capped.Error.ShouldBe("Claude stopped the turn: Reached maximum number of turns (1).");
        capped.FinalMessage.ShouldBe("Let me look.");
        capped.Usage.ShouldNotBeNull().GetProperty("num_turns").GetInt32().ShouldBe(2);

        var crashed = await runner.RunAsync(new("two", "C:/w", Sid, Resume: true), _ => ValueTask.CompletedTask, CancellationToken.None);
        crashed.Error.ShouldNotBeNull().ShouldContain("Claude exited 3 without a result.");
        crashed.Error.ShouldContain("heap out of memory");

        var bare = await runner.RunAsync(new("three", "C:/w", Sid, Resume: true), _ => ValueTask.CompletedTask, CancellationToken.None);
        bare.Error.ShouldBe("Claude ended the turn with error_during_execution.");
    }

    [Test]
    public async Task A_turn_past_the_timeout_is_killed_and_fails()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-22T12:00:00Z"));
        var launcher = new FakeTurnLauncher();
        var blocking = new FakeTurn([ClaudeLines.Init(), ClaudeLines.Text("still going")], Block: true);
        launcher.Script(blocking);
        var runner = new ClaudeTurnRunner(new RunnerA2ASettings { TurnTimeoutMinutes = 1 }, launcher, clock);
        var updates = new List<ClaudeTurnUpdate>();

        var run = runner.RunAsync(new("long job", "C:/w", Sid, Resume: false), Collect(updates), CancellationToken.None);
        await blocking.Running.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromMinutes(1));
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));

        blocking.Killed.ShouldBeTrue();
        result.Error.ShouldBe("Claude turn timed out after 1 minute(s).");
        result.SessionStarted.ShouldBeTrue();
        result.FinalMessage.ShouldBe("still going");
        updates.OfType<ClaudeTurnUpdate.SessionStarted>().ShouldHaveSingleItem();
    }

    private static Func<ClaudeTurnUpdate, ValueTask> Collect(List<ClaudeTurnUpdate> updates) => update =>
    {
        updates.Add(update);
        return ValueTask.CompletedTask;
    };

    private static string Flag(HeadlessTurnStartInfo start, string flag) =>
        start.Arguments.SkipWhile(arg => arg != flag).Skip(1).First();

    private static string Summary(string name, object input) =>
        ClaudeStreamParser.Summarize((ClaudeStreamEvent.ToolUse)ClaudeStreamParser.Parse(ClaudeLines.ToolUse("t", name, input)).Single());
}
