using System.Data.Common;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Migrations.Tests;

[Category("Integration")]
[MigrationTarget(Target, needsPredecessor: true)]
public sealed partial class EffectiveTranscriptTimestampMigrationTests
{
    private const int HeavyRows = 80_000;
    private const string IndexName = "IX_TranscriptEntries_AgentSessionId_EffectiveTimestamp";
    private static readonly DateTime At = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Effective_timestamp_max_uses_index_and_preserves_null_and_order(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.CloneTipAsync();
        var capture = new QueryCapture();
        await using var db = MigrationDatabase.Open(schema.ConnectionString, capture);
        var data = await SeedAsync(db, HeavyRows, ct);
        await using var services = BuildLoaderServices(schema.ConnectionString, capture);
        var loader = new SessionStateLoader(services.GetRequiredService<IServiceScopeFactory>());

        using var phase = TestTiming.BeginPhase(TestPhaseKind.OurCode, "run");
        capture.Commands.Clear();
        var newest = await new PolicyRefreshStore(db).ReadNewestTranscriptAtAsync(data.HeavyId, ct);
        newest.ShouldBe(At.AddMinutes(5));
        var max = capture.Commands.ShouldHaveSingleItem();

        capture.Commands.Clear();
        var seed = await loader.LoadAsync([data.HeavyId], ct);
        seed.Values.ShouldHaveSingleItem().ShouldBe(data.Expected);
        var seedCommand = capture.Commands.ShouldHaveSingleItem();
        seedCommand.Sql.ShouldContain("session-state.seed");

        var missing = new List<string>();
        foreach (var (name, command) in new[] { ("policy maximum", max), ("seed maximum", seedCommand) })
        {
            foreach (var generic in new[] { false, true })
            {
                var plan = await ExplainAsync(schema.ConnectionString, command, generic, ct);
                var label = $"{name}, {(generic ? "generic" : "custom")}";
                await RecordPlanAsync(label, command, plan, ct);
                if (!Nodes(plan).Any(IsOneRowEffectiveTimestampSeek))
                    missing.Add($"{label}: {string.Join(", ", TranscriptScans(plan))}");
            }
        }
        missing.ShouldBeEmpty("Each captured maximum must use a session-constrained backward one-row seek " +
            $"on {IndexName}. Observed transcript scans: {string.Join(" | ", missing)}");

        await AssertBootRangeAsync(schema.ConnectionString, db, capture, data, ct);
    }

    [Test]
    public async Task Seed_and_boot_probe_preserve_exact_results(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.CloneTipAsync();
        var capture = new QueryCapture();
        await using var db = MigrationDatabase.Open(schema.ConnectionString, capture);
        var data = await SeedAsync(db, 0, ct);
        await using var services = BuildLoaderServices(schema.ConnectionString, capture);
        await AssertExactReadsAsync(db, services, capture, data, ct);
    }

    private static async Task AssertExactReadsAsync(AppDbContext db, IServiceProvider services, QueryCapture capture,
        SeedData data, CancellationToken ct)
    {
        var policy = new PolicyRefreshStore(db);
        (await policy.ReadNewestTranscriptAtAsync(data.HeavyId, ct)).ShouldBe(At.AddMinutes(5));
        (await policy.ReadNewestTranscriptAtAsync(data.RulesId, ct)).ShouldBe(At.AddMinutes(50));
        (await policy.ReadNewestTranscriptAtAsync(data.EmptyId, ct)).ShouldBeNull();
        (await policy.ReadNewestTranscriptAtAsync(data.MissingId, ct)).ShouldBeNull();

        capture.Commands.Clear();
        var seed = await new SessionStateLoader(services.GetRequiredService<IServiceScopeFactory>())
            .LoadAsync([data.HeavyId, data.EmptyId, data.MissingId], ct);
        seed.Count.ShouldBe(3);
        seed[data.HeavyId].ShouldBe(data.Expected);
        seed[data.EmptyId].ShouldBe(new SessionStateSnapshot(data.EmptyId)
        {
            AcceptedGeneration = At, Readiness = SessionStateReadiness.Ready,
        });
        seed[data.MissingId].ShouldBe(new SessionStateSnapshot(data.MissingId)
        {
            Readiness = SessionStateReadiness.Missing,
        });
        capture.Commands.ShouldHaveSingleItem().Sql.ShouldContain("session-state.seed");

        capture.Commands.Clear();
        var boot = new BootReplyStore(db);
        var answered = await boot.FindAnsweredAsync(
            [(data.HeavyId, At.AddMinutes(3)), (data.RulesId, At.AddMinutes(8)), (data.EmptyId, At)], ct);
        answered.ShouldBe([data.HeavyId]);
        capture.Commands.ShouldHaveSingleItem().Sql.ShouldContain(BootReplyStore.ReplyExistsTag);
        (await boot.FindAnsweredAsync([(data.HeavyId, At.AddMinutes(3).AddSeconds(1))], ct)).ShouldBeEmpty();
    }

    private static ServiceProvider BuildLoaderServices(string connectionString, QueryCapture capture)
    {
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(options => options
            .UseNpgsql(connectionString, builder => builder.SetPostgresVersion(16, 0))
            .AddInterceptors(capture));
        return services.BuildServiceProvider();
    }

    private static async Task<SeedData> SeedAsync(AppDbContext db, int heavyRows, CancellationToken ct)
    {
        using var phase = TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "seed");
        var heavy = MakeSession(SessionStatus.Running);
        var peers = Enumerable.Range(0, 32).Select(_ => MakeSession(SessionStatus.Stopped)).ToArray();
        var rules = MakeSession(SessionStatus.Running);
        var empty = MakeSession(SessionStatus.Stopped);
        db.AgentSessions.AddRange([heavy, rules, empty, .. peers]);

        const long suffix = HeavyRows * 2L;
        db.TranscriptEntries.AddRange(
            Entry(heavy.Id, suffix + 2, TranscriptKinds.UserPrompt, null, At.AddMinutes(5)),
            Entry(heavy.Id, suffix + 4, TranscriptKinds.TurnEnd, At.AddMinutes(2), At),
            Entry(heavy.Id, suffix + 6, TranscriptKinds.TurnEnd, At.AddMinutes(1), At),
            Entry(heavy.Id, suffix + 8, TranscriptKinds.TurnTitle, At, At),
            Entry(heavy.Id, suffix + 10, TranscriptKinds.AssistantText, null, At.AddMinutes(3)),
            Entry(rules.Id, 2, TranscriptKinds.AssistantText, At.AddMinutes(8), At),
            Entry(rules.Id, 3, TranscriptKinds.TurnEnd, null, At.AddMinutes(9)),
            Entry(rules.Id, 4, TranscriptKinds.AssistantText, At.AddMinutes(6), At),
            Entry(rules.Id, 5, TranscriptKinds.UserPrompt, null, At.AddMinutes(50)));
        var top = Entry(heavy.Id, suffix + 12, TranscriptKinds.Thinking, At, At.AddHours(1));
        db.TranscriptEntries.Add(top);
        db.SessionQueuedMessages.Add(new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = rules.Id, RulesRefreshKey = "synthetic",
            RulesPromptSequence = 1, RulesTurnEndSequence = 3, CreatedAt = At,
        });
        await db.SaveChangesAsync(ct);
        if (heavyRows != 0)
        {
            var otherRows = new NpgsqlParameter("otherRows", heavyRows * 3 / 10);
            var peerIds = new NpgsqlParameter<Guid[]>("peers", peers.Select(s => s.Id).ToArray());
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO "TranscriptEntries"
                    ("Id", "AgentSessionId", "Sequence", "Kind", "Text", "Timestamp", "CreatedAt")
                SELECT gen_random_uuid(), @heavy, n * 2, 'AssistantText', repeat('synthetic ', 16),
                       @at - interval '1 day', @at - interval '1 day'
                FROM generate_series(1, @heavyRows) AS n
                UNION ALL
                SELECT gen_random_uuid(), (@peers)[1 + n % 32], n * 2, 'AssistantText',
                       repeat('synthetic ', 16), @at - interval '1 day', @at - interval '1 day'
                FROM generate_series(1, @otherRows) AS n;
                """, [
                    new NpgsqlParameter("heavy", heavy.Id),
                    new NpgsqlParameter("at", At),
                    new NpgsqlParameter("heavyRows", heavyRows), otherRows, peerIds,
                ], ct);
        }
        await db.Database.ExecuteSqlRawAsync("""ANALYZE "TranscriptEntries" """, ct);
        return new SeedData(heavy.Id, rules.Id, empty.Id, Guid.NewGuid(), new SessionStateSnapshot(heavy.Id)
        {
            AcceptedGeneration = At, Readiness = SessionStateReadiness.Ready, Pinned = true,
            Count = heavyRows + 6L, NewestEffectiveTimestamp = At.AddMinutes(5),
            LastSequence = top.Sequence, LastEntryId = top.Id, LastKind = top.Kind,
            LastTimestamp = At, LastCreatedAt = At.AddHours(1),
            EndSequence = suffix + 6, EndTimestamp = At.AddMinutes(2),
            HasActivity = true, HasNullTimestampActivity = true, ActivityTimestamp = At,
            LastTurnEndSequence = suffix + 6, LastTurnTitleSequence = suffix + 8, LastUserPromptSequence = suffix + 2,
        });
    }

    private static AgentSession MakeSession(SessionStatus status) => new()
    {
        Id = Guid.NewGuid(), DefinitionName = "synthetic-timestamp-seek", Cwd = "/synthetic",
        Status = status, CreatedAt = At, StartedAt = At, LastSeenAt = At,
    };

    private static TranscriptEntry Entry(Guid session, long sequence, string kind, DateTime? timestamp, DateTime created) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = session, Sequence = sequence, Kind = kind,
        Timestamp = timestamp, CreatedAt = created, Text = "synthetic",
    };

    private static async Task<JsonElement> ExplainAsync(string connectionString, CapturedQuery query, bool generic,
        CancellationToken ct)
    {
        using var phase = TestTiming.BeginPhase(TestPhaseKind.OurCode, "prepare");
        await using var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString)
        {
            Pooling = false,
        }.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand { Connection = connection, CommandTimeout = 15 };
        const string explain = "EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) ";
        if (generic)
        {
            var parameter = query.Parameters.ShouldHaveSingleItem();
            var (type, literal) = parameter.Value switch
            {
                Guid id when parameter.NpgsqlDbType == NpgsqlDbType.Uuid => ("uuid", $"'{id:D}'::uuid"),
                Guid[] ids when parameter.NpgsqlDbType == (NpgsqlDbType.Array | NpgsqlDbType.Uuid) =>
                    ("uuid[]", "ARRAY[" + string.Join(", ", ids.Select(id => $"'{id:D}'::uuid")) + "]"),
                _ => throw new InvalidOperationException($"Unexpected EXPLAIN parameter type {parameter.NpgsqlDbType}."),
            };
            var sql = Regex.Replace(query.Sql, "@" + Regex.Escape(parameter.ParameterName.TrimStart('@')) + @"\b",
                _ => "$1");
            command.CommandText = $"SET plan_cache_mode = force_generic_plan; PREPARE witness ({type}) AS {sql}";
            await command.ExecuteNonQueryAsync(ct);
            command.CommandText = explain + $"EXECUTE witness ({literal})";
        }
        else
        {
            command.CommandText = explain + query.Sql;
            command.Parameters.AddRange(query.Parameters.Select(parameter => parameter.Clone()).ToArray());
        }

        using var json = JsonDocument.Parse((string)(await command.ExecuteScalarAsync(ct))!);
        if (generic)
        {
            command.CommandText = "SELECT generic_plans FROM pg_prepared_statements WHERE name = 'witness'";
            ((long)(await command.ExecuteScalarAsync(ct))!).ShouldBe(1);
        }
        return json.RootElement[0].GetProperty("Plan").Clone();
    }

    private static async Task RecordPlanAsync(string label, CapturedQuery query, JsonElement plan, CancellationToken ct)
    {
        using var phase = TestTiming.BeginPhase(TestPhaseKind.Filesystem, "dump");
        var args = Environment.GetCommandLineArgs();
        var resultsArg = Array.IndexOf(args, "--results-directory");
        var root = resultsArg >= 0 && resultsArg + 1 < args.Length
            ? Path.GetFullPath(args[resultsArg + 1])
            : Path.Combine(Path.GetTempPath(), $"antiphon-effective-timestamp-{Environment.ProcessId}");
        Directory.CreateDirectory(root);
        var evidence = new
        {
            query.Sql,
            Parameters = query.Parameters.Select(p => new { p.ParameterName, Type = p.NpgsqlDbType.ToString(), p.Value }),
            Plan = plan,
        };
        var name = label.Replace(", ", "-").Replace(' ', '-') + ".json";
        var path = Path.Combine(root, name);
        await using (var file = File.Create(path))
            await JsonSerializer.SerializeAsync(file, evidence, cancellationToken: ct);
        TestContext.Current?.Output.AttachArtifact(path, name, "Captured PostgreSQL command and actual plan");
    }

    private static IEnumerable<JsonElement> Nodes(JsonElement node) =>
        node.TryGetProperty("Plans", out var children)
            ? new[] { node }.Concat(children.EnumerateArray().SelectMany(Nodes))
            : [node];

    private static string Property(JsonElement node, string name) =>
        node.TryGetProperty(name, out var value) ? value.ToString() : "";

    private static bool IsOneRowEffectiveTimestampSeek(JsonElement node) =>
        Property(node, "Node Type") == "Limit" &&
        Property(node, "Actual Rows") == "1" &&
        node.GetProperty("Plans").EnumerateArray().Any(scan =>
            Property(scan, "Index Name") == IndexName &&
            Property(scan, "Scan Direction") == "Backward" &&
            Property(scan, "Index Cond").Contains("\"AgentSessionId\" =", StringComparison.Ordinal) &&
            Property(scan, "Actual Loops") == "1" &&
            Property(scan, "Actual Rows") == "1");

    private static IEnumerable<string> TranscriptScans(JsonElement plan) =>
        Nodes(plan).Where(node => Property(node, "Relation Name") == "TranscriptEntries")
            .Select(node => $"{Property(node, "Node Type")} {Property(node, "Index Name")} " +
                $"(rows={Property(node, "Actual Rows")}, loops={Property(node, "Actual Loops")})");

    private sealed record SeedData(Guid HeavyId, Guid RulesId, Guid EmptyId, Guid MissingId, SessionStateSnapshot Expected);
    private sealed record CapturedQuery(string Sql, NpgsqlParameter[] Parameters);

    private sealed class QueryCapture : DbCommandInterceptor
    {
        public List<CapturedQuery> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("\"TranscriptEntries\"", StringComparison.Ordinal))
            {
                Commands.Add(new CapturedQuery(command.CommandText,
                    command.Parameters.Cast<NpgsqlParameter>().Select(parameter => parameter.Clone()).ToArray()));
            }
            return ValueTask.FromResult(result);
        }
    }
}
