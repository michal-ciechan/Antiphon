namespace Antiphon.Postgres;

public sealed class PostgresConnectionSettings
{
    public const string SectionName = "Postgres";
    public int IdleInTransactionTimeoutSeconds { get; set; } = 600;
    public int LockTimeoutSeconds { get; set; }

    // Schema changes use their own command budget. Runtime lock limits must not shorten it.
    public PostgresConnectionSettings ForMigrations() => new()
    {
        IdleInTransactionTimeoutSeconds = IdleInTransactionTimeoutSeconds,
        LockTimeoutSeconds = 0
    };
}
