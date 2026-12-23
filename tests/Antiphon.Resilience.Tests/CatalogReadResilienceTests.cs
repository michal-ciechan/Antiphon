using System.Data.Common;
using System.Text.Json;
using Antiphon.Resilience;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Resilience;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Infrastructure.Resilience.ReadTestSupport;
using RevisionDto = Antiphon.Server.Api.Endpoints.SettingOverrideEndpoints.SettingOverrideRevisionDto;

namespace Antiphon.Tests.Infrastructure.Resilience;

[Category("Integration")]
public class CatalogReadResilienceTests
{
    private static readonly DateTime Stamp = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
    private const string Scope = "runner:one";
    private const string Key = "Runner:Marker";

    private static Board LinearBoard(string authority = "linear") => new()
    {
        Id = Guid.NewGuid(), Name = "External", TrackerKind = TrackerKind.Linear,
        Project = new Project { Id = Guid.NewGuid(), Name = authority, GitRepositoryUrl = authority },
        WorkflowDefinitions =
        {
            new BoardWorkflowDefinition
            {
                Id = Guid.NewGuid(), Name = "Linear", Version = 1, IsActive = true,
                Content = $"""
                    tracker:
                      kind: linear
                      base_url: https://{authority}.test/graphql
                      project: example
                      import_column: active
                    """
            }
        }
    };

    private sealed class TickBus : IEventBus
    {
        public Task PublishToGroupAsync(string group, string eventName, object payload, CancellationToken ct = default) =>
            throw new InvalidOperationException("Unexpected group publish");

        public Task PublishToAllAsync(string eventName, object payload, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    // The tick must commit the claim and enqueue it. Stop at the worker boundary before any launch.
    private sealed class StopAtLaunch : IServiceScopeFactory
    {
        public int Starts;
        public IServiceScope CreateScope()
        {
            Interlocked.Increment(ref Starts);
            throw new OperationCanceledException("End of dispatch witness");
        }
    }

    private sealed class TickHarness : IDisposable
    {
        private readonly ServiceProvider _services = new ServiceCollection().Configure<AgentRegistrySettings>(s =>
        {
            s.DefaultDefinition = "test";
            s.Definitions["test"] = new AgentDefinition { Kind = "Raw", Exe = "unused" };
        }).BuildServiceProvider();
        public readonly StopAtLaunch Worker = new();
        public readonly OrchestratorControlState Control = new();
        public readonly AgentSessionLaunchQueue Queue;
        public readonly OrchestratorService Orchestrator;

        public TickHarness(AppDbContext db, ReadHttpHost host, bool everyTick = false)
        {
            var settings = Options.Create(new OrchestratorSettings());
            if (everyTick) settings.Value.TrackerSyncIntervalMinutes = 0;
            var registry = new AgentRegistry(_services.GetRequiredService<IOptionsMonitor<AgentRegistrySettings>>());
            var bus = new TickBus();
            var work = new EfUnitOfWork(db);
            var sync = new ExternalTrackerSyncService(new ExternalTrackerSyncStore(db), work, [host.Linear], bus,
                NullLogger<ExternalTrackerSyncService>.Instance);
            Queue = new AgentSessionLaunchQueue(Worker, NullLogger<AgentSessionLaunchQueue>.Instance);
            Orchestrator = new OrchestratorService(new OrchestratorStore(db, settings), work, registry,
                null!, null!, Queue, new RetryScheduler(settings), sync, Control, bus, settings,
                Options.Create(new DelegationSettings()), host.Clock, NullLogger<OrchestratorService>.Instance);
        }

        public void Dispose() => _services.Dispose();
    }

    // A hung body advances to the tick deadline. If still live, let the 100 s primary
    // deadline end the read so a missing or reset budget fails on observed dispatch time.
    private static ScriptedBody HungBody(ReadHttpHost host, int remainingSeconds) => new(ct =>
    {
        host.Clock.Advance(TimeSpan.FromSeconds(remainingSeconds));
        if (!ct.IsCancellationRequested)
            host.Clock.Advance(TimeSpan.FromSeconds(100 - remainingSeconds));
    });

    private static Card ReadyLocalCard()
    {
        var local = new Board { Id = Guid.NewGuid(), Name = "Local",
            Project = new Project { Id = Guid.NewGuid(), Name = "Local", GitRepositoryUrl = "local" } };
        return new Card { Id = Guid.NewGuid(), Identifier = "CARD-0001", Title = "Ready", Board = local,
            BoardColumn = new BoardColumn { Id = Guid.NewGuid(), Name = "Ready", StateKey = "ready",
                IsActive = true, Board = local, CardStatus = CardStatus.InProgress } };
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task LinearTimeoutAllowsUnrelatedDispatch(bool everyTick, bool twoTrackers)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var card = ReadyLocalCard();
        db.AddRange(LinearBoard(), card);
        if (twoTrackers) db.Add(LinearBoard("second"));
        await db.SaveChangesAsync(TestToken);
        db.ChangeTracker.Clear();

        using var host = new ReadHttpHost(ReadHttpHost.LinearName);
        using var harness = new TickHarness(db, host, everyTick);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        host.Respond = _ => new(200) { Content = new ScriptedBody(caller.Cancel) };
        var canceled = await ErrorAsync(harness.Orchestrator.PollTickAsync(caller.Token));
        caller.IsCancellationRequested.ShouldBeTrue();
        (canceled is OperationCanceledException).ShouldBeTrue("sync-caller-cancellation");
        harness.Control.LastTrackerSyncAt.ShouldBeNull();
        harness.Worker.Starts.ShouldBe(0);

        var start = host.Clock.GetUtcNow();
        host.Respond = _ => new(200) { Content = HungBody(host, 30) };
        var tick = harness.Orchestrator.PollTickAsync(TestToken);
        var error = await ErrorAsync(tick);
        await harness.Queue.WaitForIdleAsync(TimeSpan.FromSeconds(5), TestToken);
        ((ScriptedBody)host.Replies[1].Content).Started.ShouldBeTrue();
        TestToken.IsCancellationRequested.ShouldBeFalse();
        error.ShouldBeNull("linear-deadline-escaped-sync");
        harness.Control.LastTrackerSyncAt.ShouldNotBeNull();
        (await tick).Dispatched.ShouldBe(1);
        harness.Worker.Starts.ShouldBe(1);
        (await db.AgentSessions.AsNoTracking().SingleAsync(TestToken)).CardId.ShouldBe(card.Id);
        (host.Clock.GetUtcNow() - start).ShouldBe(TimeSpan.FromSeconds(30), "dispatch-budget");
        host.Named.Sends.ShouldBe(2);

        db.ChangeTracker.Clear();
        var next = await harness.Orchestrator.PollTickAsync(TestToken);
        next.Dispatched.ShouldBe(0);
        var syncAgain = twoTrackers || everyTick;
        host.Named.Sends.ShouldBe(syncAgain ? 3 : 2, "next-tick-sync");
        (host.Clock.GetUtcNow() - start).ShouldBe(TimeSpan.FromSeconds(syncAgain ? 60 : 30));
        if (twoTrackers)
            host.Wire[2].RequestUri!.Host.ShouldNotBe(host.Wire[1].RequestUri!.Host, "deferred-board");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InterruptedLinearBoardSyncsOnNextTick(bool everyTick)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var card = ReadyLocalCard();
        var boards = new[] { LinearBoard("a"), LinearBoard("b"), LinearBoard("c") };
        foreach (var board in boards)
            board.Columns.Add(new BoardColumn { Name = "Backlog", StateKey = "backlog", CardStatus = CardStatus.Backlog });
        db.AddRange(boards);
        db.Add(card);
        await db.SaveChangesAsync(TestToken);
        db.ChangeTracker.Clear();

        using var host = new ReadHttpHost(ReadHttpHost.LinearName);
        using var harness = new TickHarness(db, host, everyTick);
        host.Respond = _ =>
        {
            var id = host.Wire.Last().RequestUri!.Host;
            var issue = new { id, identifier = id, title = id, state = new { name = "Todo" } };
            var body = JsonSerializer.Serialize(new { data = new { issues = new { nodes = new[] { issue } } } });
            return new(200) { Content = new ScriptedBody(ct =>
            {
                // Each query needs 11 s. The third has only 8 s before the shared deadline.
                for (var second = 0; second < 11 && !ct.IsCancellationRequested; second++)
                    host.Clock.Advance(TimeSpan.FromSeconds(1));
            }, body) };
        };

        var start = host.Clock.GetUtcNow();
        var tick = await harness.Orchestrator.PollTickAsync(TestToken);
        await harness.Queue.WaitForIdleAsync(TimeSpan.FromSeconds(5), TestToken);
        (host.Clock.GetUtcNow() - start).ShouldBe(TimeSpan.FromSeconds(30), "dispatch-budget");
        tick.Dispatched.ShouldBe(1);
        harness.Worker.Starts.ShouldBe(1);
        (await db.AgentSessions.AsNoTracking().SingleAsync(TestToken)).CardId.ShouldBe(card.Id);
        host.Wire.Select(r => r.RequestUri!.Host).Order().ToArray().ShouldBe(new[] { "a.test", "b.test", "c.test" });
        (await db.ExternalIssueRefs.CountAsync(TestToken)).ShouldBe(2);

        db.ChangeTracker.Clear();
        await harness.Orchestrator.PollTickAsync(TestToken);
        var synced = await db.ExternalIssueRefs.Select(r => new { r.Card.BoardId, r.ExternalId })
            .ToDictionaryAsync(r => r.BoardId, r => r.ExternalId, TestToken);
        synced.Count.ShouldBe(3, "deferred-board-upsert");
        foreach (var board in boards)
            synced[board.Id].ShouldBe($"{board.Project.Name}.test");
        host.Sends.ShouldBe(4);
        host.Wire[3].RequestUri!.Host.ShouldBe(host.Wire[2].RequestUri!.Host);
        (host.Clock.GetUtcNow() - start).ShouldBe(TimeSpan.FromSeconds(41));
    }

    [Test]
    [Arguments("manual")]
    [Arguments("blocker")]
    [Arguments("stale")]
    public async Task LinearTimeoutKeepsBlockedAndStaleIssuesWaiting(string lookup)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var board = LinearBoard();
        var waiting = new BoardColumn { Id = Guid.NewGuid(), Board = board, Name = "Waiting", StateKey = "waiting" };
        var stale = new Card { Id = Guid.NewGuid(), Identifier = "CARD-0001", Title = "Old", Board = board,
            BoardColumn = waiting, ExternalIssueRef = new ExternalIssueRef { Id = Guid.NewGuid(),
                TrackerKind = TrackerKind.Linear, ExternalId = "old", ExternalKey = "P-2" } };
        db.AddRange(stale,
            new BoardColumn { Board = board, Name = "Ready", StateKey = "ready", ColumnOrder = 1,
                CardStatus = CardStatus.InProgress, IsActive = true },
            new BoardColumn { Board = board, Name = "Done", StateKey = "done", ColumnOrder = 2,
                CardStatus = CardStatus.Done, IsTerminal = true });
        await db.SaveChangesAsync(TestToken);
        db.ChangeTracker.Clear();

        using var host = new ReadHttpHost(ReadHttpHost.LinearName);
        if (lookup == "manual")
        {
            host.Respond = n => n == 1 ? new(200, LinearQueryResilienceTests.Success)
                : new(200) { Content = new ScriptedBody(() => host.Clock.Advance(TimeSpan.FromSeconds(100))) };
            var sync = new ExternalTrackerSyncService(new ExternalTrackerSyncStore(db), new EfUnitOfWork(db),
                [host.Linear], new TickBus(), NullLogger<ExternalTrackerSyncService>.Instance);
            var read = sync.SyncAsync(Stamp, TestToken);
            (await ErrorAsync(read)).ShouldBeNull("linear-lookup-deadline");
            (await read).ShouldBe(1);
            host.Named.Sends.ShouldBe(3);
        }
        else
        {
            using var harness = new TickHarness(db, host);
            var start = host.Clock.GetUtcNow();
            host.Respond = n => n switch
            {
                1 => new(200) { Content = new ScriptedBody(() => host.Clock.Advance(TimeSpan.FromSeconds(11)),
                    LinearQueryResilienceTests.Success) },
                2 when lookup == "stale" => new(200, """{"data":{"issues":{"nodes":[]}}}"""),
                _ => new(200) { Content = HungBody(host, 19) }
            };
            var tick = await harness.Orchestrator.PollTickAsync(TestToken);
            await harness.Queue.WaitForIdleAsync(TimeSpan.FromSeconds(5), TestToken);
            tick.Dispatched.ShouldBe(0);
            (host.Clock.GetUtcNow() - start).ShouldBe(TimeSpan.FromSeconds(30), "lookup-budget");
            host.Named.Sends.ShouldBe(lookup == "blocker" ? 2 : 3);
        }
        var columns = await db.Cards.AsNoTracking().Select(c => c.BoardColumnId).ToListAsync(TestToken);
        columns.ShouldBe(new[] { waiting.Id, waiting.Id });
    }

    [Test]
    public async Task BoardSummariesRetryOnFreshContext()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var trace = new Trace();
        await using var provider = trace.Host(schema);
        var a = new Project { Id = Guid.NewGuid(), Name = "A", GitRepositoryUrl = "a" };
        var z = new Project { Id = Guid.NewGuid(), Name = "Z", GitRepositoryUrl = "z", ArchivedAt = Stamp };
        Board NewBoard(string name, Project project) => new()
        {
            Id = Guid.NewGuid(), Name = name, Project = project, ProjectId = project.Id,
            Description = "summary-marker-" + name, SyncCardFiles = name == "B", TrackerKind = TrackerKind.Linear,
            MaxConcurrentSessions = 3, CreatedAt = Stamp, UpdatedAt = Stamp.AddMinutes(1)
        };
        var b = NewBoard("B", a);
        var c = NewBoard("C", a);
        var d = NewBoard("D", a);
        var archivedProject = NewBoard("A", z);
        d.ArchivedAt = Stamp.AddDays(1);
        d.ArchivedBy = "owner";
        d.ArchivedReason = "archived";
        var column = new BoardColumn { Id = Guid.NewGuid(), Name = "Active", StateKey = "active", Board = b };
        foreach (var archived in new[] { true, false })
            b.Cards.Add(new Card { Id = Guid.NewGuid(), BoardColumn = column, Title = "card",
                Identifier = archived ? "CARD-0001" : "CARD-0002", ArchivedAt = archived ? Stamp : null });
        await SeedAsync(provider, archivedProject, d, c, b);

        BoardSummaryDto Summary(Board row) => new(row.Id, row.ProjectId, row.Project.Name, row.Name, row.Description,
            row.TrackerKind, row.MaxConcurrentSessions, row == b ? 1 : 0, row.CreatedAt, row.UpdatedAt,
            row.ArchivedAt, row.ArchivedReason, row.ArchivedBy) { SyncCardFiles = row.SyncCardFiles };
        await using var scope = provider.CreateAsyncScope();
        var boards = scope.ServiceProvider.GetRequiredService<BoardService>();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        trace.Start("boards");
        var (summaries, error) = await trace.DriveAsync(ct => boards.GetAllAsync(ct));
        trace.Commands.Count.ShouldBe(2, "board-selects");
        trace.CheckAttempts(db, "database.boards.list", 1);
        error.ShouldBeNull();
        summaries!.ToArray().ShouldBe(new[] { Summary(b), Summary(c) });
        trace.Start();
        var all = await boards.GetAllAsync(true, TestToken);
        all.ToArray().ShouldBe(new[] { Summary(b), Summary(c), Summary(d), Summary(archivedProject) });
        trace.Commands.Single().Kind.ShouldBe("boards");
        trace.Tracked.ShouldBe(0);
        trace.Saves.Count.ShouldBe(0);
        trace.Bus.Events.ShouldBeEmpty();

        await using (var tx = await db.Database.BeginTransactionAsync(TestToken))
        {
            var row = await db.Boards.SingleAsync(x => x.Id == b.Id, TestToken);
            row.Name = "inside";
            await db.SaveChangesAsync(TestToken);
            trace.Start();
            var inside = await boards.GetAllAsync(TestToken);
            trace.CheckTransaction(db, tx, "board-tx");
            inside.Single(x => x.Id == b.Id).Name.ShouldBe("inside");
            trace.Start("boards");
            var (_, failed) = await trace.DriveAsync(ct => boards.GetAllAsync(ct));
            trace.CheckTransaction(db, tx, "board-tx");
            trace.Commands.Count.ShouldBe(1);
            trace.CheckFault(failed);
            await tx.RollbackAsync(TestToken);
        }

        await using var effect = provider.CreateAsyncScope();
        trace.Start();
        var unarchive = effect.ServiceProvider.GetRequiredService<BoardService>()
            .UnarchiveAsync(d.Id, new("restore", "operator"), TestToken);
        var failure = await ErrorAsync(unarchive);
        trace.Bus.Events.Count.ShouldBe(1, "board-events");
        trace.Bus.Events.Single().ShouldBe(("BoardChanged", d.Id, false));
        failure.ShouldBeOfType<PostgresException>().SqlState.ShouldBe("08006");
        trace.Saves.Count.ShouldBe(1);
        (await db.Boards.AsNoTracking().SingleAsync(x => x.Id == d.Id, TestToken)).ArchivedAt.ShouldBeNull();
    }

    [Test]
    public async Task HistoryRestartsBothQueries()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var trace = new Trace();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        typeof(SettingOverrideEndpoints).Assembly.GetType("Antiphon.Server.Composition.SettingOverridesComposition", true)!
            .GetMethod("AddAntiphonSettingOverrides")!.Invoke(null, [builder]);
        builder.Services.AddSingleton(new ReviewViewer("operator", null, []));
        builder.Services.AddSingleton(new ReviewReadScope(null!, Options.Create(new ReviewSettings()), null!));
        trace.Configure(builder.Services, schema);
        await using var app = builder.Build();
        app.MapSettingOverrideEndpoints();
        var history = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Single(e => e.RoutePattern.RawText == "/api/settings/overrides/history").RequestDelegate!;
        var id = Guid.NewGuid();
        var decoy = Guid.NewGuid();
        var later = Stamp.AddHours(1);
        await SeedAsync(app.Services,
            new SettingOverride { Id = id, Scope = Scope, Key = Key, Revision = 2, Deleted = true, UpdatedAt = later },
            new SettingOverride { Id = decoy, Scope = "server", Key = Key, Revision = 1, UpdatedAt = Stamp },
            new SettingOverrideRevision { OverrideId = id, Revision = 1, Value = "value-marker",
                UpdatedAt = Stamp, UpdatedBy = "one", Reason = "set" },
            new SettingOverrideRevision { OverrideId = id, Revision = 2, Deleted = true,
                UpdatedAt = later, UpdatedBy = "two", Reason = "clear" },
            new SettingOverrideRevision { OverrideId = decoy, Revision = 1, UpdatedAt = Stamp });

        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var store = scope.ServiceProvider.GetRequiredService<ISettingOverrideStore>();
        async Task<RevisionDto[]> GetAsync(string key, CancellationToken ct)
        {
            var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider, RequestAborted = ct };
            http.Request.Method = "GET";
            http.Request.QueryString = new QueryString($"?scope={Scope}&key={key}");
            using var buffer = new MemoryStream();
            http.Response.Body = buffer;
            await history(http);
            http.Response.StatusCode.ShouldBe(200);
            using var json = JsonDocument.Parse(buffer.ToArray());
            if (json.RootElement.GetArrayLength() == 2)
                json.RootElement[0].GetProperty("value").ValueKind.ShouldBe(JsonValueKind.Null);
            return json.RootElement.Deserialize<RevisionDto[]>(JsonSerializerOptions.Web)!;
        }

        trace.Start("list");
        var (revisions, error) = await trace.DriveAsync(ct => GetAsync(Key, ct));
        trace.Commands.Select(c => c.Kind).ToArray().ShouldBe(new[] { "lookup", "list", "lookup", "list" }, "history-trace");
        trace.CheckAttempts(db, "database.setting-overrides.revisions", 2);
        error.ShouldBeNull();
        revisions.ShouldNotBeNull();
        revisions.Select(r => r.Revision).ToArray().ShouldBe(new[] { 2, 1 }, "history-order");
        revisions.ShouldBe(new[]
        {
            new RevisionDto(2, null, true, "two", later, "clear"),
            new RevisionDto(1, "value-marker", false, "one", Stamp, "set")
        });
        trace.Start();
        (await GetAsync("missing", TestToken)).ShouldBeEmpty();
        trace.Commands.Single().Kind.ShouldBe("lookup");
        trace.Saves.Count.ShouldBe(0);

        await using (var tx = await db.Database.BeginTransactionAsync(TestToken))
        {
            db.SettingOverrideRevisions.Add(new SettingOverrideRevision { OverrideId = id, Revision = 3, UpdatedAt = later });
            await db.SaveChangesAsync(TestToken);
            trace.Start();
            var inside = await store.RevisionsAsync(Scope, Key, TestToken);
            trace.CheckTransaction(db, tx, "history-tx");
            inside.First().Revision.ShouldBe(3);
            trace.Start("lookup");
            var (_, failed) = await trace.DriveAsync(ct => store.RevisionsAsync(Scope, Key, ct));
            trace.CheckTransaction(db, tx, "history-tx");
            trace.Commands.Count.ShouldBe(1);
            trace.CheckFault(failed);
            await tx.RollbackAsync(TestToken);
        }

        await using var writer = app.Services.CreateAsyncScope();
        trace.Start();
        trace.Saves.FailAfterSave = true;
        var write = writer.ServiceProvider.GetRequiredService<ISettingOverrideStore>()
            .WriteAsync(Scope, Key, "new", "three", "write", later, TestToken);
        var failure = await ErrorAsync(write);
        trace.Saves.Count.ShouldBe(1, "write-saves");
        failure.ShouldBeOfType<PostgresException>().SqlState.ShouldBe("08006");
        await using var verify = app.Services.CreateAsyncScope();
        var rows = await verify.ServiceProvider.GetRequiredService<AppDbContext>().SettingOverrideRevisions
            .AsNoTracking().Where(r => r.OverrideId == id && r.Revision > 2).ToListAsync(TestToken);
        rows.Single().Value.ShouldBe("new");
    }

    [Test]
    public async Task CachedRetryUsesCurrentCaller()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var trace = new Trace();
        await using var provider = trace.Host(schema);
        var item = new LlmProvider { Id = Guid.NewGuid(), Name = "probe", ProviderType = ProviderType.OpenAI,
            DefaultModel = "test", CreatedAt = Stamp, UpdatedAt = Stamp };
        await SeedAsync(provider, item);
        await WarmAsync(provider);
        await using var live = provider.CreateAsyncScope();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        trace.Start("providers");
        var (providers, error) = await trace.DriveAsync(
            live.ServiceProvider.GetRequiredService<LlmProviderStore>().ListAsync, caller);
        trace.Commands.Count.ShouldBe(2, "live-retry");
        error.ShouldBeNull();
        caller.IsCancellationRequested.ShouldBeFalse();
        providers!.Single().Id.ShouldBe(item.Id);
        CheckRetry(trace.Logs, "database.llm-providers.list", "database");
    }

    [Test]
    public async Task CachedBreakerCountsCurrentCaller()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var trace = new Trace();
        await using var provider = trace.Host(schema, Tight);
        await WarmAsync(provider);
        await using var live = provider.CreateAsyncScope();
        trace.Start("providers");
        var (_, failed) = await trace.DriveAsync(live.ServiceProvider.GetRequiredService<LlmProviderStore>().ListAsync);
        var probe = await ErrorAsync(live.ServiceProvider.GetRequiredService<WorkflowTemplateStore>().ListAsync(TestToken));
        trace.Commands.Count(c => c.Kind == "templates").ShouldBe(0, "shared-open");
        probe.ShouldBeOfType<ResilienceAdmissionException>().Reason.ShouldBe("circuit-open");
        failed.ShouldBeOfType<ResilienceAdmissionException>().Reason.ShouldBe("circuit-open");
        trace.Commands.Single().Kind.ShouldBe("providers");

        var late = new Trace();
        await using var fresh = late.Host(schema, Tight);
        await WarmAsync(fresh, cancel: false);
        await using var scope = fresh.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<LlmProviderStore>();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        late.Start("providers", cancel: caller);
        var (_, canceled) = await late.DriveAsync(store.ListAsync, caller);
        late.Commands.Count.ShouldBe(1);
        caller.IsCancellationRequested.ShouldBeTrue();
        canceled.ShouldNotBeNull();
        late.Retries.ShouldBe(0, "canceled-retries");
        late.Start();
        var subsequent = await ErrorAsync(store.ListAsync(TestToken));
        late.Commands.Count.ShouldBe(1, "canceled-availability");
        subsequent.ShouldBeNull();
        late.Successes.ShouldBe(1);
    }

    [Test]
    public async Task BoardCancellationStopsBackoff()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var trace = new Trace();
        await using var provider = trace.Host(schema);
        await using var scope = provider.CreateAsyncScope();
        var boards = scope.ServiceProvider.GetRequiredService<BoardService>();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        trace.Start("boards");
        var (_, canceled) = await trace.DriveAsync(ct => boards.GetAllAsync(ct), caller, cancelInDelay: true);
        trace.DisposedBeforeDelay.HasValue.ShouldBeTrue("backoff-entered");
        trace.Commands.Count.ShouldBe(1, "cancel-commands");
        trace.Ended.Count.ShouldBe(1);
        trace.DisposedBeforeDelay.ShouldBe(true);
        (canceled is OperationCanceledException).ShouldBeTrue();

        foreach (var policy in new[] { "denied", "narrowed", "disabled" })
        {
            var excluded = new Trace();
            await using var host = excluded.Host(schema, settings =>
            {
                if (policy == "narrowed") settings.Database.AllowedSqlStates = ["40001"];
                if (policy == "disabled") settings.Enabled = false;
            });
            await using var current = host.CreateAsyncScope();
            excluded.Start("boards", policy == "denied" ? "55P03" : "08006");
            var (_, failure) = await excluded.DriveAsync(ct => current.ServiceProvider.GetRequiredService<BoardService>()
                .GetAllAsync(ct));
            excluded.Commands.Count.ShouldBe(1, policy + "-sql");
            excluded.CheckFault(failure);
        }

        var conflict = new Trace();
        await using var tight = conflict.Host(schema, Tight);
        await using var active = tight.CreateAsyncScope();
        var service = active.ServiceProvider.GetRequiredService<BoardService>();
        conflict.Start("boards", "40001");
        (await conflict.DriveAsync(ct => service.GetAllAsync(ct))).Error.ShouldBeNull();
        conflict.Commands.Count.ShouldBe(2);
        conflict.Retries.ShouldBe(1);
        conflict.Successes.ShouldBe(1);
        conflict.Start();
        await service.GetAllAsync(TestToken);
        conflict.Successes.ShouldBe(1);
    }

    [Test]
    public async Task DriverJoinsReadWhenObservationFails()
    {
        var trace = new Trace();
        // Trip the same no-early-command assertion used by the live SQL cases.
        using var early = trace.Clock.CreateTimer(_ => trace.Commands.Add(("early", null!, null)),
            null, TimeSpan.FromMilliseconds(100), Timeout.InfiniteTimeSpan);
        trace.Start();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var cleaning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<int> ReadAsync(CancellationToken ct)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), trace.Clock, ct);
                return 1;
            }
            finally
            {
                cleaning.SetResult();
                await release.Task;
            }
        }

        Task<int>? read = null;
        var driver = trace.DriveAsync(ct => read = ReadAsync(ct), caller);
        try
        {
            await Task.WhenAny(driver, cleaning.Task).WaitAsync(TimeSpan.FromSeconds(5), TestToken);
            cleaning.Task.IsCompleted.ShouldBeTrue("driver-cancels-read");
            caller.IsCancellationRequested.ShouldBeFalse();
            driver.IsCompleted.ShouldBeFalse("driver-awaits-cleanup");
            release.SetResult();
            (await ErrorAsync(driver)).ShouldBeOfType<ShouldAssertException>();
            read!.IsCanceled.ShouldBeTrue();
        }
        finally
        {
            release.TrySetResult();
            await caller.CancelAsync();
            await ErrorAsync(read!);
            await ErrorAsync(driver);
        }
    }

    private static void Tight(ResilienceSettings s)
    {
        s.CircuitBreaker.MinimumThroughput = 2;
        s.CircuitBreaker.FailureRatio = 0.5;
    }

    private static async Task SeedAsync(IServiceProvider provider, params object[] rows)
    {
        using var timing = TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "seed");
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.AddRange(rows);
        await db.SaveChangesAsync(TestToken);
    }

    private static async Task WarmAsync(IServiceProvider provider, bool cancel = true)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<LlmProviderStore>().ListAsync(caller.Token);
        if (cancel) await caller.CancelAsync();
    }

    private sealed class Trace : DbCommandInterceptor, IDatabaseReadObserver
    {
        public readonly ControlledTimeProvider Clock = new();
        public readonly List<(string Kind, AppDbContext Db, DbTransaction? Transaction)> Commands = [];
        public readonly List<(AppDbContext Db, bool Disposed)> Ended = [];
        public readonly List<ResilienceLogLine> Logs = [];
        public readonly SaveCounter Saves = new();
        public readonly RecordingBus Bus = new();
        public bool? DisposedBeforeDelay;
        public int Successes;
        public int Tracked;
        public int Retries => Logs.Count(l => l.Level == LogLevel.Warning && l.Properties.ContainsKey("RetryNumber"));
        private string? _fail;
        private PostgresException? _fault;
        private CancellationTokenSource? _cancel;
        private IDisposable? _sql;
        private int _after;

        public ServiceProvider Host(IsolatedTestSchema schema, Action<ResilienceSettings>? configure = null)
        {
            var services = new ServiceCollection();
            Configure(services, schema, configure);
            return services.BuildServiceProvider();
        }

        public void Configure(IServiceCollection services, IsolatedTestSchema schema, Action<ResilienceSettings>? configure = null)
        {
            using var setup = TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "prepare");
            services.AddLogging(b => b.AddFilter((category, _) =>
                category?.StartsWith("Antiphon.Resilience.", StringComparison.Ordinal) == true)
                .AddProvider(new CollectingLoggerProvider(Logs.Add)));
            services.AddSingleton<TimeProvider>(Clock);
            services.AddSingleton<IResilienceJitter>(new FixedResilienceJitter(1));
            services.AddAntiphonResilience(new ConfigurationBuilder().Build());
            services.PostConfigure<ResilienceSettings>(s =>
            {
                s.BaseDelayMilliseconds = s.MaxDelayMilliseconds = 200;
                s.MaxRetryAttempts = 1;
                s.CircuitBreaker.MinimumThroughput = 100;
                configure?.Invoke(s);
            });
            var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString, this, Saves);
            services.AddScoped(_ =>
            {
                var db = new AppDbContext(options);
                db.ChangeTracker.Tracked += (_, _) => Tracked++;
                return db;
            });
            services.AddSingleton(new DatabaseResilienceName(new NpgsqlConnectionStringBuilder(schema.ConnectionString).Database));
            services.AddSingleton<IDatabaseReadObserver>(this);
            services.AddSingleton<DatabaseResilienceExecutor>();
            services.AddScoped<LlmProviderStore>();
            services.AddScoped<WorkflowTemplateStore>();
            services.AddScoped<IBoardStore, BoardStore>();
            services.AddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddScoped(sp => new BoardService(sp.GetRequiredService<IBoardStore>(), null!,
                sp.GetRequiredService<IUnitOfWork>(), Bus, Clock));
        }

        public void Start(string? fail = null, string state = "08006", CancellationTokenSource? cancel = null)
        {
            Commands.Clear();
            Ended.Clear();
            Logs.Clear();
            Successes = Tracked = Saves.Count = 0;
            _fail = fail;
            _fault = fail is null ? null : Fault(state);
            _cancel = cancel;
            _after = Clock.Events.Count;
            DisposedBeforeDelay = null;
        }

        public async Task<(T? Value, Exception? Error)> DriveAsync<T>(
            Func<CancellationToken, Task<T>> invoke, CancellationTokenSource? caller = null, bool cancelInDelay = false)
        {
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(caller?.Token ?? TestToken);
            var work = invoke(operation.Token);
            try
            {
                var delay = await DelayAsync(Clock, _after, work, TimeSpan.FromMilliseconds(200));
                if (delay is not null)
                {
                    DisposedBeforeDelay = Ended.Count == 1 && Ended[0].Disposed;
                    var count = Commands.Count;
                    if (cancelInDelay) await caller!.CancelAsync();
                    Clock.AdvanceTo(delay.Deadline.AddTicks(-1));
                    Commands.Count.ShouldBe(count);
                    Clock.AdvanceTo(delay.Deadline);
                }
                try { return (await work, null); }
                catch (Exception error) { return (default, error); }
            }
            finally
            {
                if (!work.IsCompleted)
                {
                    await operation.CancelAsync();
                    await ErrorAsync(work);
                }
            }
        }

        public void CheckAttempts(AppDbContext caller, string operation, int perAttempt)
        {
            Ended.Count.ShouldBe(2);
            var first = Ended[0].Db;
            var second = Ended[1].Db;
            (first != second && first != caller && second != caller &&
                Commands.Take(perAttempt).All(c => c.Db == first) &&
                Commands.Skip(perAttempt).All(c => c.Db == second)).ShouldBeTrue("board-context");
            DisposedBeforeDelay.ShouldBe(true, "disposed-before-delay");
            Ended[1].Disposed.ShouldBeTrue();
            Tracked.ShouldBe(0);
            Successes.ShouldBe(2 * perAttempt - 1);
            Saves.Count.ShouldBe(0);
            CheckRetry(Logs, operation, "database");
            var lines = string.Join('\n', Logs.Select(l => l.Message + string.Join(",", l.Properties.Values)));
            new[] { "SELECT ", "Host=", "Database=", "value-marker", "summary-marker", "fault-marker", Key, Scope }
                .Any(m => lines.Contains(m, StringComparison.OrdinalIgnoreCase)).ShouldBeFalse("database-log-leak");
        }

        public void CheckTransaction(AppDbContext db, IDbContextTransaction tx, string label)
        {
            (Commands.Count > 0 && Commands.All(c => c.Db == db && c.Transaction == tx.GetDbTransaction()))
                .ShouldBeTrue(label);
            Ended.ShouldBeEmpty();
            Saves.Count.ShouldBe(0);
        }

        public void CheckFault(Exception? error)
        {
            error.ShouldNotBeNull().GetBaseException().ShouldBeSameAs(_fault);
            Retries.ShouldBe(0);
        }

        public void OnAttemptEnded(AppDbContext context)
        {
            bool disposed = false;
            try { _ = context.Boards.Local.Count; }
            catch (ObjectDisposedException) { disposed = true; }
            Ended.Add((context, disposed));
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            _sql = TestTiming.BeginPhase(TestPhaseKind.NetworkLoopback, "run");
            var sql = command.CommandText;
            string kind = sql switch
            {
                _ when sql.Contains("\"Boards\"") => "boards",
                _ when sql.Contains("\"SettingOverrideRevisions\"") => "list",
                _ when sql.Contains("\"SettingOverrides\"") => "lookup",
                _ when sql.Contains("\"LlmProviders\"") => "providers",
                _ when sql.Contains("\"WorkflowTemplates\"") => "templates",
                _ => "other"
            };
            Commands.Add((kind, (AppDbContext)eventData.Context!, command.Transaction));
            if (_fail == kind)
            {
                _fail = null;
                _sql.Dispose();
                _cancel?.Cancel();
                throw _fault!;
            }
            return ValueTask.FromResult(result);
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            _sql!.Dispose();
            Successes++;
            return ValueTask.FromResult(result);
        }
    }

    private static PostgresException Fault(string state = "08006") => new("fault-marker", "ERROR", "ERROR", state);

    private sealed class SaveCounter : SaveChangesInterceptor
    {
        public int Count;
        public bool FailAfterSave;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (!FailAfterSave) return ValueTask.FromResult(result);
            FailAfterSave = false;
            throw Fault();
        }
    }

    private sealed class RecordingBus : IEventBus
    {
        public readonly List<(string Name, Guid Board, bool Archived)> Events = [];
        public Task PublishToGroupAsync(string group, string eventName, object payload, CancellationToken ct = default) =>
            throw new InvalidOperationException("Unexpected group publish");

        public Task PublishToAllAsync(string eventName, object payload, CancellationToken ct = default)
        {
            var value = JsonSerializer.SerializeToElement(payload);
            Events.Add((eventName, value.GetProperty("boardId").GetGuid(), value.GetProperty("archived").GetBoolean()));
            return Events.Count == 1 ? Task.FromException(Fault()) : Task.CompletedTask;
        }
    }
}
