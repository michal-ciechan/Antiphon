using System.Text.Json;
using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Api;

/// <summary>
/// GitHub #203: a 404 for an unknown route (a Prometheus scrape of an unmapped /metrics, a guessed API path) is one
/// information line naming the method and path, with no stack trace. The JSON 404 body from #180 is unchanged, and every
/// other client error keeps its warning with the exception.
/// </summary>
[Category("Unit")]
public sealed class RouteNotFoundLoggingTests
{
    [Test]
    public async Task An_unknown_route_is_one_information_line_with_method_and_path_and_no_stack_trace()
    {
        var logger = new RecordingLogger<ExceptionMiddleware>();
        var (context, body) = Context();

        await new ExceptionMiddleware(_ => throw new RouteNotFoundException("get", "/metrics"), logger).InvokeAsync(context);

        var entry = logger.Entries.ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Information);
        entry.Exception.ShouldBeNull();
        entry.State["Method"].ShouldBe("GET");
        entry.State["Path"].ShouldBe("/metrics");
        entry.Message.ShouldStartWith("No route GET /metrics: 404 route_not_found. TraceId: ");
        entry.Message.ShouldNotContain("\n");

        context.Response.StatusCode.ShouldBe(StatusCodes.Status404NotFound);
        context.Response.ContentType.ShouldBe("application/problem+json");
        using var problem = await Problem(body);
        problem.RootElement.GetProperty("code").GetString().ShouldBe(RouteNotFoundException.RouteNotFoundCode);
        problem.RootElement.GetProperty("detail").GetString()!.ShouldStartWith("No API route GET /metrics.");
        problem.RootElement.GetProperty("agentGuide").GetString().ShouldBe(RouteNotFoundException.AgentGuidePath);
        problem.RootElement.GetProperty("traceId").GetString().ShouldNotBeNullOrEmpty();
    }

    [Test]
    public async Task A_refused_key_and_other_client_errors_keep_the_warning_with_the_exception()
    {
        foreach (var exception in new Exception[]
                 {
                     // BYOA: a key whose route table refuses an unknown route is 403 route_not_found (#180), still a warning.
                     new RouteNotFoundException("GET", "/api/no-such-route", StatusCodes.Status403Forbidden),
                     new NotFoundException("Card", 41),
                 })
        {
            var logger = new RecordingLogger<ExceptionMiddleware>();
            var (context, _) = Context();

            await new ExceptionMiddleware(_ => throw exception, logger).InvokeAsync(context);

            var entry = logger.Entries.ShouldHaveSingleItem();
            entry.Level.ShouldBe(LogLevel.Warning);
            entry.Exception.ShouldBeSameAs(exception);
        }
    }

    private static (DefaultHttpContext Context, MemoryStream Body) Context()
    {
        var context = new DefaultHttpContext();
        var body = new MemoryStream();
        context.Response.Body = body;
        return (context, body);
    }

    private static async Task<JsonDocument> Problem(MemoryStream body)
    {
        body.Position = 0;
        return await JsonDocument.ParseAsync(body);
    }
}
