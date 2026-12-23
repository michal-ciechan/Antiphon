using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// The standing boot attention projection and the prune's episode keys over the in-memory
/// <see cref="IStandingBootAttentionStore"/> and <see cref="IBootReplyStore"/> (CARD-1729 Phase 9). The C1156 feed and
/// prune cases stay on PostgreSQL in <c>StandingBootAttentionTests</c> and <c>StandingBootStatementBudgetTests</c>.
/// </summary>
[Category("Unit")]
public sealed class StandingBootAttentionProjectionUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task No_standing_pointer_is_one_read_and_an_empty_result()
    {
        var (store, replies) = (new InMemoryStandingBootAttentionStore(), new InMemoryBootReplyStore());
        store.Agents.Add(new Agent { Id = Guid.NewGuid(), Name = "pool", PersistentSessionId = Guid.NewGuid().ToString("D") });

        var result = await Project(store, replies);

        result.ShouldBeSameAs(StandingBootAttentionProjection.Result.Empty);
        store.Reads.ShouldBe(1);
        replies.Reads.ShouldBe(0);
    }

    [Test]
    [Arguments(10, AlertSeverity.Warning)]
    [Arguments(25, AlertSeverity.Error)]
    public async Task An_unanswered_prompt_past_its_due_projects_one_row_at_its_stage(int minutesAgo, AlertSeverity severity)
    {
        var (store, replies) = (new InMemoryStandingBootAttentionStore(), new InMemoryBootReplyStore());
        var (agent, session) = Standing(store);
        replies.Prompt(session.Id, 7, Now.AddMinutes(-minutesAgo));

        var result = await Project(store, replies);

        var item = result.Items.ShouldHaveSingleItem();
        item.Kind.ShouldBe(AttentionKind.LivenessProbeFailed);
        item.Severity.ShouldBe(severity);
        item.SessionId.ShouldBe(session.Id);
        item.AgentId.ShouldBe(agent.Id);
        item.Actions.ShouldBe([AttentionAction.OpenAgent, AttentionAction.OpenDrawer]);
        result.Covered.ShouldBe([session.Id]);
        result.TaskOwned.ShouldBeEmpty();
        result.AttachedReceipts.ShouldBeEmpty();
    }

    [Test]
    public async Task A_task_owned_or_answered_session_projects_no_row()
    {
        var (store, replies) = (new InMemoryStandingBootAttentionStore(), new InMemoryBootReplyStore());
        var (_, owned) = Standing(store);
        var (_, answered) = Standing(store);
        replies.Prompt(owned.Id, 3, Now.AddMinutes(-10));
        replies.Prompt(answered.Id, 3, Now.AddMinutes(-10));
        replies.Answered.Add(answered.Id);
        var task = new AgentTask { Id = Guid.NewGuid(), AgentSessionId = owned.Id, Status = AgentTaskStatus.Working };
        store.Tasks.Add(task);

        var result = await Project(store, replies);

        result.Items.ShouldBeEmpty();
        result.TaskOwned.ShouldBe([owned.Id]);
        result.Covered.ShouldBe([owned.Id, answered.Id], ignoreOrder: true);
    }

    [Test]
    public async Task A_receipt_read_fault_projects_from_the_clock_alone()
    {
        var (store, replies) = (new InMemoryStandingBootAttentionStore(), new InMemoryBootReplyStore());
        var (_, session) = Standing(store);
        replies.Prompt(session.Id, 4, Now.AddMinutes(-10));
        store.ReceiptFault = new InvalidOperationException("receipt read failed");

        var result = await Project(store, replies);

        result.Items.ShouldHaveSingleItem().Severity.ShouldBe(AlertSeverity.Warning);
        result.AttachedReceipts.ShouldBeEmpty();
    }

    [Test]
    public async Task A_readable_operator_receipt_attaches_and_shows_the_operator_stage()
    {
        var (store, replies) = (new InMemoryStandingBootAttentionStore(), new InMemoryBootReplyStore());
        var (agent, session) = Standing(store);
        replies.Prompt(session.Id, 4, Now.AddMinutes(-2));
        var prefix = StandingBootWatchPolicy.EpisodePrefix(SessionGeneration.Normalize(session.StartedAt), session.StartedAt, 4);
        var receipt = Receipt(agent.Id, session.Id, StandingBootWatchPolicy.Key(prefix, StandingBootWatchPolicy.Stage.NeedsOperator));
        store.Incidents.Add(receipt);

        var result = await Project(store, replies);

        result.Items.ShouldHaveSingleItem().Severity.ShouldBe(AlertSeverity.Error, "below the boot due, the receipt decides");
        result.AttachedReceipts.ShouldBe([receipt.Id]);
    }

    [Test]
    public async Task Current_episode_keys_cover_only_unresolved_receipt_holders()
    {
        var (store, replies) = (new InMemoryStandingBootAttentionStore(), new InMemoryBootReplyStore());
        var (agent, open) = Standing(store);
        var (_, answered) = Standing(store);
        var (_, noPrompt) = Standing(store);
        var (_, quiet) = Standing(store);
        foreach (var session in new[] { open, answered, noPrompt })
            store.Incidents.Add(Receipt(agent.Id, session.Id, StandingBootWatchPolicy.KeyPrefix + "old"));
        replies.Prompt(open.Id, 9, Now.AddMinutes(-3));
        replies.Prompt(answered.Id, 9, Now.AddMinutes(-3));
        replies.Prompt(quiet.Id, 9, Now.AddMinutes(-3));
        replies.Answered.Add(answered.Id);

        var keys = await StandingBootAttentionProjection.CurrentEpisodeKeysAsync(store, replies, CancellationToken.None);

        var prefix = StandingBootWatchPolicy.EpisodePrefix(SessionGeneration.Normalize(open.StartedAt), open.StartedAt, 9);
        keys.ShouldBe([
            StandingBootWatchPolicy.Key(prefix, StandingBootWatchPolicy.Stage.Detected),
            StandingBootWatchPolicy.Key(prefix, StandingBootWatchPolicy.Stage.NeedsOperator),
        ]);
    }

    private static Task<StandingBootAttentionProjection.Result> Project(
        IStandingBootAttentionStore store, IBootReplyStore replies) =>
        StandingBootAttentionProjection.ProjectAsync(store, replies, new DelegationSettings(), Now, NullLogger.Instance,
            CancellationToken.None);

    private static (Agent Agent, AgentSession Session) Standing(InMemoryStandingBootAttentionStore store)
    {
        var session = new AgentSession
        {
            Id = Guid.NewGuid(), DefinitionName = "claude", AgentKind = AgentKind.ClaudeCode, Status = SessionStatus.Running,
            Cwd = Path.GetTempPath(), CreatedAt = Now.AddHours(-1), StartedAt = Now.AddHours(-1), LastSeenAt = Now,
        };
        var agent = new Agent
        {
            Id = Guid.NewGuid(), Name = "standing" + Guid.NewGuid().ToString("N")[..6], AlwaysOn = true,
            PersistentSessionId = session.Id.ToString("D"),
        };
        store.Sessions.Add(session);
        store.Agents.Add(agent);
        return (agent, session);
    }

    private static AgentIncident Receipt(Guid agentId, Guid sessionId, string key) => new()
    {
        Id = Guid.NewGuid(), AgentId = agentId, SessionId = sessionId, Kind = AgentIncidentKind.LivenessProbeFailed,
        Severity = AlertSeverity.Warning, Message = "receipt", FailureReason = key, CreatedAt = Now,
    };
}
