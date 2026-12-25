using System.Text.Json;
using A2A;
using Antiphon.SessionRunner.Agent2Agent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests.Agent2Agent;

/// <summary>
/// The runner's A2A endpoint with the Claude agent beside Grok and Codex (GitHub #369, docs/session-runner-a2a.md), through
/// the SDK client, over the production registration and route mapping, with fake claude, grok and codex processes. No
/// claude, no network beyond loopback.
/// </summary>
[Category("Unit")]
public class ClaudeA2AEndpointTests
{
    [Test]
    public async Task First_turn_creates_a_claude_session_and_the_next_turn_in_the_context_resumes_it()
    {
        await using var host = await Host.StartAsync();
        host.Claude.Script(ClaudeLines.Turn("noted"), ClaudeLines.Turn("heron"));

        var first = await host.Client.SendMessageAsync(Send("Remember heron.", metadata: Agent("claude")));
        var task = first.Task.ShouldNotBeNull();
        task.Status.State.ShouldBe(TaskState.Completed);
        ArtifactText(task).ShouldBe("noted");
        var metadata = task.Artifacts!.Single().Metadata.ShouldNotBeNull();
        var session = metadata[ClaudeA2AAgent.SessionIdKey].GetString().ShouldNotBeNull();
        Guid.TryParse(session, out _).ShouldBeTrue();
        metadata[HeadlessA2AAgent.AgentKey].GetString().ShouldBe("claude");
        metadata[ClaudeA2AAgent.UsageKey].GetProperty("usage").GetProperty("output_tokens").GetInt32().ShouldBe(7);
        metadata[ClaudeA2AAgent.UsageKey].GetProperty("total_cost_usd").GetDouble().ShouldBe(0.0003);

        // The context stays with Claude without naming it again.
        var second = await host.Client.SendMessageAsync(Send("Which word?", task.ContextId));
        second.Task!.Status.State.ShouldBe(TaskState.Completed);
        ArtifactText(second.Task).ShouldBe("heron");

        var starts = host.Claude.Starts.ToArray();
        starts.Length.ShouldBe(2);
        starts[0].Arguments.Take(4).ShouldBe(new[] { "-p", "--output-format", "stream-json", "--verbose" });
        Flag(starts[0], "--session-id").ShouldBe(session);
        starts[0].Arguments.ShouldNotContain("--resume");
        Flag(starts[1], "--resume").ShouldBe(session);
        starts[1].Arguments.ShouldNotContain("--session-id");
        Flag(starts[0], "--permission-mode").ShouldBe("dontAsk");
        starts[0].WorkingDirectory.ShouldBe(host.Root);
        host.Claude.Prompts.ShouldBe(new[] { "Remember heron.", "Which word?" });
        starts[0].Arguments.ShouldNotContain("Remember heron.");
        host.Grok.Starts.ShouldBeEmpty();
        host.Codex.Starts.ShouldBeEmpty();
    }

    [Test]
    public async Task Streaming_maps_text_tool_calls_and_refusals_to_progress_and_ends_with_the_result_text()
    {
        await using var host = await Host.StartAsync();
        host.Claude.Script(new FakeTurn([
            ClaudeLines.Init(),
            ClaudeLines.Thinking("Look at the tree first."),
            ClaudeLines.Text("Checking the tree."),
            ClaudeLines.ToolUse("toolu_1", "Bash", new { command = "git status", description = "status" }),
            ClaudeLines.ToolResult("toolu_1", "clean"),
            ClaudeLines.ToolUse("toolu_2", "Write", new { file_path = "notes.md", content = "x" }),
            ClaudeLines.Denied("toolu_2", "Write"),
            ClaudeLines.ToolResult("toolu_2", "Permission to use Write has been denied", isError: true),
            ClaudeLines.ToolUse("toolu_3", "Read", new { file_path = "missing.md" }),
            ClaudeLines.ToolResult("toolu_3", "File does not exist.", isError: true),
            ClaudeLines.Text("from a subagent", parent: "toolu_9"),
            ClaudeLines.Text("Clean."),
            ClaudeLines.Result("Clean."),
        ]));

        var progress = new List<string>();
        string? artifact = null;
        TaskState? final = null;
        await foreach (var update in host.Client.SendStreamingMessageAsync(Send("Is the tree clean?", metadata: Agent("claude"))))
        {
            if (update.StatusUpdate is { } status)
            {
                final = status.Status.State;
                if (status.Status.Message?.Parts.FirstOrDefault()?.Text is { } text) progress.Add(text);
            }
            if (update.ArtifactUpdate is { } piece) artifact = piece.Artifact.Parts.Single().Text;
        }

        progress.ShouldContain("Starting a Claude session.");
        progress.ShouldContain("Checking the tree.");
        progress.ShouldContain("ran: git status");
        progress.ShouldContain("edited: notes.md");
        progress.ShouldContain("denied: Write");
        progress.ShouldNotContain("failed: Write");
        progress.ShouldContain("read: missing.md");
        progress.ShouldContain("failed: Read");
        progress.ShouldNotContain("Clean.");
        progress.ShouldNotContain("Look at the tree first.");
        progress.ShouldNotContain("from a subagent");
        artifact.ShouldBe("Clean.");
        final.ShouldBe(TaskState.Completed);
    }

    [Test]
    public async Task Failures_report_the_sign_in_remedy_max_turns_and_crashes()
    {
        await using var host = await Host.StartAsync(new() { ["SessionRunner:A2A:DefaultAgent"] = "claude" });
        host.Claude.Script(
            new FakeTurn([ClaudeLines.Init("default"), ClaudeLines.Text("Not logged in · Please run /login"),
                ClaudeLines.Result("Not logged in · Please run /login", isError: true)], ExitCode: 1),
            new FakeTurn([ClaudeLines.Init(), ClaudeLines.Result(null, "error_max_turns", isError: true,
                ["Reached maximum number of turns (3)"])], ExitCode: 1),
            new FakeTurn([ClaudeLines.Init(), ClaudeLines.Text("half")], ExitCode: 3, Stderr: "FATAL ERROR: heap out of memory"));

        var signedOut = await host.Client.SendMessageAsync(Send("one"));
        signedOut.Task!.Status.State.ShouldBe(TaskState.Failed);
        signedOut.Task.Status.Message!.Parts.Single().Text.ShouldBe(ClaudeTurnRunner.SignInRemedy);
        signedOut.Task.Status.Message.Metadata![HeadlessA2AAgent.AgentKey].GetString().ShouldBe("claude");

        var capped = await host.Client.SendMessageAsync(Send("two"));
        capped.Task!.Status.State.ShouldBe(TaskState.Failed);
        capped.Task.Status.Message!.Parts.Single().Text.ShouldBe("Claude stopped the turn: Reached maximum number of turns (3).");

        var crashed = await host.Client.SendMessageAsync(Send("three"));
        crashed.Task!.Status.State.ShouldBe(TaskState.Failed);
        var reason = crashed.Task.Status.Message!.Parts.Single().Text!;
        reason.ShouldContain("Claude exited 3 without a result.");
        reason.ShouldContain("heap out of memory");
    }

    [Test]
    public async Task A_claude_context_stays_on_claude_and_the_card_lists_it()
    {
        await using var host = await Host.StartAsync();
        host.Claude.Script(ClaudeLines.Turn("from claude"));
        host.Grok.Script(GrokLines.Turn("from grok"));

        var claude = await host.Client.SendMessageAsync(Send("hi", metadata: Agent("claude")));
        ArtifactText(claude.Task!).ShouldBe("from claude");
        var switched = await host.Client.SendMessageAsync(Send("more", claude.Task!.ContextId, Agent("grok")));
        switched.Task!.Status.State.ShouldBe(TaskState.Rejected);
        switched.Task.Status.Message!.Parts.Single().Text!.ShouldContain("runs on claude");

        // An unnamed new context still goes to the default agent, Grok.
        var grok = await host.Client.SendMessageAsync(Send("hi"));
        ArtifactText(grok.Task!).ShouldBe("from grok");

        var card = await new A2ACardResolver(host.BaseAddress, host.Http).GetAgentCardAsync();
        card.Skills.Select(skill => skill.Id).ShouldBe(new[] { "grok", "codex", "claude" });
        var skill = card.Skills.Single(item => item.Id == "claude");
        skill.Description.ShouldContain("claude -p");
        skill.Description.ShouldContain($"{HeadlessA2AAgent.AgentKey}=claude");
    }

    [Test]
    public async Task A_new_context_can_attach_to_a_claude_session_only_when_allowed()
    {
        const string existing = "0b6f7a52-5d2e-4c1a-9f3e-2a7d9c1e4b88";
        await using (var refusing = await Host.StartAsync())
        {
            var refused = await refusing.Client.SendMessageAsync(Send("hi", metadata: Attach(existing)));
            refused.Task!.Status.State.ShouldBe(TaskState.Rejected);
            refused.Task.Status.Message!.Parts.Single().Text!.ShouldContain("AllowThreadAttach is off");
            refusing.Claude.Starts.ShouldBeEmpty();
        }

        await using var host = await Host.StartAsync(new() { ["SessionRunner:A2A:AllowThreadAttach"] = "true" });
        host.Claude.Script(ClaudeLines.Turn("continued"));
        var bad = await host.Client.SendMessageAsync(Send("hi", metadata: Attach("not-a-uuid")));
        bad.Task!.Status.State.ShouldBe(TaskState.Rejected);
        bad.Task.Status.Message!.Parts.Single().Text!.ShouldContain("must be a Claude Code session id");

        var attached = await host.Client.SendMessageAsync(Send("hi", metadata: Attach(existing)));
        attached.Task!.Status.State.ShouldBe(TaskState.Completed);
        Flag(host.Claude.Starts.Single(), "--resume").ShouldBe(existing);
        attached.Task.Artifacts!.Single().Metadata![ClaudeA2AAgent.SessionIdKey].GetString().ShouldBe(existing);
    }

    [Test]
    public async Task Cancel_kills_the_claude_turn()
    {
        await using var host = await Host.StartAsync();
        var blocking = new FakeTurn([ClaudeLines.Init(), ClaudeLines.Text("working")], Block: true);
        host.Claude.Script(blocking);

        var started = await host.Client.SendMessageAsync(Send("long job", metadata: Agent("claude"),
            configuration: new SendMessageConfiguration { ReturnImmediately = true }));
        var task = started.Task.ShouldNotBeNull();
        await blocking.Running.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var canceled = await host.Client.CancelTaskAsync(new CancelTaskRequest { Id = task.Id });
        canceled.Status.State.ShouldBe(TaskState.Canceled);
        blocking.Killed.ShouldBeTrue();
    }

    [Test]
    public async Task An_endpoint_without_claude_in_Agents_refuses_it()
    {
        await using var host = await Host.StartAsync(new() { ["SessionRunner:A2A:Agents"] = "grok,codex" });
        var refused = await host.Client.SendMessageAsync(Send("hi", metadata: Agent("claude")));
        refused.Task!.Status.State.ShouldBe(TaskState.Rejected);
        refused.Task.Status.Message!.Parts.Single().Text!.ShouldContain("grok, codex");
        host.Claude.Starts.ShouldBeEmpty();
    }

    private static Dictionary<string, JsonElement> Agent(string name) =>
        new() { [HeadlessA2AAgent.AgentKey] = JsonSerializer.SerializeToElement(name) };

    private static Dictionary<string, JsonElement> Attach(string session) => new()
    {
        [HeadlessA2AAgent.AgentKey] = JsonSerializer.SerializeToElement("claude"),
        [ClaudeA2AAgent.SessionIdKey] = JsonSerializer.SerializeToElement(session),
    };

    private static string Flag(HeadlessTurnStartInfo start, string flag) =>
        start.Arguments.SkipWhile(arg => arg != flag).Skip(1).First();

    private static SendMessageRequest Send(string text, string? contextId = null,
        Dictionary<string, JsonElement>? metadata = null, SendMessageConfiguration? configuration = null) => new()
    {
        Message = new Message
        {
            Role = Role.User,
            MessageId = Guid.NewGuid().ToString("N"),
            ContextId = contextId,
            Parts = [Part.FromText(text)],
            Metadata = metadata,
        },
        Configuration = configuration,
    };

    private static string? ArtifactText(AgentTask task) => task.Artifacts.ShouldHaveSingleItem().Parts.Single().Text;

    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly DirectoryInfo _root;

        private Host(WebApplication app, DirectoryInfo root, FakeTurnLauncher claude, FakeTurnLauncher grok,
            FakeTurnLauncher codex, Uri baseAddress)
        {
            _app = app;
            _root = root;
            Claude = claude;
            Grok = grok;
            Codex = codex;
            BaseAddress = baseAddress;
            Http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            Client = new A2AClient(new Uri(baseAddress, "a2a"), Http);
        }

        public FakeTurnLauncher Claude { get; }
        public FakeTurnLauncher Grok { get; }
        public FakeTurnLauncher Codex { get; }
        public Uri BaseAddress { get; }
        public HttpClient Http { get; }
        public A2AClient Client { get; }
        public string Root => _root.FullName;

        public static async Task<Host> StartAsync(Dictionary<string, string?>? extra = null)
        {
            var root = Directory.CreateTempSubdirectory("antiphon-a2a-claude-test-");
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Test" });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            var settings = new Dictionary<string, string?>
            {
                ["SessionRunner:A2A:Enabled"] = "true",
                ["SessionRunner:A2A:WorkspaceRoot"] = root.FullName,
                ["SessionRunner:A2A:PublicUrl"] = "http://127.0.0.1",
            };
            foreach (var (key, value) in extra ?? []) settings[key] = value;
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Services.AddRunnerA2A(builder.Configuration).AddGrokA2A(builder.Configuration).AddClaudeA2A(builder.Configuration);
            var claude = new FakeTurnLauncher();
            var grok = new FakeTurnLauncher();
            var codex = new FakeTurnLauncher();
            builder.Services.AddSingleton<IClaudeTurnLauncher>(claude);
            builder.Services.AddSingleton<IGrokTurnLauncher>(grok);
            builder.Services.AddSingleton<ICodexTurnLauncher>(codex);
            builder.Services.AddSingleton<IGrokSignInCheck>(new FakeSignIn());
            var app = builder.Build();
            app.MapRunnerA2A();
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            new Uri(address).Port.ShouldNotBe(17204);
            new Uri(address).Port.ShouldNotBe(17291);
            return new Host(app, root, claude, grok, codex, new Uri(address.TrimEnd('/') + "/"));
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            Http.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
            try { _root.Delete(recursive: true); } catch (IOException) { }
        }
    }
}
