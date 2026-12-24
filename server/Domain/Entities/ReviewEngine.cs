using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Domain.Entities;

// Review engine persistence, first slice (docs/features/012-review-engine/design.md section 18,
// api.md). One subject per PR or commit range; one long-lived run per subject.

/// <summary>What is reviewed: a PR on a code host, or a local commit range.</summary>
public sealed class ReviewSubject
{
    public Guid Id { get; set; }
    public ReviewHost Host { get; set; }

    /// <summary><c>owner/name</c>.</summary>
    public string Repo { get; set; } = "";

    /// <summary>The provider issuer and immutable repository ID captured at intake.</summary>
    public string? ProviderRepositoryKey { get; set; }

    public int? PrNumber { get; set; }
    public string Title { get; set; } = "";
    public string? Url { get; set; }
    public string AuthorLogin { get; set; } = "";
    public string? AuthorDisplayName { get; set; }

    /// <summary>The account that opened the PR; differs from <see cref="AuthorLogin"/> when the author was resolved.</summary>
    public string OpenedByLogin { get; set; } = "";

    /// <summary>
    /// How the author was resolved when the PR author was a service account (design 11.5, GitHub #346): <c>requested-by</c>,
    /// <c>co-authored-by</c>, <c>commit-author</c>, <c>ticket</c>, <c>branch</c>, <c>model</c> or <c>unknown</c>.
    /// </summary>
    public string? AuthorResolvedBy { get; set; }

    /// <summary>GitHub #346: the stored resolution (candidates, the model's pick, the head and body it read), as JSON.</summary>
    public string? AuthorResolutionJson { get; set; }

    public string BaseRef { get; set; } = "";
    public string HeadRef { get; set; } = "";
    public string BaseSha { get; set; } = "";
    public string HeadSha { get; set; } = "";

    /// <summary>Code-owner teams of the changed paths (design 11.4).</summary>
    public List<string> OwnerTeams { get; set; } = [];

    /// <summary>Code-owner users of the changed paths.</summary>
    public List<string> OwnerUsers { get; set; } = [];

    /// <summary>GitHub #280: the pull request's labels as intake last read them, for the review queue's <c>label:</c> filter.</summary>
    public List<string> Labels { get; set; } = [];

    /// <summary>GitHub #280: the pull request was a draft when intake last read it (<c>draft:</c>).</summary>
    public bool IsDraft { get; set; }

    /// <summary>GitHub #280: the counted changed lines (added plus deleted, GitHub #137) intake last measured (<c>size:</c>); null before.</summary>
    public int? ChangedLines { get; set; }

    public DateTime CreatedAt { get; set; }
}

/// <summary>A review run: one per subject, kept open until merge or close (design 3.2).</summary>
public sealed class ReviewRun
{
    public Guid Id { get; set; }

    /// <summary>GitHub #88: a dry run reads the PR and runs every step but sends nothing to the code host; writes are recorded in <see cref="DryRunWrites"/>.</summary>
    public bool DryRun { get; set; }

    /// <summary>GitHub #88: what a dry run would have sent, one JSON <c>DryRunWriteDto</c> per write, in order.</summary>
    public List<string> DryRunWrites { get; set; } = [];

    public Guid SubjectId { get; set; }
    public ReviewSubject Subject { get; set; } = null!;
    public ReviewRunStatus Status { get; set; }

    /// <summary>
    /// The subject's provider repository key for a GitHub PR run; with <see cref="GitHubPrNumber"/> it
    /// is the identity a unique index keeps to one non-Closed run (GH-56 D-2, D-7). Null for a local
    /// review and for a run whose repository identity was never captured.
    /// </summary>
    public string? BehindHeadSha { get; set; }
    public DateTime? BehindSince { get; set; }

    /// <summary>
    /// GitHub #297: how many commits <see cref="BehindHeadSha"/> has that the reviewed head lacks (the code host's compare), for "N new
    /// commits since the last review". Null until it is read, and whenever the behind head changes or clears.
    /// </summary>
    public int? BehindCommits { get; set; }

    /// <summary>
    /// GitHub #308: the round a push is waiting for (the trigger rule's update debounce), kept on the run so a restart re-arms it with
    /// its original due time and the run page, the queue and the API can show it. <see cref="PendingRoundHead"/> is the head it will
    /// review; null when no round is pending. Any round that starts (the debounce firing, a recheck, the review-now button) clears it.
    /// </summary>
    public string? PendingRoundHead { get; set; }

    /// <summary>GitHub #308: when the pending round starts: the last push plus the debounce, or the maximum wait, whichever is sooner.</summary>
    public DateTime? PendingRoundDueAt { get; set; }

    /// <summary>GitHub #308: the first unreviewed push plus <c>updateDebounceMaxSeconds</c>; null without a maximum.</summary>
    public DateTime? PendingRoundMaxDueAt { get; set; }

    public int? PendingRoundDebounceSeconds { get; set; }

    /// <summary>GitHub #308: the first push since the last review, which the maximum wait counts from.</summary>
    public DateTime? PendingRoundFirstPushAt { get; set; }

    public DateTime? PendingRoundLastPushAt { get; set; }

    /// <summary>GitHub #308: who pushed last (the webhook's sender), when the event said.</summary>
    public string? PendingRoundLastPushBy { get; set; }

    /// <summary>GitHub #308: the pushes (new heads) since the last review.</summary>
    public int PendingRoundPushes { get; set; }

    /// <summary>
    /// GitHub #277: the code-host comment id of the "review is behind" notice posted for the current fall-behind. One notice per
    /// fall-behind; the next round's intake edits it to say the round started, and clears this.
    /// </summary>
    public string? BehindNoticeCommentId { get; set; }

    /// <summary>
    /// GitHub #283: the required checks as the await-checks wait last read them (GitHub #282): the head they were read on, where they
    /// stood and each check with its link, as JSON. The runs list shows them while the head is unchanged.
    /// </summary>
    public string? ChecksJson { get; set; }
    public string? TriggerPolicyReason { get; set; }

    public string? GitHubRepositoryKey { get; set; }

    public int? GitHubPrNumber { get; set; }
    public ReviewStage Stage { get; set; }
    public int Round { get; set; } = 1;
    public int BotOnlyRounds { get; set; }

    /// <summary>Sticky once true (design 4.10); null until the round reaches the approval check.</summary>
    public bool? NeedsHumanApproval { get; set; }

    public ReviewWaitingOn? WaitingOn { get; set; }

    /// <summary>
    /// What the run's node executions cost, the reviewer fan-out items included (GitHub #214; runs recorded before it left the
    /// reviewers out, so readers that must be right for old runs sum <see cref="ReviewNodeExecution.CostUsd"/> instead).
    /// </summary>
    public decimal CostUsd { get; set; }
    public List<string> Categories { get; set; } = [];

    // Blast radius (design 4.3), 1-5 each; all null until categorised.
    public int? BlastReach { get; set; }
    public int? BlastExternalContract { get; set; }
    public int? BlastData { get; set; }
    public int? BlastRollbackAtRelease { get; set; }
    public int? BlastReversalAfterMonths { get; set; }
    public int? BlastExposure { get; set; }

    public string WorkflowName { get; set; } = "pr-review";
    public Guid? WorkflowRevisionId { get; set; }

    /// <summary>GH-62 S4: a revision saved for this run's next round; it becomes the pinned revision when the next round starts.</summary>
    public Guid? PendingWorkflowRevisionId { get; set; }

    /// <summary>SHA-256 of the workflow definition this run started on (design 3.3).</summary>
    public string? WorkflowHash { get; set; }

    /// <summary>The prompt templates and render settings pinned when the run first renders a template.</summary>
    public string? TemplateSnapshotJson { get; set; }

    /// <summary>
    /// GitHub #120: the CLI profile this run's reviewers use on the <c>cli</c> transport, ahead of the group, repo and
    /// instance profiles (an eval case's <c>cliProfile</c>, or the create-run request's). Null: no run-level choice.
    /// </summary>
    public string? CliProfile { get; set; }

    /// <summary>
    /// GitHub #118: how this run uses an active model-call cache: <c>use</c> (null is the same), <c>refresh</c> (call
    /// again and replace) or <c>bypass</c> (neither read nor write). Whether the cache is active is <c>Review:ModelCache:Mode</c>.
    /// </summary>
    public string? ModelCache { get; set; }

    /// <summary>
    /// GitHub #294 follow-up: the review engine build that made the run (<c>ReviewEngineVersion</c>, 12 hex digits), stamped when it
    /// is created. Null on runs made before builds were recorded. An eval start's cache preview counts the steps of a run made by
    /// another build as misses.
    /// </summary>
    public string? EngineVersion { get; set; }

    /// <summary>
    /// GitHub #157: the credential profile (<c>Review:Credentials:Profiles</c>) the run's model calls use, chosen at intake
    /// (the request, eval start, trigger source, repo or instance policy). Null: <c>Default</c>, each provider's own key.
    /// </summary>
    public string? CredentialProfile { get; set; }

    /// <summary>
    /// GitHub #159: the login of the person who started the run (the request's viewer, or a comment command's author); null for a
    /// run a trigger started (polling, Kafka, schedule) and for runs before GitHub #159. A stored credential kept to its owner's runs
    /// (<c>OwnerRunsOnly</c>) is used only when this is its owner.
    /// </summary>
    public string? StartedBy { get; set; }

    /// <summary>GitHub #160: SHA-256 of the effective review policy this run was created under (see <see cref="EffectivePolicy"/>).</summary>
    public string? PolicyHash { get; set; }

    /// <summary>
    /// GitHub #160: the effective review policy resolved at intake (jsonb): the merged tree, every value with its source layer
    /// (default, instance, org, team, graph, repo, run), the layers and revisions considered, and warnings. A run whose stamp
    /// applied a layer above the instance reads this policy for its whole life; null for runs before GitHub #160.
    /// </summary>
    public string? EffectivePolicy { get; set; }

    /// <summary>
    /// GitHub #165: the eval this run is a case run of (its 12-character id); null for a run no eval started. With
    /// <see cref="EvalSuite"/>, <see cref="EvalCase"/>, <see cref="EvalVariant"/> and <see cref="EvalRepeat"/> it labels the run on
    /// the runs list, in its trace and in its events.
    /// </summary>
    public string? EvalId { get; set; }

    public string? EvalSuite { get; set; }

    public string? EvalCase { get; set; }

    /// <summary>GitHub #165: the named eval variant the case ran under; null for an eval without one.</summary>
    public string? EvalVariant { get; set; }

    /// <summary>GitHub #165: which repeat of the case this run is (1 for the first).</summary>
    public int? EvalRepeat { get; set; }

    /// <summary>
    /// GitHub #206: the case file's text as the eval started (its expectations), so the eval is scored against what was asked then, not
    /// against a case edited later; null for a run no eval started and for eval runs before GitHub #206 (they score the current file).
    /// </summary>
    public string? EvalCaseSnapshot { get; set; }

    /// <summary>GitHub #206: the content hash of <see cref="EvalCaseSnapshot"/> (SHA-256, hex), for "case changed since this eval ran".</summary>
    public string? EvalCaseHash { get; set; }

    /// <summary>
    /// GitHub #165: this run's own layers outside <c>Review:Policy</c> (jsonb): a check set (an instance checks folder or check ids),
    /// a decision and completion chain for every step, and reviewer routing over <c>Review:Reviewers</c>. Set by an eval variant;
    /// null (every other run) reads the instance configuration exactly as before.
    /// </summary>
    public string? RunOverrides { get; set; }

    /// <summary>
    /// GitHub #174: the layer bundles resolved at intake (jsonb): each org, team, facet and repo bundle read (repo, folder, commit,
    /// pinned or floating, content hash), the team and facets chosen and why, and what was left out. The run reads its bundles at
    /// these commits for its whole life; null when no bundle is configured (the run reads its configuration exactly as before).
    /// </summary>
    public string? ConfigBundles { get; set; }

    /// <summary>The steer prompt carried into the next round by a gate's another-round decision.</summary>
    public string? SteerPrompt { get; set; }

    /// <summary>
    /// The base branch tip the engine last saw: pinned at intake, moved by base-moved, record-drift
    /// and base-drift. Refresh turns a different tip into a <c>base-moved</c> event (design 8.5).
    /// </summary>
    public string? BaseTipSha { get; set; }

    public DateTime StartedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    /// <summary>
    /// CARD-2309: the id the executor's latest lease claim minted. Only the claim updates write it; every walk commit checks it
    /// under the run's write lock, so an executor whose lease was taken over commits nothing. Null for a run never claimed by a
    /// server that fences (an older server, or a row from before the column).
    /// </summary>
    public Guid? ExecutorClaimId { get; set; }

    public List<ReviewIteration> Iterations { get; set; } = [];
    public List<ReviewNodeExecution> Nodes { get; set; } = [];
    public List<ReviewFinding> Findings { get; set; } = [];
    public List<ReviewGate> Gates { get; set; } = [];
}

/// <summary>One pass round the workflow (design 3.2): what started it and in which round.</summary>
public sealed class ReviewIteration
{
    public Guid Id { get; set; }
    public Guid RunId { get; set; }
    public int Iteration { get; set; }
    public int Round { get; set; }

    /// <summary><c>opened</c>, <c>push</c>, <c>recheck</c>, <c>another-round</c>, <c>base-moved</c>, <c>manual</c>.</summary>
    public string Trigger { get; set; } = "";

    /// <summary>The base SHA intake pinned for this iteration (design 4.1); null until intake ran through a code host.</summary>
    public string? BaseSha { get; set; }

    /// <summary>
    /// The head SHA intake pinned for this iteration. Once this iteration is reviewed, a later iteration's delta reviews the
    /// change since this head (design 4.2, CARD-2523). Null until intake ran through a code host.
    /// </summary>
    public string? HeadSha { get; set; }

    public DateTime StartedAt { get; set; }
}

/// <summary>
/// A resolved workflow definition a run snapshots (design 3.3), stored as the graph JSON. Rows are
/// immutable. A saved revision (GH-62 S2) carries its <see cref="Scope"/>, note and author; the
/// newest one of the narrowest scope is pinned by fresh intake. The embedded default has no scope.
/// </summary>
public sealed class ReviewWorkflowRevision
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";

    /// <summary>SHA-256 of the definition, lower-case hex; unique among the embedded (unscoped) rows only.</summary>
    public string Hash { get; set; } = "";

    public string GraphJson { get; set; } = "{}";
    public DateTime CreatedAt { get; set; }

    /// <summary>Null for the embedded default and rows stored before GH-62 S2.</summary>
    public ReviewWorkflowScope? Scope { get; set; }

    /// <summary>The immutable repository identity (<c>issuer|id</c>) of a repository-scoped revision.</summary>
    public string? RepositoryKey { get; set; }

    public string? Note { get; set; }
    public string? AuthorLogin { get; set; }
}

/// <summary>
/// A comment command claimed by repository identity and comment id. The claim, the review work and the
/// reply text commit together; the reply is sent after commit and resent by the next pass until
/// <see cref="AcknowledgedAt"/> is stamped (GH-56 D-4). A null <see cref="Reply"/> needs no reply.
/// </summary>
public sealed class ReviewPollingCommandClaim
{
    public string RepositoryKey { get; set; } = "";
    public string CommentId { get; set; } = "";
    public int? PrNumber { get; set; }
    public string? Reply { get; set; }
    public DateTime? ClaimedAt { get; set; }
    public DateTime? AcknowledgedAt { get; set; }
    public int AckAttempts { get; set; }
}

/// <summary>A paid Verify attempt, retained after the final node output replaces the ledger.</summary>
public sealed class ReviewVerifyPayment
{
    public Guid AttemptId { get; init; }
    public Guid RunId { get; init; }
    public Guid ExecutionId { get; init; }
    public Guid ClaimId { get; init; }
    public decimal CostUsd { get; init; }
    /// <summary>Exact cumulative spend for this execution, including run-only payments.</summary>
    public decimal ThroughUsd { get; init; }
    public bool RunOnly { get; init; }
}

/// <summary>One execution of a workflow node in one iteration (design 3.4).</summary>
public sealed class ReviewNodeExecution
{
    /// <summary>The standalone iteration-zero decision, billed to the credential but outside automatic round budgets.</summary>
    public const string ManualFixCheck = "fix-check";

    /// <summary>A retired reviewer is stored as Skipped with this outcome for older servers.</summary>
    public const string SupersededOutcome = "superseded";

    /// <summary>
    /// GitHub #164: a reviewer stopped at a per-call cap (<c>Review:Reviewers:Limits</c>). It is Succeeded with the findings its partial
    /// output held; the cap and the call's totals are in its output (<c>cap</c>) and its warning.
    /// </summary>
    public const string CappedOutcome = "capped";

    public Guid Id { get; set; }
    public Guid RunId { get; set; }
    public string NodeId { get; set; } = "";
    public int Iteration { get; set; }

    /// <summary>
    /// Creation order within the run. The run's next step follows the latest top-level execution of
    /// its current iteration, so a node may run more than once in one iteration (a wait re-entered
    /// after <c>record-drift</c>).
    /// </summary>
    public int Sequence { get; set; }

    public ReviewNodeKind Kind { get; set; }
    public ReviewNodeStatus Status { get; set; }

    public bool IsSuperseded => Status == ReviewNodeStatus.Superseded
        || Status == ReviewNodeStatus.Skipped && Outcome == SupersededOutcome;

    /// <summary>The fan-out item, for example the reviewer group <c>security</c>.</summary>
    public string? ItemKey { get; set; }

    /// <summary>The outgoing edge label taken, for example <c>clean</c> or <c>moved</c>.</summary>
    public string? Outcome { get; set; }
    public string? Provider { get; set; }
    public string? Model { get; set; }
    public ReviewTransport? Transport { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }

    /// <summary>
    /// GitHub #162: the provider prompt cache's part in this execution's calls: input tokens read from the cache, written to it, and
    /// sent uncached (each part of <see cref="InputTokens"/>), summed over its attempts. Null when no call reported a token split
    /// (other transports, a model-call cache hit, and every row written before GitHub #162).
    /// </summary>
    public long? PromptCacheReadTokens { get; set; }

    /// <inheritdoc cref="PromptCacheReadTokens"/>
    public long? PromptCacheWriteTokens { get; set; }

    /// <inheritdoc cref="PromptCacheReadTokens"/>
    public long? UncachedInputTokens { get; set; }

    public decimal CostUsd { get; set; }

    /// <summary><c>actual</c> or <c>api-equivalent</c> (D-20).</summary>
    public string? CostBasis { get; set; }

    /// <summary>
    /// GitHub #152: where <see cref="CostUsd"/> came from: <c>cli</c> (the CLI's own figure), <c>price-table</c>
    /// (<c>Review:Providers:&lt;id&gt;:Prices</c> over the recorded tokens), <c>mixed</c>, or <c>unpriced</c> (no figure at all).
    /// Null when not recorded (other transports, a cache hit, older rows).
    /// </summary>
    public string? CostSource { get; set; }

    /// <summary>
    /// GitHub #152 follow-up: which table priced <see cref="CostUsd"/>: a <c>Review:Providers:&lt;id&gt;</c> table's <c>Name</c> (else
    /// the provider id), the CLI and version whose built-in table did (<c>claude-code 2.1.261</c>), or both joined by <c> + </c>.
    /// Null when not recorded (unpriced, other transports, a cache hit, older rows).
    /// </summary>
    public string? CostTable { get; set; }

    /// <summary>
    /// GitHub #157: the credential profile this execution's model calls ran under (after any spend-cap fallback). Null:
    /// <c>Default</c>, and every row written before GitHub #157.
    /// </summary>
    public string? CredentialProfile { get; set; }

    /// <summary>
    /// GitHub #158: the fingerprints (last 4 characters and a SHA-256 prefix, comma-separated, never the key) of the keys this
    /// execution's model calls and CLI launches used, for audit. Null: none recorded (a cache hit, a CLI on its own sign-in, and
    /// every row written before GitHub #158).
    /// </summary>
    public string? CredentialFingerprint { get; set; }

    /// <summary>GitHub #120: the one-shot CLI profile that ran this execution (<c>claude-code</c>, <c>codex</c>); null otherwise.</summary>
    public string? CliName { get; set; }

    /// <summary>GitHub #120: the version that CLI's executable reported (<c>--version</c>); null when unknown.</summary>
    public string? CliVersion { get; set; }

    /// <summary>
    /// GitHub #118: the model-call cache for this execution's calls: <c>hit</c> (every call served from the cache),
    /// <c>miss</c> (at least one call made and stored), <c>bypassed</c> (calls made, nothing read or stored). Null when
    /// the cache was not in play (mode off, or this run is not covered) or the execution made no model call.
    /// </summary>
    public string? CacheStatus { get; set; }

    /// <summary>GitHub #118: the cache key (SHA-256, lower-case hex) of the execution's first cached call.</summary>
    public string? CacheKey { get; set; }

    /// <summary>GitHub #118: what the calls served from the cache cost when they were first made (not spent again).</summary>
    public decimal CacheSavedUsd { get; set; }

    public string? InputsHash { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? Summary { get; set; }

    /// <summary>Warnings reported by the executor, stored separately from summary text.</summary>
    public string[]? Warnings { get; set; }

    /// <summary>The node's outputs as canonical JSON (design 3.4): selected checks, groups, a reviewer's findings, a verdict.</summary>
    public string? OutputJson { get; set; }
}

/// <summary>
/// GitHub #118: one cached model call. <see cref="Key"/> is the SHA-256 over every answer-changing input
/// (<c>ReviewModelCacheKey</c>); <see cref="Response"/> is the call's good answer as JSON; the usage columns are what
/// the original call cost, reported as saved on a hit. Never holds a credential.
/// </summary>
public sealed class ReviewModelCacheEntry
{
    public Guid Id { get; set; }
    public string Key { get; set; } = "";

    /// <summary><c>decision</c>, <c>completion</c> or <c>reviewer</c>.</summary>
    public string Kind { get; set; } = "";

    public string Epoch { get; set; } = "";
    public int SchemaVersion { get; set; }
    public string Response { get; set; } = "";
    public string? Provider { get; set; }
    public string? Model { get; set; }
    public string? Transport { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public decimal CostUsd { get; set; }
    public string? CostBasis { get; set; }
    public string? CliName { get; set; }
    public string? CliVersion { get; set; }
    public int SizeBytes { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime LastUsedAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public int Hits { get; set; }
}

/// <summary>One reviewer group's context pack (design 4.6): the text the reviewer is given, and its hashes.</summary>
public sealed class ReviewContextPack
{
    public Guid Id { get; set; }
    public Guid RunId { get; set; }
    public int Iteration { get; set; }
    public string GroupKey { get; set; } = "";

    /// <summary>SHA-256 of <see cref="Content"/>, lower-case hex.</summary>
    public string Hash { get; set; } = "";

    /// <summary>SHA-256 of the shared prefix, identical across the iteration's packs.</summary>
    public string PrefixHash { get; set; } = "";

    public string Content { get; set; } = "";
    public int TokenEstimate { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>A context-pack ledger row (design 4.6): a file considered for the shared prefix, why, and whether it fit.</summary>
public sealed class ReviewPackLedgerEntry
{
    public Guid Id { get; set; }
    public Guid RunId { get; set; }
    public int Iteration { get; set; }
    public string Path { get; set; } = "";

    /// <summary><c>diff</c> today; the impact index, callers, co-change and the rest come later.</summary>
    public string Source { get; set; } = "";

    public string Reason { get; set; } = "";
    public double Score { get; set; }
    public int Tokens { get; set; }
    public bool Included { get; set; }
}

/// <summary>
/// GitHub #172: a file one reviewer group opened (<c>Read</c>) or searched (<c>Grep</c>) in one run iteration, read from its
/// retained transcript after the reviewers finished, with whether the group's pack already held it and the context plan's
/// decision for it. Files reviewers opened that the pack did not hold become context-plan candidates on later runs of the repo.
/// </summary>
public sealed class ReviewContextRead
{
    public Guid Id { get; set; }
    public Guid RunId { get; set; }
    public int Iteration { get; set; }
    public string Repo { get; set; } = "";
    public string GroupKey { get; set; } = "";
    public string Path { get; set; } = "";

    /// <summary>Read calls (and file reads by shell: cat, sed, head) on the file.</summary>
    public int Reads { get; set; }

    /// <summary>Grep calls (and rg, grep by shell) that named the file.</summary>
    public int Greps { get; set; }

    /// <summary>Whether the group's pack held the file: its whole diff, or the context plan's full file or snippet.</summary>
    public bool InPack { get; set; }

    /// <summary>The context plan's decision for the file (<c>full</c>, <c>snippet</c>, <c>summary</c>, <c>skip</c>); null when it had none.</summary>
    public string? PlanDecision { get; set; }

    /// <summary>
    /// GitHub #275 follow-up: a finding of the group in this iteration is in the file (it opened the file and then cited it). Recorded
    /// from this version on; older rows read false. The prefetch rules count it with <c>Evidence: Used</c>.
    /// </summary>
    public bool Cited { get; set; }

    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// GitHub #274: one lookup a reviewer group made in one run iteration, in call order: a Read (with its line range when partial), a Grep
/// (its pattern, file filter and the files its result named) or a Glob, the turn of the call, and whether the file was held by the
/// pack (<see cref="Kind"/>). <see cref="ReviewContextRead"/> keeps the per-file counts; these rows keep each call.
/// </summary>
public sealed class ReviewContextLookup
{
    /// <summary>The pack held the file (its whole diff, or the context plan's full file or snippet).</summary>
    public const string Held = "held";

    /// <summary>A changed file whose diff the pack did not hold.</summary>
    public const string Changed = "changed";

    /// <summary>A file the change did not touch.</summary>
    public const string Unchanged = "unchanged";

    public Guid Id { get; set; }
    public Guid RunId { get; set; }
    public int Iteration { get; set; }
    public string Repo { get; set; } = "";
    public string GroupKey { get; set; } = "";

    /// <summary>Which of the group's retained transcripts (attempts, delegated ranges) the call is in, from 0.</summary>
    public int Part { get; set; }

    /// <summary>The model's tool-calling turn in that transcript, from 1.</summary>
    public int Turn { get; set; }

    /// <summary>The call's order in the group's lookups for the iteration, from 1.</summary>
    public int Sequence { get; set; }

    /// <summary><c>read</c>, <c>grep</c> or <c>glob</c>.</summary>
    public string Tool { get; set; } = "";

    /// <summary>The repo file the call names (a Read's, or a search scoped to one file); null for a search of a directory or the repo.</summary>
    public string? Path { get; set; }

    /// <summary>A search's directory, repo-relative, when it names no single file.</summary>
    public string? SearchPath { get; set; }

    /// <summary>A grep's pattern or a glob's.</summary>
    public string? Pattern { get; set; }

    /// <summary>A grep's file filter.</summary>
    public string? Glob { get; set; }

    public int? LineStart { get; set; }
    public int? LineEnd { get; set; }

    /// <summary>The repo files a search's result named (at most 20).</summary>
    public List<string> Files { get; set; } = [];

    /// <summary><see cref="Held"/>, <see cref="Changed"/> or <see cref="Unchanged"/> for a call naming a file; null otherwise.</summary>
    public string? Kind { get; set; }

    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// GitHub #274: an item of a repository's context-miss map (a file, folder or search pattern) that someone pinned or excluded. A pinned
/// file is always a candidate of the context plan's history; an excluded file, or any file under an excluded folder, never is.
/// </summary>
public sealed class ReviewContextMapPin
{
    public const string Pin = "pin";
    public const string Exclude = "exclude";

    public Guid Id { get; set; }

    /// <summary>The map's repository, lower-case (an alias's target).</summary>
    public string Repo { get; set; } = "";

    /// <summary><c>file</c>, <c>folder</c> or <c>pattern</c>.</summary>
    public string Kind { get; set; } = "";

    public string Key { get; set; } = "";

    /// <summary><see cref="Pin"/> or <see cref="Exclude"/>.</summary>
    public string Action { get; set; } = "";

    public string SetBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// GitHub #275: one file the context plan prefetched for a reviewer group of a run iteration, and what the group did with it: opened
/// it (a read or a search hit, though the pack held it) or cited it in a finding. Recorded at collate when the group's transcripts were
/// retained; the context map lowers a file a group keeps ignoring and stops prefetching it for that group.
/// </summary>
public sealed class ReviewContextPrefetch
{
    public const string SharedPlacement = "shared";
    public const string GroupPlacement = "group";

    public Guid Id { get; set; }
    public Guid RunId { get; set; }
    public int Iteration { get; set; }
    public string Repo { get; set; } = "";
    public string GroupKey { get; set; } = "";
    public string Path { get; set; } = "";

    /// <summary><see cref="SharedPlacement"/> or <see cref="GroupPlacement"/>.</summary>
    public string Placement { get; set; } = "";

    /// <summary><c>full</c> or <c>snippet</c>.</summary>
    public string Decision { get; set; } = "";

    /// <summary><c>rule</c> or <c>model</c>.</summary>
    public string By { get; set; } = "";

    /// <summary>Why the plan prefetched it (the evidence, or the model's pick).</summary>
    public string Reason { get; set; } = "";

    public int Tokens { get; set; }

    /// <summary>The group read or searched the file although its pack held it.</summary>
    public bool Opened { get; set; }

    /// <summary>A finding of the group is in the file.</summary>
    public bool Cited { get; set; }

    /// <summary>Opened or cited: the prefetch was used.</summary>
    public bool Used { get; set; }

    public DateTime CreatedAt { get; set; }
}

/// <summary>A finding raised by a reviewer (design 4.7, ABF review-findings/1).</summary>
public sealed class ReviewFinding
{
    public Guid Id { get; set; }
    public Guid RunId { get; set; }

    /// <summary>The run-local key, <c>F1</c>.</summary>
    public string Key { get; set; } = "";

    public string? CheckId { get; set; }

    /// <summary>The check's <c>@humans</c> text.</summary>
    public string? CheckWhy { get; set; }

    public ReviewSeverity Severity { get; set; }
    public List<string> Flags { get; set; } = [];
    public bool BypassesRoundBar { get; set; }

    /// <summary>The reviewer's own confidence.</summary>
    public double Confidence { get; set; }

    /// <summary>GitHub #155: the verifier's facts score (GitHub #108); null when the verifier did not score the finding.</summary>
    public double? VerifierFacts { get; set; }

    /// <summary>
    /// GitHub #155 follow-up: the verifier's worth score (GitHub #108), kept so a round row's <c>FactsBlock</c> can decide whether a
    /// finding placed on its facts score blocks; null when the verifier did not score it, and for findings stored before it was kept.
    /// </summary>
    public double? VerifierWorth { get; set; }

    /// <summary>
    /// GitHub #155: which score the posting bar compared, <c>reviewer</c> or <c>facts</c> (the round row's <c>PlacementScore</c>);
    /// null for a finding placed before it was recorded.
    /// </summary>
    public string? PlacedBy { get; set; }

    /// <summary>GitHub #155: where publish placed the finding: <c>inline</c>, <c>summary</c> or <c>below-bar</c>; null before it was recorded.</summary>
    public string? Placement { get; set; }

    public string FilePath { get; set; } = "";
    public int? LineStart { get; set; }
    public int? LineEnd { get; set; }
    public string Anchor { get; set; } = "";
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";

    /// <summary>GitHub #375: the opening part of <see cref="Body"/> that says what goes wrong for people; null when the reviewer gave one text.</summary>
    public string? Harm { get; set; }

    public string? Suggestion { get; set; }

    /// <summary>A unified-diff hunk around the anchor at the reviewed head.</summary>
    public string? Hunk { get; set; }

    public ReviewFindingStatus Status { get; set; }

    /// <summary>GitHub #384: a reply or the fix check says part of it is fixed. It keeps its open status and its severity until a check says fixed.</summary>
    public bool PartlyFixed { get; set; }

    /// <summary>GitHub #384: what the reply says is left of a partly fixed finding; null when nobody said.</summary>
    public string? Remaining { get; set; }
    public int RoundRaised { get; set; } = 1;
    public bool Posted { get; set; }

    // Metadata for the outbox on the save that records the posting.
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string? PostingMode { get; set; }

    /// <summary>
    /// GitHub #93: the proxy line a thread of a finding anchored outside the diff sits on, as JSON (path, line, rule, and the head
    /// and line of the one note saying the real line has since entered the diff). Null: the finding has no proxy thread.
    /// </summary>
    public string? HostAnchorJson { get; set; }

    /// <summary>The latest known resolved host thread, cleared when the host reports it reopened.</summary>
    public string? ObservedResolvedThreadId { get; set; }

    public ReviewSyncState SyncState { get; set; }
    public string? ExternalThreadUrl { get; set; }

    /// <summary>The code-host comment that opened the finding's thread; replies go to it.</summary>
    public string? ExternalCommentId { get; set; }

    /// <summary>The code-host thread id that resolves it, when the host gave one.</summary>
    public string? ExternalThreadId { get; set; }

    /// <summary>
    /// GitHub #335: people's reactions on <see cref="ExternalCommentId"/> as the last sync read them (who, which, when, removed), with how
    /// many the comment had, as JSON; null until a reaction was seen.
    /// </summary>
    public string? ReactionsJson { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public List<ReviewFindingEvent> Events { get; set; } = [];
}

/// <summary>A human response to a finding (design 6). Append-only.</summary>
public sealed class ReviewFindingEvent
{
    public Guid Id { get; set; }
    public Guid FindingId { get; set; }
    public ReviewFindingAction Action { get; set; }

    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string? ImportedCommentId { get; set; }

    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string? ObservedResolvedThreadId { get; set; }

    public string ActorLogin { get; set; } = "";
    public string? ActorDisplayName { get; set; }
    public ReviewReasonCategory? ReasonCategory { get; set; }
    public ReviewDismissScope? Scope { get; set; }
    public string? Text { get; set; }
    public ReviewSyncState SyncState { get; set; }
    public DateTime CreatedAt { get; set; }

    /// <summary>GitHub #133: the BYOA key the actor responded through ("via BYOA"); null for a response made directly.</summary>
    public Guid? ViaByoaKeyId { get; set; }

    /// <summary>
    /// GitHub #190: what an imported reply on Antiphon's own thread means; null for a response made in Antiphon, a reply on another
    /// reviewer's thread and rows from before #190. A person's correction is a learn signal, not a change to this row.
    /// </summary>
    public ReviewReplyIntent? Intent { get; set; }

    /// <summary>GitHub #190: the model's confidence in <see cref="Intent"/>; null when the regexes classified the reply.</summary>
    public double? IntentConfidence { get; set; }

    /// <summary>GitHub #190: who classified the reply: <c>model</c>, <c>regex</c> (the fast path) or <c>regex-fallback</c>.</summary>
    public string? IntentSource { get; set; }

    /// <summary>GitHub #190: the reply also gives a standing instruction (it applies beyond this PR).</summary>
    public bool StandingInstruction { get; set; }

    /// <summary>GitHub #190: the instruction taken from a standing-instruction or wrong-direction reply.</summary>
    public string? Instruction { get; set; }

    /// <summary>GitHub #190: where <see cref="Instruction"/> applies.</summary>
    public ReviewInstructionScope? InstructionScope { get; set; }

    /// <summary>GitHub #190: the path glob for a <see cref="ReviewInstructionScope.Path"/> scope.</summary>
    public string? InstructionPath { get; set; }

    /// <summary>GitHub #382: what the classifier answered, when a rule recorded something else as <see cref="Intent"/>.</summary>
    public ReviewReplyIntent? IntentPick { get; set; }

    /// <summary>GitHub #382: why a rule changed the reading, or the commit that backs a fix.</summary>
    public string? IntentNote { get; set; }

    /// <summary>GitHub #383: for a reply that asks for a fix, the account it asks; null when it names nobody.</summary>
    public string? RequestedFrom { get; set; }

    /// <summary>GitHub #388: the hash of the outcomes the classifier was offered; null for the built-in list.</summary>
    public string? IntentOptionSet { get; set; }

    /// <summary>GitHub #388: the outcome's name in <see cref="IntentOptionSet"/>; null for the built-in list.</summary>
    public string? IntentOption { get; set; }

    /// <summary>GitHub #388: the first reading against the bar, and the judge's (<c>ReviewReplyJudgement</c>); null when no bar applied.</summary>
    public string? IntentJudgementJson { get; set; }

    /// <summary>
    /// GitHub #363: the code-host operation the last sync attempt could not do: <c>reply</c> (nothing posted) or <c>resolve</c> (the
    /// reply posted, the thread was not resolved). Null when no attempt failed.
    /// </summary>
    public string? SyncFailedOperation { get; set; }

    /// <summary>GitHub #363: why: the failure kind (<c>Rejected</c>, <c>NotFound</c>, ..., or <c>NoAccess</c>), from the last attempt.</summary>
    public string? SyncErrorKind { get; set; }

    /// <summary>GitHub #363: the code host's message from the last failed attempt, or the note for a resolve skipped for access (#356).</summary>
    public string? SyncError { get; set; }

    /// <summary>GitHub #363: how many sync attempts failed (reset by a manual retry).</summary>
    public int SyncAttempts { get; set; }

    /// <summary>GitHub #363: when the last sync attempt ran.</summary>
    public DateTime? SyncAttemptedAt { get; set; }

    /// <summary>GitHub #363: a Pending event that failed is not tried again before this time (backoff); null is due now.</summary>
    public DateTime? SyncNextAttemptAt { get; set; }
}

/// <summary>
/// GitHub #190 (learn loop, #189): one durable learn signal, the input of learn proposals (#191) and their A/B eval gate (#192).
/// Append-only: a person's correction of a classification is a row of its own (<see cref="Kind"/>
/// <c>reply-intent-correction</c>) that names the row it corrects. Each added row is also published on the review event stream
/// (<c>review.learn.signal_recorded</c>).
/// </summary>
public sealed class ReviewLearnSignal
{
    public Guid Id { get; set; }

    /// <summary>
    /// <c>reply-intent</c> (a classified reply) or <c>reply-intent-correction</c> (a person corrected one). GitHub #335: <c>reaction</c>,
    /// a person's reaction on the finding's comment, whose <see cref="Confidence"/> is the weight it counts toward a proposal.
    /// </summary>
    public string Kind { get; set; } = "";

    public Guid RunId { get; set; }
    public Guid FindingId { get; set; }

    /// <summary>The finding event the reply was recorded as; null when there is none.</summary>
    public Guid? FindingEventId { get; set; }

    /// <summary>The run-local finding key, <c>F1</c>.</summary>
    public string FindingKey { get; set; } = "";

    /// <summary><c>owner/name</c>.</summary>
    public string Repo { get; set; } = "";

    public int? PrNumber { get; set; }
    public string? CheckId { get; set; }
    public ReviewReplyIntent Outcome { get; set; }

    /// <summary>The reply also gives a standing instruction (beyond this PR).</summary>
    public bool StandingInstruction { get; set; }

    /// <summary>The classifier's confidence in <see cref="Outcome"/>; null for the regexes and for a person's correction.</summary>
    public double? Confidence { get; set; }

    public string? Instruction { get; set; }
    public ReviewInstructionScope? Scope { get; set; }

    /// <summary>The path glob of a <see cref="ReviewInstructionScope.Path"/> scope.</summary>
    public string? ScopePath { get; set; }

    /// <summary>The thread the signal came from (the finding's code-host thread link).</summary>
    public string? SourceUrl { get; set; }

    /// <summary>The code-host comment the reply was.</summary>
    public string? SourceCommentId { get; set; }

    /// <summary>Who wrote the reply, or who made the correction.</summary>
    public string ActorLogin { get; set; } = "";

    /// <summary>Provenance: <c>model</c>, <c>regex</c>, <c>regex-fallback</c> or <c>user</c>.</summary>
    public string Classifier { get; set; } = "";

    /// <summary>The decision chain asked; null when no model answered.</summary>
    public string? Chain { get; set; }

    public string? Provider { get; set; }
    public string? Model { get; set; }

    /// <summary>GitHub #382: what the classifier answered, when a rule recorded something else as <see cref="Outcome"/>.</summary>
    public ReviewReplyIntent? ModelOutcome { get; set; }

    /// <summary>GitHub #388: the hash of the outcomes the classifier was offered; null for the built-in list.</summary>
    public string? OptionSet { get; set; }

    /// <summary>GitHub #388: the outcome's name in <see cref="OptionSet"/>; null for the built-in list.</summary>
    public string? Option { get; set; }

    /// <summary>GitHub #388: the first reading against the bar, and the judge's (<c>ReviewReplyJudgement</c>); null when no bar applied.</summary>
    public string? JudgementJson { get; set; }

    /// <summary>For a correction: the signal it corrects.</summary>
    public Guid? CorrectsSignalId { get; set; }

    public DateTime CreatedAt { get; set; }
}

/// <summary>A human gate and its queue item (design 11.3).</summary>
public sealed class ReviewGate
{
    public Guid Id { get; set; }
    public Guid RunId { get; set; }
    public ReviewGateKind Kind { get; set; }

    /// <summary>The workflow gate node, for example <c>human-approve</c>.</summary>
    public string? NodeId { get; set; }

    public int Iteration { get; set; }
    public ReviewQueueItemStatus Status { get; set; }
    public string? TeamKey { get; set; }
    public string? AssigneeLogin { get; set; }
    public string? AssigneeDisplayName { get; set; }
    public DateTime OpenedAt { get; set; }
    public DateTime? DecidedAt { get; set; }
    public ReviewGateDecision? Decision { get; set; }
    public string? DecidedBy { get; set; }

    /// <summary>GitHub #133: the BYOA key <see cref="DecidedBy"/> decided through ("via BYOA"); null for a direct decision.</summary>
    public Guid? DecidedViaByoaKeyId { get; set; }

    public string? SteerPrompt { get; set; }

    /// <summary>Why a human is needed (the fired approval rules, design 4.10).</summary>
    public List<string> Reasons { get; set; } = [];

    /// <summary>GitHub #227: <see cref="Reasons"/> as data (JSON: kind, text, and a check reason's id, title and severity); null before #227.</summary>
    public string? ReasonDetailsJson { get; set; }

    /// <summary>"Not me" passes, in order; random assignment skips these logins.</summary>
    public List<ReviewGatePass> Passes { get; set; } = [];

    /// <summary>
    /// GitHub #334: a person's approval on the code host seen at this gate (JSON: login, review id, approved head, what it did); null when
    /// none was seen.
    /// </summary>
    public string? HostApprovalJson { get; set; }

    /// <summary>
    /// GitHub #371: what became of a person's approval of an earlier head when this gate opened (JSON: login, that head, kept or withdrawn,
    /// and why); null when the rule is off or there was none.
    /// </summary>
    public string? EarlierApprovalJson { get; set; }

    /// <summary>GitHub #370: when <see cref="Decision"/>, an approval, was taken back; a new gate row then waits for a decision.</summary>
    public DateTime? UndoneAt { get; set; }

    public string? UndoneBy { get; set; }
}

/// <summary>One "not me" on a gate (design 11.3).</summary>
public sealed class ReviewGatePass
{
    public Guid Id { get; set; }
    public Guid GateId { get; set; }
    public string Login { get; set; } = "";
    public string Reason { get; set; } = "";
    public DateTime At { get; set; }
}

/// <summary>
/// GitHub #68: a decision on a watched review source's upstream commit: Accepted moves the source's effective pin from
/// <see cref="FromSha"/> to <see cref="ToSha"/> while the configured pin is still <see cref="ConfigSha"/>; Rejected records
/// that the commit was looked at and not taken. The rows are the audit trail.
/// </summary>
public sealed class ReviewSourcePinEvent
{
    public Guid Id { get; set; }
    public string SourceName { get; set; } = "";
    public string ConfigSha { get; set; } = "";
    public string FromSha { get; set; } = "";
    public string ToSha { get; set; } = "";
    public string Action { get; set; } = "";
    public string Actor { get; set; } = "";
    public string? Note { get; set; }
    public List<string> ChangedPaths { get; set; } = [];
    public DateTime At { get; set; }

    /// <summary>
    /// GitHub #119: the converted outputs the move flagged (<c>check:ID</c>, <c>instructions:path</c>), as declared by the
    /// source at the decision; null on rows from before #119.
    /// </summary>
    public List<string>? FlaggedOutputs { get; set; }

    /// <summary>GitHub #119: the conversion accepted with the commit: the agent's draft as proposed, or as the person edited it.</summary>
    public string? Draft { get; set; }

    /// <summary>GitHub #119: where <see cref="Draft"/> came from: <c>proposed</c>, <c>edited</c> or <c>manual</c> (no agent draft); null without a draft.</summary>
    public string? DraftOrigin { get; set; }

    /// <summary>
    /// GitHub #68 (layer overrides): for a watched layer upstream's re-merge, how the layer was merged (<c>agent</c> or <c>lock-refresh</c>), the
    /// model and its confidence, the hash of the layer's files before and after, and the pull request it was delivered as. Null on other rows.
    /// The approver is <see cref="Actor"/>.
    /// </summary>
    public string? MergeMethod { get; set; }

    public string? MergeModel { get; set; }

    public double? MergeConfidence { get; set; }

    public string? OldHash { get; set; }

    public string? NewHash { get; set; }

    public string? PullRequestUrl { get; set; }
}
