using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[NotInParallel]
public class CapacityRecoveryCompatibilityTests
{
    [Test]
    public async Task Card0412_V23_legacy_available_for_stranded_current_session()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var sessionId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using (var db = CapacityRecoveryTestSupport.CreateContext(schema))
        {
            db.AgentSessions.Add(new AgentSession
            {
                Id = sessionId,
                DefinitionName = "fake",
                AgentKind = AgentKind.ClaudeCode,
                Status = SessionStatus.Running,
                Cwd = Path.GetTempPath(),
                Cols = 120,
                Rows = 30,
                CreatedAt = now.AddHours(-4),
                StartedAt = now.AddHours(-4),
                LastSeenAt = now,
            });
            db.ApiErrorRecoveries.Add(new ApiErrorRecovery
            {
                Id = Guid.NewGuid(),
                AgentSessionId = sessionId,
                StubSequence = 2,
                Classification = ApiErrorClassification.Wall,
                DetectedAt = now.AddHours(-3),
                ResolvedAt = now.AddHours(-3),
                ResolvedReason = ApiErrorRecoveryReasons.WallParked,
            });
            await db.SaveChangesAsync();
        }

        var (service, _, _) = CapacityRecoveryTestSupport.CreateService(schema, batch: 100);
        var first = await service.ReconcileCompatibilityAsync(CancellationToken.None);
        first.ShouldBeGreaterThanOrEqualTo(1);
        var second = await service.ReconcileCompatibilityAsync(CancellationToken.None);
        await using var verify = CapacityRecoveryTestSupport.CreateContext(schema);
        var wait = await verify.CapacityRecoveryWaits.SingleAsync(
            w => w.ConsumerKey == $"session:{sessionId:N}");
        wait.CompatibilityResult.ShouldBe(CapacityRecoveryCompatibilityResult.LegacyAvailable);
        (await verify.CapacityRecoveryWaits.CountAsync(w => w.ConsumerKey == $"session:{sessionId:N}"))
            .ShouldBe(1);
        second.ShouldBeGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task Card0412_V23_older_than_180_minutes_is_included()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var sessionId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using (var db = CapacityRecoveryTestSupport.CreateContext(schema))
        {
            db.AgentSessions.Add(new AgentSession
            {
                Id = sessionId,
                DefinitionName = "fake",
                AgentKind = AgentKind.ClaudeCode,
                Status = SessionStatus.Running,
                Cwd = Path.GetTempPath(),
                Cols = 120,
                Rows = 30,
                CreatedAt = now.AddHours(-6),
                StartedAt = now.AddHours(-6),
                LastSeenAt = now.AddHours(-5),
            });
            db.ApiErrorRecoveries.Add(new ApiErrorRecovery
            {
                Id = Guid.NewGuid(),
                AgentSessionId = sessionId,
                StubSequence = 1,
                Classification = ApiErrorClassification.Wall,
                DetectedAt = now.AddHours(-5),
                ResolvedReason = ApiErrorRecoveryReasons.WallModelPaused,
                ResolvedAt = now.AddHours(-5),
            });
            await db.SaveChangesAsync();
        }

        var (service, _, _) = CapacityRecoveryTestSupport.CreateService(schema);
        await service.ReconcileCompatibilityAsync(CancellationToken.None);
        await using var verify = CapacityRecoveryTestSupport.CreateContext(schema);
        (await verify.CapacityRecoveryWaits.CountAsync(w => w.SessionId == sessionId)).ShouldBe(1);
    }

    [Test]
    public async Task Card0412_V23_reconcile_runs_compatibility()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var sessionId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using (var db = CapacityRecoveryTestSupport.CreateContext(schema))
        {
            db.AgentSessions.Add(new AgentSession
            {
                Id = sessionId,
                DefinitionName = "fake",
                AgentKind = AgentKind.ClaudeCode,
                Status = SessionStatus.Running,
                Cwd = Path.GetTempPath(),
                Cols = 120,
                Rows = 30,
                CreatedAt = now.AddHours(-4),
                StartedAt = now.AddHours(-4),
                LastSeenAt = now,
            });
            db.ApiErrorRecoveries.Add(new ApiErrorRecovery
            {
                Id = Guid.NewGuid(),
                AgentSessionId = sessionId,
                StubSequence = 2,
                Classification = ApiErrorClassification.Wall,
                DetectedAt = now.AddHours(-3),
                ResolvedAt = now.AddHours(-3),
                ResolvedReason = ApiErrorRecoveryReasons.WallParked,
            });
            await db.SaveChangesAsync();
        }

        var (service, _, _) = CapacityRecoveryTestSupport.CreateService(schema, jitterSeconds: 0);
        await service.ReconcileAsync(CancellationToken.None);
        await using var verify = CapacityRecoveryTestSupport.CreateContext(schema);
        var wait = await verify.CapacityRecoveryWaits.SingleAsync(
            w => w.ConsumerKey == $"session:{sessionId:N}");
        wait.CompatibilityResult.ShouldBe(CapacityRecoveryCompatibilityResult.LegacyAvailable);
    }
}
