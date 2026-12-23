using System.Net;
using System.Text;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Files;
using Antiphon.Server.Infrastructure.HostLoad;
using Antiphon.Tests.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Application.TimingWorld;

namespace Antiphon.Tests.Application;

public sealed partial class TaskTimingEndpointTests
{
    private static async Task ExpireLoadAsync(TimingWorld w, Guid taskId, Guid eventId, CancellationToken ct)
    {
        await using var db = w.Db();
        var now = w.Now;
        var settings = Options.Create(new HostLoadHistorySettings { TaskRetentionDays = 1 });
        var clock = new FakeTimeProvider(now.AddDays(2));
        db.AgentTaskLoadWindows.Add(new()
        {
            Id = Guid.NewGuid(), TaskId = taskId, Attempt = 1, StartEventId = eventId,
            StartedAt = now.AddMinutes(-1), EndedAt = now, PhysicalHostKey = "fixture", DetailsJson = "{}",
        });
        await db.SaveChangesAsync(ct);
        var observer = new HostLoadTaskWindowObserver(db, settings, clock);
        await new HostLoadDerivedService(db, observer, settings, clock).RetainOnceAsync(ct);
        (await db.AgentTaskLoadWindows.AnyAsync(r => r.TaskId == taskId, ct)).ShouldBeFalse();
        (await db.AgentTaskEvents.AsNoTracking().SingleAsync(e => e.Id == eventId, ct)).LoadAttempt.ShouldBeNull();
    }

    [Test]
    public Task ReusedAssignment(CancellationToken ct) => TransferAsync(false, ct);

    [Test]
    public Task UnavailableAssignment(CancellationToken ct) => TransferAsync(true, ct);

    private async Task TransferAsync(bool unavailable, CancellationToken ct)
    {
        await using var w = await fixture.WorldAsync();
        var (agent, session) = await AgentTaskPoolTests.SeedWarmAgentAsync(w.Root, AgentModelLevel.Medium, 3, connectionString: w.Connection);
        var (token, hash) = AgentTaskService.NewToken();
        var previous = await AgentTaskPoolTests.SeedSettledTaskOnAsync(agent, session, w.Root, hash, w.Connection);
        var next = await AgentTaskPoolTests.SeedQueuedTaskAsync(w.Root, AgentModelLevel.Medium,
            rootTaskId: previous.RootTaskId, pinnedAgentId: agent, connectionString: w.Connection);
        var (dispatcher, _, provider) = AgentTaskPoolTests.CreateHarness(connectionString: w.Connection);
        await using var services = provider;
        await dispatcher.DispatchQueuedAsync(ct);
        await using var db = w.Db();
        var assigned = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == next.Id, ct);
        assigned.AgentSessionId.ShouldBe(session);
        (assigned.TokenHash == hash).ShouldBeTrue();
        (await db.AgentTasks.SingleAsync(t => t.Id == previous.Id, ct)).TokenHash.ShouldBeNull();
        await using var scope = provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<AgentTaskService>();
        using var op = w.Client(privileged: true);
        if (unavailable)
        {
            var local = new TaskPhaseFixture(w.Root, assigned.Id, session)
            {
                LaunchTask = previous.Id, Token = token, Observe = true,
                Assignment = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)),
            };
            (await local.ExecuteAsync(false, ct)).ShouldBe(0);
            local.Posts.ShouldBeEmpty();
            var file = Directory.GetFiles(Path.Combine(Path.GetDirectoryName(local.Run)!, "timing"),
                "checkpoint-v1.jsonl", SearchOption.AllDirectories).Single();
            var localBytes = await File.ReadAllBytesAsync(file, ct);
            var localText = Encoding.UTF8.GetString(localBytes);
            localText.ShouldContain("test-host");
            localText.ShouldNotContain(previous.Id.ToString());
            file.ShouldNotContain(previous.Id.ToString());
            local.Console.ToString().ShouldContain("unverified");
            var build = (await Antiphon.Checkpoints.BuildObservationReplay.ReadAsync(local.Run, ct)).Events.Single();
            build.BuildPhase!.TaskId.ShouldBeNull();
            return;
        }
        var arm = new TaskPhaseFixture(w.Root, assigned.Id, session)
        {
            LaunchTask = previous.Id, Token = token,
            Assignment = async (message, cancellation) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(await service.ReadCurrentAssignmentAsync(
                    message.Headers.GetValues(AgentTaskEndpoints.TokenHeader).Single(), cancellation)),
            },
            Send = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)),
        };
        (await arm.ExecuteAsync(false, ct)).ShouldBe(0);
        var records = arm.Journal.Read(ct).Events;
        records.ShouldNotBeEmpty("the live process has moved to B");
        records.ShouldAllBe(e => e.TaskId == assigned.Id && e.Attempt == assigned.Attempt && e.AttemptId == session);
        var bytes = arm.Posts.Single();
        var digest = TaskPhase.Digest(bytes);
        await service.RetryAsync(assigned.Id, ct);
        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == assigned.Id, ct)).Attempt.ShouldBe(2);
        var dispatch = await db.AgentTaskEvents.AsNoTracking().SingleAsync(e => e.AgentTaskId == assigned.Id
            && e.Type == AgentTaskEventType.Dispatched && e.LoadAttempt == 1, ct);
        await ExpireLoadAsync(w, assigned.Id, dispatch.Id, ct);
        var directory = Directory.CreateDirectory(Path.Combine(w.Root, "timing", assigned.Id.ToString()));
        File.Move(Path.Combine(Path.GetDirectoryName(arm.Run)!, "timing", assigned.Id.ToString(), Path.GetFileName(arm.Run),
            "checkpoint-v1.jsonl"), Path.Combine(directory.FullName, digest));
        string[] args = ["import", assigned.Id.ToString(), "--digest", digest];
        (await w.Success(op, args)).ShouldContain("stored");
        (await w.Success(op, args)).ShouldContain("replay");
        Events(await w.Get(assigned)).Single(e => e.Phase == "build").Attempt.ShouldBe(1);
    }

    [Test]
    public async Task UnverifiedImport(CancellationToken ct)
    {
        await using var w = await fixture.WorldAsync();
        var task = await w.Seed();
        using var op = w.Client(privileged: true);
        var bytes = Batch(w.Span(task) with { Producer = "standalone", Attempt = null });
        var digest = TaskPhase.Digest(bytes);
        var dir = Directory.CreateDirectory(Path.Combine(w.Root, "timing", task.Id.ToString()));
        await File.WriteAllBytesAsync(Path.Combine(dir.FullName, digest), bytes, ct);
        (await op.PostAsync(PathFor(task) + "/import/" + digest, null, ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await w.Read(task.Id)).ShouldBeNull();
    }

    [Test]
    public async Task SaturationIsLocal(CancellationToken ct)
    {
        await using var w = await fixture.WorldAsync();
        var store = w.Store;
        var unaffected = await w.Seed();
        for (int i = 0; i <= 10000; i++) store.Loss.Record(Guid.NewGuid());
        store.Loss.Evicted.ShouldBe(1L);
        await store.MergeAsync(await store.OwnerAsync(unaffected.Id, ct), new("ok", "server", [w.Span(unaffected)]), ct);
        (await w.Read(unaffected.Id))!.Truncated.ShouldBeFalse("an unrelated task lost no observations");
        var affected = await w.Seed();
        store.Loss.Record(affected.Id);
        store.Loss.Missing(affected.Id).ShouldBeTrue();
        var writer = new TaskTimingStore(w.Options, w.Clock, store.Loss)
        {
            BeforeCommit = _ =>
            {
                store.Loss.Count(affected.Id).ShouldBe(1L);
                store.Loss.Record(affected.Id);
                return Task.CompletedTask;
            },
        };
        var owner = await store.OwnerAsync(affected.Id, ct);
        var batch = new TaskTimingBatch("ok", "server", [w.Span(affected)]);
        await writer.MergeAsync(owner, batch, ct);
        (await w.Read(affected.Id))!.Truncated.ShouldBeTrue();
        (await w.Read(affected.Id))!.DroppedObservations.ShouldBe(1L);
        store.Loss.Count(affected.Id).ShouldBe(1L);
        (await store.MergeAsync(owner, batch, ct)).ShouldBe("replay");
        store.Loss.Missing(affected.Id).ShouldBeFalse();
        (await w.Read(affected.Id))!.DroppedObservations.ShouldBe(2L);
    }

    [Test]
    public async Task StalledLanding(CancellationToken ct)
    {
        await using var h = new LandingProtocolHarness { Clock = new FakeTimeProvider(DateTimeOffset.UtcNow) };
        await h.InitializeAsync();
        await h.AddSourceAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new TaskTimingStore(TestDbFixture.CreateDbContextOptions(h.Schema.ConnectionString), h.Clock)
        {
            AfterRead = (_, _, _, _) => { entered.TrySetResult(); return release.Task; },
        };
        await using var timing = new TaskTimingObserver(store, new TaskTimingEvidence(Options.Create(new DelegationSettings
            { ReportStorageRoot = h.Git.Root }), h.Clock), h.Clock, capacity: 1);
        h.ConfigureServices = s => s.AddSingleton(timing);
        await h.RestartServicesAsync();
        var flushes = new CompletionNoteFlushQueue();
        await using var caller = await ClaudeDialogFixture.CreateBridgeAsync(new()
            { ConnectionString = h.Schema.ConnectionString, AlwaysOn = false });
        await using (var configure = h.CreateContext())
            await configure.AgentTasks.Where(t => t.Id == h.Git.TaskId).ExecuteUpdateAsync(s => s
                .SetProperty(t => t.ParentSessionId, caller.SessionId)
                .SetProperty(t => t.ReplyTo, AgentTaskReplyTo.Session), ct);
        await h.RequestAsync();
        var bus = (MockEventBus)h.Events;
        int before = bus.PublishedEvents.Count;
        var running = h.RunAsync(ct);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            (await running.WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBe(LandRunResult.Complete, "observer blocked land");
            bus.PublishedEvents.Skip(before).ShouldContain(e => e.EventName == "AgentTaskChanged");
            await using var lease = await h.Services.GetRequiredService<IRepositoryMutationLease>().TryAcquireAsync(h.Git.Repository, ct);
            lease.ShouldNotBeNull();
            await using var db = h.CreateContext();
            var note = await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n =>
                n.TaskId == h.Git.TaskId && n.Kind == LandNotificationKind.Outcome, ct);
            await new AgentTaskLandNotificationService(new LandNotificationStore(db), new EfUnitOfWork(db),
                caller.Queue, flushes, caller.Runtime, h.Clock, timing: timing).ReconcileAsync(note.Id, ct);
            await using var wake = flushes.ReadAllAsync(ct).GetAsyncEnumerator(ct);
            (await wake.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct)).ShouldBeTrue();
            wake.Current.ShouldBe(caller.SessionId);
            var task = await db.AgentTasks.SingleAsync(t => t.Id == h.Git.TaskId, ct);
            timing.Finish(task, "sync", timing.Start(), "ok");
            timing.Finish(task, "settlement", timing.Start(), "ok");
            timing.Finish(task, "settlement", timing.Start(), "ok");
            store.Loss.Missing(task.Id).ShouldBeTrue();
        }
        finally { release.TrySetResult(); await running; }
        await timing.FlushAsync(ct);
        var view = JsonSerializer.SerializeToElement(await store.TaskAsync(h.Git.TaskId.ToString(), new(true, null), ct), JsonSerializerOptions.Web);
        view.GetProperty("coverage").GetString().ShouldBe("truncated");
        view.GetProperty("droppedObservations").GetInt64().ShouldBe(2);
        store.Loss.Missing(h.Git.TaskId).ShouldBeFalse();
        Events(view).ShouldContain(e => e.Phase == "sync");
        Events(view).ShouldNotContain(e => e.Phase == "settlement");
    }

    [Test]
    public async Task CleanupRetry(CancellationToken ct)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var h = new LandingProtocolHarness { Clock = clock };
        await h.InitializeAsync();
        var store = new TaskTimingStore(TestDbFixture.CreateDbContextOptions(h.Schema.ConnectionString), clock);
        await using var timing = new TaskTimingObserver(store, new TaskTimingEvidence(Options.Create(new DelegationSettings
            { ReportStorageRoot = h.Git.Root }), clock), clock);
        h.ConfigureServices = s => s.AddSingleton(timing);
        await h.RestartServicesAsync();
        h.Fault.AfterAcknowledged = _ => { clock.Advance(TimeSpan.FromSeconds(1)); return Task.CompletedTask; };
        await h.AddSourceAsync();
        var sentinel = Path.Combine(h.Git.Source, ".antiphon", "report.md");
        Directory.CreateDirectory(Path.GetDirectoryName(sentinel)!);
        await File.WriteAllTextAsync(sentinel, "keep", ct);
        async Task<TaskPhase[]> Read()
        {
            await timing.FlushAsync(ct);
            return Events(JsonSerializer.SerializeToElement(
                await store.TaskAsync(h.Git.TaskId.ToString(), new(true, null), ct), JsonSerializerOptions.Web));
        }
        await h.RunAsync(ct);
        var first = (await h.OperationAsync()).ShouldNotBeNull();
        first.Cleanup.ShouldBe(LandCleanupStatus.Refused);
        var original = (await Read()).Where(e => e.Phase != "land-cleanup").ToArray();
        original.ShouldContain(e => e.OperationId == first.Id && e.Phase == "push-to-confirmation");
        File.Delete(sentinel);
        await h.RepostAsync();
        await h.RunAsync(ct);
        (await h.OperationAsync())!.Cleanup.ShouldBe(LandCleanupStatus.Complete);
        var all = await Read();
        all.Where(e => e.Phase != "land-cleanup").ShouldBe(original);
        all.Count(e => e.Phase == "land-cleanup").ShouldBe(2);
    }

    [Test]
    public async Task CapacityRecovery(CancellationToken ct)
    {
        await using var w = await fixture.WorldAsync();
        var store = new TaskTimingStore(w.Options, w.Clock) { Capacity = 3 };
        var active = await w.Seed();
        var orphan = await w.Seed();
        var terminal = await w.Seed();
        var delayed = await store.OwnerAsync(terminal.Id, ct);
        foreach (var task in new[] { active, orphan, terminal })
            await store.MergeAsync(await store.OwnerAsync(task.Id, ct), new("launch", "server", [w.Span(task)]), ct);
        await using var db = w.Db();
        await db.AgentTasks.Where(t => t.Id == orphan.Id).ExecuteDeleteAsync(ct);
        await db.AgentTasks.Where(t => t.Id == terminal.Id).ExecuteUpdateAsync(s => s
            .SetProperty(t => t.Status, AgentTaskStatus.Canceled).SetProperty(t => t.CompletedAt, w.Now.UtcDateTime), ct);
        await store.MergeAsync(await store.OwnerAsync(terminal.Id, ct), new("cancel", "server", [w.Span(terminal)]), ct);
        await store.MergeAsync(delayed, new("late", "server", [w.Span(terminal)]), ct);
        (await w.Read(terminal.Id))!.CompletedAt.ShouldBe(w.Now.UtcDateTime);
        // A cancellation need not produce a terminal observation. At full capacity
        // the authoritative task must still make its launch summary evictable.
        var canceled = await w.Seed();
        await store.MergeAsync(await store.OwnerAsync(canceled.Id, ct), new("launch", "server", [w.Span(canceled)]), ct);
        (await w.Read(terminal.Id)).ShouldBeNull();
        await db.AgentTasks.Where(t => t.Id == canceled.Id).ExecuteUpdateAsync(s => s
            .SetProperty(t => t.Status, AgentTaskStatus.Canceled).SetProperty(t => t.CompletedAt, w.Now.UtcDateTime), ct);
        (await w.Read(canceled.Id))!.CompletedAt.ShouldBeNull();
        w.Clock.Advance(TimeSpan.FromDays(91));
        var extra = await w.Seed();
        await store.MergeAsync(await store.OwnerAsync(extra.Id, ct), new("new", "server", [w.Span(extra)]), ct);
        (await w.Read(active.Id)).ShouldNotBeNull();
        (await w.Read(orphan.Id)).ShouldBeNull();
        (await w.Read(canceled.Id)).ShouldBeNull();
        var settings = Options.Create(new DelegationSettings { ReportStorageRoot = w.Root });
        var fileClock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await new TaskTimingEvidence(settings, fileClock).WriteAsync(orphan.Id, Guid.NewGuid(), [1], ct);
        var oldFile = Directory.GetFiles(Path.Combine(w.Root, "timing", orphan.Id.ToString())).Single();
        File.SetLastWriteTimeUtc(oldFile, fileClock.GetUtcNow().UtcDateTime.AddDays(-15));
        await new TaskTimingEvidence(settings, fileClock).WriteAsync(active.Id, Guid.NewGuid(), [2], ct);
        Directory.Exists(Path.Combine(w.Root, "timing", orphan.Id.ToString())).ShouldBeFalse();
        foreach (var id in new[] { terminal.Id, extra.Id, orphan.Id })
            await new TaskTimingEvidence(settings, fileClock) { ShardLimit = 2 }.WriteAsync(id, Guid.NewGuid(), [1], ct);
        Directory.GetDirectories(Path.Combine(w.Root, "timing")).Length.ShouldBe(2);
    }

    [Test]
    public async Task PartialTop()
    {
        await using var w = await fixture.WorldAsync();
        var task = await w.Seed();
        using var client = w.Client(task);
        var records = TaskTimingInput.Parse(Batch(w.Span(task)), default);
        records[^1] = records[^1] with { Outcome = "truncated" };
        var input = Encoding.UTF8.GetBytes(string.Concat(records.Select(e => JsonSerializer.Serialize(e, TaskPhase.Json) + "\n")));
        (await Post(client, task, input)).Code.ShouldBe(HttpStatusCode.OK);
        (await w.Get(task)).GetProperty("coverage").GetString().ShouldBe("truncated");
        var top = JsonSerializer.Deserialize<JsonElement>(await w.Success(client, "top", "--phases", "--since", "2d", "--json"));
        top.GetProperty("coverage").GetString().ShouldBe("truncated");
    }
}
