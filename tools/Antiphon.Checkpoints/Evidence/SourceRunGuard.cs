using Antiphon.HostCleanup.Checkpoints;
using System.Text.Json;

namespace Antiphon.Checkpoints;

public sealed class SourceRunGuard
{
    private readonly object _gate = new();
    private readonly string _repository;
    private readonly Func<string, SourceObservation> _capture;
    private readonly SourceEvidence _evidence;
    private string? _reason;

    public SourceRunGuard(string repository, SourceEvidence evidence,
        Func<string, SourceObservation>? capture = null)
    {
        _repository = repository;
        _capture = capture ?? (evidence.UsesHead ? SourceSnapshot.CaptureHead : new SourceSnapshot().Capture);
        _evidence = evidence;
    }

    public string? Reason { get { lock (_gate) return _reason; } }

    public bool Observe()
    {
        lock (_gate)
        {
            var current = _capture(_repository);
            _evidence.End = current;
            var observed = SourceEvidence.StateOf(_evidence.Start, current);
            if (observed == "unknown") _reason ??= "source_unknown";
            else if (observed == "changed") _reason ??= "source_changed";
            _evidence.State = _reason switch
            {
                "source_unknown" => "unknown",
                "source_changed" => "changed",
                _ => observed,
            };
            return _reason is null;
        }
    }

    public SourceEvidence Copy(string buildSource)
    {
        lock (_gate)
            return new SourceEvidence
            {
                Version = _evidence.Version,
                SourceMode = _evidence.SourceMode,
                Start = _evidence.Start,
                End = _evidence.End,
                State = _evidence.State,
                BuildSource = buildSource,
                CleanSource = _evidence.CleanSource,
                ExternalInputs = _evidence.ExternalInputs,
            };
    }
}

public sealed class CheckpointBuildBinding
{
    public int Version { get; set; } = 1;
    public string RepositoryRoot { get; set; } = "";
    public string Project { get; set; } = "";
    public string OutputPath { get; set; } = "";
    public List<string> Properties { get; set; } = [];
    public string? Commit { get; set; }
    public string? Fingerprint { get; set; }
    public string SourceState { get; set; } = "unknown";
    // CARD-2368: BuildStep.ReferenceFolderDefault of RepositoryRoot when the build ran; a replay recomputes and compares it.
    public string? RefFolderDefault { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CleanExternalInputs? ExternalInputs { get; set; }

    public static CheckpointBuildBinding Expected(string root, string project, string output,
        IReadOnlyList<string> properties, SourceObservation source)
    {
        var projectFull = Path.GetFullPath(Path.Combine(root, project));
        return new()
    {
        RepositoryRoot = NormalizeDirectory(root),
        Project = NormalizeDirectory(projectFull),
        OutputPath = NormalizeDirectory(Path.Combine(ProjectWriteRoots.DirectoryOf(projectFull), output)),
        Properties = properties.Select(value => value["--property:".Length..]).Order(StringComparer.Ordinal).ToList(),
        Commit = source.Commit,
        Fingerprint = source.Fingerprint,
        SourceState = source.DirtyFiles == 0 ? "clean" : source.CaptureStatus == "known" ? "dirty" : "unknown",
        RefFolderDefault = BuildStep.ReferenceFolderDefault(root),
    };
    }

    public string PathName => Path.Combine(OutputPath, "checkpoint-build-source.json");

    public static string NormalizeDirectory(string path)
    {
        var full = Path.GetFullPath(path);
        // Preserve filesystem roots, including drive and UNC roots, while removing
        // all optional trailing separators from ordinary directory paths.
        return full.Length > Path.GetPathRoot(full)!.Length
            ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : full;
    }

    public string Check(CheckpointCleanupContext? context = null)
    {
        context ??= CheckpointCleanupDefaults.Context;
        if (!context.Io.FileExists(PathName)) return "unknown";
        try
        {
            var actual = ReceiptJson.Read<CheckpointBuildBinding>(context, PathName, CheckpointApp.Json);
            if (actual is null || actual.Version != 1) return "mismatch";
            var rootComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(NormalizeDirectory(actual.RepositoryRoot), NormalizeDirectory(RepositoryRoot), rootComparison) ||
                !string.Equals(NormalizeDirectory(actual.Project), NormalizeDirectory(Project), rootComparison) ||
                !string.Equals(NormalizeDirectory(actual.OutputPath), NormalizeDirectory(OutputPath), rootComparison) ||
                actual.Commit != Commit || actual.Fingerprint != Fingerprint || actual.SourceState != SourceState ||
                actual.RefFolderDefault != RefFolderDefault ||
                !actual.Properties.SequenceEqual(Properties, StringComparer.Ordinal) ||
                actual.ExternalInputs?.Digest != ExternalInputs?.Digest) return "mismatch";
            return "verified";
        }
        catch (Exception) { return "mismatch"; }
    }

    public string? Invalidate(CheckpointCleanupContext? context = null)
    {
        context ??= CheckpointCleanupDefaults.Context;
        var write = new CheckpointWrite(context);
        var reason = write.Preflight(RepositoryRoot, [OutputPath]);
        if (reason is not null) return reason;
        if (context.Io.FileExists(PathName)) return "pre-existing-build-source";
        return context.Io.DirectoryExists(OutputPath) || context.Io.FileExists(OutputPath) ? "pre-existing-output" : null;
    }

    public string? Write(DateTimeOffset? buildExited = null, CheckpointCleanupContext? context = null)
    {
        context ??= CheckpointCleanupDefaults.Context;
        var write = new CheckpointWrite(context);
        var preflight = write.Preflight(RepositoryRoot, [PathName]);
        if (preflight is not null) return preflight;
        if (context.Io.FileExists(PathName)) return "pre-existing-build-source";
        var written = write.Text(PathName, JsonSerializer.Serialize(this, CheckpointApp.Json), write.Under(OutputPath));
        // A direct qualification build also writes source stamps. The checkpoint
        // producers check the ledger before they certify custody for a receipt.
        return written ?? new CheckpointOutputLedger(context).Seal(OutputPath, buildExited, recordContents: true);
    }
}
