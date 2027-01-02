using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public class SpecialistSeatAttentionTests
{
    [Test]
    [Arguments(AgentTaskRole.Check, true)]
    [Arguments(AgentTaskRole.Check, false)]
    [Arguments(AgentTaskRole.Distill, false)]
    [Arguments(AgentTaskRole.Diagnose, false)]
    public async Task C2946_One_entry_names_the_blocker_and_clears_on_recovery(AgentTaskRole role, bool missed)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var clock = new FakeTimeProvider(new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;
        var settings = new DelegationSettings { CheckInterpreterEnabled = role == AgentTaskRole.Check };
        var seat = new Agent
        {
            Id = Guid.NewGuid(), Name = "Interpreter", Slug = settings.CheckInterpreterAgentSlug,
            AlwaysOn = true, CreatedAt = now, UpdatedAt = now, Status = AgentStatus.Running,
        };
        var session = new AgentSession { Id = Guid.NewGuid(), Status = SessionStatus.Running, StartedAt = now.AddHours(-1) };
        seat.PersistentSessionId = session.Id.ToString("D");
        var task = new AgentTask
        {
            Id = Guid.NewGuid(), AgentId = seat.Id, AgentSessionId = session.Id, Role = role,
            CreatedAt = now.AddHours(-1), DispatchedAt = now.AddMinutes(-30), Status = AgentTaskStatus.Blocked,
        };
        task.RootTaskId = task.Id;
        var subject = new AgentTask { Id = Guid.NewGuid(), Role = AgentTaskRole.Code,
            CreatedAt = now, Status = AgentTaskStatus.Succeeded, CompletedAt = now };
        subject.RootTaskId = subject.Id;
        db.AddRange(seat, session, task, subject, new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Blocked, At = now, Detail = "held",
        });
        var attention = new AttentionService(new AttentionStore(db), new BridgeQueueHarness.EmptyRunnerClient(),
            Options.Create(new SupervisionSettings { Enabled = false }), Options.Create(settings), clock,
            NullLogger<AttentionService>.Instance);
        async Task<List<AttentionItemDto>> Feed() =>
            (await attention.GetAsync(default, includeProgressProbe: false)).Items
                .Where(i => i.Kind == AttentionKind.StandingSpecialistHealth).ToList();
        void Check(int minute, string? reading = null) => db.AgentTaskEvents.Add(new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = subject.Id, Type = AgentTaskEventType.Check,
            At = now.AddMinutes(minute), Detail = AgentTaskCheckService.ComposeEventDetail(reading, null, "digest"),
        });
        if (missed)
        {
            Check(0, "Working on the tests");
            Check(1);
            Check(2);
        }
        await db.SaveChangesAsync();
        clock.Advance(TimeSpan.FromMinutes(missed ? 3 : 10));
        (await Feed()).ShouldBeEmpty();
        if (missed)
        {
            var checkId = await db.AgentTaskEvents.Where(e => e.AgentTaskId == subject.Id)
                .OrderByDescending(e => e.At).Select(e => e.Id).FirstAsync();
            var queue = new SessionMessageQueueStore(db);
            foreach (var marker in new[] { "nudge", "operator", "hold-released" })
                await queue.AddExpectationAuditAsync(Guid.NewGuid(), $"[\"{checkId:D}\"]",
                    $"[expectation-{marker}:{Guid.NewGuid():D}] audit", ExpectationLedger.AuditAuthor,
                    now.AddMinutes(2).AddSeconds(30), default);
            await db.SaveChangesAsync();
            (await Feed()).ShouldBeEmpty("expectation audits cannot turn two misses into three");
            Check(3);
        }
        else clock.Advance(TimeSpan.FromSeconds(1));
        await db.SaveChangesAsync();
        var item = (await Feed()).ShouldHaveSingleItem();
        item.TaskId.ShouldBe(task.Id);
        item.Title.ShouldContain(DelegationReportFormatter.Short(task.Id));
        item.Actions.ShouldContain(AttentionAction.OpenDrawer);
        clock.Advance(TimeSpan.FromMinutes(8));
        (await Feed()).ShouldHaveSingleItem().TaskId.ShouldBe(task.Id);
        if (missed)
        {
            db.StandingSpecialistHealths.Add(new StandingSpecialistHealth
            {
                AgentId = seat.Id, Status = StandingSpecialistHealthStatus.Unavailable, UpdatedAt = now,
            });
            await db.SaveChangesAsync();
            (await Feed()).ShouldContain(i => i.Title == "Check interpreter: Unavailable");
        }
        task.Status = AgentTaskStatus.Failed;
        task.CompletedAt = clock.GetUtcNow().UtcDateTime;
        if (missed)
        {
            await db.SaveChangesAsync();
            var items = await Feed();
            items.Count.ShouldBe(2);
            items.Single(i => i.ConditionKey == "specialist-check-missed").TaskId.ShouldBe(subject.Id);
            items.ShouldContain(i => i.Title == "Check interpreter: Unavailable");
            Check(11, "Working on the tests");
        }
        await db.SaveChangesAsync();
        if (missed) (await Feed()).ShouldHaveSingleItem().Title.ShouldBe("Check interpreter: Unavailable");
        else (await Feed()).ShouldBeEmpty();
    }
}
