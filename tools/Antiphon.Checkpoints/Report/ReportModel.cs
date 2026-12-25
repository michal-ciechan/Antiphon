using System.Text.Json.Serialization;

namespace Antiphon.Checkpoints;

public sealed class ReportModel
{
    // Additive, read-only ownership metadata: older receipts remain readable.
    public string ToolOwner => SafeWrite.Marker;
    public string? MarkdownSha256 { get; set; }
    public int SchemaVersion { get; set; } = 2;
    public RunBudgetEvidence? Budget { get; set; }
    public List<ReportModel> Attempts { get; set; } = [];
    public SourceEvidence Source { get; set; } = new();
    public string RunId { get; set; } = "";
    public string? ManifestPath { get; set; }
    public string ManifestHash { get; set; } = "";
    public string Commit { get; set; } = "";
    public string Branch { get; set; } = "";
    public string Worktree { get; set; } = "";

    // "off" when the build skipped Roslyn analyzers (the inner-loop default), "on" when it ran them; null on older receipts.
    public string? Analyzers { get; set; }
    public ReportHost Host { get; set; } = new();
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset EndedAt { get; set; }
    public double WallSeconds { get; set; }
    public double SequentialEquivalentSeconds { get; set; }
    public int ExitCode { get; set; }
    public string? Reason { get; set; }
    public string Verdict { get; set; } = "GREEN";
    public List<ReportBuild> Builds { get; set; } = [];
    public List<ReportRow> Rows { get; set; } = [];
    public List<string> Unlisted { get; set; } = [];

    // Rows that ran in the project that compiles their classes instead of the plan's. Omitted when there are none, so
    // every other receipt keeps its bytes.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<RowRedirect>? Redirects { get; set; }
    public string? Evidence { get; set; }
    public bool CleanedOutputs { get; set; }
    public List<string> CleanupRefusals { get; set; } = [];
    public List<string> OutputNames { get; set; } = [];
    public List<string> OutputPaths { get; set; } = [];
    public int MaxConcurrentRows { get; set; }
    public int MaxConcurrentBuilds { get; set; }
}

public sealed class ReportHost
{
    public string Os { get; set; } = "";
    public int Cores { get; set; }
    public long MemAvailableMb { get; set; }
    public string LoadAvg { get; set; } = "";
}

public sealed class ReportBuild
{
    public SourceEvidence Source { get; set; } = new();
    /// <summary>The build's name (BuildLabel). Receipts from before 2026-12-21 were built in a folder of this name.</summary>
    public string Id { get; set; } = "";
    public string Project { get; set; } = "";
    /// <summary>The folder the build wrote, below the worktree; null in receipts from before 2026-12-25.</summary>
    public string? Output { get; set; }
    public string State { get; set; } = "";
    public double Seconds { get; set; }
    public string Slot { get; set; } = "";
    public string? SlotReason { get; set; }
    public int WaitedSeconds { get; set; }
    public double? ExecutedSeconds { get; set; }
    public double? WallSeconds { get; set; }
    public string? TerminalReason { get; set; }
    // CARD-1356: the deadline the build ran under, in minutes.
    public int DeadlineMinutes { get; set; }
}

public sealed class ReportRow
{
    public SourceEvidence Source { get; set; } = new();
    public string Id { get; set; } = "";
    public string? Group { get; set; }
    public string? Filter { get; set; }
    public string? Command { get; set; }
    public string? Build { get; set; }
    public string State { get; set; } = "";
    public int ExitCode { get; set; }
    public string? Slot { get; set; }
    public string? SlotReason { get; set; }
    public int WaitedSeconds { get; set; }
    public double? ExecutedSeconds { get; set; }
    public double? WallSeconds { get; set; }
    public string? TerminalReason { get; set; }
    public int? Executed { get; set; }
    public int? Passed { get; set; }
    public int? Failed { get; set; }
    public int? Skipped { get; set; }
    public int Reruns { get; set; }
    public string? Trx { get; set; }
    public double Seconds { get; set; }
    public string? Line { get; set; }
    public List<ReportFailure> Failures { get; set; } = [];
    public List<string> RerunLines { get; set; } = [];
    public List<SlowClass> SlowClasses { get; set; } = [];
    public int Attempt { get; set; } = 1;
    public RepeatEvidence? Repeat { get; set; }
    public PhaseTimings? Timings { get; set; }

    // Console and report.md only. The strict receipt reader requires every serialized
    // reference property, so this diagnostic stays out of report.json.
    [JsonIgnore]
    public string? JournalDiagnostic { get; set; }
}

public sealed class ReportFailure
{
    public string Name { get; set; } = "";
    public string Message { get; set; } = "";
    public string StackTrace { get; set; } = "";
    public string StdOut { get; set; } = "";
    public string? Baseline { get; set; }
    public double DurationSeconds { get; set; }
}
