using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Antiphon.Review.Artifacts.Postgres;

public sealed class PostgresReviewArtifactStore(Func<NpgsqlConnection> createConnection, ReviewArtifactSettings settings,
    TimeProvider time, ILogger<PostgresReviewArtifactStore> logger, Func<ReviewArtifactSettings>? current = null) : IReviewArtifactStore
{
    private const string Scope = """
        "RunId" = @run AND "ExecutionId" = @execution AND "Iteration" = @iteration
        """;
    private const string PartKey = Scope + """
         AND "Attempt" = @attempt AND "Part" = @part
        """;
    private const string Fresh = """
         AND "LastWrittenAt" >= @cutoff
        """;

    public bool Enabled => true;
    public int MaxBytes => Math.Min(Limits.EffectiveMaxBytes, 256 * 1024);
    private DateTimeOffset Cutoff => time.GetUtcNow().AddDays(-Limits.EffectiveRetentionDays);

    /// <summary>CARD-2494: the size and retention limits come from the live settings when given, read per use.</summary>
    private ReviewArtifactSettings Limits => current?.Invoke() ?? settings;

    public async Task WriteAsync(ReviewArtifactLocation location, int attempt, string part, string text, CancellationToken ct)
    {
        if (attempt < 1 || !ReviewArtifactFormat.ValidPart(part))
            return;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var body = new MemoryStream();
            await ReviewArtifactFormat.WriteGzipAsync(body, text, MaxBytes, budget.Token);
            await using var connection = createConnection();
            await connection.OpenAsync(budget.Token);
            await using var command = Scoped(connection, location, """
                INSERT INTO "ReviewArtifactBlobs" ("RunId", "ExecutionId", "Iteration", "Attempt", "Part",
                    "Body", "CreatedAt", "LastWrittenAt")
                VALUES (@run, @execution, @iteration, @attempt, @part, @body, @written, @written)
                ON CONFLICT ("RunId", "ExecutionId", "Iteration", "Attempt", "Part")
                DO UPDATE SET "Body" = EXCLUDED."Body", "LastWrittenAt" = EXCLUDED."LastWrittenAt"
                """);
            BindPart(command, attempt, part);
            command.Parameters.AddWithValue("body", body.ToArray());
            command.Parameters.AddWithValue("written", time.GetUtcNow().UtcDateTime);
            await command.ExecuteNonQueryAsync(budget.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is NpgsqlException or IOException or OperationCanceledException)
        {
            logger.LogWarning("Could not write review artifact for {ExecutionId}: {ErrorType}", location.ExecutionId, ex.GetType().Name);
        }
    }

    public async Task<IReadOnlyList<ReviewArtifactPart>> ListAsync(ReviewArtifactLocation location, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        await using var connection = createConnection();
        await connection.OpenAsync(budget.Token);
        await using var command = Scoped(connection, location,
            """SELECT "Attempt", "Part" FROM "ReviewArtifactBlobs" WHERE """ + " " + Scope + Fresh + """ ORDER BY "Attempt", "Part" """);
        command.Parameters.AddWithValue("cutoff", Cutoff.UtcDateTime);
        await using var reader = await command.ExecuteReaderAsync(budget.Token);
        var parts = new List<ReviewArtifactPart>();
        while (await reader.ReadAsync(budget.Token))
            parts.Add(new(reader.GetInt32(0), reader.GetString(1)));
        return parts;
    }

    public async Task<string?> ReadAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct)
    {
        if (attempt < 1 || !ReviewArtifactFormat.ValidPart(part))
            return null;
        await using var connection = createConnection();
        await connection.OpenAsync(ct);
        await using var command = Scoped(connection, location,
            """SELECT "Body" FROM "ReviewArtifactBlobs" WHERE """ + " " + PartKey + Fresh);
        BindPart(command, attempt, part);
        command.Parameters.AddWithValue("cutoff", Cutoff.UtcDateTime);
        if (await command.ExecuteScalarAsync(ct) is not byte[] body)
            return null;
        using var compressed = new MemoryStream(body, writable: false);
        return await ReviewArtifactFormat.ReadGzipAsync(compressed, ct);
    }

    public async Task DeleteAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct)
    {
        if (attempt < 1 || !ReviewArtifactFormat.ValidPart(part))
            return;
        await using var connection = createConnection();
        await connection.OpenAsync(ct);
        await using var command = Scoped(connection, location, """DELETE FROM "ReviewArtifactBlobs" WHERE """ + " " + PartKey);
        BindPart(command, attempt, part);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct)
    {
        await using var connection = createConnection();
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(
            """DELETE FROM "ReviewArtifactBlobs" WHERE "LastWrittenAt" < @cutoff""", connection);
        command.Parameters.AddWithValue("cutoff", cutoff.UtcDateTime);
        return await command.ExecuteNonQueryAsync(ct);
    }

    // GitHub #134: the run-aware pruner. Rows are grouped and deleted by their RunId column only.
    public bool CanPrune => true;

    public async Task<ReviewArtifactInventory> InventoryAsync(CancellationToken ct)
    {
        await using var connection = createConnection();
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand("""
            SELECT "RunId", min("CreatedAt"), max("LastWrittenAt"), count(*)::int, coalesce(sum(octet_length("Body")), 0)::bigint
            FROM "ReviewArtifactBlobs" GROUP BY "RunId"
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var runs = new List<ReviewArtifactRunUsage>();
        while (await reader.ReadAsync(ct))
            runs.Add(new(reader.GetGuid(0), DateOnly.FromDateTime(reader.GetDateTime(1)),
                DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc), reader.GetInt64(4), reader.GetInt32(3)));
        return new ReviewArtifactInventory(runs.OrderBy(run => run.OldestDate).ToArray());
    }

    public async Task<IReadOnlyList<ReviewArtifactRunDeletion>> DeleteRunsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken ct)
    {
        var ids = runIds.Distinct().ToArray();
        var results = new List<ReviewArtifactRunDeletion>(ids.Length);
        foreach (var id in ids)
        {
            // One statement per run (pooled connections), so a failure on one run is reported on it and the rest still go.
            try
            {
                await using var connection = createConnection();
                await connection.OpenAsync(ct);
                await using var command = new NpgsqlCommand("""
                    WITH deleted AS (DELETE FROM "ReviewArtifactBlobs" WHERE "RunId" = @run RETURNING octet_length("Body") AS size)
                    SELECT count(*)::int, coalesce(sum(size), 0)::bigint FROM deleted
                    """, connection);
                command.Parameters.AddWithValue("run", id);
                await using var reader = await command.ExecuteReaderAsync(ct);
                results.Add(await reader.ReadAsync(ct) ? new(id, reader.GetInt32(0), reader.GetInt64(1)) : new(id, 0, 0));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is NpgsqlException or IOException or InvalidOperationException)
            {
                logger.LogWarning("Could not prune review artifacts of run {RunId}: {ErrorType}", id, ex.GetType().Name);
                results.Add(new(id, 0, 0, Error: ex.GetType().Name));
            }
        }
        return results;
    }

    private static NpgsqlCommand Scoped(NpgsqlConnection connection, ReviewArtifactLocation location, string sql)
    {
        var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("run", location.RunId);
        command.Parameters.AddWithValue("execution", location.ExecutionId);
        command.Parameters.AddWithValue("iteration", location.Iteration);
        return command;
    }

    private static void BindPart(NpgsqlCommand command, int attempt, string part)
    {
        command.Parameters.AddWithValue("attempt", attempt);
        command.Parameters.AddWithValue("part", part);
    }
}
