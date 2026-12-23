using System.Net;
using Antiphon.SessionRunner.Tests;
using Antiphon.Tests.TestHelpers;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Files;
using Antiphon.Tests.Checkpoints;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Application.TimingWorld;

namespace Antiphon.Tests.Application;

[Category("Integration"), NotInParallel("TimingApi")]
[ClassDataSource<TimingApiFixture>(Shared = SharedType.PerTestSession)]
public sealed partial class TaskTimingEndpointTests(TimingApiFixture fixture)
{
    private static TaskPhase[] Events(JsonElement view) =>
        view.GetProperty("events").Deserialize<TaskPhase[]>(TaskPhase.Json)!;

    [Test]
    public async Task PublishedReachesReader()
    {
        await using var w = await fixture.WorldAsync();
        var task = await w.Seed();
        using var wire = w.Transport();
        var expected = new List<TaskPhase>();
        var ct = TestContext.Current!.Execution.CancellationToken;
        foreach (var grouped in new[] { true, false })
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var repo = Directory.CreateTempSubdirectory("timing-publish-");
            var arm = new TaskPhaseFixture(repo.FullName, task.Id, task.AgentSessionId!.Value)
            {
                Observe = !grouped, Token = Token(task),
                Send = async (request, token) =>
                {
                    if (grouped) await release.Task.WaitAsync(token);
                    return await wire.SendAsync(request, token);
                },
            };
            var execution = arm.ExecuteAsync(grouped, ct);
            try
            {
                if (await Task.WhenAny(arm.Entered.Task, execution) == execution && !arm.Entered.Task.IsCompleted)
                    throw new InvalidOperationException(arm.Console.ToString());
                if (grouped) (await w.Read(task.Id)).ShouldBeNull();
            }
            finally { release.TrySetResult(); await execution; }
            (await execution).ShouldBe(0);
            var bytes = arm.Posts.Single();
            var build = TaskTimingInput.Parse(bytes, ct).Single(p => p.Phase == "build");
            build.DurationSeconds.ShouldBe(5);
            build.SourceSha.ShouldNotBeNull();
            expected.Add(build);
            repo.Delete(true);
        }
        using var client = w.Client(task);
        var cli = await w.Success(client, "task", task.Id.ToString(), "--json");
        foreach (var view in new[] { await w.Get(task), JsonSerializer.Deserialize<JsonElement>(cli) })
        {
            var builds = Events(view).Where(e => e.Phase == "build").ToArray();
            builds.Select(e => e.RunId).Distinct().Count().ShouldBe(2);
            builds.ShouldBe(expected.Select(e => e with { Attempt = 1 }));
            view.GetProperty("phases").GetProperty("build").GetDouble().ShouldBe(10);
        }
    }

    [Test]
    public async Task BoundWritersOnly()
    {
        await using var w = await fixture.WorldAsync();
        var a = await w.Seed();
        var b = await w.Seed();
        using var valid = w.Client(a);
        using var missing = w.Client();
        using var session = w.Client();
        var sessionToken = Guid.NewGuid().ToString("N");
        await using var db = w.Db();
        db.AgentSessions.Add(new AgentSession
        {
            Id = a.AgentSessionId!.Value, DefinitionName = "fixture", Status = SessionStatus.Running,
            Cwd = w.Root, CreatedAt = a.CreatedAt, StartedAt = a.CreatedAt, LastSeenAt = a.CreatedAt,
            DelegationTokenHash = AgentTaskTokens.Hash(sessionToken),
        });
        await db.SaveChangesAsync();
        session.DefaultRequestHeaders.Add(AgentTaskEndpoints.TokenHeader, sessionToken);
        using var op = w.Client(privileged: true);
        var phase = w.Span(a);
        var bytes = Batch(phase);
        async Task Denied(HttpClient sender, AgentTask task, byte[] payload, string? digest = null)
        {
            var result = await Post(sender, task, payload, digest);
            ((int)result.Code).ShouldBeOneOf(403, 422);
            result.Body.ShouldNotContain("canary");
            (await w.Read(task.Id)).ShouldBeNull();
        }
        await Denied(missing, a, bytes);
        await Denied(session, a, bytes);
        await Denied(op, a, bytes);
        await Denied(valid, b, Batch(w.Span(b)));
        await Denied(valid, a, Batch(phase with { TaskId = b.Id }));
        await Denied(valid, a, Batch(phase with { AttemptId = b.AgentSessionId }));
        await Denied(valid, a, Batch(phase with { Attempt = 2 }));
        await Denied(valid, a, Batch(phase with { Producer = "server" }));
        await Denied(valid, a, Batch(phase with { Phase = "canary" }));
        await Denied(valid, a, Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("{", "{\"canary\":1,")));
        await Denied(valid, a, bytes, new string('0', 64));
        await db.AgentTasks.Where(t => t.Id == a.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.TokenHash, (string?)null));
        await Denied(valid, a, bytes);
        await db.AgentTasks.Where(t => t.Id == a.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.TokenHash, a.TokenHash)
            .SetProperty(t => t.Attempt, 2));
        await Denied(valid, a, bytes);
        (await Post(valid, a, Batch(phase with { Attempt = 2 }))).Code.ShouldBe(HttpStatusCode.OK);
        (await w.Read(a.Id))!.Payload.ShouldNotContain("canary");
        (await w.Get(a)).GetRawText().ShouldNotContain("canary");
        using var own = w.Client(b);
        (await Post(own, b, Batch(w.Span(b)))).Code.ShouldBe(HttpStatusCode.OK);
    }

    [Test]
    public async Task ReplaysAndMerges()
    {
        await using var w = await fixture.WorldAsync();
        var task = await w.Seed();
        using var client = w.Client(task);
        var phase = w.Span(task);
        var bytes = Batch(phase);
        _ = await Post(client, task, bytes); // acknowledgement lost
        var before = await w.Read(task.Id);
        var replay = await Post(client, task, bytes);
        replay.Code.ShouldBe(HttpStatusCode.OK);
        replay.Body.ShouldContain("replay");
        (await Post(client, task, Batch(phase with { DurationSeconds = 7 }))).Code.ShouldBe(HttpStatusCode.Conflict);
        (await w.Read(task.Id))!.Payload.ShouldBe(before!.Payload);
        await using var db = w.Db();
        var session = Guid.NewGuid();
        await db.AgentTasks.Where(t => t.Id == task.Id).ExecuteUpdateAsync(s =>
            s.SetProperty(t => t.Attempt, 2).SetProperty(t => t.AgentSessionId, session));
        db.AgentTaskEvents.Add(new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = task.Id,
            Type = AgentTaskEventType.Dispatched, LoadAttempt = 1, LoadSessionId = task.AgentSessionId, At = w.Now.UtcDateTime });
        await db.SaveChangesAsync();
        (await Post(client, task, bytes)).Body.ShouldContain("replay");
        (await Post(client, task, Batch(w.Span(task)))).Code.ShouldBe(HttpStatusCode.Forbidden);
        (await w.Read(task.Id))!.Payload.ShouldBe(before.Payload);
        var retry = phase with { Attempt = 2, AttemptId = session, DurationSeconds = 7 };
        (await Post(client, task, Batch(retry))).Code.ShouldBe(HttpStatusCode.OK);
        Events(await w.Get(task)).Where(e => e.Phase == "build").Select(e => e.DurationSeconds).ShouldBe(new double?[] { 5, 7 });
    }

    [Test]
    public async Task MergeContention()
    {
        await using var w = await fixture.WorldAsync();
        var task = await w.Seed();
        var owner = await w.Store.OwnerAsync(task.Id, default);
        var initial = w.Span(task, "queue") with { Producer = "server", RunId = null };
        await w.Store.MergeAsync(owner, new("original", "server", [initial]), default);
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var revisions = new List<int>();
        var second = new TaskTimingStore(w.Options, w.Clock) { AfterRead = async (_, n, revision, ct) =>
        {
            revisions.Add(revision);
            if (n == 1) { seen.SetResult(); await barrier.Task.WaitAsync(ct); }
        }};
        var input = Batch(w.Span(task));
        var pending = TaskTimingInput.AcceptAsync(second, owner, input, TaskPhase.Digest(input), false, default);
        try
        {
            if (await Task.WhenAny(pending, seen.Task).WaitAsync(TestContext.Current!.Execution.CancellationToken) == pending) await pending;
            var first = new TaskTimingStore(w.Options, w.Clock) { AfterRead = (_, _, revision, _) =>
            {
                revision.ShouldBe(1);
                return Task.CompletedTask;
            }};
            await first.MergeAsync(owner, new("committed", "server", [initial with { EventId = Guid.NewGuid(), Phase = "sync" }]), default);
        }
        finally { barrier.TrySetResult(); await pending; }
        revisions.ShouldBe(new[] { 1, 2 });
        var events = Events(await w.Get(task));
        events.Select(e => e.Producer).Distinct().Count().ShouldBe(2);
        events.ShouldContain(e => e.Phase == "sync");
        var before = await w.Read(task.Id);
        var attempts = 0;
        var stuck = new TaskTimingStore(w.Options, w.Clock) { AfterRead = (_, _, _, _) =>
        {
            attempts++;
            throw new DbUpdateConcurrencyException();
        }};
        var replacement = new TaskTimingBatch("new", "server", [initial with { EventId = Guid.NewGuid() }]);
        await Should.ThrowAsync<ConflictException>(() => stuck.MergeAsync(owner, replacement, default));
        attempts.ShouldBe(3);
        (await w.Get(task)).GetProperty("coverage").GetString().ShouldBe("truncated");
        var interrupted = new TaskTimingStore(w.Options, w.Clock) { BeforeCommit = _ => throw new IOException() };
        await using (var reset = w.Db())
            await reset.TaskTimingSummaries.Where(s => s.TaskId == task.Id).ExecuteUpdateAsync(set => set.SetProperty(s => s.Truncated, false));
        await Should.ThrowAsync<IOException>(() => interrupted.MergeAsync(owner, replacement, default));
        (await w.Get(task)).GetProperty("coverage").GetString().ShouldBe("truncated");
        (await w.Read(task.Id))!.Payload.ShouldBe(before!.Payload);
        var evidence = new TaskTimingEvidence(Options.Create(new DelegationSettings { ReportStorageRoot = w.Root }), w.Clock);
        await using var observer = new TaskTimingObserver(interrupted, evidence, w.Clock);
        observer.Finish(task, "settlement", observer.Start(), "ok");
        await observer.FlushAsync(TestContext.Current!.Execution.CancellationToken);
        (await w.Read(task.Id))!.DroppedObservations.ShouldBe(3L, "contention, failed insert and failed observation");
        var shard = Directory.EnumerateFiles(Path.Combine(w.Root, "timing", task.Id.ToString())).Single();
        (await File.ReadAllTextAsync(shard)).ShouldContain("settlement");
        Events(await w.Get(task)).ShouldNotContain(e => e.Phase == "settlement");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task ImportVerified(CancellationToken ct)
    {
        using var scratch = C0824SlotScratch.Create();
        var log = new RecordingLogger<Antiphon.SessionRunner.RunnerWorkspaceSlotPool>();
        var service = scratch.Service();
        var pool = service.SlotPool = new Antiphon.SessionRunner.RunnerWorkspaceSlotPool(service,
            C0824SlotScratch.Settings(), 2, scratch.Clock, scratch.FileSystem, scratch.Processes, scratch.Disk, logger: log);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        await using var w = await fixture.WorldAsync();
        var task = await w.Seed(id: C0824SlotScratch.TaskA);
        using var op = w.Client(privileged: true);
        using var client = w.Client(task);
        var retained = Path.Combine(pool.RetainedRoot, task.Id.ToString("N"), lease.Generation.ToString());
        var dir = Directory.CreateDirectory(Path.Combine(w.Root, "timing", task.Id.ToString())).FullName;
        var arm = new TaskPhaseFixture(lease.Path, task.Id, task.AgentSessionId!.Value)
        {
            Send = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)),
        };
        (await arm.ExecuteAsync(true, TestContext.Current!.Execution.CancellationToken)).ShouldBe(0);
        var digest = TaskPhase.Digest(arm.Posts.Single());
        arm.Console.ToString().ShouldContain("local-only");
        var stage = new TaskPhaseFixture(lease.Path, task.Id, task.AgentSessionId.Value)
            { Fault = Antiphon.Checkpoints.TimingFault.AfterSpoolBeforeAppend };
        (await stage.ExecuteAsync(false, ct)).ShouldBe(0);
        var owned = Path.Combine(Path.GetDirectoryName(arm.Run)!, "timing", task.Id.ToString());
        // Only an operator can set a shard aside before reset. The runner retains reports only.
        var report = await File.ReadAllBytesAsync(Path.Combine(arm.Run, "report.json"), ct);
        var relative = Path.GetRelativePath(lease.Path, arm.Run);
        File.Copy(Path.Combine(owned, Path.GetFileName(arm.Run), "checkpoint-v1.jsonl"), PathOf(digest));
        var pending = Path.Combine(owned, Path.GetFileName(stage.Run), "checkpoint-v1.pending");
        var partialDigest = TaskPhase.Digest(await File.ReadAllBytesAsync(pending, ct));
        File.Copy(pending, PathOf(partialDigest) + ".pending");
        var acknowledged = new TaskPhaseFixture(lease.Path, task.Id, task.AgentSessionId.Value) { RowName = "CP-3" };
        (await acknowledged.ExecuteAsync(false, ct)).ShouldBe(0);
        acknowledged.Posts.ShouldHaveSingleItem();
        var interruptedId = stage.Journal.Read(ct).Events.Single(e => e.Phase == "build").EventId;
        File.Delete(Path.Combine(lease.Path, "sample", "sample.csproj"));
        (await C0824SlotScratch.Release(pool, lease, task.Id)).Outcome.ShouldBe("released");
        Directory.Exists(arm.Run).ShouldBeFalse();
        Console.WriteLine("Slot Git starts=" + scratch.GitStarts + " calls including in-process reads=" + scratch.Argv.Count);
        string PathOf(string hash) => Path.Combine(dir, hash);
        string Route(string hash) => PathFor(task) + "/import/" + hash;
        File.ReadAllBytes(Path.Combine(retained, relative, "report.json")).ShouldBe(report);
        Directory.Exists(Path.Combine(retained, "timing")).ShouldBeFalse("slot retirement must not copy journals");
        log.Entries.ShouldContain(e => e.Message.Contains("coverage=partial") && e.Message.Contains("localLoss=2"));
        Directory.GetFiles(dir).Length.ShouldBe(2);
        var bytes = await File.ReadAllBytesAsync(PathOf(digest), ct);
        TaskPhase.Digest(bytes).ShouldBe(digest);
        (await client.PostAsync(Route(digest), null)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        async Task Reject(byte[] bad, string? hash = null)
        {
            hash ??= TaskPhase.Digest(bad);
            await File.WriteAllBytesAsync(PathOf(hash), bad);
            (await op.PostAsync(Route(hash), null)).StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
            (await w.Read(task.Id)).ShouldBeNull();
        }
        await Reject(bytes, new string('1', 64));
        await Reject(Batch(w.Span(task) with { TaskId = Guid.NewGuid() }), "unpinned");
        await Reject(bytes[..^1]);
        await Reject(Batch(w.Span(task), 128));
        var over = new byte[65537];
        bytes.CopyTo(over, 0);
        Array.Fill(over, (byte)' ', bytes.Length - 1, over.Length - bytes.Length);
        over[^1] = 10;
        await Reject(over);
        var wrong = Batch(w.Span(task) with { TaskId = Guid.NewGuid() });
        var hash = TaskPhase.Digest(wrong);
        await File.WriteAllBytesAsync(PathOf(hash), wrong);
        (await op.PostAsync(Route(hash), null)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var untrusted = Batch(w.Span(task));
        var sibling = Path.Combine(w.Root, "sibling");
        await File.WriteAllBytesAsync(sibling, untrusted);
        var link = TaskPhase.Digest(untrusted);
        File.CreateSymbolicLink(PathOf(link), sibling);
        (await op.PostAsync(Route(link), null)).StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        var directory = new string('a', 64);
        Directory.CreateDirectory(PathOf(directory));
        (await op.PostAsync(Route(directory), null)).StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        int read = 0;
        w.ImportRecordRead = n =>
        {
            read = n;
            if (n == 1) w.Clock.Advance(TimeSpan.FromSeconds(2.5));
        };
        await Should.ThrowAsync<OperationCanceledException>(() => op.PostAsync(Route(digest), null, ct));
        read.ShouldBe(1, "deadline before next record");
        w.ImportRecordRead = null;
        (await w.Read(task.Id)).ShouldBeNull();
        var args = new[] { "import", task.Id.ToString(), "--digest", digest };
        (await w.Success(op, args)).ShouldContain("stored");
        (await w.Success(op, args)).ShouldContain("replay");
        (await w.Success(op, args)).ShouldContain("replay");
        (await w.Success(op, "import", task.Id.ToString(), "--digest", partialDigest)).ShouldContain("stored");
        var recovered = await w.Get(task);
        recovered.GetProperty("coverage").GetString().ShouldBe("partial");
        Events(recovered).Single(e => e.EventId == interruptedId).DurationSeconds.ShouldBe(5);
        var legacy = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 2, runId = "20251128-000000-1234",
            rows = Array.Empty<int>(), startedAt = w.Now.AddSeconds(-9), endedAt = w.Now, wallSeconds = 9 });
        var legacyDigest = TaskPhase.Digest(legacy);
        await File.WriteAllBytesAsync(PathOf(legacyDigest), legacy);
        (await op.PostAsync(Route(legacyDigest), null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var view = await w.Get(task);
        var provenance = view.GetProperty("provenance").EnumerateArray().ToArray();
        provenance.Count(p => p.GetProperty("origin").GetString() == "import").ShouldBe(1);
        provenance.Count(p => p.GetProperty("origin").GetString() == "pending").ShouldBe(1);
        var old = Events(view).Single(e => e.Producer == "legacy");
        old.AttemptId.ShouldBeNull();
        old.Attempt.ShouldBeNull();
        old.DurationSeconds.ShouldBe(9);
    }

    [Test]
    public async Task ScopedReads()
    {
        await using var w = await fixture.WorldAsync();
        var task = await w.Seed(Guid.NewGuid());
        var other = await w.Seed(Guid.NewGuid());
        using var client = w.Client(task);
        using var foreign = w.Client(other);
        (await Post(client, task, Batch(w.Span(task)))).Code.ShouldBe(HttpStatusCode.OK);
        (await Post(foreign, other, Batch(w.Span(other, "cleanup", 560)))).Code.ShouldBe(HttpStatusCode.OK);
        var visible = JsonSerializer.Deserialize<JsonElement>(await client.GetStringAsync(PathFor(task)));
        visible.GetProperty("taskId").GetGuid().ShouldBe(task.Id);
        visible.GetProperty("ageSeconds").GetDouble().ShouldBe(30);
        visible.GetProperty("endedAt").ValueKind.ShouldBe(JsonValueKind.Null);
        (await client.GetAsync(PathFor(other))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var query = "/api/timing/phases?since=" + w.Now.AddDays(-1).UtcDateTime.ToString("O") + "&limit=1";
        var top = JsonSerializer.Deserialize<JsonElement>(await client.GetStringAsync(query));
        top.GetProperty("count").GetInt32().ShouldBe(1);
        top.GetProperty("next").ValueKind.ShouldBe(JsonValueKind.Null);
        top.GetProperty("items")[0].GetProperty("phase").GetString().ShouldBe("build");
        top.GetRawText().ShouldNotContain(other.Id.ToString());
        (await client.GetAsync(query + "&project=" + other.ProjectId)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Test]
    public async Task SummaryLimits()
    {
        await using var w = await fixture.WorldAsync();
        var active = await w.Seed();
        var old = await w.Seed(complete: true);
        using var client = w.Client(active);
        var one = Batch(w.Span(active), 95);
        var two = Batch(w.Span(active) with { Producer = "standalone" }, 95);
        one.Length.ShouldBeLessThan(65536);
        two.Length.ShouldBeLessThan(65536);
        (one.Length + two.Length).ShouldBeGreaterThan(65536);
        (await Post(client, active, one)).Body.ShouldContain("stored");
        var before = await w.Read(active.Id);
        var overflow = await Post(client, active, two);
        overflow.Body.ShouldContain("truncated");
        overflow.Code.ShouldBe(HttpStatusCode.Conflict);
        var image = await w.Read(active.Id);
        image!.Payload.ShouldBe(before!.Payload);
        Encoding.UTF8.GetByteCount(image.Payload).ShouldBeLessThanOrEqualTo(65536);
        (await w.Success(client, "task", active.Id.ToString())).ShouldContain("Coverage truncated");
        using var previous = w.Client(old);
        (await Post(previous, old, Batch(w.Span(old)))).Code.ShouldBe(HttpStatusCode.OK);
        w.Clock.Advance(TimeSpan.FromDays(90.5));
        var extra = await w.Seed();
        using var add = w.Client(extra);
        (await Post(add, extra, Batch(w.Span(extra)))).Code.ShouldBe(HttpStatusCode.OK);
        (await w.Read(old.Id)).ShouldBeNull();
        (await w.Read(active.Id)).ShouldNotBeNull();
        w.Store.Capacity.ShouldBe(10000);
        var capped = new TaskTimingStore(w.Options, w.Clock) { Capacity = 2 };
        var third = await w.Seed();
        var owner = await w.Store.OwnerAsync(third.Id, default);
        var batch = Batch(w.Span(third));
        await Should.ThrowAsync<ServiceUnavailableException>(() =>
            TaskTimingInput.AcceptAsync(capped, owner, batch, TaskPhase.Digest(batch), false, default));
        await using var db = w.Db();
        (await db.TaskTimingSummaries.CountAsync()).ShouldBe(2);
        (await w.Read(active.Id))!.Payload.ShouldBe(before.Payload);
    }
}
