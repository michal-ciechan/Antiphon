using Antiphon.SessionRunner.Agent2Agent;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests.Agent2Agent;

/// <summary>Grok A2A agent (docs/session-runner-a2a.md): streaming-json lines, turn arguments, access mapping, settings,
/// the sign-in check and the turn timeout, with a fake grok process.</summary>
[Category("Unit")]
public class GrokA2AUnitTests
{
    [Test]
    public void Parses_the_documented_streaming_json_lines()
    {
        GrokStreamParser.Parse("""{"type":"text","data":"Here's a summary"}""").ShouldBe(new GrokStreamEvent.Text("Here's a summary"));
        GrokStreamParser.Parse("""{"type":"thought","data":"Analyzing"}""").ShouldBe(new GrokStreamEvent.Thought("Analyzing"));
        var call = GrokStreamParser.Parse(
                """{"type":"tool_call","toolCallId":"call_1","title":"Read","kind":"read","status":"in_progress","toolName":"read_file","rawInput":{"path":"src/main.rs"},"content":[],"locations":[]}""")
            .ShouldBeOfType<GrokStreamEvent.ToolCall>();
        (call.ToolCallId, call.ToolName, call.Title, call.Kind).ShouldBe(("call_1", "read_file", "Read", "read"));
        GrokStreamParser.Summarize(call).ShouldBe("read: src/main.rs");
        GrokStreamParser.Parse("""{"type":"tool_call_update","toolCallId":"call_1","status":"completed","content":[],"rawOutput":{"lines":42}}""")
            .ShouldBe(new GrokStreamEvent.ToolCallUpdate("call_1", "completed"));
        GrokStreamParser.Parse(GrokLines.Usage).ShouldBe(new GrokStreamEvent.Other("usage"));
        GrokStreamParser.Parse("""{"type":"available_commands","tools":[],"commands":[]}""").ShouldBe(new GrokStreamEvent.Other("available_commands"));

        var end = GrokStreamParser.Parse(GrokLines.End("abc123")).ShouldBeOfType<GrokStreamEvent.End>();
        end.StopReason.ShouldBe("end_turn");
        end.SessionId.ShouldBe("abc123");
        var usage = end.Usage.ShouldNotBeNull();
        usage.GetProperty("num_turns").GetInt32().ShouldBe(2);
        usage.GetProperty("total_cost_usd").GetDouble().ShouldBe(0.0127);
        usage.TryGetProperty("cwd", out _).ShouldBeFalse();
        usage.TryGetProperty("sessionId", out _).ShouldBeFalse();

        GrokStreamParser.Parse("""{"type":"error","message":"Couldn't start session: x"}""")
            .ShouldBe(new GrokStreamEvent.Error("Couldn't start session: x", false, null));
        GrokStreamParser.Parse("""{"type":"error","message":"API error","cwd":"/repo"}""")
            .ShouldBeOfType<GrokStreamEvent.Error>().SessionStarted.ShouldBeTrue();

        GrokStreamParser.Parse("").ShouldBeNull();
        GrokStreamParser.Parse("Not signed in. Run `grok login` to authenticate.").ShouldBeNull();
        GrokStreamParser.Parse("""{"no":"type"}""").ShouldBeNull();
        GrokStreamParser.Parse("""{"type":"text"}""").ShouldBeNull();
    }

    [Test]
    public void Summarizes_tool_calls_by_kind()
    {
        Summary("execute", new { command = "dotnet test" }).ShouldBe("ran: dotnet test");
        Summary("edit", new { path = "a.cs" }).ShouldBe("edited: a.cs");
        Summary("search", new { pattern = "TODO" }).ShouldBe("searched: TODO");
        Summary("fetch", new { url = "https://a2a-protocol.org" }).ShouldBe("fetched: https://a2a-protocol.org");
        Summary("other", new { }).ShouldBe("tool: some_tool");
        Summary("execute", new { command = "echo a\necho b" + new string('x', 300) }).Length.ShouldBe(203);
    }

    [Test]
    public void Builds_new_and_resumed_turn_arguments_with_the_prompt_in_a_file()
    {
        var settings = new RunnerA2ASettings { GrokModel = "grok-4.6-build", GrokReasoningEffort = "high", GrokMaxTurns = 40 };
        GrokTurnArguments.Build(settings, new("hi", "C:/w", "6f1c", Resume: false), "C:/t/p.md").ShouldBe(new[]
        {
            "--prompt-file", "C:/t/p.md", "--output-format", "streaming-json", "--cwd", "C:/w", "--session-id", "6f1c",
            "--permission-mode", "dontAsk", "--model", "grok-4.6-build", "--reasoning-effort", "high", "--max-turns", "40",
        });
        GrokTurnArguments.Build(new RunnerA2ASettings(), new("hi", "C:/w", "6f1c", Resume: true), "C:/t/p.md").ShouldBe(new[]
        {
            "--prompt-file", "C:/t/p.md", "--output-format", "streaming-json", "--cwd", "C:/w", "--resume", "6f1c",
            "--permission-mode", "dontAsk",
        });
    }

    [Test]
    public void Maps_the_sandbox_setting_to_grok_permission_mode_and_profile()
    {
        GrokTurnArguments.Access(new RunnerA2ASettings { Sandbox = "read-only" }).ShouldBe(new[] { "--permission-mode", "dontAsk" });
        GrokTurnArguments.Access(new RunnerA2ASettings { Sandbox = "workspace-write" })
            .ShouldBe(new[] { "--always-approve", "--sandbox", "workspace" });
        GrokTurnArguments.Access(new RunnerA2ASettings { Sandbox = "danger-full-access" })
            .ShouldBe(new[] { "--always-approve", "--permission-mode", "bypassPermissions", "--sandbox", "off" });
        GrokTurnArguments.Access(new RunnerA2ASettings { Sandbox = "read-only", GrokSandbox = "strict" })
            .ShouldBe(new[] { "--permission-mode", "dontAsk", "--sandbox", "strict" });
        GrokTurnArguments.Access(new RunnerA2ASettings { Sandbox = "workspace-write", GrokSandbox = "off" })
            .ShouldBe(new[] { "--always-approve", "--sandbox", "off" });
    }

    [Test]
    public void Settings_default_to_grok_and_validate_the_agent_list()
    {
        var defaults = new RunnerA2ASettings();
        defaults.Enabled.ShouldBeFalse();
        defaults.DefaultAgentName.ShouldBe("grok");
        defaults.AgentNames.ShouldBe(new[] { "grok", "codex", "claude" });
        var root = Path.GetTempPath();
        new RunnerA2ASettings { Enabled = true, WorkspaceRoot = root }.Validate();
        new RunnerA2ASettings { Enabled = true, WorkspaceRoot = root, Agents = " Codex ", DefaultAgent = "CODEX" }.Validate();
        Should.Throw<InvalidOperationException>(() =>
                new RunnerA2ASettings { Enabled = true, WorkspaceRoot = root, Agents = "codex" }.Validate())
            .Message.ShouldContain("DefaultAgent");
        Should.Throw<InvalidOperationException>(() =>
                new RunnerA2ASettings { Enabled = true, WorkspaceRoot = root, Agents = "grok,gemini" }.Validate())
            .Message.ShouldContain("Agents");
        Should.Throw<InvalidOperationException>(() =>
                new RunnerA2ASettings { Enabled = true, WorkspaceRoot = root, GrokExecutable = " " }.Validate())
            .Message.ShouldContain("GrokExecutable");
        Should.Throw<InvalidOperationException>(() =>
                new RunnerA2ASettings { Enabled = true, WorkspaceRoot = root, GrokMaxTurns = 0 }.Validate())
            .Message.ShouldContain("GrokMaxTurns");
        // Off, nothing is checked.
        new RunnerA2ASettings { Agents = "nope" }.Validate();
    }

    [Test]
    public async Task Sign_in_check_treats_a_file_without_expires_at_as_presence()
    {
        var home = Directory.CreateTempSubdirectory("antiphon-a2a-grok-home-");
        try
        {
            var check = new GrokAuthFileSignInCheck(new RunnerA2ASettings { GrokHome = home.FullName }, NullLogger<GrokAuthProbe>.Instance);
            (await check.IsSignedInAsync(CancellationToken.None)).ShouldBe(false);
            await File.WriteAllTextAsync(Path.Combine(home.FullName, "auth.json"), "{}");
            (await check.IsSignedInAsync(CancellationToken.None)).ShouldBe(true);
            GrokAuthFileSignInCheck.Home(new RunnerA2ASettings { GrokHome = home.FullName }).ShouldBe(home.FullName);
        }
        finally { home.Delete(recursive: true); }
    }

    [Test]
    public async Task An_expired_store_fails_the_turn_before_grok_starts_and_a_live_store_runs()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-09T12:00:00Z"));
        var home = Directory.CreateTempSubdirectory("antiphon-a2a-grok-home-");
        var launcher = new FakeTurnLauncher();
        launcher.Script(GrokLines.Turn("ok"));
        try
        {
            await File.WriteAllTextAsync(Path.Combine(home.FullName, "auth.json"), Auth("2026-12-09T11:00:00.107571100Z"));
            var expired = Check(home, clock);
            var runner = new GrokTurnRunner(new RunnerA2ASettings { GrokHome = home.FullName }, launcher, expired, clock);
            var refused = await runner.RunAsync(new("hi", home.FullName, "s", Resume: false), _ => ValueTask.CompletedTask,
                CancellationToken.None);
            refused.Error.ShouldBe(GrokTurnRunner.SignInRemedy);
            launcher.Starts.ShouldBeEmpty();
            (await expired.IsSignedInAsync(CancellationToken.None)).ShouldBe(false);

            await File.WriteAllTextAsync(Path.Combine(home.FullName, "auth.json"), Auth("2026-12-09T13:00:00.107571100Z"));
            var live = Check(home, clock);
            var admitted = new GrokTurnRunner(new RunnerA2ASettings { GrokHome = home.FullName }, launcher, live, clock);
            (await admitted.RunAsync(new("hi", home.FullName, "s", Resume: false), _ => ValueTask.CompletedTask,
                CancellationToken.None)).Succeeded.ShouldBeTrue();
            launcher.Starts.Count.ShouldBe(1);
        }
        finally { home.Delete(recursive: true); }
    }

    [Test]
    public async Task A_signed_in_probe_is_cached_until_it_expires()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-09T12:00:00Z"));
        var home = Directory.CreateTempSubdirectory("antiphon-a2a-grok-home-");
        var auth = Path.Combine(home.FullName, "auth.json");
        try
        {
            await File.WriteAllTextAsync(auth, Auth("2026-12-09T18:00:00Z"));
            var check = Check(home, clock);
            (await check.IsSignedInAsync(CancellationToken.None)).ShouldBe(true);

            await File.WriteAllTextAsync(auth, Auth("2026-12-09T11:00:00Z"));
            (await check.IsSignedInAsync(CancellationToken.None)).ShouldBe(true);

            clock.Advance(GrokAuthProbe.DefaultSignedInCacheFor);
            (await check.IsSignedInAsync(CancellationToken.None)).ShouldBe(false);
        }
        finally { home.Delete(recursive: true); }
    }

    [Test]
    public async Task A_not_signed_in_turn_invalidates_the_probe_cache()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-09T12:00:00Z"));
        var home = Directory.CreateTempSubdirectory("antiphon-a2a-grok-home-");
        var auth = Path.Combine(home.FullName, "auth.json");
        var launcher = new FakeTurnLauncher();
        launcher.Script(new FakeTurn(
            ["""{"type":"error","message":"Not signed in. To authenticate without a browser, run: grok login --device-code"}"""],
            ExitCode: 1));
        try
        {
            await File.WriteAllTextAsync(auth, Auth("2026-12-09T18:00:00Z"));
            var check = Check(home, clock);
            (await check.IsSignedInAsync(CancellationToken.None)).ShouldBe(true);
            await File.WriteAllTextAsync(auth, Auth("2026-12-09T11:00:00Z"));

            var runner = new GrokTurnRunner(new RunnerA2ASettings { GrokHome = home.FullName }, launcher, check, clock);
            var failed = await runner.RunAsync(new("hi", home.FullName, "s", Resume: false), _ => ValueTask.CompletedTask,
                CancellationToken.None);
            failed.Error.ShouldBe(GrokTurnRunner.SignInRemedy);
            launcher.Starts.Count.ShouldBe(1);

            var again = await runner.RunAsync(new("hi", home.FullName, "s", Resume: false), _ => ValueTask.CompletedTask,
                CancellationToken.None);
            again.Error.ShouldBe(GrokTurnRunner.SignInRemedy);
            launcher.Starts.Count.ShouldBe(1);
            (await check.IsSignedInAsync(CancellationToken.None)).ShouldBe(false);
        }
        finally { home.Delete(recursive: true); }
    }

    [Test]
    public async Task A_turn_past_the_timeout_is_killed_and_fails()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-09T12:00:00Z"));
        var launcher = new FakeTurnLauncher();
        var blocking = new FakeTurn([GrokLines.Text("still going")], Block: true);
        launcher.Script(blocking);
        var cwd = Path.GetTempPath();
        var runner = new GrokTurnRunner(new RunnerA2ASettings { TurnTimeoutMinutes = 1 }, launcher, new FakeSignIn(), clock);
        var updates = new List<GrokTurnUpdate>();

        var run = runner.RunAsync(new("long job", cwd, "6f1c2d3e-0000-4000-8000-000000000001", Resume: false), update =>
        {
            updates.Add(update);
            return ValueTask.CompletedTask;
        }, CancellationToken.None);
        await blocking.Running.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromMinutes(1));
        var result = await run.WaitAsync(TimeSpan.FromSeconds(10));

        blocking.Killed.ShouldBeTrue();
        result.Succeeded.ShouldBeFalse();
        result.Error.ShouldBe("Grok turn timed out after 1 minute(s).");
        result.SessionStarted.ShouldBeTrue();
        result.FinalMessage.ShouldBe("still going");
        updates.OfType<GrokTurnUpdate.SessionStarted>().ShouldHaveSingleItem();
    }

    [Test]
    public async Task Sign_in_is_checked_before_grok_starts()
    {
        var launcher = new FakeTurnLauncher();
        var runner = new GrokTurnRunner(new RunnerA2ASettings(), launcher, new FakeSignIn { SignedIn = false }, TimeProvider.System);
        var result = await runner.RunAsync(new("hi", Path.GetTempPath(), "s", Resume: false), _ => ValueTask.CompletedTask,
            CancellationToken.None);
        result.Error.ShouldBe(GrokTurnRunner.SignInRemedy);
        launcher.Starts.ShouldBeEmpty();

        // Cannot tell (no home configured on a phone-home runner): the turn runs.
        launcher.Script(GrokLines.Turn("ok"));
        var unknown = new GrokTurnRunner(new RunnerA2ASettings(), launcher, new FakeSignIn { SignedIn = null }, TimeProvider.System);
        (await unknown.RunAsync(new("hi", Path.GetTempPath(), "s", Resume: false), _ => ValueTask.CompletedTask,
            CancellationToken.None)).Succeeded.ShouldBeTrue();
    }

    private static GrokAuthFileSignInCheck Check(DirectoryInfo home, FakeTimeProvider clock) =>
        new(new RunnerA2ASettings { GrokHome = home.FullName }, NullLogger<GrokAuthProbe>.Instance, clock);

    private static string Auth(string expiresAt) =>
        "{\"https://auth.example/::00000000-0000-4000-8000-000000000001\":{\"key\":\"not-a-token\",\"expires_at\":\""
        + expiresAt + "\"}}";

    private static string Summary(string kind, object rawInput) =>
        GrokStreamParser.Summarize((GrokStreamEvent.ToolCall)GrokStreamParser.Parse(GrokLines.ToolCall("c", "some_tool", kind, rawInput))!);
}
