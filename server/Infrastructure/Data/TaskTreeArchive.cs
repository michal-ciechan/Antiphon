using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>CARD-2896 S3. One step's rows in an archive: how many, and the SHA-256 (hex) of their text.</summary>
public sealed record TaskTreeArchiveEntry(int Rows, string Sha256);

/// <summary>
/// CARD-2896 S3. The rows of one task tree, step name to each row's <c>to_jsonb</c> text exactly as PostgreSQL gave it. A step
/// without rows is listed with none, so a restore knows the step existed when the tree was archived.
/// </summary>
public sealed class TaskTreeArchiveContent(Guid rootTaskId, IReadOnlyList<Guid> members, IReadOnlyDictionary<string, List<string>> rows)
{
    public Guid RootTaskId => rootTaskId;
    public IReadOnlyList<Guid> Members => members;
    public IReadOnlyDictionary<string, List<string>> Rows => rows;
    public int RowCount => rows.Values.Sum(r => r.Count);
    public long Bytes => rows.Values.Sum(list => list.Sum(row => (long)Encoding.UTF8.GetByteCount(row)));

    public IReadOnlyDictionary<string, TaskTreeArchiveEntry> Manifest() =>
        rows.ToDictionary(p => p.Key, p => TaskTreeArchive.Entry(p.Value), StringComparer.Ordinal);
}

/// <summary>
/// CARD-2896 S3. Reads, writes and checks task tree archives. It runs inside the caller's transaction: <see cref="ReadAsync"/>
/// locks every row it reads (FOR UPDATE), so the rows cannot change before the delete, and <see cref="WriteAsync"/> inserts the
/// archives and reads them back from the database before anything is deleted. Nothing here logs or throws row content: messages
/// name step names, ids, counts and sizes only.
/// </summary>
public static class TaskTreeArchive
{
    private sealed record StepRow(Guid? Member, string Row);
    private sealed record StoredArchive(Guid Id, string Manifest, byte[] Payload);

    /// <summary>
    /// The rows every step of <paramref name="steps"/> would remove or change for the trees of <paramref name="memberRoots"/> (member
    /// to root), grouped by tree. A row whose member is not one of them is an error: the plan selected something outside the batch.
    /// </summary>
    public static async Task<List<TaskTreeArchiveContent>> ReadAsync(AppDbContext db, IReadOnlyList<TaskTreeDeleteStep> steps,
        IReadOnlyDictionary<Guid, Guid> memberRoots, CancellationToken ct)
    {
        var roots = memberRoots.Values.Distinct().Order().ToArray();
        var rows = roots.ToDictionary(root => root,
            _ => steps.ToDictionary(s => s.Name, _ => new List<string>(), StringComparer.Ordinal));
        foreach (var step in steps)
        {
            var found = await db.Database.SqlQueryRaw<StepRow>(step.ReadSql, Parameters(memberRoots.Keys, roots)).ToListAsync(ct);
            foreach (var row in found)
            {
                if (row.Member is not Guid member || !memberRoots.TryGetValue(member, out var root))
                    throw new InvalidOperationException($"Task retention step {step.Name} read a row that belongs to no tree of the batch.");
                rows[root][step.Name].Add(row.Row);
            }
        }
        var membersByRoot = memberRoots.GroupBy(p => p.Value).ToDictionary(g => g.Key, g => g.Select(p => p.Key).Order().ToList());
        return roots.Select(root => new TaskTreeArchiveContent(root, membersByRoot[root], rows[root])).ToList();
    }

    /// <summary>
    /// Inserts one archive per tree, then reads every one back in a new statement, unzips it and checks each step's count and hash
    /// against what was read, both in the payload and in the stored manifest. Returns the archive ids by root.
    /// </summary>
    public static async Task<Dictionary<Guid, Guid>> WriteAsync(AppDbContext db, IReadOnlyList<TaskTreeArchiveContent> trees,
        string inventoryVersion, DateTime archivedAt, CancellationToken ct)
    {
        var migration = (await db.Database.GetAppliedMigrationsAsync(ct)).LastOrDefault() ?? "";
        var product = ProductVersion();
        var ids = new Dictionary<Guid, Guid>();
        foreach (var tree in trees)
        {
            var id = Guid.NewGuid();
            ids[tree.RootTaskId] = id;
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO "TaskRetentionArchives"
                    ("Id", "RootTaskId", "ArchivedAt", "MigrationId", "ProductVersion", "InventoryVersion", "Members", "Rows", "Manifest", "Payload")
                VALUES (@id, @root, @at, @migration, @product, @inventory, @members, @rows, @manifest::jsonb, @payload)
                """,
                [
                    new NpgsqlParameter("id", id), new NpgsqlParameter("root", tree.RootTaskId), new NpgsqlParameter("at", archivedAt),
                    new NpgsqlParameter("migration", migration), new NpgsqlParameter("product", product),
                    new NpgsqlParameter("inventory", inventoryVersion), new NpgsqlParameter("members", tree.Members.Count),
                    new NpgsqlParameter("rows", tree.RowCount), new NpgsqlParameter("manifest", JsonSerializer.Serialize(tree.Manifest())),
                    new NpgsqlParameter("payload", Compress(tree)),
                ], ct);
        }

        var stored = await db.Database.SqlQueryRaw<StoredArchive>(
                """SELECT "Id", "Manifest"::text AS "Manifest", "Payload" FROM "TaskRetentionArchives" WHERE "Id" = ANY(@ids)""",
                new NpgsqlParameter("ids", ids.Values.ToArray()))
            .ToDictionaryAsync(a => a.Id, ct);
        foreach (var tree in trees)
        {
            var id = ids[tree.RootTaskId];
            if (!stored.TryGetValue(id, out var archive))
                throw new InvalidOperationException($"Task retention archive {id} of tree {tree.RootTaskId} was not read back.");
            var expected = tree.Manifest();
            Same(expected, JsonSerializer.Deserialize<Dictionary<string, TaskTreeArchiveEntry>>(archive.Manifest)!, id, "manifest");
            Same(expected, Decompress(archive.Payload).ToDictionary(p => p.Key, p => Entry(p.Value), StringComparer.Ordinal), id, "payload");
        }
        return ids;
    }

    /// <summary>SHA-256 (hex, lower case) of the rows' text, sorted ordinally and joined by newlines, with the row count.</summary>
    public static TaskTreeArchiveEntry Entry(IEnumerable<string> rows)
    {
        var sorted = rows.Order(StringComparer.Ordinal).ToList();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', sorted)));
        return new(sorted.Count, Convert.ToHexString(hash).ToLowerInvariant());
    }

    /// <summary>The step name to row texts of a payload.</summary>
    public static Dictionary<string, List<string>> Decompress(byte[] payload)
    {
        using var input = new GZipStream(new MemoryStream(payload), CompressionMode.Decompress);
        return JsonSerializer.Deserialize<Dictionary<string, List<string>>>(input)
            ?? throw new InvalidOperationException("A task retention archive payload is empty.");
    }

    public static NpgsqlParameter[] Parameters(IEnumerable<Guid> members, IEnumerable<Guid> roots) =>
    [
        new(TaskTreeDeletePlan.MembersParameter.TrimStart('@'), members.ToArray()),
        new(TaskTreeDeletePlan.RootsParameter.TrimStart('@'), roots.ToArray()),
    ];

    private static byte[] Compress(TaskTreeArchiveContent tree)
    {
        using var output = new MemoryStream();
        using (var zip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            JsonSerializer.Serialize(zip, tree.Rows);
        return output.ToArray();
    }

    private static void Same(IReadOnlyDictionary<string, TaskTreeArchiveEntry> expected, IReadOnlyDictionary<string, TaskTreeArchiveEntry> actual,
        Guid archive, string part)
    {
        var differing = expected.Keys.Union(actual.Keys, StringComparer.Ordinal)
            .Where(step => !expected.TryGetValue(step, out var e) || !actual.TryGetValue(step, out var a) || e != a)
            .Order(StringComparer.Ordinal).ToList();
        if (differing.Count > 0)
            throw new TaskTreeArchiveMismatchException(
                $"Task retention archive {archive}: the {part} read back differs in {string.Join(", ", differing)}.");
    }

    private static string ProductVersion()
    {
        var version = typeof(TaskTreeArchive).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(TaskTreeArchive).Assembly.GetName().Version?.ToString() ?? "unknown";
        return version.Length <= 100 ? version : version[..100];
    }
}

/// <summary>CARD-2896 S3. What was archived, read back or deleted differs from what was read: the transaction must roll back.</summary>
public sealed class TaskTreeArchiveMismatchException(string message) : Exception(message);
