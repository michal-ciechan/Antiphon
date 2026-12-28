using System.Runtime.InteropServices;
using System.Text;
using Npgsql;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// Copies a frozen fixture tree and its database, replacing the token that names the fixture. It knows no world: the
/// post-land snapshot, <see cref="LandingHarnessSnapshot"/> and other fixtures with a template build on it.
/// </summary>
internal static class FixtureWorldCopy
{
    public const string EnvVar = "ANTIPHON_TEST_WORLD_SNAPSHOT";

    public static bool Enabled { get; } =
        !string.Equals(Environment.GetEnvironmentVariable(EnvVar)?.Trim(), "off", StringComparison.OrdinalIgnoreCase);

    // Cloned fixtures have a full schema, but only a few populated tables. An ordinary
    // heap without a main fork's worth of pages has no rows to rewrite. Keep tables
    // that may reach other heaps or have statement-level effects even if empty.
    private const string RewriteColumns = """
        WITH rewrite_tables AS MATERIALIZED (
          SELECT t.relname FROM pg_catalog.pg_class t
          WHERE t.relnamespace = 'public'::regnamespace
            AND t.relkind IN ('r', 'p')
            AND (t.relkind = 'p' OR t.relhasrules OR pg_catalog.pg_relation_size(t.oid) > 0
              OR EXISTS (SELECT 1 FROM pg_catalog.pg_inherits i WHERE i.inhparent = t.oid)
              OR EXISTS (SELECT 1 FROM pg_catalog.pg_trigger g WHERE g.tgrelid = t.oid AND NOT g.tgisinternal))
        )
        SELECT c.table_name, c.column_name, c.data_type
        FROM information_schema.columns c JOIN rewrite_tables t ON t.relname = c.table_name
        WHERE c.table_schema = 'public' AND c.is_generated = 'NEVER'
          AND c.data_type IN ('text', 'character varying', 'json', 'jsonb')
        """;

    /// <summary>Clones a frozen template database as <c>test_&lt;token&gt;</c>, replacing <paramref name="oldToken"/> with
    /// <paramref name="token"/> in every text/json column (shared with <see cref="LandingHarnessSnapshot"/>).</summary>
    internal static async Task<IsolatedTestSchema> CloneDatabaseAsync(string templateDatabase, string templateConnectionString,
        string oldToken, string token, params (string Old, string New)[] alsoReplace)
    {
        var template = (Database: templateDatabase, ConnectionString: templateConnectionString, Token: oldToken);
        var name = "test_" + token;
        await using var maintenance = new NpgsqlConnection(TestDbFixture.MaintenanceConnectionString);
        await maintenance.OpenAsync().ConfigureAwait(false);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await TestDbFixtureLifecycle.ExecuteNonQueryAsync(maintenance,
                    $"CREATE DATABASE {name} TEMPLATE {template.Database} STRATEGY FILE_COPY").ConfigureAwait(false);
                break;
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ObjectInUse && attempt < 5)
            {
                await TestDbFixtureLifecycle.TerminateBackendsAsync(maintenance, template.Database).ConfigureAwait(false);
                await Task.Delay(50 * attempt).ConfigureAwait(false);
            }
        }
        var connection = new NpgsqlConnectionStringBuilder(template.ConnectionString) { Database = name }.ConnectionString;
        await using (var db = new NpgsqlConnection(connection))
        {
            await db.OpenAsync().ConfigureAwait(false);
            // One round trip: every text/json column of every table, token replaced where present.
            await using var rewrite = new NpgsqlCommand($$"""
                DO $$
                DECLARE r record;
                BEGIN
                  FOR r IN {{RewriteColumns}}
                  LOOP
                    IF r.data_type IN ('json', 'jsonb') THEN
                      EXECUTE format('UPDATE public.%I SET %I = replace(%I::text, %L, %L)::%s WHERE %I::text ILIKE %L',
                        r.table_name, r.column_name, r.column_name, '{{template.Token}}', '{{token}}', r.data_type,
                        r.column_name, '%{{template.Token}}%');
                    ELSE
                      EXECUTE format('UPDATE public.%I SET %I = replace(replace(%I, %L, %L), %L, %L) WHERE %I ILIKE %L',
                        r.table_name, r.column_name, r.column_name, '{{template.Token}}', '{{token}}',
                        upper('{{template.Token}}'), '{{token}}', r.column_name, '%{{template.Token}}%');
                    END IF;
                  END LOOP;
                END $$;
                """, db);
            await rewrite.ExecuteNonQueryAsync().ConfigureAwait(false);
            // Values derived from the root that a text swap of the token cannot reach (a hash of a path), as exact pairs.
            foreach (var (old, @new) in alsoReplace)
            {
                await using var extra = new NpgsqlCommand($$"""
                    DO $$
                    DECLARE r record;
                    BEGIN
                      FOR r IN {{RewriteColumns}}
                      LOOP
                        IF r.data_type IN ('json', 'jsonb') THEN
                          EXECUTE format('UPDATE public.%I SET %I = replace(%I::text, %L, %L)::%s WHERE strpos(%I::text, %L) > 0',
                            r.table_name, r.column_name, r.column_name, '{{old}}', '{{@new}}', r.data_type, r.column_name, '{{old}}');
                        ELSE
                          EXECUTE format('UPDATE public.%I SET %I = replace(%I, %L, %L) WHERE strpos(%I, %L) > 0',
                            r.table_name, r.column_name, r.column_name, '{{old}}', '{{@new}}', r.column_name, '{{old}}');
                        END IF;
                      END LOOP;
                    END $$;
                    """, db);
                await extra.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
        }
        return new IsolatedTestSchema(name, connection, TestDbFixture.Lifecycle);
    }

    /// <summary>Freezes a world's database as a template: no pooled connection or backend may hold it open.</summary>
    internal static async Task FreezeDatabaseAsync(string connectionString)
    {
        NpgsqlConnection.ClearPool(new NpgsqlConnection(connectionString));
        var database = new NpgsqlConnectionStringBuilder(connectionString).Database!;
        await using var maintenance = new NpgsqlConnection(TestDbFixture.MaintenanceConnectionString);
        await maintenance.OpenAsync().ConfigureAwait(false);
        await TestDbFixtureLifecycle.TerminateBackendsAsync(maintenance, database).ConfigureAwait(false);
    }

    internal static void CopyTree(string from, string to, string oldToken, string newToken) =>
        CopyTree(from, to, Encoding.ASCII.GetBytes(oldToken), Encoding.ASCII.GetBytes(newToken));

    internal static bool IsPlainTree(string root) => !HasReparsePoint(root);

    internal static void DeleteTreeAtExit(string root) => AppDomain.CurrentDomain.ProcessExit += (_, _) => DeleteTree(root);

    /// <summary>Copies the tree, replacing the template token (same length) in every file but git's
    /// object store and index; read-only attributes are kept. Object files (loose objects and packs)
    /// are hard-linked where the platform allows, as <c>git clone --local</c> does: git writes a new
    /// object file and renames it into place, and never edits one in place.</summary>
    private static void CopyTree(string from, string to, byte[] oldToken, byte[] newToken)
    {
        foreach (var dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories).Prepend(from))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(from, file);
            var target = Path.Combine(to, relative);
            var parts = relative.Split(Path.DirectorySeparatorChar);
            var binary = parts.Contains("objects") || Path.GetFileName(file) == "index";
            if (binary)
            {
                if (!(IsImmutableObject(parts) && TryHardLink(file, target)))
                    File.Copy(file, target);
                continue;
            }
            var bytes = File.ReadAllBytes(file);
            if (ReplaceAll(bytes, oldToken, newToken))
            {
                File.WriteAllBytes(target, bytes);
                File.SetAttributes(target, File.GetAttributes(file));
                File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(file));
            }
            else File.Copy(file, target);
        }
    }

    /// <summary>objects/&lt;2 hex&gt;/&lt;38 hex&gt; or objects/pack/pack-*.{pack,idx,rev}; never objects/info.</summary>
    private static bool IsImmutableObject(string[] parts)
    {
        var at = Array.LastIndexOf(parts, "objects");
        if (at < 0 || at + 3 != parts.Length) return false;
        var (dir, name) = (parts[at + 1], parts[at + 2]);
        if (dir == "pack")
            return name.StartsWith("pack-", StringComparison.Ordinal)
                && (name.EndsWith(".pack", StringComparison.Ordinal) || name.EndsWith(".idx", StringComparison.Ordinal)
                    || name.EndsWith(".rev", StringComparison.Ordinal));
        return dir.Length == 2 && dir.All(Uri.IsHexDigit) && name.Length == 38 && name.All(Uri.IsHexDigit);
    }

    private static bool TryHardLink(string existing, string link) =>
        OperatingSystem.IsWindows() && CreateHardLinkW(link, existing, IntPtr.Zero);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string newFileName, string existingFileName, IntPtr securityAttributes);

    /// <summary>In-place same-length replacement, ignoring ASCII case of hex letters.</summary>
    private static bool ReplaceAll(byte[] bytes, byte[] from, byte[] to)
    {
        var changed = false;
        for (var i = 0; i + from.Length <= bytes.Length; i++)
        {
            var match = true;
            for (var j = 0; j < from.Length && match; j++)
                match = bytes[i + j] == from[j]
                    || from[j] is >= (byte)'a' and <= (byte)'f' && bytes[i + j] == from[j] - 0x20;
            if (!match) continue;
            Array.Copy(to, 0, bytes, i, to.Length);
            changed = true;
            i += from.Length - 1;
        }
        return changed;
    }

    private static bool HasReparsePoint(string root) =>
        new DirectoryInfo(root).EnumerateFileSystemInfos("*", SearchOption.AllDirectories)
            .Any(i => (i.Attributes & FileAttributes.ReparsePoint) != 0);

    internal static void DeleteTree(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return;
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(root, true);
        }
        catch (Exception) { /* best effort at process exit */ }
    }
}
