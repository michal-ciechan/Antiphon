using Microsoft.Extensions.DependencyInjection.Extensions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.Pty;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Orchestration;
using Antiphon.Server.Infrastructure.WorkspaceHooks;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
// Ungrouped on purpose: PollTickAsync sweeps the assembly-wide test database — the tempRoot
// prefix scope (InternalTrackerRepositoryPathPrefix) pins Internal boards to this test, but
// every NON-Internal board anywhere in the DB passes the scope filter, for the candidate,
// reconcile AND external-tracker-sync sweeps. Five tests here create GitHubIssues/Linear
// boards; a foreign one would inflate the tick counters, steal the single queued fake
// adapter, and let this class's reconcile/sync mutate the other suite's rows. The DB-row
// assertions are already scoped; the tick counters are unscopable ints, so exclusive
// execution is what makes their exact values honest (same lesson as AgentSupervisionTests).
[NotInParallel]
public class OrchestratorServiceIntegrationTests
{
    [Test]
    public async Task C2883_Repair_a_silent_list_keeps_claims_and_dispatches_another_board()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var busy = CreateGraph(tempRoot);
            var next = CreateGraph(Path.Combine(tempRoot, "other"));
            next.Card.Identifier = "OTHER-2883";
            db.AddRange(busy.Project, next.Project);
            var second = AddCard(busy, "C2883", busy.ActiveColumn);
            await db.SaveChangesAsync();
            var claims = new[] { busy.Card, second };
            foreach (var card in claims)
            {
                var session = NewSession(card.Id, SessionStatus.Running);
                db.AgentSessions.Add(session);
                card.OwnerSessionId = session.Id;
            }
            await db.SaveChangesAsync();

            var runner = new BridgeQueueHarness.EmptyRunnerClient { ListError = new TaskCanceledException("deadline") };
            var adapter = new FakeAgentProtocolAdapter { PromptOutput = "OK" };
            await using var harness = BuildHarness(tempRoot, [adapter], runner: runner);
            var result = await harness.Orchestrator.PollTickAsync(default);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), default);

            runner.ListCalls.ShouldBe(1);
            result.Dispatched.ShouldBe(1);
            adapter.SentPrompt.ShouldContain(next.Card.Identifier);
            await using var verify = CreateContext();
            foreach (var card in claims)
            {
                (await verify.Cards.SingleAsync(c => c.Id == card.Id)).OwnerSessionId.ShouldBe(card.OwnerSessionId);
                (await verify.AgentSessions.SingleAsync(s => s.Id == card.OwnerSessionId)).Status.ShouldBe(SessionStatus.Running);
                (await verify.RetrySchedules.AnyAsync(r => r.CardId == card.Id)).ShouldBeFalse();
            }
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task Orchestrator_dispatch_of_an_assigned_agent_derives_its_model_tier()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = CreateGraph(tempRoot);
            var now = DateTime.UtcNow;
            var agent = new Agent
            {
                Id = Guid.NewGuid(), Name = "Tiered dispatcher", Slug = $"tiered-{Guid.NewGuid():N}"[..20],
                WorkingDirectory = Path.Combine(tempRoot, "agent"), Details = string.Empty, Status = AgentStatus.Idle,
                Kind = AgentKind.ClaudeCode, ModelLevel = AgentModelLevel.High, CreatedAt = now, UpdatedAt = now
            };
            Directory.CreateDirectory(agent.WorkingDirectory);
            graph.Card.AssignedAgentId = agent.Id;
            db.Add(graph.Project);
            db.Agents.Add(agent);
            await db.SaveChangesAsync();

            var adapter = new FakeAgentProtocolAdapter { PromptOutput = "TIERED_OK" };
            await using var harness = BuildHarness(tempRoot, [adapter], defaultKind: "ClaudeCode");
            await harness.Orchestrator.PollTickAsync(CancellationToken.None);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

            var modelIndex = adapter.StartedArgs.ToList().IndexOf("--model");
            modelIndex.ShouldBeGreaterThanOrEqualTo(0);
            adapter.StartedArgs[modelIndex + 1].ShouldBe("opus");
            adapter.StartedEnv.ShouldContainKey("ANTIPHON_TASK_TOKEN");
            var session = await db.AgentSessions.SingleAsync(s => s.CardId == graph.Card.Id);
            session.DelegationTokenHash.ShouldBe(AgentTaskService.HashToken(adapter.StartedEnv["ANTIPHON_TASK_TOKEN"]));
            session.ComposedBundleStamp.ShouldNotBeNull();
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task PollTick_dispatches_critical_now_ahead_of_an_earlier_low_normal()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = CreateGraph(tempRoot, boardMaxConcurrent: 1);
            graph.Card.Importance = CardImportance.Low;
            graph.Card.Urgency = CardUrgency.Normal;
            graph.Card.CreatedAt = DateTime.UtcNow.AddMinutes(-10);
            var urgent = AddCard(graph, "C39", graph.ActiveColumn);
            urgent.Importance = CardImportance.Critical;
            urgent.Urgency = CardUrgency.Now;
            urgent.CreatedAt = DateTime.UtcNow;
            db.Add(graph.Project);
            await db.SaveChangesAsync();

            var adapter = new FakeAgentProtocolAdapter { PromptOutput = "RANK_OK" };
            await using var harness = BuildHarness(tempRoot, [adapter]);

            var result = await harness.Orchestrator.PollTickAsync(CancellationToken.None);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

            result.Dispatched.ShouldBeGreaterThanOrEqualTo(1);
            adapter.SentPrompt.ShouldContain(urgent.Identifier);
            adapter.SentPrompt.ShouldNotContain(graph.Card.Identifier);
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task PollTick_dispatches_the_placed_card_ahead_of_an_older_same_rank_card()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = CreateGraph(tempRoot, boardMaxConcurrent: 1);
            graph.Card.Importance = CardImportance.Normal;
            graph.Card.Urgency = CardUrgency.Normal;
            graph.Card.CreatedAt = DateTime.UtcNow.AddMinutes(-10);
            graph.Card.Position = null;
            var placed = AddCard(graph, "C98", graph.ActiveColumn);
            placed.Importance = CardImportance.Normal;
            placed.Urgency = CardUrgency.Normal;
            placed.CreatedAt = DateTime.UtcNow;
            placed.Position = 1;
            db.Add(graph.Project);
            await db.SaveChangesAsync();

            var adapter = new FakeAgentProtocolAdapter { PromptOutput = "POS_OK" };
            await using var harness = BuildHarness(tempRoot, [adapter]);

            var result = await harness.Orchestrator.PollTickAsync(CancellationToken.None);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

            result.Dispatched.ShouldBeGreaterThanOrEqualTo(1);
            adapter.SentPrompt.ShouldContain(placed.Identifier);
            adapter.SentPrompt.ShouldNotContain(graph.Card.Identifier);
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task Orchestrator_dispatches_eligible_card_through_agent_session_service()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = CreateGraph(tempRoot, boardMaxConcurrent: 2);
            db.Add(graph.Project);
            await db.SaveChangesAsync();

            var adapter = new FakeAgentProtocolAdapter { PromptOutput = "ORCH_OK" };
            await using var harness = BuildHarness(tempRoot, [adapter]);

            var result = await harness.Orchestrator.PollTickAsync(CancellationToken.None);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

            result.Dispatched.ShouldBe(1);
            result.Failures.ShouldBe(0);
            adapter.Started.ShouldBeTrue();
            adapter.Killed.ShouldBeTrue();
            adapter.Disposed.ShouldBeTrue();
            adapter.SentPrompt.ShouldContain(graph.Card.Identifier);
            await using var verify = CreateContext();
            var session = await verify.AgentSessions.SingleAsync(s => s.CardId == graph.Card.Id);
            session.Status.ShouldBe(SessionStatus.Stopped);
            var attempt = await verify.RunAttempts.SingleAsync(a => a.CardId == graph.Card.Id);
            attempt.Phase.ShouldBe(RunPhase.Succeeded);
            (await verify.RetrySchedules.CountAsync(r => r.CardId == graph.Card.Id)).ShouldBe(0);
            var card = await verify.Cards
                .Include(c => c.BoardColumn)
                .SingleAsync(c => c.Id == graph.Card.Id);
            card.OwnerSessionId.ShouldBeNull();
            card.Status.ShouldBe(CardStatus.Review);
            card.BoardColumn.StateKey.ShouldBe("review");
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    // CARD-0087: a declined spawn is a durable hold. Seeding AutoDispatchHeldAt on the entity
    // is enough here — the write path is BoardServiceIntegrationTests. Do not assert
    // result.Dispatched == 0; that counter is assembly-global.
    [Test]
    public async Task PollTick_skips_a_card_whose_auto_dispatch_is_held()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = CreateGraph(tempRoot, boardMaxConcurrent: 2);
            graph.Card.AutoDispatchHeldAt = DateTime.UtcNow;
            db.Add(graph.Project);
            await db.SaveChangesAsync();

            var adapter = new FakeAgentProtocolAdapter { PromptOutput = "SHOULD_NOT_RUN" };
            await using var harness = BuildHarness(tempRoot, [adapter]);

            await harness.Orchestrator.PollTickAsync(CancellationToken.None);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

            await using var verify = CreateContext();
            (await verify.AgentSessions.CountAsync(s => s.CardId == graph.Card.Id)).ShouldBe(0);
            var stored = await verify.Cards.SingleAsync(c => c.Id == graph.Card.Id);
            stored.OwnerSessionId.ShouldBeNull();
            stored.AutoDispatchHeldAt.ShouldNotBeNull();
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    // CARD-0100 T-15 (V-6, G-17): a card with an open BlockedBy row is not picked; once the
    // blocker is Done the next tick dispatches it. Do not assert result.Dispatched (assembly-global).
    [Test]
    public async Task PollTick_skips_a_card_with_an_open_blocker_and_dispatches_after_the_blocker_closes()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = CreateGraph(tempRoot, boardMaxConcurrent: 2);
            var blocker = AddCard(graph, "E07B", graph.ReviewColumn);
            db.Add(graph.Project);
            db.Add(new CardRelationship
            {
                Id = Guid.NewGuid(),
                CardId = graph.Card.Id,
                RelatedCardId = blocker.Id,
                Kind = CardRelationshipKind.BlockedBy,
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();

            var blockedAdapter = new FakeAgentProtocolAdapter { PromptOutput = "SHOULD_NOT_RUN" };
            await using (var blockedHarness = BuildHarness(tempRoot, [blockedAdapter]))
            {
                await blockedHarness.Orchestrator.PollTickAsync(CancellationToken.None);
                await blockedHarness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            }

            await using (var verifyBlocked = CreateContext())
            {
                (await verifyBlocked.AgentSessions.CountAsync(s => s.CardId == graph.Card.Id)).ShouldBe(0);
                (await verifyBlocked.Cards.SingleAsync(c => c.Id == graph.Card.Id)).OwnerSessionId.ShouldBeNull();
            }
            blockedAdapter.Started.ShouldBeFalse();

            await using (var close = CreateContext())
            {
                var stored = await close.Cards.SingleAsync(c => c.Id == blocker.Id);
                stored.Status = CardStatus.Done;
                stored.BoardColumnId = graph.DoneColumn.Id;
                await close.SaveChangesAsync();
            }

            var unblockedAdapter = new FakeAgentProtocolAdapter { PromptOutput = "UNBLOCKED" };
            await using var unblockedHarness = BuildHarness(tempRoot, [unblockedAdapter]);
            await unblockedHarness.Orchestrator.PollTickAsync(CancellationToken.None);
            await unblockedHarness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

            await using var verify = CreateContext();
            (await verify.AgentSessions.CountAsync(s => s.CardId == graph.Card.Id)).ShouldBe(1);
            (await verify.AgentSessions.CountAsync(s => s.CardId == blocker.Id)).ShouldBe(0);
            unblockedAdapter.Started.ShouldBeTrue();
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task PollTick_syncs_external_tracker_issue_into_card_and_dispatches_it()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = CreateGraph(tempRoot);
            graph.Board.Cards.Remove(graph.Card);
            graph.ActiveColumn.Cards.Remove(graph.Card);
            graph.Board.TrackerKind = TrackerKind.GitHubIssues;
            graph.Board.WorkflowDefinitions.Single().Content = """
                ---
                tracker:
                  kind: github_issues
                  repository: acme/app
                  active_states: [open]
                  import_column: active
                ---
                Work on {{ issue.identifier }}: {{ issue.title }}
                """;
            db.Projects.Add(graph.Project);
            await db.SaveChangesAsync();

            var tracker = new FakeIssueTracker(TrackerKind.GitHubIssues, [
                new TrackedIssue(
                    "acme/app#42",
                    "#42",
                    "External issue",
                    "Synced from tracker",
                    "open",
                    4,
                    ["e10", "sync"],
                    [],
                    "https://github.test/acme/app/issues/42",
                    """{"number":42}""")
            ]);
            var adapter = new FakeAgentProtocolAdapter { PromptOutput = "EXTERNAL_OK" };
            await using var harness = BuildHarness(tempRoot, [adapter], issueTrackers: [tracker]);

            var result = await harness.Orchestrator.PollTickAsync(CancellationToken.None);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

            result.Dispatched.ShouldBe(1);
            tracker.FetchCandidatesCalls.ShouldBe(1);
            adapter.Started.ShouldBeTrue();

            await using var verify = CreateContext();
            var syncedCard = await verify.Cards
                .Include(c => c.ExternalIssueRef)
                .Include(c => c.AgentSessions)
                .SingleAsync(c => c.BoardId == graph.Board.Id);
            syncedCard.Identifier.ShouldBe("CARD-0001");
            syncedCard.Title.ShouldBe("External issue");
            syncedCard.Importance.ShouldBe(CardImportance.High);
            syncedCard.ExternalIssueRef.ShouldNotBeNull();
            syncedCard.ExternalIssueRef!.TrackerKind.ShouldBe(TrackerKind.GitHubIssues);
            syncedCard.ExternalIssueRef.ExternalId.ShouldBe("acme/app#42");
            syncedCard.ExternalIssueRef.ExternalKey.ShouldBe("#42");
            syncedCard.AgentSessions.ShouldContain(s => s.Status == SessionStatus.Stopped);
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task Default_import_lands_in_the_backlog_column_and_the_tick_does_not_dispatch_it()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = CreateGraph(tempRoot);
            graph.Board.Cards.Remove(graph.Card);
            graph.ActiveColumn.Cards.Remove(graph.Card);
            graph.Board.TrackerKind = TrackerKind.GitHubIssues;
            graph.Board.WorkflowDefinitions.Single().Content = """
                ---
                tracker:
                  kind: github_issues
                  repository: acme/app
                  active_states: [open]
                ---
                Work on {{ issue.identifier }}: {{ issue.title }}
                """;
            db.Projects.Add(graph.Project);
            await db.SaveChangesAsync();

            var tracker = new FakeIssueTracker(TrackerKind.GitHubIssues, [
                new TrackedIssue(
                    "acme/app#42",
                    "#42",
                    "External issue",
                    "Synced from tracker",
                    "open",
                    4,
                    ["e10", "sync"],
                    [],
                    "https://github.test/acme/app/issues/42",
                    """{"number":42}""")
            ]);
            var adapter = new FakeAgentProtocolAdapter { PromptOutput = "SHOULD_NOT_START" };
            await using var harness = BuildHarness(tempRoot, [adapter], issueTrackers: [tracker]);

            var result = await harness.Orchestrator.PollTickAsync(CancellationToken.None);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(30), CancellationToken.None);

            result.Dispatched.ShouldBe(0);
            adapter.Started.ShouldBeFalse();

            await using var verify = CreateContext();
            var syncedCard = await verify.Cards
                .Include(c => c.AgentSessions)
                .SingleAsync(c => c.BoardId == graph.Board.Id);
            syncedCard.BoardColumnId.ShouldBe(graph.Board.Columns.Single(c => c.CardStatus == CardStatus.Backlog).Id);
            syncedCard.Status.ShouldBe(CardStatus.Backlog);
            syncedCard.StartedAt.ShouldBeNull();
            syncedCard.AgentSessions.ShouldBeEmpty();
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task External_tracker_sync_updates_existing_card_without_duplicating_reference()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = CreateGraph(tempRoot);
            graph.Board.TrackerKind = TrackerKind.Linear;
            graph.Board.WorkflowDefinitions.Single().Content = """
                ---
                tracker:
                  kind: linear
                  project: Antiphon
                  active_states: [Todo]
                ---
                Work on {{ issue.title }}
                """;
            graph.Card.Identifier = "ANT-1";
            graph.Card.Title = "Old title";
            graph.Card.ExternalIssueRef = new ExternalIssueRef
            {
                Id = Guid.NewGuid(),
                CardId = graph.Card.Id,
                TrackerKind = TrackerKind.Linear,
                ExternalId = "lin-1",
                ExternalKey = "ANT-1",
                Url = "https://linear.test/old",
                RawPayloadJson = "{}",
                LastSyncedAt = DateTime.UtcNow,
                Card = graph.Card
            };
            db.Projects.Add(graph.Project);
            await db.SaveChangesAsync();

            var tracker = new FakeIssueTracker(TrackerKind.Linear, [
                new TrackedIssue(
                    "lin-1",
                    "ANT-1",
                    "Updated title",
                    "Updated description",
                    "Todo",
                    5,
                    ["linear"],
                    [],
                    "https://linear.test/ANT-1",
                    """{"id":"lin-1"}""")
            ]);
            await using var harness = BuildHarness(tempRoot, [], issueTrackers: [tracker]);

            var synced = await harness.Scope.ServiceProvider
                .GetRequiredService<ExternalTrackerSyncService>()
                .SyncAsync(DateTime.UtcNow, CancellationToken.None);

            synced.ShouldBe(1);
            await using var verify = CreateContext();
            var cards = await verify.Cards
                .Include(c => c.ExternalIssueRef)
                .Where(c => c.BoardId == graph.Board.Id)
                .ToListAsync();
            cards.Count.ShouldBe(1);
            cards.Single().Title.ShouldBe("Updated title");
            cards.Single().Description.ShouldBe("Updated description");
            cards.Single().Importance.ShouldBe(CardImportance.Critical);
            cards.Single().ExternalIssueRef!.Url.ShouldBe("https://linear.test/ANT-1");
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task External_tracker_sync_marks_cards_terminal_when_issue_leaves_active_states()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = CreateGraph(tempRoot);
            graph.Board.TrackerKind = TrackerKind.Linear;
            graph.Board.WorkflowDefinitions.Single().Content = """
                ---
                tracker:
                  kind: linear
                  project: Antiphon
                  active_states: [Todo]
                ---
                Work on {{ issue.title }}
                """;
            graph.Card.Identifier = "ANT-9";
            graph.Card.ExternalIssueRef = new ExternalIssueRef
            {
                Id = Guid.NewGuid(),
                CardId = graph.Card.Id,
                TrackerKind = TrackerKind.Linear,
                ExternalId = "lin-9",
                ExternalKey = "ANT-9",
                Url = "https://linear.test/ANT-9",
                RawPayloadJson = "{}",
                LastSyncedAt = DateTime.UtcNow,
                Card = graph.Card
            };
            db.Projects.Add(graph.Project);
            await db.SaveChangesAsync();

            var tracker = new FakeIssueTracker(TrackerKind.Linear, [])
            {
                LookupIssues =
                [
                    new TrackedIssue(
                        "lin-9",
                        "ANT-9",
                        "Resolved issue",
                        "Done upstream",
                        "Done",
                        0,
                        [],
                        [],
                        "https://linear.test/ANT-9",
                        """{"id":"lin-9"}""")
                ]
            };
            var adapter = new FakeAgentProtocolAdapter { PromptOutput = "SHOULD_NOT_START" };
            await using var harness = BuildHarness(tempRoot, [adapter], issueTrackers: [tracker]);

            var result = await harness.Orchestrator.PollTickAsync(CancellationToken.None);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(30), CancellationToken.None);

            result.Dispatched.ShouldBe(0);
            adapter.Started.ShouldBeFalse();
            await using var verify = CreateContext();
            var card = await verify.Cards.SingleAsync(c => c.Id == graph.Card.Id);
            card.BoardColumnId.ShouldBe(graph.DoneColumn.Id);
            card.Status.ShouldBe(CardStatus.Done);
            card.TerminalReason.ShouldNotBeNull();
            card.TerminalReason.ShouldContain("Done");
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task PollTick_dispatches_external_issue_only_after_blockers_terminal()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = CreateGraph(tempRoot);
            graph.Board.Cards.Remove(graph.Card);
            graph.ActiveColumn.Cards.Remove(graph.Card);
            graph.Board.TrackerKind = TrackerKind.Linear;
            graph.Board.WorkflowDefinitions.Single().Content = """
                ---
                tracker:
                  kind: linear
                  project: Antiphon
                  active_states: [Todo]
                  import_column: active
                ---
                Work on {{ issue.title }}
                """;
            db.Projects.Add(graph.Project);
            await db.SaveChangesAsync();

            var trackedIssue = new TrackedIssue(
                "lin-10",
                "ANT-10",
                "Blocked issue",
                "Wait for blocker",
                "Todo",
                3,
                ["linear"],
                ["lin-blocker"],
                "https://linear.test/ANT-10",
                """{"id":"lin-10"}""");
            var tracker = new FakeIssueTracker(TrackerKind.Linear, [trackedIssue])
            {
                LookupIssues =
                [
                    new TrackedIssue(
                        "lin-blocker",
                        "ANT-8",
                        "Blocking issue",
                        "Still active",
                        "Todo",
                        1,
                        [],
                        [],
                        "https://linear.test/ANT-8",
                        """{"id":"lin-blocker"}""")
                ]
            };
            var blockedAdapter = new FakeAgentProtocolAdapter { PromptOutput = "BLOCKED" };
            await using (var blockedHarness = BuildHarness(tempRoot, [blockedAdapter], issueTrackers: [tracker]))
            {
                var blocked = await blockedHarness.Orchestrator.PollTickAsync(CancellationToken.None);
                await blockedHarness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
                blocked.Dispatched.ShouldBe(0);
                blockedAdapter.Started.ShouldBeFalse();
            }

            await using (var verifyBlocked = CreateContext())
            {
                var blockedCard = await verifyBlocked.Cards.SingleAsync(c => c.BoardId == graph.Board.Id);
                blockedCard.BoardColumnId.ShouldNotBe(graph.ActiveColumn.Id);
                (await verifyBlocked.AgentSessions.CountAsync(s => s.CardId == blockedCard.Id)).ShouldBe(0);
            }

            tracker.LookupIssues =
            [
                new TrackedIssue(
                    "lin-blocker",
                    "ANT-8",
                    "Blocking issue",
                    "Resolved",
                    "Done",
                    1,
                    [],
                    [],
                    "https://linear.test/ANT-8",
                    """{"id":"lin-blocker"}""")
            ];
            var unblockedAdapter = new FakeAgentProtocolAdapter { PromptOutput = "UNBLOCKED" };
            await using var unblockedHarness = BuildHarness(tempRoot, [unblockedAdapter], issueTrackers: [tracker]);

            var unblocked = await unblockedHarness.Orchestrator.PollTickAsync(CancellationToken.None);
            await unblockedHarness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

            unblocked.Dispatched.ShouldBe(1);
            unblockedAdapter.Started.ShouldBeTrue();
            await using var verifyUnblocked = CreateContext();
            var unblockedCard = await verifyUnblocked.Cards.SingleAsync(c => c.BoardId == graph.Board.Id);
            unblockedCard.BoardColumnId.ShouldBe(graph.ReviewColumn.Id);
            unblockedCard.Status.ShouldBe(CardStatus.Review);
            (await verifyUnblocked.AgentSessions.CountAsync(s => s.CardId == unblockedCard.Id)).ShouldBe(1);
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task Orchestrator_two_parallel_dispatches_only_one_wins()
    {
        await using var seed = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = CreateGraph(tempRoot);
            seed.Add(graph.Project);
            await seed.SaveChangesAsync();
            var token = graph.Card.ConcurrencyToken;

            await using var harnessA = BuildHarness(tempRoot, []);
            await using var harnessB = BuildHarness(tempRoot, []);

            var results = await Task.WhenAll(
                harnessA.Orchestrator.TryClaimCardAsync(graph.Card.Id, token, "fake", AgentKind.Raw, 120, 30, DateTime.UtcNow, CancellationToken.None),
                harnessB.Orchestrator.TryClaimCardAsync(graph.Card.Id, token, "fake", AgentKind.Raw, 120, 30, DateTime.UtcNow, CancellationToken.None));

            results.Count(result => result is not null).ShouldBe(1);
            await using var verify = CreateContext();
            var card = await verify.Cards.SingleAsync(c => c.Id == graph.Card.Id);
            card.OwnerSessionId.ShouldNotBeNull();
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task RetryScheduler_survives_restart_and_due_retries_fire()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = CreateGraph(tempRoot);
            graph.Card.RetrySchedule = new RetrySchedule
            {
                Id = Guid.NewGuid(),
                CardId = graph.Card.Id,
                AttemptCount = 1,
                MaxAttempts = 3,
                LastAttemptAt = DateTime.UtcNow.AddMinutes(-1),
                NextRetryAt = DateTime.UtcNow.AddSeconds(-1),
                LastError = "previous failure",
                Card = graph.Card
            };
            db.Add(graph.Project);
            await db.SaveChangesAsync();

            await using var restartedDb = CreateContext();
            restartedDb.RetrySchedules
                .Single(r => r.CardId == graph.Card.Id)
                .LastError.ShouldBe("previous failure");
            var adapter = new FakeAgentProtocolAdapter { PromptOutput = "RETRY_OK" };
            await using var harness = BuildHarness(tempRoot, [adapter]);

            var result = await harness.Orchestrator.PollTickAsync(CancellationToken.None);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

            result.Dispatched.ShouldBe(1);
            adapter.Started.ShouldBeTrue();
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task Orchestrator_success_moves_card_to_review_and_does_not_continue()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = CreateGraph(tempRoot);
            db.Add(graph.Project);
            await db.SaveChangesAsync();

            var firstAdapter = new FakeAgentProtocolAdapter { PromptOutput = "FIRST" };
            await using (var firstHarness = BuildHarness(tempRoot, [firstAdapter]))
            {
                var first = await firstHarness.Orchestrator.PollTickAsync(CancellationToken.None);
                first.Dispatched.ShouldBe(1);
                await firstHarness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                firstAdapter.Killed.ShouldBeTrue();
                firstAdapter.Disposed.ShouldBeTrue();
            }

            var secondAdapter = new FakeAgentProtocolAdapter { PromptOutput = "SECOND" };
            await using var secondHarness = BuildHarness(tempRoot, [secondAdapter]);
            var second = await secondHarness.Orchestrator.PollTickAsync(CancellationToken.None);
            await secondHarness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

            second.Dispatched.ShouldBe(0);
            secondAdapter.Started.ShouldBeFalse();
            await using var verify = CreateContext();
            (await verify.RunAttempts.CountAsync(a => a.CardId == graph.Card.Id)).ShouldBe(1);
            (await verify.RetrySchedules.CountAsync(r => r.CardId == graph.Card.Id)).ShouldBe(0);
            var card = await verify.Cards
                .Include(c => c.BoardColumn)
                .SingleAsync(c => c.Id == graph.Card.Id);
            card.Status.ShouldBe(CardStatus.Review);
            card.BoardColumnId.ShouldBe(graph.ReviewColumn.Id);
            card.BoardColumn.StateKey.ShouldBe("review");
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task Reconcile_moves_succeeded_missing_runtime_session_to_review_without_retry()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = CreateGraph(tempRoot);
            db.Add(graph.Project);
            await db.SaveChangesAsync();
            var session = NewSession(graph.Card.Id, SessionStatus.Running);
            db.AgentSessions.Add(session);
            db.RunAttempts.Add(new RunAttempt
            {
                Id = Guid.NewGuid(),
                CardId = graph.Card.Id,
                AgentSessionId = session.Id,
                AttemptNumber = 1,
                Phase = RunPhase.Succeeded,
                CreatedAt = DateTime.UtcNow,
                StartedAt = DateTime.UtcNow,
                CompletedAt = DateTime.UtcNow,
                LastEventAt = DateTime.UtcNow,
                PhaseStartedAt = DateTime.UtcNow,
                Prompt = "completed before restart",
                Card = graph.Card,
                AgentSession = session
            });
            await db.SaveChangesAsync();
            await db.Cards
                .Where(c => c.Id == graph.Card.Id)
                .ExecuteUpdateAsync(updates => updates
                    .SetProperty(c => c.OwnerSessionId, session.Id)
                    .SetProperty(c => c.ConcurrencyToken, Guid.NewGuid()));

            await using var harness = BuildHarness(tempRoot, []);

            var result = await harness.Orchestrator.PollTickAsync(CancellationToken.None);

            result.Reconciled.ShouldBe(1);
            result.Dispatched.ShouldBe(0);
            await using var verify = CreateContext();
            var card = await verify.Cards
                .Include(c => c.BoardColumn)
                .SingleAsync(c => c.Id == graph.Card.Id);
            card.OwnerSessionId.ShouldBeNull();
            card.Status.ShouldBe(CardStatus.Review);
            card.BoardColumnId.ShouldBe(graph.ReviewColumn.Id);
            card.BoardColumn.StateKey.ShouldBe("review");
            var storedSession = await verify.AgentSessions.SingleAsync(s => s.Id == session.Id);
            storedSession.Status.ShouldBe(SessionStatus.Stopped);
            storedSession.FailureReason.ShouldBeNull();
            storedSession.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
            var attempt = await verify.RunAttempts.SingleAsync(a => a.AgentSessionId == session.Id);
            attempt.Phase.ShouldBe(RunPhase.Succeeded);
            (await verify.RetrySchedules.CountAsync(r => r.CardId == graph.Card.Id)).ShouldBe(0);
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task Reconcile_clears_non_terminal_missing_runtime_session_after_restart()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = CreateGraph(tempRoot);
            db.Add(graph.Project);
            await db.SaveChangesAsync();
            var session = NewSession(graph.Card.Id, SessionStatus.Running);
            db.AgentSessions.Add(session);
            await db.SaveChangesAsync();
            await db.Cards
                .Where(c => c.Id == graph.Card.Id)
                .ExecuteUpdateAsync(updates => updates
                    .SetProperty(c => c.OwnerSessionId, session.Id)
                    .SetProperty(c => c.ConcurrencyToken, Guid.NewGuid()));
            db.RunAttempts.Add(new RunAttempt
            {
                Id = Guid.NewGuid(),
                CardId = graph.Card.Id,
                AgentSessionId = session.Id,
                AttemptNumber = 1,
                Phase = RunPhase.StreamingTurn,
                CreatedAt = DateTime.UtcNow,
                StartedAt = DateTime.UtcNow,
                LastEventAt = DateTime.UtcNow,
                PhaseStartedAt = DateTime.UtcNow,
                Prompt = "missing runtime",
                AgentSession = session
            });
            await db.SaveChangesAsync();

            await using var harness = BuildHarness(tempRoot, []);

            var result = await harness.Orchestrator.PollTickAsync(CancellationToken.None);

            result.Reconciled.ShouldBe(1);
            await using var verify = CreateContext();
            var card = await verify.Cards.SingleAsync(c => c.Id == graph.Card.Id);
            card.OwnerSessionId.ShouldBeNull();
            var attempt = await verify.RunAttempts.SingleAsync(a => a.AgentSessionId == session.Id);
            attempt.Phase.ShouldBe(RunPhase.Canceled);
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task Reconcile_keeps_fresh_starting_preclaim_until_runtime_grace_expires()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = CreateGraph(tempRoot);
            db.Add(graph.Project);
            await db.SaveChangesAsync();
            var session = NewSession(graph.Card.Id, SessionStatus.Starting);
            db.AgentSessions.Add(session);
            await db.SaveChangesAsync();
            await db.Cards
                .Where(c => c.Id == graph.Card.Id)
                .ExecuteUpdateAsync(updates => updates
                    .SetProperty(c => c.OwnerSessionId, session.Id)
                    .SetProperty(c => c.ConcurrencyToken, Guid.NewGuid()));

            await using var harness = BuildHarness(tempRoot, []);

            var result = await harness.Orchestrator.PollTickAsync(CancellationToken.None);

            result.Reconciled.ShouldBe(0);
            await using var verify = CreateContext();
            var card = await verify.Cards.SingleAsync(c => c.Id == graph.Card.Id);
            card.OwnerSessionId.ShouldBe(session.Id);
            (await verify.RetrySchedules.CountAsync(r => r.CardId == graph.Card.Id)).ShouldBe(0);
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task Reconcile_clears_stale_starting_preclaim_after_runtime_grace_expires()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = CreateGraph(tempRoot);
            db.Add(graph.Project);
            await db.SaveChangesAsync();
            var session = NewSession(graph.Card.Id, SessionStatus.Starting);
            session.LastSeenAt = DateTime.UtcNow.AddMinutes(-10);
            session.CreatedAt = session.LastSeenAt;
            session.StartedAt = session.LastSeenAt;
            db.AgentSessions.Add(session);
            db.RunAttempts.Add(new RunAttempt
            {
                Id = Guid.NewGuid(),
                CardId = graph.Card.Id,
                AgentSessionId = session.Id,
                AttemptNumber = 1,
                Phase = RunPhase.LaunchingAgent,
                CreatedAt = session.LastSeenAt,
                StartedAt = session.LastSeenAt,
                LastEventAt = session.LastSeenAt,
                PhaseStartedAt = session.LastSeenAt,
                Prompt = "stale starting",
                AgentSession = session
            });
            await db.SaveChangesAsync();
            await db.Cards
                .Where(c => c.Id == graph.Card.Id)
                .ExecuteUpdateAsync(updates => updates
                    .SetProperty(c => c.OwnerSessionId, session.Id)
                    .SetProperty(c => c.ConcurrencyToken, Guid.NewGuid()));

            await using var harness = BuildHarness(tempRoot, []);

            var result = await harness.Orchestrator.PollTickAsync(CancellationToken.None);

            result.Reconciled.ShouldBe(1);
            await using var verify = CreateContext();
            var card = await verify.Cards.SingleAsync(c => c.Id == graph.Card.Id);
            card.OwnerSessionId.ShouldBeNull();
            var attempt = await verify.RunAttempts.SingleAsync(a => a.AgentSessionId == session.Id);
            attempt.Phase.ShouldBe(RunPhase.Canceled);
            var retry = await verify.RetrySchedules.SingleAsync(r => r.CardId == graph.Card.Id);
            retry.NextRetryAt.ShouldNotBeNull();
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task Orchestrator_launch_failure_releases_preclaim_and_schedules_retry()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = CreateGraph(tempRoot);
            db.Add(graph.Project);
            await db.SaveChangesAsync();

            await using var harness = BuildHarness(tempRoot, []);

            var result = await harness.Orchestrator.PollTickAsync(CancellationToken.None);
            // WaitForIdleAsync settles without rethrowing launch faults; the failure outcome is
            // asserted via the retry schedule + session state below.
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

            result.Dispatched.ShouldBe(1);
            await using var verify = CreateContext();
            var card = await verify.Cards.SingleAsync(c => c.Id == graph.Card.Id);
            card.OwnerSessionId.ShouldBeNull();
            var session = await verify.AgentSessions.SingleAsync(s => s.CardId == graph.Card.Id);
            session.Status.ShouldBe(SessionStatus.Failed);
            session.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
            var retry = await verify.RetrySchedules.SingleAsync(r => r.CardId == graph.Card.Id);
            retry.NextRetryAt.ShouldNotBeNull();
            retry.LastError.ShouldNotBeNull();
            retry.LastError!.ShouldContain("No fake adapter was queued");
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task RetryScheduler_exhausted_max_attempts_is_not_due_or_eligible()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = CreateGraph(tempRoot);
            graph.Card.RetrySchedule = new RetrySchedule
            {
                Id = Guid.NewGuid(),
                CardId = graph.Card.Id,
                AttemptCount = 3,
                MaxAttempts = 3,
                NextRetryAt = DateTime.UtcNow.AddSeconds(-1),
                LastError = "exhausted",
                Card = graph.Card
            };
            db.Add(graph.Project);
            await db.SaveChangesAsync();

            await using var harness = BuildHarness(tempRoot, []);
            var state = await harness.Orchestrator.GetStateAsync(CancellationToken.None);
            var result = await harness.Orchestrator.PollTickAsync(CancellationToken.None);

            state.RetryQueue.ShouldNotContain(r => r.CardId == graph.Card.Id);
            result.Dispatched.ShouldBe(0);
            result.EligibleCards.ShouldBe(0);
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task Reconcile_handles_external_tracker_claims()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = CreateGraph(tempRoot);
            graph.Board.TrackerKind = TrackerKind.GitHubIssues;
            db.Add(graph.Project);
            await db.SaveChangesAsync();
            var session = NewSession(graph.Card.Id, SessionStatus.Running);
            graph.Card.OwnerSessionId = session.Id;
            db.AgentSessions.Add(session);
            await db.SaveChangesAsync();

            await using var harness = BuildHarness(tempRoot, []);

            var result = await harness.Orchestrator.PollTickAsync(CancellationToken.None);

            result.Reconciled.ShouldBe(1);
            await using var verify = CreateContext();
            var card = await verify.Cards.SingleAsync(c => c.Id == graph.Card.Id);
            card.OwnerSessionId.ShouldBeNull();
            var storedSession = await verify.AgentSessions.SingleAsync(s => s.Id == session.Id);
            storedSession.Status.ShouldBe(SessionStatus.Failed);
            storedSession.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
            (await verify.RetrySchedules.CountAsync(r => r.CardId == graph.Card.Id)).ShouldBe(1);
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task Reconcile_terminal_missing_runtime_clears_claim_without_retry()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = CreateGraph(tempRoot);
            db.Add(graph.Project);
            await db.SaveChangesAsync();
            graph.Card.BoardColumnId = graph.DoneColumn.Id;
            graph.Card.BoardColumn = graph.DoneColumn;
            graph.Card.Status = CardStatus.Done;
            var session = NewSession(graph.Card.Id, SessionStatus.Running);
            graph.Card.OwnerSessionId = session.Id;
            db.AgentSessions.Add(session);
            db.RunAttempts.Add(new RunAttempt
            {
                Id = Guid.NewGuid(),
                CardId = graph.Card.Id,
                AgentSessionId = session.Id,
                AttemptNumber = 1,
                Phase = RunPhase.StreamingTurn,
                CreatedAt = DateTime.UtcNow,
                StartedAt = DateTime.UtcNow,
                LastEventAt = DateTime.UtcNow,
                PhaseStartedAt = DateTime.UtcNow,
                Prompt = "terminal missing runtime",
                Card = graph.Card,
                AgentSession = session
            });
            await db.SaveChangesAsync();

            await using var harness = BuildHarness(tempRoot, []);

            var result = await harness.Orchestrator.PollTickAsync(CancellationToken.None);

            result.Reconciled.ShouldBe(1);
            await using var verify = CreateContext();
            var card = await verify.Cards.SingleAsync(c => c.Id == graph.Card.Id);
            card.OwnerSessionId.ShouldBeNull();
            var attempt = await verify.RunAttempts.SingleAsync(a => a.AgentSessionId == session.Id);
            attempt.Phase.ShouldBe(RunPhase.Canceled);
            (await verify.RetrySchedules.CountAsync(r => r.CardId == graph.Card.Id)).ShouldBe(0);
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task Reconcile_cancels_attempt_when_card_externally_terminal()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = CreateGraph(tempRoot);
            db.Add(graph.Project);
            await db.SaveChangesAsync();
            graph.Card.BoardColumnId = graph.DoneColumn.Id;
            graph.Card.BoardColumn = graph.DoneColumn;
            graph.Card.Status = CardStatus.Done;
            var session = NewSession(graph.Card.Id, SessionStatus.Running);
            graph.Card.OwnerSessionId = session.Id;
            db.AgentSessions.Add(session);
            db.RunAttempts.Add(new RunAttempt
            {
                Id = Guid.NewGuid(),
                CardId = graph.Card.Id,
                AgentSessionId = session.Id,
                AttemptNumber = 1,
                Phase = RunPhase.StreamingTurn,
                CreatedAt = DateTime.UtcNow,
                StartedAt = DateTime.UtcNow,
                LastEventAt = DateTime.UtcNow,
                PhaseStartedAt = DateTime.UtcNow,
                Prompt = "terminal reconcile",
                Card = graph.Card,
                AgentSession = session
            });
            await db.SaveChangesAsync();

            var adapter = new FakeAgentProtocolAdapter();
            await using var harness = BuildHarness(tempRoot, [adapter]);
            harness.Runtime.Register(session.Id, adapter);

            var result = await harness.Orchestrator.PollTickAsync(CancellationToken.None);

            result.Reconciled.ShouldBe(1);
            adapter.Killed.ShouldBeTrue();
            adapter.Disposed.ShouldBeTrue();
            await using var verify = CreateContext();
            var card = await verify.Cards.SingleAsync(c => c.Id == graph.Card.Id);
            card.OwnerSessionId.ShouldBeNull();
            var attempt = await verify.RunAttempts.SingleAsync(a => a.AgentSessionId == session.Id);
            attempt.Phase.ShouldBe(RunPhase.Canceled);
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task Orchestrator_pause_skips_dispatch_until_resume()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = CreateGraph(tempRoot);
            db.Add(graph.Project);
            await db.SaveChangesAsync();

            var adapter = new FakeAgentProtocolAdapter { PromptOutput = "RESUMED" };
            await using var harness = BuildHarness(tempRoot, [adapter]);

            harness.Orchestrator.Pause().Paused.ShouldBeTrue();
            var paused = await harness.Orchestrator.PollTickAsync(CancellationToken.None);
            paused.Paused.ShouldBeTrue();
            adapter.Started.ShouldBeFalse();

            harness.Orchestrator.Resume().Paused.ShouldBeFalse();
            var resumed = await harness.Orchestrator.PollTickAsync(CancellationToken.None);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            resumed.Dispatched.ShouldBe(1);
            adapter.Started.ShouldBeTrue();
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    [Test]
    public async Task OrchestratorTick_invokes_dispatch_at_configured_interval()
    {
        await using var db = CreateContext();
        var tempRoot = NewTempRoot();
        try
        {
            var graph = CreateGraph(tempRoot);
            db.Add(graph.Project);
            await db.SaveChangesAsync();

            var adapter = new FakeAgentProtocolAdapter { PromptOutput = "HOSTED_TICK" };
            await using var harness = BuildHarness(tempRoot, [adapter], pollIntervalSeconds: 1);
            var hosted = new OrchestratorTickHostedService(
                harness.Provider.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new OrchestratorSettings { PollIntervalSeconds = 1 }),
                NullLogger<OrchestratorTickHostedService>.Instance);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            await hosted.StartAsync(cts.Token);
            await WaitUntilAsync(() => adapter.Started, TimeSpan.FromSeconds(4));
            await hosted.StopAsync(CancellationToken.None);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

            await using var verify = CreateContext();
            (await verify.AgentSessions.CountAsync(s => s.CardId == graph.Card.Id)).ShouldBe(1);
        }
        finally
        {
            await CleanupProjectsByTempRootAsync(tempRoot);
            DeleteDirectoryBestEffort(tempRoot);
        }
    }

    private static AppDbContext CreateContext() => new(TestDbFixture.CreateDbContextOptions());

    private static Harness BuildHarness(
        string tempRoot,
        IReadOnlyList<IAgentProtocolAdapter> adapters,
        int pollIntervalSeconds = 30,
        IReadOnlyList<IIssueTracker>? issueTrackers = null,
        string defaultKind = "Raw",
        ISessionRunnerClient? runner = null)
    {
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(options =>
            options.UseNpgsql(TestDbFixture.ConnectionString, npgsql =>
            {
                npgsql.MigrationsAssembly(AppDbContext.MigrationsAssembly);
                npgsql.SetPostgresVersion(16, 0);
            }));
        var eventBus = new MockEventBus();
        services.AddSingleton(eventBus);
        services.AddSingleton<IEventBus>(eventBus);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IOptions<AgentSessionSettings>>(Options.Create(new AgentSessionSettings
        {
            FirstDeltaTimeoutMs = 1_000,
            KillGraceMs = 100,
            SignalRMaxChunkChars = 16 * 1024,
            ReplayBufferMaxChars = 128 * 1024,
            SessionLogPath = Path.Combine(tempRoot, "session-logs")
        }));
        services.AddSingleton<IOptions<OrchestratorSettings>>(Options.Create(new OrchestratorSettings
        {
            PollIntervalSeconds = pollIntervalSeconds,
            MaxDispatchesPerTick = 10,
            DefaultCols = 120,
            DefaultRows = 30,
            InternalTrackerRepositoryPathPrefix = tempRoot
        }));
        services.AddSingleton<IOptions<DelegationSettings>>(Options.Create(new DelegationSettings()));
        services.AddSingleton<IOptionsMonitor<AgentRegistrySettings>>(new OptionsMonitorStub<AgentRegistrySettings>(new AgentRegistrySettings
        {
            DefaultDefinition = "fake",
            Definitions = { ["fake"] = new AgentDefinition { Kind = defaultKind, Exe = Path.Combine(Environment.SystemDirectory, "cmd.exe") } }
        }));
        services.AddSingleton<AgentRegistry>();
        foreach (var issueTracker in issueTrackers ?? [])
            services.AddSingleton<IIssueTracker>(issueTracker);
        services.AddSingleton<IWorktreeManager>(new FakeWorktreeManager(Path.Combine(tempRoot, "worktrees")));
        services.AddSingleton<IWorkspaceHookRunner>(new WorkspaceHookRunner(NullLogger<WorkspaceHookRunner>.Instance));
        services.AddScoped<WorkspaceHookService>();
        if (runner is not null) services.AddSingleton(runner);
        services.AddSingleton<AgentSessionRuntime>();
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        services.AddSingleton<SessionMessageQueueService>();
        services.AddSingleton<IAgentProtocolAdapterFactory>(sp =>
            new QueueAdapterFactory(adapters, sp.GetRequiredService<AgentSessionRuntime>()));
        services.TryAddScoped<IAgentSessionStore, AgentSessionStore>();
        services.AddScoped<AgentSessionService>();
        services.AddScoped<RetryScheduler>();
        services.AddScoped<IExternalTrackerSyncStore, ExternalTrackerSyncStore>();
        services.AddScoped<ExternalTrackerSyncService>();
        services.AddSingleton<OrchestratorControlState>();
        services.AddSingleton<AgentSessionLaunchQueue>();
        services.TryAddScoped<IAgentSessionLaunchQueueStore, AgentSessionLaunchQueueStore>();
        services.AddScoped<AgentSessionLaunchComposer>();
        services.TryAddScoped<IAgentSessionLaunchComposerStore, AgentSessionLaunchComposerStore>();
        services.TryAddScoped<IOrchestratorStore, OrchestratorStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddScoped<OrchestratorService>();
        services.AddLogging();

        var provider = services.BuildServiceProvider();
        var scope = provider.CreateScope();
        var orchestrator = scope.ServiceProvider.GetRequiredService<OrchestratorService>();
        var runtime = provider.GetRequiredService<AgentSessionRuntime>();
        var launchQueue = provider.GetRequiredService<AgentSessionLaunchQueue>();

        return new Harness(provider, scope, orchestrator, runtime, launchQueue);
    }

    private static Graph CreateGraph(
        string tempRoot,
        int boardMaxConcurrent = 2,
        int? columnMaxConcurrent = null)
    {
        var now = DateTime.UtcNow;
        var project = new Project
        {
            Id = Guid.NewGuid(),
            Name = $"Project {Guid.NewGuid():N}",
            GitRepositoryUrl = "https://example.test/repo.git",
            LocalRepositoryPath = Path.Combine(tempRoot, "repo"),
            BaseBranch = "main",
            CreatedAt = now,
            UpdatedAt = now
        };
        Directory.CreateDirectory(project.LocalRepositoryPath);

        var board = new Board
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            Name = $"Board {Guid.NewGuid():N}",
            TrackerKind = TrackerKind.Internal,
            MaxConcurrentSessions = boardMaxConcurrent,
            CreatedAt = now,
            UpdatedAt = now,
            Project = project
        };
        project.Boards.Add(board);

        var backlog = NewColumn(board, "backlog", "Backlog", 0, CardStatus.Backlog, isActive: false, isTerminal: false);
        var active = NewColumn(board, "in-progress", "In Progress", 1, CardStatus.InProgress, isActive: true, isTerminal: false);
        active.MaxConcurrentSessions = columnMaxConcurrent;
        var review = NewColumn(board, "review", "Review", 2, CardStatus.Review, isActive: false, isTerminal: false);
        var done = NewColumn(board, "done", "Done", 3, CardStatus.Done, isActive: false, isTerminal: true);
        board.Columns.Add(backlog);
        board.Columns.Add(active);
        board.Columns.Add(review);
        board.Columns.Add(done);

        var definition = new BoardWorkflowDefinition
        {
            Id = Guid.NewGuid(),
            BoardId = board.Id,
            Version = 1,
            Name = "Default",
            Content = """
                name: E07
                stages:
                  - name: Run
                    executorType: raw
                """,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
            Board = board
        };
        board.WorkflowDefinitions.Add(definition);

        var card = AddCard(new Graph(project, board, active, review, done, null!), "E07", active);
        return new Graph(project, board, active, review, done, card);
    }

    private static Card AddCard(Graph graph, string prefix, BoardColumn column)
    {
        var now = DateTime.UtcNow;
        var card = new Card
        {
            Id = Guid.NewGuid(),
            BoardId = graph.Board.Id,
            BoardColumnId = column.Id,
            Identifier = $"{prefix}-{Guid.NewGuid():N}"[..20],
            Title = $"Card {prefix}",
            Description = "Run from orchestrator",
            Importance = CardImportance.High,
            Status = column.CardStatus,
            CreatedAt = now,
            UpdatedAt = now,
            Board = graph.Board,
            BoardColumn = column
        };
        graph.Board.Cards.Add(card);
        column.Cards.Add(card);
        return card;
    }

    private static BoardColumn NewColumn(
        Board board,
        string stateKey,
        string name,
        int order,
        CardStatus status,
        bool isActive,
        bool isTerminal)
    {
        var now = DateTime.UtcNow;
        return new BoardColumn
        {
            Id = Guid.NewGuid(),
            BoardId = board.Id,
            StateKey = stateKey,
            Name = name,
            ColumnOrder = order,
            CardStatus = status,
            IsActive = isActive,
            IsTerminal = isTerminal,
            CreatedAt = now,
            UpdatedAt = now,
            Board = board
        };
    }

    private static AgentSession NewSession(Guid cardId, SessionStatus status)
    {
        var now = DateTime.UtcNow;
        return new AgentSession
        {
            Id = Guid.NewGuid(),
            CardId = cardId,
            DefinitionName = "fake",
            AgentKind = AgentKind.Raw,
            Status = status,
            Cwd = $"D:/worktrees/card-{cardId:N}",
            CreatedAt = now,
            StartedAt = now,
            LastSeenAt = now
        };
    }

    private static string NewTempRoot() =>
        Path.Combine(Path.GetTempPath(), $"antiphon-orchestrator-tests-{Guid.NewGuid():N}");

    private static async Task CleanupProjectsByTempRootAsync(string tempRoot)
    {
        await using var db = CreateContext();
        var projectIds = await db.Projects
            .Where(p => p.LocalRepositoryPath != null && p.LocalRepositoryPath.StartsWith(tempRoot))
            .Select(p => p.Id)
            .ToListAsync();
        if (projectIds.Count == 0)
            return;

        var boardIds = await db.Boards
            .Where(b => projectIds.Contains(b.ProjectId))
            .Select(b => b.Id)
            .ToListAsync();
        var cardIds = await db.Cards
            .Where(c => boardIds.Contains(c.BoardId))
            .Select(c => c.Id)
            .ToListAsync();
        var sessionIds = await db.AgentSessions
            .Where(s => s.CardId != null && cardIds.Contains(s.CardId.Value))
            .Select(s => s.Id)
            .ToListAsync();
        var worktreeIds = await db.Worktrees
            .Where(w => cardIds.Contains(w.CardId))
            .Select(w => w.Id)
            .ToListAsync();
        var attemptIds = await db.RunAttempts
            .Where(a => cardIds.Contains(a.CardId))
            .Select(a => a.Id)
            .ToListAsync();

        await db.Cards
            .Where(c => cardIds.Contains(c.Id))
            .ExecuteUpdateAsync(updates => updates
                .SetProperty(c => c.OwnerSessionId, (Guid?)null)
                .SetProperty(c => c.CurrentWorktreeId, (Guid?)null));
        await db.TokenUsages
            .Where(t => attemptIds.Contains(t.RunAttemptId))
            .ExecuteDeleteAsync();
        await db.RetrySchedules
            .Where(r => cardIds.Contains(r.CardId))
            .ExecuteDeleteAsync();
        await db.ExternalIssueRefs
            .Where(r => cardIds.Contains(r.CardId))
            .ExecuteDeleteAsync();
        await db.RunAttempts
            .Where(a => attemptIds.Contains(a.Id))
            .ExecuteDeleteAsync();
        await db.AgentSessions
            .Where(s => sessionIds.Contains(s.Id))
            .ExecuteDeleteAsync();
        await db.Worktrees
            .Where(w => worktreeIds.Contains(w.Id))
            .ExecuteDeleteAsync();
        // A Done move writes a CardWorktreeCleanup (CARD-1017) whose Restrict FKs name the card
        // and its Done revision; a leaked board here is synced by the next test's tick (CARD-1251).
        await db.CardWorktreeCleanups
            .Where(c => cardIds.Contains(c.CardId))
            .ExecuteDeleteAsync();
        await db.Cards
            .Where(c => cardIds.Contains(c.Id))
            .ExecuteDeleteAsync();
        await db.BoardWorkflowDefinitions
            .Where(d => boardIds.Contains(d.BoardId))
            .ExecuteDeleteAsync();
        await db.BoardColumns
            .Where(c => boardIds.Contains(c.BoardId))
            .ExecuteDeleteAsync();
        await db.Boards
            .Where(b => boardIds.Contains(b.Id))
            .ExecuteDeleteAsync();
        await db.Projects
            .Where(p => projectIds.Contains(p.Id))
            .ExecuteDeleteAsync();
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (predicate())
                return;

            await Task.Delay(50);
        }

        predicate().ShouldBeTrue();
    }

    private static void DeleteDirectoryBestEffort(string path)
    {
        try
        {
            if (!Directory.Exists(path))
                return;

            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);

            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup for temp worktree/session directories.
        }
    }

    private sealed record Graph(
        Project Project,
        Board Board,
        BoardColumn ActiveColumn,
        BoardColumn ReviewColumn,
        BoardColumn DoneColumn,
        Card Card);

    private sealed class Harness : IAsyncDisposable
    {
        public Harness(
            ServiceProvider provider,
            IServiceScope scope,
            OrchestratorService orchestrator,
            AgentSessionRuntime runtime,
            AgentSessionLaunchQueue launchQueue)
        {
            Provider = provider;
            Scope = scope;
            Orchestrator = orchestrator;
            Runtime = runtime;
            LaunchQueue = launchQueue;
        }

        public ServiceProvider Provider { get; }
        public IServiceScope Scope { get; }
        public OrchestratorService Orchestrator { get; }
        public AgentSessionRuntime Runtime { get; }
        public AgentSessionLaunchQueue LaunchQueue { get; }

        public async ValueTask DisposeAsync()
        {
            Scope.Dispose();
            await Provider.DisposeAsync();
        }
    }

    private sealed class QueueAdapterFactory : IAgentProtocolAdapterFactory
    {
        private readonly Queue<IAgentProtocolAdapter> _adapters;
        private readonly AgentSessionRuntime _runtime;

        public QueueAdapterFactory(IEnumerable<IAgentProtocolAdapter> adapters, AgentSessionRuntime runtime)
        {
            _adapters = new Queue<IAgentProtocolAdapter>(adapters);
            _runtime = runtime;
        }

        public IAgentProtocolAdapter Create(AgentKind kind)
        {
            if (_adapters.TryDequeue(out var adapter))
                return new RuntimeRegisteringAdapter(adapter, _runtime);

            throw new InvalidOperationException("No fake adapter was queued for dispatch.");
        }
    }

    private sealed class RuntimeRegisteringAdapter : IAgentProtocolAdapter
    {
        private readonly IAgentProtocolAdapter _inner;
        private readonly AgentSessionRuntime _runtime;
        private bool _registered;

        public RuntimeRegisteringAdapter(IAgentProtocolAdapter inner, AgentSessionRuntime runtime)
        {
            _inner = inner;
            _runtime = runtime;
        }

        public Task<int> Exited => _inner.Exited;
        public int? Pid => _inner.Pid;
        public AgentExitReason ExitReason => _inner.ExitReason;
        public string? AuditDirectory => _inner.AuditDirectory;
        public event Action<string>? OnTextDelta
        {
            add => _inner.OnTextDelta += value;
            remove => _inner.OnTextDelta -= value;
        }

        public async Task StartAsync(AgentLaunchSpec spec, CancellationToken ct)
        {
            if (!_registered && spec.SessionId is Guid sessionId)
            {
                _runtime.Register(sessionId, _inner);
                _registered = true;
            }

            await _inner.StartAsync(spec, ct);
        }

        public Task<bool> KillAsync(TimeSpan timeout, CancellationToken ct) => _inner.KillAsync(timeout, ct);
        public Task SendPromptAsync(string prompt, CancellationToken ct) => _inner.SendPromptAsync(prompt, ct);
        public Task<bool> WaitForFirstPromptOutputAsync(TimeSpan timeout, CancellationToken ct) => _inner.WaitForFirstPromptOutputAsync(timeout, ct);
        public Task SendInputAsync(string input, CancellationToken ct) => _inner.SendInputAsync(input, ct);
        public Task ResizeAsync(int cols, int rows, CancellationToken ct) => _inner.ResizeAsync(cols, rows, ct);
        public Task<bool> WaitForReadyAsync(CancellationToken ct) => _inner.WaitForReadyAsync(ct);
        public AgentLaunchBlock? LaunchBlock => _inner.LaunchBlock;
        public Task<AgentTurnResult> WaitForTurnCompleteAsync(CancellationToken ct) => _inner.WaitForTurnCompleteAsync(ct);
        public string SnapshotRawOutput() => _inner.SnapshotRawOutput();
        public Task<string> SnapshotRawOutputAsync(CancellationToken ct) => _inner.SnapshotRawOutputAsync(ct);
        public string SnapshotRenderedScreen() => _inner.SnapshotRenderedScreen();
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    private sealed class FakeIssueTracker : IIssueTracker
    {
        public FakeIssueTracker(TrackerKind kind, IReadOnlyList<TrackedIssue> issues)
        {
            Kind = kind;
            Candidates = issues;
            LookupIssues = issues;
        }

        public TrackerKind Kind { get; }

        public IReadOnlyList<TrackedIssue> Candidates { get; set; }

        public IReadOnlyList<TrackedIssue> LookupIssues { get; set; }

        public int FetchCandidatesCalls { get; private set; }

        public int FetchByIdsCalls { get; private set; }

        public Task<IReadOnlyList<TrackedIssue>> FetchCandidatesAsync(
            IssueTrackerConfig config,
            CancellationToken ct)
        {
            FetchCandidatesCalls++;
            return Task.FromResult(Candidates);
        }

        public Task<IReadOnlyList<TrackedIssue>> FetchByStatesAsync(
            IssueTrackerConfig config,
            IReadOnlyList<string> states,
            CancellationToken ct) =>
            Task.FromResult(Candidates);

        public Task<IReadOnlyList<TrackedIssue>> FetchByIdsAsync(
            IssueTrackerConfig config,
            IReadOnlyList<string> externalIds,
            CancellationToken ct)
        {
            FetchByIdsCalls++;
            var requested = externalIds.ToHashSet(StringComparer.Ordinal);
            return Task.FromResult<IReadOnlyList<TrackedIssue>>(
                LookupIssues
                    .Where(issue => requested.Contains(issue.ExternalId))
                    .ToList());
        }
    }

    private sealed class FakeWorktreeManager : IWorktreeManager
    {
        private readonly string _worktreeRoot;
        private readonly List<WorktreeInfo> _worktrees = [];

        public FakeWorktreeManager(string worktreeRoot)
        {
            _worktreeRoot = worktreeRoot;
        }

        public Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef, CancellationToken ct)
        {
            Directory.CreateDirectory(_worktreeRoot);
            var worktreePath = Path.Combine(_worktreeRoot, $"card-{cardId}");
            Directory.CreateDirectory(worktreePath);
            var now = DateTimeOffset.UtcNow;
            var info = new WorktreeInfo(cardId, repoPath, worktreePath, $"feat/card-{cardId}", baseRef, now, now);
            _worktrees.Add(info);
            return Task.FromResult(info);
        }

        public Task<IReadOnlyList<WorktreeInfo>> ListAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WorktreeInfo>>(_worktrees.ToList());

        public Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct) =>
            Task.CompletedTask;

        public Task TouchAsync(string worktreePath, CancellationToken ct) =>
            Task.CompletedTask;

        public Task<int> PruneStaleAsync(CancellationToken ct) =>
            Task.FromResult(0);
    }

    private sealed class OptionsMonitorStub<T> : IOptionsMonitor<T>
    {
        public OptionsMonitorStub(T currentValue)
        {
            CurrentValue = currentValue;
        }

        public T CurrentValue { get; }

        public T Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}