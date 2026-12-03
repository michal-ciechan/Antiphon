using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #112: the mapping of a stored review run onto OTel GenAI spans (with OpenInference beside them), the
/// OTLP/JSON and JSONL writers, and the export service's format check and read scope over the in-memory store.
/// </summary>
[Category("Unit")]
public sealed class ReviewTraceExportTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = T0.AddMinutes(30);

    [Test]
    public void Run_maps_to_a_nested_trace_with_usage_only_on_model_calls()
    {
        var (run, nodes) = SampleRun();
        var trace = ReviewTraceMapper.Map(run, Now);

        trace.TraceId.ShouldBe(run.Id.ToString("N"));
        trace.Spans.Count.ShouldBe(10); // run, iteration, six executions, two Prompt chain calls
        trace.Spans.Select(s => s.SpanId).Distinct().Count().ShouldBe(10);
        trace.Spans.ShouldAllBe(s => s.SpanId.Length == 16 && s.SpanId.All(c => Uri.IsHexDigit(c)));

        var root = trace.Spans[0];
        root.ParentSpanId.ShouldBeNull();
        root.Name.ShouldBe("review octo/repo#7");
        root.End.ShouldBe(Now, "an open run ends at export time");
        Attr(root, "antiphon.run.open").ShouldBe(true);
        Attr(root, "gen_ai.conversation.id").ShouldBe(run.Id.ToString());
        Has(root, "gen_ai.usage.input_tokens").ShouldBeFalse("roll-ups never use gen_ai.usage.*");
        root.Events.Select(e => e.Name).ShouldBe(["antiphon.gate.opened", "antiphon.gate.decided"]);

        var iteration = Named(trace, "iteration 1 (opened)");
        iteration.ParentSpanId.ShouldBe(root.SpanId);

        var fanOut = SpanOf(trace, nodes.FanOut);
        var reviewer = SpanOf(trace, nodes.Reviewer);
        fanOut.ParentSpanId.ShouldBe(iteration.SpanId);
        reviewer.ParentSpanId.ShouldBe(fanOut.SpanId, "a fan-out item nests under its fan-out");
        reviewer.Name.ShouldBe("invoke_agent security");
        Attr(reviewer, "gen_ai.operation.name").ShouldBe("invoke_agent");
        Attr(reviewer, "openinference.span.kind").ShouldBe("AGENT");
        Attr(reviewer, "gen_ai.request.model").ShouldBe("claude-opus");
        Attr(reviewer, "gen_ai.usage.input_tokens").ShouldBe(1000L);
        Attr(reviewer, "llm.token_count.total").ShouldBe(1200L);
        Attr(reviewer, "antiphon.cost_basis").ShouldBe("api-equivalent");
        reviewer.Events.Where(e => e.Name == "antiphon.agent_task")
            .Select(e => (string)e.Attributes.Single(a => a.Key == "antiphon.agent_task.id").Value)
            .ShouldBe([
                ReviewPackTaskIdentity.ForAttempt(run.Id, 1, "security", nodes.Reviewer.Id, 1).ToString(),
                ReviewPackTaskIdentity.ForAttempt(run.Id, 1, "security", nodes.Reviewer.Id, 2).ToString(),
            ]);

        var categorise = SpanOf(trace, nodes.Categorise);
        Attr(categorise, "gen_ai.operation.name").ShouldBe("chat");
        Attr(categorise, "antiphon.decision.change_kind").ShouldBe("feature");
        ((string[])Attr(categorise, "antiphon.decision.categories")).ShouldBe(["api"]);
        categorise.StatusCode.ShouldBe(ReviewTraceMapper.StatusOk);

        var intake = SpanOf(trace, nodes.Intake);
        Attr(intake, "openinference.span.kind").ShouldBe("CHAIN");
        Has(intake, "gen_ai.operation.name").ShouldBeFalse();

        var prompt = SpanOf(trace, nodes.Prompt);
        Has(prompt, "gen_ai.usage.input_tokens").ShouldBeFalse("the chain calls carry the Prompt node's usage");
        var calls = trace.Spans.Where(s => s.ParentSpanId == prompt.SpanId).ToList();
        calls.Select(c => c.Name).ShouldBe(["chat haiku", "chat sonnet"]);
        calls.ShouldAllBe(c => c.Kind == ReviewTraceMapper.KindClient);
        calls[0].StatusCode.ShouldBe(ReviewTraceMapper.StatusError);
        calls[0].StatusMessage.ShouldBe("timeout");
        calls[0].Start.ShouldBe(nodes.Prompt.StartedAt!.Value);
        calls[0].End.ShouldBe(calls[1].Start);
        (calls[1].End - calls[1].Start).ShouldBe(TimeSpan.FromSeconds(2));
        Attr(calls[1], "antiphon.timing").ShouldBe("derived");

        var verify = SpanOf(trace, nodes.Verify);
        verify.End.ShouldBe(Now);
        Attr(verify, "antiphon.in_progress").ShouldBe(true);
        verify.StatusCode.ShouldBe(ReviewTraceMapper.StatusUnset);

        // Every token is counted once: on the model-call leaves only.
        trace.Spans.Sum(s => Has(s, "gen_ai.usage.input_tokens") ? (long)Attr(s, "gen_ai.usage.input_tokens") : 0L)
            .ShouldBe(run.Nodes.Sum(n => n.InputTokens));

        // Span ids are stable across exports.
        ReviewTraceMapper.Map(run, Now.AddHours(1)).Spans.Select(s => s.SpanId).ShouldBe(trace.Spans.Select(s => s.SpanId));
    }

    [Test]
    public void Failed_node_carries_an_error_status_with_its_redacted_first_line()
    {
        var (run, nodes) = SampleRun();
        nodes.Intake.Status = ReviewNodeStatus.Failed;
        nodes.Intake.Summary = "token ghp_" + new string('a', 36) + " rejected\nsecond line";
        var span = SpanOf(ReviewTraceMapper.Map(run, Now), nodes.Intake);

        span.StatusCode.ShouldBe(ReviewTraceMapper.StatusError);
        span.StatusMessage.ShouldBe("token ghp_*** rejected");
        ((string)Attr(span, "antiphon.summary")).ShouldNotContain("aaaaaaaa");
    }

    /// <summary>
    /// GitHub #128: a Decision execution that stored its chain calls gets one chat span per call under its node span, with the
    /// call-span id scheme Prompt calls use; the usage moves to the calls, and a recorded start places each call.
    /// </summary>
    [Test]
    public void Stored_decision_calls_map_to_one_chat_span_each_with_the_usage_on_the_calls()
    {
        var (run, nodes) = SampleRun();
        var categorise = nodes.Categorise;
        var began = categorise.StartedAt!.Value;
        categorise.OutputJson = NodeDecisionFields.Write(new { changeKind = "feature", categories = new[] { "api" } }, [],
        [
            new DecisionCall("categorise", 0, "jev-http", "Http", "jev-1", "ok", ["changeKind", "reach"], 100, 10, 0.002m, "actual",
                TimeSpan.FromSeconds(1)) { StartedAt = began.AddSeconds(5) },
            new DecisionCall("categorise", 1, "openai", "Http", "gpt-mini", "ok", ["changeKind"], 200, 30, 0.008m, "actual",
                TimeSpan.FromSeconds(3)) { StartedAt = began.AddSeconds(7) },
        ]);

        var trace = ReviewTraceMapper.Map(run, Now);

        var node = SpanOf(trace, categorise);
        Attr(node, "openinference.span.kind").ShouldBe("CHAIN");
        Has(node, "gen_ai.usage.input_tokens").ShouldBeFalse("the chain calls carry the Decision node's usage");
        Attr(node, "antiphon.decision.change_kind").ShouldBe("feature", "the decision fields still read beside the calls");
        var calls = trace.Spans.Where(s => s.ParentSpanId == node.SpanId).ToList();
        calls.Select(c => c.Name).ShouldBe(["chat jev-1", "chat gpt-mini"]);
        calls.Select(c => c.SpanId).ShouldBe([
            ReviewTraceIds.Call(run.Id, categorise.Id, 0),
            ReviewTraceIds.Call(run.Id, categorise.Id, 1),
        ]);
        calls.ShouldAllBe(c => c.Kind == ReviewTraceMapper.KindClient && c.StatusCode == ReviewTraceMapper.StatusOk);
        calls[0].Start.ShouldBe(began.AddSeconds(5));
        calls[0].End.ShouldBe(began.AddSeconds(6));
        calls[1].Start.ShouldBe(began.AddSeconds(7));
        calls[1].End.ShouldBe(began.AddSeconds(10));
        Attr(calls[1], "antiphon.timing").ShouldBe("recorded");
        Attr(calls[1], "gen_ai.operation.name").ShouldBe("chat");
        Attr(calls[1], "antiphon.call.chain").ShouldBe("categorise");
        Attr(calls[1], "antiphon.call.entry").ShouldBe(1L);
        Attr(calls[1], "antiphon.call.outcome").ShouldBe("ok");
        ((string[])Attr(calls[1], "antiphon.call.questions")).ShouldBe(["changeKind"]);
        Attr(calls[1], "antiphon.call.question_count").ShouldBe(1L);
        Attr(calls[1], "gen_ai.request.model").ShouldBe("gpt-mini");
        Attr(calls[1], "antiphon.provider.alias").ShouldBe("openai");
        Attr(calls[1], "gen_ai.usage.input_tokens").ShouldBe(200L);
        Attr(calls[1], "antiphon.cost_usd").ShouldBe(0.008d);

        trace.Spans.Sum(s => Has(s, "gen_ai.usage.input_tokens") ? (long)Attr(s, "gen_ai.usage.input_tokens") : 0L)
            .ShouldBe(run.Nodes.Sum(n => n.InputTokens), "every token is still counted once");
        ReviewTraceMapper.Map(run, Now.AddHours(1)).Spans.Select(s => s.SpanId).ShouldBe(trace.Spans.Select(s => s.SpanId));
    }

    /// <summary>
    /// GitHub #128: a Completion execution past the stored-call cap gets a span per stored call, placed back to back from the
    /// node's start when no start was recorded, and one remainder span with the rest of the node's usage.
    /// </summary>
    [Test]
    public void A_completion_node_past_the_call_cap_keeps_the_rest_of_its_usage_on_one_remainder_span()
    {
        var (run, nodes) = SampleRun();
        var verify = nodes.Verify;
        verify.Status = ReviewNodeStatus.Succeeded;
        verify.CompletedAt = T0.AddMinutes(14);
        var made = NodeDecisionFields.MaxStoredCalls + 3;
        verify.Provider = "luna";
        verify.Model = "luna-1";
        verify.InputTokens = made * 10;
        verify.OutputTokens = made;
        verify.CostUsd = made * 0.001m;
        verify.CostBasis = "actual";
        verify.OutputJson = NodeDecisionFields.Write(new { kept = 1 }, [], Enumerable.Range(0, made)
            .Select(_ => new DecisionCall("verify", 0, "luna", "Seat", "luna-1", "ok", ["decision-response/1.0"], 10, 1, 0.001m, "actual",
                TimeSpan.FromMilliseconds(100)))
            .ToList());

        var trace = ReviewTraceMapper.Map(run, Now);

        var node = SpanOf(trace, verify);
        Has(node, "gen_ai.usage.input_tokens").ShouldBeFalse();
        var children = trace.Spans.Where(s => s.ParentSpanId == node.SpanId).ToList();
        children.Count.ShouldBe(NodeDecisionFields.MaxStoredCalls + 1);
        children[0].Start.ShouldBe(verify.StartedAt!.Value);
        children[1].Start.ShouldBe(children[0].End, "no recorded start: offsets are reconstructed");
        Attr(children[0], "antiphon.timing").ShouldBe("derived");
        var rest = children[^1];
        rest.Name.ShouldBe("chat (3 more calls)");
        rest.SpanId.ShouldBe(ReviewTraceIds.SpanId(run.Id, $"call:{verify.Id:D}:omitted"));
        Attr(rest, "antiphon.calls.omitted").ShouldBe(3L);
        Attr(rest, "gen_ai.usage.input_tokens").ShouldBe(30L);
        Attr(rest, "antiphon.cost_usd").ShouldBe(0.003d);
        trace.Spans.Sum(s => Has(s, "gen_ai.usage.input_tokens") ? (long)Attr(s, "gen_ai.usage.input_tokens") : 0L)
            .ShouldBe(run.Nodes.Sum(n => n.InputTokens));
    }

    [Test]
    public void Otlp_json_has_the_export_request_shape()
    {
        var (run, _) = SampleRun();
        var trace = ReviewTraceMapper.Map(run, Now);
        using var document = JsonDocument.Parse(ReviewTraceWriter.ToOtlpJson(trace));

        var resource = document.RootElement.GetProperty("resourceSpans")[0];
        resource.GetProperty("resource").GetProperty("attributes")[0].GetProperty("value").GetProperty("stringValue").GetString()
            .ShouldBe(ReviewTraceWriter.ServiceName);
        var scope = resource.GetProperty("scopeSpans")[0];
        scope.GetProperty("scope").GetProperty("name").GetString().ShouldBe(ReviewTraceWriter.ScopeName);
        var spans = scope.GetProperty("spans").EnumerateArray().ToList();
        spans.Count.ShouldBe(trace.Spans.Count);

        var root = spans[0];
        root.GetProperty("traceId").GetString().ShouldBe(run.Id.ToString("N"));
        root.TryGetProperty("parentSpanId", out _).ShouldBeFalse();
        root.GetProperty("kind").GetInt32().ShouldBe(1);
        root.GetProperty("startTimeUnixNano").GetString().ShouldBe(((T0 - DateTime.UnixEpoch).Ticks * 100).ToString());

        var reviewer = spans.Single(s => s.GetProperty("name").GetString() == "invoke_agent security");
        var tokens = reviewer.GetProperty("attributes").EnumerateArray()
            .Single(a => a.GetProperty("key").GetString() == "gen_ai.usage.input_tokens");
        tokens.GetProperty("value").GetProperty("intValue").GetString().ShouldBe("1000", "OTLP/JSON writes 64-bit integers as strings");
        reviewer.GetProperty("status").GetProperty("code").GetInt32().ShouldBe(1);
    }

    [Test]
    public void Jsonl_is_a_header_then_one_span_per_line()
    {
        var (run, _) = SampleRun();
        var trace = ReviewTraceMapper.Map(run, Now);
        var lines = ReviewTraceWriter.ToJsonLines(trace).Split('\n', StringSplitOptions.RemoveEmptyEntries);

        lines.Length.ShouldBe(trace.Spans.Count + 1);
        using (var header = JsonDocument.Parse(lines[0]))
        {
            header.RootElement.GetProperty("type").GetString().ShouldBe("trace");
            header.RootElement.GetProperty("schema").GetString().ShouldBe(ReviewTraceMapper.Schema);
            header.RootElement.GetProperty("runId").GetGuid().ShouldBe(run.Id);
        }
        foreach (var line in lines.Skip(1))
        {
            using var span = JsonDocument.Parse(line);
            span.RootElement.GetProperty("type").GetString().ShouldBe("span");
            span.RootElement.GetProperty("attributes").ValueKind.ShouldBe(JsonValueKind.Object);
        }
        using var reviewer = JsonDocument.Parse(lines.Single(l => l.Contains("\"invoke_agent security\"")));
        reviewer.RootElement.GetProperty("attributes").GetProperty("gen_ai.usage.output_tokens").GetInt64().ShouldBe(200);
    }

    [Test]
    public async Task Service_checks_the_format_and_the_viewer_scope()
    {
        var store = new InMemoryReviewStore();
        var (granted, _) = SampleRun(Granted);
        var (hidden, _) = SampleRun(Other);
        store.Runs.AddRange(granted, hidden);
        var completions = new ReviewCompletionSettings();
        completions.Providers["sonnet"] = new ReviewCompletionProvider { Dialect = ReviewCompletionDialects.AnthropicMessages };
        var service = new ReviewTraceExportService(store, Reads(store), Outsider, TimeProvider.System,
            Options.Create(new ReviewDecisionSettings()), Options.Create(completions));

        var otlp = await service.ExportAsync(granted.Id, null, CancellationToken.None);
        otlp.ContentType.ShouldBe("application/json");
        otlp.Content.ShouldContain("\"resourceSpans\"");
        otlp.Content.ShouldContain("\"stringValue\":\"anthropic\"", Case.Sensitive, "GH-131: the configured provider settings reach the export");
        (await service.ExportAsync(granted.Id, " JSONL ", CancellationToken.None)).ContentType.ShouldBe("application/x-ndjson");
        await Should.ThrowAsync<ValidationException>(() => service.ExportAsync(granted.Id, "xml", CancellationToken.None));
        await Should.ThrowAsync<MaskedNotFoundException>(() => service.ExportAsync(hidden.Id, "otlp", CancellationToken.None));
        await Should.ThrowAsync<MaskedNotFoundException>(() => service.ExportAsync(Guid.NewGuid(), "otlp", CancellationToken.None));
    }

    [Test]
    public void Provider_aliases_map_to_well_known_genai_names_and_keep_the_alias()
    {
        var (run, nodes) = SampleRun();
        nodes.Reviewer.Provider = "delegate-codex";
        var providers = new ReviewTraceProviderCatalog(new Dictionary<string, IReadOnlyList<ReviewTraceProviderHint>>
        {
            ["sonnet"] = [new ReviewTraceProviderHint(ReviewCompletionDialects.AnthropicMessages)],
        });
        var trace = ReviewTraceMapper.Map(run, Now, providers);

        var categorise = SpanOf(trace, nodes.Categorise);
        Attr(categorise, "gen_ai.provider.name").ShouldBe("openai", "an alias that already is a well-known value stays it");
        Attr(categorise, "antiphon.provider.alias").ShouldBe("openai");

        var reviewer = SpanOf(trace, nodes.Reviewer);
        Attr(reviewer, "gen_ai.provider.name").ShouldBe("openai", "a Codex delegate reviewer runs an OpenAI model");
        Attr(reviewer, "gen_ai.system").ShouldBe("openai");
        Attr(reviewer, "llm.provider").ShouldBe("openai");
        Attr(reviewer, "antiphon.provider.alias").ShouldBe("delegate-codex");

        var calls = trace.Spans.Where(s => s.ParentSpanId == SpanOf(trace, nodes.Prompt).SpanId).ToList();
        Attr(calls[0], "gen_ai.provider.name").ShouldBe("haiku", "an alias Antiphon cannot place stays the alias");
        Attr(calls[0], "antiphon.provider.alias").ShouldBe("haiku");
        Attr(calls[1], "gen_ai.provider.name").ShouldBe("anthropic", "a configured anthropic-messages provider");
        Attr(calls[1], "antiphon.provider.alias").ShouldBe("sonnet");

        // Without a catalog only the built-in names resolve.
        var plain = ReviewTraceMapper.Map(run, Now);
        Attr(SpanOf(plain, nodes.Reviewer), "gen_ai.provider.name").ShouldBe("openai");
        Attr(Named(plain, "chat sonnet"), "gen_ai.provider.name").ShouldBe("sonnet");
    }

    [Test]
    [Arguments("claude-cli", "anthropic")]
    [Arguments("codex-cli", "openai")]
    [Arguments("grok-cli", "x_ai")]
    [Arguments("delegate-claudecode", "anthropic")]
    [Arguments("delegate-codex", "openai")]
    [Arguments("delegate-grok", "x_ai")]
    [Arguments("delegate-opencode", "delegate-opencode")]
    [Arguments("delegate-raw", "delegate-raw")]
    [Arguments("Anthropic", "anthropic")]
    [Arguments("x_ai", "x_ai")]
    [Arguments("gcp.gemini", "gcp.gemini")]
    [Arguments("claude", "claude")]
    [Arguments("jev", "jev")]
    public void Unconfigured_alias_resolves_by_the_built_in_table(string alias, string expected)
    {
        ReviewTraceProviders.Resolve(alias, null).ShouldBe(expected);
        ReviewTraceProviderCatalog.Empty.Resolve(alias).ShouldBe(expected);
    }

    [Test]
    [Arguments("https://api.anthropic.com", "anthropic")]
    [Arguments("https://api.openai.com/v1", "openai")]
    [Arguments("https://api.x.ai/v1", "x_ai")]
    [Arguments("https://generativelanguage.googleapis.com/v1beta/openai", "gcp.gemini")]
    [Arguments("https://us-central1-aiplatform.googleapis.com/v1", "gcp.vertex_ai")]
    [Arguments("https://bedrock-runtime.us-east-1.amazonaws.com", "aws.bedrock")]
    [Arguments("https://contoso.openai.azure.com/openai", "azure.ai.openai")]
    [Arguments("https://contoso.services.ai.azure.com/models", "azure.ai.inference")]
    [Arguments("https://api.mistral.ai/v1", "mistral_ai")]
    [Arguments("https://api.deepseek.com", "deepseek")]
    [Arguments("https://api.groq.com/openai/v1", "groq")]
    [Arguments("https://API.OPENAI.COM/v1", "openai")]
    [Arguments("https://openrouter.ai/api/v1", null)]
    [Arguments("https://litellm.internal.example/v1", null)]
    [Arguments("https://api.openai.com.evil.example", null)]
    [Arguments("not a url", null)]
    [Arguments(null, null)]
    public void Base_url_host_names_the_vendor_only_for_its_own_api(string? baseUrl, string? expected) =>
        ReviewTraceProviders.ForBaseUrl(baseUrl).ShouldBe(expected);

    [Test]
    public void Configured_provider_resolves_by_dialect_profile_kind_and_base_url()
    {
        ReviewTraceProviders.ForHint(new(ReviewCompletionDialects.AnthropicMessages)).ShouldBe("anthropic");
        ReviewTraceProviders.ForHint(new(ReviewCompletionDialects.AnthropicMessages, "https://gateway.example/v1")).ShouldBe("anthropic");
        ReviewTraceProviders.ForHint(new(ReviewCompletionDialects.ClaudeCli)).ShouldBe("anthropic", "no profile is claude-code");
        ReviewTraceProviders.ForHint(new(ReviewCompletionDialects.ClaudeCli, CliProfile: "codex")).ShouldBe("openai");
        ReviewTraceProviders.ForHint(new(ReviewCompletionDialects.Delegation)).ShouldBe("anthropic", "no agent kind runs Claude Code");
        ReviewTraceProviders.ForHint(new(ReviewCompletionDialects.Delegation, AgentKind: AgentKind.Codex)).ShouldBe("openai");
        ReviewTraceProviders.ForHint(new(ReviewCompletionDialects.Delegation, AgentKind: AgentKind.Grok)).ShouldBe("x_ai");
        ReviewTraceProviders.ForHint(new(ReviewCompletionDialects.Delegation, AgentKind: AgentKind.OpenCode)).ShouldBeNull();
        ReviewTraceProviders.ForHint(new(ReviewCompletionDialects.OpenAiChat, "https://api.openai.com/v1")).ShouldBe("openai");
        ReviewTraceProviders.ForHint(new(ReviewCompletionDialects.OpenAiChat, "https://litellm.internal.example")).ShouldBeNull(
            "a proxy hides the upstream vendor");
        ReviewTraceProviders.ForHint(new(JevDialects.LiteLlmSystemOne, "https://litellm.internal.example")).ShouldBeNull();
        ReviewTraceProviders.ForHint(new(ReviewDecisionSettings.SeatDialect)).ShouldBeNull();
    }

    [Test]
    public void Catalog_from_the_default_settings_names_each_built_in_provider()
    {
        var decisions = new ReviewDecisionSettings();
        decisions.ApplyDefaults();
        var completions = new ReviewCompletionSettings();
        completions.ApplyDefaultProviders();
        var catalog = ReviewTraceProviderCatalog.From(decisions, completions);

        catalog.Resolve("anthropic").ShouldBe("anthropic");
        catalog.Resolve("haiku-delegate").ShouldBe("anthropic");
        catalog.Resolve("luna-delegate").ShouldBe("openai");
        catalog.Resolve("HAIKU-DELEGATE").ShouldBe("anthropic", "provider ids are case-insensitive, as the settings are");
        catalog.Resolve("litellm-chat").ShouldBe("litellm-chat", "the LiteLLM proxy has no vendor host");
        catalog.Resolve("jev").ShouldBe("jev");
        catalog.Resolve("haiku-seat").ShouldBe("haiku-seat", "a seat names no vendor; its model label is not read");
        catalog.Resolve("claude-cli").ShouldBe("anthropic", "built-in reviewer names still resolve");
    }

    [Test]
    public void An_alias_two_sections_disagree_on_stays_the_alias()
    {
        var decisions = new ReviewDecisionSettings();
        decisions.Providers["mixed"] = new ReviewDecisionProvider { Dialect = JevDialects.TypeSafeNative, BaseUrl = "https://api.openai.com/v1" };
        decisions.Providers["agreed"] = new ReviewDecisionProvider { Dialect = ReviewDecisionSettings.ClaudeCliDialect };
        decisions.Providers["claude-cli"] = new ReviewDecisionProvider { Dialect = ReviewDecisionSettings.ClaudeCliDialect, CliProfile = "codex" };
        var completions = new ReviewCompletionSettings();
        completions.Providers["mixed"] = new ReviewCompletionProvider { Dialect = ReviewCompletionDialects.AnthropicMessages };
        completions.Providers["agreed"] = new ReviewCompletionProvider { Dialect = ReviewCompletionDialects.AnthropicMessages };
        var catalog = ReviewTraceProviderCatalog.From(decisions, completions);

        catalog.Resolve("mixed").ShouldBe("mixed", "openai in one section, anthropic in the other: the alias stays");
        catalog.Resolve("agreed").ShouldBe("anthropic");
        catalog.Resolve("claude-cli").ShouldBe("openai", "a configured provider outranks the built-in reviewer name");
    }

    [Test]
    [Arguments("anthropic", "anthropic")]
    [Arguments("openai", "openai")]
    [Arguments("x_ai", "xai")]
    [Arguments("mistral_ai", "mistralai")]
    [Arguments("gcp.gemini", "google")]
    [Arguments("gcp.vertex_ai", "google")]
    [Arguments("aws.bedrock", "aws")]
    [Arguments("azure.ai.openai", "azure")]
    [Arguments("deepseek", "deepseek")]
    [Arguments("my-alias", "my-alias")]
    public void OpenInference_provider_uses_its_own_names(string providerName, string expected) =>
        ReviewTraceProviders.ToOpenInference(providerName).ShouldBe(expected);

    private const string Granted = "https://github.example/api/v3/|1";
    private const string Other = "https://github.example/api/v3/|2";
    private static readonly ReviewViewer Outsider = new("outsider", null, [], new HashSet<string>(StringComparer.Ordinal) { Granted });

    private static ReviewReadScope Reads(IReviewStore store) => new(store,
        Options.Create(new ReviewSettings { Auth = { Mode = ReviewAuthModes.GitHub } }),
        new CodeHostRouter([], Options.Create(new ReviewCodeHostSettings())));

    private sealed record SampleNodes(
        ReviewNodeExecution Intake,
        ReviewNodeExecution Categorise,
        ReviewNodeExecution FanOut,
        ReviewNodeExecution Reviewer,
        ReviewNodeExecution Prompt,
        ReviewNodeExecution Verify);

    private static (ReviewRun Run, SampleNodes Nodes) SampleRun(string repositoryKey = Granted)
    {
        var runId = Guid.NewGuid();
        var intake = Node(runId, "intake", ReviewNodeKind.Code, 1, 0, 1);
        var categorise = Node(runId, "categorise", ReviewNodeKind.Decision, 2, 1, 2);
        categorise.Provider = "openai";
        categorise.Model = "gpt-mini";
        categorise.InputTokens = 300;
        categorise.OutputTokens = 40;
        categorise.CostUsd = 0.01m;
        categorise.CostBasis = "actual";
        categorise.OutputJson = """{"changeKind":"feature","categories":["api"]}""";
        var fanOut = Node(runId, "review", ReviewNodeKind.FanOut, 3, 2, 10);
        var reviewer = Node(runId, "reviewer", ReviewNodeKind.Agent, 4, 2, 9, "security");
        reviewer.Provider = "claude";
        reviewer.Model = "claude-opus";
        reviewer.Transport = ReviewTransport.Seat;
        reviewer.InputTokens = 1000;
        reviewer.OutputTokens = 200;
        reviewer.CostUsd = 0.5m;
        reviewer.CostBasis = "api-equivalent";
        reviewer.OutputJson = ReviewWalk.ToJson(new ReviewerOutput([], [], "clean", [], null, 2));
        var prompt = Node(runId, "summarise", ReviewNodeKind.Prompt, 5, 10, 13);
        prompt.InputTokens = 500;
        prompt.OutputTokens = 50;
        prompt.OutputJson = ReviewWalk.ToJson(new PromptOutput(new Dictionary<string, string> { ["title"] = "ok" },
        [
            new PromptAttempt("haiku", "timeout", "haiku", 200, 0, 0m, "actual", 1000),
            new PromptAttempt("sonnet", "ok", "sonnet", 300, 50, 0.02m, "actual", 2000),
        ]));
        var verify = Node(runId, "verify", ReviewNodeKind.Completion, 6, 13, null);
        verify.Status = ReviewNodeStatus.Running;

        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "octo/repo", ProviderRepositoryKey = repositoryKey, PrNumber = 7,
            Title = "change", AuthorLogin = "octocat", BaseSha = "base", HeadSha = "head", CreatedAt = T0,
        };
        var run = new ReviewRun
        {
            Id = runId, SubjectId = subject.Id, Subject = subject, Status = ReviewRunStatus.Running, Stage = ReviewStage.Verify,
            StartedAt = T0, UpdatedAt = T0.AddMinutes(13), CostUsd = 0.53m,
            Iterations = [new ReviewIteration { Id = Guid.NewGuid(), RunId = runId, Iteration = 1, Round = 1, Trigger = "opened", StartedAt = T0 }],
            Nodes = [intake, categorise, fanOut, reviewer, prompt, verify],
            Gates =
            [
                new ReviewGate
                {
                    Id = Guid.NewGuid(), RunId = runId, Kind = ReviewGateKind.ReviewGate, Iteration = 1, OpenedAt = T0.AddMinutes(1),
                    DecidedAt = T0.AddMinutes(2), Decision = ReviewGateDecision.Approve, DecidedBy = "octocat",
                },
            ],
        };
        return (run, new SampleNodes(intake, categorise, fanOut, reviewer, prompt, verify));
    }

    private static ReviewNodeExecution Node(Guid runId, string nodeId, ReviewNodeKind kind, int sequence, int startMinute, int? endMinute,
        string? item = null) => new()
    {
        Id = Guid.NewGuid(), RunId = runId, NodeId = nodeId, Iteration = 1, Sequence = sequence, Kind = kind,
        Status = ReviewNodeStatus.Succeeded, ItemKey = item, Summary = $"{nodeId} done",
        StartedAt = T0.AddMinutes(startMinute), CompletedAt = endMinute is { } end ? T0.AddMinutes(end) : null,
    };

    private static ReviewTraceSpan SpanOf(ReviewTrace trace, ReviewNodeExecution node) =>
        trace.Spans.Single(s => s.Attributes.Any(a => a.Key == "antiphon.node.execution_id" && (string)a.Value == node.Id.ToString()));

    private static ReviewTraceSpan Named(ReviewTrace trace, string name) => trace.Spans.Single(s => s.Name == name);

    private static bool Has(ReviewTraceSpan span, string key) => span.Attributes.Any(a => a.Key == key);

    private static object Attr(ReviewTraceSpan span, string key) => span.Attributes.Single(a => a.Key == key).Value;
}
