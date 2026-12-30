using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0292 S4 — <c>QueuedInputWatchdogService</c>. Fleet-global sweep against the shared test
/// Postgres, so <c>[NotInParallel]</c> with NO group key, and every assertion is scoped to the
/// session this test seeded. Detection only: never kills, never types. The dedupe, escalation,
/// channel-bound and disabled cases moved to QueuedInputWatchdogUnitTests (CARD-1729 Phase 9).
/// </summary>
[Category("Integration")]
[NotInParallel]
public class QueuedInputWatchdogTests
{
    [Test]
    public async Task Stuck_idle_enqueue_past_threshold_raises_kind_43_warning()
    {
        var watchdog = CreateWatchdog();
        await using var scenario = new Scenario();
        await scenario.SeedStuckEnqueueAsync(minutesAgo: 4);

        (await watchdog.SweepAsync(CancellationToken.None)).ShouldBeGreaterThanOrEqualTo(1);
        var row = (await scenario.IncidentsAsync()).ShouldHaveSingleItem();
        row.Kind.ShouldBe(AgentIncidentKind.QueuedInputNeverConverted);
        row.Severity.ShouldBe(AlertSeverity.Warning);
        row.FailureReason.ShouldBe(QueuedInputWatchdogService.EpisodeKey(scenario.EnqueueSequence));
        row.SessionId.ShouldBe(scenario.SessionId);
    }

    /// <summary>One session's incident that cannot be saved must not be sent again with the next session's: a row that
    /// never saves would silence every later session of the sweep.</summary>
    [Test]
    public async Task An_incident_that_could_not_be_saved_is_not_sent_with_the_next_session()
    {
        await using var one = new Scenario();
        await using var two = new Scenario();
        await one.SeedStuckEnqueueAsync(minutesAgo: 4);
        await two.SeedStuckEnqueueAsync(minutesAgo: 4);
        Guid[] sessions = [one.SessionId, two.SessionId];
        var watchdog = CreateWatchdog(saveFault: new ThrowOnceSaveInterceptor(when: db => db.ChangeTracker
            .Entries<AgentIncident>().Any(e => e.State == EntityState.Added && sessions.Contains(e.Entity.SessionId ?? Guid.Empty))));

        await watchdog.SweepAsync(CancellationToken.None);
        (await one.IncidentsAsync()).Concat(await two.IncidentsAsync()).ShouldHaveSingleItem();

        await watchdog.SweepAsync(CancellationToken.None);
        (await one.IncidentsAsync()).ShouldHaveSingleItem();
        (await two.IncidentsAsync()).ShouldHaveSingleItem();
    }

    [Test]
    [Arguments(TranscriptKinds.UserPrompt)]
    [Arguments(TranscriptKinds.QueuedUserPrompt)]
    [Arguments(TranscriptKinds.QueueDequeue)]
    [Arguments(TranscriptKinds.QueueRemove)]
    public async Task Closed_by_each_closure_kind_raises_nothing(string closureKind)
    {
        var watchdog = CreateWatchdog();
        await using var scenario = new Scenario();
        await scenario.SeedStuckEnqueueAsync(minutesAgo: 10);
        await scenario.SeedEntryAsync(closureKind, "Hi");

        (await watchdog.SweepAsync(CancellationToken.None)).ShouldBe(0);
        (await scenario.IncidentsAsync()).ShouldBeEmpty();
    }

    [Test]
    public async Task Working_session_is_suppressed()
    {
        var watchdog = CreateWatchdog();
        await using var scenario = new Scenario();
        await scenario.SeedWorkingPromptAsync();
        await scenario.SeedStuckEnqueueAsync(minutesAgo: 10);

        await using var db = CreateContext();
        (await SessionMessageQueueStore.IsWorkingAsync(db, scenario.SessionId, CancellationToken.None))
            .ShouldBeTrue("a UserPrompt with no TurnEnd is the mid-turn shape");

        (await watchdog.SweepAsync(CancellationToken.None)).ShouldBe(0);
        (await scenario.IncidentsAsync()).ShouldBeEmpty();
    }

    [Test]
    public async Task Detection_only_never_kills_the_session()
    {
        var watchdog = CreateWatchdog();
        await using var scenario = new Scenario();
        await scenario.SeedStuckEnqueueAsync(minutesAgo: 20);

        for (var i = 0; i < 4; i++)
            await watchdog.SweepAsync(CancellationToken.None);

        await using var db = CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == scenario.SessionId);
        session.Status.ShouldBe(SessionStatus.Running);
        (await scenario.IncidentsAsync()).Count.ShouldBeGreaterThanOrEqualTo(1);
        (await scenario.IncidentsAsync()).ShouldAllBe(i => i.Kind == AgentIncidentKind.QueuedInputNeverConverted);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task accepted_prompt_silence_requires_fresh_proof_and_clears_on_reply(bool standing)
    {
        var clock = new FakeTimeProvider();
        var runner = new ListedInventoryRunner();
        var watchdog = CreateWatchdog(runner, clock);
        await using var scenario = new Scenario();
        var at = clock.GetUtcNow().UtcDateTime;
        await scenario.SeedEntryAsync(TranscriptKinds.TurnEnd, null, at.AddMinutes(-1));
        if (standing)
        {
            await using var setup = CreateContext();
            await setup.Agents.Where(a => a.Id == scenario.AgentId).ExecuteUpdateAsync(u => u
                .SetProperty(a => a.AlwaysOn, true).SetProperty(a => a.IsPoolDelegate, false));
            await scenario.SeedEntryAsync(TranscriptKinds.QueueEnqueue, "notification", at);
            await scenario.SeedEntryAsync(TranscriptKinds.QueueDequeue, null, at);
        }
        await scenario.SeedEntryAsync(TranscriptKinds.UserPrompt, standing ? "<task-notification>" : "ordinary", at);
        await scenario.SeedEntryAsync(TranscriptKinds.TurnTitle, "title", at.AddSeconds(1));
        await using var view = CreateContext();
        var attention = new AttentionService(new AttentionStore(view), runner, Options.Create(new SupervisionSettings()),
            Options.Create(new DelegationSettings()), clock, NullLogger<AttentionService>.Instance);
        async Task<List<AttentionItemDto>> Notices() => (await attention.GetAsync(default)).Items
            .Where(i => i.SessionId == scenario.SessionId && i.Kind == AttentionKind.LivenessProbeFailed).ToList();
        var snapshot = await ConfirmedTranscript.SnapshotAsync(view, scenario.SessionId);
        runner.Transcript = _ => snapshot;
        clock.Advance(TimeSpan.FromSeconds(479));
        await watchdog.SweepAsync(default);
        runner.TranscriptPulls.ShouldBe(0);
        clock.Advance(TimeSpan.FromSeconds(1));
        runner.TranscriptFault = new HttpRequestException("runner offline");
        await watchdog.SweepAsync(default);
        (await Notices()).ShouldBeEmpty();
        runner.TranscriptFault = null;
        await watchdog.SweepAsync(default);
        await watchdog.SweepAsync(default);
        var notice = (await Notices()).ShouldHaveSingleItem();
        notice.AgentId.ShouldBe(scenario.AgentId);
        notice.Headline.ShouldContain("prompt accepted 8 minutes ago, no answer");
        runner.TranscriptPulls.ShouldBe(2, "one failed read, one confirmed read, no repeat");
        (await scenario.SilencesAsync()).ShouldBe(1);

        await scenario.SeedEntryAsync(TranscriptKinds.Thinking, "answer", clock.GetUtcNow().UtcDateTime);
        (await Notices()).ShouldBeEmpty("attention must clear without another sweep");
        await scenario.SeedEntryAsync(TranscriptKinds.UserPrompt, "next", clock.GetUtcNow().UtcDateTime);
        snapshot = await ConfirmedTranscript.SnapshotAsync(view, scenario.SessionId);
        clock.Advance(TimeSpan.FromMinutes(9));
        await watchdog.SweepAsync(default);
        (await Notices()).ShouldHaveSingleItem().Headline.ShouldContain("9 minutes ago");
        (await scenario.SilencesAsync()).ShouldBe(2);
        runner.Inputs.ShouldBe(0);
        runner.Kills.ShouldBe(0);
        runner.GenerationStops.ShouldBe(0);
        runner.Starts.ShouldBe(0);
        runner.Releases.ShouldBe(0);
        runner.CompactionStops.ShouldBe(0);
        (await view.AgentSessions.SingleAsync(s => s.Id == scenario.SessionId)).Status.ShouldBe(SessionStatus.Running);
        (await view.SessionQueuedMessages.AnyAsync(m => m.AgentSessionId == scenario.SessionId)).ShouldBeFalse();
    }

    [Test]
    [Arguments("automatic")]
    [Arguments("prefixed-continuation")]
    [Arguments("parallel")]
    [Arguments("queued")]
    [Arguments("codex")]
    [Arguments("grok")]
    [Arguments("boot")]
    [Arguments("reply-on-pull")]
    public async Task silence_guard_excludes_non_candidates_and_late_answers(string shape)
    {
        var clock = new FakeTimeProvider();
        var runner = new ListedInventoryRunner();
        var watchdog = CreateWatchdog(runner, clock);
        await using var scenario = new Scenario();
        var at = clock.GetUtcNow().UtcDateTime;
        if (shape != "boot")
            await scenario.SeedEntryAsync(TranscriptKinds.TurnEnd, null, at.AddMinutes(-1));
        if (shape == "automatic")
            await scenario.SeedEntryAsync(TranscriptKinds.CompactBoundary, "Context compacted (auto)", at);
        if (shape == "parallel")
        {
            await scenario.SeedEntryAsync(TranscriptKinds.ToolCall, null, at, "a");
            await scenario.SeedEntryAsync(TranscriptKinds.ToolCall, null, at, "b");
            await scenario.SeedEntryAsync(TranscriptKinds.ToolResult, null, at, "b");
        }
        await scenario.SeedEntryAsync(shape == "queued" ? TranscriptKinds.QueuedUserPrompt : TranscriptKinds.UserPrompt,
            shape == "prefixed-continuation" ? new string('x', 208) + TranscriptKinds.CompactionContinuationPromptPrefix : "hello", at);
        await using var db = CreateContext();
        if (shape is "codex" or "grok")
            await db.AgentSessions.Where(s => s.Id == scenario.SessionId).ExecuteUpdateAsync(u =>
                u.SetProperty(s => s.AgentKind, shape == "codex" ? AgentKind.Codex : AgentKind.Grok));
        var snapshot = await ConfirmedTranscript.SnapshotAsync(db, scenario.SessionId);
        if (shape == "reply-on-pull")
        {
            var reply = new SessionRunnerTranscriptEvent(scenario.SessionId, snapshot.LastSequence + 1,
                TranscriptKinds.AssistantText, "reply", null, at.AddSeconds(2), "assistant", "done", null, null, null, null, null);
            snapshot = snapshot with { Entries = [..snapshot.Entries, reply], LastSequence = reply.Sequence };
        }
        runner.Transcript = _ => snapshot;
        clock.Advance(TimeSpan.FromMinutes(10));
        await watchdog.SweepAsync(default);
        (await scenario.SilencesAsync()).ShouldBe(0);
        if (shape == "reply-on-pull")
            (await db.TranscriptEntries.AnyAsync(t => t.AgentSessionId == scenario.SessionId && t.Uuid == "reply")).ShouldBeTrue();
    }

    private static QueuedInputWatchdogService CreateWatchdog(ISessionRunnerClient? runner = null, TimeProvider? clock = null,
        ThrowOnceSaveInterceptor? saveFault = null)
    {
        var settings = new SupervisionSettings();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseNpgsql(TestDbFixture.ConnectionString, npgsql =>
        {
            npgsql.MigrationsAssembly(AppDbContext.MigrationsAssembly);
            npgsql.SetPostgresVersion(16, 0);
        }).AddInterceptors(saveFault is null ? [] : [saveFault]));
        services.AddSingleton(clock ?? TimeProvider.System);
        if (runner is not null)
        {
            services.AddSingleton(runner);
            services.AddSingleton<IEventBus, MockEventBus>();
            services.AddOptions<AgentSessionSettings>();
            services.AddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
            services.AddSingleton<AgentSessionRuntime>();
            ConfirmedTranscript.AddIngestion(services);
        }
        services.AddSingleton(Options.Create(settings));
        services.AddScoped<IQueuedInputWatchdogStore, QueuedInputWatchdogStore>();
        services.AddScoped<ISessionOwnerLookupStore, SessionOwnerLookupStore>();
        services.AddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddSingleton<QueuedInputWatchdogService>();
        return services.BuildServiceProvider().GetRequiredService<QueuedInputWatchdogService>();
    }

    private static AppDbContext CreateContext() => new(TestDbFixture.CreateDbContextOptions());

    private sealed class Scenario : IAsyncDisposable
    {
        public Guid SessionId { get; } = Guid.NewGuid();
        public Guid AgentId { get; } = Guid.NewGuid();
        public long EnqueueSequence { get; private set; }
        private readonly List<Guid> _channels = [];
        private long _seq;

        public Task SeedWorkingPromptAsync() => SeedEntryAsync(TranscriptKinds.UserPrompt, "still working on it");

        public async Task SeedStuckEnqueueAsync(int minutesAgo, bool channelBound = false)
        {
            var at = DateTime.UtcNow.AddMinutes(-minutesAgo);
            await using var db = CreateContext();
            await EnsureLiveSessionAsync(db, at, channelBound);

            _seq++;
            EnqueueSequence = _seq;
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(),
                AgentSessionId = SessionId,
                Sequence = _seq,
                Kind = TranscriptKinds.QueueEnqueue,
                Text = "Hi",
                Timestamp = at,
                CreatedAt = at,
            });
            await db.SaveChangesAsync();
        }

        public async Task SeedEntryAsync(string kind, string? text, DateTime? at = null, string? toolId = null)
        {
            await using var db = CreateContext();
            await EnsureLiveSessionAsync(db, (at ?? DateTime.UtcNow).AddMinutes(-10), channelBound: false);
            _seq++;
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(),
                AgentSessionId = SessionId,
                Sequence = _seq,
                Kind = kind,
                Uuid = Guid.NewGuid().ToString("N"),
                ToolUseId = toolId,
                Text = text,
                Timestamp = at ?? DateTime.UtcNow,
                CreatedAt = at ?? DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        private async Task EnsureLiveSessionAsync(AppDbContext db, DateTime at, bool channelBound)
        {
            if (await db.AgentSessions.AnyAsync(s => s.Id == SessionId))
                return;

            db.AgentSessions.Add(new AgentSession
            {
                Id = SessionId,
                DefinitionName = "queued-input-watch",
                AgentKind = AgentKind.ClaudeCode,
                Status = SessionStatus.Running,
                Cwd = Path.GetTempPath(),
                Cols = 120,
                Rows = 30,
                CreatedAt = at,
                StartedAt = at,
                LastSeenAt = DateTime.UtcNow,
            });
            var name = $"qiw-{AgentId:N}"[..16];
            db.Agents.Add(new Agent
            {
                Id = AgentId,
                Name = name,
                Slug = name,
                WorkingDirectory = Path.GetTempPath(),
                Details = "CARD-0292 queued-input watchdog test.",
                Status = AgentStatus.Running,
                ModelLevel = AgentModelLevel.Frontier,
                IsPoolDelegate = true,
                PersistentSessionId = SessionId.ToString("D"),
                CreatedAt = at,
                UpdatedAt = at,
            });
            if (channelBound)
            {
                var channelId = Guid.NewGuid();
                db.ChatChannels.Add(new ChatChannel
                {
                    Id = channelId,
                    Provider = "telegram",
                    ExternalId = $"qiw-{Guid.NewGuid():N}",
                    Kind = ChatChannelKind.Direct,
                    AgentId = AgentId,
                    Enabled = true,
                    CreatedAt = at,
                    UpdatedAt = at,
                });
                _channels.Add(channelId);
            }
        }

        public async Task<List<AgentIncident>> IncidentsAsync()
        {
            await using var db = CreateContext();
            return await db.AgentIncidents
                .Where(i => i.SessionId == SessionId && i.Kind == AgentIncidentKind.QueuedInputNeverConverted)
                .OrderBy(i => i.CreatedAt)
                .ToListAsync();
        }

        public async Task<int> SilencesAsync()
        {
            await using var db = CreateContext();
            return await db.AgentIncidents.CountAsync(i => i.SessionId == SessionId && i.Kind == AgentIncidentKind.LivenessProbeFailed);
        }

        public async ValueTask DisposeAsync()
        {
            await using var db = CreateContext();
            await db.SessionRuntimeActions.Where(a => a.AgentSessionId == SessionId).ExecuteDeleteAsync();
            await db.AgentIncidents.Where(i => i.SessionId == SessionId).ExecuteDeleteAsync();
            await db.TranscriptEntries.Where(e => e.AgentSessionId == SessionId).ExecuteDeleteAsync();
            if (_channels.Count > 0)
                await db.ChatChannels.Where(c => _channels.Contains(c.Id)).ExecuteDeleteAsync();
            await db.Agents.Where(a => a.Id == AgentId)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.PersistentSessionId, (string?)null));
            await db.AgentSessions.Where(s => s.Id == SessionId).ExecuteDeleteAsync();
            await db.Agents.Where(a => a.Id == AgentId).ExecuteDeleteAsync();
        }
    }
}
