using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[NotInParallel("StandingGrokInterrupt")]
[ClassDataSource<StandingGrokFactory>(Shared = SharedType.PerTestSession)]
public sealed class StandingGrokInterruptTests(StandingGrokFactory factory)
{
    private readonly Guid _session = Guid.NewGuid();
    private string Route => $"/api/sessions/{_session}/messages";
    private RecordingInterruptRunner Runner => factory.Runner;

    [Test]
    [Arguments(false, "written")]
    [Arguments(true, "not-confirmed:unknown")]
    public async Task Explicit_only_names_the_prompt_and_remembers_the_key_even_on_an_uncertain_write(bool uncertain, string expected)
    {
        await SeedAsync();
        using var client = factory.CreateClient();
        using var plain = await client.PostAsJsonAsync(Route, new { body = "ordinary" });
        plain.EnsureSuccessStatusCode();
        Runner.ConditionalCalls.ShouldBeEmpty();
        if (uncertain) Runner.ThrowOnConditional = new IOException("lost reply");
        var request = Guid.NewGuid();
        var beforeKey = 0;
        Runner.OnConditional = async ct =>
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            beforeKey = await db.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == _session
                && m.Body == "correction" && m.Status == QueuedMessageStatus.Pending && m.DeliveryAttempts == 0, ct);
        };

        var result = await InterruptAsync(client, request);
        result.GetProperty("interruptWritten").GetString().ShouldBe(expected);
        result.GetProperty("interruptedPromptSequence").GetInt64().ShouldBe(40);
        result.GetProperty("refinementDelivered").GetString().ShouldBe("pending");
        beforeKey.ShouldBe(1);
        var replay = await InterruptAsync(client, request);
        replay.GetProperty("interruptWritten").GetString().ShouldBe(expected);
        replay.GetProperty("interruptedPromptSequence").GetInt64().ShouldBe(40);
        var second = await InterruptAsync(client, Guid.NewGuid());
        second.GetProperty("interruptWritten").GetString().ShouldBe("refused:interrupt-unanswered");
        second.GetProperty("messages").GetArrayLength().ShouldBe(3);
        var call = Runner.ConditionalCalls.ShouldHaveSingleItem();
        call.SessionId.ShouldBe(_session);
        call.Request.Input.ShouldBe("\x03");
        call.Request.ExpectedLastSequence.ShouldBe(41);
        call.Request.ExpectedAcceptedStartedAt.ShouldBe(Runner.AcceptedStartedAt!.Value);
        Runner.RawInputs.ShouldBeEmpty();
        Runner.KillCalls.ShouldBe(0);
    }

    [Test]
    [Arguments("draft", "composer-not-empty")]
    [Arguments("rules", "rules-read-running")]
    [Arguments("generation", "generation-mismatch")]
    [Arguments("unread", "transcript-unread")]
    public async Task The_task_safeguards_leave_the_message_pending(string condition, string reason)
    {
        await SeedAsync(condition);
        if (condition == "draft") Runner.RenderedScreen = GrokScreens.LinuxShellCommand("draft");
        if (condition == "generation") Runner.AcceptedStartedAt = Runner.AcceptedStartedAt!.Value.AddHours(1);
        if (condition == "unread") Runner.NextEntries.Clear();
        using var client = factory.CreateClient();
        var response = await InterruptAsync(client, Guid.NewGuid());
        response.GetProperty("interruptWritten").GetString().ShouldBe("refused:" + reason);
        response.GetProperty("messages").EnumerateArray().ShouldContain(m => m.GetProperty("body").GetString() == "correction");
        Runner.ConditionalCalls.ShouldBeEmpty();
        Runner.RawInputs.ShouldBeEmpty();
    }

    [Test]
    [Arguments("now", HttpStatusCode.UnprocessableEntity)]
    [Arguments("pool", HttpStatusCode.Conflict)]
    [Arguments("stale-owner", HttpStatusCode.Conflict)]
    [Arguments("wrong-kind", HttpStatusCode.Conflict)]
    public async Task Invalid_target_or_mode_cannot_queue_or_write(string condition, HttpStatusCode expected)
    {
        await SeedAsync(condition);
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync(Route, new
        {
            body = "stop", mode = condition == "now" ? "Now" : "WhenIdle", interruptCurrentTurn = true, requestId = Guid.NewGuid(),
        });
        response.StatusCode.ShouldBe(expected);
        Runner.ConditionalCalls.ShouldBeEmpty();
        Runner.RawInputs.ShouldBeEmpty();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.SessionQueuedMessages.AnyAsync(m => m.AgentSessionId == _session)).ShouldBeFalse();
    }

    private async Task<JsonElement> InterruptAsync(HttpClient client, Guid requestId)
    {
        using var response = await client.PostAsJsonAsync(Route, new { body = "correction", interruptCurrentTurn = true, requestId });
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task SeedAsync(string condition = "")
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var owner = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var kind = condition == "wrong-kind" ? AgentKind.ClaudeCode : AgentKind.Grok;
        db.Agents.Add(new Agent
        {
            Id = owner, Name = owner.ToString("N"), Slug = owner.ToString("N"), Kind = kind,
            IsPoolDelegate = condition == "pool", PersistentSessionId = condition == "stale-owner" ? null : _session.ToString("D"),
        });
        db.AgentSessions.Add(new AgentSession
        {
            Id = _session, StandingAgentId = owner, AgentKind = kind, Status = SessionStatus.Running,
            CreatedAt = now, StartedAt = now, LastSeenAt = now, DefinitionName = "fake",
            GrokRulesState = condition == "rules" ? GrokRulesState.Pending : GrokRulesState.Ready,
        });
        if (condition == "rules")
            db.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = Guid.NewGuid(), AgentSessionId = _session, Sequence = 1, Origin = QueuedMessageOrigin.System,
                CreatedAt = now, RulesRefreshKey = "compact:1", Body = "read rules", Status = QueuedMessageStatus.Sent,
                DeliveryAttempts = 1, DeliveryVerdict = DeliveryVerdict.Delivered, RulesDeadlineAt = now.AddMinutes(7),
            });
        await db.SaveChangesAsync();
        var started = await db.AgentSessions.Where(s => s.Id == _session).Select(s => s.StartedAt).SingleAsync();
        Runner.SessionId = _session;
        Runner.AcceptedStartedAt = Runner.SnapshotAcceptedStartedAt = started;
        Runner.RenderedScreen = GrokScreens.Working();
        Runner.ThrowOnConditional = null;
        Runner.OnConditional = null;
        Runner.RawInputs.Clear();
        Runner.ConditionalCalls.Clear();
        Runner.NextEntries[_session] =
        [
            new(_session, 40, TranscriptKinds.UserPrompt, Guid.NewGuid().ToString(), null, now, "user",
                "Investigate the branch", null, null, null, null, null),
            new(_session, 41, TranscriptKinds.CompactBoundary, Guid.NewGuid().ToString(), null, now, "system",
                "Context compacted (auto)", null, null, null, null, null),
        ];
        await scope.ServiceProvider.GetRequiredService<AgentSessionRuntime>().PersistTranscriptAsync(_session, Runner.NextEntries[_session]);
    }
}

public sealed class StandingGrokFactory : AntiphonWebAppFactory
{
    internal RecordingInterruptRunner Runner { get; } = new();

    protected override void ApplyTestOverrides(IServiceCollection services)
    {
        services.RemoveAll<ISessionRunnerClient>();
        services.AddSingleton<ISessionRunnerClient>(Runner);
    }
}
