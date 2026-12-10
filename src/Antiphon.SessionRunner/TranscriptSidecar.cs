using System.Text.Json;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>
/// The runner's own record of a session's transcript binding, at
/// <c>&lt;SessionLogPath&gt;/transcripts/&lt;sessionId:N&gt;.json</c>. Written at launch and updated on
/// every adopt or fork switch.
///
/// It exists because a restarted runner must re-tail a live session's transcript WITHOUT guessing:
/// the old code let a pre-existing, actively-written, cwd-matching file be adopted after 30s, and
/// on 2026-08-09 the busiest such file was the human operator's own conversation (CARD-0006). With
/// a sidecar the restart path needs no discovery at all — it re-opens the exact file it was
/// already reading — so that heuristic is deleted rather than tightened.
///
/// Separate from <c>PtyHostManifest</c> deliberately: the manifest is written by the HOST and
/// deliberately carries no runner-side extras.
/// </summary>
public sealed record TranscriptSidecar
{
    public int SchemaVersion { get; init; } = 1;
    public required Guid SessionId { get; init; }

    /// <summary>The session's working directory — what cwd matching (rule C2) compares against.</summary>
    public string? Cwd { get; init; }

    /// <summary>Value of the launch's <c>--name</c>, for the agent-name reject filter (rule C2b).</summary>
    public string? AgentName { get; init; }

    /// <summary>Child process start (rule C3's epoch). Survives runner restarts; the tailer's own start does not.</summary>
    public DateTime? ChildStartUtc { get; init; }

    /// <summary>When input first reached this session's child. Survives runner restarts for unbound-fault reporting.</summary>
    public DateTime? FirstInputAtUtc { get; init; }

    /// <summary>True when the launch was <c>--resume</c>/<c>--continue</c>: rule C3 is waived (copied history predates it).</summary>
    public bool ResumeLaunch { get; init; }

    /// <summary>
    /// CARD-2402 D-7: the Claude launch's own argv carried <c>--dangerously-skip-permissions</c>.
    /// An older sidecar omits it and reads false, so an attach never answers the bypass dialog for it.
    /// </summary>
    public bool PermissionBypassLaunch { get; init; }

    /// <summary>The exact bypass flag token (split on <c>=</c>); a longer token that contains it does not match.</summary>
    public static bool IsPermissionBypassLaunch(IReadOnlyList<string> args) =>
        Antiphon.Agents.Pty.ClaudeBlockingPromptDetector.IsPermissionBypassLaunch(args);

    /// <summary>The bound transcript, or null while the session has not produced one yet.</summary>
    public string? TranscriptPath { get; init; }

    /// <summary>
    /// Which tailer reads this session's transcript (see <c>TranscriptFormats</c>). Null means
    /// Claude — every sidecar written before Grok transcripts existed is a Claude one, so absence
    /// keeps its old meaning and a restart re-tails with the right machinery.
    /// </summary>
    public string? Format { get; init; }

    /// <summary>Provider process timezone captured at launch for local reset diagnostics.</summary>
    public string? ApiErrorTimeZoneId { get; init; }

    /// <summary>How it was bound — see <c>TranscriptBindMethods</c>.</summary>
    public string? How { get; init; }

    public DateTime UpdatedAtUtc { get; init; }
    public long? ResumeStartOffset { get; init; }
    public string? ResumePath { get; init; }
    public bool TaskHandoff { get; init; }
    public bool ChildExited { get; init; }
    public bool TaskSettled { get; init; }

    public IReadOnlyList<RunnerTaskConversation>? TaskConversations { get; init; }

    internal TranscriptSidecar WithTaskLaunch(RunnerLaunchRequest request, DateTime generation)
    {
        if (request.TaskLaunch is not { Attempt: > 0 } task || task.TaskId == Guid.Empty)
        {
            return this;
        }

        var launch = new RunnerTaskConversation(task.TaskId, task.Attempt, generation, Format ?? TranscriptFormats.Claude);
        var history = TaskConversations ?? [];
        if (!history.Any(row => row.LaunchGeneration == generation))
            history = [.. history, launch];
        return (this with { TaskConversations = history }).WithNativeConversation(generation);
    }

    internal TranscriptSidecar WithNativeConversation(DateTime generation)
    {
        if (TaskSettled || TranscriptPath is not { } path || TaskConversations is not { Count: > 0 } history
            || history[^1].LaunchGeneration != generation)
        {
            return this;
        }

        var launch = history[^1];
        if (launch.TranscriptPath == path && launch.RangeId is not null)
            return this;

        string? nativeId;
        if (launch.Format == TranscriptFormats.Codex)
        {
            nativeId = ICodexRunnerBackend.ReadRolloutSessionId(path);
        }
        else
        {
            nativeId = launch.Format == TranscriptFormats.Grok
                ? Path.GetFileName(Path.GetDirectoryName(path))
                : Path.GetFileNameWithoutExtension(path);
        }

        var start = ResumePath == path && ResumeStartOffset is { } offset ? offset
            : TaskHandoff || ResumeLaunch || history.Any(row => row.TranscriptPath == path)
                ? NativeTranscriptRanges.Length(path) : 0;
        var bound = launch with
        {
            NativeConversationId = nativeId, TranscriptPath = path, RangeId = Guid.NewGuid(),
            StartOffset = start, EndOffset = ChildExited ? NativeTranscriptRanges.Length(path) : null,
        };
        IReadOnlyList<RunnerTaskConversation> conversations = launch.TranscriptPath is null
            ? [.. history.Take(history.Count - 1), bound]
            : [.. SealOpenRange().TaskConversations!, bound];
        return this with { TaskConversations = conversations };
    }

    internal TranscriptSidecar SealOpenRange()
    {
        if (TaskConversations is not { Count: > 0 } rows || rows[^1] is not { EndOffset: null, TranscriptPath: { } path } last)
            return this;

        return this with { TaskConversations = [.. rows.Take(rows.Count - 1),
            last with { EndOffset = NativeTranscriptRanges.Length(path) ?? last.StartOffset ?? 0 }] };
    }

    internal TranscriptSidecar Handoff(RunnerTaskLaunch task, DateTime generation)
    {
        if (task.TaskId == Guid.Empty || task.Attempt < 1
            || TaskConversations is { Count: > 0 } previous
            && previous[^1] is var owner && owner.TaskId == task.TaskId
            && owner.Attempt == task.Attempt && owner.LaunchGeneration == generation)
            return this;

        var closed = SealOpenRange();
        var boundary = closed.TaskConversations is { Count: > 0 } rows
            && rows[^1].TranscriptPath == TranscriptPath
                ? rows[^1].EndOffset : NativeTranscriptRanges.Length(TranscriptPath);
        var next = new RunnerTaskConversation(task.TaskId, task.Attempt, generation, Format ?? TranscriptFormats.Claude);
        return (closed with
        {
            TaskConversations = [.. closed.TaskConversations ?? [], next],
            TaskHandoff = true, TaskSettled = false, ResumePath = TranscriptPath, ResumeStartOffset = boundary,
        }).WithNativeConversation(generation);
    }

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    public static string DirectoryFor(string sessionLogPath) => Path.Combine(sessionLogPath, "transcripts");

    public static string PathFor(string sessionLogPath, Guid sessionId) =>
        Path.Combine(DirectoryFor(sessionLogPath), $"{sessionId:N}.json");

    /// <summary>Temp + rename, so a concurrent restore never observes a torn file.</summary>
    public void SaveAtomic(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Options));
        File.Move(tmp, path, overwrite: true);
    }

    public static TranscriptSidecar? TryLoad(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<TranscriptSidecar>(File.ReadAllText(path), Options);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Every sidecar under a session-log root (the claim-restore sweep reads these).</summary>
    public static IEnumerable<TranscriptSidecar> LoadAll(string sessionLogPath)
    {
        var dir = DirectoryFor(sessionLogPath);
        if (!Directory.Exists(dir))
            yield break;

        string[] files;
        try { files = Directory.GetFiles(dir, "*.json"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }

        foreach (var file in files)
        {
            if (TryLoad(file) is { } sidecar && sidecar.SessionId != Guid.Empty)
                yield return sidecar;
        }
    }
}
