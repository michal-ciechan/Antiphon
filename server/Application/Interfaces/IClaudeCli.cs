namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// One-shot <c>claude -p</c> (review engine design 7.2): one prompt on stdin, one JSON result on stdout,
/// on the local Claude Code sign-in (never <c>--bare</c>, which disables it). The implementation is
/// <c>Infrastructure/Review/ClaudeCliProcess</c>; the seam lets tests answer without a process.
/// </summary>
public interface IClaudeCli
{
    /// <summary>
    /// Runs <c>claude -p</c> once. Throws <see cref="ClaudeCliException"/> for launch or authentication
    /// failures, a non-zero exit, an <c>is_error</c> result, unparseable output or the request's timeout,
    /// and <see cref="OperationCanceledException"/> when <paramref name="ct"/> is cancelled (also killed).
    /// </summary>
    Task<ClaudeCliResult> RunAsync(ClaudeCliRequest request, CancellationToken ct);
}

/// <summary>
/// GitHub #118: the version a CLI profile's executable reports, before any call, so the model-call cache can key a CLI
/// call on it. Null when the profile is refused or the version cannot be read; the cache then does not key the call.
/// </summary>
public interface IClaudeCliVersionProbe
{
    Task<string?> VersionAsync(string? profile, CancellationToken ct);
}

/// <summary>A probe that knows no version: a CLI call is then never keyed, so never cached.</summary>
public sealed class NoClaudeCliVersionProbe : IClaudeCliVersionProbe
{
    public static readonly NoClaudeCliVersionProbe Instance = new();

    public Task<string?> VersionAsync(string? profile, CancellationToken ct) => Task.FromResult<string?>(null);
}

/// <summary>
/// One call. <see cref="Tools"/> are the built-in tools the model may use (sent as both <c>--tools</c> and
/// <c>--allowedTools</c>); empty means none. The prompt goes on stdin and is never logged. <see cref="Profile"/> is the
/// CLI profile (GitHub #120, <see cref="ReviewCliProfiles"/>); null is <c>claude-code</c>, the call it always was. An
/// empty <see cref="Model"/> sends no model flag (the CLI's own default) for a profile other than <c>claude-code</c>.
/// </summary>
public sealed record ClaudeCliRequest(string Prompt, string Model, IReadOnlyList<string> Tools, string WorkingDirectory, TimeSpan Timeout,
    string? Profile = null)
{
    public Action<ClaudeCliRawOutput>? CaptureOutput { get; init; }
    public Func<string, Task>? CaptureEventLineAsync { get; init; }

    /// <summary>
    /// GitHub #129: variables for the child beyond the profile's own (a null value removes one), such as a reviewer's
    /// <c>TRACEPARENT</c>. The profile's own changes win on a clash. Null or empty: the profile's environment alone, as before.
    /// </summary>
    public IReadOnlyDictionary<string, string?>? LaunchEnvironment { get; init; }
    public Func<Guid, string, Task>? CaptureNativeEventLineAsync { get; init; }

    /// <summary>
    /// GitHub #164: the CLI's own turn cap (Claude Code <c>--max-turns</c>); null sends no flag. A profile without such a flag
    /// ignores it (the caller stops the call on its stream instead).
    /// </summary>
    public int? MaxTurns { get; init; }

    /// <summary>GitHub #164: the CLI's own spend cap (Claude Code <c>--max-budget-usd</c>); null sends no flag.</summary>
    public decimal? MaxBudgetUsd { get; init; }

    /// <summary>
    /// GitHub #162 follow-up: a file whose text Claude Code appends to its system prompt (<c>--append-system-prompt-file</c>), so the
    /// reviewers' shared prefix is its own cached block ahead of the user message; null sends no flag. Claude Code only: the caller
    /// keeps the whole prompt on stdin for other profiles.
    /// </summary>
    public string? AppendSystemPromptFile { get; init; }

    /// <summary>
    /// GitHub #162 follow-up: request headers Claude Code adds to its model calls, through <c>ANTHROPIC_CUSTOM_HEADERS</c> (one
    /// <c>Name: Value</c> line each, after any value the environment or the credential profile already sets; a header named there is
    /// kept). Used for the cache affinity key a load-balancing gateway routes on. Null or empty: the environment as before.
    /// </summary>
    public IReadOnlyDictionary<string, string>? CustomHeaders { get; init; }

    /// <summary>
    /// GitHub #164: the caller's per-call cap. Cancelling it kills the process tree the way the timeout does, and the call ends with
    /// <see cref="ClaudeCliFailureKind.Capped"/> (its output so far still goes to <see cref="CaptureOutput"/>).
    /// </summary>
    public CancellationToken Stop { get; init; }

    /// <summary>
    /// GitHub #270: the Claude Code session this call keeps (<c>--session-id</c>, a UUID) or, with <see cref="ResumeSession"/>, continues
    /// (<c>--resume</c>), so a later reviewer group of the run is a follow-up prompt with the pack and the files already read in context.
    /// Null: <c>--no-session-persistence</c>, the one-shot call as before. Claude Code only.
    /// </summary>
    public string? SessionId { get; init; }

    /// <summary>GitHub #270: <see cref="SessionId"/> names a session an earlier call kept, which this call resumes.</summary>
    public bool ResumeSession { get; init; }

    /// <summary>GitHub #342: with <see cref="ResumeSession"/>, continue in a new session of its own (<c>--fork-session</c>), leaving the resumed one as it was.</summary>
    public bool ForkSession { get; init; }
}

public sealed record ClaudeCliRawOutput(int ExitCode, string Stdout, string Stderr);

/// <summary>
/// The answer: the final message text, the model that served it (the main <c>modelUsage</c> key), input
/// tokens (fresh plus cache read and cache creation), output tokens, and <c>total_cost_usd</c>, which on a
/// subscription is an API-equivalent estimate. <see cref="CliName"/> is the profile that ran and <see cref="CliVersion"/>
/// the version its executable reported (GitHub #120); both null when not known.
/// </summary>
public sealed record ClaudeCliResult(string Text, string Model, long InputTokens, long OutputTokens, decimal CostUsd,
    string? CliName = null, string? CliVersion = null)
{
    /// <summary>
    /// GitHub #152: the call's tokens per model, split the way a price table prices them (<c>Review:Providers:&lt;id&gt;:Prices</c>):
    /// Claude Code's <c>modelUsage</c> (or its <c>usage</c> when there is none), Codex's <c>turn.completed</c> usage,
    /// and Grok's <c>end</c> usage. Null when the CLI reported no token split.
    /// </summary>
    public IReadOnlyList<ClaudeCliModelUsage>? Models { get; init; }

    /// <summary>
    /// GitHub #158: the fingerprint (<see cref="ReviewKeyFingerprint"/>) of the credential profile key the process was launched
    /// with; null when it ran on the server's own environment or sign-in. Never the key.
    /// </summary>
    public string? CredentialFingerprint { get; init; }

    /// <summary>
    /// GitHub #164: the cap (<c>MaxTurns</c> or <c>MaxCostUsd</c>) at which the CLI itself ended the call (Claude Code's
    /// <c>error_max_turns</c> or <c>error_max_budget_usd</c> result); <see cref="Text"/> is then what the model wrote before the cap,
    /// possibly empty. Null for a call that finished.
    /// </summary>
    public string? CapReason { get; init; }

    /// <summary>GitHub #164: the turns the CLI reported (<c>num_turns</c>) for a capped call; null when not reported.</summary>
    public int? Turns { get; init; }

    /// <summary>
    /// GitHub #339: Claude Code's <c>usage</c>, this call's own tokens split as a price table prices them, named after
    /// <see cref="Model"/>, with no cost. On a resumed session <see cref="Models"/> and <see cref="CostUsd"/> can hold the whole
    /// session so far while this stays the call's own. Null when the result had no <c>usage</c>.
    /// </summary>
    public ClaudeCliModelUsage? CallUsage { get; init; }
}

/// <summary>
/// GitHub #152: one model's share of a call. <see cref="InputTokens"/> are fresh (uncached) input tokens; cache reads and
/// cache writes are apart. <see cref="CostUsd"/> is the CLI's own figure for the model, null when the CLI reports none (Codex).
/// </summary>
public sealed record ClaudeCliModelUsage(string Model, long InputTokens, long OutputTokens, long CacheReadTokens, long CacheWriteTokens,
    decimal? CostUsd = null);

public enum ClaudeCliFailureKind
{
    Unavailable,
    Start,
    Authentication,
    Exit,
    Timeout,

    /// <summary>GitHub #120: the CLI profile is unknown or cannot keep the call read-only; nothing was launched.</summary>
    Refused,

    /// <summary>GitHub #164: the caller's per-call cap (<see cref="ClaudeCliRequest.Stop"/>) stopped the call; its tree was killed.</summary>
    Capped,
}

/// <summary>A <c>claude -p</c> call failed. Its message is suitable for the review node summary.</summary>
public sealed class ClaudeCliException(string message, ClaudeCliFailureKind kind = ClaudeCliFailureKind.Unavailable) : Exception(message)
{
    public ClaudeCliException(string message, bool timedOut)
        : this(message, timedOut ? ClaudeCliFailureKind.Timeout : ClaudeCliFailureKind.Unavailable)
    {
    }

    public ClaudeCliFailureKind Kind { get; } = kind;
    public bool TimedOut => Kind == ClaudeCliFailureKind.Timeout;
}

/// <summary>
/// A throwaway checkout of a reviewed head for a one-shot reviewer: a detached git worktree of a local
/// repository, fetched from origin's <c>refs/pull/&lt;n&gt;/head</c> first when the commit is missing, and by its SHA when that ref
/// no longer holds it (GitHub #368: a force-push left an earlier, pinned head off the PR ref).
/// </summary>
public interface IReviewCheckout
{
    /// <summary>
    /// Cuts a detached worktree of <paramref name="repoPath"/> at <paramref name="headSha"/> into
    /// <paramref name="directory"/> (which must not exist yet). With a <paramref name="remote"/>, the fetch
    /// from origin carries the GitHub host's credential, and <see cref="ReviewCheckoutRemote.CreateMirror"/>
    /// creates a missing <paramref name="repoPath"/> as a bare mirror of the repo first. Throws
    /// <see cref="ReviewAgentRunnerException"/> when the commit cannot be made reachable or the worktree
    /// cannot be added.
    /// </summary>
    Task AddAsync(string repoPath, ReviewCheckoutRemote? remote, int? prNumber, string headSha, string directory, CancellationToken ct);

    /// <summary>
    /// GitHub #368: makes <paramref name="headSha"/> reachable in <paramref name="repoPath"/> as <see cref="AddAsync"/> would (creating a
    /// missing mirror, fetching the PR ref, then the SHA), without cutting a worktree. Returns why it cannot be; null when it is, and
    /// from a checkout that fetches nothing.
    /// </summary>
    Task<string?> TryReachHeadAsync(string repoPath, ReviewCheckoutRemote? remote, int? prNumber, string headSha, CancellationToken ct) =>
        Task.FromResult<string?>(null);

    /// <summary>
    /// GitHub #232: a detached worktree of another repository at a commit (a first-party package's release tag), fetched from origin by
    /// its SHA when the mirror does not have it yet. Throws <see cref="ReviewAgentRunnerException"/> as <see cref="AddAsync"/> does.
    /// </summary>
    Task AddCommitAsync(string repoPath, ReviewCheckoutRemote remote, string sha, string directory, CancellationToken ct) =>
        AddAsync(repoPath, remote, null, sha, directory, ct);

    /// <summary>Removes the worktree and prunes; never throws. A folder it cannot safely delete is left and logged with the reason: the
    /// caller must not delete it either.</summary>
    Task RemoveAsync(string repoPath, string directory, CancellationToken ct);

    /// <summary>
    /// GitHub #295: the unified diff of <paramref name="fromSha"/><c>...</c><paramref name="headSha"/> read from <paramref name="repoPath"/>
    /// (created as the server's bare mirror first when <see cref="ReviewCheckoutRemote.CreateMirror"/>), fetching a missing commit from
    /// origin (the head by <c>refs/pull/&lt;n&gt;/head</c> when the SHA alone is refused). Null from a checkout that cannot read diffs.
    /// Throws <see cref="ReviewAgentRunnerException"/> when a commit cannot be made reachable or git fails.
    /// </summary>
    Task<string?> DiffAsync(string repoPath, ReviewCheckoutRemote? remote, int? prNumber, string fromSha, string headSha, CancellationToken ct) =>
        Task.FromResult<string?>(null);
}

/// <summary>
/// CARD-2842: throwaway folders for git checkouts that this server makes and deletes itself, before git drops the registration:
/// <c>git worktree remove --force</c> empties a volume that is mounted in the folder, and follows a link that took its place.
/// </summary>
public interface IScratchFolders
{
    /// <summary>Makes the empty folder, which must not exist yet; <c>git worktree add</c> accepts it.</summary>
    void Make(string folder);

    /// <summary>
    /// Null when the folder is gone, else its path and why it was left: something is mounted in it, it is not the one made here, or a
    /// file in it could not be deleted (only then is a part of it gone).
    /// </summary>
    string? Delete(string folder);
}

/// <summary>
/// The GitHub repo (<c>owner/name</c>) a checkout fetches from. <see cref="CreateMirror"/>: the checkout
/// path is the server's own mirror (<c>Review:Agents:MirrorRoot</c>), created on first use.
/// </summary>
public sealed record ReviewCheckoutRemote(string Repo, bool CreateMirror);

/// <summary>
/// Where git fetches a GitHub repo from (<see cref="WebRoot"/>, such as <c>https://github.com/</c>) and the
/// token it sends there: the App's installation token, else the host's PAT, else none. The token reaches
/// git only through the child process environment, never its arguments, a log or an exception message.
/// </summary>
public sealed record ReviewGitCredential(Uri WebRoot, string? Token)
{
    public override string ToString() => $"{WebRoot} (token {(string.IsNullOrEmpty(Token) ? "none" : "set")})";
}

/// <summary>The git credential for a GitHub repo's code host (<c>Review:CodeHosts</c>).</summary>
public interface IReviewGitCredentials
{
    /// <summary>Throws <see cref="CodeHostException"/> when the repo's host is not a configured GitHub host or no token can be minted.</summary>
    Task<ReviewGitCredential> GetAsync(string repo, CancellationToken ct);
}
