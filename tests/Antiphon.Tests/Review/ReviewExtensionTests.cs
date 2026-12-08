using System.Net;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public sealed class ReviewExtensionTests
{
    [Test]
    public async Task Bundled_path_check_is_discovered_without_a_backend_and_keeps_repository_admission()
    {
        var clients = new FakeClient("{}", "GET");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Review:Extensions:path_check:Repositories:0"] = "repo-1",
            ["Review:Extensions:path_check:AllowTest"] = "true",
        }).Build();
        using var registry = new HttpReviewExtensionRegistry(configuration, clients);
        var descriptor = registry.List("repo-1").ShouldHaveSingleItem();
        descriptor.Kind.ShouldBe("builtin");
        descriptor.InputSchema.ShouldNotBeNull();
        descriptor.TestEnabled.ShouldBeTrue();
        registry.List("other").ShouldHaveSingleItem().TestEnabled.ShouldBeFalse();

        ReviewExtensionSteps.TryBind("""ext.path_check({"path":"config/example.pem"})""", out var name, out var arguments)
            .ShouldBeTrue();
        (await registry.InvokeAsync(name, Request("other") with { Arguments = arguments }, CancellationToken.None))
            .Status.ShouldBe("not-enabled");
        var result = await registry.InvokeAsync(name, Request("repo-1") with { Arguments = arguments }, CancellationToken.None);
        result.Status.ShouldBe("ok");
        result.Evidence!.Findings!.ShouldHaveSingleItem().File.ShouldBe("config/example.pem");
        result.Evidence.Decision.ShouldBe("needs-human");
        clients.Calls.ShouldBe(0);
    }

    [Test]
    [Arguments("""{"findings":[{"severity":"major","file":"src/a.cs","line":2,"message":"Check the call","ruleId":"X1"}],"decision":"needs-human"}""", "ok")]
    [Arguments("""{"findings":[{"severity":"urgent","file":"src/a.cs","line":2,"message":"Check the call","ruleId":"X1"}]}""", "invalid-output")]
    [Arguments("""{"decision":"allow"}""", "invalid-output")]
    public async Task Validates_the_typed_review_contract(string response, string status)
    {
        using var registry = Registry(response, out _, contract: "review");
        var result = await registry.InvokeAsync("catalog", Request("repo-1"), CancellationToken.None);
        result.Status.ShouldBe(status);
        if (status == "ok")
        {
            result.Evidence!.Decision.ShouldBe("needs-human");
            result.Evidence.Findings!.Single().Line.ShouldBe(2);
        }
    }

    [Test]
    public async Task Shared_calls_keep_argument_types_and_cache_by_name_and_arguments()
    {
        using var registry = Registry("true", out var client, method: "POST");
        using var services = new ServiceCollection().AddSingleton<IReviewExtensionRegistry>(registry).BuildServiceProvider();
        var workflow = ReviewWorkflowYaml.Parse("""
            workflow: extensions
            version: 1
            nodes:
              catalog:
                kind: extension
                run: ext.catalog
            edges: []
            """);
        var walk = new ReviewWalk(services, null!, null!, new ReviewRun { GitHubRepositoryKey = "repo-1" },
            new ReviewIteration { Iteration = 1 }, workflow, TimeProvider.System);
        ReviewExtensionSteps.TryBind("""ext.catalog({"value":42,"active":true})""", out var name, out var arguments).ShouldBeTrue();
        ReviewExtensionSteps.TryBind("""ext.catalog({"active":true,"value":42})""", out _, out var reordered).ShouldBeTrue();

        var first = await ReviewExtensionSteps.CallAsync(walk, name, arguments, CancellationToken.None);
        var second = await ReviewExtensionSteps.CallAsync(walk, name, reordered, CancellationToken.None);
        first.Status.ShouldBe("ok");
        first.CacheHit.ShouldBeFalse();
        second.CacheHit.ShouldBeTrue();
        second.ArgumentsHash.ShouldBe(first.ArgumentsHash);
        client.Calls.ShouldBe(1);
        using var sent = JsonDocument.Parse(client.Body!);
        sent.RootElement.GetProperty("arguments").GetProperty("value").GetInt32().ShouldBe(42);
    }

    [Test]
    public async Task Template_placeholder_keeps_nested_JSON_and_resolves_review_references()
    {
        var workflow = new WorkflowDefinition("extensions", 1, [], [], []);
        var run = new ReviewRun { Subject = new ReviewSubject { Title = "ABC-123" } };
        using var services = new ServiceCollection().BuildServiceProvider();
        var walk = new ReviewWalk(services, null!, null!, run, new ReviewIteration(), workflow, TimeProvider.System);
        var (state, _) = await ReviewStateTemplate.RenderAsync(
            """Ticket: {{ ext.catalog({"title":{"$ref":"pr.title"}}) }}.""",
            new Dictionary<string, Func<CancellationToken, Task<string>>>(), CancellationToken.None, expression =>
            {
                ReviewExtensionSteps.TryBind(expression, out _, out var arguments).ShouldBeTrue();
                ReviewExtensionSteps.ResolveReferences(walk, arguments);
                return _ => Task.FromResult(arguments["title"].GetString()!);
            });
        state.ShouldBe("Ticket: ABC-123.");
    }

    [Test]
    public async Task Input_schema_and_test_permission_use_repository_admission()
    {
        using var registry = Registry("{}", out var client, method: "POST", allowTest: true,
            inputSchema: """{"type":"object","required":["service"]}""");
        registry.List("repo-1").Single(entry => entry.Name == "catalog").TestEnabled.ShouldBeTrue();
        registry.List("other").Single(entry => entry.Name == "catalog").TestEnabled.ShouldBeFalse();
        registry.List(null).Single(entry => entry.Name == "catalog").InputSchema.ShouldNotBeNull();
        (await registry.InvokeAsync("catalog", Request("repo-1"), CancellationToken.None)).Status.ShouldBe("input-schema-mismatch");
        client.Calls.ShouldBe(0);
    }

    [Test]
    public async Task Extension_posts_named_inputs_and_review_context()
    {
        var workflow = ReviewWorkflowYaml.Parse("""
            workflow: extensions
            version: 1
            nodes:
              source:
                kind: extension
                run: ext.source
              catalog:
                kind: extension
                run: ext.catalog
                inputs: [source]
            edges:
              - source -> catalog
            """);
        ReviewWorkflowValidator.Validate(workflow).Diagnostics
            .Where(diagnostic => diagnostic.Field == "inputs").ShouldBeEmpty();
        var registry = Registry("{}", out var client, method: "POST");
        using var services = new ServiceCollection().AddSingleton<IReviewExtensionRegistry>(registry).BuildServiceProvider();
        var source = new ReviewNodeExecution
        {
            NodeId = "source", Kind = ReviewNodeKind.Extension, Iteration = 1, Sequence = 1,
            Status = ReviewNodeStatus.Succeeded,
            OutputJson = ReviewWalk.ToJson(new ReviewExtensionOutput("source", "previous-hash", 0, "ok",
                JsonSerializer.SerializeToElement(new { ticket = "ABC-123" }))),
        };
        var row = new ReviewNodeExecution { NodeId = "catalog", Kind = ReviewNodeKind.Extension, Iteration = 1, Sequence = 2 };
        var run = new ReviewRun { GitHubRepositoryKey = "repo-1", GitHubPrNumber = 42, Round = 2, Nodes = [source, row] };
        var iteration = new ReviewIteration { Iteration = 1, BaseSha = "base", HeadSha = "head" };
        var walk = new ReviewWalk(services, null!, null!, run, iteration, workflow, TimeProvider.System);
        var node = workflow.Node("catalog")!;
        var result = await ReviewWorkflowSteps.Resolve(node)!.Run(walk, node, row, CancellationToken.None);

        result.Kind.ShouldBe(NodeResultKind.Succeeded);
        var output = result.Output.ShouldBeOfType<ReviewExtensionOutput>();
        using var body = JsonDocument.Parse(client.Body!);
        var args = body.RootElement.GetProperty("arguments");
        args.GetRawText().ShouldBe("""{"source":[{"ticket":"ABC-123"}]}""");
        output.ArgumentsHash.ShouldBe(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(args.GetRawText()))));
        body.RootElement.GetProperty("context").GetRawText().ShouldBe(
            """{"repositoryKey":"repo-1","pullRequest":42,"baseSha":"base","headSha":"head","round":2}""");
    }

    [Test]
    [Arguments("""{"team":"payments"}""", "ok", false)]
    [Arguments("invalid JSON", "invalid-output", true)]
    [Arguments("""{"team":42}""", "schema-mismatch", true)]
    public async Task Registered_extension_output_reaches_prompt_evidence(string response, string status, bool usedDefault)
    {
        var workflow = ReviewWorkflowYaml.Parse("""
            workflow: extensions
            version: 1
            nodes:
              catalog:
                kind: extension
                run: ext.catalog
                onFailure: default
                defaultValue: '{"team":"payments"}'
              prompt:
                kind: prompt
                inputs: [catalog]
                prompt: "Use {{input.catalog}}."
                outputSchema: {summary: string}
            edges:
              - catalog -> prompt
            """);
        ReviewWorkflowValidator.Validate(workflow).Diagnostics
            .Where(diagnostic => diagnostic.Severity == WorkflowDiagnosticSeverity.Error && diagnostic.NodeIds.Contains("catalog"))
            .ShouldBeEmpty();

        using var registry = Registry(response, out var client,
            schema: """{"type":"object","properties":{"team":{"type":"string"}},"required":["team"]}""");
        using var services = new ServiceCollection().AddSingleton<IReviewExtensionRegistry>(registry)
            .AddSingleton(Options.Create(new ReviewPolicySettings())).BuildServiceProvider();
        var row = new ReviewNodeExecution { NodeId = "catalog", Kind = ReviewNodeKind.Extension, Iteration = 1, Sequence = 1 };
        var run = new ReviewRun { GitHubRepositoryKey = "repo-1", Nodes = [row] };
        var walk = new ReviewWalk(services, null!, null!, run, new ReviewIteration { Iteration = 1 }, workflow, TimeProvider.System);
        var node = workflow.Node("catalog")!;
        var result = await ReviewWorkflowSteps.Resolve(node)!.Run(walk, node, row, CancellationToken.None);

        result.Kind.ShouldBe(NodeResultKind.Succeeded);
        var output = result.Output.ShouldBeOfType<ReviewExtensionOutput>();
        output.Extension.ShouldBe("catalog");
        output.Status.ShouldBe(status);
        output.UsedDefault.ShouldBe(usedDefault);
        output.ArgumentsHash.Length.ShouldBe(64);
        client.Calls.ShouldBe(1);

        row.Status = ReviewNodeStatus.Succeeded;
        row.OutputJson = ReviewWalk.ToJson(output);
        var prompt = new ReviewNodeExecution { NodeId = "prompt", Iteration = 1, Sequence = 2 };
        var request = ReviewPromptInputs.BuildRequest(walk, prompt, ["catalog"], "Use {{input.catalog}}.");
        request.Inputs.Single().Body.ShouldBe("""{"team":"payments"}""");
    }

    [Test]
    public async Task Cached_calls_are_partitioned_by_arguments_and_context()
    {
        using var registry = Registry("{}", out var client, method: "POST", cacheSeconds: "60");
        var input = Request("repo-1") with { Arguments = new Dictionary<string, JsonElement>
        {
            ["ticket"] = JsonSerializer.SerializeToElement("ABC-123"),
        } };
        (await registry.InvokeAsync("catalog", input, CancellationToken.None)).CacheHit.ShouldBeFalse();
        (await registry.InvokeAsync("catalog", input, CancellationToken.None)).CacheHit.ShouldBeTrue();
        var newHead = input with { Context = input.Context with { HeadSha = "new" } };
        (await registry.InvokeAsync("catalog", newHead, CancellationToken.None)).CacheHit.ShouldBeFalse();
        var newArguments = input with { Arguments = new Dictionary<string, JsonElement>
        {
            ["ticket"] = JsonSerializer.SerializeToElement("ABC-456"),
        } };
        (await registry.InvokeAsync("catalog", newArguments, CancellationToken.None)).CacheHit.ShouldBeFalse();
        client.Calls.ShouldBe(3);
    }

    [Test]
    [Arguments("other-repo", "catalog.example.invalid", "not-enabled")]
    [Arguments("repo-1", "other.example.invalid", "invalid-configuration")]
    public async Task Disallowed_call_never_creates_a_request(string repo, string allowedHost, string expected)
    {
        var registry = Registry("{}", out var client, allowedHost);
        (await registry.InvokeAsync("catalog", Request(repo), CancellationToken.None)).Status.ShouldBe(expected);
        client.Calls.ShouldBe(0);
    }

    [Test]
    public async Task Invalid_and_oversized_responses_are_rejected()
    {
        using var malformed = Registry("not JSON", out var client, cacheSeconds: "60");
        (await malformed.InvokeAsync("catalog", Request("repo-1"), CancellationToken.None)).Status.ShouldBe("invalid-output");
        (await malformed.InvokeAsync("catalog", Request("repo-1"), CancellationToken.None)).Status.ShouldBe("invalid-output");
        client.Calls.ShouldBe(2);
        using var oversized = Registry(new string('x', HttpReviewExtensionRegistry.MaxResponseBytes + 1), out _);
        (await oversized.InvokeAsync("catalog", Request("repo-1"), CancellationToken.None)).Status.ShouldBe("response-too-large");
    }

    private static ReviewExtensionRequest Request(string repositoryKey) =>
        new(new Dictionary<string, JsonElement>(), new(repositoryKey, null, null, null, 1));

    [Test]
    public async Task Registered_backend_is_resolved_and_uses_repository_and_schema_checks()
    {
        var workflow = ReviewWorkflowYaml.Parse("""
            workflow: extensions
            version: 1
            nodes:
              catalog:
                kind: extension
                run: ext.catalog
            """);
        var backend = new FakeBackend();
        using var registry = Registry("{}", out var http, schema: """{"type":"string"}""",
            kind: backend.Kind, backend: backend);
        using var disabled = Registry("{}", out _, kind: backend.Kind);
        registry.ResolveKind("catalog").ShouldBe("mcp");
        disabled.ResolveKind("catalog").ShouldBeNull();

        var validation = ReviewWorkflowValidator.Validate(workflow, name => ReviewWorkflowSteps.Find(name)?.Contract,
            resolveExtensionKind: disabled.ResolveKind);
        validation.Diagnostics.ShouldContain(diagnostic => diagnostic.Field == "run");
        (await registry.InvokeAsync("catalog", Request("other-repo"), CancellationToken.None)).Status.ShouldBe("not-enabled");
        backend.Calls.ShouldBe(0);
        (await registry.InvokeAsync("catalog", Request("repo-1"), CancellationToken.None)).Status.ShouldBe("schema-mismatch");
        backend.Calls.ShouldBe(1);
        http.Calls.ShouldBe(0);
    }

    [Test]
    [Arguments("""{"owners":["team"]}""", "ok", 1)]
    [Arguments("""{"owners":[42]}""", "schema-mismatch", 2)]
    [Arguments("""{"owners":["team"],"extra":true}""", "schema-mismatch", 2)]
    [Arguments("{}", "schema-mismatch", 2)]
    public async Task Only_responses_matching_the_schema_are_cached(string response, string expected, int calls)
    {
        using var registry = Registry(response, out var client, cacheSeconds: "60", schema: """
            {"type":"object","required":["owners"],"additionalProperties":false,
             "properties":{"owners":{"type":"array","items":{"type":"string"}}}}
            """);
        var first = await registry.InvokeAsync("catalog", Request("repo-1"), CancellationToken.None);
        var second = await registry.InvokeAsync("catalog", Request("repo-1"), CancellationToken.None);
        first.Status.ShouldBe(expected);
        second.Status.ShouldBe(expected);
        second.CacheHit.ShouldBe(expected == "ok");
        client.Calls.ShouldBe(calls);
    }

    [Test]
    [Arguments("""{"properties":{"team":{"$ref":"https://schema.example.invalid/team"}}}""")]
    [Arguments("""{"type":42}""")]
    [Arguments("{")]
    public async Task Invalid_schema_prevents_dispatch(string schema)
    {
        using var registry = Registry("{}", out var client, schema: schema);
        (await registry.InvokeAsync("catalog", Request("repo-1"), CancellationToken.None)).Status
            .ShouldBe("invalid-configuration");
        client.Calls.ShouldBe(0);
    }

    private static HttpReviewExtensionRegistry Registry(string response, out FakeClient client,
        string allowedHost = "catalog.example.invalid", string method = "GET", string cacheSeconds = "0",
        string? schema = null, string kind = "http", IReviewExtensionBackend? backend = null,
        string? contract = null, string? inputSchema = null, bool allowTest = false)
    {
        client = new FakeClient(response, method);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Review:ExtensionAllowedHosts:0"] = allowedHost,
            ["Review:Extensions:catalog:Kind"] = kind,
            ["Review:Extensions:catalog:Method"] = method,
            ["Review:Extensions:catalog:CacheSeconds"] = cacheSeconds,
            ["Review:Extensions:catalog:Schema"] = schema,
            ["Review:Extensions:catalog:InputSchema"] = inputSchema,
            ["Review:Extensions:catalog:ResultContract"] = contract,
            ["Review:Extensions:catalog:AllowTest"] = allowTest.ToString(),
            ["Review:Extensions:catalog:Url"] = "https://catalog.example.invalid/team",
            ["Review:Extensions:catalog:Repositories:0"] = "repo-1",
        }).Build();
        return new(configuration, client, backend is null ? [] : [backend]);
    }

    private sealed class FakeBackend : IReviewExtensionBackend
    {
        public string Kind => "mcp";
        public int Calls { get; private set; }

        public Task<ReviewExtensionResult> InvokeAsync(string name, ReviewExtensionRequest request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new ReviewExtensionResult("ok", JsonSerializer.SerializeToElement(42)));
        }
    }

    private sealed class FakeClient(string response, string method) : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls { get; private set; }
        public string? Body { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            request.Method.Method.ShouldBe(method);
            request.RequestUri!.Host.ShouldBe("catalog.example.invalid");
            if (request.Content is not null)
                Body = await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response) };
        }
    }
}
