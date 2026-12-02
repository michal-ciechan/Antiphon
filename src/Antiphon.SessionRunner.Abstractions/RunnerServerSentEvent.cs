namespace Antiphon.SessionRunner;

/// <summary>
/// One server-sent event from the runner's event hub. Moved verbatim out of <c>SessionRunnerRuntime.cs</c>
/// (Herdr extraction slice 8): the Herdr status push service reads the same stream.
/// </summary>
public sealed record RunnerServerSentEvent(string EventName, string Json);
