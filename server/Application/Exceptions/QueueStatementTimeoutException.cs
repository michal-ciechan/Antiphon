namespace Antiphon.Server.Application.Exceptions;

/// <summary>
/// CARD-1729 Phase 9: Postgres cancelled the statement (<c>57014</c>) while the caller's token was
/// still active. The distillation budget treats that as a deadline. A cancelled caller token still
/// surfaces as the original provider exception.
/// </summary>
public sealed class QueueStatementTimeoutException()
    : Exception("The queue statement exceeded its statement_timeout.");
