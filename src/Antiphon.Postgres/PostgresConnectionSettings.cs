namespace Antiphon.Postgres;

public sealed class PostgresConnectionSettings
{
    public const string SectionName = "Postgres";
    public int IdleInTransactionTimeoutSeconds { get; set; } = 600;
    public int LockTimeoutSeconds { get; set; } = 20;
}
