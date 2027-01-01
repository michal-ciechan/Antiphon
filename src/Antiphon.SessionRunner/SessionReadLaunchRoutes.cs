using System.Text;
using Antiphon.Agents.Pty;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>Shared production routes, also hosted on isolated loopback by wire tests.</summary>
public static class SessionReadLaunchRoutes
{
    public static void MapSessionGetRoute(this WebApplication app)
    {
        app.MapGet("/sessions/{id:guid}", async (Guid id, SessionRunnerRuntime runtime, CancellationToken ct) =>
            Results.Ok(await runtime.GetAsync(id, ct)));
    }

    public static void MapSessionTranscriptRoute(this WebApplication app)
    {
        app.MapGet("/sessions/{id:guid}/task-transcripts/{taskId:guid}", (Guid id, Guid taskId, SessionRunnerRuntime runtime) =>
            Results.Ok(runtime.GetTaskTranscriptRanges(id, taskId)));
        app.MapPost("/sessions/{id:guid}/task-transcripts/read", async (Guid id, RunnerTranscriptRangeRequest request, SessionRunnerRuntime runtime, CancellationToken ct) =>
            await runtime.ReadTaskTranscriptRangeAsync(id, request, ct) is { } page ? Results.Ok(page) : Results.NotFound());
        app.MapGet("/sessions/{id:guid}/transcript", (Guid id, HttpRequest request, SessionRunnerRuntime runtime) =>
            Transcript(runtime.GetTranscript(id, TranscriptSinceQuery(request), TranscriptStreamQuery(request),
                paged: request.Query[TranscriptPage.QueryName] == "1")));
    }

    // CARD-1764. A missing or unreadable cursor is zero: the full transcript.
    internal static long TranscriptSinceQuery(HttpRequest request) =>
        long.TryParse(request.Query[TranscriptSince.SinceName].ToString(), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var since) ? since : 0;

    internal static string? TranscriptStreamQuery(HttpRequest request) =>
        request.Query[TranscriptSince.StreamName].Count == 1 ? request.Query[TranscriptSince.StreamName].ToString() : null;

    public static IResult Buffer(RunnerBufferDto dto) =>
        Results.Json(dto, RunnerReadJson.Use(RunnerReadJson.HttpBuffer));

    public static IResult Snapshot(RunnerSnapshotDto dto) =>
        Results.Json(dto, RunnerReadJson.Use(RunnerReadJson.HttpSnapshot));

    public static IResult Transcript(RunnerTranscriptDto dto) =>
        Results.Json(dto, RunnerReadJson.Use(RunnerReadJson.HttpTranscript));

    public static void MapSessionObservationRoutes(this IEndpointRouteBuilder app)
    {
        app.MapGet("/sessions/{id:guid}/buffer", (Guid id, HttpRequest request, SessionRunnerRuntime runtime) =>
            Conditional(runtime.ReadBuffer(id, IfNoneMatch(request)), Buffer));

        // CARD-1365: a herdr pane.read past its deadline stays 503 herdr_unreachable.
        app.MapGet("/sessions/{id:guid}/snapshot", async (
                Guid id, HttpRequest request, SessionRunnerRuntime runtime, CancellationToken cancellationToken) =>
            Conditional(await runtime.ReadSnapshotAsync(id, IfNoneMatch(request), cancellationToken,
                screenOnly: request.Query["screenOnly"] == "true"), Snapshot))
            .AddEndpointFilter(HerdrUnreachable);
    }

    internal static string? IfNoneMatch(HttpRequest request) =>
        request.Headers.IfNoneMatch.Count == 0 ? null : request.Headers.IfNoneMatch.ToString();

    internal static IResult Conditional<T>(PtyRead<T> read, Func<T, IResult> ok) where T : class =>
        read.NotModified
            ? new PtyNotModifiedResult(read.ETag ?? throw new InvalidOperationException("A conditional read is missing its ETag."))
            : read.ETag is null ? ok(read.Body!) : new PtyETagResult(read.ETag, ok(read.Body!));

    public static async ValueTask<object?> HerdrUnreachable(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (Exception ex) when (IHerdrRunnerBackend.IsUnavailable(ex))
        {
            return Results.Problem(
                title: "Herdr unreachable",
                detail: ex.Message,
                statusCode: StatusCodes.Status503ServiceUnavailable,
                type: HerdrProblemTypes.Unreachable);
        }
    }

    private sealed class PtyETagResult(string token, IResult inner) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.ETag = PtyObservationMatch.Quote(token);
            await inner.ExecuteAsync(httpContext);
        }
    }

    private sealed class PtyNotModifiedResult(string token) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.ETag = PtyObservationMatch.Quote(token);
            httpContext.Response.StatusCode = StatusCodes.Status304NotModified;
            return Task.CompletedTask;
        }
    }

    // CARD-0101: an unknown session id is routine (a caller racing a session's end, a stale id from
    // before a restart) - it must answer 404, not crash the request pipeline with an unhandled
    // KeyNotFoundException out of SessionRunnerRuntime.GetSession. Narrow on purpose: this is the ONLY
    // exception type every session-lookup endpoint throws for "not found" today, so mapping anything
    // wider as a 404 would hide a real bug. Unmapped faults stay a separate 500 below.
    internal const string UnhandledExceptionProblemType = "runner_unhandled_exception";

    public static void UseRunnerExceptionMapping(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            try
            {
                await next(context);
            }
            catch (KeyNotFoundException ex)
            {
                app.Logger.LogInformation("404: {Message}", ex.Message);
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                await context.Response.WriteAsJsonAsync(new { error = ex.Message });
            }
            catch (VerificationCustodyException ex)
            {
                await Results.Problem(title: ex.Code, type: ex.Code, statusCode: StatusCodes.Status409Conflict)
                    .ExecuteAsync(context);
            }
            catch (Exception ex) when (IHerdrRunnerBackend.IsResultUnknown(ex))
            {
                await Results.Problem(title: "Herdr result unknown", detail: ex.Message,
                        type: HerdrProblemTypes.ResultUnknown, statusCode: StatusCodes.Status504GatewayTimeout)
                    .ExecuteAsync(context);
            }
            catch (SessionIdentityClosedException ex)
            {
                // CARD-1153 A-3: a certified never-created id refuses every later creation; not retryable.
                await Results.Problem(title: RunnerAbsenceEvidence.ClosedIdentityProblemType, detail: ex.Message,
                        type: RunnerAbsenceEvidence.ClosedIdentityProblemType, statusCode: StatusCodes.Status409Conflict)
                    .ExecuteAsync(context);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // An unmapped launch failure was an empty 500. Name the exception type and send
                // only its message, redacted and clipped. The stack stays in this log line.
                // Cancellation still propagates, and a response that has already started is rethrown.
                var detail = CommandLineDisclosure.ForProblemDetail(ex.Message);
                // Do not pass ex: the default formatter appends ex.ToString(), which would put the
                // raw message (and any instructions argv still in it) back into the runner log.
                app.Logger.LogError("{Failure}", RedactedFailureLog(ex));
                if (context.Response.HasStarted)
                    throw;
                context.Response.Clear();
                await Results.Problem(
                        title: ex.GetType().FullName,
                        detail: detail,
                        statusCode: StatusCodes.Status500InternalServerError,
                        type: UnhandledExceptionProblemType)
                    .ExecuteAsync(context);
            }
        });
    }

    private static string RedactedFailureLog(Exception ex)
    {
        var sb = new StringBuilder();
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (sb.Length > 0)
                sb.Append(" ---> ");
            sb.Append(current.GetType().FullName)
                .Append(": ")
                .Append(CommandLineDisclosure.ForProblemDetail(current.Message))
                .Append(Environment.NewLine)
                .Append(current.StackTrace);
        }

        return sb.ToString();
    }

    public static void MapSessionLaunchRoute(this WebApplication app)
    {
        app.MapPost("/sessions", async (
            RunnerLaunchRequest request,
            SessionRunnerRuntime runtime,
            HttpContext context,
            CancellationToken cancellationToken) =>
        {
            try
            {
                // GitHub #395: a working directory inside a direct workspace slot starts only while that slot is leased.
                return await DirectWorkspaceSlotLaunchGate.StartAsync(context.RequestServices.GetService<DirectWorkspaceSlotHost>(), request.Cwd,
                    async () =>
                    {
                        var session = await runtime.StartAsync(request, cancellationToken);
                        return Results.Created($"/sessions/{session.SessionId}", session);
                    }, cancellationToken);
            }
            catch (UnsupportedTranscriptFormatException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (GrokRulesLaunchException ex)
            {
                return GrokRulesProblemMapper.Map(ex);
            }
            catch (Exception ex) when (ICodexRunnerBackend.IsLaunchRefusal(ex))
            {
                return ICodexRunnerBackend.MapLaunchRefusal(ex);
            }
            catch (GrokRulesTransportException ex)
            {
                return Results.Problem(title: ex.Code, detail: ex.Message, statusCode: ex.StatusCode, type: ex.Code);
            }
            catch (Exception ex) when (IHerdrRunnerBackend.IsLaunchRefusal(ex))
            {
                return IHerdrRunnerBackend.MapLaunchRefusal(ex);
            }
            catch (RunnerPlatformLaunchException ex)
            {
                return Results.Problem(title: ex.Code, detail: ex.Message, statusCode: ex.StatusCode, type: ex.Code);
            }
            catch (UnixPtyArgvException ex)
            {
                return Results.Problem(title: ex.Code, detail: ex.Message, statusCode: 409, type: ex.Code);
            }
        });
    }

    public static void MapPlatformConstrainedLaunchRoute(this WebApplication app)
    {
        app.MapPost("/sessions/platform-constrained", async (
            RunnerLaunchRequest request,
            SessionRunnerRuntime runtime,
            HttpContext context,
            CancellationToken cancellationToken) =>
        {
            if (!RunnerPlatformWire.IsSpecific(request.RequiredPlatform))
            {
                return Results.Problem(
                    title: RunnerPlatformLaunchGuard.Invalid,
                    detail: "A platform-constrained launch requires requiredPlatform windows or linux.",
                    statusCode: 409,
                    type: RunnerPlatformLaunchGuard.Invalid);
            }

            try
            {
                return await DirectWorkspaceSlotLaunchGate.StartAsync(context.RequestServices.GetService<DirectWorkspaceSlotHost>(), request.Cwd,
                    async () =>
                    {
                        var session = await runtime.StartAsync(request, cancellationToken);
                        return Results.Created($"/sessions/{session.SessionId}", session);
                    }, cancellationToken);
            }
            catch (UnsupportedTranscriptFormatException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (GrokRulesLaunchException ex)
            {
                return GrokRulesProblemMapper.Map(ex);
            }
            catch (Exception ex) when (ICodexRunnerBackend.IsLaunchRefusal(ex))
            {
                return ICodexRunnerBackend.MapLaunchRefusal(ex);
            }
            catch (GrokRulesTransportException ex)
            {
                return Results.Problem(title: ex.Code, detail: ex.Message, statusCode: ex.StatusCode, type: ex.Code);
            }
            catch (Exception ex) when (IHerdrRunnerBackend.IsLaunchRefusal(ex))
            {
                return IHerdrRunnerBackend.MapLaunchRefusal(ex);
            }
            catch (RunnerPlatformLaunchException ex)
            {
                return Results.Problem(title: ex.Code, detail: ex.Message, statusCode: ex.StatusCode, type: ex.Code);
            }
            catch (UnixPtyArgvException ex)
            {
                return Results.Problem(title: ex.Code, detail: ex.Message, statusCode: 409, type: ex.Code);
            }
        });
    }
}
