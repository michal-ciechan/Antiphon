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
/// The runner's A2A endpoint with the Grok agent beside Codex (docs/session-runner-a2a.md), through the SDK client, over
/// the production registration and route mapping, with fake grok and codex processes. No grok, no codex, no network beyond
/// loopback.
/// </summary>
[Category("Unit")]
public class GrokA2AEndpointTests
{
    private const string PrivatePrompt = "synthetic-private-prompt-2862";

    [Test]
    [Arguments("grok")]
    [Arguments("codex")]
    [Arguments("claude")]
    [Arguments("router")]
    public async Task An_exception_stores_failed_and_allows_the_next_turn(string source)
    {
        var routingFault = source == "router";
        var logs = new List<string>();
        await using var host = await Host.StartAsync(new() { ["SessionRunner:A2A:MaxConcurrentTurns"] = "1" },
            routingFault ? new ThrowingContextLookup() : null, logs);
        var agent = routingFault ? "codex" : source;
        var metadata = Agent(agent);
        if (!routingFault)
            metadata[HeadlessA2AAgent.CwdKey] = JsonSerializer.SerializeToElement("bad\0path");

        var reply = await host.Client.SendMessageAsync(Send(PrivatePrompt, metadata: metadata));
        var failed = reply.Task.ShouldNotBeNull();
        var saved = (await host.Store.GetTaskAsync(failed.Id)).ShouldNotBeNull();
        saved.Status.State.ShouldBe(TaskState.Failed);
        var exceptionType = routingFault ? nameof(InvalidOperationException) : nameof(ArgumentException);
        saved.Status.Message.ShouldNotBeNull().Parts.ShouldHaveSingleItem().Text
            .ShouldBe($"An unexpected {exceptionType} interrupted the A2A turn.");
        string warning;
        lock (logs)
            warning = logs.Single(line => line.Contains("unexpected turn exception", StringComparison.Ordinal));
        warning.ShouldContain(exceptionType);
        warning.ShouldContain(routingFault ? "Synthetic routing failure." : "path");
        warning.ShouldContain(routingFault ? nameof(ThrowingContextLookup.HasContext) : nameof(HeadlessA2AAgent.ExecuteAsync));
        warning.ShouldNotContain(PrivatePrompt);

        host.Codex.Script(CodexTurn("ready"));
        host.Launcher.Script(GrokLines.Turn("ready"));
        host.Claude.Script(ClaudeLines.Turn("ready"));
        var next = await host.Client.SendMessageAsync(Send("next", saved.ContextId, Agent(agent)));
        var completed = next.Task.ShouldNotBeNull();
        completed.Status.State.ShouldBe(TaskState.Completed);
        ArtifactText(completed).ShouldBe("ready");
    }

    [Test]
    public async Task First_turn_creates_a_grok_session_and_the_next_turn_in_the_context_resumes_it()
    {
        await using var host = await Host.StartAsync();
        host.Launcher.Script(GrokLines.Turn("noted"), GrokLines.Turn("heron"));

        var first = await host.Client.SendMessageAsync(Send("Remember heron."));
        var task = first.Task.ShouldNotBeNull();
        task.Status.State.ShouldBe(TaskState.Completed);
        ArtifactText(task).ShouldBe("noted");
        var metadata = task.Artifacts!.Single().Metadata.ShouldNotBeNull();
        var session = metadata[GrokA2AAgent.SessionIdKey].GetString().ShouldNotBeNull();
        Guid.TryParse(session, out _).ShouldBeTrue();
        metadata[HeadlessA2AAgent.AgentKey].GetString().ShouldBe("grok");
        metadata[GrokA2AAgent.UsageKey].GetProperty("usage").GetProperty("output_tokens").GetInt32().ShouldBe(45);
        metadata[GrokA2AAgent.UsageKey].GetProperty("total_cost_usd_ticks").GetInt64().ShouldBe(127000000);

        var second = await host.Client.SendMessageAsync(Send("Which word?", task.ContextId));
        second.Task!.Status.State.ShouldBe(TaskState.Completed);
        ArtifactText(second.Task).ShouldBe("heron");

        var starts = host.Launcher.Starts.ToArray();
        starts.Length.ShouldBe(2);
        Flag(starts[0], "--session-id").ShouldBe(session);
        starts[0].Arguments.ShouldNotContain("--resume");
        Flag(starts[1], "--resume").ShouldBe(session);
        starts[1].Arguments.ShouldNotContain("--session-id");
        Flag(starts[0], "--output-format").ShouldBe("streaming-json");
        Flag(starts[0], "--cwd").ShouldBe(host.Root);
        starts[0].WorkingDirectory.ShouldBe(host.Root);
        starts[0].Stdin.ShouldBeNull();
        host.Launcher.Prompts.ShouldBe(new[] { "Remember heron.", "Which word?" });
        // The prompt went through a file, never the command line, and the file is gone after the turn.
        starts[0].Arguments.ShouldNotContain("Remember heron.");
        File.Exists(Flag(starts[0], "--prompt-file")).ShouldBeFalse();
    }

    [Test]
    public async Task Streaming_maps_text_and_tool_calls_to_progress_and_ends_with_the_final_text()
    {
        await using var host = await Host.StartAsync();
        host.Launcher.Script(new FakeTurn([
            GrokLines.Thought("Look at the tree first."),
            GrokLines.Text("Checking "),
            GrokLines.Text("the tree."),
            GrokLines.ToolCall("call_1", "run_terminal_cmd", "execute", new { command = "git status" }),
            GrokLines.ToolUpdate("call_1", "completed"),
            GrokLines.ToolCall("call_2", "read_file", "read", new { target_file = "README.md" }),
            GrokLines.ToolUpdate("call_2", "failed"),
            GrokLines.Usage,
            GrokLines.Text("Clean."),
            """{"type":"plan","entries":[]}""",
            GrokLines.End(),
        ]));

        var progress = new List<string>();
        string? artifact = null;
        TaskState? final = null;
        await foreach (var update in host.Client.SendStreamingMessageAsync(Send("Is the tree clean?")))
        {
            if (update.StatusUpdate is { } status)
            {
                final = status.Status.State;
                if (status.Status.Message?.Parts.FirstOrDefault()?.Text is { } text) progress.Add(text);
            }
            if (update.ArtifactUpdate is { } piece) artifact = piece.Artifact.Parts.Single().Text;
        }

        progress.ShouldContain("Starting a Grok session.");
        progress.ShouldContain("Checking the tree.");
        progress.ShouldContain("ran: git status");
        progress.ShouldContain("read: README.md");
        progress.ShouldContain("failed: read_file");
        progress.ShouldNotContain("Clean.");
        progress.ShouldNotContain("Look at the tree first.");
        artifact.ShouldBe("Clean.");
        final.ShouldBe(TaskState.Completed);
    }

    [Test]
    public async Task Failures_report_grok_errors_stop_reasons_and_crashes()
    {
        await using var host = await Host.StartAsync();
        host.Launcher.Script(
            new FakeTurn(["""{"type":"error","message":"Couldn't start session: boom"}"""], ExitCode: 1),
            new FakeTurn([GrokLines.Text("partial"), GrokLines.End(stopReason: "max_turn_requests")]),
            new FakeTurn([GrokLines.Text("half")], ExitCode: 3, Stderr: "panicked at agent.rs"));

        var errored = await host.Client.SendMessageAsync(Send("one"));
        errored.Task!.Status.State.ShouldBe(TaskState.Failed);
        errored.Task.Status.Message!.Parts.Single().Text.ShouldBe("Couldn't start session: boom");
        errored.Task.Status.Message.Metadata![HeadlessA2AAgent.AgentKey].GetString().ShouldBe("grok");

        var capped = await host.Client.SendMessageAsync(Send("two"));
        capped.Task!.Status.State.ShouldBe(TaskState.Failed);
        capped.Task.Status.Message!.Parts.Single().Text.ShouldBe("Grok stopped the turn: max_turn_requests.");

        var crashed = await host.Client.SendMessageAsync(Send("three"));
        crashed.Task!.Status.State.ShouldBe(TaskState.Failed);
        var reason = crashed.Task.Status.Message!.Parts.Single().Text!;
        reason.ShouldContain("Grok exited 3 without ending the turn.");
        reason.ShouldContain("panicked at agent.rs");
    }

    [Test]
    public async Task A_failed_first_turn_that_never_started_the_session_creates_it_again_next_time()
    {
        await using var host = await Host.StartAsync();
        host.Launcher.Script(
            new FakeTurn(["""{"type":"error","message":"Couldn't start session: network"}"""], ExitCode: 1),
            GrokLines.Turn("ok"));

        var failed = await host.Client.SendMessageAsync(Send("one"));
        failed.Task!.Status.State.ShouldBe(TaskState.Failed);
        var retried = await host.Client.SendMessageAsync(Send("two", failed.Task.ContextId));
        retried.Task!.Status.State.ShouldBe(TaskState.Completed);

        var starts = host.Launcher.Starts.ToArray();
        Flag(starts[1], "--session-id").ShouldBe(Flag(starts[0], "--session-id"));
        starts[1].Arguments.ShouldNotContain("--resume");
    }

    [Test]
    public async Task Signed_out_grok_fails_with_the_grok_login_remedy()
    {
        await using var host = await Host.StartAsync();
        host.SignIn.SignedIn = false;

        var refused = await host.Client.SendMessageAsync(Send("hello"));
        refused.Task!.Status.State.ShouldBe(TaskState.Failed);
        refused.Task.Status.Message!.Parts.Single().Text!.ShouldContain("grok login");
        host.Launcher.Starts.ShouldBeEmpty();

        // auth.json present but rejected: grok says so on stderr and exits.
        host.SignIn.SignedIn = true;
        host.Launcher.Script(new FakeTurn([], ExitCode: 1, Stderr: "Token expired. Run `grok login` to re-authenticate."));
        var expired = await host.Client.SendMessageAsync(Send("hello"));
        expired.Task!.Status.State.ShouldBe(TaskState.Failed);
        expired.Task.Status.Message!.Parts.Single().Text.ShouldBe(GrokTurnRunner.SignInRemedy);
    }

    [Test]
    public async Task Cancel_kills_the_grok_turn()
    {
        await using var host = await Host.StartAsync();
        var blocking = new FakeTurn([GrokLines.Text("working")], Block: true);
        host.Launcher.Script(blocking);

        var started = await host.Client.SendMessageAsync(Send("long job", configuration: new SendMessageConfiguration { ReturnImmediately = true }));
        var task = started.Task.ShouldNotBeNull();
        await blocking.Running.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var canceled = await host.Client.CancelTaskAsync(new CancelTaskRequest { Id = task.Id });
        canceled.Status.State.ShouldBe(TaskState.Canceled);
        blocking.Killed.ShouldBeTrue();
    }

    [Test]
    public async Task The_agent_is_chosen_per_new_context_and_codex_still_works()
    {
        await using var host = await Host.StartAsync();
        host.Launcher.Script(GrokLines.Turn("from grok"));
        host.Codex.Script(CodexTurn("from codex"), CodexTurn("codex again"));

        var grok = await host.Client.SendMessageAsync(Send("hi"));
        ArtifactText(grok.Task!).ShouldBe("from grok");

        var codex = await host.Client.SendMessageAsync(Send("hi", metadata: Agent("codex")));
        codex.Task!.Status.State.ShouldBe(TaskState.Completed);
        ArtifactText(codex.Task).ShouldBe("from codex");
        var codexMetadata = codex.Task.Artifacts!.Single().Metadata!;
        codexMetadata[HeadlessA2AAgent.AgentKey].GetString().ShouldBe("codex");
        codexMetadata[CodexA2AAgent.ThreadIdKey].GetString().ShouldBe(CodexThread);
        host.Codex.Starts.Single().Arguments[0].ShouldBe("exec");

        // A context stays with its agent: omitting the name continues it, naming the other one is refused.
        var again = await host.Client.SendMessageAsync(Send("more", codex.Task.ContextId));
        ArtifactText(again.Task!).ShouldBe("codex again");
        host.Codex.Starts.Last().Arguments.Take(2).ShouldBe(new[] { "exec", "resume" });
        var switched = await host.Client.SendMessageAsync(Send("more", codex.Task.ContextId, Agent("grok")));
        switched.Task!.Status.State.ShouldBe(TaskState.Rejected);
        switched.Task.Status.Message!.Parts.Single().Text!.ShouldContain("runs on codex");

        var unknown = await host.Client.SendMessageAsync(Send("hi", metadata: Agent("gemini")));
        unknown.Task!.Status.State.ShouldBe(TaskState.Rejected);
        unknown.Task.Status.Message!.Parts.Single().Text!.ShouldContain("grok, codex, claude");

        host.Launcher.Starts.Count.ShouldBe(1);
        host.Codex.Starts.Count.ShouldBe(2);
    }

    [Test]
    public async Task DefaultAgent_codex_sends_unnamed_contexts_to_codex_and_the_card_lists_every_agent()
    {
        await using var host = await Host.StartAsync(new() { ["SessionRunner:A2A:DefaultAgent"] = "codex" });
        host.Codex.Script(CodexTurn("from codex"));

        var reply = await host.Client.SendMessageAsync(Send("hi"));
        ArtifactText(reply.Task!).ShouldBe("from codex");
        host.Launcher.Starts.ShouldBeEmpty();

        var card = await new A2ACardResolver(host.BaseAddress, host.Http).GetAgentCardAsync();
        card.Skills.Select(skill => skill.Id).ShouldBe(new[] { "grok", "codex", "claude" });
        card.Description.ShouldContain(HeadlessA2AAgent.AgentKey);
    }

    [Test]
    public async Task Grok_only_endpoint_refuses_codex()
    {
        await using var host = await Host.StartAsync(new() { ["SessionRunner:A2A:Agents"] = "grok" });
        var refused = await host.Client.SendMessageAsync(Send("hi", metadata: Agent("codex")));
        refused.Task!.Status.State.ShouldBe(TaskState.Rejected);
        host.Codex.Starts.ShouldBeEmpty();
    }

    private const string CodexThread = "01a21d07-2f88-7e43-ae73-9e82362e42a1";

    private static FakeTurn CodexTurn(string answer) => new([
        $$"""{"type":"thread.started","thread_id":"{{CodexThread}}"}""",
        JsonSerializer.Serialize(new { type = "item.completed", item = new { id = "item_0", type = "agent_message", text = answer } }),
        """{"type":"turn.completed","usage":{"input_tokens":10,"output_tokens":6}}""",
    ]);

    private static Dictionary<string, JsonElement> Agent(string name) =>
        new() { [HeadlessA2AAgent.AgentKey] = JsonSerializer.SerializeToElement(name) };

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

    private sealed class ThrowingContextLookup : IRunnerA2AAgent
    {
        private int _tries;
        public string Name => "test";
        public bool HasContext(string contextId) => Interlocked.Increment(ref _tries) == 1
            ? throw new InvalidOperationException($"Synthetic routing failure. {PrivatePrompt}")
            : false;
        public Task ExecuteAsync(RequestContext context, AgentEventQueue queue, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task CancelAsync(RequestContext context, AgentEventQueue queue, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<bool> StopTurnAsync(string taskId, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly DirectoryInfo _root;

        private Host(WebApplication app, DirectoryInfo root, FakeTurnLauncher launcher, FakeTurnLauncher codex, FakeTurnLauncher claude,
            FakeSignIn signIn, Uri baseAddress)
        {
            _app = app;
            _root = root;
            Launcher = launcher;
            Codex = codex;
            Claude = claude;
            SignIn = signIn;
            BaseAddress = baseAddress;
            Http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            Client = new A2AClient(new Uri(baseAddress, "a2a"), Http);
        }

        /// <summary>The fake grok.</summary>
        public FakeTurnLauncher Launcher { get; }
        public FakeTurnLauncher Codex { get; }
        public FakeTurnLauncher Claude { get; }
        public ITaskStore Store => _app.Services.GetRequiredService<ITaskStore>();
        public FakeSignIn SignIn { get; }
        public Uri BaseAddress { get; }
        public HttpClient Http { get; }
        public A2AClient Client { get; }
        public string Root => _root.FullName;

        public static async Task<Host> StartAsync(Dictionary<string, string?>? extra = null, IRunnerA2AAgent? extraAgent = null,
            List<string>? logs = null)
        {
            var root = Directory.CreateTempSubdirectory("antiphon-a2a-grok-test-");
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Test" });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            if (logs is not null) builder.Services.AddSingleton<ILogger<RunnerA2ATaskEnds>>(new ListLogger<RunnerA2ATaskEnds>(logs));
            var settings = new Dictionary<string, string?>
            {
                ["SessionRunner:A2A:Enabled"] = "true",
                ["SessionRunner:A2A:WorkspaceRoot"] = root.FullName,
                ["SessionRunner:A2A:PublicUrl"] = "http://127.0.0.1",
            };
            foreach (var (key, value) in extra ?? []) settings[key] = value;
            builder.Configuration.AddInMemoryCollection(settings);
            builder.Services.AddRunnerA2A(builder.Configuration).AddGrokA2A(builder.Configuration).AddClaudeA2A(builder.Configuration);
            var launcher = new FakeTurnLauncher();
            var codex = new FakeTurnLauncher();
            var claude = new FakeTurnLauncher();
            var signIn = new FakeSignIn();
            builder.Services.AddSingleton<IGrokTurnLauncher>(launcher);
            builder.Services.AddSingleton<ICodexTurnLauncher>(codex);
            builder.Services.AddSingleton<IClaudeTurnLauncher>(claude);
            builder.Services.AddSingleton<IGrokSignInCheck>(signIn);
            if (extraAgent is not null) builder.Services.AddSingleton(extraAgent);
            var app = builder.Build();
            app.MapRunnerA2A();
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            new Uri(address).Port.ShouldNotBe(17204);
            new Uri(address).Port.ShouldNotBe(17291);
            return new Host(app, root, launcher, codex, claude, signIn, new Uri(address.TrimEnd('/') + "/"));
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
