using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>CARD-0711: a racing push whose change conflicts. The races without a conflict are in
/// <see cref="AgentTaskLandTargetRaceControlledTests"/>.</summary>
[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class AgentTaskLandTargetRaceTests
{
    [Test]
    public async Task C711_ConflictOnRetryRefusesAsConflict()
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var f = h.Fixture;
        var reviewed = await h.AddSourceAsync();
        var pushes = 0;
        string? intruder = null;
        f.Git.BeforeCommand = async (_, a) =>
        {
            if (a.Count > 0 && a[0] == "push" && pushes++ < 1)
                intruder = await f.PushIndependentAsync("intruder-conflict", "feature.txt", "intruder content\n");
            return null;
        };

        var requested = await h.RequestAsync(expectedSourceSha: reviewed);
        await h.RunQueuedAsync();

        intruder.ShouldNotBeNull();
        await using var db = h.CreateContext();
        var ops = await OperationsAsync(db, f.TaskId);
        ops.Count.ShouldBe(2);
        AssertRaced(ops[0], pushExit: 1);
        ops[1].Phase.ShouldBe(LandPhase.Refused);
        ops[1].LastReason.ShouldBe("rebase_conflict");
        var request = await db.AgentTaskLandRequests.AsNoTracking().SingleAsync(r => r.Id == requested.RequestId);
        request.State.ShouldBe(LandRequestState.NeedsResolution);
        var conflict = await db.AgentTaskEvents.AsNoTracking().SingleAsync(e => e.LandRequestId == requested.RequestId && e.Type == AgentTaskEventType.Conflicted);
        conflict.Detail.ShouldContain("feature.txt");
        f.Git.Trace.Count(a => a.Length > 0 && a[0] == "push").ShouldBe(1);
        (await Read(f, f.Remote, "rev-parse", f.TargetRef)).ShouldBe(intruder);
        (await Read(f, f.Source, "rev-parse", "HEAD")).ShouldBe(reviewed);
        (await db.AgentTaskEvents.CountAsync(e => e.LandRequestId == requested.RequestId && e.Type == AgentTaskEventType.Warning)).ShouldBe(1);
    }

    private static void AssertRaced(AgentTaskLanding op, int? pushExit)
    {
        op.SchemaVersion.ShouldBe(3);
        op.Phase.ShouldBe(LandPhase.Refused);
        op.Publication.ShouldBe(LandPublicationOutcome.Refused);
        op.LastReason.ShouldBe("remote_changed_before_push");
        op.PushExitCode.ShouldBe(pushExit);
        op.Active.ShouldBeFalse();
    }

    private static async Task<string> Read(LandingGitFixture f, string path, params string[] args)
    {
        var reader = new LandingGitFixture.FixtureGit(Path.Combine(f.Root, "home"), f.TaskId);
        var result = await reader.RunAsync(path, args, CancellationToken.None);
        result.Succeeded.ShouldBeTrue(result.Diagnostic);
        return result.Output.Trim();
    }

    private static async Task<List<AgentTaskLanding>> OperationsAsync(AppDbContext db, Guid taskId) =>
        await db.AgentTaskLandings.AsNoTracking().Where(o => o.TaskId == taskId).OrderBy(o => o.CreatedAt).ToListAsync();
}
