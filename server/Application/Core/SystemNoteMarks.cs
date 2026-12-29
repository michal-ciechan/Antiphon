namespace Antiphon.Server.Application.Core;

/// <summary>
/// How two System notes begin that carry no source and no key. CARD-2878 knows them by it: the note that a task waits for
/// its runner is current as long as that task is open, and a change of the standing instructions is told only once.
/// </summary>
internal static class SystemNoteMarks
{
    internal const string Task = "[task ";
    internal const string WaitsFor = " waits for ";
    internal const string PolicyDrift =
        "[System note from Antiphon: your standing instructions changed since you launched — ";

    internal static string RunnerWaitHeader(string shortId, string runner) => $"{Task}{shortId}{WaitsFor}{runner}]";
}
