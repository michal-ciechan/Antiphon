using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public class HerdrLabelFollowPostgresTests
{
    [Test]
    public async Task Unrelated_edit_preserves_follow_authority()
    {
        await using var f = new HerdrLabelFollowDbFixture(); await f.StartAsync();
        await f.ManualAsync(); (await f.ReadAsync()).HerdrPlacementEditToken.ShouldBe(f.EditToken);
        (await f.ApplyAsync()).ShouldBeTrue(); (await f.ReadAsync()).HerdrTabLabel.ShouldBe("New");
    }

    [Test]
    public async Task Labels_and_watermark_commit_together_and_only_changes_notify()
    {
        await using var f = new HerdrLabelFollowDbFixture(); await f.StartAsync(); var original = await f.ReadAsync();
        var failing = f.Service(); failing.Boundary = (name, _) => name == "before-commit" ? Task.FromException(new IOException("rollback")) : Task.CompletedTask;
        await Should.ThrowAsync<IOException>(() => failing.ApplyAsync(f.AgentId, f.Dto, CancellationToken.None));
        var rolled = await f.ReadAsync(); rolled.HerdrTabLabel.ShouldBe("Old"); rolled.HerdrLabelFollowSequence.ShouldBe(0); f.Bus.Count.ShouldBe(0);
        f.Bus.BeforeRecord = async () => { var a = await f.ReadAsync(); a.HerdrTabLabel.ShouldBe("New"); a.HerdrLabelFollowSequence.ShouldBe(1); };
        (await f.ApplyAsync()).ShouldBeTrue(); (await f.ReadAsync()).UpdatedAt.ShouldBeGreaterThan(original.UpdatedAt);
        var timestamp = (await f.ReadAsync()).UpdatedAt;
        (await f.ApplyAsync()).ShouldBeFalse();
        f.Dto = f.Dto with { LabelObservation = f.Dto.LabelObservation! with { Sequence = 2 } }; (await f.ApplyAsync()).ShouldBeFalse();
        f.Dto = f.Dto with { LabelObservation = f.Dto.LabelObservation! with { Sequence = 3, ResultCode = "read_failed", TabLabel = null, WorkspaceLabel = null } }; (await f.ApplyAsync()).ShouldBeFalse();
        var final = await f.ReadAsync(); final.HerdrLabelFollowSequence.ShouldBe(3); final.UpdatedAt.ShouldBe(timestamp); f.Bus.Count.ShouldBe(1);
    }

    [Test]
    public async Task Sweep_is_independent_of_corroboration_and_turn_state()
    {
        await using var f = new HerdrLabelFollowDbFixture(); await f.StartAsync();
        await using (var db = f.Open())
        {
            var firstId = Guid.Parse("00000000-0000-0000-0000-000000000001"); var firstSession = Guid.NewGuid(); var now = f.Clock.GetUtcNow().UtcDateTime;
            db.Agents.Add(new Agent { Id = firstId, Name = "Unreachable", Slug = "unreachable", SessionBackend = SessionBackend.Herdr,
                HerdrTabLabel = "Old", PersistentSessionId = firstSession.ToString(), CreatedAt = now, UpdatedAt = now });
            db.AgentSessions.Add(new AgentSession { Id = firstSession, StandingAgentId = firstId, SessionBackend = SessionBackend.Herdr,
                Status = SessionStatus.Running, StartedAt = now, CreatedAt = now, LastSeenAt = now }); await db.SaveChangesAsync();
        }
        var calls = 0; f.Runner.GetOverride = (id, _) => { calls++; return id == f.SessionId ? Task.FromResult(f.Dto) : Task.FromException<Antiphon.Server.Application.Dtos.SessionRunnerSessionDto>(new IOException("offline")); };
        await f.Service().SweepAsync(CancellationToken.None); (await f.ReadAsync()).HerdrTabLabel.ShouldBe("New"); calls.ShouldBe(2);
    }
}
