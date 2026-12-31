namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// The first eight hex characters of a task id are a closed range on the primary key.
/// PostgreSQL compares uuid values as RFC 4122 bytes, which matches that text order.
/// </summary>
internal static class TaskShortId
{
    public static (Guid First, Guid Last) Range(string prefix)
    {
        var first = Guid.Parse(prefix + "-0000-0000-0000-000000000000");
        var last = Guid.Parse(prefix + "-ffff-ffff-ffff-ffffffffffff");
        return (first, last);
    }
}
