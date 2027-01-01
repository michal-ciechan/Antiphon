using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Application.AttentionServiceFixture;

namespace Antiphon.Tests.Application;

/// <summary>The attention feed's reads run side by side, and the feed is the same as when they run in turn.</summary>
[Category("Integration")]
public sealed class AttentionFeedReadsTests
{
    private static readonly DateTime Now = new(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    [Test]
    public async Task Reads_run_side_by_side_each_on_a_service_of_its_own()
    {
        await using var services = Services();
        var own = Unconnected();
        await using var reads = new AttentionFeedReads(own, services.GetRequiredService<IServiceScopeFactory>(), default);
        var readers = new HashSet<AttentionService>();
        var allIn = new TaskCompletionSource();

        for (var i = 0; i < AttentionFeedReads.Readers; i++)
            _ = reads.Read($"read {i}", async (service, ct) =>
            {
                lock (readers)
                {
                    readers.Add(service);
                    if (readers.Count == AttentionFeedReads.Readers) allIn.SetResult();
                }
                await allIn.Task.WaitAsync(Limit, ct);
                return 0;
            });
        // One more read than there are readers waits for a free one, and gets no service of its own.
        var late = reads.Read("late", (service, _) => Task.FromResult(service));

        await reads.AllAsync();

        readers.Count.ShouldBe(AttentionFeedReads.Readers);
        readers.ShouldContain(own);
        readers.ShouldContain(await late);
        reads.Timings.Count.ShouldBe(AttentionFeedReads.Readers + 1);
    }

    [Test]
    public async Task Without_a_scope_factory_the_reads_run_one_after_another_on_the_own_service()
    {
        var own = Unconnected();
        await using var reads = new AttentionFeedReads(own, null, default);
        var (running, most) = (0, 0);

        for (var i = 0; i < 4; i++)
            _ = reads.Read($"read {i}", async (service, ct) =>
            {
                service.ShouldBeSameAs(own);
                most = Math.Max(most, Interlocked.Increment(ref running));
                await Task.Delay(5, ct);
                return Interlocked.Decrement(ref running);
            });
        await reads.AllAsync();

        most.ShouldBe(1);
    }

    [Test]
    public async Task A_read_starts_after_the_reads_it_names()
    {
        await using var services = Services();
        await using var reads = new AttentionFeedReads(Unconnected(), services.GetRequiredService<IServiceScopeFactory>(), default);
        var gate = new TaskCompletionSource<int>();
        var first = reads.Read("first", (_, _) => gate.Task);
        var firstWasDone = reads.Read("second", (_, _) => Task.FromResult(first.IsCompleted), first);

        gate.SetResult(41);
        await reads.AllAsync();

        (await firstWasDone).ShouldBeTrue();
    }

    [Test]
    public async Task The_first_failure_is_thrown_and_stops_the_other_reads()
    {
        await using var services = Services();
        await using var reads = new AttentionFeedReads(Unconnected(), services.GetRequiredService<IServiceScopeFactory>(), default);
        var endless = reads.Read("endless", async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return 0; });
        // A read that is stopped can fail in its own way. It started first, and is still not the cause.
        _ = reads.Read<int>("stopped", async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw new InvalidOperationException("connection closed");
        });
        var failed = reads.Read<int>("failed", async (_, _) => { await Task.Yield(); throw new InvalidOperationException("broken read"); });
        var dependent = reads.Read("dependent", (_, _) => Task.FromResult(0), failed);

        (await Should.ThrowAsync<InvalidOperationException>(() => reads.AllAsync().WaitAsync(Limit))).Message.ShouldBe("broken read");

        endless.IsCanceled.ShouldBeTrue();
        dependent.IsCompletedSuccessfully.ShouldBeFalse();
    }

    [Test]
    public async Task Disposing_waits_for_running_reads_before_it_gives_their_services_back()
    {
        await using var services = Services();
        var reads = new AttentionFeedReads(Unconnected(), services.GetRequiredService<IServiceScopeFactory>(), default);
        var finished = false;
        _ = reads.Read("running", async (_, ct) =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { await Task.Delay(30, CancellationToken.None); finished = true; }
            return 0;
        });

        await reads.DisposeAsync().AsTask().WaitAsync(Limit);

        finished.ShouldBeTrue();
    }

    [Test]
    public async Task The_feed_is_the_same_side_by_side_as_in_turn()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        foreach (var (status, role) in new[]
        {
            (AgentTaskStatus.Blocked, AgentTaskRole.Code), (AgentTaskStatus.Blocked, AgentTaskRole.Review),
            (AgentTaskStatus.Failed, AgentTaskRole.Code), (AgentTaskStatus.Failed, AgentTaskRole.Merge),
            (AgentTaskStatus.Dispatched, AgentTaskRole.Code), (AgentTaskStatus.Succeeded, AgentTaskRole.Code),
        })
        {
            var session = db.AgentSessions.Add(new AgentSession
            {
                Id = Guid.NewGuid(), Status = SessionStatus.Running, CreatedAt = Now.AddHours(-4), StartedAt = Now.AddHours(-4),
            }).Entity;
            var id = Guid.NewGuid();
            var open = status == AgentTaskStatus.Dispatched;
            db.AgentTasks.Add(new AgentTask
            {
                Id = id, RootTaskId = id, Title = $"{status} {role}", Status = status, Role = role, AgentSessionId = session.Id,
                CreatedAt = Now.AddHours(-3), DispatchedAt = open ? Now.AddMinutes(-8) : Now.AddHours(-3),
                CompletedAt = open ? null : Now.AddHours(-1),
            });
            db.AgentIncidents.Add(new AgentIncident
            {
                Id = Guid.NewGuid(), SessionId = session.Id, Severity = AlertSeverity.Critical, Message = $"incident of {status} {role}",
                Kind = open ? AgentIncidentKind.DelegateReportUncorrelated : AgentIncidentKind.HerdrSupervisionHeld,
                CreatedAt = Now.AddMinutes(open ? -2 : -30),
            });
            if (open)
                db.TranscriptEntries.Add(new TranscriptEntry
                {
                    Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = 1, Kind = TranscriptKinds.UserPrompt,
                    Text = "the brief", Timestamp = Now.AddMinutes(-7), CreatedAt = Now.AddMinutes(-7),
                });
        }
        await db.SaveChangesAsync();
        await using var services = Services(schema.ConnectionString);

        await using var scope = services.CreateAsyncScope();
        var sideBySide = await scope.ServiceProvider.GetRequiredService<AttentionService>().GetAsync(default);
        var inTurn = await Connected(schema.ConnectionString, null).GetAsync(default);

        inTurn.Items.Select(i => i.Kind).Distinct().Count().ShouldBeGreaterThan(2);
        // The open task's row carries its incident as evidence, so the incident has no row of its own.
        inTurn.Items.ShouldContain(i => i.Kind == AttentionKind.UncorrelatedReport);
        sideBySide.Items.Count(i => i.Kind == AttentionKind.RecentCriticalIncident && i.Evidence!.Contains("Dispatched")).ShouldBe(0);
        JsonSerializer.Serialize(sideBySide).ShouldBe(JsonSerializer.Serialize(inTurn));
    }

    [Test]
    public async Task The_feed_reads_on_four_contexts_at_once_and_opens_no_more()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var hold = new HeldReads();
        await using var services = Services(schema.ConnectionString, hold);
        await using var scope = services.CreateAsyncScope();

        // The first reads go on only when four of them, each on its own context, wait in the database at the same time.
        var feed = scope.ServiceProvider.GetRequiredService<AttentionService>().GetAsync(default);
        (await hold.FourAtOnce.Task.WaitAsync(Limit)).Distinct().Count().ShouldBe(4);
        hold.Release.SetResult();
        await feed.WaitAsync(Limit);

        hold.Contexts.Count.ShouldBe(4);
        hold.Contexts.Where(IsDisposed).Count().ShouldBe(3, "all but the request's own, which its scope disposes");
        IsDisposed(scope.ServiceProvider.GetRequiredService<AppDbContext>()).ShouldBeFalse();
    }

    [Test]
    public async Task A_cancelled_feed_disposes_its_contexts_after_their_reads_have_ended()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var hold = new HeldReads();
        await using var services = Services(schema.ConnectionString, hold);
        await using var scope = services.CreateAsyncScope();
        using var cancel = new CancellationTokenSource();

        var feed = scope.ServiceProvider.GetRequiredService<AttentionService>().GetAsync(cancel.Token);
        await hold.FourAtOnce.Task.WaitAsync(Limit);
        await cancel.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => feed.WaitAsync(Limit));

        hold.DisposedWhenReadEnded.Count.ShouldBe(4);
        hold.DisposedWhenReadEnded.ShouldAllBe(disposed => !disposed);
        hold.Contexts.Where(IsDisposed).Count().ShouldBe(3, "all but the request's own, which its scope disposes");
    }

    [Test]
    [Arguments(false)]
    // In turn, a runner that is not told to wait is always asked before the open tasks' sessions are read.
    [Arguments(true)]
    public async Task A_session_that_ends_after_the_runner_answered_is_not_also_reported_as_dead(bool inTurn)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var (session, task) = (Guid.NewGuid(), Guid.NewGuid());
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        db.AgentSessions.Add(new AgentSession
        {
            Id = session, Status = SessionStatus.Running, CreatedAt = Now.AddHours(-1), StartedAt = Now.AddHours(-1),
        });
        db.AgentTasks.Add(new AgentTask
        {
            Id = task, RootTaskId = task, Title = "working", Status = AgentTaskStatus.Working, Role = AgentTaskRole.Code,
            AgentSessionId = session, CreatedAt = Now.AddHours(-1), DispatchedAt = Now.AddHours(-1),
        });
        await db.SaveChangesAsync();
        var asked = 0;
        var runner = new FakeRunnerClient
        {
            Sessions = [new SessionRunnerSessionDto(session, 100, Now.AddHours(-1), "Running", null, default, 0, HostPid: 99)],
            Listed = async () =>
            {
                asked++;
                await db.AgentSessions.Where(s => s.Id == session).ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, SessionStatus.Stopped).SetProperty(x => x.EndedAt, Now));
            },
        };
        await using var services = Services(schema.ConnectionString, runner: runner);

        var feed = await Connected(new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)),
            inTurn ? null : services.GetRequiredService<IServiceScopeFactory>(), runner).GetAsync(default);

        asked.ShouldBe(1);
        feed.Items.ShouldNotContain(i => i.Kind == AttentionKind.DeadSession);
        // The session did end between the runner's answer and the next look at the database, and the feed says only that.
        feed.Items.Single(i => i.Kind == AttentionKind.SessionDisagreement).Evidence!.ShouldNotContain("DeadSession");
    }

    private static bool IsDisposed(AppDbContext db)
    {
        try { _ = db.Model; return false; }
        catch (ObjectDisposedException) { return true; }
    }

    /// <summary>Holds every query until the test releases them, and sees the contexts they run on.</summary>
    private sealed class HeldReads : DbCommandInterceptor
    {
        private readonly List<AppDbContext> _waiting = [];
        internal ConcurrentBag<AppDbContext> Contexts { get; } = [];
        internal ConcurrentBag<bool> DisposedWhenReadEnded { get; } = [];
        internal TaskCompletionSource<AppDbContext[]> FourAtOnce { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData data, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (Release.Task.IsCompleted) return result;
            var db = (AppDbContext)data.Context!;
            lock (_waiting)
            {
                _waiting.Add(db);
                if (_waiting.Count == 4) FourAtOnce.TrySetResult([.. _waiting]);
            }
            try
            {
                await Release.Task.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                // A read takes a moment to end, and its context has to live until then.
                await Task.Delay(30, CancellationToken.None);
                DisposedWhenReadEnded.Add(IsDisposed(db));
                throw;
            }
            return result;
        }
    }

    private static AttentionService Unconnected() => Connected("Host=unused", null);

    private static AttentionService Connected(string connection, IServiceScopeFactory? scopes) =>
        Connected(new AppDbContext(TestDbFixture.CreateDbContextOptions(connection)), scopes);

    private static AttentionService Connected(AppDbContext db, IServiceScopeFactory? scopes, FakeRunnerClient? runner = null) =>
        BuildService(runner ?? new FakeRunnerClient(), timeProvider: new FakeTimeProvider(Now), scopes: scopes, db: db);

    private static ServiceProvider Services(
        string connection = "Host=unused", HeldReads? hold = null, FakeRunnerClient? runner = null) => new ServiceCollection()
        .AddScoped(_ =>
        {
            var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(connection, hold is null ? [] : [hold]));
            hold?.Contexts.Add(db);
            return db;
        })
        .AddScoped(services => Connected(services.GetRequiredService<AppDbContext>(),
            services.GetRequiredService<IServiceScopeFactory>(), runner))
        .BuildServiceProvider();
}
