using System.Net;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Agents;

[Category("Integration")]
public class SessionRunnerGenerationWireTests
{
    [Test]
    public async Task A_generation_bearing_launch_posts_acceptedStartedAt_and_maps_the_echo()
    {
        var sessionId = Guid.NewGuid();
        var generation = SessionGeneration.Normalize(DateTime.UtcNow);
        HttpRequestMessage? posted = null;
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/capabilities")
                return Json(Capabilities([RunnerCapabilityFeatures.SessionGenerationV1]));
            posted = request;
            return Json(new RunnerSessionDto(
                sessionId, 1, DateTime.UtcNow, "Running", null, "", 0, AcceptedStartedAt: generation));
        });
        var client = Client(handler);

        var launched = await client.StartAsync(sessionId, Spec(generation), CancellationToken.None);

        launched.AcceptedStartedAt.ShouldBe(generation);
        posted.ShouldNotBeNull();
        posted!.RequestUri!.AbsolutePath.ShouldBe("/sessions");
        var body = await posted.Content!.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        var written = DateTime.Parse(doc.RootElement.GetProperty("acceptedStartedAt").GetString()!);
        SessionGeneration.Equal(written, generation).ShouldBeTrue();
    }

    [Test]
    public async Task A_launch_response_without_the_echoed_generation_is_refused()
    {
        var sessionId = Guid.NewGuid();
        var generation = SessionGeneration.Normalize(DateTime.UtcNow);
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/capabilities" => Json(Capabilities([RunnerCapabilityFeatures.SessionGenerationV1])),
            "/sessions" => Json(new RunnerSessionDto(sessionId, 1, DateTime.UtcNow, "Running", null, "", 0)),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var client = Client(handler);

        var error = await Should.ThrowAsync<ConflictException>(() =>
            client.StartAsync(sessionId, Spec(generation), CancellationToken.None));
        error.Code.ShouldBe(SessionGeneration.NotEchoed);
        handler.Requests.Count(r => r.RequestUri!.AbsolutePath == "/sessions").ShouldBe(1);
    }

    [Test]
    [Arguments("features-null")]
    [Arguments("features-without-token")]
    public async Task A_runner_without_sessionGenerationV1_refuses_a_generation_bearing_launch_and_attach_before_any_POST(
        string shape)
    {
        IReadOnlyList<string>? features = shape == "features-null" ? null : ["herdr-attach"];
        var sessionId = Guid.NewGuid();
        var generation = SessionGeneration.Normalize(DateTime.UtcNow);
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/capabilities" => Json(Capabilities(features)),
            _ => Json(new RunnerSessionDto(sessionId, 1, DateTime.UtcNow, "Running", null, "", 0)),
        });
        var client = Client(handler);

        await Should.ThrowAsync<RunnerCapabilityMismatchException>(() =>
            client.StartAsync(sessionId, Spec(generation), CancellationToken.None));
        handler.Requests.Select(r => r.RequestUri!.AbsolutePath).ShouldBe(["/capabilities"]);

        handler.Requests.Clear();
        var attachClient = Client(handler);
        await Should.ThrowAsync<RunnerCapabilityMismatchException>(() =>
            attachClient.AttachHerdrAsync(new HerdrAttachRequest(
                sessionId, "pane", "claude", "claude", 1, "none", AcceptedStartedAt: generation),
                CancellationToken.None));
        handler.Requests.Select(r => r.RequestUri!.AbsolutePath).ShouldBe(["/capabilities"]);
    }

    [Test]
    [Arguments("mismatch-200")]
    [Arguments("404")]
    public async Task KillGeneration_posts_the_expected_generation_and_never_falls_back(string shape)
    {
        var sessionId = Guid.NewGuid();
        var generation = SessionGeneration.Normalize(DateTime.UtcNow);
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/capabilities")
                return Json(Capabilities([RunnerCapabilityFeatures.SessionGenerationV1]));
            if (request.RequestUri!.AbsolutePath.EndsWith("/kill-generation", StringComparison.Ordinal))
            {
                if (shape == "404")
                    return new HttpResponseMessage(HttpStatusCode.NotFound)
                    {
                        Content = new StringContent("""{"type":"not_found","detail":"missing"}""", Encoding.UTF8, "application/problem+json"),
                    };
                return Json(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Mismatch, generation));
            }

            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });
        var client = Client(handler);

        if (shape == "404")
        {
            await Should.ThrowAsync<RunnerProblemException>(() =>
                client.KillGenerationAsync(sessionId, generation, CancellationToken.None));
        }
        else
        {
            var result = await client.KillGenerationAsync(sessionId, generation, CancellationToken.None);
            result.Killed.ShouldBeFalse();
            result.Outcome.ShouldBe(KillGenerationOutcomes.Mismatch);
        }

        handler.Requests.ShouldNotContain(r => r.RequestUri!.AbsolutePath.EndsWith("/kill", StringComparison.Ordinal)
            && !r.RequestUri.AbsolutePath.EndsWith("/kill-generation", StringComparison.Ordinal));
        handler.Requests.ShouldContain(r => r.RequestUri!.AbsolutePath.EndsWith($"/sessions/{sessionId:D}/kill-generation", StringComparison.Ordinal));
    }

    [Test]
    public async Task C2834_Only_an_explicit_detach_request_opts_in_on_the_generation_route()
    {
        var id = Guid.NewGuid();
        var generation = SessionGeneration.Normalize(DateTime.UtcNow);
        var handler = new StubHandler(_ => Json(new RunnerKillGenerationResult(id, false, KillGenerationOutcomes.Mismatch)));
        var client = Client(handler);
        await client.KillGenerationAsync(id, generation, default);
        await client.StopGenerationAsync(id, new RunnerKillGenerationRequest(generation, DetachLegacyAttachment: true), default);

        handler.Requests.Count.ShouldBe(2);
        foreach (var request in handler.Requests)
            request.RequestUri!.AbsolutePath.ShouldBe($"/sessions/{id:D}/kill-generation");
        using var strict = JsonDocument.Parse(await handler.Requests[0].Content!.ReadAsStringAsync());
        strict.RootElement.TryGetProperty("detachLegacyAttachment", out _).ShouldBeFalse();
        using var stop = JsonDocument.Parse(await handler.Requests[1].Content!.ReadAsStringAsync());
        stop.RootElement.GetProperty("detachLegacyAttachment").GetBoolean().ShouldBeTrue();
        stop.RootElement.GetProperty("expectedAcceptedStartedAt").GetDateTime().ShouldBe(generation);
    }

    [Test]
    public async Task C514_Conditional_transport_never_falls_back_to_raw_input()
    {
        var sessionId = Guid.NewGuid();
        var generation = SessionGeneration.Normalize(DateTime.UtcNow);
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/capabilities" => Json(Capabilities(null)),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var client = Client(handler);
        var result = await client.SendConditionalInputAsync(
            sessionId,
            new RunnerConditionalInputRequest(generation, 1, "\u001b"),
            CancellationToken.None);
        result.Outcome.ShouldBe(ConditionalInputOutcomes.Unsupported);
        handler.Requests.ShouldNotContain(r => r.RequestUri!.AbsolutePath.EndsWith("/input", StringComparison.Ordinal)
            && !r.RequestUri.AbsolutePath.Contains("conditional-input", StringComparison.Ordinal));
    }

    [Test]
    public async Task A_null_sessions_body_lists_as_empty_and_required_reads_still_throw()
    {
        var sessionId = Guid.NewGuid();
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("null", Encoding.UTF8, "application/json"),
        });
        var client = Client(handler);

        (await client.ListAsync(CancellationToken.None)).ShouldBeEmpty();
        handler.Requests.Select(r => r.RequestUri!.AbsolutePath).ShouldBe(["/sessions"]);

        await Should.ThrowAsync<InvalidOperationException>(() => client.GetAsync(sessionId, CancellationToken.None));
        await Should.ThrowAsync<InvalidOperationException>(() => client.GetBufferAsync(sessionId, CancellationToken.None));
        await Should.ThrowAsync<InvalidOperationException>(() => client.GetTranscriptAsync(sessionId, CancellationToken.None));
    }

    [Test]
    public async Task C514_Lost_conditional_reply_is_unknown()
    {
        var sessionId = Guid.NewGuid();
        var generation = SessionGeneration.Normalize(DateTime.UtcNow);
        var handler = new StubHandler(_ => throw new HttpRequestException("lost"));
        var client = Client(handler);
        var result = await client.SendConditionalInputAsync(
            sessionId,
            new RunnerConditionalInputRequest(generation, 1, "\u001b"),
            CancellationToken.None);
        result.Outcome.ShouldBe(ConditionalInputOutcomes.Unknown);
    }

    private static AgentLaunchSpec Spec(DateTime generation) =>
        new("fake", AgentKind.ClaudeCode, "cmd", [], new Dictionary<string, string>(), Path.GetTempPath(), 120, 30,
            AcceptedStartedAt: generation);

    private static SessionRunnerHttpClient Client(StubHandler handler) =>
        new(new HttpClient(handler), new StubFactory(),
            Options.Create(new SessionRunnerSettings { BaseUrl = "http://runner.test" }));

    private static RunnerCapabilitiesDto Capabilities(IReadOnlyList<string>? features) =>
        new("InboxConhost", "inbox", "test", false, Features: features);

    private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)), Encoding.UTF8, "application/json"),
    };

    private sealed class StubFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(response(request));
        }
    }
}
