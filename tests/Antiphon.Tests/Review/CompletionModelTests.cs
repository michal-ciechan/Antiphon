using System.Net;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// The completion providers (design 7.2) over fake handlers and a scripted delegation seam: the
/// OpenAI-compatible chat adapter (LiteLLM), the Anthropic Messages adapter behind it in a chain, the
/// delegate seat, and the default chain built from the configured keys. No network, no agents.
/// </summary>
[Category("Unit")]
public class CompletionModelTests
{
    private static readonly CompletionRequest Request = new("Say whether each finding holds.",
        [new CompletionInput("findings", "C1 [Major] src/Lease.cs:13\n```inner fence```"), new CompletionInput("diff", "+ finally { _lock.Release(); }", "the change")],
        "decision-response/1.0");

    private const string Answer = "@abf 1 decision-response/1.0\n=== response verify-1\n=== answer holds_c1\nvalue: 0.9\nconfidence: 0.8\n=== end\n";

    [Test]
    [Arguments(ReviewCompletionDialects.OpenAiChat, "/v1/chat/completions")]
    [Arguments(ReviewCompletionDialects.AnthropicMessages, "/v1/messages")]
    public async Task Http_decisions_send_the_typed_prompt_and_parse_the_cli_answer_contract(string dialect, string path)
    {
        const string answer = """{"answers":[{"name":"risk","value":"Hard","p":0.8}]}""";
        var handler = new Handler(_ => Json(HttpStatusCode.OK, dialect == ReviewCompletionDialects.OpenAiChat
            ? JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = answer }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 12, completion_tokens = 8 },
            })
            : JsonSerializer.Serialize(new
            {
                content = new[] { new { type = "text", text = answer } },
                usage = new { input_tokens = 12, output_tokens = 8 },
            })));
        var settings = new ReviewDecisionSettings();
        settings.Providers["chat"] = new() { Dialect = dialect, BaseUrl = "https://llm.example", ApiKey = "test-key", Model = "test-model" };
        using var http = new HttpClient(handler);
        var model = new ChatDecisionModel(http, Options.Create(settings));
        var request = new DecisionRequest("A deployment change",
            [new("risk", DecisionQuestionKind.Score, "How hard to undo?", [new("Easy"), new("Hard", "A grown volume")])]);

        var result = await model.DecideAsync(request, new DecisionOptions("chat"), CancellationToken.None);

        model.Serves(dialect).ShouldBeTrue();
        var sent = handler.Sent.ShouldHaveSingleItem();
        sent.Uri.ShouldBe("https://llm.example" + path);
        sent.Body.ShouldContain("A grown volume");
        sent.Body.ShouldContain("A deployment change");
        result.Answers["risk"].Value.ShouldBe("Hard");
        result.Answers["risk"].Confidence.ShouldBe(0.8);
        result.Usage.ShouldBe(new DecisionUsage(12, 8));
    }

    [Test]
    [Arguments(true, -2.0, 0.36787944117144233)]
    [Arguments(true, -9999.0, 0.8)]
    [Arguments(false, -2.0, 0.8)]
    public async Task OpenAi_decision_token_confidence_is_opt_in_and_leaves_the_answer_probability_intact(
        bool enabled, double logprob, double expected)
    {
        const string answer = """{"answers":[{"name":"risk","value":"yes","p":0.8}]}""";
        var handler = new Handler(_ => Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    message = new { content = answer },
                    logprobs = new { content = new[] { new { logprob = 0.0 }, new { logprob } } },
                },
            },
        })));
        var settings = new ReviewDecisionSettings();
        settings.Providers["chat"] = new()
        {
            Dialect = ReviewCompletionDialects.OpenAiChat, BaseUrl = "https://llm.example", ApiKey = "test-key",
            Model = "test-model", UseTokenLogprobs = enabled,
        };
        using var http = new HttpClient(handler);
        var request = new DecisionRequest("state", [DecisionQuestion.Noul("risk", "Risk?")]);

        var result = await new ChatDecisionModel(http, Options.Create(settings))
            .DecideAsync(request, new DecisionOptions("chat"), CancellationToken.None);

        using var body = JsonDocument.Parse(handler.Sent.ShouldHaveSingleItem().Body);
        body.RootElement.TryGetProperty("logprobs", out var sent).ShouldBe(enabled);
        if (enabled)
            sent.GetBoolean().ShouldBeTrue();
        result.Answers["risk"].Confidence.GetValueOrDefault().ShouldBe(expected, tolerance: 1e-10);
        result.Answers["risk"].Probabilities!["yes"].ShouldBe(0.8);
    }

    [Test]
    public async Task The_chat_adapter_posts_system_and_user_messages_to_the_proxy_and_reads_the_answer_usage_and_cost()
    {
        var handler = new Handler(_ =>
        {
            var ok = Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
            {
                model = "openai/gpt-5.6-luna-2026-10",
                choices = new[] { new { message = new { role = "assistant", content = Answer }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 1200, completion_tokens = 80 },
            }));
            ok.Headers.Add(OpenAiChatCompletionModel.CostHeader, "0.00042");
            return ok;
        });
        var model = new OpenAiChatCompletionModel(new HttpClient(handler), Settings(s => s.Providers["litellm-chat"] = LiteLlm()));

        var result = await model.CompleteAsync(Request, new CompletionOptions("litellm-chat"), CancellationToken.None);

        var sent = handler.Sent.ShouldHaveSingleItem();
        sent.Uri.ShouldBe("https://llm.example/v1/chat/completions");
        sent.Headers["Authorization"].ShouldBe("Bearer sk-jev");
        using var body = JsonDocument.Parse(sent.Body);
        body.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)
            .ShouldBe(["messages", "model"]);
        body.RootElement.GetProperty("model").GetString().ShouldBe("luna");
        var messages = body.RootElement.GetProperty("messages");
        messages[0].GetProperty("role").GetString().ShouldBe("system");
        messages[0].GetProperty("content").GetString().ShouldBe(Request.Instructions);
        var user = messages[1].GetProperty("content").GetString()!;
        user.ShouldContain("## findings\n````\nC1 [Major]", Case.Sensitive, "a fence longer than the input's own backtick run");
        user.ShouldContain("## diff (the change)");
        user.ShouldContain("decision-response/1.0 document");

        result.Text.ShouldBe(Answer);
        result.Usage.ShouldBe(new DecisionUsage(1200, 80));
        result.CostUsd.ShouldBe(0.00042m);
        result.CostBasis.ShouldBe("actual");
        result.ServedBy.ShouldBe(new DecisionServedBy("litellm-chat", "Http", "openai/gpt-5.6-luna-2026-10"));
    }

    [Test]
    [Arguments(401, DecisionFailureKind.Rejected)]
    [Arguments(400, DecisionFailureKind.Rejected)]
    [Arguments(429, DecisionFailureKind.RateLimited)]
    [Arguments(503, DecisionFailureKind.Unavailable)]
    [Arguments(504, DecisionFailureKind.Timeout)]
    public async Task A_chat_error_maps_to_the_failure_kind_that_decides_fallback(int status, DecisionFailureKind kind)
    {
        var handler = new Handler(_ => Json((HttpStatusCode)status, """{ "error": { "message": "proxy says no", "type": "x" } }"""));
        var model = new OpenAiChatCompletionModel(new HttpClient(handler), Settings(s => s.Providers["litellm-chat"] = LiteLlm()));

        var failure = await Should.ThrowAsync<CompletionProviderException>(() => model.CompleteAsync(Request, new CompletionOptions("litellm-chat"), CancellationToken.None));

        failure.Kind.ShouldBe(kind);
        failure.StatusCode.ShouldBe(status);
        failure.Message.ShouldContain("proxy says no");
        failure.Message.ShouldNotContain("sk-jev");
    }

    [Test]
    public async Task A_rate_limited_proxy_falls_back_to_the_anthropic_messages_api_in_the_chain()
    {
        var handler = new Handler(r => r.RequestUri!.Host == "llm.example"
            ? Json(HttpStatusCode.TooManyRequests, """{ "error": { "message": "slow down test-echo-credential" } }""")
            : Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
            {
                model = "claude-haiku-5-5",
                stop_reason = "end_turn",
                content = new object[] { new { type = "thinking", thinking = "" }, new { type = "text", text = Answer } },
                usage = new { input_tokens = 900, cache_read_input_tokens = 100, output_tokens = 60 },
            })));
        var settings = Settings(s =>
        {
            s.Providers["litellm-chat"] = LiteLlm();
            s.Providers["litellm-chat"].ApiKey = "test-echo-credential";
            s.Providers["anthropic"] = new ReviewCompletionProvider
            {
                Dialect = ReviewCompletionDialects.AnthropicMessages, Model = "claude-haiku-5-5", ApiKey = "sk-ant-test",
                InputPricePerMillionUsd = 0.10m, OutputPricePerMillionUsd = 0.50m, Effort = "low",
            };
            s.Chains["completions-cheap"] = [new() { Provider = "litellm-chat" }, new() { Provider = "anthropic" }];
        });
        var http = new HttpClient(handler);
        var chain = new CompletionChain([new OpenAiChatCompletionModel(http, settings), new AnthropicMessagesCompletionModel(http, settings)],
            settings, NullLogger<CompletionChain>.Instance);

        var artifacts = new MemoryArtifacts();
        using var capture = ReviewModelCallArtifacts.Enter(artifacts, default);

        var result = await chain.CompleteAsync("completions-cheap", Request, CancellationToken.None);

        result.Text.ShouldBe(Answer);
        result.Calls.Select(c => (c.Provider, c.Outcome)).ShouldBe([("litellm-chat", nameof(DecisionFailureKind.RateLimited)), ("anthropic", "ok")]);
        result.ServedBy.ShouldBe(new DecisionServedBy("anthropic", "Http", "claude-haiku-5-5"));
        result.CostUsd.ShouldBe((1000 * 0.10m + 60 * 0.50m) / 1_000_000m);
        artifacts.Parts.Keys.OrderBy(key => key.Attempt).ThenBy(key => key.Part).ShouldBe(
            [(1, "input"), (1, "input-spans"), (1, "output"), (2, "input"), (2, "input-spans"), (2, "output")]);
        artifacts.Parts[(1, "input")].ShouldBe(handler.Sent.First().Body);
        artifacts.Parts[(1, "output")].ShouldContain("slow down ***");
        artifacts.Parts[(1, "output")].ShouldNotContain("test-echo-credential");
        artifacts.Parts[(2, "input")].ShouldBe(handler.Sent.Last().Body);
        artifacts.Parts[(2, "output")].ShouldContain("\"model\":\"claude-haiku-5-5\"");
        ReviewModelCallCapture.Current.ShouldBeNull();

        var sent = handler.Sent.Last();
        sent.Uri.ShouldBe("https://api.anthropic.com/v1/messages");
        sent.Headers["x-api-key"].ShouldBe("sk-ant-test");
        sent.Headers["anthropic-version"].ShouldBe(AnthropicMessagesCompletionModel.DefaultApiVersion);
        using var body = JsonDocument.Parse(sent.Body);
        body.RootElement.GetProperty("system").GetString().ShouldBe(Request.Instructions);
        body.RootElement.GetProperty("max_tokens").GetInt32().ShouldBe(AnthropicMessagesCompletionModel.DefaultMaxTokens);
        body.RootElement.GetProperty("output_config").GetProperty("effort").GetString().ShouldBe("low");
        body.RootElement.TryGetProperty("temperature", out _).ShouldBeFalse();
    }

    [Test]
    public async Task Verifier_retains_wire_provenance_and_excludes_pr_text_and_response_echoes()
    {
        const string privateText = "PR body: \"private\" \u2603\r\nsecond line";
        const string diff = "+ unchanged evidence";
        var request = new CompletionRequest("Grade this finding.",
            [new("pr-description", privateText) { ArtifactSource = "pr-description" },
                new("diff", diff) { ArtifactSource = "diff" }], "text") { HasArtifactSources = true };
        var handler = new Handler(_ => Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { content = privateText }, finish_reason = "stop" } },
        })));
        var settings = Settings(s =>
        {
            s.Providers["litellm-chat"] = LiteLlm();
            s.Chains["verify"] = [new() { Provider = "litellm-chat" }];
        });
        using var http = new HttpClient(handler);
        var chain = new CompletionChain([new OpenAiChatCompletionModel(http, settings)], settings, NullLogger<CompletionChain>.Instance);
        var artifacts = new MemoryArtifacts();
        var captures = new List<JsonElement>();
        using var scope = ReviewModelCallArtifacts.Enter(artifacts, default, exclude: true,
            record: (_, data) => { captures.Add(JsonSerializer.SerializeToElement(data)); return Task.CompletedTask; });

        (await chain.CompleteAsync("verify", request, CancellationToken.None)).Text.ShouldBe(privateText);
        using var sent = JsonDocument.Parse(handler.Sent.Single().Body);
        sent.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!.ShouldContain(privateText);
        var input = artifacts.Parts[(1, "input")];
        using var retained = JsonDocument.Parse(input);
        retained.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!.ShouldContain(diff);
        input.ShouldNotContain("second line");
        using var map = JsonDocument.Parse(artifacts.Parts[(1, ReviewArtifactParts.PromptSpans)]);
        var span = map.RootElement.GetProperty("spans").EnumerateArray()
            .Single(part => part.GetProperty("source").GetString() == "pr-description");
        input.Substring(span.GetProperty("start").GetInt32(), span.GetProperty("length").GetInt32())
            .ShouldBe("[excluded from retention]");
        artifacts.Parts.ContainsKey((1, "output")).ShouldBeFalse();
        artifacts.Parts[(1, ReviewArtifactParts.OutputMetadata)].ShouldNotContain("second line");

        var capture = captures.ShouldHaveSingleItem();
        capture.GetProperty("excludedPullRequestText").GetBoolean().ShouldBeTrue();
        capture.GetRawText().ShouldNotContain("second line");
        var references = capture.GetProperty("artifacts").EnumerateArray().ToArray();
        references.Select(reference => reference.GetProperty("part").GetString())
            .ShouldBe(["input", ReviewArtifactParts.OutputMetadata]);
        foreach (var reference in references)
        {
            var part = reference.GetProperty("part").GetString()!;
            reference.GetProperty("sha256").GetString().ShouldBe(ReviewPromptArtifacts.Digest(artifacts.Parts[(1, part)]));
            reference.GetProperty("id").GetString()!.ShouldEndWith($"/1/{part}");
            var routePart = part == ReviewArtifactParts.OutputMetadata ? "output" : part;
            reference.GetProperty("url").GetString()!.ShouldEndWith($"/artifacts/{routePart}?attempt=1");
        }

        var delegated = DelegationCompletionModel.Goal(request, "fake");
        var delegatedSpan = ReviewModelCallArtifacts.SourceSpans(delegated, request, "completion").Single(p => p.Source == "pr-description");
        delegated.Substring(delegatedSpan.Start, delegatedSpan.Length).ShouldBe(privateText.ReplaceLineEndings("\n"));
    }

    [Test]
    public async Task Cli_transcripts_track_partial_timeout_and_success_snapshots_by_attempt()
    {
        var artifacts = new MemoryArtifacts();
        var firstSession = Guid.NewGuid();
        var secondSession = Guid.NewGuid();
        var settings = Settings(s =>
        {
            s.Providers["primary"] = new() { Dialect = ReviewCompletionDialects.ClaudeCli, Model = "primary" };
            s.Providers["fallback"] = new() { Dialect = ReviewCompletionDialects.ClaudeCli, Model = "fallback" };
            s.Chains["completions-cheap"] =
                [new() { Provider = "primary", Transport = "OneShot" }, new() { Provider = "fallback", Transport = "OneShot" }];
        });
        var cli = new StreamingCli(async request =>
        {
            var primary = request.Model == "primary";
            var attempt = primary ? 1 : 2;
            var line = JsonSerializer.Serialize(new
            {
                type = "system", session_id = primary ? firstSession : secondSession, token = "synthetic-credential",
            });
            await request.CaptureEventLineAsync!(line);
            using var partial = Snapshot(attempt);
            partial.RootElement.GetProperty("status").GetString().ShouldBe("partial");
            request.CaptureOutput?.Invoke(new ClaudeCliRawOutput(primary ? 1 : 0, line, ""));
            if (primary)
                throw new ClaudeCliException("Timed out.", ClaudeCliFailureKind.Timeout);
            await request.CaptureEventLineAsync!("""{"type":"result","result":"done"}""");
            return new ClaudeCliResult(Answer, request.Model, 0, 0, 0);
        });
        var chain = new CompletionChain([new ClaudeCliCompletionModel(cli, settings)], settings, NullLogger<CompletionChain>.Instance);
        using var capture = ReviewModelCallArtifacts.Enter(artifacts, default);

        (await chain.CompleteAsync("completions-cheap", Request, CancellationToken.None)).Text.ShouldBe(Answer);

        using var timedOut = Snapshot(1);
        timedOut.RootElement.GetProperty("status").GetString().ShouldBe("timed_out");
        timedOut.RootElement.GetProperty("sessionId").GetGuid().ShouldBe(firstSession);
        using var completed = Snapshot(2);
        completed.RootElement.GetProperty("status").GetString().ShouldBe("completed");
        completed.RootElement.GetProperty("sessionId").GetGuid().ShouldBe(secondSession);
        completed.RootElement.GetProperty("eventOffset").GetInt64().ShouldBe(2);
        artifacts.Parts[(1, "transcript")].ShouldNotContain("synthetic-credential");
        artifacts.Parts[(1, "output")].ShouldNotContain("synthetic-credential");
        artifacts.Parts[(2, "output")].ShouldContain("See transcript artifact.");

        JsonDocument Snapshot(int attempt) => JsonDocument.Parse(artifacts.Parts[(attempt, "transcript")].Split('\n')[0]);
    }

    [Test]
    public async Task A_paid_malformed_completion_is_accounted_for_before_falling_back_to_a_valid_response()
    {
        const string valid = """{"summary":"The change narrows the retry."}""";
        var chain = TwoProviderChain(options => options.ProviderId == "primary"
            ? new CompletionResult("not a JSON object", new DecisionUsage(1200, 80), 0.0042m, "actual",
                new DecisionServedBy("primary", "Http", "primary-resolved"))
            : new CompletionResult(valid, new DecisionUsage(900, 60), 0.003m, "api-equivalent",
                new DecisionServedBy("fallback", "Http", "fallback-resolved")));

        var result = await chain.CompleteAsync("completions-cheap", Request with { Expect = "text" },
            text => text == valid, CancellationToken.None);

        result.Text.ShouldBe(valid);
        result.ServedBy.ShouldBe(new DecisionServedBy("fallback", "Http", "fallback-resolved"));
        result.Calls.Select(c => (c.Entry, c.Provider, c.ResolvedModel, c.Outcome, c.InputTokens, c.OutputTokens, c.CostUsd, c.CostBasis))
            .ShouldBe([
                (0, "primary", "primary-resolved", nameof(DecisionFailureKind.SchemaFailure), 1200L, 80L, 0.0042m, "actual"),
                (1, "fallback", "fallback-resolved", "ok", 900L, 60L, 0.003m, "api-equivalent"),
            ]);
        result.Calls[0].Latency.ShouldBeGreaterThan(TimeSpan.Zero);
        result.CostUsd.ShouldBe(0.0072m);
        result.Calls.Select(c => c.StartedAt).ShouldBe([Clock.GetUtcNow().UtcDateTime, Clock.GetUtcNow().UtcDateTime],
            "GitHub #128: each call records its start from the chain's clock");
    }

    [Test]
    public async Task Exhausted_response_validation_keeps_every_paid_attempt_in_the_failure_ledger()
    {
        const string malformed = "unstructured model response";
        var chain = TwoProviderChain(options => new CompletionResult(malformed, new DecisionUsage(24, 8), 0.002m, "actual",
            new DecisionServedBy(options.ProviderId, "Http", "resolved")));

        var failure = await Should.ThrowAsync<DecisionChainException>(() =>
            chain.CompleteAsync("completions-cheap", Request with { Expect = "text" }, _ => false, CancellationToken.None));

        failure.Calls.Select(c => (c.Provider, c.Outcome, c.CostUsd)).ShouldBe([
            ("primary", nameof(DecisionFailureKind.SchemaFailure), 0.002m),
            ("fallback", nameof(DecisionFailureKind.SchemaFailure), 0.002m),
        ]);
        failure.Message.ShouldNotContain(malformed);
    }

    [Test]
    public async Task A_rejected_provider_request_stops_the_chain_before_validation_or_fallback()
    {
        var attempts = new List<string>();
        var chain = TwoProviderChain(options =>
        {
            attempts.Add(options.ProviderId);
            throw new CompletionProviderException(DecisionFailureKind.Rejected, "request rejected", 400);
        });

        var validated = false;
        var failure = await Should.ThrowAsync<DecisionChainException>(() =>
            chain.CompleteAsync("completions-cheap", Request, _ => validated = true, CancellationToken.None));

        validated.ShouldBeFalse();
        attempts.ShouldBe(["primary"]);
        failure.Kind.ShouldBe(DecisionFailureKind.Rejected);
        var call = failure.Calls.ShouldHaveSingleItem();
        (call.Provider, call.Outcome, call.CostUsd).ShouldBe(("primary", nameof(DecisionFailureKind.Rejected), 0m));
    }

    [Test]
    public async Task The_default_chain_holds_only_the_http_providers_whose_url_key_and_model_are_set()
    {
        var none = new ReviewCompletionSettings();
        none.ApplyDefaultProviders();
        none.ApplyDefaultChain();
        none.Chains.ShouldBeEmpty("no key: verify is skipped, nothing is spent");
        none.Providers.Keys.Order().ShouldBe(["anthropic", "haiku-delegate", "litellm-chat", "luna-delegate"]);
        none.Providers["litellm-chat"].ApiKeyConfigKey.ShouldBe("Review:Secrets:JevApiKey", "the same proxy key as Jev");

        var proxy = new ReviewCompletionSettings();
        proxy.Providers["litellm-chat"] = new ReviewCompletionProvider { BaseUrl = "https://llm.example", Model = "luna" };
        proxy.ApplyDefaultProviders();
        proxy.Providers["litellm-chat"].Dialect.ShouldBe(ReviewCompletionDialects.OpenAiChat, "configuration only set the URL and model");
        proxy.Providers["litellm-chat"].ApiKey = "sk-jev";
        proxy.ApplyDefaultChain();
        proxy.Chains[ReviewCompletionSettings.DefaultChain].Select(e => e.Provider).ShouldBe(["litellm-chat"]);
        await Task.CompletedTask;
    }

    [Test]
    [Arguments("", "stop")]
    [Arguments("truncated", "length")]
    public async Task Billed_chat_schema_failure_keeps_usage_and_cost_in_the_fallback_chain(string text, string finish)
    {
        using var http = new HttpClient(new Handler(_ =>
        {
            var response = Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
            {
                model = "billed-model",
                choices = new[] { new { message = new { content = text }, finish_reason = finish } },
                usage = new { prompt_tokens = 1200, completion_tokens = 80 },
            }));
            response.Headers.Add(OpenAiChatCompletionModel.CostHeader, "0.0042");
            return response;
        }));
        var settings = Settings(s =>
        {
            s.Providers["primary"] = LiteLlm();
            s.Providers["fallback"] = new() { Dialect = ReviewCompletionDialects.Delegation };
            s.Chains["billed"] = [new() { Provider = "primary" }, new() { Provider = "fallback", Transport = "Seat" }];
        });
        var chain = new CompletionChain([new OpenAiChatCompletionModel(http, settings)], settings, NullLogger<CompletionChain>.Instance);

        var ex = await Should.ThrowAsync<DecisionChainException>(() => chain.CompleteAsync("billed", Request, CancellationToken.None));

        ex.Calls.Sum(call => call.CostUsd).ShouldBe(0.0042m);
        var paid = ex.Calls[0];
        (paid.Outcome, paid.InputTokens, paid.OutputTokens, paid.CostBasis, paid.ResolvedModel)
            .ShouldBe(("SchemaFailure", 1200L, 80L, "actual", "billed-model"));
        ex.Calls[1].Provider.ShouldBe("fallback");
    }

    [Test]
    [Arguments("[]", 0, 0)]
    [Arguments("42", 0, 0)]
    [Arguments("{}", 0, 0)]
    [Arguments("""{"model":"billed-scorer","usage":{"prompt_tokens":12,"completion_tokens":8}}""", 12, 8)]
    [Arguments("""{"model":"billed-scorer","choices":[{"message":{"content":"{}"}}],"usage":{"prompt_tokens":12,"completion_tokens":8}}""", 12, 8)]
    [Arguments(null, 0, 0)]
    public async Task Scorer_http_failure_preserves_reported_billing_once_through_fallback(
        string? responseBody, int inputTokens, int outputTokens)
    {
        const string answer = """{"answers":[{"name":"risk","value":"yes","p":0.8}]}""";
        var handler = new Handler(request =>
        {
            if (request.RequestUri!.Host == "fallback.example")
            {
                var fallback = Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
                {
                    choices = new[] { new { message = new { content = answer } } },
                }));
                fallback.Headers.Add(OpenAiChatCompletionModel.CostHeader, "0.001");
                return fallback;
            }

            if (responseBody is null)
                throw new HttpRequestException("No HTTP response");
            var response = Json(HttpStatusCode.OK, responseBody);
            response.Headers.Add(OpenAiChatCompletionModel.CostHeader, "0.0042");
            return response;
        });
        using var http = new HttpClient(handler);
        var settings = new ReviewDecisionSettings();
        foreach (var provider in new[] { "primary", "fallback" })
            settings.Providers[provider] = new()
            {
                Dialect = ReviewCompletionDialects.OpenAiChat, BaseUrl = $"https://{provider}.example",
                ApiKey = "test-key", Model = "test-model",
            };
        settings.Chains["score"] = [new() { Provider = "primary" }, new() { Provider = "fallback" }];
        var options = Options.Create(settings);
        var chain = new DecisionChain([new ChatDecisionModel(http, options)], options, TimeProvider.System,
            NullLogger<DecisionChain>.Instance);
        var request = new DecisionRequest("state", [DecisionQuestion.Noul("risk", "Risk?")]);

        var result = await chain.DecideAsync("score", request, CancellationToken.None);

        var primaryCost = responseBody is null ? 0m : 0.0042m;
        result.CostUsd.ShouldBe(primaryCost + 0.001m, "the scorer records each response's reported cost once");
        result.Calls.Select(call => (call.Provider, call.Outcome, call.InputTokens, call.OutputTokens, call.CostUsd))
            .ShouldBe([
                ("primary", responseBody is null ? "unavailable" : "schema-failure", (long)inputTokens, (long)outputTokens, primaryCost),
                ("fallback", "ok", 0L, 0L, 0.001m),
            ]);
        if (inputTokens > 0)
            result.Calls[0].ResolvedModel.ShouldBe("billed-scorer");
        result.Answers["risk"].ServedBy!.Provider.ShouldBe("fallback");
    }

    [Test]
    public async Task A_delegate_seat_answers_in_a_read_only_low_task_and_is_cancelled_at_its_deadline()
    {
        var gateway = new ReviewDelegationRunnerApiTests.ScriptedTaskGateway();
        var settings = Settings(s => s.ApplyDefaultProviders());
        var seat = new DelegationCompletionModel(gateway, settings, NullLogger<DelegationCompletionModel>.Instance, TimeSpan.FromMilliseconds(20));

        var answering = seat.CompleteAsync(Request, new CompletionOptions("haiku-delegate", null, TimeSpan.FromSeconds(30)), CancellationToken.None);
        var (create, projectId, directory, taskId) = await WaitForAsync(gateway);
        create.Kind.ShouldBe(AgentTaskKind.Worker);
        create.Role.ShouldBe(AgentTaskRole.Custom);
        create.Workspace.ShouldBe(WorkspaceMode.ReadOnly);
        create.AgentKind.ShouldBe(AgentKind.ClaudeCode);
        create.ModelLevel.ShouldBe(AgentModelLevel.Low);
        create.RunnerId.ShouldBe("local");
        create.CommitOnSettle.ShouldBe("Never");
        create.WorkingDirectory.ShouldBe(directory);
        projectId.ShouldBeNull();
        create.Goal.ShouldContain("# Instructions\n" + Request.Instructions);
        create.Goal.ShouldContain("## diff (the change)");
        gateway.Finish(taskId, AgentTaskStatus.Succeeded, "Here it is.\n" + Answer);

        var result = await answering;
        result.Text.ShouldContain(Answer);
        result.CostBasis.ShouldBe("api-equivalent");
        result.CostUsd.ShouldBe(0.37m);
        result.ServedBy.Transport.ShouldBe("Seat");

        gateway.Reset();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        Exception? stopped = null;
        try
        {
            await seat.CompleteAsync(Request, new CompletionOptions("haiku-delegate", null, TimeSpan.FromSeconds(1)), deadline.Token);
        }
        catch (Exception ex)
        {
            stopped = ex;
        }

        stopped.ShouldBeAssignableTo<OperationCanceledException>("the chain turns the budget's cancellation into a timeout");
        var (_, _, _, slowId) = gateway.Created.ShouldHaveSingleItem();
        gateway.Cancelled.ShouldHaveSingleItem().Id.ShouldBe(slowId);
    }

    private static async Task<(CreateAgentTaskRequest Request, Guid? ProjectId, string CallerDirectory, Guid Id)> WaitForAsync(
        ReviewDelegationRunnerApiTests.ScriptedTaskGateway gateway)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (gateway.Created.IsEmpty)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The seat created no task.");
            await Task.Delay(10);
        }

        return gateway.Created.ShouldHaveSingleItem();
    }

    private static ReviewCompletionProvider LiteLlm() => new()
    {
        Dialect = ReviewCompletionDialects.OpenAiChat, BaseUrl = "https://llm.example/", Model = "luna", ApiKey = "sk-jev",
    };

    private sealed class MemoryArtifacts : IReviewArtifactStore
    {
        public bool Enabled => true;
        public int MaxBytes => int.MaxValue;
        public Dictionary<(int Attempt, string Part), string> Parts { get; } = [];

        public Task WriteAsync(ReviewArtifactLocation location, int attempt, string part, string text, CancellationToken ct)
        {
            Parts[(attempt, part)] = text;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ReviewArtifactPart>> ListAsync(ReviewArtifactLocation location, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReviewArtifactPart>>(Parts.Keys.Select(key => new ReviewArtifactPart(key.Attempt, key.Part)).ToArray());
        public Task DeleteAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<string?> ReadAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct) =>
            Task.FromResult(Parts.GetValueOrDefault((attempt, part)));
    }

    private sealed class StreamingCli(Func<ClaudeCliRequest, Task<ClaudeCliResult>> run) : IClaudeCli
    {
        public Task<ClaudeCliResult> RunAsync(ClaudeCliRequest request, CancellationToken ct) => run(request);
    }

    private static CompletionChain TwoProviderChain(Func<CompletionOptions, CompletionResult> complete)
    {
        var settings = Settings(s =>
        {
            s.Providers["primary"] = new() { Dialect = ReviewCompletionDialects.OpenAiChat };
            s.Providers["fallback"] = new() { Dialect = ReviewCompletionDialects.OpenAiChat };
            s.Chains["completions-cheap"] = [new() { Provider = "primary" }, new() { Provider = "fallback" }];
        });
        return new CompletionChain([new ScriptedCompletionModel(complete)], settings, NullLogger<CompletionChain>.Instance, time: Clock);
    }

    private static readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider Clock = new(new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero));

    private sealed class ScriptedCompletionModel(Func<CompletionOptions, CompletionResult> complete) : ICompletionModel
    {
        public bool Serves(string dialect) => dialect == ReviewCompletionDialects.OpenAiChat;

        public Task<CompletionResult> CompleteAsync(CompletionRequest request, CompletionOptions options, CancellationToken ct) =>
            Task.FromResult(complete(options));
    }

    private static IOptions<ReviewCompletionSettings> Settings(Action<ReviewCompletionSettings> configure)
    {
        var settings = new ReviewCompletionSettings();
        configure(settings);
        return Options.Create(settings);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed record SentRequest(string Uri, IReadOnlyDictionary<string, string> Headers, string Body);

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<SentRequest> Sent { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            Sent.Add(new SentRequest(request.RequestUri!.ToString(), headers, await request.Content!.ReadAsStringAsync(cancellationToken)));
            return respond(request);
        }
    }
}
