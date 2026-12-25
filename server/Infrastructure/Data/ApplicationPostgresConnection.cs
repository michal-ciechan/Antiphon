using Antiphon.Postgres;
using Npgsql;
using Serilog;

namespace Antiphon.Server.Infrastructure.Data;

// CARD-1886. Application connections suppress JIT. Hangfire and database creation use
// the same connection safeguards without a JIT override.
public static class ApplicationPostgresConnection
{
    public const string JitOffOption = "-c jit=off";
    private static readonly string[] JitOptionNames = ["jit"];
    private static int _unappliedWarning;

    public static string? ApplyPolicy(string? connectionString, bool disableJit)
    {
        if (!disableJit || string.IsNullOrEmpty(connectionString))
            return connectionString;
        return SuppressJit(connectionString);
    }

    public static string SuppressJit(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        var original = builder.Options;
        ConfigureJit(builder, disableJit: true);
        return builder.Options == original ? connectionString : builder.ConnectionString;
    }

    internal static void ConfigureJit(NpgsqlConnectionStringBuilder builder, bool disableJit)
    {
        if (!disableJit)
            return;

        if (PostgresStartupOptions.TryAppend(builder.Options, JitOffOption, JitOptionNames, out var options))
        {
            builder.Options = options;
            return;
        }

        if (Interlocked.Exchange(ref _unappliedWarning, 1) == 0)
        {
            Log.Warning(
                "Postgres JIT suppression left startup Options unchanged because a trailing backslash would consume the appended separator.");
        }
    }
}
