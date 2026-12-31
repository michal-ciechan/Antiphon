namespace Antiphon.Server.Application.Settings;

/// <summary>
/// Per-table data-retention windows (CARD-0044). A value <c>&lt;= 0</c> disables that table's
/// pass — an explicit off-switch, unlike the audit knob that used to be read by nothing.
/// Session/task/audit windows are bound here so later slices share one settings object; slices
/// 1-3 act on transcripts, queued messages, sessions, and task trees.
/// </summary>
public sealed class RetentionSettings
{
    public const string SectionName = "Retention";

    /// <summary>Hours after a complete recipient UserPrompt before clearing the serialized inbound envelope. Nonpositive disables the pass.</summary>
    public int ChannelInboundPayloadGraceHours { get; set; } = 24;

    public int TranscriptRetentionDays { get; set; } = 7;

    public int QueuedMessageRetentionDays { get; set; } = 30;

    public int SessionRetentionDays { get; set; } = 90;

    /// <summary>CARD-2896. Keep task deletion off (0) until pruning can protect tasks still in use.</summary>
    public int TaskRetentionDays { get; set; } = 0;

    /// <summary>
    /// CARD-2896 S2. What the task retention pass does with trees past <see cref="TaskRetentionDays"/>: nothing (Off), count
    /// and give reasons without writing (DryRun), or record marks that start <see cref="TaskRetentionGraceDays"/> (Mark).
    /// Delete is refused until archive restore exists and its round trip is tested (S4); <see cref="RetentionSettingsValidator"/>
    /// rejects it. Read live: the pass checks it again between its write transactions.
    /// </summary>
    public TaskRetentionMode TaskRetentionMode { get; set; } = TaskRetentionMode.Off;

    /// <summary>CARD-2896 S2. Days a marked tree must stay unchanged before it may go. A changed fingerprint restarts the wait.</summary>
    public int TaskRetentionGraceDays { get; set; } = 30;

    /// <summary>CARD-2896 S2. Wall-clock budget of one mark pass; it stops writing marks when spent. Nonpositive uses 120.</summary>
    public int TaskRetentionSweepSeconds { get; set; } = 120;

    /// <summary>
    /// CARD-2896 S3. Command timeout of each read statement of the task retention passes (the whole-table reads of the mark pass, the
    /// statistics check). The default 30 s is too short on a slow disk. Nonpositive uses 300.
    /// </summary>
    public int TaskRetentionCommandSeconds { get; set; } = 300;

    /// <summary>
    /// CARD-2896 S3. How long a delete transaction waits for a member row lock before it gives way to the writer holding it. It is
    /// kept below half the server's deadlock_timeout whatever is set here. Nonpositive uses 500.
    /// </summary>
    public int TaskRetentionLockTimeoutMilliseconds { get; set; } = 500;

    /// <summary>
    /// CARD-2896 S3. Time limit of one delete transaction, from its first lock to its commit: each statement gets what is left as its
    /// statement_timeout, and the transaction rolls back when it runs out. Writers that touch a locked tree wait at most this long.
    /// Nonpositive uses 10.
    /// </summary>
    public int TaskRetentionTransactionSeconds { get; set; } = 10;

    /// <summary>CARD-2896 S3. Task rows per delete transaction (whole trees; a bigger tree goes alone). Nonpositive uses 50.</summary>
    public int TaskRetentionDeleteBatchTasks { get; set; } = 50;

    /// <summary>CARD-2896 S3. Rows one tree's archive may hold; a bigger tree stays and is reported. Nonpositive uses 20000.</summary>
    public int TaskRetentionMaxTreeRows { get; set; } = 20_000;

    /// <summary>
    /// CARD-2896 S3. Bytes of row text one tree's archive may hold in memory before compression; a bigger tree stays and is reported.
    /// Nonpositive uses 16777216 (16 MiB). Measured (S3a review): row text costs about 15 times its size in memory while archived.
    /// </summary>
    public long TaskRetentionMaxTreeBytes { get; set; } = 16L * 1024 * 1024;

    /// <summary>
    /// CARD-2896 S3. Bytes of row text one delete transaction may archive; the trees past it wait for the next transaction (a single
    /// tree is held to <see cref="TaskRetentionMaxTreeBytes"/> alone). Sized in SQL before any row is read. Nonpositive uses 8388608 (8 MiB).
    /// </summary>
    public long TaskRetentionMaxBatchBytes { get; set; } = 8L * 1024 * 1024;

    /// <summary>
    /// Append-only subscription-usage samples (CARD-0143). Independent of session liveness —
    /// the quota fact outlives the session that collected it.
    /// </summary>
    public int SubscriptionUsageRetentionDays { get; set; } = 30;

    /// <summary>
    /// CARD-1446 D-5. <c>WorktreeResidueRunCandidates</c> rows whose Outcome is <c>Held</c> or <c>Preview</c> and
    /// whose <c>EvaluatedAt</c> is older than this many days are deleted; run headers and action rows
    /// (<c>Queued</c>, <c>Refused</c>, <c>Partial</c>, <c>Removed</c>) are kept so every queued cleanup keeps its
    /// provenance. Nonpositive disables the pass.
    /// </summary>
    public int WorktreeResidueHeldRowRetentionDays { get; set; } = 30;

    /// <summary>How often <c>DataRetentionHostedService</c> runs. <c>&lt;= 0</c> disables the hosted sweep.</summary>
    public int SweepHours { get; set; } = 6;

    /// <summary>
    /// CARD-1654. Candidate task-tree roots examined per prune batch, in RootTaskId order. Each
    /// batch is its own eligibility query and delete transaction. Nonpositive uses 100.
    /// </summary>
    public int TaskPruneBatchSize { get; set; } = 100;

    /// <summary>
    /// CARD-1654. Command timeout for each task-prune batch statement. Sized for
    /// <see cref="TaskPruneBatchSize"/> roots, not the whole table. Nonpositive uses 60.
    /// </summary>
    public int TaskPruneBatchCommandTimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// CARD-1654. Batches one sweep may run before it stops. The scan cursor carries to the next
    /// sweep, so a backlog is pruned across sweeps. Nonpositive uses 50.
    /// </summary>
    public int TaskPruneMaxBatchesPerSweep { get; set; } = 50;

    /// <summary>
    /// CARD-1662. Failed task-prune batch attempts one sweep may spend. When a root range ends with
    /// the sweep at or past this many failed attempts, the Tasks pass stops for this sweep, reports
    /// Failed and the later passes run; the scan resumes after that range next sweep. The budget is read
    /// only when a range ends and a range gets its three attempts, so one sweep can spend up to this
    /// value plus two failed attempts (CARD-1670: 1 allows 3, 6 allows 8). Nonpositive uses 6.
    /// </summary>
    public int TaskPruneMaxFailedAttemptsPerSweep { get; set; } = 6;

    /// <summary>
    /// CARD-1658. Rows per batch for the row passes after Tasks (subscription-usage samples,
    /// worktree-residue Held/Preview rows, the audit FullContent archive). Each batch is one bounded
    /// statement. Nonpositive uses 1000.
    /// </summary>
    public int RowPruneBatchSize { get; set; } = 1000;

    /// <summary>
    /// CARD-1658. Command timeout for each row-pass batch statement, sized for
    /// <see cref="RowPruneBatchSize"/> rows. Nonpositive uses 60.
    /// </summary>
    public int RowPruneBatchCommandTimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// CARD-1658. Batches each row pass may run per sweep; the rest waits for the next sweep.
    /// Nonpositive uses 50.
    /// </summary>
    public int RowPruneMaxBatchesPerSweep { get; set; } = 50;

    /// <summary>
    /// GitHub #394. Ended sessions the duplicate-queue-row pass looks at per sweep: those with reported copies first, then the
    /// others in id order. A session found clean is not searched again unless it gets new rows; that is stored, so a restart
    /// does not search it again either. Nonpositive switches the pass off.
    /// </summary>
    public int DuplicateQueueRowSessionsPerSweep { get; set; } = 200;

    /// <summary>
    /// GitHub #394. Whether the duplicate-queue-row pass deletes. Off by default: the pass then only searches, counts and logs the
    /// copies it would delete (and stores its report), and deletes nothing. Once on, a session reported at least nine tenths of
    /// <see cref="SweepHours"/> earlier is cleaned at the next sweep.
    /// </summary>
    public bool DuplicateQueueRowDeleteEnabled { get; set; }

    /// <summary>GitHub #394. Rows per delete batch of the duplicate-queue-row pass. Nonpositive uses 5000.</summary>
    public int DuplicateQueueRowBatchSize { get; set; } = 5000;

    /// <summary>
    /// GitHub #394. Command timeout of each statement of the duplicate-queue-row pass. Finding the copies reads every queue row
    /// without a uuid of one session, millions in the worst case. Nonpositive uses 300.
    /// </summary>
    public int DuplicateQueueRowCommandTimeoutSeconds { get; set; } = 300;
}

/// <summary>CARD-2896 S2. See <see cref="RetentionSettings.TaskRetentionMode"/>.</summary>
public enum TaskRetentionMode
{
    Off,
    DryRun,
    Mark,
    Delete,
}

/// <summary>
/// CARD-2896. Refuses <see cref="TaskRetentionMode.Delete"/> until restore exists and its round trip is tested, so neither a
/// settings file nor a database override can turn task deletion on. A negative grace period is refused too.
/// </summary>
public sealed class RetentionSettingsValidator : Microsoft.Extensions.Options.IValidateOptions<RetentionSettings>
{
    public Microsoft.Extensions.Options.ValidateOptionsResult Validate(string? name, RetentionSettings options)
    {
        if (!Enum.IsDefined(options.TaskRetentionMode))
            return Microsoft.Extensions.Options.ValidateOptionsResult.Fail(
                $"Retention:TaskRetentionMode={(int)options.TaskRetentionMode} is not a mode. Use Off, DryRun or Mark.");
        if (options.TaskRetentionMode == TaskRetentionMode.Delete)
            return Microsoft.Extensions.Options.ValidateOptionsResult.Fail(
                "Retention:TaskRetentionMode=Delete is refused until task archive restore exists (CARD-2896 S4). Use Off, DryRun or Mark.");
        if (options.TaskRetentionGraceDays < 0)
            return Microsoft.Extensions.Options.ValidateOptionsResult.Fail("Retention:TaskRetentionGraceDays cannot be negative.");
        return Microsoft.Extensions.Options.ValidateOptionsResult.Success;
    }
}
