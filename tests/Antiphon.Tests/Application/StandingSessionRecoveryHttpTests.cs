using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Tests.Agents;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Security;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[NotInParallel]
[ClassDataSource<StandingRecoveryWebAppFactory>(Shared = SharedType.PerClass)]
public class StandingSessionRecoveryHttpTests(StandingRecoveryWebAppFactory factory)
{
    [Test]
    public async Task History_and_start_preserve_wire_contract_and_revalidate_eligibility()
    {
        // CARD-1002: -Repeat reuses this PerClass host. A leftover adapter stays Started,
        // and the one-create guard would reject the next launch.
        factory.ResetAdapter();
        using var client = factory.CreateClient();
        Guid agentId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = DateTime.UtcNow.AddHours(-1);
            var agent = new Agent { Id = Guid.NewGuid(), Name = "HTTP recovery", Slug = $"http-{Guid.NewGuid():N}",
                Kind = AgentKind.ClaudeCode, WorkingDirectory = factory.RecoveryRoot, CreatedAt = now, UpdatedAt = now };
            agentId = agent.Id;
            db.Agents.Add(agent);
            for (var i = 0; i < 2; i++) db.AgentSessions.Add(new AgentSession { Id = Guid.NewGuid(), StandingAgentId = agentId,
                DefinitionName = "fake", AgentKind = AgentKind.ClaudeCode, Cwd = agent.WorkingDirectory,
                Status = SessionStatus.Stopped, CreatedAt = now, StartedAt = now, LastSeenAt = now });
            db.AgentSessions.Add(new AgentSession { Id = Guid.NewGuid(), StandingAgentId = Guid.NewGuid(),
                DefinitionName = "fake", AgentKind = AgentKind.ClaudeCode, Cwd = agent.WorkingDirectory,
                Status = SessionStatus.Stopped, CreatedAt = now, StartedAt = now, LastSeenAt = now });
            await db.SaveChangesAsync();
        }
        using var first = await client.GetAsync($"/api/agents/{agentId}/sessions?take=1");
        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        var page = await first.Content.ReadFromJsonAsync<JsonElement>();
        var row = page.GetProperty("items").EnumerateArray().ShouldHaveSingleItem();
        row.GetProperty("ownershipEvidence").GetString().ShouldBe("Stamped");
        row.TryGetProperty("delegationTokenHash", out _).ShouldBeFalse();
        row.TryGetProperty("env", out _).ShouldBeFalse();
        var id = row.GetProperty("id").GetGuid();
        var next = await client.GetFromJsonAsync<JsonElement>($"/api/agents/{agentId}/sessions?take=1&before={page.GetProperty("nextBefore").GetString()}");
        next.GetProperty("items").EnumerateArray().ShouldHaveSingleItem().GetProperty("id").GetGuid().ShouldNotBe(id);
        next.GetProperty("nextBefore").ValueKind.ShouldBe(JsonValueKind.Null);
        row.GetProperty("eligible").GetBoolean().ShouldBeTrue();
        foreach (var body in new object[] { new { fresh = true, resumeSessionId = id },
            new { fresh = true, retryContinuity = true }, new { resumeSessionId = id, retryContinuity = true } })
        {
            using var refused = await client.PostAsJsonAsync($"/api/agents/{agentId}/start", body);
            refused.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        }
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.Agents.FindAsync(agentId))!.PersistentSessionId.ShouldBeNull();
            (await db.AgentSessions.FindAsync(id))!.Status = SessionStatus.Starting;
            await db.SaveChangesAsync();
        }
        using (var stale = await client.PostAsJsonAsync($"/api/agents/{agentId}/start", new { resumeSessionId = id }))
        {
            stale.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            (await stale.Content.ReadAsStringAsync()).ShouldContain("standing_resume_target_active");
        }
        factory.Adapter.Started.ShouldBeFalse();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.AgentSessions.FindAsync(id))!.Status = SessionStatus.Stopped;
            await db.SaveChangesAsync();
        }
        using (var accepted = await client.PostAsJsonAsync($"/api/agents/{agentId}/start", new { resumeSessionId = id, remoteControl = false }))
        {
            accepted.StatusCode.ShouldBe(HttpStatusCode.OK);
            var detail = await accepted.Content.ReadFromJsonAsync<JsonElement>();
            detail.GetProperty("id").GetGuid().ShouldBe(agentId);
            detail.GetProperty("persistentSessionId").GetString().ShouldBe(id.ToString("D"));
        }
        await factory.Services.GetRequiredService<AgentSessionLaunchQueue>().WaitForIdleAsync(TimeSpan.FromSeconds(20), default);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.AgentSessions.CountAsync(s => s.StandingAgentId == agentId)).ShouldBe(2);
            var held = (await db.AgentSupervisionStates.FindAsync(agentId))!;
            held.ContinuitySessionId.ShouldBe(id);
            held.ContinuityReason.ShouldBe(StandingContinuityReason.NativeSessionMissing);
            (await db.AgentSessions.FindAsync(id))!.RestartFailureKind.ShouldBe(RestartFailureKind.ContinuityUnavailable);
        }
        factory.Adapter.StartedArgs.ShouldContain("--resume");
        factory.Adapter.StartedArgs.ShouldNotContain("--session-id");
        factory.Adapter.Killed.ShouldBeTrue(); factory.Adapter.Disposed.ShouldBeTrue();
    }

    /// <summary>CARD-2787: an agent can reach this API, so the risk of a second live process needs the operator's credential.</summary>
    [Test]
    [Arguments("start", "{\"acceptUnverifiedRunner\":true}")]
    [Arguments("start", "{\"fresh\":true,\"acceptUnverifiedRunner\":true}")]
    [Arguments("attach-herdr", "{\"paneId\":\"p\",\"acceptUnverifiedRunner\":true}")]
    public async Task Accepting_an_unverified_runner_needs_the_operator_credential(string route, string body)
    {
        using var client = factory.CreateClient();
        // The credential is checked before the agent is looked up, so an unknown agent shows both answers.
        async Task<(HttpStatusCode Status, string Text)> SendAsync(string json, string? token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/agents/{Guid.NewGuid()}/{route}")
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            };
            if (token is not null)
                request.Headers.TryAddWithoutValidation(OperatorTokenFile.Header, token);
            using var response = await client.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        foreach (var token in new[] { null, "wrong" })
        {
            var refused = await SendAsync(body, token);
            refused.Status.ShouldBe(HttpStatusCode.Forbidden);
            refused.Text.ShouldContain("operator_token_required");
        }
        (await SendAsync(body, OperatorTokenFile.ReadOrCreate(factory.OperatorTokenPath))).Status.ShouldBe(HttpStatusCode.NotFound);
        (await SendAsync(body.Replace("true}", "false}"), null)).Status.ShouldBe(HttpStatusCode.NotFound);
    }
}

public sealed class StandingRecoveryWebAppFactory : AntiphonWebAppFactory
{
    public string RecoveryRoot { get; } = Path.Combine(Path.GetTempPath(), $"c466-http-{Guid.NewGuid():N}");
    private readonly CaseAdapter _case = new();
    internal FakeAgentProtocolAdapter Adapter => _case.Adapter;

    /// <summary>CARD-1002: one fresh adapter and a reset one-create guard for this case.</summary>
    public void ResetAdapter() => _case.Reset();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        Directory.CreateDirectory(RecoveryRoot);
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agents:DefaultDefinition"] = "http-claude",
            ["Agents:Definitions:http-claude:Kind"] = "ClaudeCode",
            ["Agents:Definitions:http-claude:Exe"] = AgentControlServiceFixture.FixtureExecutable
        }));
    }
    protected override void ApplyTestOverrides(IServiceCollection services)
    {
        // Both boundaries are in-memory fakes; Program retains its production-runner guard.
        services.RemoveAll<ISessionRunnerClient>();
        services.AddSingleton<ISessionRunnerClient>(new FakeSessionRunnerClient());
        services.RemoveAll<IAgentProtocolAdapterFactory>();
        services.AddSingleton<IAgentProtocolAdapterFactory>(_case);
    }
    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await AgentSupervisionHarness.CleanupAsync(RecoveryRoot);
    }
    private sealed class CaseAdapter : IAgentProtocolAdapterFactory
    {
        private int _created;
        public FakeAgentProtocolAdapter Adapter { get; private set; } = NewAdapter();

        public void Reset()
        {
            Adapter = NewAdapter();
            Interlocked.Exchange(ref _created, 0);
        }

        public IAgentProtocolAdapter Create(AgentKind kind)
        {
            if (Interlocked.Increment(ref _created) != 1) throw new InvalidOperationException("Unexpected second/create attempt");
            return Adapter;
        }

        private static FakeAgentProtocolAdapter NewAdapter() => new()
        {
            ReadyResult = false,
            StartupOutput = "No conversation found with session ID: synthetic missing target"
        };
    }
}
