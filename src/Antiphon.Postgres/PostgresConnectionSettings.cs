namespace Antiphon.Postgres;

public sealed class PostgresConnectionSettings
{
    public const string SectionName = "Postgres";
    public const int DefaultSeedLockTimeoutSeconds = PostgresConnection.FallbackCommandTimeoutSeconds;
    public int IdleInTransactionTimeoutSeconds { get; set; } = 600;
    public int LockTimeoutSeconds { get; set; }
    public int SeedLockTimeoutSeconds { get; set; } = DefaultSeedLockTimeoutSeconds;

    // Schema changes use their own command budget. Runtime lock limits must not shorten it.
    public PostgresConnectionSettings ForMigrations() => new()
    {
        IdleInTransactionTimeoutSeconds = IdleInTransactionTimeoutSeconds,
        LockTimeoutSeconds = 0
    };
}
