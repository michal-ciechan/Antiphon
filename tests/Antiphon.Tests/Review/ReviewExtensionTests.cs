using System.Net;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public sealed class ReviewExtensionTests
{
    [Test]
    public async Task Registered_extension_output_reaches_prompt_evidence()
    {
        var workflow = ReviewWorkflowYaml.Parse("""
            workflow: extensions
            version: 1
            nodes:
              catalog:
                kind: extension
                run: ext.catalog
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

        var registry = Registry("""{"team":"payments"}""", out var client);
        using var services = new ServiceCollection().AddSingleton<IReviewExtensionRegistry>(registry).BuildServiceProvider();
        var row = new ReviewNodeExecution { NodeId = "catalog", Kind = ReviewNodeKind.Extension, Iteration = 1, Sequence = 1 };
        var run = new ReviewRun { GitHubRepositoryKey = "repo-1", Nodes = [row] };
        var walk = new ReviewWalk(services, null!, run, new ReviewIteration { Iteration = 1 }, workflow, TimeProvider.System);
        var node = workflow.Node("catalog")!;
        var result = await ReviewWorkflowSteps.Resolve(node)!.Run(walk, node, row, CancellationToken.None);

        result.Kind.ShouldBe(NodeResultKind.Succeeded);
        var output = result.Output.ShouldBeOfType<ReviewExtensionOutput>();
        output.Extension.ShouldBe("catalog");
        output.Status.ShouldBe("ok");
        output.ArgumentsHash.Length.ShouldBe(64);
        client.Calls.ShouldBe(1);

        row.Status = ReviewNodeStatus.Succeeded;
        row.OutputJson = ReviewWalk.ToJson(output);
        var prompt = new ReviewNodeExecution { NodeId = "prompt", Iteration = 1, Sequence = 2 };
        var request = ReviewPromptInputs.BuildRequest(walk, prompt, ["catalog"], "Use {{input.catalog}}.");
        request.Inputs.Single().Body.ShouldBe("""{"team":"payments"}""");
    }

    [Test]
    [Arguments("other-repo", "catalog.example.invalid", "not-enabled")]
    [Arguments("repo-1", "other.example.invalid", "invalid-configuration")]
    public async Task Disallowed_call_never_creates_a_request(string repo, string allowedHost, string expected)
    {
        var registry = Registry("{}", out var client, allowedHost);
        (await registry.InvokeAsync("catalog", repo, CancellationToken.None)).Status.ShouldBe(expected);
        client.Calls.ShouldBe(0);
    }

    [Test]
    public async Task Invalid_and_oversized_responses_are_rejected()
    {
        var malformed = Registry("not JSON", out _);
        (await malformed.InvokeAsync("catalog", "repo-1", CancellationToken.None)).Status.ShouldBe("invalid-output");
        var oversized = Registry(new string('x', HttpReviewExtensionRegistry.MaxResponseBytes + 1), out _);
        (await oversized.InvokeAsync("catalog", "repo-1", CancellationToken.None)).Status.ShouldBe("response-too-large");
    }

    private static HttpReviewExtensionRegistry Registry(string response, out FakeClient client,
        string allowedHost = "catalog.example.invalid")
    {
        client = new FakeClient(response);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Review:ExtensionAllowedHosts:0"] = allowedHost,
            ["Review:Extensions:catalog:Kind"] = "http",
            ["Review:Extensions:catalog:Url"] = "https://catalog.example.invalid/team",
            ["Review:Extensions:catalog:Repositories:0"] = "repo-1",
        }).Build();
        return new(configuration, client);
    }

    private sealed class FakeClient(string response) : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            request.Method.ShouldBe(HttpMethod.Get);
            request.RequestUri!.Host.ShouldBe("catalog.example.invalid");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response) });
        }
    }
}
