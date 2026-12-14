namespace Antiphon.Server.Application.Exceptions;

/// <summary>
/// CARD-2445: a launch-time runner read (the capability probe that gates a launch) stayed refused by
/// the server's shared read limiter, its circuit or its deadline after bounded retries. Nothing was
/// sent to the runner, so no process exists: the queued launch retries, the way a busy workspace
/// admission does. A refused read is never evidence that the runner lacks a capability. CARD-2407: nor is
/// any other read without a capability answer (nothing listening, a 5xx, a broken or null body).
/// </summary>
public sealed class RunnerLaunchDeferredException(string read, string reason) : ServiceUnavailableException(
    $"The session runner's {read} read failed ({reason}) after bounded retries, so this launch was not sent and "
    + "will be retried. A failed read does not show that the runner lacks a capability.",
    ProblemCode, new HttpRequestException($"Runner {read} read refused: {reason}."), RetryAfter)
{
    public const string ProblemCode = "runner_read_refused";
    private const int RetryAfter = 2;

    public string Read { get; } = read;
    public string Reason { get; } = reason;

    internal static TimeSpan RetryDelay() => TimeSpan.FromMilliseconds(RetryAfter * 1000 + Random.Shared.Next(250, 751));
}
