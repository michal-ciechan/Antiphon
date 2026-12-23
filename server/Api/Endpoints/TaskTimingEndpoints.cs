using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Files;
using Antiphon.Server.Infrastructure.Security;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Api.Endpoints;

public static class TaskTimingEndpoints
{
    public static void MapTaskTimingEndpoints(this WebApplication app)
    {
        app.MapPost("/api/agent-tasks/{id:guid}/timing", async (Guid id, HttpContext http, TaskTimingStore store,
            TimeProvider clock, CancellationToken ct) =>
        {
            using var budget = Deadline(clock, ct, TaskTimingInput.ReadSeconds);
            var token = budget.Token;
            var owner = await store.AuthenticateAsync(http.Request.Headers[AgentTaskEndpoints.TokenHeader], token);
            if (owner.Id != id) throw new ForbiddenException("Wrong timing task.");
            if (http.Request.ContentLength is not (> 0 and <= TaskPhase.MaxBytes)) throw TaskTimingInput.Invalid();
            var body = new byte[http.Request.ContentLength.Value];
            await http.Request.Body.ReadExactlyAsync(body, token);
            var status = await TaskTimingInput.AcceptAsync(store, owner, body, http.Request.Headers["X-Timing-Digest"], false, token);
            if (status == "truncated") throw new ConflictException("Timing summary capacity reached.", "timing_truncated");
            return Results.Ok(new { status });
        });

        app.MapPost("/api/agent-tasks/{id:guid}/timing/import/{digest}", async (Guid id, string digest,
            HttpContext http, TaskTimingStore store, IOptions<CheckpointReceiptSettings> settings,
            IOptions<PhoneHomeRunnerSettings> credentials, TimeProvider clock, CancellationToken ct) =>
        {
            OperatorCredential.Require(http, credentials.Value, "Import requires operator authentication.", readExistingOnly: true);
            using var budget = Deadline(clock, ct, TaskTimingInput.ReadSeconds);
            var token = budget.Token;
            var root = settings.Value.StorageRoot;
            if (!TaskPhase.Hash(digest) || !Path.IsPathFullyQualified(root)) throw TaskTimingInput.Invalid();
            var path = Path.Combine(root, "timing", id.ToString("D"), digest);
            var staged = !File.Exists(path) && File.Exists(path + ".pending");
            if (staged) path += ".pending";
            var owner = await store.OwnerAsync(id, token);
            byte[] bytes;
            try
            {
                bytes = await new ChannelReplyAttachmentReader().ReadAttachmentAsync(path, [root], TaskPhase.MaxBytes, token);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            { throw TaskTimingInput.Invalid(); }
            var status = await TaskTimingInput.AcceptAsync(store, owner, bytes, digest, true, token, staged);
            if (status == "truncated") throw new ConflictException("Timing summary capacity reached.", "timing_truncated");
            return Results.Ok(new { status });
        });

        app.MapGet("/api/agent-tasks/{id}/timing", async (string id, HttpContext http, TaskTimingStore store,
            IOptions<PhoneHomeRunnerSettings> credentials, TimeProvider clock, CancellationToken ct) =>
        {
            using var budget = Deadline(clock, ct, 3);
            var scope = await ReadScopeAsync(http, store, credentials.Value, budget.Token);
            return Results.Ok(await store.TaskAsync(id, scope, budget.Token));
        });
        app.MapGet("/api/timing/phases", async (DateTimeOffset since, string? project, int? offset, int? limit,
            HttpContext http, TaskTimingStore store, IOptions<PhoneHomeRunnerSettings> credentials,
            TimeProvider clock, CancellationToken ct) =>
        {
            using var budget = Deadline(clock, ct, 3);
            var scope = await ReadScopeAsync(http, store, credentials.Value, budget.Token);
            return Results.Ok(await store.TopAsync(scope, project, since, offset ?? 0, limit ?? 10, budget.Token));
        });
    }

    private static async Task<TimingScope> ReadScopeAsync(HttpContext http, TaskTimingStore store,
        PhoneHomeRunnerSettings credentials, CancellationToken ct)
    {
        if (http.Request.Headers.ContainsKey(OperatorTokenFile.Header))
        {
            OperatorCredential.Require(http, credentials, "Invalid operator credential.", readExistingOnly: true);
            return new(true, null);
        }
        var owner = await store.AuthenticateAsync(http.Request.Headers[AgentTaskEndpoints.TokenHeader], ct);
        return new(false, owner.ProjectId);
    }

    internal static ExecutionBudget Deadline(TimeProvider clock, CancellationToken ct, int seconds) =>
        new(clock.GetUtcNow().AddSeconds(seconds), clock, ct);
}
