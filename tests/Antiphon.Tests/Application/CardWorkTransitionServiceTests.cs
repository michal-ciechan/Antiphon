using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Npgsql;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Antiphon.Server.Composition;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.Pty;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.WorkspaceHooks;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0040 S2: the sweep that moves a card from the delegated work bound to it.
/// </summary>
/// <remarks>
/// <para><b>[NotInParallel] with NO group key.</b> This drives a GLOBAL sweep, and a group key is
/// exactly the mistake <c>AgentSupervisionTests</c> made: it serialised the suite only against
/// itself while other suites' sweeps ticked concurrently. Every test additionally takes its own
/// migrated schema, so the sweep cannot see another test's cards at all, and every assertion is
/// scoped to rows the test created.</para>
/// </remarks>
[Category("Integration")]
[NotInParallel]
public class CardWorkTransitionServiceTests
{
    [Test]
    public async Task Unbound_conversion_worker_cannot_move_a_source_card_but_bound_work_can()
    {
        await using var world = await CardWorkTransitionServiceTestsHarness.CreateAsync();
        var card = await world.SeedCardAsync(CardStatus.Backlog);
        await world.SeedTaskAsync(card.Id, AgentTaskStatus.Queued, role: AgentTaskRole.Custom);
        await world.SeedTaskAsync(null, AgentTaskStatus.Dispatched,
            dispatchedAt: world.Now, role: AgentTaskRole.Custom);

        (await world.ScanAsync()).ShouldBe(0);
        (await world.ReadCardAsync(card.Id)).Status.ShouldBe(CardStatus.Backlog);
        (await world.MoveCountAsync(card.Id)).ShouldBe(0);

        await world.SeedTaskAsync(card.Id, AgentTaskStatus.Dispatched,
            dispatchedAt: world.Now.AddSeconds(1), role: AgentTaskRole.Custom);
        (await world.ScanAsync()).ShouldBe(1);
        (await world.ReadCardAsync(card.Id)).Status.ShouldBe(CardStatus.InProgress);
    }

    [Test]
    public async Task a_dispatched_task_moves_its_backlog_card_to_in_progress()
    {
        await using var world = await CardWorkTransitionServiceTestsHarness.CreateAsync();
        var card = await world.SeedCardAsync(CardStatus.Backlog);
        var task = await world.SeedTaskAsync(card.Id, AgentTaskStatus.Dispatched, dispatchedAt: world.Now);

        (await world.ScanAsync()).ShouldBe(1);

        var moved = await world.ReadCardAsync(card.Id);
        moved.Status.ShouldBe(CardStatus.InProgress);
        // The hold is what stops the orchestrator tick spawning a card session on top of the
        // delegate that caused the move (CARD-0087).
        moved.AutoDispatchHeldAt.ShouldNotBeNull();

        var revision = await world.LatestMoveAsync(card.Id);
        revision.EditedBy.ShouldBe("card-transitions");
        revision.ToStatus.ShouldBe(CardStatus.InProgress);
        revision.Reason.ShouldNotBeNull();
        revision.Reason!.ShouldContain(DelegationReportFormatter.Short(task.Id));
        revision.Reason.ShouldContain("dispatched against this card");

        // Structurally incapable of spawning: it calls ApplyColumnMove, not MoveAsync (CARD-0051).
        (await world.SessionCountForAsync(card.Id)).ShouldBe(0);
        world.CardChangedFor(card.Id).ShouldBeGreaterThanOrEqualTo(1);
    }

    [Test]
    public async Task a_settled_task_with_nothing_else_open_moves_the_card_to_review_and_dequeues_it()
    {
        await using var world = await CardWorkTransitionServiceTestsHarness.CreateAsync();
        var agent = await world.SeedAgentAsync();
        var card = await world.SeedCardAsync(CardStatus.InProgress, assignedAgentId: agent.Id, queuePosition: 1);
        await world.SeedTaskAsync(
            card.Id, AgentTaskStatus.Succeeded, dispatchedAt: world.Now.AddMinutes(-10), completedAt: world.Now);

        (await world.ScanAsync()).ShouldBe(1);

        var moved = await world.ReadCardAsync(card.Id);
        moved.Status.ShouldBe(CardStatus.Review);
        // A Review landing is finished from its agent's perspective — leaving it at queue head is
        // the CARD-0001 respawn loop.
        moved.AssignedAgentId.ShouldBeNull();
        moved.AgentQueuePosition.ShouldBeNull();
        moved.AutoDispatchHeldAt.ShouldBeNull();

        var revision = await world.LatestMoveAsync(card.Id);
        revision.ToStatus.ShouldBe(CardStatus.Review);
        revision.Reason!.ShouldContain("settled Succeeded; no other task is open");
    }

    [Test]
    public async Task a_settle_with_a_sibling_still_open_leaves_the_card_in_progress()
    {
        await using var world = await CardWorkTransitionServiceTestsHarness.CreateAsync();
        var card = await world.SeedCardAsync(CardStatus.InProgress);
        await world.SeedTaskAsync(
            card.Id, AgentTaskStatus.Succeeded, dispatchedAt: world.Now.AddMinutes(-20), completedAt: world.Now);
        await world.SeedTaskAsync(card.Id, AgentTaskStatus.Working, dispatchedAt: world.Now.AddMinutes(-5));

        (await world.ScanAsync()).ShouldBe(0);

        (await world.ReadCardAsync(card.Id)).Status.ShouldBe(CardStatus.InProgress);
        (await world.MoveCountAsync(card.Id)).ShouldBe(0);
    }

    [Test]
    public async Task a_blocked_task_counts_as_open()
    {
        await using var world = await CardWorkTransitionServiceTestsHarness.CreateAsync();
        var card = await world.SeedCardAsync(CardStatus.Backlog);
        await world.SeedTaskAsync(card.Id, AgentTaskStatus.Blocked, dispatchedAt: world.Now);

        (await world.ScanAsync()).ShouldBe(1);

        // The card is still being worked — by whoever answers the question.
        (await world.ReadCardAsync(card.Id)).Status.ShouldBe(CardStatus.InProgress);
    }

    [Test]
    public async Task C2667_Backlog()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        var log = new RecordingLogger<CardWorkTransitionService>();
        var fence = new AdmissionProbe();
        var cut = new CommitCut();
        var save = new SaveCut();
        var afterScan = new ScanCut();
        var visible = new Dictionary<Guid, (Guid Board, CardDto Card, Guid? Revision)>();
        await using var world = await CardWorkTransitionServiceTestsHarness.CreateAsync(configure: services =>
        {
            services.AddDbContext<AppDbContext>(o => o.AddInterceptors(fence, cut, save));
            services.AddSingleton<ILogger<CardWorkTransitionService>>(log);
            services.AddScoped<ICardWorkTransitionStore>(sp =>
                new ScanStore(new CardWorkTransitionStore(sp.GetRequiredService<AppDbContext>()), afterScan));
            services.AddSingleton<IEventBus>(sp =>
                new Recipient(sp.GetRequiredService<MockEventBus>(), sp.GetRequiredService<IServiceScopeFactory>(), visible));
        });
        var at = DateTime.UnixEpoch.AddSeconds(new DateTimeOffset(world.Now).ToUnixTimeSeconds() - 120);
        var agent = await world.SeedAgentAsync();
        await using var db = world.CreateContext();
        var columns = await db.BoardColumns.ToDictionaryAsync(c => c.CardStatus, c => c.Id, ct);
        var number = 100;
        Card Seed(CardStatus status = CardStatus.InProgress)
        {
            var card = new Card
            {
                Id = Guid.NewGuid(), BoardId = world.BoardId, Identifier = $"CARD-{++number:D4}",
                Title = "Sweep", Description = "2667", Status = status, BoardColumnId = columns[status],
                CreatedAt = at.AddDays(-1), UpdatedAt = at.AddDays(-1),
                AutoDispatchHeldAt = status == CardStatus.InProgress ? at.AddMinutes(-5) : null
            };
            db.Add(card);
            return card;
        }
        AgentTask Work(Card card, AgentTaskStatus status = AgentTaskStatus.Failed, AgentTaskRole role = AgentTaskRole.Code,
            AppDbContext? writer = null)
        {
            var id = Guid.NewGuid();
            var task = new AgentTask
            {
                Id = id, RootTaskId = id, CardId = card.Id, Title = "Sweep", Goal = "test",
                Kind = AgentTaskKind.Worker, Role = role, Status = status, WorkingDirectory = Path.GetTempPath(),
                ModelLevel = AgentModelLevel.High, CreatedAt = at.AddHours(-1),
                CompletedAt = status is AgentTaskStatus.Failed or AgentTaskStatus.Canceled or AgentTaskStatus.Succeeded ? at : null
            };
            (writer ?? db).Add(task);
            return task;
        }
        void Pickup(AgentTask task) => db.Add(new GitHubReviewPickup
        {
            Repository = "org/repo", IssueNumber = number, EventId = number, BoardId = world.BoardId,
            TaskId = task.Id, CardId = task.CardId, EnabledAtUtc = at, EventAtUtc = at
        });
        async Task<int> Sweep()
        {
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            return await world.ScanAsync(ct);
        }
        void Errors(params string[] messages) => log.Entries.Where(e => e.Exception != null)
            .Select(e => e.Exception!.Message).ToArray().ShouldBe(messages);

        var failed = Seed();
        failed.AssignedAgentId = agent.Id;
        failed.AgentQueuePosition = 1;
        var canceled = Seed();
        var pair = new[] { (failed, Work(failed)), (canceled, Work(canceled, AgentTaskStatus.Canceled, AgentTaskRole.Merge)) };
        fence.CardId = failed.Id;
        fence.Reader = world.CreateContext;
        var count = await Sweep();
        var saved = await db.Cards.AsNoTracking().ToDictionaryAsync(c => c.Id, ct);
        pair.Select(p => saved[p.Item1.Id].Status).ToArray()
            .ShouldBe(new[] { CardStatus.Backlog, CardStatus.Backlog }, "return-pair");
        fence.Result.ShouldBe("55P03", "admission-fence");
        fence.Hits.ShouldBe(1);
        fence.Writer.ShouldNotBe(fence.Probe);
        fence.SavedInTransaction.ShouldBeTrue();
        fence.CardId = null;
        var assigned = saved[failed.Id];
        (assigned.AssignedAgentId, assigned.AgentQueuePosition).ShouldBe(((Guid?)agent.Id, (int?)1), "assignment");
        foreach (var (original, winner) in pair)
        {
            var card = saved[original.Id];
            card.AutoDispatchHeldAt.ShouldBeNull("hold-cleared");
            (await world.SessionCountForAsync(card.Id)).ShouldBe(0, "no-session");
            visible[card.Id].Card.Status.ShouldBe(CardStatus.Backlog, "visible-at-notify");
            var moves = await world.MovesAsync(card.Id);
            moves.Count.ShouldBe(1);
            var move = moves[0];
            move.FromStatus.ShouldBe(CardStatus.InProgress);
            move.ToStatus.ShouldBe(CardStatus.Backlog);
            move.FromColumnId.ShouldBe(original.BoardColumnId);
            move.ToColumnId.ShouldBe(columns[CardStatus.Backlog]);
            card.BoardColumnId.ShouldBe(move.ToColumnId!.Value);
            CheckWinner(move, winner);
            card.TerminalReason.ShouldBeNull();
            card.ConcurrencyToken.ShouldNotBe(original.ConcurrencyToken);
            visible[card.Id].Board.ShouldBe(world.BoardId);
            visible[card.Id].Card.ConcurrencyToken.ShouldBe(card.ConcurrencyToken);
            visible[card.Id].Revision.ShouldBe(move.Id);
        }
        count.ShouldBe(2);
        (await Sweep()).ShouldBe(0);
        foreach (var (card, _) in pair)
        {
            (await world.MoveCountAsync(card.Id)).ShouldBe(1);
            world.CardChangedFor(card.Id).ShouldBe(1);
        }
        Errors();

        var cases = new List<(Card Card, CardStatus Expected, string Label)>();
        Card Case(string label, CardStatus expected = CardStatus.InProgress, CardStatus start = CardStatus.InProgress)
        {
            var card = Seed(start);
            cases.Add((card, expected, label));
            return card;
        }
        Work(Case("review-return", CardStatus.Review, CardStatus.Review));
        Work(Case("canceled-backlog", CardStatus.Backlog, CardStatus.Backlog), AgentTaskStatus.Canceled);
        foreach (var status in new[] { CardStatus.NeedsDecision, CardStatus.Done, CardStatus.Canceled })
            Work(Case(status.ToString(), status, status));
        var archived = Case("archive");
        archived.ArchivedAt = at;
        Work(archived);
        var owned = await world.SeedCardAsync(CardStatus.InProgress, owned: true);
        cases.Add((owned, owned.Status, "owner"));
        Work(owned);
        var undated = Work(Case("undated"));
        undated.CompletedAt = null;
        undated.DispatchedAt = at;
        var tie = Case("tie");
        Work(tie);
        Work(tie, AgentTaskStatus.Succeeded);
        var success = Case("success", CardStatus.Review);
        success.AssignedAgentId = agent.Id;
        success.AgentQueuePosition = 2;
        Work(success).CompletedAt = at.AddSeconds(-1);
        Work(success, AgentTaskStatus.Succeeded);
        var failure = Case("failure", CardStatus.Backlog);
        Work(failure, AgentTaskStatus.Succeeded).CompletedAt = at.AddSeconds(-1);
        Work(failure);
        foreach (var offset in new[] { 0, 1 })
        {
            foreach (var kind in new[] { CardRevisionKind.Move, CardRevisionKind.Reopen })
            {
                var c = Case(offset == 0 && kind == CardRevisionKind.Move ? "equal-move" : $"{kind}-{offset}");
                Work(c);
                c.Revisions.Add(new CardRevision { Id = Guid.NewGuid(), RevisionNumber = ++c.RevisionCount,
                    Kind = kind, CreatedAt = at.AddSeconds(offset), ToStatus = c.Status, EditedBy = "human" });
            }
            var fallback = Case($"fallback-{offset}");
            Work(fallback);
            fallback.UpdatedAt = at.AddSeconds(offset);
        }
        var edited = Case("edit", CardStatus.Backlog);
        Work(edited);
        edited.UpdatedAt = at.AddSeconds(1);
        edited.Revisions.Add(new CardRevision { Id = Guid.NewGuid(), RevisionNumber = ++edited.RevisionCount,
            Kind = CardRevisionKind.Move, CreatedAt = at.AddSeconds(-1), ToStatus = edited.Status });
        edited.Revisions.Add(new CardRevision { Id = Guid.NewGuid(), RevisionNumber = ++edited.RevisionCount,
            Kind = CardRevisionKind.ContentEdit, CreatedAt = edited.UpdatedAt });
        foreach (var role in new[] { AgentTaskRole.Check, AgentTaskRole.Diagnose, AgentTaskRole.Distill, AgentTaskRole.Review })
        {
            var ignored = Case(role == AgentTaskRole.Review ? "ignored-pickup" : $"ignored-{role}".ToLowerInvariant(), CardStatus.Backlog);
            Work(ignored);
            var peer = Work(ignored, AgentTaskStatus.Working, role);
            if (role == AgentTaskRole.Review) Pickup(peer);
            var alone = Work(Case($"alone-{role}"), AgentTaskStatus.Failed, role);
            if (role == AgentTaskRole.Review) Pickup(alone);
        }
        Work(Case("queued-alone", CardStatus.Backlog, CardStatus.Backlog), AgentTaskStatus.Queued);
        Work(Case("dispatch", CardStatus.InProgress, CardStatus.Backlog), AgentTaskStatus.Dispatched).DispatchedAt = at;
        var queued = Case("queued");
        Work(queued);
        var pending = Work(queued, AgentTaskStatus.Queued);
        foreach (var status in new[] { AgentTaskStatus.Dispatched, AgentTaskStatus.Working, AgentTaskStatus.Blocked })
        {
            var c = Case($"unstamped-{status}".ToLowerInvariant());
            Work(c);
            Work(c, status);
        }
        await Sweep();
        saved = await db.Cards.AsNoTracking().ToDictionaryAsync(c => c.Id, ct);
        foreach (var (card, expected, label) in cases)
        {
            if (expected == card.Status)
                (await world.MoveCountAsync(card.Id)).ShouldBe(0, label);
            saved[card.Id].Status.ShouldBe(expected, label);
        }
        saved[success.Id].AssignedAgentId.ShouldBeNull();
        saved[success.Id].AgentQueuePosition.ShouldBeNull();
        db.Attach(pending);
        pending.Status = AgentTaskStatus.Canceled;
        pending.CompletedAt = at.AddSeconds(1);
        (await Sweep()).ShouldBe(1);
        (await world.ReadCardAsync(queued.Id)).Status.ShouldBe(CardStatus.Backlog);
        CheckWinner(await world.LatestMoveAsync(queued.Id), pending);
        Errors();

        var races = new[] { "replacement", "stale-token", "winner-id", "winner-status", "winner-time", "human" }
            .ToDictionary(label => label, _ => Seed());
        var winners = races.ToDictionary(p => p.Key, p => Work(p.Value));
        Guid replacementId = Guid.Empty;
        afterScan.Write = async scanned =>
        {
            foreach (var (label, card) in races)
            {
                scanned.Count(t => t.CardId == card.Id && t.Id == winners[label].Id && t.CompletedAt == at).ShouldBe(1);
                await using var writer = world.CreateContext();
                await using var tx = await writer.Database.BeginTransactionAsync(ct);
                await new AgentTaskStore(writer).LockCardForNoKeyUpdateAsync(card.Id, ct);
                var current = await writer.Cards.SingleAsync(c => c.Id == card.Id, ct);
                var winner = winners[label];
                winner.Card = current;
                writer.Attach(winner);
                switch (label)
                {
                    case "replacement":
                    case "winner-id":
                        var next = Work(current, label == "replacement" ? AgentTaskStatus.Queued : AgentTaskStatus.Failed,
                            writer: writer);
                        if (label == "replacement") replacementId = next.Id;
                        else
                        {
                            winner.CompletedAt = at.AddSeconds(-1);
                            winners[label] = next;
                        }
                        break;
                    case "winner-status": winner.Status = AgentTaskStatus.Canceled; break;
                    case "winner-time": winner.CompletedAt = at.AddSeconds(1); break;
                    case "stale-token": current.ConcurrencyToken = Guid.NewGuid(); break;
                    case "human":
                        current.ConcurrencyToken = Guid.NewGuid();
                        current.Status = CardStatus.Review;
                        current.BoardColumnId = columns[current.Status];
                        writer.CardRevisions.Add(new CardRevision { CardId = current.Id, RevisionNumber = ++current.RevisionCount,
                            Kind = CardRevisionKind.Move, EditedBy = "human", FromStatus = card.Status, ToStatus = current.Status,
                            FromColumnId = card.BoardColumnId, ToColumnId = current.BoardColumnId, CreatedAt = at.AddSeconds(3) });
                        break;
                }
                await writer.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
        };
        await Sweep();
        foreach (var (label, card) in races)
        {
            (await world.MoveCountAsync(card.Id)).ShouldBe(0, label);
            world.CardChangedFor(card.Id).ShouldBe(0, label);
            var current = await world.ReadCardAsync(card.Id);
            current.Status.ShouldBe(label == "human" ? CardStatus.Review : CardStatus.InProgress);
            if (label == "replacement") current.ConcurrencyToken.ShouldBe(card.ConcurrencyToken);
            if (label == "stale-token") current.ConcurrencyToken.ShouldNotBe(card.ConcurrencyToken);
        }
        var replacement = await db.AgentTasks.SingleAsync(t => t.Id == replacementId, ct);
        replacement.Status.ShouldBe(AgentTaskStatus.Queued);
        replacement.CardId.ShouldBe(races["replacement"].Id);
        replacement.Status = AgentTaskStatus.Dispatched;
        replacement.DispatchedAt = at.AddSeconds(2);
        (await Sweep()).ShouldBe(4);
        (await world.ReadCardAsync(races["replacement"].Id)).Status.ShouldBe(CardStatus.InProgress);
        (await world.ReadCardAsync(races["human"].Id)).Status.ShouldBe(CardStatus.Review);
        (await db.CardRevisions.SingleAsync(r => r.CardId == races["human"].Id, ct)).EditedBy.ShouldBe("human");
        foreach (var key in new[] { "stale-token", "winner-id", "winner-status", "winner-time" })
        {
            (await world.ReadCardAsync(races[key].Id)).Status.ShouldBe(CardStatus.Backlog);
            CheckWinner(await world.LatestMoveAsync(races[key].Id), winners[key]);
        }
        Errors();

        var interrupted = Seed();
        Work(interrupted);
        cut.Armed = true;
        await Sweep();
        (await world.MoveCountAsync(interrupted.Id)).ShouldBe(0, "interrupted-move");
        (await world.ReadCardAsync(interrupted.Id)).ConcurrencyToken.ShouldBe(interrupted.ConcurrencyToken);
        world.CardChangedFor(interrupted.Id).ShouldBe(0);
        Errors("before commit");
        (await Sweep()).ShouldBe(1);
        (await world.ReadCardAsync(interrupted.Id)).Status.ShouldBe(CardStatus.Backlog);
        var dropped = Seed();
        Work(dropped);
        world.EventBus.ThrowOnceOnEvent = "CardChanged";
        await Sweep();
        (await world.ReadCardAsync(dropped.Id)).Status.ShouldBe(CardStatus.Backlog);
        world.CardChangedFor(dropped.Id).ShouldBe(0);
        (await Sweep()).ShouldBe(0);
        (await world.MoveCountAsync(dropped.Id)).ShouldBe(1);
        Errors("before commit", "MockEventBus throw-once on CardChanged");

        // Fail whichever return saves first. Admit its replacement after rollback,
        // before the same sweep can flush its next card's changes.
        var returns = new[] { Seed(), Seed() };
        foreach (var card in returns) Work(card);
        save.BeforeNextSave = async id =>
        {
            await using var writer = world.CreateContext();
            await using var tx = await writer.Database.BeginTransactionAsync(ct);
            await new AgentTaskStore(writer).LockCardForNoKeyUpdateAsync(id, ct);
            Work(returns.Single(c => c.Id == id), AgentTaskStatus.Queued, writer: writer);
            await writer.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        };
        (await Sweep()).ShouldBe(1);
        Errors("before commit", "MockEventBus throw-once on CardChanged", "before save");
        var failedSave = returns.Single(c => c.Id == save.FailedCardId);
        var other = returns.Single(c => c.Id != failedSave.Id);
        (await db.AgentTasks.CountAsync(t => t.CardId == failedSave.Id && t.Status == AgentTaskStatus.Queued, ct)).ShouldBe(1);
        (await world.ReadCardAsync(other.Id)).Status.ShouldBe(CardStatus.Backlog);
        (await world.MoveCountAsync(other.Id)).ShouldBe(1);
        world.CardChangedFor(other.Id).ShouldBe(1);
        var unchanged = await world.ReadCardAsync(failedSave.Id);
        unchanged.Status.ShouldBe(CardStatus.InProgress, "failed-save");
        unchanged.ConcurrencyToken.ShouldBe(failedSave.ConcurrencyToken);
        unchanged.RevisionCount.ShouldBe(failedSave.RevisionCount);
        (await db.CardRevisions.CountAsync(r => r.CardId == failedSave.Id, ct)).ShouldBe(0);
        world.CardChangedFor(failedSave.Id).ShouldBe(0);

        static void CheckWinner(CardRevision move, AgentTask task)
        {
            move.Reason!.ShouldContain(DelegationReportFormatter.Short(task.Id));
            move.Reason.ShouldContain(task.Role.ToString());
            move.Reason.ShouldContain(task.Status.ToString());
        }
    }

    private sealed class Recipient(MockEventBus bus, IServiceScopeFactory scopes,
        Dictionary<Guid, (Guid Board, CardDto Card, Guid? Revision)> visible) : IEventBus
    {
        public Task PublishToGroupAsync(string group, string eventName, object payload, CancellationToken ct = default) =>
            bus.PublishToGroupAsync(group, eventName, payload, ct);

        public async Task PublishToAllAsync(string eventName, object payload, CancellationToken ct = default)
        {
            await bus.PublishToAllAsync(eventName, payload, ct);
            if (eventName != "CardChanged") return;
            var change = JsonSerializer.SerializeToElement(payload);
            var id = change.GetProperty("cardId").GetGuid();
            await using var scope = scopes.CreateAsyncScope();
            var dto = await scope.ServiceProvider.GetRequiredService<CardService>().GetByIdAsync(id, ct);
            var revision = await scope.ServiceProvider.GetRequiredService<AppDbContext>().CardRevisions
                .Where(r => r.CardId == id).OrderByDescending(r => r.RevisionNumber)
                .Select(r => (Guid?)r.Id).FirstOrDefaultAsync(ct);
            visible[id] = (change.GetProperty("boardId").GetGuid(), dto, revision);
        }
    }

    private sealed class ScanCut
    {
        public Func<List<CardWorkTransitionTaskRow>, Task>? Write { get; set; }
    }

    private sealed class ScanStore(CardWorkTransitionStore store, ScanCut cut) : ICardWorkTransitionStore
    {
        private List<CardWorkTransitionTaskRow> _tasks = [];
        public Task<List<CardWorkTransitionCandidateRow>> ListCandidatesAsync(CancellationToken ct) =>
            store.ListCandidatesAsync(ct);
        public async Task<List<CardWorkTransitionTaskRow>> ListBoundTasksAsync(List<Guid> ids, CancellationToken ct) =>
            _tasks = await store.ListBoundTasksAsync(ids, ct);
        public async Task<List<CardWorkTransitionRevisionRow>> ListMoveRevisionsAsync(List<Guid> ids, CancellationToken ct)
        {
            var rows = await store.ListMoveRevisionsAsync(ids, ct);
            if (cut.Write is { } write)
            {
                cut.Write = null;
                await write(_tasks);
            }
            return rows;
        }
    }

    private sealed class SaveCut : SaveChangesInterceptor
    {
        public Func<Guid, Task>? BeforeNextSave { get; set; }
        public Guid? FailedCardId { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (BeforeNextSave is not { } admit) return result;
            if (FailedCardId is not Guid id)
            {
                FailedCardId = eventData.Context!.ChangeTracker.Entries<CardRevision>()
                    .Single(e => e.State == EntityState.Added).Entity.CardId;
                throw new InvalidOperationException("before save");
            }
            BeforeNextSave = null;
            await admit(id);
            return result;
        }
    }

    private sealed class CommitCut : DbTransactionInterceptor
    {
        public bool Armed { get; set; }
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (!Armed) return new(result);
            Armed = false;
            throw new InvalidOperationException("before commit");
        }
    }

    private sealed class AdmissionProbe : DbCommandInterceptor
    {
        public Guid? CardId { get; set; }
        public Func<AppDbContext> Reader { get; set; } = null!;
        public string? Result { get; private set; }
        public int Writer { get; private set; }
        public int Probe { get; private set; }
        public int Hits { get; private set; }
        public bool SavedInTransaction { get; private set; }
        private DbTransaction? _transaction;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (CardId is not Guid id || command.Transaction == null) return result;
            if (ReferenceEquals(command.Transaction, _transaction) && command.CommandText.Contains("UPDATE \"Cards\""))
                SavedInTransaction = true;
            if (!command.CommandText.Contains("FROM \"AgentTasks\"") ||
                !command.Parameters.Cast<DbParameter>().Any(p => Equals(p.Value, id) ||
                    p.Value is IEnumerable<Guid> ids && ids.SequenceEqual([id]))) return result;
            Hits++;
            _transaction = command.Transaction;
            Writer = ((NpgsqlConnection)command.Connection!).ProcessID;
            await using var db = Reader();
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
            Probe = ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
            try
            {
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT 1 FROM \"Cards\" WHERE \"Id\" = {id} FOR NO KEY UPDATE NOWAIT", cancellationToken);
                Result = "lock acquired";
            }
            catch (PostgresException ex) { Result = ex.SqlState; }
            await tx.RollbackAsync(cancellationToken);
            Console.WriteLine($"Admission fence writer={Writer} probe={Probe} isolation={command.Transaction.IsolationLevel} result={Result}");
            return result;
        }
    }

    [Test]
    public async Task a_succeeded_after_an_earlier_failure_still_reaches_review()
    {
        await using var world = await CardWorkTransitionServiceTestsHarness.CreateAsync();
        var card = await world.SeedCardAsync(CardStatus.InProgress);
        await world.SeedTaskAsync(
            card.Id, AgentTaskStatus.Failed, dispatchedAt: world.Now.AddMinutes(-40), completedAt: world.Now.AddMinutes(-30));
        await world.SeedTaskAsync(
            card.Id, AgentTaskStatus.Succeeded, dispatchedAt: world.Now.AddMinutes(-20), completedAt: world.Now);

        (await world.ScanAsync()).ShouldBe(1);

        (await world.ReadCardAsync(card.Id)).Status.ShouldBe(CardStatus.Review);
    }

    [Test]
    public async Task a_backlog_card_whose_only_evidence_is_a_settle_goes_straight_to_review()
    {
        await using var world = await CardWorkTransitionServiceTestsHarness.CreateAsync();
        // The CARD-0069 shape: the work ran as a delegated task and the card never left Backlog.
        var card = await world.SeedCardAsync(CardStatus.Backlog);
        await world.SeedTaskAsync(
            card.Id, AgentTaskStatus.Succeeded, dispatchedAt: world.Now.AddMinutes(-30), completedAt: world.Now);

        (await world.ScanAsync()).ShouldBe(1);

        (await world.ReadCardAsync(card.Id)).Status.ShouldBe(CardStatus.Review);
        var moves = await world.MovesAsync(card.Id);
        // One move, not two: never routed via In Progress.
        moves.Count.ShouldBe(1);
        moves[0].FromStatus.ShouldBe(CardStatus.Backlog);
        moves[0].ToStatus.ShouldBe(CardStatus.Review);
    }

    [Test]
    public async Task a_human_move_newer_than_the_evidence_is_never_overridden_and_the_next_dispatch_moves_it_again()
    {
        await using var world = await CardWorkTransitionServiceTestsHarness.CreateAsync();
        var card = await world.SeedCardAsync(CardStatus.InProgress);
        await world.SeedTaskAsync(
            card.Id, AgentTaskStatus.Succeeded, dispatchedAt: world.Now.AddMinutes(-60), completedAt: world.Now.AddMinutes(-30));
        // The human's word, recorded AFTER the settle: "needs another pass".
        await world.SeedHumanMoveAsync(card.Id, CardStatus.InProgress, world.Now.AddMinutes(-10));

        (await world.ScanAsync()).ShouldBe(0);
        (await world.ReadCardAsync(card.Id)).Status.ShouldBe(CardStatus.InProgress);

        // A newer dispatch IS newer than the human's word, so it speaks again. Move the card to
        // Backlog first so there is somewhere to move it FROM.
        await world.SeedHumanMoveAsync(card.Id, CardStatus.Backlog, world.Now.AddMinutes(-5), apply: true);
        await world.SeedTaskAsync(card.Id, AgentTaskStatus.Dispatched, dispatchedAt: world.Now);

        (await world.ScanAsync()).ShouldBe(1);
        (await world.ReadCardAsync(card.Id)).Status.ShouldBe(CardStatus.InProgress);
    }

    [Test]
    public async Task cards_the_sweep_must_not_touch_are_left_alone()
    {
        await using var world = await CardWorkTransitionServiceTestsHarness.CreateAsync();
        var needsDecision = await world.SeedCardAsync(CardStatus.NeedsDecision);
        var done = await world.SeedCardAsync(CardStatus.Done);
        var canceled = await world.SeedCardAsync(CardStatus.Canceled);
        var archived = await world.SeedCardAsync(CardStatus.Backlog, archived: true);
        var owned = await world.SeedCardAsync(CardStatus.Backlog, owned: true);
        foreach (var card in new[] { needsDecision, done, canceled, archived, owned })
            await world.SeedTaskAsync(card.Id, AgentTaskStatus.Dispatched, dispatchedAt: world.Now);

        (await world.ScanAsync()).ShouldBe(0);

        (await world.ReadCardAsync(needsDecision.Id)).Status.ShouldBe(CardStatus.NeedsDecision);
        (await world.ReadCardAsync(done.Id)).Status.ShouldBe(CardStatus.Done);
        (await world.ReadCardAsync(canceled.Id)).Status.ShouldBe(CardStatus.Canceled);
        (await world.ReadCardAsync(archived.Id)).Status.ShouldBe(CardStatus.Backlog);
        // The RunAttempt / card-spawn path owns this one and keeps it (CARD-0040 §4).
        (await world.ReadCardAsync(owned.Id)).Status.ShouldBe(CardStatus.Backlog);
    }

    [Test]
    public async Task check_tasks_are_ignored()
    {
        await using var world = await CardWorkTransitionServiceTestsHarness.CreateAsync();
        var card = await world.SeedCardAsync(CardStatus.Backlog);
        await world.SeedTaskAsync(
            card.Id, AgentTaskStatus.Dispatched, dispatchedAt: world.Now, role: AgentTaskRole.Check);

        (await world.ScanAsync()).ShouldBe(0);

        (await world.ReadCardAsync(card.Id)).Status.ShouldBe(CardStatus.Backlog);
    }

    [Test]
    public async Task a_second_sweep_over_unchanged_rows_writes_nothing()
    {
        await using var world = await CardWorkTransitionServiceTestsHarness.CreateAsync();
        var card = await world.SeedCardAsync(CardStatus.Backlog);
        await world.SeedTaskAsync(card.Id, AgentTaskStatus.Dispatched, dispatchedAt: world.Now);

        (await world.ScanAsync()).ShouldBe(1);
        // Its own Move row is now the card's last word, and it is newer than the evidence.
        (await world.ScanAsync()).ShouldBe(0);

        (await world.MoveCountAsync(card.Id)).ShouldBe(1);
    }

    [Test]
    public async Task the_sweep_does_nothing_when_it_is_disabled()
    {
        await using var world = await CardWorkTransitionServiceTestsHarness.CreateAsync(enabled: false);
        var card = await world.SeedCardAsync(CardStatus.Backlog);
        await world.SeedTaskAsync(card.Id, AgentTaskStatus.Dispatched, dispatchedAt: world.Now);

        (await world.ScanAsync()).ShouldBe(0);

        (await world.ReadCardAsync(card.Id)).Status.ShouldBe(CardStatus.Backlog);
        (await world.MoveCountAsync(card.Id)).ShouldBe(0);
    }

    // ---- harness -------------------------------------------------------------------------------

    /// <summary>
    /// One migrated schema, one project, one board with the four columns, and the services the
    /// sweep needs. The isolated schema is what makes a GLOBAL sweep safe to run in a shared
    /// container: there are no other tests' cards in it to move.
    /// </summary>
    internal sealed class CardWorkTransitionServiceTestsHarness : IAsyncDisposable
    {
        private readonly IsolatedTestSchema _schema;
        private readonly ServiceProvider _provider;
        private readonly string _tempRoot;
        private int _cardNumber;

        private CardWorkTransitionServiceTestsHarness(IsolatedTestSchema schema, ServiceProvider provider, string tempRoot,
            MockEventBus eventBus, Guid boardId)
        {
            _schema = schema;
            _provider = provider;
            _tempRoot = tempRoot;
            EventBus = eventBus;
            BoardId = boardId;
        }

        public MockEventBus EventBus { get; }

        public Guid BoardId { get; }

        public DateTime Now { get; } = DateTime.UtcNow;

        public static async Task<CardWorkTransitionServiceTestsHarness> CreateAsync(bool enabled = true, Action<IServiceCollection>? configure = null)
        {
            var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
            var tempRoot = Path.Combine(Path.GetTempPath(), $"antiphon-card-transitions-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempRoot);

            var services = new ServiceCollection();
            services.AddDbContext<AppDbContext>(options =>
                options.UseNpgsql(schema.ConnectionString, npgsql =>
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
                SessionLogPath = Path.Combine(tempRoot, "session-logs"),
            }));
            services.AddSingleton<IOptions<OrchestratorSettings>>(Options.Create(new OrchestratorSettings
            {
                InternalTrackerRepositoryPathPrefix = tempRoot,
            }));
            services.AddSingleton<IOptions<DelegationSettings>>(Options.Create(new DelegationSettings()));
            services.AddSingleton<IOptions<CardWorkTransitionSettings>>(
                Options.Create(new CardWorkTransitionSettings { Enabled = enabled }));
            services.AddSingleton<IOptionsMonitor<AgentRegistrySettings>>(
                new TransitionOptionsMonitor<AgentRegistrySettings>(new AgentRegistrySettings
                {
                    DefaultDefinition = "fake",
                    Definitions =
                    {
                        ["fake"] = new AgentDefinition
                        {
                            Kind = "Raw",
                            Exe = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                        },
                    },
                }));
            services.AddSingleton<AgentRegistry>();
            services.AddSingleton<IWorktreeManager>(new NoWorktreeManager());
            services.AddSingleton<IAgentProtocolAdapterFactory>(new NoAdapterFactory());
            services.AddSingleton<IWorkspaceHookRunner>(
                new WorkspaceHookRunner(NullLogger<WorkspaceHookRunner>.Instance));
            services.AddScoped<WorkspaceHookService>();
            services.AddSingleton<AgentSessionRuntime>();
            services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
            services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
            services.AddSingleton<SessionMessageQueueService>();
            services.TryAddScoped<IAgentSessionStore, AgentSessionStore>();
            services.AddScoped<AgentSessionService>();
            services.AddScoped<AgentSessionLaunchComposer>();
            services.TryAddScoped<IAgentSessionLaunchComposerStore, AgentSessionLaunchComposerStore>();
            services.AddScoped<RetryScheduler>();
            services.AddScoped<IExternalTrackerSyncStore, ExternalTrackerSyncStore>();
            services.AddScoped<ExternalTrackerSyncService>();
            services.AddSingleton<OrchestratorControlState>();
            services.AddSingleton<AgentSessionLaunchQueue>();
            services.TryAddScoped<IAgentSessionLaunchQueueStore, AgentSessionLaunchQueueStore>();
            services.TryAddScoped<IOrchestratorStore, OrchestratorStore>();
            services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddScoped<OrchestratorService>();
            services.AddScoped<CardWorkflowRunFactory>();
            services.TryAddScoped<IAgentStore, AgentStore>();
            services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
            services.TryAddScoped<IHerdrLaneStore, HerdrLaneStore>();
            services.AddScoped<AgentService>();
            services.AddSingleton<IDirectoryWriter>(
                new Antiphon.Server.Infrastructure.FileSystem.FileSystemDirectoryWriter(
                    new System.IO.Abstractions.FileSystem()));
            services.AddScoped<IBoardStore, BoardStore>();
            services.AddScoped<IBoardRuntimeStore, BoardRuntimeStore>();
            services.AddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddScoped<BoardService>();
            services.AddGitWorkspaceService();
            services.AddScoped<AgentReviewCheckpointService>();
            services.TryAddScoped<IAgentReviewCheckpointStore, AgentReviewCheckpointStore>();
            services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddScoped<CardService>();
            services.TryAddScoped<ICardStore, CardStore>();
            services.TryAddScoped<ICardContextUsageReader, CardContextUsageReader>();
            services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
            services.TryAddScoped<IRowLocks, EfRowLocks>();
            services.TryAddScoped<IAdvisoryLocks, EfAdvisoryLocks>();
            services.AddScoped<ICardWorkTransitionStore, CardWorkTransitionStore>();
            services.AddScoped<CardWorkTransitionService>();
            services.AddLogging();

            configure?.Invoke(services);
            var provider = services.BuildServiceProvider();
            var boardId = await SeedBoardAsync(provider, tempRoot);
            return new CardWorkTransitionServiceTestsHarness(schema, provider, tempRoot, eventBus, boardId);
        }

        private static async Task<Guid> SeedBoardAsync(ServiceProvider provider, string tempRoot)
        {
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = DateTime.UtcNow;
            var project = new Project
            {
                Id = Guid.NewGuid(),
                Name = "Transition project",
                GitRepositoryUrl = "https://example.test/transitions.git",
                LocalRepositoryPath = Path.Combine(tempRoot, "repo"),
                BaseBranch = "main",
                CreatedAt = now,
                UpdatedAt = now,
            };
            var board = new Board
            {
                Id = Guid.NewGuid(),
                ProjectId = project.Id,
                Name = "Transitions",
                MaxConcurrentSessions = 1,
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.AddRange(project, board);

            var columns = new (string Key, string Name, CardStatus Status, bool Active, bool Terminal)[]
            {
                ("backlog", "Backlog", CardStatus.Backlog, false, false),
                ("in-progress", "In Progress", CardStatus.InProgress, true, false),
                ("review", "Review", CardStatus.Review, false, false),
                ("needs-decision", "Needs decision", CardStatus.NeedsDecision, false, false),
                ("done", "Done", CardStatus.Done, false, true),
                ("canceled", "Canceled", CardStatus.Canceled, false, true),
            };
            for (var i = 0; i < columns.Length; i++)
            {
                var (key, name, status, active, terminal) = columns[i];
                db.BoardColumns.Add(new BoardColumn
                {
                    Id = Guid.NewGuid(),
                    BoardId = board.Id,
                    StateKey = key,
                    Name = name,
                    ColumnOrder = i,
                    CardStatus = status,
                    IsActive = active,
                    IsTerminal = terminal,
                    CreatedAt = now,
                    UpdatedAt = now,
                });
            }

            await db.SaveChangesAsync();
            return board.Id;
        }

        public async Task<int> ScanAsync(CancellationToken ct = default)
        {
            await using var scope = _provider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<CardWorkTransitionService>()
                .ScanAsync(ct);
        }

        public async Task<Card> SeedCardAsync(
            CardStatus status,
            bool archived = false,
            bool owned = false,
            Guid? assignedAgentId = null,
            int? queuePosition = null)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var column = await db.BoardColumns.FirstAsync(c => c.BoardId == BoardId && c.CardStatus == status);

            Guid? ownerSessionId = null;
            if (owned)
            {
                var session = new AgentSession
                {
                    Id = Guid.NewGuid(),
                    DefinitionName = "fake",
                    AgentKind = AgentKind.ClaudeCode,
                    Status = SessionStatus.Running,
                    Cwd = _tempRoot,
                    Cols = 120,
                    Rows = 30,
                    CreatedAt = Now,
                    StartedAt = Now,
                    LastSeenAt = Now,
                };
                db.AgentSessions.Add(session);
                await db.SaveChangesAsync();
                ownerSessionId = session.Id;
            }

            var card = new Card
            {
                Id = Guid.NewGuid(),
                BoardId = BoardId,
                BoardColumnId = column.Id,
                Identifier = $"CARD-{Interlocked.Increment(ref _cardNumber):0000}",
                Title = $"Transition card {status}",
                Description = "Sweep test.",
                Status = status,
                OwnerSessionId = ownerSessionId,
                AssignedAgentId = assignedAgentId,
                AgentQueuePosition = queuePosition,
                ArchivedAt = archived ? Now : null,
                ArchivedReason = archived ? "Sweep test." : null,
                // Older than any evidence a test seeds, so the edge trigger fires unless a test
                // deliberately records a newer human move.
                CreatedAt = Now.AddDays(-30),
                UpdatedAt = Now.AddDays(-30),
            };
            db.Cards.Add(card);
            await db.SaveChangesAsync();
            return card;
        }

        public async Task<Agent> SeedAgentAsync()
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var agent = new Agent
            {
                Id = Guid.NewGuid(),
                Name = $"transition-{Guid.NewGuid():N}"[..24],
                Slug = $"tr-{Guid.NewGuid():N}"[..18],
                WorkingDirectory = _tempRoot,
                Details = "Sweep test agent.",
                BoardId = BoardId,
                CreatedAt = Now,
                UpdatedAt = Now,
            };
            db.Agents.Add(agent);
            await db.SaveChangesAsync();
            return agent;
        }

        public async Task<AgentTask> SeedTaskAsync(
            Guid? cardId,
            AgentTaskStatus status,
            DateTime? dispatchedAt = null,
            DateTime? completedAt = null,
            AgentTaskRole role = AgentTaskRole.Code)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var id = Guid.NewGuid();
            var task = new AgentTask
            {
                Id = id,
                RootTaskId = id,
                Depth = 0,
                Title = "Bound task",
                Goal = "Sweep test task.",
                Kind = AgentTaskKind.Worker,
                Role = role,
                CardId = cardId,
                ModelLevel = AgentModelLevel.High,
                WorkingDirectory = _tempRoot,
                Status = status,
                DispatchedAt = dispatchedAt,
                CompletedAt = completedAt,
                CreatedAt = dispatchedAt ?? Now,
            };
            db.AgentTasks.Add(task);
            await db.SaveChangesAsync();
            return task;
        }

        /// <summary>
        /// Records what a human's <c>scripts/antiphon card move</c> leaves behind: a Move revision at a chosen
        /// time. <paramref name="apply"/> also lands the card in that column, for the cases where
        /// the sweep then has somewhere to move it from.
        /// </summary>
        public async Task SeedHumanMoveAsync(Guid cardId, CardStatus to, DateTime at, bool apply = false)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var card = await db.Cards.FirstAsync(c => c.Id == cardId);
            var column = await db.BoardColumns.FirstAsync(c => c.BoardId == BoardId && c.CardStatus == to);

            db.CardRevisions.Add(new CardRevision
            {
                Id = Guid.NewGuid(),
                CardId = cardId,
                RevisionNumber = ++card.RevisionCount,
                Kind = CardRevisionKind.Move,
                FromColumnId = card.BoardColumnId,
                ToColumnId = column.Id,
                FromStatus = card.Status,
                ToStatus = to,
                Reason = "needs another pass",
                CreatedAt = at,
            });
            if (apply)
            {
                card.BoardColumnId = column.Id;
                card.Status = to;
            }

            await db.SaveChangesAsync();
        }

        public AppDbContext CreateContext() =>
            new(TestDbFixture.CreateDbContextOptions(_schema.ConnectionString));

        public async Task<Card> ReadCardAsync(Guid cardId)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.Cards.AsNoTracking().FirstAsync(c => c.Id == cardId);
        }

        public async Task<List<CardRevision>> MovesAsync(Guid cardId)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.CardRevisions.AsNoTracking()
                .Where(r => r.CardId == cardId && r.Kind == CardRevisionKind.Move && r.EditedBy == "card-transitions")
                .OrderBy(r => r.RevisionNumber)
                .ToListAsync();
        }

        public async Task<int> MoveCountAsync(Guid cardId) => (await MovesAsync(cardId)).Count;

        public async Task<CardRevision> LatestMoveAsync(Guid cardId) => (await MovesAsync(cardId))[^1];

        public async Task<MoveCardResult> MoveToAsync(Guid cardId, CardStatus to, string reason)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var card = await db.Cards.SingleAsync(c => c.Id == cardId);
            var column = await db.BoardColumns.FirstAsync(c => c.BoardId == BoardId && c.CardStatus == to);
            return await scope.ServiceProvider.GetRequiredService<CardService>()
                .MoveAsync(cardId, new MoveCardRequest(column.Id, card.ConcurrencyToken, reason), CancellationToken.None);
        }

        public async Task<ReopenCardResult> ReopenToAsync(Guid cardId, CardStatus to, string reason)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var card = await db.Cards.SingleAsync(c => c.Id == cardId);
            var column = await db.BoardColumns.FirstAsync(c => c.BoardId == BoardId && c.CardStatus == to);
            return await scope.ServiceProvider.GetRequiredService<CardService>()
                .ReopenAsync(cardId, new ReopenCardRequest(card.ConcurrencyToken, reason, column.Id), CancellationToken.None);
        }

        public async Task<List<CardRevision>> DecisionRevisionsAsync(Guid cardId)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.CardRevisions.AsNoTracking()
                .Where(r => r.CardId == cardId && r.ToStatus == CardStatus.NeedsDecision)
                .OrderBy(r => r.RevisionNumber)
                .ToListAsync();
        }

        public async Task<int> SessionCountForAsync(Guid cardId)
        {
            await using var scope = _provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.AgentSessions.AsNoTracking().CountAsync(s => s.CardId == cardId);
        }

        public int CardChangedFor(Guid cardId) => EventBus.PublishedEvents
            .Count(e => e.EventName == "CardChanged" && e.Payload.ToString()!.Contains(cardId.ToString()));

        public async ValueTask DisposeAsync()
        {
            await _provider.DisposeAsync();
            await _schema.DisposeAsync();
            try { Directory.Delete(_tempRoot, recursive: true); }
            catch (IOException) { }
        }
    }

    /// <summary>No test here spawns a session; asking for an adapter is a bug in the test.</summary>
    private sealed class NoAdapterFactory : IAgentProtocolAdapterFactory
    {
        public IAgentProtocolAdapter Create(AgentKind kind) =>
            throw new InvalidOperationException("The sweep must never launch an agent session.");
    }

    /// <summary>An automated move cannot spawn, so it can never reach a worktree either.</summary>
    private sealed class NoWorktreeManager : IWorktreeManager
    {
        public Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef, CancellationToken ct) =>
            throw new InvalidOperationException("The sweep must never create a worktree.");

        public Task<IReadOnlyList<WorktreeInfo>> ListAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WorktreeInfo>>([]);

        public Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct) => Task.CompletedTask;

        public Task TouchAsync(string worktreePath, CancellationToken ct) => Task.CompletedTask;

        public Task<int> PruneStaleAsync(CancellationToken ct) => Task.FromResult(0);
    }

    private sealed class TransitionOptionsMonitor<T> : IOptionsMonitor<T>
    {
        public TransitionOptionsMonitor(T currentValue) => CurrentValue = currentValue;

        public T CurrentValue { get; }

        public T Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
