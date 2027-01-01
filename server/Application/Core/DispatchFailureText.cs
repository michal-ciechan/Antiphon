namespace Antiphon.Server.Application.Services;

/// <summary>
/// Operator-visible text for an exception that becomes a dispatch failure.
/// CARD-0619: a <see cref="Exceptions.ValidationException"/> carries the refused
/// field on <c>Errors</c>, and <c>Message</c> is the generic sentence.
/// Lives in Core so the persistence stores that format a failure can share it.
/// </summary>
internal static class DispatchFailureText
{
    /// <summary>AgentTasks.FailureReason and AgentTaskEvents.Detail are varchar(4000).</summary>
    public const int FailureColumn = 4000;

    /// <summary>
    /// Room for the longest prefix in front of a detail:
    /// "Dispatch database retry limit reached after 3 attempts: " (56 chars).
    /// </summary>
    public const int DetailBudget = FailureColumn - 56;

    public static string Detail(Exception ex) => ex.Message;
}
