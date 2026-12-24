using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Supervision;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2693. A Running session adopted by a restarted runner refuses every guarded Claude
/// write, and an idle one is never flushed, so its notes were never charged as withheld.
/// PendingNotesAged counts those never-attempted notes; an adopted idle session raises one
/// Error per session generation, combined per supervisor tick. Detection only.
/// </summary>
[Category("Integration")]
public class C2693DeafSessionTests
{
    private const string Runbook = "docs/incident-runbook-standing-agent-recovery.md";
    private static CancellationToken Ct => TestContext.Current!.Execution.CancellationToken;

    // V-1 and V-3: a never-attempted note counts only once aged, on a Running session that is not Working.
    [Test]
    public async Task NeverAttemptedAgedNoteCountsOnlyOnIdleRunningSession()
    {
        await using var f = await Scenario.CreateAsync();
        var idle = f.Session("idle");
        var aged = f.Note(idle, f.Now.AddMinutes(-16));
        var fresh = f.Session("fresh", adopted: true);
        f.Note(fresh, f.Now.AddMinutes(-5));
        var busy = f.Session("busy", adopted: true);
        f.Note(busy, f.Now.AddMinutes(-16));
        f.Working(busy);
        var stopped = f.Session("stopped", status: SessionStatus.Stopped, adopted: true);
        f.Note(stopped, f.Now.AddMinutes(-16));
        var held = f.Session("held", adopted: true);
        f.Note(held, f.Now.AddMinutes(-16), holdUntil: f.Now.AddMinutes(5));
        await f.Db.SaveChangesAsync(Ct);

        var items = await f.AgedAsync();
        var item = items.ShouldHaveSingleItem();
        item.SessionId.ShouldBe(idle.Id);
        item.MessageId.ShouldBe(aged.Id);
        item.Severity.ShouldBe(AlertSeverity.Warning);
        item.Title.ShouldContain("1 pending note");
        item.Evidence.ShouldContain("nothing was flushed or sent");
        item.ConditionKey.ShouldBe($"pending-notes-aged:{idle.Id:N}");

        await f.TickAsync();
        (await f.ErrorsAsync()).ShouldBeEmpty();
        f.Probed.ShouldBe([idle.Id]);
    }

    // V-2: adopted idle sessions raise one Error each, combined into one digest group, never repeated.
    [Test]
    public async Task AdoptedIdleSessionsRaiseOneCombinedErrorPerGeneration()
    {
        await using var f = await Scenario.CreateAsync();
        var gym = f.Session("Gym Orchestrator", adopted: true);
        f.Note(gym, f.Now.AddMinutes(-20));
        var slides = f.Session("slides Orchestrator", adopted: true);
        f.Note(slides, f.Now.AddHours(-30), withheld: f.Now.AddHours(-29));
        var orphan = f.Session(null, adopted: true);
        f.Note(orphan, f.Now.AddMinutes(-16));
        var plain = f.Session("not adopted");
        f.Note(plain, f.Now.AddMinutes(-16));
        var broken = f.Session("runner refused", adopted: true);
        f.Note(broken, f.Now.AddMinutes(-16));
        f.Refuse.Add(broken.Id);
        await f.Db.SaveChangesAsync(Ct);

        (await f.AgedAsync()).ShouldAllBe(i => i.Severity == AlertSeverity.Warning);
        await f.TickAsync();
        var alerts = await f.ErrorsAsync();
        alerts.Select(a => a.SessionId).ShouldBe([gym.Id, slides.Id, orphan.Id], ignoreOrder: true);
        alerts.Select(a => a.DedupKey).Distinct().ShouldHaveSingleItem().ShouldStartWith("supervisor:");
        foreach (var alert in alerts)
        {
            alert.Source.ShouldBe("supervisor");
            alert.Title.ShouldContain("Gym Orchestrator");
            alert.Title.ShouldContain("slides Orchestrator");
            alert.Title.ShouldContain(orphan.Id.ToString("N")[..8]);
            alert.Title.ShouldNotContain("not adopted");
            alert.Detail!.Length.ShouldBeLessThan(200);
            alert.Detail.ShouldContain(Runbook);
            alert.Detail.ShouldContain("stop and start");
        }
        alerts.Single(a => a.SessionId == gym.Id).AgentId.ShouldBe(gym.StandingAgentId);
        alerts.Single(a => a.SessionId == orphan.Id).AgentId.ShouldBeNull();

        var throttle = new AlertThrottle();
        var sink = Guid.NewGuid();
        foreach (var alert in alerts)
            throttle.Enqueue(sink, alert);
        var group = throttle.Reserve(sink, f.Now, TimeSpan.FromMinutes(5), false).ShouldHaveSingleItem();
        group.Count.ShouldBe(3);
        group.Severity.ShouldBe(AlertSeverity.Error);

        var items = await f.AgedAsync();
        items.Count.ShouldBe(5);
        foreach (var session in new[] { gym, slides, orphan })
        {
            var item = items.Single(i => i.SessionId == session.Id);
            item.Severity.ShouldBe(AlertSeverity.Error);
            item.Evidence.ShouldContain(Runbook);
            item.Evidence.ShouldContain("stop and start");
        }
        items.Single(i => i.SessionId == plain.Id).Severity.ShouldBe(AlertSeverity.Warning);
        items.Single(i => i.SessionId == broken.Id).Severity.ShouldBe(AlertSeverity.Warning);

        f.Probed.Clear();
        f.Clock.Advance(TimeSpan.FromMinutes(10));
        await f.TickAsync();
        (await f.ErrorsAsync()).Count.ShouldBe(3);
        f.Probed.ShouldBe([plain.Id, broken.Id], ignoreOrder: true);

        var later = f.Session("late Orchestrator", adopted: true);
        f.Note(later, f.Now.AddMinutes(-16));
        await f.Db.SaveChangesAsync(Ct);
        await f.TickAsync();
        var all = await f.ErrorsAsync();
        all.Count.ShouldBe(4);
        var single = all.Single(a => a.SessionId == later.Id);
        single.DedupKey.ShouldNotBe(alerts[0].DedupKey);
        single.Title.ShouldContain("late Orchestrator");
        single.Title.ShouldNotContain("Gym Orchestrator");
    }

    // V-4: delivery clears the item; a relaunch under a new generation clears the episode, and the
    // episode's alert outlives retention while its generation is current.
    [Test]
    public async Task DeliveryOrRelaunchClearsTheEpisode()
    {
        await using var f = await Scenario.CreateAsync();
        var delivered = f.Session("delivered", adopted: true);
        var note = f.Note(delivered, f.Now.AddMinutes(-16));
        var relaunched = f.Session("relaunched", adopted: true);
        f.Note(relaunched, f.Now.AddMinutes(-16));
        await f.Db.SaveChangesAsync(Ct);
        await f.TickAsync();
        (await f.ErrorsAsync()).Count.ShouldBe(2);

        note.Status = QueuedMessageStatus.Sent;
        note.SentAt = f.Now;
        f.Clock.Advance(TimeSpan.FromDays(31));
        await f.Db.SaveChangesAsync(Ct);
        await f.PruneAsync();
        (await f.ErrorsAsync()).Count.ShouldBe(2);
        var item = (await f.AgedAsync()).ShouldHaveSingleItem();
        item.SessionId.ShouldBe(relaunched.Id);
        item.Severity.ShouldBe(AlertSeverity.Error);
        await f.TickAsync();
        (await f.ErrorsAsync()).Count.ShouldBe(2);

        f.Clock.Advance(TimeSpan.FromMinutes(1));
        relaunched.StartedAt = f.Now;
        f.Adopted.Remove(relaunched.Id);
        await f.Db.SaveChangesAsync(Ct);
        (await f.AgedAsync()).Single().Severity.ShouldBe(AlertSeverity.Warning);
        await f.TickAsync();
        (await f.ErrorsAsync()).Count.ShouldBe(2);
        await f.PruneAsync();
        (await f.ErrorsAsync()).Single().SessionId.ShouldBe(delivered.Id);

        f.Adopted.Add(relaunched.Id);
        await f.TickAsync();
        (await f.ErrorsAsync()).Count(a => a.SessionId == relaunched.Id).ShouldBe(1);
        (await f.AgedAsync()).Single().Severity.ShouldBe(AlertSeverity.Error);

        f.Clock.Advance(TimeSpan.FromMinutes(1));
        relaunched.StartedAt = f.Now;
        delivered.Status = SessionStatus.Stopped;
        await f.Db.SaveChangesAsync(Ct);
        await f.PruneAsync(f.Now.AddMinutes(1));
        (await f.ErrorsAsync()).ShouldBeEmpty();
    }

    private sealed class Scenario : IAsyncDisposable
    {
        private readonly IsolatedTestSchema _schema;
        private readonly AgentSupervisionTests.Harness _harness;
        private long _sequence;
        public string Root { get; } = Directory.CreateTempSubdirectory("c2693-").FullName;
        public AppDbContext Db { get; }
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2025, 1, 1, 12, 0, 0, TimeSpan.Zero));
        public DateTime Now => Clock.GetUtcNow().UtcDateTime;
        public HashSet<Guid> Adopted { get; } = [];
        public HashSet<Guid> Refuse { get; } = [];
        public List<Guid> Probed { get; } = [];

        public static async Task<Scenario> CreateAsync() => new(await TestDbFixture.CreateIsolatedSchemaAsync());

        private Scenario(IsolatedTestSchema schema)
        {
            _schema = schema;
            Db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
            var runner = new FakeSessionRunnerClient
            {
                ListOverride = _ => Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>([]),
                GetOverride = (id, _) =>
                {
                    lock (Probed) Probed.Add(id);
                    if (Refuse.Contains(id))
                        throw new HttpRequestException("fixture runner refused");
                    return Task.FromResult(new SessionRunnerSessionDto(id, 1, Now, "Running", null,
                        AgentExitReason.Unknown, 0, Adopted: Adopted.Contains(id)));
                },
            };
            _harness = AgentSupervisionTests.BuildHarness(Root, [], new SupervisionSettings(), runner,
                connectionString: schema.ConnectionString,
                configure: services => services.AddSingleton<TimeProvider>(Clock));
        }

        public AgentSession Session(string? name, SessionStatus status = SessionStatus.Running, bool adopted = false)
        {
            var id = Guid.NewGuid();
            Guid? owner = null;
            if (name is not null)
            {
                owner = Guid.NewGuid();
                Db.Agents.Add(new Agent { Id = owner.Value, Name = name, Slug = $"agent-{owner:N}", WorkingDirectory = Root,
                    Status = AgentStatus.Running, PersistentSessionId = id.ToString("D"), CreatedAt = Now, UpdatedAt = Now });
            }
            if (adopted)
                Adopted.Add(id);
            var generation = Now.AddHours(-1);
            return Db.AgentSessions.Add(new AgentSession { Id = id, StandingAgentId = owner, Cwd = Root,
                AgentKind = AgentKind.ClaudeCode, DefinitionName = "fake", Status = status, CreatedAt = generation,
                StartedAt = generation, LastSeenAt = generation }).Entity;
        }

        public SessionQueuedMessage Note(AgentSession session, DateTime created, DateTime? withheld = null,
            DateTime? holdUntil = null) =>
            Db.SessionQueuedMessages.Add(new SessionQueuedMessage
            {
                Id = Guid.NewGuid(), AgentSessionId = session.Id, Body = "antiphon note", Sequence = ++_sequence,
                Status = QueuedMessageStatus.Pending, Origin = QueuedMessageOrigin.System, CreatedAt = created,
                HoldUntil = holdUntil, WithholdCount = withheld is null ? 0 : 1, FirstWithheldAt = withheld,
                LastWithheldAt = withheld,
                LastWithholdReason = withheld is null ? null : DialogDeliveryAdmission.AdoptedSession,
            }).Entity;

        public void Working(AgentSession session) => Db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = 1, Kind = "UserPrompt",
            Text = "operator prompt", Timestamp = Now.AddMinutes(-1),
        });

        public async Task<List<AttentionItemDto>> AgedAsync()
        {
            await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(_schema.ConnectionString));
            var feed = await AttentionServiceFixture.BuildService(new FakeSessionRunnerClient(), db: db, timeProvider: Clock)
                .GetAsync(Ct);
            return feed.Items.Where(i => i.Kind == AttentionKind.PendingNotesAged).ToList();
        }

        public async Task TickAsync()
        {
            await using var scope = _harness.Provider.CreateAsyncScope();
            (await scope.ServiceProvider.GetRequiredService<AgentSupervisorService>().TickAsync(Ct))
                .ShouldBe(0, string.Join("\n", _harness.SupervisorLog));
        }

        public async Task PruneAsync(DateTime? cutoff = null)
        {
            await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(_schema.ConnectionString));
            await AlertDigestFlushHostedService.PruneExpiredAsync(db, cutoff ?? Now.AddDays(-30), Ct);
        }

        public Task<List<Alert>> ErrorsAsync() => Db.Alerts.AsNoTracking()
            .Where(a => a.Severity == AlertSeverity.Error).OrderBy(a => a.CreatedAt).ToListAsync(Ct);

        public async ValueTask DisposeAsync()
        {
            await _harness.DisposeAsync();
            await Db.DisposeAsync();
            await _schema.DisposeAsync();
            Directory.Delete(Root, recursive: true);
        }
    }
}
