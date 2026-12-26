using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// Runs one reviewer group (review engine design 4.7): a read-only agent session that reviews its
/// context pack and answers with an ABF <c>review-findings/1</c> document, returned as raw text for
/// the engine to parse. An implementation may finish at once or hand back a
/// <see cref="ReviewAgentResult.Handle"/> (for example an agent task id) that the executor stores
/// on the node execution and polls on its next pass.
/// </summary>
public interface IReviewAgentRunner
{
    /// <summary>
    /// Starts the reviewer, or with <see cref="ReviewAgentRequest.Handle"/> set, asks whether the one
    /// already started has finished. Throws <see cref="ReviewAgentRunnerException"/> when it cannot run.
    /// </summary>
    Task<ReviewAgentResult> RunAsync(ReviewAgentRequest request, CancellationToken ct);

    /// <summary>
    /// GitHub #279: a push superseded the round, so the reviewer behind <paramref name="handle"/> is stopped, and the usage it spent so
    /// far (measured from its stream and priced like a capped call) is returned for the retired execution. Null when the handle is
    /// unknown, already stopped, never started a model call, or its transport cannot say. A stopped handle never completes a poll.
    /// </summary>
    Task<ReviewAgentUsage?> StopAsync(string handle, CancellationToken ct) => Task.FromResult<ReviewAgentUsage?>(null);

    /// <summary>
    /// CARD-2316: <see cref="StopAsync(string, CancellationToken)"/> for a handle stored on an open reviewer item of run
    /// <paramref name="runId"/>. A transport that saves its answers may also return the usage of a call this server no longer holds
    /// in memory (a restart), read from the answer saved for that run. Each handle is still stopped once.
    /// </summary>
    Task<ReviewAgentUsage?> StopAsync(Guid runId, string handle, CancellationToken ct) => StopAsync(handle, ct);

    /// <summary>
    /// CARD-2316: the handle a first launch of <paramref name="request"/> will run under, minted before it starts so the walk can
    /// commit it first (<see cref="ReviewAgentRequest.ReservedHandle"/>). Null: this transport does not reserve, and the handle is
    /// known only once the call returns.
    /// </summary>
    string? ReserveHandle(ReviewAgentRequest request) => null;

    /// <summary>
    /// GitHub #368: makes the reviewed head of <paramref name="probe"/> (<see cref="ReviewAgentRequest.HeadProbe"/>) reachable where this
    /// transport's reviewers check it out, before any model call: from the PR ref, then by its SHA. Returns why it cannot be; null when
    /// it is, when this transport checks nothing out, and when it cannot tell before a reviewer starts.
    /// </summary>
    Task<string?> TryReachHeadAsync(ReviewAgentRequest probe, CancellationToken ct) => Task.FromResult<string?>(null);
}

/// <summary>
/// One reviewer group's work: its pack (and hash), its assigned checks, and where the change lives.
/// <see cref="Tier"/> is the group's tier (<c>deep</c> or <c>standard</c>); <see cref="LocalPath"/>
/// is the repository of a local-git subject. <see cref="CliProfile"/> is the run's own CLI profile (GitHub #120), which
/// the <c>cli</c> transport puts ahead of the group, repo and instance profiles; other transports ignore it.
/// GitHub #143: <see cref="Chain"/> is a completion chain the group's checks chose (the reviewer then answers from its pack through
/// that chain, with no checkout); <see cref="ModelProfile"/> a CLI profile they chose, which the <c>cli</c> transport puts after the
/// run's own profile and the <c>delegation</c> transport maps to an agent kind. <see cref="Tier"/> may also be a named tier such as <c>cheap</c>.
/// GitHub #153: <see cref="ChainFallbackTier"/> is the tier whose reviewer agent answers when <see cref="Chain"/> gives no usable answer.
/// GitHub #173: <see cref="Transport"/> is the run's own reviewer transport (<c>cli</c>, <c>api</c>, <c>delegation</c>; an eval variant's
/// A/B choice), ahead of the group, repo, tier and instance transports; null: no run-level choice.
/// GitHub #176: <see cref="BriefPatches"/> are the layers' anchored patches of the reviewer brief that applied cleanly at the packs
/// step, in layer order; null or empty: the built-in brief, byte for byte.
/// GitHub #173 follow-up: <see cref="PackCoverage"/> is what the context plan (#172) says of the pack (null: no plan ran), and
/// <see cref="ToolLoop"/> the run's own <c>api</c> tool-loop mode (<c>off</c>, <c>plan</c>, <c>on</c>; an eval variant's), ahead of
/// <c>Review:Agents:Api:ToolLoop</c>; the <c>api</c> transport turns its tool loop on per call from them, other transports ignore them.
/// </summary>
public sealed record ReviewAgentRequest(
    Guid RunId,
    int Iteration,
    int Round,
    string GroupKey,
    string Pack,
    string PackHash,
    IReadOnlyList<string> AssignedChecks,
    string Repo,
    int? PrNumber,
    string HeadSha,
    int Attempt,
    string? Handle = null,
    string? Tier = null,
    ReviewHost Host = ReviewHost.GitHub,
    string? LocalPath = null,
    Guid? NodeExecutionId = null,
    string? CliProfile = null,
    DateTime? NodeStartedAt = null,
    ReviewArtifactLocation? ArtifactLocation = null,
    IReadOnlyList<ReviewPromptSpan>? PackSpans = null,
    string? Chain = null,
    string? ModelProfile = null,
    string? ChainFallbackTier = null,
    string? Transport = null,
    IReadOnlyList<ReviewPromptPatch>? BriefPatches = null,
    ReviewPackCoverage? PackCoverage = null,
    string? ToolLoop = null)
{
    /// <summary>The first pass's group key for transport, profile and limit settings when this is a replica.</summary>
    public string? OriginalGroupKey { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string SettingsGroupKey => OriginalGroupKey ?? GroupKey;

    /// <summary>
    /// GitHub #368: a request that names only where a run's reviewers check out its head (repo, PR, head, host, local path and the run's
    /// transport), for <see cref="IReviewAgentRunner.TryReachHeadAsync"/>; it is never run.
    /// </summary>
    public static ReviewAgentRequest HeadProbe(Guid runId, int iteration, int round, string repo, int? prNumber, string headSha, ReviewHost host,
        string? localPath, string? transport) =>
        new(runId, iteration, round, "", "", "", [], repo, prNumber, headSha, 1, Host: host, LocalPath: localPath, Transport: transport);

    /// <summary>
    /// GitHub #232: read-only checkouts of first-party package sources to add to the reviewer's working folder (the same list for every
    /// group of the iteration, since the folder is shared); a transport without a checkout ignores them. Null: none.
    /// </summary>
    public IReadOnlyList<ReviewPackageCheckout>? PackageCheckouts { get; init; }

    /// <summary>
    /// GitHub #390: each assigned check's prompt hash by id (the check's <c>PromptHash</c>: its <c>@model</c> sections, the selector
    /// included), which the model-call cache keys a reviewer on in place of the whole checks layer, so a change to another check, or to a
    /// check's <c>@maintainers</c> or <c>@humans</c> sections, still hits. Null or a missing id: that check is keyed on its id alone.
    /// </summary>
    public IReadOnlyDictionary<string, string>? CheckHashes { get; init; }

    /// <summary>
    /// GitHub #270: the shared reviewer session this group runs in (<c>Review:Reviewers:Session</c> <c>shared</c>): the first group of a
    /// session keeps it, a later one resumes it and is sent only its own part of the pack. Null: a fresh one-shot call, as before. Only the
    /// <c>claude-code</c> CLI profile keeps a session; other transports ignore it.
    /// </summary>
    public ReviewAgentSession? Session { get; init; }

    /// <summary>
    /// CARD-2524: what the run is for (live, dry run or eval case), which orders the call in a one-shot transport's reviewer slot queue:
    /// live first, and eval calls within <c>Review:Evals:MaxParallel</c>. Live when not set.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ReviewReviewerSlotKind SlotKind { get; init; }

    /// <summary>
    /// CARD-2316: the handle <see cref="IReviewAgentRunner.ReserveHandle"/> minted for this launch, which the walk committed on the
    /// reviewer item before calling the runner. A runner that reserves starts the call under it, and a call already running under it
    /// is polled, not started again. Null: no reservation.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ReservedHandle { get; init; }
}

/// <summary>
/// GitHub #270: a reviewer group's place in a shared CLI session: the session's id (a UUID the fan-out chose) and whether this call
/// resumes it (a follow-up prompt) or starts it.
/// </summary>
public sealed record ReviewAgentSession(string Id, bool Resume)
{
    /// <summary>
    /// GitHub #342: resume <see cref="Id"/> (the chain's base session) as a fork (<c>--fork-session</c>): the call continues from the base
    /// in a session of its own, and starts the base first when no call of this runner has (or refreshes it when it is older than
    /// <c>Review:Reviewers:ForkMaxBaseAgeSeconds</c>).
    /// </summary>
    public bool Fork { get; init; }
}

/// <summary>GitHub #232: a read-only checkout a reviewer's working folder gets: <see cref="Repo"/> at <see cref="Sha"/> in <see cref="Folder"/>.</summary>
public sealed record ReviewPackageCheckout(string Repo, string Sha, string Folder);

/// <summary>
/// GitHub #173 follow-up: whether a reviewer pack holds what the change needs, as the context plan (#172) placed it: the changed
/// production files and the callers and consumers of the changed code, held in full or as snippets, after a caller search that ran
/// to the end. <see cref="Outside"/> lists the files the pack does not hold (at most <see cref="MaxOutside"/>), <see cref="Reason"/>
/// says why in one line. The <c>api</c> transport runs single shot on a sufficient pack and turns its tool loop on otherwise.
/// </summary>
public sealed record ReviewPackCoverage(bool Sufficient, string Reason)
{
    public const int MaxOutside = 20;

    /// <summary>The changed production files and callers or consumers the pack does not hold; empty when it holds them all.</summary>
    public IReadOnlyList<string> Outside { get; init; } = [];

    /// <summary>How many files <see cref="Outside"/> would list without its cap.</summary>
    public int OutsideCount { get; init; }
}

/// <summary>
/// GitHub #173 follow-up: whether an <c>api</c> reviewer call ran the Antiphon-run tool loop or single shot, the mode that decided it
/// (<c>off</c>, <c>plan</c>, <c>on</c>) and where that mode came from, and why, in one line.
/// </summary>
public sealed record ReviewToolLoopChoice(string Mode, bool On, string Reason)
{
    /// <summary><c>tool loop (plan): the pack lacks 2 callers or consumers ...</c> or <c>single shot (plan): ...</c>.</summary>
    public string Describe() => $"{(On ? "tool loop" : "single shot")} ({Mode}): {Reason}";
}

public sealed record ReviewPromptSpan(string Source, int Start, int Length);

/// <summary>
/// GitHub #176: one operation of an anchored prompt patch: <see cref="Op"/> is <c>append</c>, <c>prepend</c>, <c>replace</c> or
/// <c>remove</c> of the section named <see cref="Anchor"/>, with <see cref="Body"/> the text it adds (empty for <c>remove</c>).
/// </summary>
public sealed record ReviewPromptPatchOp(string Op, string Anchor, string Body);

/// <summary>
/// GitHub #176: one patch file (<c>prompts/*.patch.md</c>) of a layer bundle: the layer it comes from (its label and position in the
/// run's layer order), the file, the prompt it patches (<c>reviewer-brief</c>, <c>reviewer</c>, <c>check:&lt;id&gt;</c> or
/// <c>template:&lt;name&gt;</c>), and its operations; or, for a prompt without anchors, a whole-file <see cref="Extends"/> whose
/// <see cref="ExtendsBody"/> is added at the end. A <see cref="ReviewAgentRequest.BriefPatches"/> entry is a patch of the brief.
/// </summary>
public sealed record ReviewPromptPatch(string Layer, int LayerIndex, string File, string Target, IReadOnlyList<ReviewPromptPatchOp> Ops)
{
    public bool Extends { get; init; }

    public string? ExtendsBody { get; init; }

    /// <summary>Why the file cannot apply (no front matter, an unknown prompt, a bad operation); null for a patch that can.</summary>
    public string? Problem { get; init; }
}

public enum ReviewAgentStatus
{
    /// <summary><see cref="ReviewAgentResult.Text"/> holds the reviewer's answer.</summary>
    Completed,

    /// <summary>Still running; poll again with <see cref="ReviewAgentResult.Handle"/>.</summary>
    Pending,

    /// <summary>Creation was deferred before a reviewer was allocated. Retry without a handle.</summary>
    Retry,
}

public sealed record ReviewAgentResult(ReviewAgentStatus Status, string? Text, string? Handle = null, ReviewAgentUsage? Usage = null)
{
    public static ReviewAgentResult Completed(string text, ReviewAgentUsage? usage = null) => new(ReviewAgentStatus.Completed, text, null, usage);

    /// <summary>Started (or still running) under <paramref name="handle"/>; the executor polls it on a later pass.</summary>
    public static ReviewAgentResult Pending(string handle) => new(ReviewAgentStatus.Pending, null, handle);

    public static ReviewAgentResult Retry() => new(ReviewAgentStatus.Retry, null);

    /// <summary>GitHub #118: the model-call cache's part in a completed answer; null when the cache was not in play.</summary>
    public ReviewModelCacheOutcome? Cache { get; init; }

    /// <summary>GitHub #136: the keyed lookup behind <see cref="Cache"/>, with its key manifest; null when the answer was not keyed.</summary>
    public ReviewModelCacheLookup? CacheLookup { get; init; }

    /// <summary>
    /// GitHub #164: the per-call cap that stopped the reviewer (<c>Review:Reviewers:Limits</c>); <see cref="Text"/> is then its partial
    /// output (possibly empty), from which the step keeps the valid findings. Null for a reviewer that finished.
    /// </summary>
    public ReviewCallCap? Cap { get; init; }

    /// <summary>GitHub #173 follow-up: an <c>api</c> reviewer's tool loop or single shot and why; null for other transports and cache hits.</summary>
    public ReviewToolLoopChoice? ToolLoop { get; init; }

    /// <summary>
    /// GitHub #330: the answer was saved before a server restart and read back after it (the call was not run again); false for an answer
    /// taken from the call that is still in memory.
    /// </summary>
    public bool Recovered { get; init; }
}

/// <summary>
/// GitHub #164: why a reviewer call was stopped and what it had used. <see cref="Limit"/> is the cap's key (<c>MaxTurns</c>,
/// <c>MaxInputTokens</c>, <c>MaxCostUsd</c>, <c>MaxMinutes</c>); <see cref="Reason"/> says it with its value (<c>MaxTurns 100
/// reached</c>). The totals are the call's at the stop: turns (null when not counted), input tokens, cost and wall time.
/// </summary>
public sealed record ReviewCallCap(string Limit, string Reason)
{
    public int? Turns { get; init; }
    public long InputTokens { get; init; }
    public decimal CostUsd { get; init; }
    public double Minutes { get; init; }

    /// <summary><c>MaxTurns 100 reached (101 turns, 2,100,000 input tokens, $1.20, 8.8 min)</c>.</summary>
    public string Describe() => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"{Reason} ({(Turns is { } turns ? $"{turns} turns, " : "")}{InputTokens:N0} input tokens, ${CostUsd:0.00##}, {Minutes:0.#} min)");
}

/// <summary>
/// What the reviewer cost: a seat is <c>api-equivalent</c> (D-20). <see cref="CliName"/> and <see cref="CliVersion"/> are the
/// one-shot CLI profile and its executable's version (GitHub #120); null for other transports or when not known.
/// <see cref="CostSource"/> (GitHub #152) is where <see cref="CostUsd"/> came from: <c>cli</c> (the CLI's own figure),
/// <c>price-table</c> (<c>Review:Providers:&lt;id&gt;:Prices</c> over the recorded tokens), <c>mixed</c> (some models each way)
/// or <c>unpriced</c> (the CLI reports no cost and no price row matched); null when not known (other transports, a cache hit).
/// </summary>
public sealed record ReviewAgentUsage(
    string Provider,
    string? Model,
    ReviewTransport Transport,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    string CostBasis,
    string? CliName = null,
    string? CliVersion = null,
    string? CostSource = null)
{
    /// <summary>
    /// GitHub #152 follow-up: which table priced <see cref="CostUsd"/>: the <c>Review:Providers:&lt;id&gt;</c> table's name, the CLI
    /// and version whose built-in table did (<c>claude-code 2.1.261</c>), or both for a mixed call; null when not known.
    /// </summary>
    public string? CostTable { get; init; }

    /// <summary>GitHub #158: the fingerprint of the credential profile key the reviewer's process was launched with; null when none.</summary>
    public string? CredentialFingerprint { get; init; }

    /// <summary>
    /// GitHub #392: the models the provider's price table has no row for, priced by the CLI's own figure although the table exists
    /// (<see cref="ReviewPricedCost.Unpriced"/>); null when none.
    /// </summary>
    public string? UnpricedModels { get; init; }

    /// <summary>
    /// GitHub #162: the provider prompt cache's part in the call, summed over its models: input tokens read from the cache, written
    /// to it, and sent uncached. Each is part of <see cref="InputTokens"/>. Null when the CLI reported no token split.
    /// </summary>
    public long? CacheReadTokens { get; init; }

    /// <inheritdoc cref="CacheReadTokens"/>
    public long? CacheWriteTokens { get; init; }

    /// <inheritdoc cref="CacheReadTokens"/>
    public long? UncachedInputTokens { get; init; }

    /// <summary>GitHub #173: the share of <see cref="OutputTokens"/> spent thinking, when the provider reports it; null otherwise.</summary>
    public long? ThinkingTokens { get; init; }

    /// <summary>
    /// GitHub #173: the model calls an <c>api</c> reviewer made (its turns) and the tool calls Antiphon ran for it. GitHub #201: also a
    /// one-shot (<c>cli</c>) reviewer's agent turns and tool calls, counted on its event stream. Null when not counted (a delegated or
    /// chain-routed reviewer, a model-call cache hit).
    /// </summary>
    public int? Turns { get; init; }

    public int? ToolCalls { get; init; }

    /// <summary>GitHub #201: <see cref="ToolCalls"/> by tool name (<c>Read</c> 22, <c>Grep</c> 14); null when not counted.</summary>
    public IReadOnlyDictionary<string, int>? Tools { get; init; }

    /// <summary>
    /// GitHub #162 follow-up: the call's first turn against the provider's prompt cache and how much of the shared prefix it read
    /// from it; null when the transport did not report the first turn's usage (delegated, chain-routed, a cache hit).
    /// </summary>
    public ReviewPrefixCacheUse? PrefixCache { get; init; }

    /// <summary>
    /// GitHub #342: the base session call (or its refresh turn) this fork's call ran first for its chain (<c>Session</c> <c>fork</c>), priced
    /// the same way. It is not this group's usage: the fan-out step charges it to the fan-out node, so every fork records only its own and
    /// the run's total is the base's plus the forks'. Null when another fork ran it.
    /// </summary>
    public ReviewAgentUsage? ForkBase { get; init; }
}

/// <summary>
/// GitHub #162 follow-up: one reviewer call's first turn against the provider's prompt cache: the input tokens it read from the cache,
/// wrote to it and sent uncached, the shared prefix's size (an estimate, four characters a token, as the packs count) and the part of
/// it the first turn read from the cache (<see cref="Measure"/>). The run summary shows it as <c>prefix hit: 0 of 14.5k tokens</c>, so a
/// deployment sees whether its reviewers after the first read the shared prefix (and whether its gateway keeps them on one backend).
/// </summary>
public sealed record ReviewPrefixCacheUse(long FirstTurnCacheRead, long FirstTurnCacheWrite, long FirstTurnUncached, long PrefixTokens,
    long PrefixHitTokens)
{
    /// <summary>A token estimate: four characters a token, as the packs count.</summary>
    public static long Tokens(int chars) => (chars + 3) / 4;

    /// <summary>
    /// The first turn's usage against a prompt whose shared prefix is <paramref name="prefixChars"/> long and whose group part (all
    /// that follows it) is <paramref name="restChars"/> long. Whatever the first turn wrote or sent uncached beyond the group part's
    /// size was the prefix sent again, so the prefix hit is the prefix less that excess, at most what the turn read (the CLI's own
    /// system prompt and tools, read before the prefix, are not counted as a hit).
    /// </summary>
    public static ReviewPrefixCacheUse Measure(long read, long write, long uncached, int prefixChars, int restChars)
    {
        var prefix = Tokens(prefixChars);
        var resent = Math.Max(0, write + uncached - Tokens(restChars));
        var hit = Math.Clamp(prefix - resent, 0, Math.Min(prefix, Math.Max(0, read)));
        return new ReviewPrefixCacheUse(read, write, uncached, prefix, hit);
    }
}

/// <summary>
/// GitHub #118: what the model-call cache did for one call: <see cref="Status"/> is <c>hit</c>, <c>miss</c> or
/// <c>bypassed</c>; <see cref="Key"/> is the cache key (null when the call could not be keyed); <see cref="SavedUsd"/> is
/// what a hit's original call cost.
/// </summary>
public sealed record ReviewModelCacheOutcome(string Status, string? Key, decimal SavedUsd)
{
    public const string Hit = "hit";
    public const string Miss = "miss";
    public const string Bypassed = "bypassed";
}

/// <summary>
/// GitHub #136: one named input of a model-call cache key. <see cref="Hash"/> is the first 12 hex characters of the
/// SHA-256 of the component's canonical JSON; <see cref="Label"/> is a short human reading of it: the value for a setting
/// (<c>2.1.330</c>, <c>claude-sonnet-5</c>), and only a size or count for a text (a prompt, a diff, a pack), so no prompt
/// text, diff text or credential is ever stored.
/// </summary>
public sealed record ReviewModelCacheComponent(string Name, string Hash, string? Label);

/// <summary>GitHub #136: one keyed model call of a step: its kind, what the cache did, its key and its key manifest.</summary>
public sealed record ReviewModelCacheLookup(string Kind, string Status, string Key, IReadOnlyList<ReviewModelCacheComponent> Manifest);

/// <summary>Public failure reasons a reviewer runner reports and the engine acts on (kept in the core so runners need no engine type).</summary>
public static class ReviewAgentDiagnostics
{
    /// <summary>
    /// CARD-2522 (GitHub #292): a <c>claude -p --resume</c> failure where Claude Code found no conversation with the session id
    /// (<c>No conversation found with session ID</c>): it kept no session store, so no later group can resume either.
    /// </summary>
    public const string NoConversation = "CLI found no conversation to resume";
}

public sealed class ReviewAgentRunnerException(string message) : Exception(message)
{
    /// <summary>
    /// GitHub #247: the reviewer call is not known to this server (its handle was lost, most likely in a restart). The call itself
    /// did not fail, so the fan-out starts it again once (same pack, same model-cache key) instead of failing the run.
    /// </summary>
    public bool Lost { get; init; }
}

/// <summary>CARD-2524: what a reviewer call is for, which decides its place in the reviewer slot queue.</summary>
public enum ReviewReviewerSlotKind
{
    /// <summary>A review of a pull request that posts (<c>opened</c>, <c>push</c>, manual, polling): served first.</summary>
    Live = 0,

    /// <summary>A dry run that is not an eval case: served after every waiting live call.</summary>
    DryRun = 1,

    /// <summary>An eval case run: served after every waiting live call, and at most <c>Review:Evals:MaxParallel</c> at once.</summary>
    Eval = 2,
}
