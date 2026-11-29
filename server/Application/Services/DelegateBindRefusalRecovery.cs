using Antiphon.Server.Application.Interfaces;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0085: positive-only evidence that a delegated task whose session ingested nothing still
/// did the work. Called from the delivery watchdog / dead-session sweep immediately before they
/// would write Failed on an empty <c>TranscriptEntries</c> table. Does not bind a transcript,
/// does not ingest, and does not change C1–C4.
/// </summary>
public sealed class DelegateBindRefusalRecovery
{
    /// <summary>Same slack <c>TranscriptTailer.EpochOk</c> uses for rule C3.</summary>
    internal static readonly TimeSpan EpochSkewSlack = TimeSpan.FromSeconds(2);

    private const int CommitLimit = 50;

    /// <summary>
    /// Card identifiers only — the same shape <see cref="IGitWorkspace.ListCommitsByGrepAsync"/>
    /// greps for. Generic Goal prose is not a needle.
    /// </summary>
    private static readonly Regex CardId = new(
        @"CARD-\d+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly IGitWorkspace _git;
    private readonly ILogger<DelegateBindRefusalRecovery> _logger;
    private readonly string _projectsRoot;

    public DelegateBindRefusalRecovery(
        IGitWorkspace git,
        ILogger<DelegateBindRefusalRecovery> logger,
        IOptions<DelegateBindRefusalRecoverySettings>? settings = null)
    {
        _git = git;
        _logger = logger;
        _projectsRoot = ResolveProjectsRoot(settings?.Value.ClaudeProjectsRoot);
    }

    /// <summary>
    /// Either arm is enough for <see cref="DelegateBindRefusalScan.Recovery"/>. A file that
    /// carries this task's brief and no closing <c>done</c> report is
    /// <see cref="DelegateBindRefusalScan.UnreportedJsonlPath"/> — evidence the delegate is
    /// working unbound, never evidence of completion (CARD-0551).
    ///
    /// <para>CARD-0657: a runner-bound task's work and transcript are on the runner, so neither arm
    /// above can see them from this box. Its third arm is <paramref name="heldReport"/>, the
    /// delegate's own <c>done</c> report as this server already received it
    /// (<see cref="ReadHeldDoneReportAsync"/>). It is ignored for every other task.</para>
    /// </summary>
    public async Task<DelegateBindRefusalScan> TryFindAsync(
        AgentTask task, AgentSession? session, IReadOnlySet<Guid> knownSessionIds, CancellationToken ct,
        string? heldReport = null)
    {
        IReadOnlyList<string> commits = task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly
            ? [] : await TryGitAsync(task, ct);
        var (reportedJsonl, unreportedJsonl) = task.DesktopWorkspaceKind == DesktopWorkspaceKind.RefOnly
            ? (null, (string?)null) : TryScanJsonl(task, session, knownSessionIds);
        var held = RemoteWorkspaceService.IsEligible(task) && IsDoneReport(task.Id, heldReport) ? heldReport : null;

        DelegateBindRefusalEvidence? recovery = null;
        if (commits.Count > 0 || reportedJsonl is not null || held is not null)
            recovery = new DelegateBindRefusalEvidence(commits, reportedJsonl?.Path, reportedJsonl?.Report, held);

        return new DelegateBindRefusalScan(recovery, unreportedJsonl);
    }

    /// <summary>
    /// CARD-0657: the delegate's own closing <c>done</c> report for a runner-bound task, as this
    /// server already holds it — the newest assistant text on the task's session since dispatch
    /// whose last line is this task's <c>done</c> token (the rule the completion path settles on).
    /// The runner's transcript reaches the server through the session stream and the watchdog's
    /// pull; the desktop checkout and the desktop's Claude folder never see a runner's work.
    /// Null for any other task. Read-only.
    /// </summary>
    internal static async Task<string?> ReadHeldDoneReportAsync(
        AppDbContext db, AgentTask task, Guid sessionId, CancellationToken ct)
    {
        if (!RemoteWorkspaceService.IsEligible(task))
            return null;

        var dispatchedAt = task.DispatchedAt;
        var token = "[antiphon-report:" + DelegationReportFormatter.Short(task.Id);
        var texts = await db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId
                && t.Kind == TranscriptKinds.AssistantText
                && t.IsApiError != true
                && (dispatchedAt == null || t.Timestamp == null || t.Timestamp > dispatchedAt)
                && t.Text != null && t.Text.Contains(token))
            .OrderByDescending(t => t.Sequence)
            .Select(t => t.Text!)
            .Take(HeldReportScanLimit)
            .ToListAsync(ct);
        return texts.FirstOrDefault(text => IsDoneReport(task.Id, text));
    }

    private const int HeldReportScanLimit = 20;

    /// <summary>The same closing-line rule <see cref="MatchJsonl"/> and settlement use.</summary>
    private static bool IsDoneReport(Guid taskId, string? text) =>
        DelegationReportFormatter.TryFindReportToken(taskId, text, out var verdict)
        && string.Equals(verdict, "done", StringComparison.Ordinal);

    private async Task<IReadOnlyList<string>> TryGitAsync(AgentTask task, CancellationToken ct)
    {
        var directory = task.WorktreePath ?? task.WorkingDirectory;
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return [];
        if (!await _git.IsRepositoryAsync(directory, ct))
            return [];

        IReadOnlyList<string>? lines;
        var worktree = task.Workspace == WorkspaceMode.Worktree
            && task.WorktreeBranch is { Length: > 0 }
            && task.MergeTargetRef is { Length: > 0 };

        // Same LogOnelineAsync reads DelegateCheckProbe.GatherGitAsync already uses.
        // null from git means "could not ask", not "no commits" — that is not evidence.
        if (worktree)
        {
            lines = await _git.LogOnelineAsync(
                directory, task.MergeTargetRef, task.WorktreeBranch!, CommitLimit, since: null, ct);
            if (lines is null)
                return [];
            // The branch is the task's: any commit counts.
            return [.. lines.Select(ParseSha).Where(s => s.Length > 0)];
        }

        lines = await _git.LogOnelineAsync(
            directory, from: null, to: "HEAD", CommitLimit, task.DispatchedAt, ct);
        if (lines is null)
            return [];

        var needles = DistinctiveNeedles(task);
        if (needles.Count == 0)
            return [];

        return [.. lines
            .Where(line => needles.Any(n => n.IsMatch(line)))
            .Select(ParseSha)
            .Where(s => s.Length > 0)];
    }

    private ((string Path, string Report)? Reported, string? Unreported) TryScanJsonl(
        AgentTask task, AgentSession? session, IReadOnlySet<Guid> knownSessionIds)
    {
        // This root contains Claude Code transcripts only. A hit for any other tool is therefore
        // wrong-tool evidence, while the tool-agnostic git arm above remains available to all.
        if (task.AgentKind != AgentKind.ClaudeCode)
            return (null, null);

        // C3 cannot be evaluated without a start time; recovering from a file we cannot date is
        // how the 2026-08-09 operator-collision would come back.
        if (session?.StartedAt is not { } startedAt)
            return (null, null);

        var cwd = session.Cwd;
        if (string.IsNullOrWhiteSpace(cwd))
            return (null, null);

        var needles = JsonlNeedles(task);
        if (needles.Count == 0)
            return (null, null);

        if (!Directory.Exists(_projectsRoot))
            return (null, null);

        string? unreported = null;
        foreach (var file in EnumerateCandidates(cwd))
        {
            try
            {
                // Claude launches its sessions with AgentSessionId as the transcript filename.
                // A known session other than this task's is categorically somebody else's work.
                if (IsAnotherSessionTranscript(file, task.AgentSessionId, knownSessionIds))
                    continue;

                var match = MatchJsonl(file, cwd, startedAt, needles, task.Id, out var report);
                if (match == JsonlMatchKind.Reported && report is not null)
                    return ((file, report), unreported);
                if (match == JsonlMatchKind.Unreported && unreported is null)
                    unreported = file;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _logger.LogDebug(ex, "CARD-0085: skipped unreadable transcript {Path}", file);
            }
        }

        return (null, unreported);
    }

    private IEnumerable<string> EnumerateCandidates(string cwd)
    {
        // Prefer Claude's encoded project dir so a production sweep does not walk every
        // conversation on the box. Fall back to a recursive walk only when that dir is missing
        // (encoding drift); C2 still has to match before any later record is treated as evidence.
        var encoded = Path.Combine(_projectsRoot, EncodeClaudeProjectDir(cwd));
        if (Directory.Exists(encoded))
            return Directory.EnumerateFiles(encoded, "*.jsonl", SearchOption.TopDirectoryOnly);

        try
        {
            return Directory.EnumerateFiles(_projectsRoot, "*.jsonl", SearchOption.AllDirectories);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "CARD-0085: cannot enumerate {Root}", _projectsRoot);
            return [];
        }
    }

    /// <summary>
    /// C2 then C3 then a distinctive-needle search of submitted-input records (a <c>user</c>
    /// record, or an <c>attachment</c> whose <c>attachment.type</c> is <c>queued_command</c>).
    /// A C3 refusal stops the read — using that file would undermine CARD-0006. A brief match
    /// is identity only (CARD-0551): the file recovers only when a later assistant record's
    /// <c>text</c> blocks end with this task's <c>[antiphon-report:&lt;id&gt; done]</c> line.
    /// </summary>
    internal static bool TryMatchJsonl(
        string path, string sessionCwd, DateTime startedAt, IReadOnlyList<Needle> needles, Guid taskId) =>
        MatchJsonl(path, sessionCwd, startedAt, needles, taskId, out _) == JsonlMatchKind.Reported;

    /// <param name="report">CARD-0657: when Reported, the text of exactly the assistant record this
    /// match accepted, behind the same C2/C3/brief gates. Null otherwise.</param>
    internal static JsonlMatchKind MatchJsonl(
        string path, string sessionCwd, DateTime startedAt, IReadOnlyList<Needle> needles, Guid taskId,
        out string? report)
    {
        report = null;
        using var reader = new StreamReader(path);
        string? cwd = null;
        DateTimeOffset? firstTimestamp = null;
        var briefSeen = false;
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0)
                continue;

            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { continue; }

            var isUserRecord = false;
            string? assistantText = null;
            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    continue;

                // CARD-0135 S4: a drained queued_command's attachment.prompt is verbatim
                // submitted input — the same evidence class as a user record's content.
                // CARD-0127's tightenings stay: C1 another-known-session, C2 cwd, C3 first
                // timestamp, JsonlNeedles marker-or-bounded-short-id. An assistant record
                // quoting a marker still does not count.
                isUserRecord = root.TryGetProperty("type", out var typeEl)
                    && typeEl.ValueKind == JsonValueKind.String
                    && IsSubmittedInputRecord(typeEl.GetString(), root);

                if (cwd is null
                    && root.TryGetProperty("cwd", out var cwdEl)
                    && cwdEl.ValueKind == JsonValueKind.String)
                {
                    cwd = cwdEl.GetString();
                    // C2: no match → skip (never read past the lead).
                    if (!CwdMatches(cwd, sessionCwd))
                        return JsonlMatchKind.None;
                }

                if (firstTimestamp is null
                    && root.TryGetProperty("timestamp", out var tsEl)
                    && tsEl.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(
                        tsEl.GetString(), CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out var parsed))
                {
                    firstTimestamp = parsed;
                    // C3: first timestamped record predating the session is the operator-collision.
                    if (parsed.UtcDateTime < startedAt.ToUniversalTime() - EpochSkewSlack)
                        return JsonlMatchKind.None;
                }

                assistantText = ConcatenateAssistantTextBlocks(root);
            }

            // C2 must have matched (or we have not seen a cwd yet — keep scanning the lead).
            if (cwd is not null && isUserRecord && needles.Any(n => n.IsMatch(line)))
                briefSeen = true;

            if (briefSeen
                && assistantText is not null
                && DelegationReportFormatter.TryFindReportToken(taskId, assistantText, out var verdict)
                && string.Equals(verdict, "done", StringComparison.Ordinal))
            {
                report = assistantText;
                return JsonlMatchKind.Reported;
            }
        }

        return briefSeen ? JsonlMatchKind.Unreported : JsonlMatchKind.None;
    }

    /// <summary>
    /// Same extraction <c>TranscriptNormalizer.FromAssistant</c> uses: concatenated
    /// <c>message.content[]</c> blocks of <c>type:"text"</c>, joined with LF. Thinking and
    /// <c>tool_use</c> blocks are ignored — a report written through the Write tool is not a
    /// closing line.
    /// </summary>
    private static string? ConcatenateAssistantTextBlocks(JsonElement root)
    {
        if (!root.TryGetProperty("type", out var typeEl)
            || typeEl.ValueKind != JsonValueKind.String
            || !string.Equals(typeEl.GetString(), "assistant", StringComparison.Ordinal))
        {
            return null;
        }

        if (!root.TryGetProperty("message", out var message)
            || message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("content", out var content)
            || content.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        List<string>? parts = null;
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object)
                continue;
            if (!block.TryGetProperty("type", out var blockType)
                || blockType.ValueKind != JsonValueKind.String
                || !string.Equals(blockType.GetString(), "text", StringComparison.Ordinal))
            {
                continue;
            }

            if (!block.TryGetProperty("text", out var textEl) || textEl.ValueKind != JsonValueKind.String)
                continue;
            (parts ??= []).Add(textEl.GetString() ?? "");
        }

        return parts is null ? null : string.Join("\n", parts);
    }

    /// <summary>
    /// Verbatim submitted input: a typed <c>user</c> record, or a drained composer-queue
    /// <c>queued_command</c> attachment whose <c>prompt</c> is the body that reached the model.
    /// Assistant records quoting a marker stay out — that is the CARD-0127 exclusion.
    /// </summary>
    private static bool IsSubmittedInputRecord(string? type, JsonElement root)
    {
        if (string.Equals(type, "user", StringComparison.Ordinal))
            return true;
        if (!string.Equals(type, "attachment", StringComparison.Ordinal))
            return false;
        return root.TryGetProperty("attachment", out var attachment)
            && attachment.ValueKind == JsonValueKind.Object
            && attachment.TryGetProperty("type", out var attachmentType)
            && attachmentType.ValueKind == JsonValueKind.String
            && string.Equals(attachmentType.GetString(), "queued_command", StringComparison.Ordinal);
    }

    internal static IReadOnlyList<Needle> DistinctiveNeedles(AgentTask task)
    {
        var list = new List<Needle>(4);
        var shortId = DelegationReportFormatter.Short(task.Id);
        list.Add(Needle.Bounded(shortId));
        list.Add(Needle.Literal(DelegationReportFormatter.TaskMarker(task.Id)));

        foreach (var source in new[] { task.Title, task.Goal })
        {
            if (string.IsNullOrWhiteSpace(source))
                continue;
            foreach (Match m in CardId.Matches(source))
                list.Add(Needle.Card(m.Value));
        }

        return list;
    }

    internal static IReadOnlyList<Needle> JsonlNeedles(AgentTask task) =>
    [
        Needle.Bounded(DelegationReportFormatter.Short(task.Id)),
        Needle.Literal(DelegationReportFormatter.TaskMarker(task.Id)),
    ];

    private static bool IsAnotherSessionTranscript(
        string path, Guid? ownSessionId, IReadOnlySet<Guid> knownSessionIds) =>
        Guid.TryParse(Path.GetFileNameWithoutExtension(path), out var candidateSessionId)
        && candidateSessionId != ownSessionId
        && knownSessionIds.Contains(candidateSessionId);

    /// <summary>Claude's per-cwd project folder: every non-alphanumeric character becomes '-'.</summary>
    internal static string EncodeClaudeProjectDir(string cwd)
    {
        var chars = cwd.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (!char.IsAsciiLetterOrDigit(chars[i]))
                chars[i] = '-';
        }
        return new string(chars);
    }

    internal static bool CwdMatches(string? candidateCwd, string sessionCwd)
    {
        if (string.IsNullOrWhiteSpace(candidateCwd) || string.IsNullOrWhiteSpace(sessionCwd))
            return false;
        try
        {
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return string.Equals(
                Path.GetFullPath(candidateCwd), Path.GetFullPath(sessionCwd), comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string ParseSha(string oneline)
    {
        var span = oneline.AsSpan().Trim();
        var space = span.IndexOf(' ');
        return space < 0 ? span.ToString() : span[..space].ToString();
    }

    private static string ResolveProjectsRoot(string? injected)
    {
        if (!string.IsNullOrWhiteSpace(injected))
            return injected;
        var configDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        var root = !string.IsNullOrWhiteSpace(configDir)
            ? configDir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        return Path.Combine(root, "projects");
    }

    /// <summary>A distinctive token the recovery scan will accept as "this is our task".</summary>
    internal readonly struct Needle
    {
        private readonly Regex _regex;

        private Needle(Regex regex) => _regex = regex;

        public bool IsMatch(string text) => _regex.IsMatch(text);

        /// <summary>The <c>[antiphon-task:…]</c> marker, taken literally.</summary>
        public static Needle Literal(string value) =>
            new(new Regex(Regex.Escape(value), RegexOptions.CultureInvariant | RegexOptions.Compiled));

        /// <summary>
        /// Same anchored rule <see cref="IGitWorkspace.ListCommitsByGrepAsync"/> uses so
        /// <c>CARD-0083</c> does not hit <c>CARD-00830</c>.
        /// </summary>
        public static Needle Card(string cardId) =>
            new(new Regex(
                $@"(^|[^A-Za-z0-9]){Regex.Escape(cardId)}([^0-9]|$)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled));

        /// <summary>8-hex short id, bounded so it cannot match a longer guid fragment.</summary>
        public static Needle Bounded(string shortId) =>
            new(new Regex(
                $@"(^|[^A-Za-z0-9]){Regex.Escape(shortId)}([^A-Za-z0-9]|$)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled));
    }
}

/// <summary>Positive evidence that a bind-refused session still produced the task's work.</summary>
/// <param name="JsonlReport">CARD-0657: the text of the transcript record the JSONL arm accepted.</param>
/// <param name="HeldReport">CARD-0657: a runner-bound task's own <c>done</c> report as the server
/// already received it (<see cref="DelegateBindRefusalRecovery.ReadHeldDoneReportAsync"/>).</param>
public sealed record DelegateBindRefusalEvidence(
    IReadOnlyList<string> Commits,
    string? JsonlPath,
    string? JsonlReport = null,
    string? HeldReport = null)
{
    public string Describe()
    {
        var bits = new List<string>();
        if (Commits.Count > 0)
            bits.Add("commit " + string.Join(", ", Commits.Take(5)));
        if (JsonlPath is { } path)
            bits.Add("transcript file " + path + " (reported done)");
        if (HeldReport is not null)
            bits.Add("the delegate's own done report as received by the server");
        return bits.Count == 0 ? "unknown evidence" : string.Join("; ", bits);
    }

    private static readonly Regex FullSha = new(
        @"(?<![0-9A-Fa-f])[0-9A-Fa-f]{40}(?![0-9A-Fa-f])",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// CARD-0657: every commit this correlated evidence names — each full 40-hex SHA in the
    /// delegate's own <c>done</c> report text (held by the server, or the accepted transcript
    /// record). Abbreviations, and the git arm's <c>--oneline</c> ids read from this box's
    /// checkout, never name a runner's pushed tip.
    /// </summary>
    public IReadOnlyList<string> NamedCommits() =>
        [.. new[] { HeldReport, JsonlReport }
            .OfType<string>()
            .SelectMany(report => FullSha.Matches(report).Select(m => m.Value.ToLowerInvariant()))
            .Distinct(StringComparer.Ordinal)];
}

/// <summary>
/// Result of scanning git and JSONL for bind-refusal evidence (CARD-0551).
/// <see cref="Recovery"/> is set when commits exist or a later assistant record reported
/// <c>done</c>. <see cref="UnreportedJsonlPath"/> is the first file that passed C1–C3 and the
/// brief match but had no closing <c>done</c> report.
/// </summary>
public sealed record DelegateBindRefusalScan(
    DelegateBindRefusalEvidence? Recovery,
    string? UnreportedJsonlPath);

public enum BindRefusalOutcome
{
    NoEvidence,
    Recovered,
    UnreportedActivity,
}

public sealed record BindRefusalResult(BindRefusalOutcome Outcome, string? UnreportedJsonlPath)
{
    public static BindRefusalResult None { get; } = new(BindRefusalOutcome.NoEvidence, null);
}

internal enum JsonlMatchKind
{
    None,
    Unreported,
    Reported,
}

/// <summary>
/// Test seam for <see cref="DelegateBindRefusalRecovery"/>. Production leaves
/// <see cref="ClaudeProjectsRoot"/> null so the helper uses <c>CLAUDE_CONFIG_DIR</c> /
/// <c>~/.claude/projects</c> — the same default the tailer uses.
/// </summary>
public sealed class DelegateBindRefusalRecoverySettings
{
    /// <summary>Override Claude's projects root so tests do not mutate <c>CLAUDE_CONFIG_DIR</c>.</summary>
    public string? ClaudeProjectsRoot { get; set; }
}
