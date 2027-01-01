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
    [Arguments(true, -1.0, 0.36787944117144233)]
    [Arguments(true, -9999.0, 0.8)]
    [Arguments(false, -2.0, 0.8)]
    public async Task OpenAi_decision_token_confidence_is_opt_in_and_leaves_the_answer_probability_intact(
        bool enabled, double logprob, double expected)
    {
        // GitHub #388 follow-up: the cap is the probability of the answer's own value tokens ("yes" here), not of the whole response.
        string[] tokens = ["{\"answers\":[{\"name\":\"risk\",\"value\":\"", "yes", "\",\"p\":0.8}]}"];
        var handler = new Handler(_ => Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    message = new { content = string.Concat(tokens) },
                    logprobs = new { content = new[] { new { token = tokens[0], logprob = -0.5 }, new { token = tokens[1], logprob }, new { token = tokens[2], logprob = -0.5 } } },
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

    /// <summary>
    /// GitHub #388 follow-up: in a batched request each answer is capped by its own value tokens (one cap for the whole response gave every
    /// answer of a 10-reply batch the same figure), and a provider's ReasoningEffort is sent as reasoning_effort or output_config.effort.
    /// </summary>
    [Test]
    public async Task C388_each_batched_answer_is_capped_by_its_own_value_tokens_and_the_reasoning_effort_is_sent()
    {
        string[] tokens =
        [
            "{\"answers\":[{\"name\":\"intent_0\",\"value\":\"", "fix", "ed", "\",\"p\":0.95},{\"name\":\"intent_1\",\"value\":\"",
            "dispute", "\",\"p\":0.9}]}",
        ];
        double[] logprobs = [-0.3, -0.05, -0.05, -0.3, -1.2, -0.3];
        var handler = new Handler(_ => Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    message = new { content = string.Concat(tokens) },
                    finish_reason = "stop",
                    logprobs = new { content = tokens.Select((token, i) => new { token, logprob = logprobs[i] }).ToArray() },
                },
            },
            usage = new { prompt_tokens = 10, completion_tokens = 6 },
        })));
        var settings = new ReviewDecisionSettings();
        settings.Providers["chat"] = new()
        {
            Dialect = ReviewCompletionDialects.OpenAiChat, BaseUrl = "https://llm.example", ApiKey = "test-key", Model = "deepseek-v4.1-flash",
            UseTokenLogprobs = true, ReasoningEffort = " Low ",
        };
        DecisionQuestion Intent(string name) => new(name, DecisionQuestionKind.Choice, "What does the reply say?", [new("fixed"), new("dispute")]);
        using var http = new HttpClient(handler);

        var result = await new ChatDecisionModel(http, Options.Create(settings))
            .DecideAsync(new DecisionRequest("replies", [Intent("intent_0"), Intent("intent_1")]), new DecisionOptions("chat"), CancellationToken.None);

        (result.Answers["intent_0"].Value, result.Answers["intent_1"].Value).ShouldBe(("fixed", "dispute"));
        result.Answers["intent_0"].Confidence.GetValueOrDefault().ShouldBe(Math.Exp(-0.1), tolerance: 1e-10);
        result.Answers["intent_1"].Confidence.GetValueOrDefault().ShouldBe(Math.Exp(-1.2), tolerance: 1e-10);
        using (var body = JsonDocument.Parse(handler.Sent.ShouldHaveSingleItem().Body))
            body.RootElement.GetProperty("reasoning_effort").GetString().ShouldBe("low");

        // Anthropic Messages takes it as output_config.effort; a provider without it sends neither.
        var anthropic = new Handler(_ => Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
        {
            content = new[] { new { type = "text", text = """{"answers":[{"name":"intent_0","value":"fixed","p":0.9}]}""" } },
            usage = new { input_tokens = 10, output_tokens = 6 },
        })));
        settings.Providers["claude"] = new()
        {
            Dialect = ReviewCompletionDialects.AnthropicMessages, ApiKey = "test-key", Model = "claude-haiku-5-5", ReasoningEffort = "medium",
        };
        settings.Providers["plain"] = new() { Dialect = ReviewCompletionDialects.OpenAiChat, BaseUrl = "https://llm.example", ApiKey = "k", Model = "m" };
        using var anthropicHttp = new HttpClient(anthropic);
        await new ChatDecisionModel(anthropicHttp, Options.Create(settings))
            .DecideAsync(new DecisionRequest("replies", [Intent("intent_0")]), new DecisionOptions("claude"), CancellationToken.None);
        using (var body = JsonDocument.Parse(anthropic.Sent.ShouldHaveSingleItem().Body))
            body.RootElement.GetProperty("output_config").GetProperty("effort").GetString().ShouldBe("medium");
        var plain = new Handler(_ => Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { content = """{"answers":[{"name":"intent_0","value":"fixed","p":0.9}]}""" }, finish_reason = "stop" } },
        })));
        using var plainHttp = new HttpClient(plain);
        await new ChatDecisionModel(plainHttp, Options.Create(settings))
            .DecideAsync(new DecisionRequest("replies", [Intent("intent_0")]), new DecisionOptions("plain"), CancellationToken.None);
        plain.Sent.ShouldHaveSingleItem().Body.ShouldNotContain("reasoning_effort");
    }

    /// <summary>GitHub #388 follow-up: where each answer's value tokens are, in either answer shape, and when no cap can be given.</summary>
    [Test]
    public void C388_value_token_caps_cover_both_answer_shapes_and_give_no_cap_they_cannot_place()
    {
        static IReadOnlyList<CompletionTokenLogprob> Tokens(params (string Text, double Logprob)[] parts) =>
            parts.Select(p => new CompletionTokenLogprob(p.Text, p.Logprob, Encoding.UTF8.GetByteCount(p.Text))).ToList();
        static IReadOnlyDictionary<string, double> Caps(IReadOnlyList<CompletionTokenLogprob> tokens) =>
            DecisionTokenConfidence.PerAnswer(string.Concat(tokens.Select(t => t.Token)), tokens);

        var byName = Caps(Tokens(("```json\n{\"answers\":{\"Intent_0\": \"", -0.1), ("fixed", -0.2), ("\", \"intent_1\": {\"value\": ", -0.1),
            ("true", -0.7), (", \"p\": 0.9}}}\n```", -0.1)));
        byName["intent_0"].ShouldBe(Math.Exp(-0.2), tolerance: 1e-10, "names match in any case, as the answers are read");
        byName["intent_1"].ShouldBe(Math.Exp(-0.7), tolerance: 1e-10, "a value that is not a string is spelled by its own tokens");

        var unavailable = Caps(Tokens(("{\"answers\":[{\"name\":\"a\",\"value\":\"", 0), ("yes", -9999), ("\"},{\"name\":\"b\",\"answer\":\"", 0),
            ("no", -0.4), ("\"}]}", 0)));
        unavailable.ContainsKey("a").ShouldBeFalse("a value token with no probability gives no cap");
        unavailable["b"].ShouldBe(Math.Exp(-0.4), tolerance: 1e-10, "answer is read when there is no value");

        DecisionTokenConfidence.PerAnswer("{\"answers\":[{\"name\":\"a\",\"value\":\"yes\"}]}", Tokens(("{\"answers\":", 0), ("[", 0)))
            .ShouldBeEmpty("tokens that do not spell the answer place nothing");
        Caps(Tokens(("{\"answers\": [ {\"name\": \"a\", \"value\": \"yes\"", -0.1))).ShouldBeEmpty("not JSON");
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
    [Arguments("""{"choices":[]}""")]
    [Arguments("[]")]
    public async Task Billed_chat_without_choices_counts_toward_the_chain_even_after_fallback(string body)
    {
        var attempt = 0;
        var handler = new Handler(_ =>
        {
            var first = ++attempt == 1;
            var response = Json(HttpStatusCode.OK, first
                ? body
                : """{"choices":[{"message":{"content":"usable"}}]}""");
            response.Headers.Add(OpenAiChatCompletionModel.CostHeader, first ? "0.0042" : "0.0011");
            return response;
        });
        var settings = Settings(s =>
        {
            s.Providers["primary"] = LiteLlm();
            s.Providers["fallback"] = LiteLlm();
            s.Chains["verify"] = [new() { Provider = "primary" }, new() { Provider = "fallback" }];
        });
        using var http = new HttpClient(handler);
        var chain = new CompletionChain([new OpenAiChatCompletionModel(http, settings)], settings, NullLogger<CompletionChain>.Instance);

        var result = await chain.CompleteAsync("verify", Request, CancellationToken.None);

        result.Text.ShouldBe("usable");
        result.Calls.Select(c => (c.Provider, c.Outcome, c.CostUsd)).ShouldBe(
            [("primary", nameof(DecisionFailureKind.SchemaFailure), 0.0042m), ("fallback", "ok", 0.0011m)]);
        result.CostUsd.ShouldBe(0.0053m);
    }

    [Test]
    [Arguments("""{"choices":[]}""")]
    [Arguments("[]")]
    public async Task Billed_chat_decision_without_choices_keeps_its_cost_after_fallback(string body)
    {
        var attempt = 0;
        const string answer = """{"answers":[{"name":"risk","value":"Hard","p":0.8}]}""";
        var handler = new Handler(_ =>
        {
            var first = ++attempt == 1;
            var response = Json(HttpStatusCode.OK, first
                ? body
                : JsonSerializer.Serialize(new
                {
                    choices = new[] { new { message = new { content = answer }, finish_reason = "stop" } },
                    usage = new { prompt_tokens = 12, completion_tokens = 8 },
                }));
            response.Headers.Add(OpenAiChatCompletionModel.CostHeader, first ? "0.0042" : "0.0011");
            return response;
        });
        var settings = new ReviewDecisionSettings();
        settings.Providers["primary"] = new()
        {
            Dialect = ReviewCompletionDialects.OpenAiChat, BaseUrl = "https://llm.example", ApiKey = "test-key", Model = "test-model",
        };
        settings.Providers["fallback"] = new()
        {
            Dialect = ReviewCompletionDialects.OpenAiChat, BaseUrl = "https://llm.example", ApiKey = "test-key", Model = "test-model",
        };
        settings.Chains["verify"] = [new() { Provider = "primary" }, new() { Provider = "fallback" }];
        using var http = new HttpClient(handler);
        var chain = new DecisionChain([new ChatDecisionModel(http, Options.Create(settings))],
            Options.Create(settings), TimeProvider.System, NullLogger<DecisionChain>.Instance);
        var request = new DecisionRequest("A deployment change",
            [new("risk", DecisionQuestionKind.Score, "How hard to undo?", [new("Easy"), new("Hard")])]);

        var result = await chain.DecideAsync("verify", request, CancellationToken.None);

        result.Answers["risk"].Value.ShouldBe("Hard");
        result.Calls.Select(c => (c.Provider, c.Outcome, c.CostUsd)).ShouldBe(
            [("primary", "schema-failure", 0.0042m), ("fallback", "ok", 0.0011m)]);
        result.CostUsd.ShouldBe(0.0053m);
    }

    [Test]
    public async Task Billed_unreadable_decision_keeps_its_cost_after_fallback()
    {
        var attempt = 0;
        const string answer = """{"answers":[{"name":"risk","value":"Hard","p":0.8}]}""";
        var handler = new Handler(_ =>
        {
            var first = ++attempt == 1;
            var response = Json(HttpStatusCode.OK, first
                ? """{"choices":[{"message":{"content":"{}"},"finish_reason":"stop"}]}"""
                : JsonSerializer.Serialize(new
                {
                    choices = new[] { new { message = new { content = answer }, finish_reason = "stop" } },
                    usage = new { prompt_tokens = 12, completion_tokens = 8 },
                }));
            response.Headers.Add(OpenAiChatCompletionModel.CostHeader, first ? "0.0042" : "0.0011");
            return response;
        });
        var settings = DecisionSettings(ReviewCompletionDialects.OpenAiChat);
        using var http = new HttpClient(handler);
        var chain = new DecisionChain([new ChatDecisionModel(http, Options.Create(settings))],
            Options.Create(settings), TimeProvider.System, NullLogger<DecisionChain>.Instance);

        var result = await chain.DecideAsync("verify", RiskRequest(), CancellationToken.None);

        result.Answers["risk"].Value.ShouldBe("Hard");
        result.Calls.Select(c => (c.Provider, c.Outcome, c.CostUsd)).ShouldBe(
            [("primary", "schema-failure", 0.0042m), ("fallback", "ok", 0.0011m)]);
        result.CostUsd.ShouldBe(0.0053m);
    }

    [Test]
    [Arguments("""{"stop_reason":"refusal","stop_details":{"category":"safety"}}""")]
    [Arguments("""{"stop_reason":"max_tokens","content":[{"type":"text","text":"partial"}]}""")]
    [Arguments("""{"stop_reason":"end_turn","content":[]}""")]
    public async Task Billed_anthropic_decision_without_text_keeps_its_cost_after_fallback(string body)
    {
        var attempt = 0;
        const string answer = """{"answers":[{"name":"risk","value":"Hard","p":0.8}]}""";
        var handler = new Handler(_ =>
        {
            var first = ++attempt == 1;
            var response = Json(HttpStatusCode.OK, first
                ? body
                : JsonSerializer.Serialize(new
                {
                    stop_reason = "end_turn",
                    content = new[] { new { type = "text", text = answer } },
                    usage = new { input_tokens = 12, output_tokens = 8 },
                }));
            response.Headers.Add(OpenAiChatCompletionModel.CostHeader, first ? "0.0042" : "0.0011");
            return response;
        });
        var settings = DecisionSettings(ReviewCompletionDialects.AnthropicMessages);
        using var http = new HttpClient(handler);
        var chain = new DecisionChain([new ChatDecisionModel(http, Options.Create(settings))],
            Options.Create(settings), TimeProvider.System, NullLogger<DecisionChain>.Instance);

        var result = await chain.DecideAsync("verify", RiskRequest(), CancellationToken.None);

        result.Answers["risk"].Value.ShouldBe("Hard");
        result.Calls.Select(c => (c.Provider, c.Outcome, c.CostUsd)).ShouldBe(
            [("primary", "schema-failure", 0.0042m), ("fallback", "ok", 0.0011m)]);
        result.CostUsd.ShouldBe(0.0053m);
    }

    private static ReviewDecisionSettings DecisionSettings(string dialect)
    {
        var settings = new ReviewDecisionSettings();
        settings.Providers["primary"] = new()
        {
            Dialect = dialect, BaseUrl = "https://llm.example", ApiKey = "test-key", Model = "test-model",
        };
        settings.Providers["fallback"] = new()
        {
            Dialect = dialect, BaseUrl = "https://llm.example", ApiKey = "test-key", Model = "test-model",
        };
        settings.Chains["verify"] = [new() { Provider = "primary" }, new() { Provider = "fallback" }];
        return settings;
    }

    private static DecisionRequest RiskRequest() => new("A deployment change",
        [new("risk", DecisionQuestionKind.Score, "How hard to undo?", [new("Easy"), new("Hard")])]);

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
        // GitHub #171: each attempt also keeps the call's record, request and response (checked in the test below).
        artifacts.Parts.Keys.Where(key => !ReviewArtifactParts.IsCall(key.Part)).OrderBy(key => key.Attempt).ThenBy(key => key.Part).ShouldBe(
            [(1, "input"), (1, "input-spans"), (1, "output"), (2, "input"), (2, "input-spans"), (2, "output")]);
        artifacts.Parts[(1, "input")].ShouldBe(handler.Sent.First().Body);
        artifacts.Parts[(1, "output")].ShouldContain("slow down ***");
        artifacts.Parts[(1, "output")].ShouldNotContain("test-echo-credential");
        artifacts.Parts[(2, "input")].ShouldBe(handler.Sent.Last().Body);
        artifacts.Parts[(2, "output")].ShouldContain("\"model\":\"claude-haiku-5-5\"");
        ReviewModelCallCapture.Current.ShouldBeNull();
        // GitHub #169: each call names the artifact attempt that kept its request and response; a failed one its status and reason.
        result.Calls.Select(c => (c.ArtifactAttempt, c.HttpStatus, c.ErrorReason)).ShouldBe(
            [(1, 429, DecisionErrorReason.RateLimit), (2, null, null)]);
        result.Calls.ShouldAllBe(c => c.ArtifactParts!.Take(2).SequenceEqual(new[] { "input", "output" }));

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
    public async Task Each_call_keeps_one_record_with_its_request_response_ids_and_cache_split_and_sends_its_id_to_the_proxy()
    {
        // GitHub #171: a rate-limited LiteLLM call falls back to the Messages API; each call has its own record.
        var handler = new Handler(r =>
        {
            if (r.RequestUri!.Host == "llm.example")
            {
                var limited = Json(HttpStatusCode.TooManyRequests, """{ "error": { "message": "slow down", "type": "rate_limit_error" } }""");
                limited.Headers.Add(ReviewModelCallCapture.CallIdHeader, "litellm-42");
                return limited;
            }
            return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
            {
                id = "msg_01",
                model = "claude-haiku-5-5",
                stop_reason = "end_turn",
                content = new object[] { new { type = "text", text = Answer } },
                usage = new { input_tokens = 50, cache_creation_input_tokens = 200, cache_read_input_tokens = 750, output_tokens = 60 },
            }));
        });
        var settings = Settings(s =>
        {
            s.Providers["litellm-chat"] = LiteLlm();
            s.Providers["anthropic"] = new ReviewCompletionProvider
            {
                Dialect = ReviewCompletionDialects.AnthropicMessages, Model = "claude-haiku-5-5", ApiKey = "sk-ant-test",
                InputPricePerMillionUsd = 0.10m, OutputPricePerMillionUsd = 0.50m,
            };
            s.Chains["completions-cheap"] = [new() { Provider = "litellm-chat" }, new() { Provider = "anthropic" }];
        });
        var http = new HttpClient(handler);
        var chain = new CompletionChain([new OpenAiChatCompletionModel(http, settings), new AnthropicMessagesCompletionModel(http, settings)],
            settings, NullLogger<CompletionChain>.Instance);
        var artifacts = new MemoryArtifacts();
        var location = new ReviewArtifactLocation(Guid.NewGuid(), Guid.NewGuid(), 2, DateTime.UtcNow, NodeId: "verify");
        using var scope = ReviewModelCallArtifacts.Enter(artifacts, location);

        var result = await chain.CompleteAsync("completions-cheap", Request, CancellationToken.None);

        var (limited, answered) = (result.Calls[0], result.Calls[1]);
        var limitedId = limited.CallId.ShouldNotBeNull();
        var answeredId = answered.CallId.ShouldNotBeNull();
        limitedId.ShouldNotBe(answeredId);
        // The call id goes to the proxy as x-litellm-call-id, and in the LiteLLM body's metadata with the run and execution.
        handler.Sent[0].Headers[ReviewModelCallCapture.CallIdHeader].ShouldBe(limitedId.ToString("D"));
        handler.Sent[1].Headers[ReviewModelCallCapture.CallIdHeader].ShouldBe(answeredId.ToString("D"));
        using (var proxied = JsonDocument.Parse(handler.Sent[0].Body))
        {
            var metadata = proxied.RootElement.GetProperty("metadata");
            metadata.GetProperty("antiphon_call_id").GetString().ShouldBe(limitedId.ToString("D"));
            metadata.GetProperty("antiphon_run_id").GetString().ShouldBe(location.RunId.ToString("D"));
            metadata.GetProperty("antiphon_execution_id").GetString().ShouldBe(location.ExecutionId.ToString("D"));
        }
        using (var direct = JsonDocument.Parse(handler.Sent[1].Body))
            direct.RootElement.TryGetProperty("metadata", out _).ShouldBeFalse("the Messages API takes no metadata but a user id");
        limited.ProviderCallId.ShouldBe("litellm-42");
        answered.ProviderCallId.ShouldBe("msg_01");
        // The Messages adapter keeps the cache split: all input as before, the cached shares apart.
        (answered.InputTokens, answered.CacheReadTokens, answered.CacheWriteTokens).ShouldBe((1000L, (long?)750, (long?)200));
        result.CostUsd.ShouldBe((1000 * 0.10m + 60 * 0.50m) / 1_000_000m);

        var first = ReviewModelCallRecord.Parse(artifacts.Parts[(1, ReviewArtifactParts.CallRecord(limitedId))]).ShouldNotBeNull();
        (first.CallId, first.RunId, first.ExecutionId, first.Iteration, first.NodeId, first.Attempt, first.CallSequence)
            .ShouldBe((limitedId, location.RunId, location.ExecutionId, 2, "verify", 1, 0));
        (first.Chain, first.Entry, first.Kind, first.Provider, first.Transport).ShouldBe(("completions-cheap", (int?)0, "completion", "litellm-chat", "Http"));
        (first.Outcome, first.HttpStatus, first.ErrorClass, first.ErrorReason, first.ProviderCallId)
            .ShouldBe(("rate-limited", (int?)429, "RateLimited", DecisionErrorReason.RateLimit, "litellm-42"));
        first.ErrorMessage.ShouldNotBeNull().ShouldContain("slow down");
        first.Usage.ShouldBeNull();
        artifacts.Parts[(1, ReviewArtifactParts.CallRequest(limitedId))].ShouldBe(handler.Sent[0].Body);
        artifacts.Parts[(1, ReviewArtifactParts.CallResponse(limitedId))].ShouldContain("slow down");

        var second = ReviewModelCallRecord.Parse(artifacts.Parts[(2, ReviewArtifactParts.CallRecord(answeredId))]).ShouldNotBeNull();
        (second.Outcome, second.Entry, second.CallSequence, second.ResolvedModel, second.ProviderCallId)
            .ShouldBe(("ok", (int?)1, 1, "claude-haiku-5-5", "msg_01"));
        second.Usage.ShouldBe(new ReviewModelCallUsage(1000, 50, 200, 750, 60, 0));
        (second.CostUsd, second.CostBasis).ShouldBe(((decimal?)answered.CostUsd, "actual"));
        (second.RequestPart, second.ResponsePart).ShouldBe((ReviewArtifactParts.CallRequest(answeredId), ReviewArtifactParts.CallResponse(answeredId)));
        artifacts.Parts[(2, ReviewArtifactParts.CallRequest(answeredId))].ShouldBe(handler.Sent[1].Body);
        artifacts.Parts[(2, ReviewArtifactParts.CallResponse(answeredId))].ShouldContain("\"msg_01\"");
        artifacts.Parts.Values.ShouldAllBe(text => !text.Contains("sk-ant-test") && !text.Contains("sk-jev"));
        // The call names its record parts, so its trace span can link them.
        answered.ArtifactParts.ShouldNotBeNull().ShouldContain(ReviewArtifactParts.CallRecord(answeredId));
        answered.ArtifactParts!.ShouldContain(ReviewArtifactParts.CallRequest(answeredId));
    }

    [Test]
    public async Task A_one_shot_cli_call_record_keeps_the_cli_init_event_with_the_prompt_and_its_result_event()
    {
        // GitHub #171: the request a CLI sent is the prompt plus its own system/init event (tools, model); the response its result.
        const string init = """{"type":"system","subtype":"init","model":"claude-opus","tools":["Read"]}""";
        const string done = """{"type":"result","subtype":"success","result":"ok","usage":{"input_tokens":5}}""";
        var settings = Settings(s =>
        {
            s.Providers["opus"] = new() { Dialect = ReviewCompletionDialects.ClaudeCli, Model = "opus" };
            s.Chains["completions-cheap"] = [new() { Provider = "opus", Transport = "OneShot" }];
        });
        var cli = new StreamingCli(async request =>
        {
            await request.CaptureEventLineAsync!(init);
            await request.CaptureEventLineAsync!(done);
            request.CaptureOutput?.Invoke(new ClaudeCliRawOutput(0, init + "\n" + done + "\n", ""));
            return new ClaudeCliResult(Answer, "claude-opus", 900, 40, 0.01m)
            {
                Models = [new ClaudeCliModelUsage("claude-opus", 100, 40, 700, 100)],
            };
        });
        var chain = new CompletionChain([new ClaudeCliCompletionModel(cli, settings)], settings, NullLogger<CompletionChain>.Instance);
        var artifacts = new MemoryArtifacts();
        using var scope = ReviewModelCallArtifacts.Enter(artifacts, default);

        var call = (await chain.CompleteAsync("completions-cheap", Request, CancellationToken.None)).Calls.ShouldHaveSingleItem();

        var id = call.CallId.ShouldNotBeNull();
        (call.CacheReadTokens, call.CacheWriteTokens).ShouldBe(((long?)700, (long?)100));
        using var request = JsonDocument.Parse(artifacts.Parts[(1, ReviewArtifactParts.CallRequest(id))]);
        request.RootElement.GetProperty("systemInit").GetProperty("tools")[0].GetString().ShouldBe("Read");
        request.RootElement.GetProperty("prompt").GetString()!.ShouldContain("## diff (the change)");
        artifacts.Parts[(1, ReviewArtifactParts.CallResponse(id))].ShouldBe(done);
        var record = ReviewModelCallRecord.Parse(artifacts.Parts[(1, ReviewArtifactParts.CallRecord(id))]).ShouldNotBeNull();
        record.Usage.ShouldBe(new ReviewModelCallUsage(900, 100, 100, 700, 40, 0));
        record.Transport.ShouldBe("OneShot");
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

    /// <summary>
    /// GitHub #151: a response check that says why an answer is unusable records that reason on the failed call (and in the
    /// chain's failure message); a chain started at a later entry never asks the entries before it.
    /// </summary>
    [Test]
    public async Task A_rejection_reason_is_recorded_on_the_call_and_the_chain_can_start_at_a_later_entry()
    {
        var asked = new List<string>();
        var chain = TwoProviderChain(options =>
        {
            asked.Add(options.ProviderId);
            return new CompletionResult("unreadable", new DecisionUsage(24, 8), 0.002m, "actual",
                new DecisionServedBy(options.ProviderId, "Http", "resolved"));
        });

        var failure = await Should.ThrowAsync<DecisionChainException>(() =>
            chain.CompleteAsync("completions-cheap", Request, _ => "answered none of the 2 findings asked", 0, CancellationToken.None));

        failure.Calls.Select(c => (c.Entry, c.Outcome, c.Reason)).ShouldBe([
            (0, nameof(DecisionFailureKind.SchemaFailure), "answered none of the 2 findings asked"),
            (1, nameof(DecisionFailureKind.SchemaFailure), "answered none of the 2 findings asked"),
        ]);
        failure.Message.ShouldContain("primary=SchemaFailure (answered none of the 2 findings asked)");
        NodeDecisionFields.Bound(failure.Calls).Select(c => c.Reason).ShouldBe(["answered none of the 2 findings asked", "answered none of the 2 findings asked"]);

        asked.Clear();
        var later = await chain.CompleteAsync("completions-cheap", Request, _ => null, 1, CancellationToken.None);

        asked.ShouldBe(["fallback"]);
        later.Entry.ShouldBe(1);
        later.Calls.ShouldHaveSingleItem().Reason.ShouldBeNull();
        chain.EntryCount("completions-cheap").ShouldBe(2);
        chain.EntryCount("missing").ShouldBe(0);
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

    /// <summary>
    /// CARD-2309 V-5 (D-5): the chain hands each attempt to its observer before it moves on. Three entries: one whose provider is
    /// not configured (skipped), one whose answer is rejected (a paid schema failure) and one admitted. While the observer is still
    /// finishing entry 1, entry 2 is neither started nor asked: the chain awaits the observer, so no timing is involved.
    /// </summary>
    [Test]
    public async Task C2309_the_observer_sees_each_attempt_before_the_next_entry_starts()
    {
        var asked = new List<string>();
        var settings = Settings(s =>
        {
            s.Providers["primary"] = new() { Dialect = ReviewCompletionDialects.OpenAiChat };
            s.Providers["fallback"] = new() { Dialect = ReviewCompletionDialects.OpenAiChat };
            s.Chains["completions-cheap"] = [new() { Provider = "missing" }, new() { Provider = "primary" }, new() { Provider = "fallback" }];
        });
        var chain = new CompletionChain([new ScriptedCompletionModel(options =>
        {
            lock (asked)
                asked.Add(options.ProviderId);
            return new CompletionResult(options.ProviderId == "primary" ? "wrong shape" : "good", new DecisionUsage(10, 5), 0.0003m, "actual",
                new DecisionServedBy(options.ProviderId, "Http", "m"));
        })], settings, NullLogger<CompletionChain>.Instance, time: Clock);
        var observer = new AttemptObserver();

        var completing = chain.CompleteAsync("completions-cheap", Request, text => text == "good" ? null : "not the expected shape", 0,
            CancellationToken.None, observer);
        await Task.WhenAny(observer.FinishingEntry1.Task, completing).WaitAsync(TimeSpan.FromSeconds(30));

        observer.Events.ShouldBe(["Starting(0)", "Finished(0, null)", "Starting(1)", "Finished(1, null)"],
            "each attempt is handed over before the next entry starts");
        lock (asked)
            asked.ShouldBe(["primary"], "entry 2 is not asked while entry 1 is still being finished");
        observer.Release.SetResult();
        var result = await completing.WaitAsync(TimeSpan.FromSeconds(30));

        result.Text.ShouldBe("good");
        observer.Events.ShouldBe(["Starting(0)", "Finished(0, null)", "Starting(1)", "Finished(1, null)", "Starting(2)", "Finished(2, good)"]);
        observer.Calls.Select(c => (c.Entry, c.Outcome, c.CostUsd)).ShouldBe(
            [(0, "not-configured", 0m), (1, "SchemaFailure", 0.0003m), (2, "ok", 0.0003m)]);
    }

    /// <summary>Records each attempt it is handed; holds the finish of entry 1 until <see cref="Release"/>.</summary>
    private sealed class AttemptObserver : ICompletionAttemptObserver
    {
        private readonly List<string> _events = [];
        public List<DecisionCall> Calls { get; } = [];
        public TaskCompletionSource FinishingEntry1 { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<string> Events
        {
            get
            {
                lock (_events)
                    return [.. _events];
            }
        }

        public Task StartingAsync(int entry, string provider, string transport, CancellationToken ct)
        {
            lock (_events)
                _events.Add($"Starting({entry})");
            return Task.CompletedTask;
        }

        public async Task FinishedAsync(DecisionCall call, string? admittedText, CancellationToken ct)
        {
            lock (_events)
            {
                _events.Add($"Finished({call.Entry}, {admittedText ?? "null"})");
                Calls.Add(call);
            }
            if (call.Entry != 1)
                return;
            FinishingEntry1.TrySetResult();
            await Release.Task.WaitAsync(ct);
        }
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
