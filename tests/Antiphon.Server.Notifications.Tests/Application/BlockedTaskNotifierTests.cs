using Antiphon.Messaging;
using Antiphon.Messaging.Client;
using Antiphon.Messaging.Client.Testing;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0036 S3: one loud ping per new block. Isolated schema because SweepAsync walks every
/// Blocked task and every digest-enabled channel, and a send-then-record miss must not write
/// HumanNotified onto another suite's row.
/// </summary>
[Category("Integration")]
[NotInParallel]
public class BlockedTaskNotifierTests
{
    [Test]
    public void Human_notified_is_an_appended_event_type_after_the_existing_contract()
    {
        ((int)AgentTaskEventType.HumanNotified).ShouldBe(17);
    }

    [Test]
    public async Task A_newly_blocked_task_is_pinged_exactly_once()
    {
        await using var h = await Harness.CreateAsync();
        try
        {
            var channel = await h.SeedChannelAsync();
            var task = await h.SeedBlockedAsync("Need a decision.");

            await h.Notifier.SweepAsync(CancellationToken.None);
            await h.Notifier.SweepAsync(CancellationToken.None);

            PingsFor(h, task).Count.ShouldBe(1);
            PingsFor(h, task)[0].ConversationId.ShouldBe(channel.ExternalId);
            (await h.NotifiedAsync(task)).Count.ShouldBe(1);
        }
        finally
        {
            await h.CleanupAsync();
        }
    }

    /// <summary>A task deleted while its ping went out cannot take the receipt. That is its own failure: the next
    /// task's receipt must be saved, or it is pinged again on every sweep.</summary>
    [Test]
    public async Task A_task_deleted_during_its_ping_does_not_cost_the_next_task_its_receipt()
    {
        var producer = new FirstSendProducer();
        await using var h = await Harness.CreateAsync(producer);
        await h.SeedChannelAsync();
        Guid[] tasks = [await h.SeedBlockedAsync("First?"), await h.SeedBlockedAsync("Second?")];
        Guid Pinged(ChannelReply reply) => tasks.Single(id => reply.Text!.Contains($"task {id.ToString("N")[..8]}"));
        producer.OnFirstSend = async reply =>
        {
            var gone = Pinged(reply);
            await using var other = h.NewDb();
            await other.AgentTaskEvents.Where(e => e.AgentTaskId == gone).ExecuteDeleteAsync();
            (await other.AgentTasks.Where(t => t.Id == gone).ExecuteDeleteAsync()).ShouldBe(1);
        };

        await h.Notifier.SweepAsync(CancellationToken.None);
        var next = tasks.Single(id => id != Pinged(producer.Sent[0]));
        (await h.NotifiedAsync(next)).ShouldHaveSingleItem();
        await h.Notifier.SweepAsync(CancellationToken.None);

        producer.Sent.Count(reply => Pinged(reply) == next).ShouldBe(1);
    }

    /// <summary>The ping is out, so one failed save of its receipt must not send it again.</summary>
    [Test]
    public async Task One_failed_save_of_the_receipt_does_not_ping_twice()
    {
        await using var h = await Harness.CreateAsync(saveFault: new ThrowOnceSaveInterceptor(when: db => db.ChangeTracker
            .Entries<AgentTaskEvent>().Any(e => e.State == EntityState.Added && e.Entity.Type == AgentTaskEventType.HumanNotified)));
        await h.SeedChannelAsync();
        Guid[] tasks = [await h.SeedBlockedAsync("First?"), await h.SeedBlockedAsync("Second?"), await h.SeedBlockedAsync("Third?")];

        await h.Notifier.SweepAsync(CancellationToken.None);
        await h.Notifier.SweepAsync(CancellationToken.None);

        tasks.Select(task => PingsFor(h, task).Count).ShouldBe([1, 1, 1]);
        foreach (var task in tasks)
            (await h.NotifiedAsync(task)).ShouldHaveSingleItem();
    }

    [Test]
    public async Task A_task_that_blocks_again_after_being_answered_is_pinged_again()
    {
        await using var h = await Harness.CreateAsync();
        try
        {
            await h.SeedChannelAsync();
            var task = await h.SeedBlockedAsync("First question.");

            await h.Notifier.SweepAsync(CancellationToken.None);
            PingsFor(h, task).Count.ShouldBe(1);

            h.Clock.Advance(TimeSpan.FromMinutes(5));
            await h.AddEventAsync(task, AgentTaskEventType.Blocked, "Second question.");

            await h.Notifier.SweepAsync(CancellationToken.None);

            PingsFor(h, task).Count.ShouldBe(2);
            (await h.NotifiedAsync(task)).Count.ShouldBe(2);
        }
        finally
        {
            await h.CleanupAsync();
        }
    }

    [Test]
    public async Task A_task_already_answered_before_the_sweep_is_not_pinged()
    {
        await using var h = await Harness.CreateAsync();
        try
        {
            await h.SeedChannelAsync();
            var task = await h.SeedBlockedAsync("Can I continue?");
            await h.AnswerAsync(task);

            await h.Notifier.SweepAsync(CancellationToken.None);

            PingsFor(h, task).ShouldBeEmpty();
            (await h.NotifiedAsync(task)).ShouldBeEmpty();
        }
        finally
        {
            await h.CleanupAsync();
        }
    }

    [Test]
    public async Task C2441_ReviewSettledAfterEventReadKeepsWarningWithoutPinging()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var h = await Harness.CreateAsync();
        await h.SeedChannelAsync();
        var taskId = await h.SeedBlockedAsync("Continue review?", AgentTaskRole.Review);
        var outcomeId = Guid.NewGuid();
        var store = new AfterEventsStore(new BlockedTaskNotifierStore(h.Db), async () =>
        {
            await h.AnswerAsync(taskId);
            h.Clock.Advance(TimeSpan.FromSeconds(1));
            var review = h.Db.AgentTasks.Local.Single(t => t.Id == taskId);
            review.Status = AgentTaskStatus.Succeeded;
            review.CompletedAt = h.Clock.GetUtcNow().UtcDateTime;
            h.Db.StageOutcomes.Add(new StageOutcome
            {
                Id = outcomeId, StageTaskId = taskId, Stage = OrchestrationStage.Review,
                Source = StageOutcomeSource.Delegate, Outcome = StageOutcomeKind.Clean,
                RecordedAt = review.CompletedAt.Value,
            });
            await h.AddEventAsync(taskId, AgentTaskEventType.Completed, "Delegate reported Clean");
        });

        await h.BuildNotifier(store).SweepAsync(ct);

        var feed = await h.Attention.GetAsync(ct);
        var item = feed.Items.Where(i => i.TaskId == taskId).ShouldHaveSingleItem();
        item.Kind.ShouldBe(AttentionKind.ReviewEvidenceUnbound);
        item.ConditionKey.ShouldBe($"review-evidence-unbound:{outcomeId:D}");
        var notified = await h.NotifiedAsync(taskId);
        (h.Messaging.SentReplies.Count, notified.Count).ShouldBe((0, 0), "channel pings and HumanNotified events");
    }

    [Test]
    public async Task A_throwing_send_records_no_human_notified_event_so_the_next_sweep_retries()
    {
        var producer = new ThrowingProducer();
        await using var h = await Harness.CreateAsync(producer);
        try
        {
            await h.SeedChannelAsync();
            var task = await h.SeedBlockedAsync("Still waiting.");

            await h.Notifier.SweepAsync(CancellationToken.None);

            producer.Attempts.ShouldBe(1);
            (await h.NotifiedAsync(task)).ShouldBeEmpty();
            PingsFor(h, task).ShouldBeEmpty();

            h.ReplaceProducer(new FakeAntiphonMessagingClient());
            await h.Notifier.SweepAsync(CancellationToken.None);

            PingsFor(h, task).Count.ShouldBe(1);
            (await h.NotifiedAsync(task)).Count.ShouldBe(1);
        }
        finally
        {
            await h.CleanupAsync();
        }
    }

    [Test]
    public async Task A_check_role_blocked_task_is_not_pinged()
    {
        await using var h = await Harness.CreateAsync();
        try
        {
            await h.SeedChannelAsync();
            var task = await h.SeedBlockedAsync("LOOKS STUCK — session idle 28m.", AgentTaskRole.Check);

            await h.Notifier.SweepAsync(CancellationToken.None);

            PingsFor(h, task).ShouldBeEmpty();
            (await h.NotifiedAsync(task)).ShouldBeEmpty();
        }
        finally
        {
            await h.CleanupAsync();
        }
    }

    [Test]
    public async Task C1803_SeatIdleBesideTheQuestionStillPingsOnce()
    {
        await using var h = await Harness.CreateAsync();
        try
        {
            await h.SeedChannelAsync();
            var task = await h.SeedBlockedAsync("Need a decision.");
            h.PublishBlockedSeat(task, TimeSpan.FromMinutes(31));

            await h.Notifier.SweepAsync(CancellationToken.None);
            await h.Notifier.SweepAsync(CancellationToken.None);

            var pings = PingsFor(h, task);
            pings.Count.ShouldBe(1);
            pings[0].Text.ShouldNotBeNull();
            pings[0].Text!.ShouldContain("❓");
            pings[0].Text.ShouldContain("Need a decision.");
            pings[0].Text.ShouldNotContain("Idle seat");
        }
        finally
        {
            await h.CleanupAsync();
        }
    }

    private static IReadOnlyList<ChannelReply> PingsFor(Harness h, Guid taskId)
    {
        var shortId = taskId.ToString("N")[..8];
        return h.Messaging.SentReplies.Where(r => r.Text is not null && r.Text.Contains($"task {shortId}")).ToList();
    }

    private sealed class AfterEventsStore(IBlockedTaskNotifierStore inner, Func<Task> afterRead) : IBlockedTaskNotifierStore
    {
        public Task<List<Guid>> ListDigestChannelIdsAsync(CancellationToken ct) => inner.ListDigestChannelIdsAsync(ct);
        public Task<List<AgentTask>> ListBlockedTasksAsync(CancellationToken ct) => inner.ListBlockedTasksAsync(ct);
        public void AddEvent(AgentTaskEvent taskEvent) => inner.AddEvent(taskEvent);

        public async Task<List<AgentTaskEvent>> ListEventsAsync(IReadOnlyCollection<Guid> taskIds, CancellationToken ct)
        {
            var events = await inner.ListEventsAsync(taskIds, ct);
            await afterRead();
            return events;
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly IsolatedTestSchema _schema;
        private readonly DigestSettings _settings;
        private ChatChannelService _channels;

        private Harness(
            IsolatedTestSchema schema,
            AppDbContext db,
            FakeTimeProvider clock,
            IAntiphonMessagingProducer producer,
            FakeAntiphonMessagingClient messaging,
            DigestSettings settings)
        {
            _schema = schema;
            _settings = settings;
            Db = db;
            Clock = clock;
            Messaging = messaging;
            _channels = new ChatChannelService(new Antiphon.Server.Infrastructure.Data.ChatChannelStore(db), clock, producer);
            Attention = new AttentionService(new AttentionStore(Db), new RefusingSessionRunnerClient(), Options.Create(new SupervisionSettings()),
                Options.Create(new DelegationSettings()), Clock, NullLogger<AttentionService>.Instance,
                seats: Seats);
            Notifier = BuildNotifier();
        }

        public static async Task<Harness> CreateAsync(IAntiphonMessagingProducer? producer = null,
            ThrowOnceSaveInterceptor? saveFault = null)
        {
            var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
            var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(TestDbFixture.CreateDbContextOptions(schema.ConnectionString))
                .AddInterceptors(saveFault is null ? [] : [saveFault]).Options);
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 8, 26, 12, 0, 0, TimeSpan.Zero));
            var messaging = producer as FakeAntiphonMessagingClient ?? new FakeAntiphonMessagingClient();
            var settings = new DigestSettings { WakeOnBlocked = true, TimeZone = "Europe/London" };
            return new Harness(schema, db, clock, producer ?? messaging, messaging, settings);
        }

        public AppDbContext Db { get; }
        public FakeTimeProvider Clock { get; }
        public FakeAntiphonMessagingClient Messaging { get; private set; }
        public AttentionService Attention { get; }
        public BlockedTaskNotifier Notifier { get; private set; }
        public SeatOccupancyState Seats { get; } = new();

        public void PublishBlockedSeat(Guid taskId, TimeSpan idleAge)
        {
            var now = Clock.GetUtcNow().UtcDateTime;
            var idleSince = now - idleAge;
            var seat = new SeatObservation(
                "server2", Guid.NewGuid(), "running", 4242, idleSince, true, false, false,
                "Running", taskId, AgentTaskStatus.Blocked, 1, AgentTaskRole.Code,
                null, null, null, SeatClass.IdleBlocked, idleSince, "unknown");
            var host = new HostOccupancyObservation(
                "server2", "runner", "listed", null, 1, 0, 1, 0, 0, 1, 0, 0, null, null, idleSince, [seat]);
            Seats.Publish(new SeatOccupancySnapshot(now, [host]));
        }

        public void ReplaceProducer(FakeAntiphonMessagingClient producer)
        {
            Messaging = producer;
            _channels = new ChatChannelService(new Antiphon.Server.Infrastructure.Data.ChatChannelStore(Db), Clock, producer);
            Notifier = BuildNotifier();
        }

        public async Task<ChatChannel> SeedChannelAsync()
        {
            var now = Clock.GetUtcNow().UtcDateTime;
            var channel = new ChatChannel
            {
                Id = Guid.NewGuid(),
                Provider = "telegram",
                ExternalId = $"-blocked-{Guid.NewGuid():N}",
                Kind = ChatChannelKind.Direct,
                Title = "Family",
                Enabled = true,
                DigestEnabled = true,
                CreatedAt = now,
                UpdatedAt = now,
            };
            Db.ChatChannels.Add(channel);
            await Db.SaveChangesAsync();
            return channel;
        }

        public async Task<Guid> SeedBlockedAsync(string question, AgentTaskRole role = AgentTaskRole.Code)
        {
            var now = Clock.GetUtcNow().UtcDateTime;
            var id = Guid.NewGuid();
            Db.AgentTasks.Add(new AgentTask
            {
                Id = id,
                RootTaskId = id,
                Title = $"blocked-{id:N}"[..20],
                Goal = "needs an answer",
                Kind = AgentTaskKind.Worker,
                Role = role,
                Stage = role == AgentTaskRole.Review ? OrchestrationStage.Review : null,
                ModelLevel = AgentModelLevel.High,
                Workspace = WorkspaceMode.Shared,
                WorkingDirectory = Path.GetTempPath(),
                Status = AgentTaskStatus.Blocked,
                ReplyTo = AgentTaskReplyTo.Session,
                Result = question,
                CreatedAt = now.AddMinutes(-20),
                DispatchedAt = now.AddMinutes(-20),
            });
            Db.AgentTaskEvents.Add(new AgentTaskEvent
            {
                Id = Guid.NewGuid(),
                AgentTaskId = id,
                Type = AgentTaskEventType.Blocked,
                Detail = question,
                At = now.AddMinutes(-5),
            });
            await Db.SaveChangesAsync();
            return id;
        }

        public async Task AddEventAsync(Guid taskId, AgentTaskEventType type, string detail)
        {
            Db.AgentTaskEvents.Add(new AgentTaskEvent
            {
                Id = Guid.NewGuid(),
                AgentTaskId = taskId,
                Type = type,
                Detail = detail,
                At = Clock.GetUtcNow().UtcDateTime,
            });
            await Db.SaveChangesAsync();
        }

        public async Task AnswerAsync(Guid taskId)
        {
            var task = await Db.AgentTasks.SingleAsync(t => t.Id == taskId);
            task.Status = AgentTaskStatus.Working;
            await AddEventAsync(taskId, AgentTaskEventType.Replied, "the human answered");
        }

        public async Task<List<AgentTaskEvent>> NotifiedAsync(Guid taskId)
        {
            await using var db = NewDb();
            return await db.AgentTaskEvents.AsNoTracking()
                .Where(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.HumanNotified)
                .OrderBy(e => e.At)
                .ToListAsync();
        }

        public Task CleanupAsync() => Task.CompletedTask;

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _schema.DisposeAsync();
        }

        public BlockedTaskNotifier BuildNotifier(IBlockedTaskNotifierStore? store = null) =>
            new(store ?? new BlockedTaskNotifierStore(Db), new EfUnitOfWork(Db), Attention, _channels, Options.Create(_settings), Clock,
                NullLogger<BlockedTaskNotifier>.Instance);

        public AppDbContext NewDb() =>
            new(TestDbFixture.CreateDbContextOptions(_schema.ConnectionString));
    }

    private sealed class ThrowingProducer : IAntiphonMessagingProducer
    {
        public int Attempts { get; private set; }

        public Task SendAsync(ChannelReply reply, CancellationToken cancellationToken = default)
        {
            Attempts++;
            throw new InvalidOperationException("broker unavailable");
        }
    }
}
