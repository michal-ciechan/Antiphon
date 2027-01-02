using System.Data.Common;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[NotInParallel]
public sealed class GrokRulesCompactionRecoveryTests
{
    // Genuine installed Grok 1.0.13 automatic-compaction capture. Fixture provenance
    // explicitly distinguishes this local-stub trigger calibration from live endurance.
    internal static readonly string NativeBoundary = CaptureRow("auto_compact_completed");
    private static readonly string CapturedTool = CaptureRow("tool_call");
    private static readonly string CapturedEnd = CaptureRow("turn_completed");

    private static string CaptureRow(string kind) => File.ReadLines(Path.Combine(
        AppContext.BaseDirectory, "Fixtures", "grok-1.0.13-auto-compaction.jsonl")).First(line =>
        {
            using var row = JsonDocument.Parse(line);
            return row.RootElement.GetProperty("params").GetProperty("update").GetProperty("sessionUpdate").GetString() == kind;
        });

    [Test]
    [Arguments("live", "standing")]
    [Arguments("live", "channel")]
    [Arguments("live", "retired-pool")]
    [Arguments("sync", "standing")]
    [Arguments("sync", "channel")]
    [Arguments("sync", "retired-pool")]
    [Arguments("startup", "standing")]
    [Arguments("startup", "channel")]
    [Arguments("startup", "retired-pool")]
    [Arguments("blocked-herdr", "standing")]
    [Arguments("in-flight", "standing")]
    public async Task Captured_native_boundary_reaches_one_durable_refresh_without_idle_input(string lane, string population)
    {
        await using var h = await CreateHarnessAsync();
        var rules = h.Provider.GetRequiredService<GrokRulesRefreshService>();
        await using var db = BridgeQueueHarness.CreateContext();
        var session = await SeedReadyAsync(h, db);
        if (lane == "blocked-herdr")
        {
            session.SessionBackend = SessionBackend.Herdr;
            h.Runtime.SetTestAgentStatus(h.SessionId, "blocked");
        }
        await db.SaveChangesAsync();
        if (population == "channel") await h.BindChannelAsync();
        if (population == "retired-pool")
            await db.Agents.Where(a => a.Id == h.AgentId).ExecuteDeleteAsync();
        Guid? inFlight = lane == "in-flight"
            ? await h.SeedPendingMessageAsync("ordinary work already submitted before the boundary",
                deliveryAttempts: 1, baselineSequence: 0, status: QueuedMessageStatus.Sent)
            : null;
        var ordinary = await h.SeedPendingMessageAsync("older ordinary work must follow the reread");
        await h.MarkWorkingAsync();

        var path = Path.Combine(h.TempRoot, "captured-updates.jsonl");
        await File.WriteAllTextAsync(path, CapturedTool + "\n" + NativeBoundary + "\n");
        await using var tailer = new GrokTranscriptTailer(h.SessionId, path, new SessionRunnerEventHub(), NullLogger.Instance,
            pollInterval: TimeSpan.FromMilliseconds(20));
        tailer.Start();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (tailer.Snapshot().Entries.Count < 2 && DateTime.UtcNow < deadline) await Task.Delay(20);
        tailer.Snapshot().Entries.Count.ShouldBe(2);
        var tool = JsonSerializer.Deserialize<SessionRunnerTranscriptEvent>(JsonSerializer.Serialize(tailer.Snapshot().Entries[0]))! with { Sequence = 9 };
        tool.Kind.ShouldBe(TranscriptKinds.ToolCall);
        await h.Runtime.ObserveTranscriptAsync(tool, CancellationToken.None);
        var captured = tailer.Snapshot().Entries[1];
        captured.InputTokens.ShouldBe(15);
        var entry = JsonSerializer.Deserialize<SessionRunnerTranscriptEvent>(JsonSerializer.Serialize(captured))! with { Sequence = 10 };
        h.Runner.SetTranscript(new(h.SessionId, [entry], 10));
        if (lane is "live" or "blocked-herdr" or "in-flight") await h.Runtime.ObserveTranscriptAsync(entry, CancellationToken.None);
        else if (lane == "sync") await h.Runtime.SyncTranscriptAsync(h.SessionId, CancellationToken.None);
        else
        {
            // Crash after transcript commit, before the trigger transaction.
            db.TranscriptEntries.Add(new() { Id = Guid.NewGuid(), AgentSessionId = h.SessionId, Sequence = entry.Sequence,
                Kind = entry.Kind, Uuid = entry.Uuid, Text = entry.Text, InputTokens = entry.InputTokens,
                CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow });
            await db.SaveChangesAsync();
            await rules.RecoverActiveAsync(CancellationToken.None);
        }
        // Offline ingestion only commits actions; execute its effects before checking recovery.
        // Startup deliberately exercises RecoverActiveAsync instead of the ingestion lane.
        if (lane != "startup")
            await h.Provider.GetRequiredService<SessionRuntimeActionCoordinator>()
                .DrainPageAsync(h.SessionId, CancellationToken.None);
        h.Adapter.SubmittedBodies.ShouldBeEmpty("native auto compaction during a tool turn must not flush older work");
        captured.Kind.ShouldBe(TranscriptKinds.CompactBoundary);
        (await db.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == h.SessionId && m.RulesBoundarySequence != null))
            .ShouldBe(1, $"{lane} must create the trigger before another recovery lane can mask its absence");
        await h.Runtime.SyncTranscriptAsync(h.SessionId, CancellationToken.None);
        h.Runner.SetTranscript(new(h.SessionId, [entry with { Sequence = 100 }], 100));
        await h.Runtime.SyncTranscriptAsync(h.SessionId, CancellationToken.None);
        var boundary = await db.TranscriptEntries.SingleAsync(e => e.AgentSessionId == h.SessionId && e.Kind == TranscriptKinds.CompactBoundary);
        var refresh = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId && m.RulesBoundarySequence != null);
        refresh.RulesRefreshKey.ShouldBe($"compact:{boundary.Id:N}");
        refresh.DeliveryAttempts.ShouldBe(0);
        refresh.RulesDeadlineAt.ShouldBeNull("a mid-turn boundary must not start the idle delivery deadline");
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == h.SessionId)).GrokRulesState.ShouldBe(GrokRulesState.Pending);
        await File.AppendAllTextAsync(path, CapturedEnd + "\n");
        var endDeadline = DateTime.UtcNow.AddSeconds(10);
        while (tailer.Snapshot().Entries.Count < 3 && DateTime.UtcNow < endDeadline) await Task.Delay(20);
        var turnEnd = JsonSerializer.Deserialize<SessionRunnerTranscriptEvent>(JsonSerializer.Serialize(tailer.Snapshot().Entries.Last()))! with { Sequence = 101 };
        turnEnd.Kind.ShouldBe(TranscriptKinds.TurnEnd);
        await h.Runtime.ObserveTranscriptAsync(turnEnd, CancellationToken.None);
        await h.Queue.OnTurnEndAsync(h.SessionId, CancellationToken.None);
        if (lane == "blocked-herdr")
        {
            h.Adapter.SubmittedBodies.ShouldBeEmpty("a blocking Herdr UI must not charge a refresh attempt or type work");
            (await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == refresh.Id)).DeliveryAttempts.ShouldBe(0);
            h.Runtime.SetTestAgentStatus(h.SessionId, "idle");
            await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);
        }
        if (inFlight is Guid priorId)
        {
            h.Adapter.SubmittedBodies.ShouldBeEmpty("an already-started ordinary delivery must finish before a refresh can type");
            (await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == priorId)).DeliveryAttempts.ShouldBe(1);
            await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt,
                "ordinary work already submitted before the boundary", timestamp: h.Now);
            await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
            await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);
            (await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == priorId)).DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
            h.Adapter.SubmittedBodies.ShouldBeEmpty("confirming the unknown attempt is receipt-only");
            await h.Queue.FlushSessionAsync(h.SessionId, CancellationToken.None);
        }
        h.Adapter.SubmittedBodies.ShouldHaveSingleItem().ShouldStartWith(GrokRulesRefreshService.Header(refresh.Id));
        (await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == ordinary)).Status.ShouldBe(QueuedMessageStatus.Pending);

    }

    [Test]
    public async Task A_delivery_waits_for_a_compaction_that_is_being_stored_and_types_the_rules_first()
    {
        await using var h = await CreateHarnessAsync();
        await using var db = BridgeQueueHarness.CreateContext();
        await SeedReadyAsync(h, db);
        await db.SaveChangesAsync();
        var ordinary = await h.SeedPendingMessageAsync("ordinary work must follow the reread");

        // The compaction is stored by another connection that has not committed yet.
        var boundary = Guid.NewGuid();
        await using var storing = BridgeQueueHarness.CreateContext();
        await using var transaction = await storing.Database.BeginTransactionAsync();
        storing.TranscriptEntries.Add(new() { Id = boundary, AgentSessionId = h.SessionId, Sequence = 500,
            Kind = TranscriptKinds.CompactBoundary, CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow });
        await storing.SaveChangesAsync();
        var backend = ((Npgsql.NpgsqlConnection)storing.Database.GetDbConnection()).ProcessID;

        var flush = h.Queue.FlushIfIdleAsync(h.SessionId, CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!flush.IsCompleted && await db.Database.SqlQuery<int>(
                   $"""SELECT count(*)::int AS "Value" FROM pg_stat_activity WHERE {backend} = ANY(pg_blocking_pids(pid))""")
                   .SingleAsync() == 0)
        {
            DateTime.UtcNow.ShouldBeLessThan(deadline, "the delivery never met the compaction");
            await Task.Delay(20);
        }
        h.Adapter.SubmittedBodies.ShouldBeEmpty("nothing is typed while a compaction is being stored");
        await transaction.CommitAsync();
        await flush;

        var refresh = await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m =>
            m.AgentSessionId == h.SessionId && m.RulesRefreshKey == $"compact:{boundary:N}");
        h.Adapter.SubmittedBodies.ShouldHaveSingleItem().ShouldStartWith(GrokRulesRefreshService.Header(refresh.Id));
        (await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.Id == ordinary)).Status.ShouldBe(QueuedMessageStatus.Pending);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_recovery_loop_locks_a_working_session_only_when_a_read_is_owed(bool compacted)
    {
        var commands = new SessionLocks();
        await using var h = await CreateHarnessAsync(commands);
        await using var db = BridgeQueueHarness.CreateContext();
        await SeedReadyAsync(h, db);
        if (compacted)
            db.TranscriptEntries.Add(new() { Id = Guid.NewGuid(), AgentSessionId = h.SessionId, Sequence = 5,
                Kind = TranscriptKinds.CompactBoundary, CreatedAt = DateTime.UtcNow, Timestamp = DateTime.UtcNow });
        await db.SaveChangesAsync();
        await h.MarkWorkingAsync();
        commands.Count = 0;

        await h.Provider.GetRequiredService<GrokRulesRefreshService>().RecoverSessionAsync(h.SessionId, CancellationToken.None);

        commands.Count.ShouldBe(compacted ? 1 : 0);
        (await db.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == h.SessionId && m.RulesBoundarySequence != null))
            .ShouldBe(compacted ? 1 : 0);
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
    }

    private sealed class SessionLocks : DbCommandInterceptor
    {
        public int Count { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Observe(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Observe(command);
            return ValueTask.FromResult(result);
        }

        private void Observe(DbCommand command)
        {
            if (command.CommandText.Contains("\"AgentSessions\"", StringComparison.Ordinal)
                && command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal))
                Count++;
        }
    }

    private static Task<BridgeQueueHarness> CreateHarnessAsync(IInterceptor? commands = null) =>
        BridgeQueueHarness.CreateAsync(new() { ClockSpeed = 5,
            ConfigureDbContext = commands is null ? null : options => options.AddInterceptors(commands),
            ConfigureServices = services => {
            services.AddSingleton(Options.Create(new GrokRulesSettings()));
            services.AddSingleton<GrokRulesRefreshService>();
            services.AddSingleton<CompactionRecoveryService>();
            services.AddSingleton(sp => new PtyDeliveryProfile(
                sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<PtyDeliveryProfile>.Instance,
                sp.GetRequiredService<IOptions<DelegationSettings>>(), sp.GetRequiredService<TimeProvider>(), backendOverride: "inbox", windowsBuild: 19041));
            services.AddSingleton<SessionDeliveryProfile>();
        }});

    /// <summary>A Grok session whose launch read is acknowledged. The caller saves.</summary>
    private static async Task<AgentSession> SeedReadyAsync(BridgeQueueHarness h, AppDbContext db)
    {
        h.Runner.Capabilities = new("InboxConhost", "inbox", "test", false,
            SessionBackends: [SessionBackends.PtyHost, SessionBackends.Herdr]);
        var payload = new GrokRulesPayload("attachment-only standing rules\n", 1, Guid.NewGuid());
        var bytes = Encoding.UTF8.GetBytes(payload.Content);
        var receipt = new GrokRulesReceipt($"C:\\remote\\instructions\\grok\\{h.SessionId:N}\\rules.md",
            GrokRulesTransport.Hash(bytes), bytes.Length, 1, payload.Generation);
        var session = await db.AgentSessions.SingleAsync(s => s.Id == h.SessionId);
        session.AgentKind = AgentKind.Grok;
        session.GrokRulesGeneration = receipt.Generation;
        session.GrokRulesExpectedSha256 = receipt.Sha256;
        session.GrokRulesExpectedByteCount = receipt.ByteCount;
        session.GrokRulesReceiptJson = JsonSerializer.Serialize(receipt);
        session.GrokRulesState = GrokRulesState.Pending;
        await db.SaveChangesAsync();
        // Historical initialization is seed data: mutations of current recovery must reach
        // the boundary assertion, not fail during fixture construction.
        var launchId = Guid.NewGuid();
        db.SessionQueuedMessages.Add(new() {
            Id = launchId, AgentSessionId = h.SessionId, Sequence = 1,
            Origin = QueuedMessageOrigin.System, CreatedAt = DateTime.UtcNow,
            Body = GrokRulesRefreshService.Prompt(launchId, receipt),
            RulesRefreshKey = $"launch:{receipt.Generation:N}",
            RulesReceiptJson = session.GrokRulesReceiptJson, RulesChainId = launchId,
            RulesAcknowledgedAt = DateTime.UtcNow, Status = QueuedMessageStatus.Sent });
        session.GrokRulesReadyAt = DateTime.UtcNow;
        session.GrokRulesState = GrokRulesState.Ready;
        return session;
    }
}
