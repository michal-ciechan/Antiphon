namespace Antiphon.Server.Application.Exceptions;

/// <summary>
/// CARD-2445: a runner read on a started session stayed refused by the server's shared read limiter
/// or circuit after bounded retries. It is an <see cref="HttpRequestException"/>, so existing read
/// failure handling and <c>RestartFailurePolicy</c> (infrastructure) still apply, and its message
/// names the refusal instead of a process failure.
/// </summary>
public sealed class RunnerReadRefusedException(string read, string reason, int attempts, TimeSpan waited, Exception inner)
    : HttpRequestException(
        $"The session runner's {read} read was refused by the server's read limit ({reason}) {attempts} times over "
        + $"{waited.TotalSeconds:F1}s. The agent process was not observed to fail.",
        inner)
{
    public string Read { get; } = read;
    public string Reason { get; } = reason;
}
