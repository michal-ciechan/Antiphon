using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public class HerdrLabelFollowTests
{
    [Test]
    public async Task Current_pointer_must_still_name_the_session()
    {
        var f = new HerdrLabelFollowMemoryFixture();
        f.Mutate((a, _) => a.PersistentSessionId = Guid.NewGuid().ToString());
        (await f.ApplyAsync()).ShouldBeFalse(); f.Agent!.HerdrTabLabel.ShouldBe("Old");
    }

    [Test][Arguments("launch")][Arguments("session")]
    public async Task Physical_owner_must_match_both_launch_and_session(string arm)
    {
        var f = new HerdrLabelFollowMemoryFixture();
        if (arm == "launch") f.Dto = f.Dto with { LabelObservation = f.Dto.LabelObservation! with { Intent = f.Dto.LabelObservation!.Intent with { StandingAgentId = Guid.NewGuid() } } };
        else f.Mutate((_, s) => s.StandingAgentId = Guid.NewGuid());
        (await f.ApplyAsync()).ShouldBeFalse(); f.Agent!.HerdrTabLabel.ShouldBe("Old");
    }

    [Test]
    [Arguments("attached")][Arguments("pool")][Arguments("agent-backend")][Arguments("session-backend")]
    [Arguments("stopped")][Arguments("failed")][Arguments("ended")][Arguments("deleted")][Arguments("card")]
    public async Task Only_live_standing_herdr_agents_are_eligible(string arm)
    {
        var f = new HerdrLabelFollowMemoryFixture();
        if (arm == "attached") f.Dto = f.Dto with { HerdrOrigin = HerdrPaneOrigins.Attached, LabelObservation = f.Dto.LabelObservation! with { Origin = HerdrPaneOrigins.Attached } };
        else if (arm == "deleted") f.Agent = null;
        else f.Mutate((a, session) =>
        {
            switch (arm)
            {
                case "pool": a.IsPoolDelegate = true; break;
                case "agent-backend": a.SessionBackend = SessionBackend.PtyHost; break;
                case "session-backend": session.SessionBackend = SessionBackend.PtyHost; break;
                case "stopped": session.Status = SessionStatus.Stopped; break;
                case "failed": session.Status = SessionStatus.Failed; break;
                case "ended": session.EndedAt = f.Clock.GetUtcNow().UtcDateTime; break;
                case "card": session.CardId = Guid.NewGuid(); break;
            }
        });
        var service = f.Service(); (await service.ApplyAsync(f.AgentId, f.Dto, CancellationToken.None)).ShouldBeFalse(); service.ConditionalWrites.ShouldBe(0);
        if (arm != "deleted") f.Agent!.HerdrTabLabel.ShouldBe("Old");
    }

    [Test][Arguments(false)][Arguments(true)]
    public async Task Same_id_new_generation_rejects_old_observation(bool missing)
    {
        var f = new HerdrLabelFollowMemoryFixture();
        if (missing) f.Dto = f.Dto with { AcceptedStartedAt = null };
        else f.Mutate((_, s) => s.StartedAt = s.StartedAt.AddTicks(10));
        (await f.ApplyAsync()).ShouldBeFalse(); f.Agent!.HerdrTabLabel.ShouldBe("Old");
    }

    [Test]
    public async Task Older_or_duplicate_sequence_cannot_roll_back_labels()
    {
        var f = new HerdrLabelFollowMemoryFixture(); var old = f.Dto;
        f.Dto = old with { LabelObservation = old.LabelObservation! with { Sequence = 2, TabLabel = "Latest" } };
        (await f.ApplyAsync()).ShouldBeTrue(); (await f.ApplyAsync()).ShouldBeFalse(); f.Dto = old; (await f.ApplyAsync()).ShouldBeFalse();
        f.Agent!.HerdrTabLabel.ShouldBe("Latest"); f.Bus.Count.ShouldBe(1);
    }

    [Test]
    [Arguments("expiry")][Arguments("past")][Arguments("future")][Arguments("unverified")][Arguments("refusal")][Arguments("in-progress")]
    [Arguments("expiry-before")][Arguments("future-boundary")]
    public async Task Expired_future_or_unverified_observation_is_ignored(string arm)
    {
        var f = new HerdrLabelFollowMemoryFixture(); var o = f.Dto.LabelObservation!; var now = f.Clock.GetUtcNow().UtcDateTime;
        f.Dto = f.Dto with { LabelObservation = arm switch {
            "expiry" => o with { ExpiresAtUtc = now }, "past" => o with { ExpiresAtUtc = now.AddTicks(-1) },
            "expiry-before" => o with { ExpiresAtUtc = now.AddTicks(1) }, "future" => o with { CompletedAtUtc = now.AddSeconds(30).AddTicks(1) },
            "future-boundary" => o with { CompletedAtUtc = now.AddSeconds(30) }, "unverified" => o with { PositivelyVerified = false },
            "refusal" => o with { ResultCode = "read_failed" }, _ => o with { ResultCode = "in-progress" } } };
        var valid = arm is "expiry-before" or "future-boundary";
        (await f.ApplyAsync()).ShouldBe(valid); f.Agent!.HerdrTabLabel.ShouldBe(valid ? "New" : "Old");
    }

    [Test][Arguments("tab")][Arguments("workspace")]
    public async Task Null_pins_are_never_created_even_with_claimed_intent(string field)
    {
        var f = new HerdrLabelFollowMemoryFixture();
        f.Mutate((a, _) => { if (field == "tab") a.HerdrTabLabel = null; else a.HerdrWorkspaceLabel = null; });
        await f.ApplyAsync(); var a = f.Agent!; (field == "tab" ? a.HerdrTabLabel : a.HerdrWorkspaceLabel).ShouldBeNull();
    }

    [Test][Arguments("tab")][Arguments("workspace")]
    public async Task Null_launch_intent_cannot_authorize_follow(string field)
    {
        var f = new HerdrLabelFollowMemoryFixture(); var o = f.Dto.LabelObservation!;
        f.Dto = f.Dto with { LabelObservation = o with { Intent = field == "tab" ? o.Intent with { TabLabel = null } : o.Intent with { WorkspaceLabel = null } } };
        await f.ApplyAsync(); var a = f.Agent!; (field == "tab" ? a.HerdrTabLabel : a.HerdrWorkspaceLabel).ShouldBe(field == "tab" ? "Old" : "Old workspace");
    }

    [Test][Arguments(0)][Arguments(-1)]
    public void Invalid_sweep_settings_refuse_startup(int value)
    { var s = new HerdrLabelFollowSettings(); s.SweepPeriodSeconds.ShouldBe(60); s.SweepPeriodSeconds = value; Should.Throw<OptionsValidationException>(s.Validate); }

    [Test]
    public async Task Disabled_sweep_polls_nothing()
    { var f = new HerdrLabelFollowMemoryFixture(); f.Settings.Enabled = false;
        await f.Service().SweepAsync(CancellationToken.None); f.Clock.Advance(TimeSpan.FromMinutes(1)); await f.Service().SweepAsync(CancellationToken.None); f.Polls.ShouldBe(0); }

}
