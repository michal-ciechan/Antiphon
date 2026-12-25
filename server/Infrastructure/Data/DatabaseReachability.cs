using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-0570: tells a database outage apart from a defect for <c>ExceptionMiddleware</c>. A request may answer 503 "try
/// again" only when an attempt to open a database connection failed for an availability reason and no connection opened
/// in that request, so none of its commands reached the database. A failure after a connection opened (a command
/// timeout, a lost connection, a terminated session, a deadlock, a constraint) may follow a write and stays a 500.
/// Every <see cref="AppDbContext"/> registers <see cref="Interceptor"/>; it only records and never retries
/// (docs/resilience.md).
/// </summary>
public sealed class DatabaseReachability : DbConnectionInterceptor
{
    public static readonly DatabaseReachability Interceptor = new();

    private static readonly AsyncLocal<Request?> Current = new();

    private DatabaseReachability()
    {
    }

    /// <summary>Starts recording connection outcomes for the calling request's async flow.</summary>
    public static Request BeginRequest() => Current.Value = new Request();

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) => Opened();

    public override Task ConnectionOpenedAsync(
        DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Opened();
        return Task.CompletedTask;
    }

    public override void ConnectionFailed(DbConnection connection, ConnectionErrorEventData eventData) =>
        Failed(eventData.Exception);

    public override Task ConnectionFailedAsync(
        DbConnection connection, ConnectionErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Failed(eventData.Exception);
        return Task.CompletedTask;
    }

    private static void Opened()
    {
        if (Current.Value is { } request)
            request.Opened = true;
    }

    private static void Failed(Exception exception)
    {
        if (Current.Value is { } request && IsUnavailable(exception))
            request.Failure = exception; // the latest: a retried read rethrows its last attempt's failure
    }

    /// <summary>
    /// Server starting up or shutting down (57P03), too many connections (53300), a connection exception (08000, 08001,
    /// 08003, 08004, 08006), or a transport failure Npgsql marks transient (refused, reset, closed, timed out). A bad
    /// password, an unknown database or a protocol violation (08P01) is not an outage.
    /// </summary>
    private static bool IsUnavailable(Exception exception) => exception switch
    {
        PostgresException postgres => postgres.SqlState is "57P03" or "53300" or "08000" or "08001" or "08003" or "08004" or "08006",
        NpgsqlException npgsql => npgsql.IsTransient,
        _ => false,
    };

    public sealed class Request
    {
        internal volatile bool Opened;
        internal Exception? Failure;

        /// <summary>True when <paramref name="exception"/> carries this request's connect failure and no connection opened.</summary>
        public bool IsUnreachable(Exception exception)
        {
            if (Opened || Failure is null)
                return false;
            for (var current = exception; current is not null; current = current.InnerException)
            {
                if (ReferenceEquals(current, Failure))
                    return true;
            }

            return false;
        }
    }
}
