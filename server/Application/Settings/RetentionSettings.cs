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

    /// <summary>In-place worker archiving is independent of task deletion. Off leaves existing marks alone.</summary>
    public WorkerArchiveMode WorkerArchiveMode { get; set; } = WorkerArchiveMode.Off;
    public int WorkerArchiveBatchSize { get; set; } = 200;

    /// <summary>Hours after a complete recipient UserPrompt before clearing the serialized inbound envelope. Nonpositive disables the pass.</summary>
    public int ChannelInboundPayloadGraceHours { get; set; } = 24;

    public int TranscriptRetentionDays { get; set; } = 7;

    public int QueuedMessageRetentionDays { get; set; } = 30;

    public int SessionRetentionDays { get; set; } = 90;

    /// <summary>CARD-2896. Keep task deletion off (0) until pruning can protect tasks still in use.</summary>
    public int TaskRetentionDays { get; set; } = 0;

    /// <summary>
    /// CARD-2896 S2. What the task retention pass does with trees past <see cref="TaskRetentionDays"/>: nothing (Off), count
    /// and give reasons without writing (DryRun), record marks that start <see cref="TaskRetentionGraceDays"/> (Mark), or mark
    /// and then archive and delete the trees whose marks are due (Delete; S4: <c>task-retention restore</c> puts a tree back from
    /// its archive). Read live: the passes check it again between their write transactions, so Off stops them.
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

    /// <summary>
    /// CARD-2896 S3. Task rows per delete transaction (whole trees; a bigger tree goes alone). Nonpositive uses 50. At 50, the row
    /// locks were held about 0.4 s on an idle machine and up to 2.4 s measured under load (CARD-2896 S3b review), well inside
    /// <see cref="TaskRetentionTransactionSeconds"/>.
    /// </summary>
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
    /// CARD-2896 S4. Days a task tree archive is kept, counted from its archiving, or from its restore once it has been restored.
    /// The sweep deletes older archives only in mode Delete; DryRun and Mark count them; Off does nothing. Nonpositive keeps them.
    /// </summary>
    public int TaskRetentionArchiveDays { get; set; } = 365;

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
    /// CARD-1654, CARD-2896. Trees per chunk of the task retention mark pass's per-tree reads (restrict holds, the legacy floor).
    /// Nonpositive uses 100.
    /// </summary>
    public int TaskPruneBatchSize { get; set; } = 100;

    /// <summary>
    /// CARD-1658. Rows per batch for the row passes after the task passes (subscription-usage samples,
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

public enum WorkerArchiveMode { Off, DryRun, Execute }

/// <summary>CARD-2896 S2. See <see cref="RetentionSettings.TaskRetentionMode"/>.</summary>
public enum TaskRetentionMode
{
    Off,
    DryRun,
    Mark,
    Delete,
}

/// <summary>
/// CARD-2896. Refuses a mode number that names no mode and a negative grace period. Delete is accepted since S4 (archive
/// restore exists and its round trip is tested); deletion still needs a positive <see cref="RetentionSettings.TaskRetentionDays"/>.
/// </summary>
public sealed class RetentionSettingsValidator : Microsoft.Extensions.Options.IValidateOptions<RetentionSettings>
{
    public Microsoft.Extensions.Options.ValidateOptionsResult Validate(string? name, RetentionSettings options)
    {
        if (!Enum.IsDefined(options.WorkerArchiveMode))
            return Microsoft.Extensions.Options.ValidateOptionsResult.Fail("Retention:WorkerArchiveMode must be Off, DryRun or Execute.");
        if (options.WorkerArchiveBatchSize <= 0)
            return Microsoft.Extensions.Options.ValidateOptionsResult.Fail("Retention:WorkerArchiveBatchSize must be positive.");
        if (!Enum.IsDefined(options.TaskRetentionMode))
            return Microsoft.Extensions.Options.ValidateOptionsResult.Fail(
                $"Retention:TaskRetentionMode={(int)options.TaskRetentionMode} is not a mode. Use Off, DryRun, Mark or Delete.");
        if (options.TaskRetentionGraceDays < 0)
            return Microsoft.Extensions.Options.ValidateOptionsResult.Fail("Retention:TaskRetentionGraceDays cannot be negative.");
        return Microsoft.Extensions.Options.ValidateOptionsResult.Success;
    }
}
