using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// The standing boot observation's predicate reads over the in-memory <see cref="IBootReplyStore"/> (CARD-1729 Phase 9).
/// The sweep's end-to-end receipts stay on PostgreSQL in <c>StandingBootWatchdogTests</c>.
/// </summary>
[Category("Unit")]
public sealed class StandingBootWatchObservationUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task A_task_owned_session_reads_nothing_and_leaves_the_prompt_unknown()
    {
        var store = new InMemoryBootReplyStore();
        var session = Session();
        store.Prompt(session.Id, 3, session.StartedAt.AddMinutes(1));

        var observation = await Read(store, session, StandingBootTaskOwner.Working, watched: 3);

        store.Reads.ShouldBe(0);
        observation.TaskOwner.ShouldBe(StandingBootTaskOwner.Working);
        observation.ReplyObserved.ShouldBeNull();
        observation.PromptSequence.ShouldBeNull();
        observation.IdentityMatches.ShouldBeNull();
    }

    [Test]
    public async Task A_model_reply_since_the_launch_stops_before_the_prompt_read()
    {
        var store = new InMemoryBootReplyStore();
        var session = Session();
        store.Answered.Add(session.Id);
        store.Prompt(session.Id, 3, session.StartedAt.AddMinutes(1));

        var observation = await Read(store, session, StandingBootTaskOwner.None, watched: 3);

        store.Reads.ShouldBe(1, "only the reply EXISTS");
        observation.ReplyObserved.ShouldBe(true);
        observation.PromptSequence.ShouldBeNull();
    }

    [Test]
    [Arguments(5L, true)]
    [Arguments(4L, false)]
    [Arguments(null, false)]
    public async Task The_latest_real_prompt_is_the_identity_the_armed_watch_must_name(long? watched, bool matches)
    {
        var store = new InMemoryBootReplyStore();
        var session = Session();
        store.Prompt(session.Id, 1, session.StartedAt.AddMinutes(-5), text: "before the launch");
        store.Prompt(session.Id, 4, session.StartedAt.AddMinutes(1));
        store.Prompt(session.Id, 5, session.StartedAt.AddMinutes(2), kind: "QueuedUserPrompt", text: "refined");

        var observation = await Read(store, session, StandingBootTaskOwner.None, watched);

        observation.ReplyObserved.ShouldBe(false);
        observation.PromptSequence.ShouldBe(5);
        observation.PromptAt.ShouldBe(session.StartedAt.AddMinutes(2));
        observation.PromptKind.ShouldBe("QueuedUserPrompt");
        observation.IdentityMatches.ShouldBe(matches);
        observation.OwnerCount.ShouldBe(1);
        observation.SessionLive.ShouldBe(true);
    }

    [Test]
    public async Task No_prompt_since_the_launch_is_no_identity()
    {
        var store = new InMemoryBootReplyStore();
        var session = Session();

        var observation = await Read(store, session, StandingBootTaskOwner.None, watched: 2);

        observation.ReplyObserved.ShouldBe(false);
        observation.PromptSequence.ShouldBeNull();
        observation.PromptKind.ShouldBeNull();
        observation.IdentityMatches.ShouldBe(false);
    }

    private static Task<StandingBootWatchObservation> Read(
        IBootReplyStore store, AgentSession session, StandingBootTaskOwner taskOwner, long? watched) =>
        StandingBootWatchObservation.ReadAsync(store, session, [new StandingBootOwner(Guid.NewGuid(), true)], taskOwner,
            watched, bootWaitMinutes: 10, modelWaitMinutes: 20, Now, CancellationToken.None);

    private static AgentSession Session() => new()
    {
        Id = Guid.NewGuid(),
        DefinitionName = "claude",
        AgentKind = AgentKind.ClaudeCode,
        Status = SessionStatus.Running,
        Cwd = Path.GetTempPath(),
        CreatedAt = Now.AddMinutes(-30),
        StartedAt = Now.AddMinutes(-30),
        LastSeenAt = Now,
    };
}
