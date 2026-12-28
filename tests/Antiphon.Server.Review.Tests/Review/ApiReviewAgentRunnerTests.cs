using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Abf;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #173: the <c>api</c> reviewer transport over fake HTTP handlers and a scripted model (no provider is called): the
/// Messages request's cache breakpoints after the shared pack section and the group's checks, the warm-up that lets the first group
/// write the cache before the rest start, the usage split and the proxy's cost header (also on the HTTP completions), the call
/// records, the findings contract, the Antiphon-run tool loop (Read / Grep inside the checkout, escapes refused, output capped,
/// per-call caps), routing by run, group, repo and tier, and the CLI-vs-API A/B variant and comparison columns.
/// </summary>
[Category("Unit")]
public class ApiReviewAgentRunnerTests
{
    private const string Findings = "@abf 1 review-findings/1.0\n=== checks\nSEED-0001 pass\n=== end\n";
    private static readonly Guid RunId = Guid.Parse("6d2f7f0e-1b7c-4b8e-a1f1-0c7c3e9a5b21");

    private static readonly string SharedPack = "## Pull request\nLease fix\n\n## Diff\n"
        + string.Join("\n", Enumerable.Range(0, 200).Select(i => $"+ shared diff line {i}")) + "\n\n";

    private const string Policy = "## Reviewer instructions\nBe precise.\n";

    [Test]
    public async Task C2602_api_first_response()
    {
        var clock = new FakeTimeProvider();
        var log = new WarmupLog();
        var checkout = new FakeCheckout { OnAdd = () => clock.Advance(TimeSpan.FromSeconds(2)) };
        var model = new ScriptedModel(
            _ =>
            {
                clock.Advance(TimeSpan.FromSeconds(3));
                return Respond("", new ReviewApiToolCall("t1", ApiToolNames.Read, """{"path":"src/Lease.cs"}"""));
            },
            _ =>
            {
                clock.Advance(TimeSpan.FromSeconds(4));
                return Respond(Findings);
            });
        var root = NewRoot();
        var runner = Runner([model], Settings(tools: true), root, null,
            new ReviewReviewerSettings { PrefixAsSystemPrompt = "off" }, checkout, clock, log);
        try
        {
            var request = WarmupLog.Mark(Group("security", "SEED-0001"));
            var (_, text) = await RunToEndAsync(runner, request);
            text.ShouldBe(Findings);
            model.Requests.Count.ShouldBe(2);
            var result = model.Requests[1].Turns.ShouldHaveSingleItem().Results.ShouldHaveSingleItem();
            result.CallId.ShouldBe("t1");
            result.Content.ShouldContain("line three _lock.Release();");

            log.Leads.Length.ShouldBe(1, "one lead sample across the tool response, final answer and cleanup");
            var lead = log.Entries.ShouldHaveSingleItem();
            var sent = model.Requests[0];
            var endpoint = sent.Endpoint;
            var key = $"{RunId:N}/2/api/{endpoint.Provider}/{endpoint.Dialect}/{endpoint.Model}";
            var shared = sent.User[0];
            shared.System.ShouldBeFalse();
            shared.Text.EndsWith(SharedPack.Replace("Lease fix", WarmupLog.Marker), StringComparison.Ordinal).ShouldBeTrue();
            sent.User[1].Text.Contains("## Checks\n### SEED-0001").ShouldBeTrue();
            lead.CheckPrefix(RunId, "security", "lead", key, shared.Text.Length);
            lead.Fields["LeadFirstOutputSeconds"].ShouldBe(5d);
            const string header = ReviewReviewerSettings.DefaultCacheAffinityHeader;
            lead.CheckMetadataOnly(header, sent.Headers![header], endpoint.ApiKey!, sent.System, Policy);
        }
        finally
        {
            await runner.DisposeAsync();
            Delete(root);
        }
    }

    [Test]
    public async Task Anthropic_reviewers_put_cache_breakpoints_after_the_shared_pack_and_the_checks_and_record_the_usage_split()
    {
        var handler = new Handler(_ => Task.FromResult(Anthropic(Findings, inputTokens: 120, cacheWrite: 9_000, cacheRead: 0, output: 300, thinking: 80,
            cost: "0.0425")));
        using var http = new HttpClient(handler);
        var artifacts = new MemoryArtifacts();
        var root = NewRoot();
        await using var runner = Runner([new ReviewApiHttpModel(() => http)], Settings(), root, artifacts,
            new ReviewReviewerSettings { PrefixWarmup = "off" }); // CacheAffinity at its default, pack
        try
        {
            var location = new ReviewArtifactLocation(RunId, Guid.NewGuid(), 2, DateTime.UtcNow);
            var (security, securityText) = await RunToEndAsync(runner, Group("security", "SEED-0001") with { ArtifactLocation = location });
            await RunToEndAsync(runner, Group("style", "SEED-0002"));

            handler.Sent.Count.ShouldBe(2);
            var sent = handler.Sent[0];
            sent.Uri.ShouldBe("https://proxy.example/v1/messages");
            sent.Headers["x-api-key"].ShouldBe("sk-test-key-0123456789");
            sent.Headers.ShouldContainKey(ReviewModelCallCapture.CallIdHeader);
            var bodies = handler.Sent.Select(s => JsonNode.Parse(s.Body)!.AsObject()).ToList();
            bodies[0]["model"]!.GetValue<string>().ShouldBe("claude-opus-5-5");
            bodies[0]["system"]![0]!["text"]!.GetValue<string>().ShouldBe(ApiReviewAgentRunner.SystemPrompt);
            bodies[0]["system"]![0]!.AsObject().ContainsKey("cache_control").ShouldBeFalse();
            bodies[0].ContainsKey("tools").ShouldBeFalse("the tool loop is off by default");
            // GitHub #162 follow-up: the shared prefix is its own cached system block; the group's part is the user message.
            var systems = bodies.Select(b => b["system"]!.AsArray()).ToList();
            systems[0].Count.ShouldBe(2);
            systems[0][1]!["cache_control"]!["type"]!.GetValue<string>().ShouldBe("ephemeral", "breakpoint after the shared pack section");
            var blocks = bodies.Select(b => b["messages"]![0]!["content"]!.AsArray()).ToList();
            blocks[0].Count.ShouldBe(2);
            blocks[0][0]!["cache_control"]!["type"]!.GetValue<string>().ShouldBe("ephemeral", "breakpoint after the group's checks");
            blocks[0][1]!.AsObject().ContainsKey("cache_control").ShouldBeFalse();
            var shared = systems[0][1]!["text"]!.GetValue<string>();
            shared.ShouldEndWith(SharedPack);
            shared.ShouldBe(systems[1][1]!["text"]!.GetValue<string>(), "the shared prefix is byte-identical for every group of the iteration");
            blocks[0][0]!["text"]!.GetValue<string>().ShouldBe("## Checks\n### SEED-0001\nLook for security problems.\n");
            blocks[1][0]!["text"]!.GetValue<string>().ShouldContain("### SEED-0002");
            blocks[0][1]!["text"]!.GetValue<string>().ShouldContain("You are reviewer group security");
            // GitHub #162 follow-up: by default, the same cache affinity key (a hash of the shared prefix) on every reviewer call of the iteration.
            var affinity = handler.Sent.Select(s => s.Headers[ReviewReviewerSettings.DefaultCacheAffinityHeader]).ToList();
            affinity[0].ShouldBe("pack-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(shared)))[..16]);
            affinity[1].ShouldBe(affinity[0]);
            security.PrefixCache.ShouldNotBeNull().PrefixHitTokens.ShouldBe(0, "the first turn wrote the whole prompt");
            security.PrefixCache!.FirstTurnCacheWrite.ShouldBe(9_000);
            security.PrefixCache.PrefixTokens.ShouldBe(ReviewPrefixCacheUse.Tokens(shared.Length));

            security.Transport.ShouldBe(ReviewTransport.Http);
            security.Provider.ShouldBe("review-api");
            security.InputTokens.ShouldBe(9_120);
            security.CacheWriteTokens.ShouldBe(9_000);
            security.CacheReadTokens.ShouldBe(0);
            security.UncachedInputTokens.ShouldBe(120);
            security.OutputTokens.ShouldBe(300);
            security.ThinkingTokens.ShouldBe(80);
            security.CostUsd.ShouldBe(0.0425m, "the proxy's cost header wins over the price table");
            security.CostSource.ShouldBe(ReviewApiResponse.ProxyCostSource);
            security.Turns.ShouldBe(1);
            AbfParser.ParseReviewFindings(securityText, AbfMode.Tolerant, ["SEED-0001"]).HasErrors.ShouldBeFalse("the same review-findings contract");

            var recordPart = artifacts.Parts.Keys.Single(k => ReviewArtifactParts.TryParseCall(k.Part, out _, out var piece) && piece == "record");
            var record = ReviewModelCallRecord.Parse(artifacts.Parts[recordPart]).ShouldNotBeNull();
            record.Kind.ShouldBe("reviewer");
            record.Transport.ShouldBe("Http");
            record.ProviderCallId.ShouldBe("msg_1");
            record.Usage.ShouldBe(new ReviewModelCallUsage(9_120, 120, 9_000, 0, 300, 80));
            record.CostUsd.ShouldBe(0.0425m);
            artifacts.Parts.Keys.ShouldContain(k => k.Part == "input", "the prompt is kept like the cli reviewer's");
        }
        finally
        {
            Delete(root);
        }
    }

    [Test]
    public async Task The_first_group_writes_the_cache_before_the_others_start()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Handler(async request =>
        {
            var body = await request.Content!.ReadAsStringAsync();
            if (body.Contains("reviewer group security", StringComparison.Ordinal))
                await release.Task;
            return Anthropic(Findings, 10, 0, 0, 5);
        });
        using var http = new HttpClient(handler);
        var root = NewRoot();
        await using var runner = Runner([new ReviewApiHttpModel(() => http)], Settings(), root, null,
            new ReviewReviewerSettings { PrefixWarmupMaxWaitSeconds = 60 });
        try
        {
            var first = await runner.RunAsync(Group("security", "SEED-0001"), CancellationToken.None);
            var second = await runner.RunAsync(Group("style", "SEED-0002"), CancellationToken.None);
            await WaitUntilAsync(() => handler.Sent.Count >= 1);
            await Task.Delay(200);
            handler.Sent.Count.ShouldBe(1, "the second group waits for the first one's answer (its cache write)");

            release.SetResult();
            await runner.Completion(first.Handle!)!.WaitAsync(TimeSpan.FromSeconds(30));
            await runner.Completion(second.Handle!)!.WaitAsync(TimeSpan.FromSeconds(30));
            handler.Sent.Count.ShouldBe(2);
        }
        finally
        {
            release.TrySetResult();
            Delete(root);
        }
    }

    [Test]
    public async Task The_tool_loop_runs_read_and_grep_in_the_checkout_and_records_the_reads()
    {
        var model = new ScriptedModel(
            request => Respond("Reading.", new("t1", ApiToolNames.Read, """{"path":"src/Lease.cs","start_line":2,"end_line":3}"""),
                new("t2", ApiToolNames.Read, """{"path":"../outside.txt"}"""), new("t3", ApiToolNames.Grep, """{"pattern":"Release","glob":"*.cs"}""")),
            request => Respond(Findings));
        var artifacts = new MemoryArtifacts();
        var root = NewRoot();
        var checkout = new FakeCheckout();
        await using var runner = Runner([model], Settings(tools: true), root, artifacts, new ReviewReviewerSettings { PrefixWarmup = "off" }, checkout);
        try
        {
            var location = new ReviewArtifactLocation(RunId, Guid.NewGuid(), 2, DateTime.UtcNow);
            var (usage, text) = await RunToEndAsync(runner, Group("security", "SEED-0001") with { ArtifactLocation = location });

            text.ShouldBe(Findings);
            usage.Turns.ShouldBe(2);
            usage.ToolCalls.ShouldBe(3);
            model.Requests.Count.ShouldBe(2);
            model.Requests[0].Tools.Select(t => t.Name).ShouldBe(["Read", "Grep"]);
            model.Requests[0].System.ShouldContain("Read and Grep");
            var results = model.Requests[1].Turns.ShouldHaveSingleItem().Results;
            results[0].Content.ShouldContain("     2\tline two");
            results[0].Content.ShouldContain("     3\tline three");
            results[0].Content.ShouldNotContain("line one");
            results[1].IsError.ShouldBeTrue("a path out of the checkout is refused");
            results[2].Content.ShouldContain("src/Lease.cs:3: line three _lock.Release();");
            checkout.Calls.ShouldContain(c => c.StartsWith("add C:/repos/widgets", StringComparison.Ordinal));
            checkout.Calls.ShouldContain(c => c.StartsWith("remove C:/repos/widgets", StringComparison.Ordinal), "the checkout is removed after the call");

            var transcript = artifacts.Parts[(1, ReviewArtifactParts.Transcript)];
            ReviewTranscriptReads.Parse(transcript, new HashSet<string>(StringComparer.Ordinal) { "src/Lease.cs" })
                .ShouldContain(new ReviewTranscriptRead(ReviewTranscriptRead.Read, "src/Lease.cs"), "the eval's read columns count the api reviewer's reads");
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>CARD-2842: the runner used to delete the folder itself, right through a volume mounted in it.</summary>
    [Test]
    public async Task A_folder_the_checkout_refuses_to_delete_is_left_alone()
    {
        var root = NewRoot();
        await using var runner = Runner([new ScriptedModel(_ => Respond(Findings))], Settings(tools: true), root, null,
            new ReviewReviewerSettings { PrefixWarmup = "off" }, new FakeCheckout { Keeps = true });
        try
        {
            await RunToEndAsync(runner, Group("security", "SEED-0001"));

            File.Exists(Path.Combine(Directory.GetDirectories(root).ShouldHaveSingleItem(), "src", "Lease.cs")).ShouldBeTrue();
        }
        finally
        {
            Delete(root);
        }
    }

    [Test]
    public async Task The_tool_loop_stops_cleanly_at_a_per_call_cap_and_keeps_the_partial_output()
    {
        var model = new ScriptedModel(_ => Respond("partial: " + Findings, new ReviewApiToolCall("g", ApiToolNames.Grep, """{"pattern":"x"}""")));
        var root = NewRoot();
        var reviewers = new ReviewReviewerSettings { PrefixWarmup = "off", Limits = { MaxTurns = 2 } };
        await using var runner = Runner([model], Settings(tools: true), root, null, reviewers);
        try
        {
            var request = Group("security", "SEED-0001");
            var started = await runner.RunAsync(request, CancellationToken.None);
            await runner.Completion(started.Handle!)!.WaitAsync(TimeSpan.FromSeconds(30));
            var done = await runner.RunAsync(request with { Handle = started.Handle }, CancellationToken.None);

            done.Status.ShouldBe(ReviewAgentStatus.Completed);
            var cap = done.Cap.ShouldNotBeNull();
            cap.Limit.ShouldBe(ReviewCallLimits.Turns);
            cap.Reason.ShouldBe("MaxTurns 2 reached");
            cap.Turns.ShouldBe(2);
            model.Requests.Count.ShouldBe(2, "no call after the cap");
            done.Text.ShouldBe("partial: " + Findings);
        }
        finally
        {
            Delete(root);
        }
    }

    [Test]
    public void Read_and_grep_stay_inside_the_checkout_and_cap_their_output()
    {
        var root = NewRoot();
        try
        {
            WriteCheckout(root);
            File.WriteAllText(Path.Combine(root, ".git", "config"), "[core] secret Release");
            var tools = new ReviewApiTools(root, 60);

            tools.Resolve("src/Lease.cs").ShouldBe(Path.Combine(root, "src", "Lease.cs"));
            tools.Resolve("./src\\Lease.cs").ShouldBe(Path.Combine(root, "src", "Lease.cs"));
            tools.Resolve("../outside.txt").ShouldBeNull();
            tools.Resolve("src/../../outside.txt").ShouldBeNull();
            tools.Resolve("C:/Windows/win.ini").ShouldBeNull();
            tools.Resolve("//server/share/x").ShouldBeNull();
            tools.Resolve(".git/config").ShouldBeNull();
            tools.Resolve("").ShouldBeNull();

            var read = tools.Execute(new("r", ApiToolNames.Read, """{"path":"src/Lease.cs"}"""));
            read.IsError.ShouldBeFalse();
            read.Content.Length.ShouldBeLessThan(140);
            read.Content.ShouldContain("[cut at 60 of");
            tools.Execute(new("g", ApiToolNames.Read, """{"path":".git/config"}""")).IsError.ShouldBeTrue();
            tools.Execute(new("x", "Write", """{"path":"src/Lease.cs"}""")).IsError.ShouldBeTrue("only Read and Grep exist");
            tools.Execute(new("j", ApiToolNames.Read, "not json")).IsError.ShouldBeTrue();

            var wide = new ReviewApiTools(root, 10_000);
            var grep = wide.Execute(new("s", ApiToolNames.Grep, """{"pattern":"Release"}"""));
            grep.Content.ShouldContain("src/Lease.cs:3:");
            grep.Content.ShouldNotContain(".git", Case.Insensitive, "the repository's own folder is never searched");
            wide.Execute(new("s", ApiToolNames.Grep, """{"pattern":"Release","glob":"docs/**"}""")).Content.ShouldBe("No matches.");
            wide.Execute(new("s", ApiToolNames.Grep, """{"pattern":"("}""")).IsError.ShouldBeTrue();
        }
        finally
        {
            Delete(root);
        }
    }

    [Test]
    public void The_transport_is_chosen_by_run_then_group_then_repo_then_tier_then_instance()
    {
        var settings = new ReviewAgentSettings
        {
            Transport = "cli",
            GroupTransports = { ["security"] = "api" },
            TierTransports = { ["cheap"] = "API" },
            Repos = [new ReviewAgentRepo { Repo = "acme/widgets", Transport = "delegation" }],
        };

        settings.TransportFor(null, "style", "acme/other", "deep").ShouldBe(("cli", "instance"));
        settings.TransportFor(null, "style", "acme/other", "cheap").ShouldBe(("api", "tier"));
        settings.TransportFor(null, "style", "acme/widgets", "cheap").ShouldBe(("delegation", "repo"));
        settings.TransportFor(null, "security@cheap", "acme/widgets", "deep").ShouldBe(("api", "group"));
        settings.TransportFor(null, "security-2", "acme/widgets", "deep").ShouldBe(("api", "group"));
        settings.TransportFor("cli", "security", "acme/widgets", "cheap").ShouldBe(("cli", "run"));
        settings.TransportFor("bogus", "style", "acme/other", "deep").ShouldBe(("cli", "instance"), "an unknown run value is ignored");
        new ReviewAgentSettings().TransportFor(null, "security", "acme/widgets", "deep").ShouldBe(("delegation", "instance"), "the default is unchanged");

        settings.TransportProblems().ShouldBe([$"{ReviewAgentSettings.SectionName}:Api: set Model (or Models per tier)."]);
        new ReviewAgentSettings { GroupTransports = { ["x"] = "ssh" }, TierTransports = { ["huge"] = "api" }, Api = { Model = "m", Dialect = "openai-chat" } }
            .TransportProblems().ShouldBe([
                "Review:Agents:GroupTransports:x 'ssh' is not a reviewer transport; use 'delegation', 'cli' or 'api'.",
                "Review:Agents:TierTransports:huge: 'huge' is not a configured tier; use one of cheap, standard, deep.",
                "Review:Agents:Api:BaseUrl is required for 'openai-chat'.",
            ]);
        ReviewAgentTransports.IsKnown("api").ShouldBeTrue();
        ReviewAgentTransports.IsCli("api").ShouldBeFalse();
        Tiers().ModelFor("cheap", ["cheap", "standard", "deep"]).ShouldBe(new ReviewTierResolution<string>("sonnet-api", "standard", "cheap"));
        new ReviewAgentApiSettings { Model = "fallback" }.ModelFor("deep", ["deep"]).Value.ShouldBe("fallback");
    }

    [Test]
    public async Task The_selected_runner_sends_an_api_routed_group_to_the_api_runner_and_polls_it_there()
    {
        var model = new ScriptedModel(_ => Respond(Findings));
        var settings = Settings();
        settings.Transport = "cli";
        settings.GroupTransports["security"] = "api";
        var root = NewRoot();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IReviewApiModel>(model);
        services.AddSingleton<IReviewCheckout>(new FakeCheckout());
        services.AddSingleton(Options.Create(settings));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Options.Create(new ReviewReviewerSettings { PrefixWarmup = "off" }));
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<ApiReviewAgentRunner>(sp, root));
        await using var provider = services.BuildServiceProvider();
        try
        {
            var selected = new SelectedReviewAgentRunner(provider, Options.Create(settings));
            var request = Group("security", "SEED-0001");
            var started = await selected.RunAsync(request, CancellationToken.None);
            started.Handle.ShouldStartWith(ApiReviewAgentRunner.HandlePrefix);
            await provider.GetRequiredService<ApiReviewAgentRunner>().Completion(started.Handle!)!.WaitAsync(TimeSpan.FromSeconds(30));
            (await selected.RunAsync(request with { Handle = started.Handle }, CancellationToken.None)).Text.ShouldBe(Findings);

            // An eval variant's run-level transport sends a group the instance would run on cli to the api runner too.
            var ab = await selected.RunAsync(Group("style", "SEED-0002") with { Transport = "api" }, CancellationToken.None);
            ab.Handle.ShouldStartWith(ApiReviewAgentRunner.HandlePrefix);
            await provider.GetRequiredService<ApiReviewAgentRunner>().Completion(ab.Handle!)!.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            Delete(root);
        }
    }

    [Test]
    public async Task Openai_chat_reviewers_send_tools_as_functions_replay_the_turns_and_read_the_split_and_the_cost_header()
    {
        var handler = new Handler(_ =>
        {
            var response = Json(JsonSerializer.Serialize(new
            {
                id = "chatcmpl-1",
                model = "gpt-review",
                choices = new[]
                {
                    new
                    {
                        finish_reason = "tool_calls",
                        message = new
                        {
                            role = "assistant", content = (string?)null, annotations = Array.Empty<object>(),
                            tool_calls = new[] { new { id = "call_1", type = "function", function = new { name = "Read", arguments = """{"path":"src/Lease.cs"}""" } } },
                        },
                    },
                },
                usage = new
                {
                    prompt_tokens = 1_000, completion_tokens = 50,
                    prompt_tokens_details = new { cached_tokens = 800 }, completion_tokens_details = new { reasoning_tokens = 20 },
                },
            }));
            response.Headers.Add("x-litellm-response-cost", "0.002");
            return Task.FromResult(response);
        });
        using var http = new HttpClient(handler);
        var model = new ReviewApiHttpModel(() => http);
        var endpoint = new ReviewApiEndpoint("review-api", ReviewCompletionDialects.OpenAiChat, "https://llm.example", "gpt-review", null)
        {
            ApiKey = "sk-openai-test", Effort = "high", MaxOutputTokens = 4000,
        };
        var prior = new ReviewApiTurn("""{"role":"assistant","content":null,"tool_calls":[{"id":"call_0","type":"function","function":{"name":"Grep","arguments":"{}"}}]}""",
            [new ReviewApiToolResult("call_0", "No matches.")]);

        var response = await model.SendAsync(new ReviewApiRequest(endpoint, "system text", [new("shared ", true), new("checks", true), new(" rest")],
            ReviewApiTools.Definitions, [prior]), CancellationToken.None);

        var body = JsonNode.Parse(handler.Sent.Single().Body)!.AsObject();
        handler.Sent[0].Uri.ShouldBe("https://llm.example/v1/chat/completions");
        handler.Sent[0].Headers["Authorization"].ShouldBe("Bearer sk-openai-test");
        body["messages"]!.AsArray().Select(m => m!["role"]!.GetValue<string>()).ShouldBe(["system", "user", "assistant", "tool"]);
        body["messages"]![1]!["content"]!.GetValue<string>().ShouldBe("shared checks rest", "one stable prefix; the provider caches it");
        body["messages"]![3]!["tool_call_id"]!.GetValue<string>().ShouldBe("call_0");
        body["tools"]![0]!["type"]!.GetValue<string>().ShouldBe("function");
        body["tools"]![0]!["function"]!["name"]!.GetValue<string>().ShouldBe("Read");
        body["reasoning_effort"]!.GetValue<string>().ShouldBe("high");
        body["max_tokens"]!.GetValue<int>().ShouldBe(4000);

        response.ToolCalls.ShouldBe([new ReviewApiToolCall("call_1", "Read", """{"path":"src/Lease.cs"}""")]);
        response.Usage.CacheReadTokens.ShouldBe(800);
        response.Usage.UncachedInputTokens.ShouldBe(200);
        response.Usage.ThinkingTokens.ShouldBe(20);
        response.CostUsd.ShouldBe(0.002m);
        response.CostSource.ShouldBe(ReviewApiResponse.ProxyCostSource);
        var assistant = JsonNode.Parse(response.AssistantMessageJson)!.AsObject();
        assistant.ContainsKey("annotations").ShouldBeFalse("the replayed assistant message carries only parameter fields");
        assistant["tool_calls"]![0]!["id"]!.GetValue<string>().ShouldBe("call_1");
    }

    [Test]
    public void Anthropic_tool_turns_replay_the_assistant_content_and_move_a_rolling_breakpoint_to_the_latest_results()
    {
        var endpoint = new ReviewApiEndpoint("review-api", ReviewCompletionDialects.AnthropicMessages, null, "claude-opus-5-5", null) { ApiKey = "k" };
        var turn1 = new ReviewApiTurn("""{"role":"assistant","content":[{"type":"thinking","thinking":"","signature":"sig"},{"type":"tool_use","id":"tu_1","name":"Read","input":{"path":"a.cs"}}]}""",
            [new ReviewApiToolResult("tu_1", "content", false)]);
        var turn2 = new ReviewApiTurn("""{"role":"assistant","content":[{"type":"tool_use","id":"tu_2","name":"Grep","input":{"pattern":"x"}}]}""",
            [new ReviewApiToolResult("tu_2", "", true)]);

        var body = ReviewApiHttpModel.AnthropicBody(new ReviewApiRequest(endpoint, "sys", [new("shared", true), new("checks", true), new("rest")],
            ReviewApiTools.Definitions, [turn1, turn2]));

        var messages = body["messages"]!.AsArray();
        messages.Count.ShouldBe(5);
        messages[1]!["content"]![0]!["signature"]!.GetValue<string>().ShouldBe("sig", "thinking blocks are passed back unchanged");
        messages[2]!["content"]![0]!.AsObject().ContainsKey("cache_control").ShouldBeFalse("only the latest results carry the rolling breakpoint");
        messages[4]!["content"]![0]!["cache_control"]!["type"]!.GetValue<string>().ShouldBe("ephemeral");
        messages[4]!["content"]![0]!["is_error"]!.GetValue<bool>().ShouldBeTrue();
        messages[4]!["content"]![0]!["content"]!.GetValue<string>().ShouldBe("(no output)");
        body["tools"]![1]!["input_schema"]!["required"]![0]!.GetValue<string>().ShouldBe("pattern");
        body.ToJsonString().Split("\"cache_control\"").Length.ShouldBe(4, "three breakpoints: shared pack, checks, latest results");
    }

    [Test]
    public async Task Http_completions_record_thinking_tokens_and_the_proxy_cost_and_price_cache_tokens_at_their_own_rates()
    {
        var withHeader = true;
        var handler = new Handler(_ => Task.FromResult(Anthropic("answer", 100, 1_000, 2_000, 400, 150, withHeader ? "0.5" : null)));
        using var http = new HttpClient(handler);
        var settings = new ReviewCompletionSettings();
        settings.Providers["anthropic"] = new()
        {
            Dialect = ReviewCompletionDialects.AnthropicMessages, Model = "claude-haiku-5-5", ApiKey = "k",
            InputPricePerMillionUsd = 1m, OutputPricePerMillionUsd = 5m, CacheReadPricePerMillionUsd = 0.1m, CacheWritePricePerMillionUsd = 1.25m,
        };
        var model = new AnthropicMessagesCompletionModel(http, Options.Create(settings));
        var request = new CompletionRequest("Say hi.", [], "text");

        var proxied = await model.CompleteAsync(request, new CompletionOptions("anthropic"), CancellationToken.None);
        proxied.Usage.ThinkingTokens.ShouldBe(150);
        proxied.Usage.CacheReadTokens.ShouldBe(2_000);
        proxied.Usage.CacheWriteTokens.ShouldBe(1_000);
        proxied.CostUsd.ShouldBe(0.5m, "the proxy's x-litellm-response-cost header");

        withHeader = false;
        var priced = await model.CompleteAsync(request, new CompletionOptions("anthropic"), CancellationToken.None);
        priced.CostUsd.ShouldBe((100 * 1m + 1_000 * 1.25m + 2_000 * 0.1m + 400 * 5m) / 1_000_000m);
        settings.Providers["anthropic"].CacheReadPricePerMillionUsd = null;
        settings.Providers["anthropic"].CacheWritePricePerMillionUsd = null;
        (await model.CompleteAsync(request, new CompletionOptions("anthropic"), CancellationToken.None)).CostUsd
            .ShouldBe((3_100 * 1m + 400 * 5m) / 1_000_000m, "without cache rates every input token is priced at the input rate, as before");
    }

    [Test]
    public void A_variant_runs_the_groups_on_cli_or_api_and_the_comparison_reports_cost_findings_misses_noise_latency_and_reads()
    {
        var api = new ReviewEvalVariantDefinition { ReviewerTransport = " API " };
        api.RunOverrides().ShouldNotBeNull().ReviewerTransport.ShouldBe("api");
        api.ToDefinition().ReviewerTransport.ShouldBe("api");
        ReviewRunOverrides.Read(api.RunOverrides()!.ToJson())!.ReviewerTransport.ShouldBe("api");
        new ReviewEvalVariantDefinition { ReviewerTransport = "cli" }.RunOverrides()!.IsEmpty.ShouldBeFalse();

        ReviewEvalScoredRun Run(int repeat, bool found, int findings, double latency, int reads, decimal cost) => new("lease", repeat,
            new ReviewEvalCaseScore("lease", Guid.NewGuid(), "scored",
                [new ReviewEvalCheck("must find src/Lease.cs \"release\"", found, ""), new ReviewEvalCheck("must not post src/Lease.cs \"style\"", true, "")],
                found ? 1 : 0, Noise: findings - (found ? 1 : 0), cost)
            {
                Findings = findings,
                LatencySeconds = latency,
                Context = new ReviewEvalContextUse(reads, 0, reads, reads, 0, 1_000, 0, 0, 2_000) { ReadsRecorded = reads > 0 },
            });

        var comparison = ReviewEvalComparisons.Build("suite", ["lease"],
        [
            new ReviewEvalComparisonInput("e-cli", "cli", false, null, [Run(1, true, 3, 240, 12, 1.2m), Run(2, true, 2, 200, 10, 1.0m)]),
            new ReviewEvalComparisonInput("e-api", "api", false, null, [Run(1, false, 1, 40, 2, 0.2m), Run(2, true, 2, 60, 0, 0.3m)]),
        ]);

        var (cli, apiColumn) = (comparison.Columns[0], comparison.Columns[1]);
        cli.CostUsd.Mean.ShouldBe(1.1);
        apiColumn.CostUsd.Mean.ShouldBe(0.25);
        cli.Findings.Mean.ShouldBe(2.5);
        apiColumn.Findings.Mean.ShouldBe(1.5);
        cli.MissedMustFinds.Mean.ShouldBe(0);
        apiColumn.MissedMustFinds.Mean.ShouldBe(0.5);
        cli.Noise.Mean.ShouldBe(1.5);
        apiColumn.LatencySeconds.Mean.ShouldBe(50);
        cli.LatencySeconds.Mean.ShouldBe(220);
        cli.Reads.Mean.ShouldBe(11);
        apiColumn.Reads.N.ShouldBe(1, "a repeat without recorded reads is not measured");
        apiColumn.ReadsAvoided.ShouldBe(9);
        var cell = comparison.Cases.Single().Cells[1];
        cell.MissedMustFinds.Mean.ShouldBe(0.5);
        cell.Findings.Max.ShouldBe(2);
        cell.LatencySeconds.Min.ShouldBe(40);
    }

    [Test]
    public async Task The_context_plan_turns_the_tool_loop_on_per_call_only_when_the_pack_is_insufficient()
    {
        var model = new ScriptedModel(_ => Respond(Findings));
        var artifacts = new MemoryArtifacts();
        var root = NewRoot();
        var checkout = new FakeCheckout();
        await using var runner = Runner([model], Settings(), root, artifacts, new ReviewReviewerSettings { PrefixWarmup = "off" }, checkout);
        var lacking = new ReviewPackCoverage(false, "1 of 2 callers or consumers outside the pack (src/Caller.cs summary)") { Outside = ["src/Caller.cs"], OutsideCount = 1 };
        var held = new ReviewPackCoverage(true, "the pack holds the 1 changed production file and the 2 callers or consumers the plan found");
        try
        {
            var location = new ReviewArtifactLocation(RunId, Guid.NewGuid(), 2, DateTime.UtcNow);
            var insufficient = await RunResultAsync(runner, Group("security", "SEED-0001") with { PackCoverage = lacking, ArtifactLocation = location });
            var sufficient = await RunResultAsync(runner, Group("style", "SEED-0002") with { PackCoverage = held });
            var noPlan = await RunResultAsync(runner, Group("perf", "SEED-0003"));
            var forcedOff = await RunResultAsync(runner, Group("docs", "SEED-0004") with { PackCoverage = lacking, ToolLoop = "OFF" });
            var forcedOn = await RunResultAsync(runner, Group("api", "SEED-0005") with { PackCoverage = held, ToolLoop = "on" });

            model.Requests.Select(r => r.Tools.Count > 0).ShouldBe([true, false, false, false, true], "only the insufficient pack and the run's own 'on' get tools");
            model.Requests[0].System.ShouldContain("Read and Grep");
            model.Requests[1].System.ShouldNotContain("Read and Grep");
            insufficient.ToolLoop.ShouldNotBeNull().On.ShouldBeTrue();
            insufficient.ToolLoop!.Mode.ShouldBe("plan, Api:ToolLoop");
            insufficient.ToolLoop.Reason.ShouldContain("src/Caller.cs summary");
            sufficient.ToolLoop!.Describe().ShouldStartWith("single shot (plan, Api:ToolLoop): the context plan put the changed code and its callers and consumers in the pack");
            noPlan.ToolLoop!.On.ShouldBeFalse();
            noPlan.ToolLoop.Reason.ShouldContain("no context plan");
            forcedOff.ToolLoop!.Mode.ShouldBe("off, run");
            forcedOn.ToolLoop!.Mode.ShouldBe("on, run");
            checkout.Calls.Count(c => c.StartsWith("add ", StringComparison.Ordinal)).ShouldBe(2, "a single-shot call needs no checkout");
            artifacts.Parts[(1, "output")].ShouldContain("Tool loop: tool loop (plan, Api:ToolLoop): the context plan says the pack is insufficient");
        }
        finally
        {
            Delete(root);
        }
    }

    [Test]
    public void The_tool_loop_mode_comes_from_the_run_then_tools_then_tool_loop_and_a_bad_mode_is_named()
    {
        var lacking = new ReviewPackCoverage(false, "caller outside");
        var held = new ReviewPackCoverage(true, "all held");
        var api = new ReviewAgentApiSettings { Model = "m" };

        api.ToolLoop.ShouldBe(ReviewApiToolLoops.Plan, "single shot unless the plan says otherwise, by default");
        api.ToolLoopFor(null, null).On.ShouldBeFalse("no plan: single shot, as before");
        api.ToolLoopFor(null, held).On.ShouldBeFalse();
        api.ToolLoopFor(null, lacking).On.ShouldBeTrue();
        api.ToolLoopFor("off", lacking).On.ShouldBeFalse();
        api.ToolLoopFor("bogus", lacking).ShouldBe(new ReviewToolLoopChoice("plan, Api:ToolLoop", true, "the context plan says the pack is insufficient: caller outside"),
            "an unknown run value is ignored");
        new ReviewAgentApiSettings { Tools = true }.ToolLoopFor(null, held).ShouldBe(new ReviewToolLoopChoice("on, Api:Tools", true, "the tool loop runs on every call"));
        new ReviewAgentApiSettings { ToolLoop = "Off" }.ToolLoopFor(null, lacking).On.ShouldBeFalse();
        new ReviewAgentApiSettings { ToolLoop = "always", Model = "m" }.Problems("Review:Agents:Api")
            .ShouldBe(["Review:Agents:Api:ToolLoop 'always' is not 'off', 'plan' or 'on'."]);
        api.Problems("Review:Agents:Api").ShouldBeEmpty();

        var variant = new ReviewEvalVariantDefinition { ReviewerTransport = "api", ReviewerToolLoop = " ON " };
        variant.RunOverrides()!.ReviewerToolLoop.ShouldBe("on");
        variant.ToDefinition().ReviewerToolLoop.ShouldBe("on");
        ReviewRunOverrides.Read(new ReviewEvalVariantDefinition { ReviewerToolLoop = "plan" }.RunOverrides()!.ToJson())!.ReviewerToolLoop.ShouldBe("plan");
    }

    [Test]
    public void The_pack_is_sufficient_only_with_the_changed_code_and_every_caller_held_after_a_full_search()
    {
        ReviewContextPlanEntry Entry(string path, string role, ReviewContextPlanDecision decision, string by = "rule") =>
            new(path, ReviewFileClass.Production, role, decision, "why", 10, by);
        var ledger = new List<ReviewContextPlanEntry>
        {
            Entry("src/Lease.cs", ReviewContextPlanRoles.Changed, ReviewContextPlanDecision.Full),
            Entry("src/Old.cs", ReviewContextPlanRoles.Changed, ReviewContextPlanDecision.Skip, ReviewContextPlanner.RuleDeleted),
            Entry("src/Caller.cs", ReviewContextPlanRoles.Consumer, ReviewContextPlanDecision.Snippet),
            Entry("src/Near.cs", ReviewContextPlanRoles.Related, ReviewContextPlanDecision.Skip),
        };
        var plan = new ReviewContextPlanOutput("rules", 20_000, 900, ledger) { Search = new(ReviewContextPlanSearch.Searched, "searched") };
        var all = new HashSet<string>(StringComparer.Ordinal) { "src/Lease.cs", "src/Caller.cs" };

        var full = ReviewContextPlanCoverage.Of(plan, all);
        full.Sufficient.ShouldBeTrue("a deleted file and a related file need not be held");
        full.Reason.ShouldBe("the pack holds the 1 changed production file and the 1 caller or consumer the plan found");

        var summarised = ReviewContextPlanCoverage.Of(plan with
        {
            PlanLedger = [.. ledger.Take(2), Entry("src/Caller.cs", ReviewContextPlanRoles.Consumer, ReviewContextPlanDecision.Summary), ledger[3]],
        }, all);
        summarised.Sufficient.ShouldBeFalse();
        summarised.Reason.ShouldBe("1 of 1 callers or consumers outside the pack (src/Caller.cs summary)");
        summarised.Outside.ShouldBe(["src/Caller.cs"]);

        var unreadable = ReviewContextPlanCoverage.Of(plan, new HashSet<string>(StringComparer.Ordinal) { "src/Caller.cs" });
        unreadable.Reason.ShouldBe("1 of 1 changed production files outside the pack (src/Lease.cs unreadable)");

        var capped = ReviewContextPlanCoverage.Of(plan with { Search = new(ReviewContextPlanSearch.Capped, "60 related files found, only the first 40 considered") }, all);
        capped.Sufficient.ShouldBeFalse("callers the search never looked at may be outside the pack");
        capped.Reason.ShouldBe("the caller search was cut short: 60 related files found, only the first 40 considered");
        capped.Outside.ShouldBeEmpty();
        ReviewContextPlanCoverage.Of(plan with { Search = null }, all).Sufficient.ShouldBeTrue("a plan stored before the search status is taken as searched");
    }

    [Test]
    public void The_eval_comparison_repeats_the_ab_with_the_reviewer_calls_turns_tool_loop_and_usage_split()
    {
        var tokens = new ReviewEvalNodeTokensRow
        {
            ReviewerCalls = 2, ReviewerUncached = 300, ReviewerCacheWrite = 40_000, ReviewerCacheRead = 9_000, ReviewerOutput = 2_500, ReviewerCost = 0.8m,
        };
        var groups = new List<Antiphon.Server.Application.Review.Execution.ReviewGroupRecord>
        {
            new("security", 3, null, "tier deep", "api", "m", 0.5m, "Succeeded")
            {
                Activity = new(7, 6), ToolLoop = new("plan, Api:ToolLoop", true, "caller outside"),
            },
            new("style", 2, null, "tier deep", "api", "m", 0.3m, "Succeeded") { Activity = new(1, 0), ToolLoop = new("plan, Api:ToolLoop", false, "all held") },
        };
        var usage = ReviewEvalReviewerUsage.From(tokens, groups);
        usage.ShouldBe(new ReviewEvalReviewerUsage(2, 8, 6, 1, 300, 40_000, 9_000, 2_500, 0.8m));

        ReviewEvalScoredRun Run(string @case, int repeat, ReviewEvalReviewerUsage? reviewers) =>
            new(@case, repeat, new ReviewEvalCaseScore(@case, Guid.NewGuid(), "scored", [], 1, 0, 1m) { Reviewers = reviewers });
        var comparison = ReviewEvalComparisons.Build("suite", ["a", "b"],
        [
            new ReviewEvalComparisonInput("e-api", "api plan", false, null, [Run("a", 1, usage), Run("b", 1, usage), Run("a", 2, usage with { Turns = 2 })]),
            new ReviewEvalComparisonInput("e-import", null, true, "old", [Run("a", 1, null)]),
        ]);

        var column = comparison.Columns[0].Reviewers.ShouldNotBeNull();
        column.Calls.Mean.ShouldBe(3, "repeat 1 sums its two cases (4 calls); repeat 2 has one (2)");
        column.Turns.Max.ShouldBe(16);
        column.Turns.Min.ShouldBe(2);
        column.ToolLoopCalls.Max.ShouldBe(2);
        column.CacheWriteTokens.Max.ShouldBe(80_000);
        column.UncachedInputTokens.Min.ShouldBe(300);
        column.OutputTokens.Mean.ShouldBe(3_750);
        column.CostUsd.Max.ShouldBe(1.6);
        comparison.Columns[1].Reviewers.ShouldBeNull("an import measured no reviewer calls");
        comparison.Cases[0].Cells[0].Reviewers!.Turns.Mean.ShouldBe(5);
        comparison.Cases[0].Cells[0].Runs[0].Reviewers.ShouldBe(usage);
    }

    private static async Task<ReviewAgentResult> RunResultAsync(ApiReviewAgentRunner runner, ReviewAgentRequest request)
    {
        var started = await runner.RunAsync(request, CancellationToken.None);
        await runner.Completion(started.Handle!)!.WaitAsync(TimeSpan.FromSeconds(30));
        var done = await runner.RunAsync(request with { Handle = started.Handle }, CancellationToken.None);
        done.Status.ShouldBe(ReviewAgentStatus.Completed);
        return done;
    }

    /// <summary>
    /// GitHub #279 follow-up, point 1: an api reviewer a push supersedes while its second turn is in flight is stopped: the finished
    /// turn keeps what the provider reported, the turn in flight is estimated from the request it sent (its cached prefix read again,
    /// priced at the endpoint's table) and the usage is flagged as an estimate. Its poll never completes and a second stop returns
    /// nothing. A call still waiting for a slot is abandoned: it never reaches the model and spent nothing.
    /// </summary>
    [Test]
    public async Task A_superseded_api_reviewer_keeps_its_finished_turns_and_an_estimate_of_the_turn_in_flight()
    {
        var inFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new HeldModel(inFlight);
        var root = NewRoot();
        var settings = Settings(tools: true);
        settings.Api.MaxParallel = 1;
        await using var runner = Runner([model], settings, root, null, new ReviewReviewerSettings { PrefixWarmup = "off" });
        try
        {
            var request = Group("security", "SEED-0001");
            var started = await runner.RunAsync(request, CancellationToken.None);
            await inFlight.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var waiting = await runner.RunAsync(Group("style", "SEED-0002"), CancellationToken.None);

            (await runner.StopAsync(waiting.Handle!, CancellationToken.None)).ShouldBeNull("waiting for the slot, it spent nothing");
            var usage = (await runner.StopAsync(started.Handle!, CancellationToken.None)).ShouldNotBeNull();

            model.Cancelled.ShouldBeTrue("the stop cancelled the request in flight");
            usage.Turns.ShouldBe(1);
            usage.ToolCalls.ShouldBe(1);
            usage.InputTokens.ShouldBeGreaterThan(1_500, "the finished turn's 500 and the turn in flight, over 1,000 tokens of pack");
            usage.CacheReadTokens.ShouldBe(800, "the finished turn read 400 from the cache; the turn in flight read that prefix again");
            usage.OutputTokens.ShouldBe(50);
            usage.CostSource.ShouldBe(ReviewModelPricing.Estimate);
            usage.CostUsd.ShouldBeGreaterThan(0.05m, "the finished turn's $0.05 and the table price of the estimate");
            (await runner.RunAsync(request with { Handle = started.Handle }, CancellationToken.None)).Status
                .ShouldBe(ReviewAgentStatus.Pending, "a stopped call never completes a poll");
            (await runner.StopAsync(started.Handle!, CancellationToken.None)).ShouldBeNull("each handle is stopped once");
            await WaitUntilAsync(() => runner.Completion(waiting.Handle!)!.IsCompleted);
            model.Requests.ShouldBe(2, "the abandoned call never reached the model");
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>CARD-2316 (D-10): the api runner starts a reserved launch under its reservation once; a repeat launch polls it.</summary>
    [Test]
    public async Task C2316_a_reserved_api_launch_runs_once_under_its_reserved_handle()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new GatedModel(release.Task);
        var root = NewRoot();
        await using var runner = Runner([model], Settings(), root, null, new ReviewReviewerSettings { PrefixWarmup = "off" });
        try
        {
            var request = Group("security", "SEED-0001");
            var reserved = ((IReviewAgentRunner)runner).ReserveHandle(request);
            reserved.ShouldNotBeNull().ShouldStartWith(ApiReviewAgentRunner.HandlePrefix);
            var reservedRequest = request with { ReservedHandle = reserved };

            var started = await runner.RunAsync(reservedRequest, CancellationToken.None);
            (started.Status, started.Handle).ShouldBe((ReviewAgentStatus.Pending, reserved), "the call runs under the handle the walk committed");
            var again = await runner.RunAsync(reservedRequest, CancellationToken.None);
            (again.Status, again.Handle).ShouldBe((ReviewAgentStatus.Pending, reserved), "a second launch under the reservation polls the first");

            release.SetResult();
            await runner.Completion(reserved!)!.WaitAsync(TimeSpan.FromSeconds(30));
            (await runner.RunAsync(reservedRequest, CancellationToken.None)).Text.ShouldBe(Findings);
            model.Requests.ShouldBe(1, "one paid call");
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>CARD-2316 (D-11): stopping a taken api call (its receipt may not have committed) returns its usage, once.</summary>
    [Test]
    public async Task C2316_stopping_a_taken_api_call_returns_its_usage_once()
    {
        var model = new ScriptedModel(_ => Respond(Findings));
        var root = NewRoot();
        await using var runner = Runner([model], Settings(), root, null, new ReviewReviewerSettings { PrefixWarmup = "off" });
        try
        {
            var request = Group("security", "SEED-0001");
            var started = await runner.RunAsync(request, CancellationToken.None);
            var handle = started.Handle.ShouldNotBeNull();
            await runner.Completion(handle)!.WaitAsync(TimeSpan.FromSeconds(30));
            var taken = await runner.RunAsync(request with { Handle = handle }, CancellationToken.None);
            taken.Status.ShouldBe(ReviewAgentStatus.Completed);
            var polled = taken.Usage.ShouldNotBeNull();

            var usage = (await runner.StopAsync(handle, CancellationToken.None)).ShouldNotBeNull("a taken call's receipt may not have committed");
            (usage.InputTokens, usage.OutputTokens, usage.CostUsd).ShouldBe((polled.InputTokens, polled.OutputTokens, polled.CostUsd));
            (await runner.StopAsync(handle, CancellationToken.None)).ShouldBeNull("each handle is stopped once");
            model.Requests.Count.ShouldBe(1);
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>CARD-2316 (D-10): the selected runner reserves through the runner the group's transport picks.</summary>
    [Test]
    public async Task C2316_the_selected_runner_reserves_through_the_runner_its_transport_picks()
    {
        var settings = Settings();
        settings.Transport = "cli";
        settings.GroupTransports["security"] = "api";
        var root = NewRoot();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IReviewApiModel>(new ScriptedModel(_ => Respond(Findings)));
        services.AddSingleton<IReviewCheckout>(new FakeCheckout());
        services.AddSingleton(Options.Create(settings));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Options.Create(new ReviewReviewerSettings { PrefixWarmup = "off" }));
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<ApiReviewAgentRunner>(sp, root));
        services.AddSingleton(_ => new CliReviewAgentRunner(null!, new FakeCheckout(), Options.Create(settings), TimeProvider.System,
            NullLogger<CliReviewAgentRunner>.Instance, root));
        await using var provider = services.BuildServiceProvider();
        try
        {
            IReviewAgentRunner selected = new SelectedReviewAgentRunner(provider, Options.Create(settings));
            selected.ReserveHandle(Group("security", "SEED-0001")).ShouldNotBeNull().ShouldStartWith(ApiReviewAgentRunner.HandlePrefix);
            selected.ReserveHandle(Group("style", "SEED-0002")).ShouldNotBeNull().ShouldStartWith(CliReviewAgentRunner.HandlePrefix);
        }
        finally
        {
            Delete(root);
        }
    }

    /// <summary>A model whose every call waits for <paramref name="gate"/>, then answers the findings; it counts its calls.</summary>
    private sealed class GatedModel(Task gate) : IReviewApiModel
    {
        private int _requests;
        public int Requests => Volatile.Read(ref _requests);

        public bool Serves(string dialect) => true;

        public async Task<ReviewApiResponse> SendAsync(ReviewApiRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref _requests);
            await gate.WaitAsync(TimeSpan.FromSeconds(30), ct);
            return Respond(Findings);
        }
    }

    /// <summary>Answers the first turn with a tool call, then holds the second until it is cancelled.</summary>
    private sealed class HeldModel(TaskCompletionSource inFlight) : IReviewApiModel
    {
        private int _requests;
        public int Requests => Volatile.Read(ref _requests);
        public bool Cancelled { get; private set; }

        public bool Serves(string dialect) => true;

        public async Task<ReviewApiResponse> SendAsync(ReviewApiRequest request, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _requests) == 1)
                return new("Reading.", [new ReviewApiToolCall("g", ApiToolNames.Grep, """{"pattern":"Release"}""")], "tool_use",
                    new DecisionUsage(500, 50) { CacheReadTokens = 400 }, 0.05m, ReviewApiResponse.PriceTableCostSource, "claude-opus-5-5",
                    """{"role":"assistant","content":[]}""");
            inFlight.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                Cancelled = true;
                throw;
            }

            throw new InvalidOperationException("unreachable");
        }
    }

    private static ReviewAgentApiSettings Tiers() => new() { Models = { ["standard"] = "sonnet-api" } };

    private static ReviewAgentSettings Settings(bool tools = false) => new()
    {
        Api =
        {
            Model = "claude-opus-5-5", ApiKey = "sk-test-key-0123456789", BaseUrl = "https://proxy.example", Tools = tools,
            InputPricePerMillionUsd = 4m, OutputPricePerMillionUsd = 20m,
        },
        Repos = [new ReviewAgentRepo { Repo = "acme/widgets", LocalPath = "C:/repos/widgets" }],
    };

    private static ApiReviewAgentRunner Runner(IReadOnlyList<IReviewApiModel> models, ReviewAgentSettings settings, string root,
        IReviewArtifactStore? artifacts, ReviewReviewerSettings reviewers, FakeCheckout? checkout = null,
        TimeProvider? clock = null, ILogger<ApiReviewAgentRunner>? logger = null) =>
        new(models, checkout ?? new FakeCheckout(), Options.Create(settings), clock ?? TimeProvider.System, logger ?? NullLogger<ApiReviewAgentRunner>.Instance, artifacts,
            reviewers: Options.Create(reviewers), workRoot: root);

    private static async Task<(ReviewAgentUsage Usage, string Text)> RunToEndAsync(ApiReviewAgentRunner runner, ReviewAgentRequest request)
    {
        var started = await runner.RunAsync(request, CancellationToken.None);
        started.Status.ShouldBe(ReviewAgentStatus.Pending);
        await runner.Completion(started.Handle!)!.WaitAsync(TimeSpan.FromSeconds(30));
        var done = await runner.RunAsync(request with { Handle = started.Handle }, CancellationToken.None);
        done.Status.ShouldBe(ReviewAgentStatus.Completed);
        return (done.Usage.ShouldNotBeNull(), done.Text!);
    }

    /// <summary>One group of iteration 2: the shared pack section, the group's checks and the reviewer instructions, with their spans.</summary>
    private static ReviewAgentRequest Group(string group, string check)
    {
        var checks = $"## Checks\n### {check}\nLook for {group} problems.\n";
        var pack = SharedPack + checks + Policy;
        return new ReviewAgentRequest(RunId, 2, 1, group, pack, $"{group}-pack-hash-0123", [check], "acme/widgets", 7, new string('b', 40), 1,
            Tier: "deep", PackSpans: [new("diff", 0, SharedPack.Length), new("checks", SharedPack.Length, checks.Length),
                new("policy", SharedPack.Length + checks.Length, Policy.Length)]);
    }

    private static ReviewApiResponse Respond(string text, params ReviewApiToolCall[] calls) =>
        new(text, calls, calls.Length > 0 ? "tool_use" : "end_turn", new DecisionUsage(100, 10), 0.01m, ReviewApiResponse.PriceTableCostSource,
            "claude-opus-5-5", """{"role":"assistant","content":[]}""");

    private static HttpResponseMessage Anthropic(string text, long inputTokens, long cacheWrite, long cacheRead, long output, long thinking = 0,
        string? cost = null)
    {
        var response = Json(JsonSerializer.Serialize(new
        {
            id = "msg_1",
            model = "claude-opus-5-5",
            stop_reason = "end_turn",
            content = new[] { new { type = "text", text } },
            usage = new
            {
                input_tokens = inputTokens, cache_creation_input_tokens = cacheWrite, cache_read_input_tokens = cacheRead, output_tokens = output,
                output_tokens_details = new { thinking_tokens = thinking },
            },
        }));
        if (cost is not null)
            response.Headers.Add("x-litellm-response-cost", cost);
        return response;
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static void WriteCheckout(string directory)
    {
        Directory.CreateDirectory(Path.Combine(directory, "src"));
        Directory.CreateDirectory(Path.Combine(directory, ".git"));
        File.WriteAllText(Path.Combine(directory, "src", "Lease.cs"), "line one\nline two\nline three _lock.Release();\nline four\n");
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        condition().ShouldBeTrue();
    }

    private static string NewRoot() => Path.Combine(Path.GetTempPath(), "antiphon-review-api-tests", Guid.NewGuid().ToString("N"));

    private static void Delete(string root)
    {
        try
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static class ApiToolNames
    {
        public const string Read = ReviewApiTools.ReadTool;
        public const string Grep = ReviewApiTools.GrepTool;
    }

    /// <summary>A model that answers each call from the next script entry (the last one repeats) and keeps every request.</summary>
    private sealed class ScriptedModel(params Func<ReviewApiRequest, ReviewApiResponse>[] script) : IReviewApiModel
    {
        public List<ReviewApiRequest> Requests { get; } = [];

        public bool Serves(string dialect) => true;

        public Task<ReviewApiResponse> SendAsync(ReviewApiRequest request, CancellationToken ct)
        {
            int index;
            lock (Requests)
            {
                index = Requests.Count;
                Requests.Add(request);
            }

            return Task.FromResult(script[Math.Min(index, script.Length - 1)](request));
        }
    }

    private sealed class FakeCheckout : IReviewCheckout
    {
        public List<string> Calls { get; } = [];

        /// <summary>CARD-2842: the folder is refused, such as for a volume mounted in it.</summary>
        public bool Keeps { get; init; }

        public Action? OnAdd { get; init; }

        public Task AddAsync(string repoPath, ReviewCheckoutRemote? remote, int? prNumber, string headSha, string directory, CancellationToken ct)
        {
            OnAdd?.Invoke();
            lock (Calls)
                Calls.Add($"add {repoPath} {directory}");
            WriteCheckout(directory);
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string repoPath, string directory, CancellationToken ct)
        {
            lock (Calls)
                Calls.Add($"remove {repoPath} {directory}");
            if (!Keeps && Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
            return Task.CompletedTask;
        }
    }

    private sealed class MemoryArtifacts : IReviewArtifactStore
    {
        public bool Enabled => true;
        public int MaxBytes => int.MaxValue;
        public System.Collections.Concurrent.ConcurrentDictionary<(int Attempt, string Part), string> Parts { get; } = new();

        public Task WriteAsync(ReviewArtifactLocation location, int attempt, string part, string text, CancellationToken ct)
        {
            Parts[(attempt, part)] = text;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ReviewArtifactPart>> ListAsync(ReviewArtifactLocation location, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReviewArtifactPart>>(Parts.Keys.Select(key => new ReviewArtifactPart(key.Attempt, key.Part)).ToArray());

        public Task DeleteAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct) => throw new NotSupportedException();

        public Task<string?> ReadAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct) =>
            Task.FromResult(Parts.GetValueOrDefault((attempt, part)));
    }

    private sealed record SentRequest(string Uri, IReadOnlyDictionary<string, string> Headers, string Body);

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private readonly List<SentRequest> _sent = [];

        public List<SentRequest> Sent
        {
            get
            {
                lock (_sent)
                    return _sent.ToList();
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            lock (_sent)
                _sent.Add(new SentRequest(request.RequestUri!.ToString(), headers, body));
            return await respond(request);
        }
    }
}
