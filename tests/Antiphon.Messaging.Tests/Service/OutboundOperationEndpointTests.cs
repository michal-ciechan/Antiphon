using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Antiphon.Messaging.Service;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Messaging.Tests.Service;

[Category("Integration")]
public sealed class OutboundOperationEndpointTests
{
    [Test]
    public async Task Manual_provider_confirmation_requires_operator_credentials_and_audits_the_decision()
    {
        const string path = "/api/channels/outbound-operations/confirm";
        const string id = "fixture/0/1";
        const string admittedId = "fixture/0/2";
        const string actor = "on-call";
        const string reason = "Verified native acceptance in the original conversation";
        const string nativeId = "22";
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var tokenPath = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(tokenPath, token);
            await using var harness = await EfInboxReceiptStoreTests.StoreHarness.CreateAsync();
            using var scope = harness.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MessagingDbContext>();
            db.GatewayOutboundOperations.AddRange(
                new GatewayOutboundOperation { Id = id, Channel = "telegram", ConversationId = "11",
                    State = OutboundOperationState.Uncertain, StartedAt = DateTimeOffset.UtcNow },
                new GatewayOutboundOperation { Id = admittedId, Channel = "telegram", ConversationId = "11",
                    State = OutboundOperationState.Admitted, StartedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var builder = WebApplication.CreateBuilder();
            KestrelLoopback.ListenEphemeral(builder.WebHost);
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                { [$"OutboundRecovery:Operators:{actor}:TokenPath"] = tokenPath });
            var options = scope.ServiceProvider.GetRequiredService<DbContextOptions<MessagingDbContext>>();
            builder.Services.AddScoped(_ => new MessagingDbContext(options));
            builder.Services.AddSingleton(harness.Store);
            await using var app = builder.Build();
            OutboundOperationEndpoints.Map(app);
            await app.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri(KestrelLoopback.BoundUrl(app)) };

            object Body(string operationId) => new { operationId, channel = "telegram", conversationId = "11",
                providerMessageId = nativeId, reason };

            using var unauthorized = await http.PostAsJsonAsync(path, Body(id));
            unauthorized.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            var untouched = await db.GatewayOutboundOperations.AsNoTracking().SingleAsync(o => o.Id == id);
            untouched.State.ShouldBe(OutboundOperationState.Uncertain);
            untouched.AcceptedAt.ShouldBeNull();

            http.DefaultRequestHeaders.Add("X-Antiphon-Operator", actor);
            http.DefaultRequestHeaders.Add("X-Antiphon-Operator-Token", token);
            using var admitted = await http.PostAsJsonAsync(path, Body(admittedId));
            admitted.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            using var confirmed = await http.PostAsJsonAsync(path, Body(id));
            confirmed.StatusCode.ShouldBe(HttpStatusCode.NoContent);
            var row = await db.GatewayOutboundOperations.AsNoTracking().SingleAsync(o => o.Id == id);
            row.State.ShouldBe(OutboundOperationState.Confirmed);
            row.ProviderMessageId.ShouldBe(nativeId);
            row.AcceptedAt.ShouldNotBeNull();
            using var repeated = await http.PostAsJsonAsync(path, Body(id));
            repeated.StatusCode.ShouldBe(HttpStatusCode.Conflict);

            // Query by durable schema as the pre-fix witness also runs before the audit table exists.
            var decisions = await db.Database.SqlQuery<AuditProjection>($"""
                SELECT "Actor", "Reason", "ProviderMessageId", "RecordedAt" FROM "GatewayOutboundOperatorDecisions"
                WHERE "OperationId" = {id}
                """).ToListAsync();
            var audit = decisions.ShouldHaveSingleItem();
            audit.Actor.ShouldBe(actor);
            audit.Reason.ShouldBe(reason);
            audit.ProviderMessageId.ShouldBe(nativeId);
            audit.RecordedAt.ShouldBe(row.AcceptedAt.Value);
        }
        finally
        {
            File.Delete(tokenPath);
        }
    }

    private sealed record AuditProjection(string Actor, string Reason, string ProviderMessageId, DateTimeOffset RecordedAt);
}
