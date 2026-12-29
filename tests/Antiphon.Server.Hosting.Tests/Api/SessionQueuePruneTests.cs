using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Api;

/// <summary>CARD-2878 at the route: who may empty a session's queue in one call, and what the answers carry.</summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
[ClassDataSource<AbandonWebAppFactory>(Shared = SharedType.PerTestSession)]
public sealed class SessionQueuePruneTests(AbandonWebAppFactory factory)
{
    [Test]
    public async Task Only_the_session_itself_or_the_operator_prunes()
    {
        var (session, token) = await SeedAsync(2);
        var (_, foreign) = await SeedAsync(1);
        foreach (var header in new (string, string)?[] { null, (AgentTaskEndpoints.TokenHeader, foreign), (OperatorTokenFile.Header, "wrong") })
        {
            using var refused = await PruneAsync(session, header, new { });
            refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }

        var own = await PreviewAsync(session, (AgentTaskEndpoints.TokenHeader, token));
        own.GetProperty("count").GetInt32().ShouldBe(2);
        var confirm = own.GetProperty("confirm").GetString();
        await AddAsync(session, 3, m => m.CreatedAt = DateTime.UtcNow);
        using (var done = await PruneAsync(session, (AgentTaskEndpoints.TokenHeader, token), new { confirm, reason = "read them elsewhere" }))
            done.StatusCode.ShouldBe(HttpStatusCode.OK, await done.Content.ReadAsStringAsync());
        using var client = factory.CreateClient();
        var canceled = await client.GetFromJsonAsync<JsonElement>($"/api/sessions/{session}/messages/canceled");
        canceled.GetProperty("messages").EnumerateArray().Select(m => (m.GetProperty("body").GetString(), m.GetProperty("record").GetString()))
            .ShouldAllBe(m => m.Item1!.StartsWith("note ")
                && m.Item2!.EndsWith($"2 waiting note(s) canceled by session {session:D}. Reason: read them elsewhere"));
        canceled.GetProperty("messages").GetArrayLength().ShouldBe(2);
        (await client.GetFromJsonAsync<JsonElement>($"/api/sessions/{session}/messages/canceled?unread=true"))
            .GetProperty("messages").GetArrayLength().ShouldBe(0, "they are about no task");
        (await client.GetFromJsonAsync<JsonElement>($"/api/sessions/{session}/messages")).GetProperty("messages").GetArrayLength().ShouldBe(1);
    }

    [Test]
    public async Task The_operator_is_told_what_changed_and_then_prunes()
    {
        var (session, _) = await SeedAsync(3);
        (string, string)? operatorToken = (OperatorTokenFile.Header, factory.OperatorToken);
        var preview = await PreviewAsync(session, operatorToken);
        await using (var scope = factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().SessionQueuedMessages
                .Where(m => m.AgentSessionId == session && m.Sequence == 1).ExecuteDeleteAsync();

        string? confirm;
        using (var refused = await PruneAsync(session, operatorToken, new { confirm = preview.GetProperty("confirm").GetString(), reason = "stale" }))
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            var problem = await refused.Content.ReadFromJsonAsync<JsonElement>();
            problem.GetProperty("code").GetString().ShouldBe("queue_prune_changed");
            problem.GetProperty("preview").GetProperty("count").GetInt32().ShouldBe(2);
            confirm = problem.GetProperty("preview").GetProperty("confirm").GetString();
        }
        using var done = await PruneAsync(session, operatorToken, new { confirm, reason = "stale" });
        done.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var client = factory.CreateClient();
        (await client.GetFromJsonAsync<JsonElement>($"/api/sessions/{session}/messages/canceled")).GetProperty("messages")[0]
            .GetProperty("record").GetString()!.ShouldContain("(operator token)");
    }

    private async Task<JsonElement> PreviewAsync(Guid session, (string, string)? header)
    {
        using var response = await PruneAsync(session, header, new { });
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task<HttpResponseMessage> PruneAsync(Guid session, (string Name, string Value)? header, object body)
    {
        using var client = factory.CreateClient();
        if (header is { } h) client.DefaultRequestHeaders.Add(h.Name, h.Value);
        return await client.PostAsJsonAsync($"/api/sessions/{session}/messages/prune", body);
    }

    private async Task<(Guid Session, string Token)> SeedAsync(int notes)
    {
        var (token, hash) = AgentTaskService.NewToken();
        var session = new AgentSession
        {
            Id = Guid.NewGuid(), DefinitionName = "fake", AgentKind = AgentKind.ClaudeCode, Status = SessionStatus.Stopped,
            CreatedAt = DateTime.UtcNow, StartedAt = DateTime.UtcNow, Cwd = factory.TestRoot, DelegationTokenHash = hash,
        };
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.AgentSessions.Add(session);
            await db.SaveChangesAsync();
        }
        for (var n = 1; n <= notes; n++) await AddAsync(session.Id, n, _ => { });
        return (session.Id, token);
    }

    private async Task AddAsync(Guid session, long sequence, Action<SessionQueuedMessage> shape)
    {
        var row = new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = session, Sequence = sequence, Origin = QueuedMessageOrigin.System,
            Body = $"note {sequence}", CreatedAt = DateTime.UtcNow.AddDays(-3), Status = QueuedMessageStatus.Pending,
        };
        shape(row);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.SessionQueuedMessages.Add(row);
        await db.SaveChangesAsync();
    }
}
