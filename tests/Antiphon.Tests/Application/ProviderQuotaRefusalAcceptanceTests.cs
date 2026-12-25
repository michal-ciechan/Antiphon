using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>Isolated copies of the normalized historical tails; no provider or production runner launch.</summary>
[Category("Integration")]
[NotInParallel]
public class ProviderQuotaRefusalAcceptanceTests
{
    private static readonly DateTimeOffset IncidentAt = DateTimeOffset.Parse("2026-09-25T16:34:07Z");
    private static readonly DateTime Reset = DateTime.Parse("2026-09-26T11:16:00Z").ToUniversalTime();
    private static readonly DateTime HoldUntil = Reset.AddMinutes(2);
    private const string Linux = "You’ve hit your usage limit. Visit https://chatgpt.com/codex/settings/usage to purchase more credits or try again at Sep 26th, 2026 11:16 AM.";
    private const string Windows = "Error running remote compact task: You’ve hit your usage limit. Visit https://chatgpt.com/codex/settings/usage to purchase more credits or try again at Sep 26th, 2026 12:16 PM.";

    private sealed class Scenario(IsolatedTestSchema schema, BridgeQueueHarness h, FakeTimeProvider clock, Guid taskId) : IAsyncDisposable
    {
        public string ConnectionString => schema.ConnectionString;
        public BridgeQueueHarness H { get; } = h;
        public FakeTimeProvider Clock { get; } = clock;
        public Guid TaskId { get; } = taskId;
        public AppDbContext Db() => new(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        public async ValueTask DisposeAsync() { await h.DisposeAsync(); await schema.DisposeAsync(); }

        public async Task EmitAsync(string text, string cls = "usage_limit_exceeded", int? status = null,
            string? zone = "Etc/UTC", DateTimeOffset? at = null, bool laterPrompt = false)
        {
            var timestamp = at ?? IncidentAt;
            var marker = DelegationReportFormatter.TaskMarker(TaskId);
            var prompt = new RunnerTranscriptEvent(H.SessionId, 1, TranscriptKinds.UserPrompt,
                Guid.NewGuid().ToString("D"), null, timestamp.AddSeconds(-1), "user", marker + " Work on the card.",
                null, null, null, null, null);
            var end = new RunnerTranscriptEvent(H.SessionId, 2, TranscriptKinds.TurnEnd,
                Guid.NewGuid().ToString("D"), null, timestamp, "assistant", text,
                null, null, null, null, "end_turn", IsApiError: true,
                ApiErrorClass: cls, ApiErrorStatus: status, ApiErrorTimeZoneId: zone);
            var entries = new List<RunnerTranscriptEvent> { prompt, end };
            if (laterPrompt)
                entries.Add(prompt with { Sequence = 3, Uuid = Guid.NewGuid().ToString("D"), Text = "Continue", Timestamp = timestamp.AddSeconds(1) });
            await H.Runtime.PersistTranscriptAsync(H.SessionId, entries.Select(RunnerContractMapper.MapTranscript).ToList());
        }

        public Task SettleAsync() => H.Provider.GetRequiredService<AgentTaskReplyService>()
            .OnTurnEndAsync(H.SessionId, CancellationToken.None);

        public async Task<(AgentTask Task, ApiErrorRecovery Recovery, ModelAvailabilityHold? Hold)> ReadAsync()
        {
            await using var db = Db();
            var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == TaskId);
            var recovery = await db.ApiErrorRecoveries.AsNoTracking().SingleAsync(r => r.AgentSessionId == H.SessionId);
            var hold = await db.ModelAvailabilityHolds.AsNoTracking().FirstOrDefaultAsync(x => x.SourceSessionId == H.SessionId);
            return (task, recovery, hold);
        }
    }

    private static async Task<Scenario> CreateAsync(AgentKind kind = AgentKind.Codex,
        string? alias = null, DateTimeOffset? at = null,
        AgentModelLevel tier = AgentModelLevel.High)
    {
        var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var clock = new FakeTimeProvider(at ?? IncidentAt);
        var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
        {
            ConnectionString = schema.ConnectionString,
            TimeProvider = clock,
            QueueClockOptIn = QueueTestClock.WithoutQueueTimers("Replay quota holds, exact resets and recovery gates without sending input."),
            ConfigureServices = services => services.AddSingleton<AgentTaskReplyService>(),
        });
        var id = Guid.NewGuid();
        await using (var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)))
        {
            await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.AgentKind, kind)
                .SetProperty(s => s.EffectiveModelId, alias));
            db.AgentTasks.Add(new AgentTask
            {
                Id = id, RootTaskId = id, AgentSessionId = h.SessionId, AgentId = h.AgentId,
                Status = AgentTaskStatus.Dispatched, Title = "Quota replay", Goal = "Complete the card",
                Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Docs,
                ModelLevel = tier, Workspace = WorkspaceMode.Shared,
                WorkingDirectory = h.TempRoot, ReplyTo = AgentTaskReplyTo.None,
                CreatedAt = (at ?? IncidentAt).UtcDateTime.AddMinutes(-2),
                DispatchedAt = (at ?? IncidentAt).UtcDateTime.AddMinutes(-1),
            });
            await db.SaveChangesAsync();
        }
        return new Scenario(schema, h, clock, id);
    }

    private static (string Text, DateTimeOffset Timestamp, string Zone, int Count) LastFixtureError(string sessionPrefix)
    {
        var path = Path.Combine(DockerStackDocuments.RepoRoot, "docs", "superpowers", "plans", "fixtures", "card-0719-transcript-tails.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var session = doc.RootElement.GetProperty("sessions").EnumerateArray()
            .Single(s => s.GetProperty("sessionId").GetString()!.StartsWith(sessionPrefix, StringComparison.Ordinal));
        var errors = session.GetProperty("entries").EnumerateArray()
            .Where(e => e.GetProperty("kind").GetString() == TranscriptKinds.TurnEnd
                && e.GetProperty("isApiError").ValueKind == JsonValueKind.True).ToList();
        var last = errors[^1];
        return (last.GetProperty("text").GetString()!,
            last.GetProperty("timestamp").GetDateTimeOffset(),
            session.GetProperty("replayTimeZoneId").GetString()!, errors.Count);
    }

    private static JsonElement FixtureSession(string sessionPrefix)
    {
        var path = Path.Combine(DockerStackDocuments.RepoRoot, "docs", "superpowers", "plans", "fixtures", "card-0719-transcript-tails.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.GetProperty("sessions").EnumerateArray()
            .Single(s => s.GetProperty("sessionId").GetString()!.StartsWith(sessionPrefix, StringComparison.Ordinal))
            .Clone();
    }

    private static async Task ReplayEveryRefusalAsync(string sessionPrefix)
    {
        var fixture = FixtureSession(sessionPrefix);
        var rows = fixture.GetProperty("entries").EnumerateArray().ToArray();
        var zone = fixture.GetProperty("replayTimeZoneId").GetString()!;
        var errors = rows.Select((row, index) => (row, index))
            .Where(x => x.row.GetProperty("kind").GetString() == TranscriptKinds.TurnEnd
                && x.row.GetProperty("isApiError").ValueKind == JsonValueKind.True)
            .ToArray();
        errors.Length.ShouldBeGreaterThan(1);
        foreach (var (error, index) in errors)
        {
            var at = error.GetProperty("timestamp").GetDateTimeOffset();
            var tier = sessionPrefix == "faddd3e4" ? AgentModelLevel.Frontier : AgentModelLevel.High;
            await using var s = await CreateAsync(at: at, tier: tier);
            var marker = DelegationReportFormatter.TaskMarker(s.TaskId);
            var firstSequence = rows[0].GetProperty("sequence").GetInt64();
            var events = new List<RunnerTranscriptEvent>
            {
                new(s.H.SessionId, firstSequence - 1, TranscriptKinds.UserPrompt,
                    Guid.NewGuid().ToString("D"), null, at.AddSeconds(-1), "user",
                    marker + " Work on the card.", null, null, null, null, null),
            };
            foreach (var row in rows.Take(index + 1))
            {
                var kind = row.GetProperty("kind").GetString()!;
                var text = row.GetProperty("text").GetString();
                if (kind == TranscriptKinds.UserPrompt)
                    text = marker + " " + text;
                var isError = row.TryGetProperty("isApiError", out var flag)
                    && flag.ValueKind == JsonValueKind.True;
                events.Add(new RunnerTranscriptEvent(
                    s.H.SessionId, row.GetProperty("sequence").GetInt64(), kind,
                    Guid.NewGuid().ToString("D"), null,
                    row.GetProperty("timestamp").GetDateTimeOffset(),
                    kind == TranscriptKinds.UserPrompt ? "user" : "assistant", text,
                    null, null, null, null,
                    kind == TranscriptKinds.TurnEnd ? "end_turn" : null,
                    IsApiError: isError,
                    ApiErrorClass: isError ? row.GetProperty("apiErrorClass").GetString() : null,
                    ApiErrorStatus: isError && row.GetProperty("apiErrorStatus").ValueKind == JsonValueKind.Number
                        ? row.GetProperty("apiErrorStatus").GetInt32() : null,
                    ApiErrorTimeZoneId: isError ? zone : null));
            }
            await s.H.Runtime.PersistTranscriptAsync(s.H.SessionId,
                events.Select(RunnerContractMapper.MapTranscript).ToList());
            await s.SettleAsync();
            await AssertBlockedAsync(s, Reset, HoldUntil);
            var replay = await s.ReadAsync();
            replay.Hold!.ModelAlias.ShouldBe(ModelLevelAliases.For(AgentKind.Codex, tier));
            await using (var launch = s.Db())
                (await launch.AgentSessions.SingleAsync(x => x.Id == s.H.SessionId)).EffectiveModelId.ShouldBeNull();
            s.Clock.Advance(TimeSpan.FromDays(2));
            await s.H.Provider.GetRequiredService<ApiErrorRecoveryService>().SweepAsync(CancellationToken.None);
            await using var verify = s.Db();
            (await verify.AgentTasks.SingleAsync(t => t.Id == s.TaskId)).Status.ShouldBe(AgentTaskStatus.Blocked);
            (await verify.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == s.H.SessionId
                && m.Origin == QueuedMessageOrigin.Supervision)).ShouldBe(0);
        }

        // Historical transcripts had no timezone field. Their local printed time remains visible,
        // but it cannot establish a UTC reset without an explicit replay zone.
        var last = errors[^1].row;
        await using var withoutZone = await CreateAsync(at: last.GetProperty("timestamp").GetDateTimeOffset());
        await withoutZone.EmitAsync(last.GetProperty("text").GetString()!, zone: null,
            at: last.GetProperty("timestamp").GetDateTimeOffset());
        await withoutZone.SettleAsync();
        await AssertBlockedAsync(withoutZone);
        (await withoutZone.ReadAsync()).Task.FailureReason.ShouldContain("reset timezone unavailable");
    }

    private static async Task AssertBlockedAsync(Scenario s, DateTime? expectedReset = null,
        DateTime? expectedHold = null)
    {
        var (task, recovery, hold) = await s.ReadAsync();
        task.Status.ShouldBe(AgentTaskStatus.Blocked);
        task.FailureCode.ShouldBe(AgentTaskFailureCode.SubscriptionQuotaExceeded);
        task.CompletedAt.ShouldBeNull();
        task.Result.ShouldBeNull();
        recovery.Classification.ShouldBe(ApiErrorClassification.Wall);
        recovery.ResolvedReason.ShouldBe(ApiErrorRecoveryReasons.QuotaBlocked);
        recovery.NextAttemptAt.ShouldBeNull();
        recovery.ResetAtUtc.ShouldBe(expectedReset);
        if (expectedHold is not null)
        {
            hold.ShouldNotBeNull();
            hold!.DisabledUntil.ShouldBe(expectedHold);
            hold.Source.ShouldBe(ModelAvailabilitySource.AutoDetected);
            task.FailureReason.ShouldContain(expectedReset!.Value.ToString("yyyy-MM-ddTHH:mm:ss"));
            task.FailureReason.ShouldContain(expectedHold.Value.ToString("yyyy-MM-ddTHH:mm:ss"));
        }
        await using var db = s.Db();
        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == s.TaskId && e.Type == AgentTaskEventType.Blocked)).ShouldBe(1);
        (await db.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == s.H.SessionId
            && m.Origin == QueuedMessageOrigin.Supervision
            && m.Status != QueuedMessageStatus.Canceled)).ShouldBe(0);
        var attention = await AttentionServiceFixture.BuildService(s.H.Runner, db: db, timeProvider: s.Clock)
            .GetAsync(CancellationToken.None, includeProgressProbe: false);
        var item = attention.Items.Single(i => i.TaskId == s.TaskId && i.Kind == AttentionKind.BlockedQuestion);
        item.Headline.ShouldContain("quota");
        item.ConditionKey.ShouldBe($"quota-blocked:{s.TaskId:N}");
    }

    [Test]
    public async Task Replay_faddd3e4_blocks_without_retry()
    {
        await ReplayEveryRefusalAsync("faddd3e4");
    }

    [Test]
    public async Task Replay_5af622ce_has_quota_attention()
    {
        await ReplayEveryRefusalAsync("5af622ce");
    }

    [Test]
    public async Task Replay_061581e5_blocks_at_shared_reset()
    {
        LastFixtureError("061581e5").Text.ShouldStartWith("Error running remote compact task:");
        await ReplayEveryRefusalAsync("061581e5");
    }

    [Test]
    public async Task Claude_session_limit_blocks_at_clock_reset()
    {
        await using var s = await CreateAsync(AgentKind.ClaudeCode, "fable");
        await s.EmitAsync(UsageLimitWallParser.SessionLimitFixtureText, "rate_limit", 429, "Europe/London", IncidentAt);
        await s.SettleAsync();
        (await s.ReadAsync()).Task.Status.ShouldBe(AgentTaskStatus.Blocked);
        var now = s.Clock.GetUtcNow().UtcDateTime;
        var (agentId, _) = await ModelAvailabilityDispatcherTests.SeedWarmAgentAsync(
            s.ConnectionString, s.H.TempRoot, now);
        var queued = await ModelAvailabilityDispatcherTests.SeedQueuedTaskAsync(
            s.ConnectionString, s.H.TempRoot, agentId, AgentModelLevel.Frontier,
            "quota-held fable task", now);
        var dispatcher = ModelAvailabilityDispatcherTests.CreateDispatcher(s.ConnectionString, s.Clock);
        (await dispatcher.TickAsync(CancellationToken.None)).SkippedModelAvailability.ShouldBeGreaterThanOrEqualTo(1);
        await using var verify = s.Db();
        (await verify.AgentTasks.SingleAsync(t => t.Id == queued.Id)).Status.ShouldBe(AgentTaskStatus.Queued);
    }

    [Test]
    public async Task Claude_named_model_cap_blocks_with_finite_fallback()
    {
        await using var s = await CreateAsync(AgentKind.ClaudeCode, "fable");
        await s.EmitAsync(UsageLimitWallParser.FableModelCapIncidentText, "rate_limit", 429);
        await s.SettleAsync();
        await AssertBlockedAsync(s);
        (await s.ReadAsync()).Hold!.DisabledUntil.ShouldNotBeNull();
    }

    [Test]
    public async Task Grok_credit_wall_blocks_without_invented_reset()
    {
        await using var s = await CreateAsync(AgentKind.Grok, "grok-4.7");
        await s.EmitAsync("API error (status 402 Payment Required): usage balance exhausted", "payment_required", 402);
        await s.SettleAsync();
        await AssertBlockedAsync(s);
    }

    [Test]
    public async Task Duplicate_delivery_has_one_effective_block()
    {
        await using var s = await CreateAsync();
        await s.EmitAsync(Linux);
        await s.SettleAsync();
        await s.SettleAsync();
        await AssertBlockedAsync(s, Reset, HoldUntil);
    }

    [Test]
    public async Task Manual_timed_hold_outranks_quota()
    {
        await using var s = await CreateAsync();
        var manualUntil = HoldUntil.AddHours(8);
        await using (var db = s.Db())
        {
            db.ModelAvailabilityHolds.Add(new ModelAvailabilityHold
            {
                Id = Guid.NewGuid(), Kind = AgentKind.Codex, ModelAlias = "gpt-6.2-sol",
                Source = ModelAvailabilitySource.Manual, DisabledUntil = manualUntil,
                Reason = "operator", HitAt = IncidentAt.UtcDateTime,
            });
            await db.SaveChangesAsync();
        }
        await s.EmitAsync(Linux);
        await s.SettleAsync();
        var result = await s.ReadAsync();
        result.Task.Status.ShouldBe(AgentTaskStatus.Blocked);
        result.Recovery.ResetAtUtc.ShouldBe(Reset);
        result.Hold!.Source.ShouldBe(ModelAvailabilitySource.Manual);
        result.Hold.DisabledUntil.ShouldBe(manualUntil);
    }

    [Test]
    public async Task Manual_indefinite_hold_remains_indefinite()
    {
        await using var s = await CreateAsync();
        await using (var db = s.Db())
        {
            db.ModelAvailabilityHolds.Add(new ModelAvailabilityHold
            {
                Id = Guid.NewGuid(), Kind = AgentKind.Codex, ModelAlias = "gpt-6.2-sol",
                Source = ModelAvailabilitySource.Manual, DisabledUntil = null,
                Reason = "operator", HitAt = IncidentAt.UtcDateTime,
            });
            await db.SaveChangesAsync();
        }
        await s.EmitAsync(Linux);
        await s.SettleAsync();
        var result = await s.ReadAsync();
        result.Task.Status.ShouldBe(AgentTaskStatus.Blocked);
        result.Hold!.Source.ShouldBe(ModelAvailabilitySource.Manual);
        result.Hold.DisabledUntil.ShouldBeNull();
    }

    [Test]
    public async Task Later_user_prompt_prevents_stale_block()
    {
        await using var s = await CreateAsync();
        await s.EmitAsync(Linux, laterPrompt: true);
        await s.SettleAsync();
        (await s.ReadAsync()).Task.Status.ShouldBe(AgentTaskStatus.Working);
    }

    [Test]
    public async Task Existing_unknown_quota_is_reclassified_before_fire()
    {
        await using var s = await CreateAsync();
        await s.EmitAsync(Linux);
        await using (var db = s.Db())
        {
            db.ApiErrorRecoveries.Add(new ApiErrorRecovery
            {
                Id = Guid.NewGuid(), AgentSessionId = s.H.SessionId, StubSequence = 2,
                Classification = ApiErrorClassification.Unknown, ApiErrorClass = "usage_limit_exceeded",
                DetectedAt = IncidentAt.UtcDateTime, ResolvedAt = IncidentAt.UtcDateTime,
                ResolvedReason = ApiErrorRecoveryReasons.UnknownExhausted,
                AttemptCount = 3,
            });
            await db.SaveChangesAsync();
        }
        await s.SettleAsync();
        await AssertBlockedAsync(s, Reset, HoldUntil);
        (await s.ReadAsync()).Recovery.AttemptCount.ShouldBe(3);

        await using var due = await CreateAsync();
        await due.EmitAsync(Linux);
        var oldQueueId = Guid.NewGuid();
        await using (var db = due.Db())
        {
            db.ApiErrorRecoveries.Add(new ApiErrorRecovery
            {
                Id = Guid.NewGuid(), AgentSessionId = due.H.SessionId, StubSequence = 2,
                Classification = ApiErrorClassification.Unknown, ApiErrorClass = "usage_limit_exceeded",
                DetectedAt = IncidentAt.UtcDateTime.AddMinutes(-5),
                NextAttemptAt = IncidentAt.UtcDateTime.AddSeconds(-1),
                LastEnqueuedAt = IncidentAt.UtcDateTime.AddMinutes(-1), AttemptCount = 1,
            });
            db.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = oldQueueId, AgentSessionId = due.H.SessionId, Sequence = 1,
                Origin = QueuedMessageOrigin.Supervision, Status = QueuedMessageStatus.Pending,
                Body = $"{DelegationReportFormatter.TaskMarker(due.TaskId)} {new Antiphon.Server.Application.Settings.ApiErrorRecoverySettings().TransientPrompt}",
                CreatedAt = IncidentAt.UtcDateTime.AddMinutes(-1),
            });
            await db.SaveChangesAsync();
        }
        await due.H.Provider.GetRequiredService<ApiErrorRecoveryService>().SweepAsync(CancellationToken.None);
        await due.SettleAsync();
        await AssertBlockedAsync(due, Reset, HoldUntil);
        await using var verify = due.Db();
        (await verify.SessionQueuedMessages.SingleAsync(m => m.Id == oldQueueId))
            .Status.ShouldBe(QueuedMessageStatus.Canceled);
        (await due.ReadAsync()).Recovery.AttemptCount.ShouldBe(1);
    }

    [Test]
    public async Task Operator_clear_does_not_resurrect_old_hold()
    {
        await using var s = await CreateAsync();
        await s.EmitAsync(Linux);
        await s.SettleAsync();
        var holdId = (await s.ReadAsync()).Hold!.Id;
        await using (var db = s.Db())
        {
            await db.ModelAvailabilityHolds.Where(h => h.Id == holdId)
                .ExecuteUpdateAsync(u => u.SetProperty(h => h.ClearedAt, IncidentAt.UtcDateTime));
        }
        await s.H.Provider.GetRequiredService<ApiErrorRecoveryService>().SweepAsync(CancellationToken.None);
        await using var verify = s.Db();
        (await verify.ModelAvailabilityHolds.CountAsync(h => h.SourceSessionId == s.H.SessionId && h.ClearedAt == null)).ShouldBe(0);
    }

    [Test]
    public async Task Genuine_transient_retains_retry_schedule()
    {
        await using var s = await CreateAsync();
        await s.EmitAsync("API Error: 529 Overloaded", "server_error", 529);
        await s.SettleAsync();
        var result = await s.ReadAsync();
        result.Task.Status.ShouldBe(AgentTaskStatus.Working);
        result.Recovery.NextAttemptAt.ShouldNotBeNull();
    }

    [Test]
    public async Task Delegated_generic_wall_without_model_holds_tier_and_schedules_retry()
    {
        await using var s = await CreateAsync();
        await s.EmitAsync("Rate limit exceeded; resets 6:10pm (Europe/London)", "rate_limit", 429);
        await s.SettleAsync();
        var (task, recovery, hold) = await s.ReadAsync();
        task.Status.ShouldBe(AgentTaskStatus.Working);
        recovery.Classification.ShouldBe(ApiErrorClassification.Wall);
        recovery.NextAttemptAt.ShouldNotBeNull();
        hold.ShouldNotBeNull();
        hold!.ModelAlias.ShouldBe(ModelLevelAliases.For(AgentKind.Codex, AgentModelLevel.High));
        hold.DisabledUntil.ShouldBe(recovery.NextAttemptAt);
        hold.Source.ShouldBe(ModelAvailabilitySource.AutoDetected);
        await using var db = s.Db();
        (await db.AgentSessions.SingleAsync(x => x.Id == s.H.SessionId)).EffectiveModelId.ShouldBeNull();
    }

    [Test]
    public async Task Quota_without_subscription_sample_still_holds_model()
    {
        await using var s = await CreateAsync();
        await s.EmitAsync(Linux);
        await s.SettleAsync();
        await using var db = s.Db();
        (await db.ModelAvailabilityHolds.AnyAsync(h => h.SourceSessionId == s.H.SessionId)).ShouldBeTrue();
        using var scope = s.H.Provider.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<ModelAvailability>()
            .IsHeldAsync(AgentKind.Codex, "gpt-6.2-sol", CancellationToken.None)).ShouldBeTrue();
    }

    [Test]
    public async Task Racing_sweep_and_settlement_do_not_enqueue_retry()
    {
        await using var s = await CreateAsync();
        await s.EmitAsync(Linux);
        await SeedDueUnknownAsync(s);
        await Task.WhenAll(
            s.SettleAsync(),
            s.H.Provider.GetRequiredService<ApiErrorRecoveryService>().SweepAsync(CancellationToken.None));
        s.Clock.Advance(TimeSpan.FromHours(2));
        await s.H.Provider.GetRequiredService<ApiErrorRecoveryService>().SweepAsync(CancellationToken.None);
        await AssertBlockedAsync(s, Reset, HoldUntil);
    }

    [Test]
    public async Task Settlement_before_sweep_keeps_quota_recovery_resolved()
    {
        await using var s = await CreateAsync();
        await s.EmitAsync(Linux);
        await SeedDueUnknownAsync(s);
        await s.SettleAsync();
        await s.H.Provider.GetRequiredService<ApiErrorRecoveryService>().SweepAsync(CancellationToken.None);
        await AssertBlockedAsync(s, Reset, HoldUntil);
    }

    [Test]
    public async Task Sweep_before_settlement_blocks_the_owned_task_once()
    {
        await using var s = await CreateAsync();
        await s.EmitAsync(Linux);
        await SeedDueUnknownAsync(s);
        await s.H.Provider.GetRequiredService<ApiErrorRecoveryService>().SweepAsync(CancellationToken.None);
        await AssertBlockedAsync(s, Reset, HoldUntil);
        await s.SettleAsync();
        await AssertBlockedAsync(s, Reset, HoldUntil);
    }

    [Test]
    public async Task Sweep_recovers_a_quota_turn_after_settlement_throws()
    {
        await using var s = await CreateAsync();
        await s.EmitAsync(Linux);
        await SeedDueUnknownAsync(s);
        var reply = s.H.Provider.GetRequiredService<AgentTaskReplyService>();
        reply.DelayAfterOpenTaskLoadedAsync = (_, _) => throw new InvalidOperationException("settlement fault");
        try
        {
            await s.SettleAsync(); // The turn-end observer logs and requests a sweep.
        }
        finally
        {
            reply.DelayAfterOpenTaskLoadedAsync = null;
        }
        await s.H.Provider.GetRequiredService<ApiErrorRecoveryService>().SweepAsync(CancellationToken.None);
        await AssertBlockedAsync(s, Reset, HoldUntil);
    }

    [Test]
    public async Task Late_quota_text_refines_reset_without_rearming_retry()
    {
        await using var s = await CreateAsync();
        await s.EmitAsync(string.Empty);
        await s.SettleAsync();
        (await s.ReadAsync()).Recovery.ResetAtUtc.ShouldBeNull();

        await s.H.Provider.GetRequiredService<ApiErrorRecoveryService>().EnsureAdoptedAsync(
            s.H.SessionId, 2, null, "usage_limit_exceeded", null, Linux,
            CancellationToken.None);

        var (task, recovery, hold) = await s.ReadAsync();
        task.Status.ShouldBe(AgentTaskStatus.Blocked);
        recovery.ResolvedReason.ShouldBe(ApiErrorRecoveryReasons.QuotaBlocked);
        recovery.NextAttemptAt.ShouldBeNull();
        recovery.ResetAtUtc.ShouldBe(Reset);
        hold.ShouldNotBeNull();
        hold!.DisabledUntil.ShouldBe(HoldUntil);
        await using var db = s.Db();
        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == s.TaskId
            && e.Type == AgentTaskEventType.Blocked)).ShouldBe(1);
    }

    private static async Task SeedDueUnknownAsync(Scenario s)
    {
        await using var db = s.Db();
        db.ApiErrorRecoveries.Add(new ApiErrorRecovery
        {
            Id = Guid.NewGuid(), AgentSessionId = s.H.SessionId, StubSequence = 2,
            Classification = ApiErrorClassification.Unknown, ApiErrorClass = "usage_limit_exceeded",
            DetectedAt = IncidentAt.UtcDateTime.AddMinutes(-1),
            NextAttemptAt = IncidentAt.UtcDateTime.AddSeconds(-1),
        });
        await db.SaveChangesAsync();
    }

    [Test]
    public async Task Missing_zone_uses_tier_alias_and_estimated_hold_without_fabricated_reset()
    {
        await using var s = await CreateAsync(alias: null);
        await s.EmitAsync(Linux, zone: null);
        await s.SettleAsync();
        var result = await s.ReadAsync();
        result.Task.Status.ShouldBe(AgentTaskStatus.Blocked);
        result.Recovery.ResetAtUtc.ShouldBeNull();
        result.Hold.ShouldNotBeNull();
        result.Hold!.ModelAlias.ShouldBe(ModelLevelAliases.For(AgentKind.Codex, AgentModelLevel.High));
        result.Hold.Source.ShouldBe(ModelAvailabilitySource.AutoDetected);
        result.Task.FailureReason.ShouldContain("reset timezone unavailable");
    }

    [Test]
    public async Task Pending_owned_retry_is_gated_while_human_prompt_remains()
    {
        await using var s = await CreateAsync();
        await s.EmitAsync(Linux);
        await s.SettleAsync();
        await using (var seed = s.Db())
        {
            seed.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = Guid.NewGuid(), AgentSessionId = s.H.SessionId, Sequence = 1,
                Origin = QueuedMessageOrigin.Supervision, Status = QueuedMessageStatus.Pending,
                Body = $"{DelegationReportFormatter.TaskMarker(s.TaskId)} {new Antiphon.Server.Application.Settings.ApiErrorRecoverySettings().TransientPrompt}",
                CreatedAt = IncidentAt.UtcDateTime,
            });
            seed.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = Guid.NewGuid(), AgentSessionId = s.H.SessionId, Sequence = 2,
                Origin = QueuedMessageOrigin.Ui, Status = QueuedMessageStatus.Pending,
                Body = "human message", CreatedAt = IncidentAt.UtcDateTime,
                HoldUntil = HoldUntil.AddDays(1),
            });
            await seed.SaveChangesAsync();
        }
        await s.H.Queue.FlushSessionAsync(s.H.SessionId, CancellationToken.None);
        await using var db = s.Db();
        var owned = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m =>
            m.AgentSessionId == s.H.SessionId && m.Origin == QueuedMessageOrigin.Supervision);
        owned.Status.ShouldNotBe(QueuedMessageStatus.Sent);
        (await db.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == s.H.SessionId && m.Body == "human message")).ShouldBe(1);
    }

    [Test]
    public async Task Hold_expiry_keeps_task_blocked_until_explicit_action()
    {
        await using var s = await CreateAsync();
        await s.EmitAsync(Linux);
        await s.SettleAsync();
        s.Clock.Advance(TimeSpan.FromDays(2));
        using var scope = s.H.Provider.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<ModelAvailability>()
            .IsHeldAsync(AgentKind.Codex, "gpt-6.2-sol", CancellationToken.None)).ShouldBeFalse();
        (await s.ReadAsync()).Task.Status.ShouldBe(AgentTaskStatus.Blocked);
    }
}
