using Antiphon.HostCleanup.Checkpoints;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Antiphon.Checkpoints;

public sealed class SourceRunGuard
{
    private readonly object _gate = new();
    private readonly string _repository;
    private readonly Func<string, SourceObservation> _capture;
    private readonly SourceEvidence _evidence;
    private string? _reason;

    public SourceRunGuard(string repository, SourceEvidence evidence,
        Func<string, SourceObservation>? capture = null) : this(repository, evidence, capture, null)
    {
    }

    internal SourceRunGuard(string repository, SourceEvidence evidence,
        Func<string, SourceObservation>? capture, ICheckpointGit? git)
    {
        _repository = repository;
        _capture = capture ?? SourceSnapshot.CaptureFor(git);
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

// The record a successful checkpoint build leaves in the project's standard obj/ (checkpoint-build-source.json): the
// commit, source fingerprint and properties it built, and the length and write time of each built entry assembly
// under the project's bin/. A --no-build row is verified when the record matches its source and properties and those
// assemblies are unchanged since. Seals bind metadata only, never the contents of build outputs.
public sealed class CheckpointBuildBinding
{
    public const string FileName = "checkpoint-build-source.json";

    [JsonRequired]
    public int Version { get; set; } = 2;
    public string RepositoryRoot { get; set; } = "";
    public string Project { get; set; } = "";
    public string OutputPath { get; set; } = "";
    public List<string> Properties { get; set; } = [];
    public string? Commit { get; set; }
    public string? Fingerprint { get; set; }
    public string SourceState { get; set; } = "unknown";
    public List<BuiltAssembly> Assemblies { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BuildSeal? Seal { get; set; }
    internal BuildSeal? Reused { get; private set; }
    internal string? ReuseRefused { get; private set; }
    private string? _environmentKey;

    public static CheckpointBuildBinding Expected(string root, string project,
        IReadOnlyList<string> properties, SourceObservation source)
    {
        var projectFull = Path.GetFullPath(Path.Combine(root, project));
        return new()
        {
            RepositoryRoot = NormalizeDirectory(root),
            Project = NormalizeDirectory(projectFull),
            OutputPath = NormalizeDirectory(Path.Combine(ProjectWriteRoots.DirectoryOf(projectFull), "obj")),
            Properties = properties.Select(value => value["--property:".Length..]).Order(StringComparer.Ordinal).ToList(),
            Commit = source.Commit,
            Fingerprint = source.Fingerprint,
            SourceState = source.DirtyFiles == 0 ? "clean" : source.CaptureStatus == "known" ? "dirty" : "unknown",
        };
    }

    public string PathName => Path.Combine(OutputPath, FileName);

    public static string NormalizeDirectory(string path)
    {
        var full = Path.GetFullPath(path);
        // Preserve filesystem roots, including drive and UNC roots, while removing
        // all optional trailing separators from ordinary directory paths.
        return full.Length > Path.GetPathRoot(full)!.Length
            ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : full;
    }

    // A miss prepares this run's seal for the ordinary successful build write. No record is changed on admission.
    // Older records still serve explicit --no-build, but cannot authorize skipping a requested build.
    internal bool TryReuse(SourceEvidence source, string? expectedSha, string environmentKey, string runId, string log,
        CheckpointCleanupContext context)
    {
        if (expectedSha is null || Commit != expectedSha || SourceState != "clean"
            || source.Start.CaptureStatus != "known" || string.IsNullOrEmpty(Fingerprint))
        {
            ReuseRefused = "source-ineligible";
            return false;
        }
        var sdk = HostSnapshot.ReadDotnetVersion(RepositoryRoot);
        if (string.IsNullOrWhiteSpace(sdk) || sdk == "unknown")
        {
            ReuseRefused = "sdk-unknown";
            return false;
        }

        var rid = RuntimeInformation.RuntimeIdentifier;
        var tool = typeof(CheckpointBuildBinding).Module.ModuleVersionId.ToString("N");
        _environmentKey = environmentKey;
        var check = Check(context, out var record);
        var prior = record?.Seal;
        if (prior is not null && prior.SdkVersion == sdk && prior.RuntimeIdentifier == rid && prior.ToolBinding == tool
            && prior.IsConsistent() && prior.BindingDigest == record!.Digest(prior, environmentKey))
        {
            Reused = prior;
            return true;
        }
        ReuseRefused = check != "verified" ? check : prior is null ? "unsealed" : "seal-mismatch";
        Seal = new BuildSeal(runId, log, default, sdk, rid, tool);
        return false;
    }

    public string Check(CheckpointCleanupContext? context = null) =>
        Check(context ?? CheckpointCleanupDefaults.Context, out _);

    // Bind the producer and the exact record together. An expired log is still a reference, never a required read.
    private string Digest(BuildSeal seal, string environmentKey) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version, RepositoryRoot, Project, OutputPath, Properties, Commit, Fingerprint, SourceState, Assemblies,
            environmentKey, producer = seal with { BindingDigest = null },
        })));

    private string Check(CheckpointCleanupContext context, out CheckpointBuildBinding? record)
    {
        record = null;
        if (!context.Io.FileExists(PathName)) return "unknown";
        try
        {
            var actual = ReceiptJson.Read<CheckpointBuildBinding>(context, PathName, CheckpointApp.Json);
            if (actual is null || actual.Version != 2) return "mismatch";
            var rootComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(NormalizeDirectory(actual.RepositoryRoot), NormalizeDirectory(RepositoryRoot), rootComparison) ||
                !string.Equals(NormalizeDirectory(actual.Project), NormalizeDirectory(Project), rootComparison) ||
                !string.Equals(NormalizeDirectory(actual.OutputPath), NormalizeDirectory(OutputPath), rootComparison) ||
                actual.Commit != Commit || actual.Fingerprint != Fingerprint || actual.SourceState != SourceState ||
                !actual.Properties.SequenceEqual(Properties, StringComparer.Ordinal)) return "mismatch";
            if (actual.Assemblies.Count == 0 || !actual.Assemblies.SequenceEqual(BuiltAssemblies(Project))) return "mismatch";
            record = actual;
            return "verified";
        }
        catch (Exception) { return "mismatch"; }
    }

    // Before a build: the previous record goes, so an interrupted or failed build never leaves one that verifies. A
    // tracked record, or one reached through a link or outside the repository, is refused and kept (Write's preflight).
    public string? Invalidate(CheckpointCleanupContext? context = null)
    {
        context ??= CheckpointCleanupDefaults.Context;
        var refusal = new CheckpointWrite(context).Preflight(RepositoryRoot, [PathName]);
        if (refusal is not null) return refusal;
        try
        {
            if (context.Io.FileExists(PathName)) File.Delete(PathName);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "build-record-unremovable: " + ex.GetType().Name;
        }
    }

    public string? Write(DateTimeOffset? buildExited = null, CheckpointCleanupContext? context = null)
    {
        context ??= CheckpointCleanupDefaults.Context;
        Assemblies = BuiltAssemblies(Project);
        if (Seal is not null && _environmentKey is not null)
        {
            Seal = Seal with { SealedAtUtc = buildExited ?? context.Time.GetUtcNow() };
            Seal = Seal with { BindingDigest = Digest(Seal, _environmentKey) };
        }
        var write = new CheckpointWrite(context);
        return write.Text(PathName, JsonSerializer.Serialize(this, CheckpointApp.Json), write.Under(OutputPath));
    }

    // The entry assembly as each configuration and framework under bin/ holds it (bin/<Configuration>/<TFM>/<name>.dll).
    internal static List<BuiltAssembly> BuiltAssemblies(string project)
    {
        // A project folder without one project file names its assembly after the folder (tests/Antiphon.Tests).
        var hasFile = ProjectWriteRoots.TryFindProjectFile(project, out var found, out _);
        var directory = hasFile ? ProjectWriteRoots.DirectoryOf(found!) : project;
        var bin = Path.Combine(directory, "bin");
        if (!Directory.Exists(bin)) return [];
        var name = (hasFile ? Path.GetFileNameWithoutExtension(found!) : Path.GetFileName(directory)) + ".dll";
        return Directory.EnumerateFiles(bin, name, SearchOption.AllDirectories)
            .Select(path => new FileInfo(path))
            .Select(info => new BuiltAssembly(Path.GetRelativePath(directory, info.FullName).Replace('\\', '/'),
                info.Length, info.LastWriteTimeUtc.Ticks))
            .OrderBy(item => item.Path, StringComparer.Ordinal)
            .ToList();
    }
}

public sealed record BuiltAssembly(string Path, [property: JsonRequired] long Length, [property: JsonRequired] long WriteTicks);

public sealed record BuildSeal(string ProducerRunId, string ProducerBuildLog, [property: JsonRequired] DateTimeOffset SealedAtUtc,
    string SdkVersion, string RuntimeIdentifier, string ToolBinding)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BindingDigest { get; init; }

    internal bool IsConsistent()
    {
        if (SealedAtUtc == default || BindingDigest is not { Length: 64 } || !BindingDigest.All(char.IsAsciiHexDigit)
            || string.IsNullOrWhiteSpace(SdkVersion) || SdkVersion == "unknown" || string.IsNullOrWhiteSpace(RuntimeIdentifier)
            || !Guid.TryParseExact(ToolBinding, "N", out _) || !CheckpointOutputNames.IsPathSegment(ProducerRunId))
            return false;

        // Receipts can be validated on a different OS from the producer.
        var path = ProducerBuildLog.Replace('\\', '/');
        if (!path.StartsWith('/') && !(path.Length > 2 && char.IsAsciiLetter(path[0]) && path[1..3] == ":/"))
            return false;
        var parts = path.Split('/');
        return !parts.Any(part => part is "." or "..") && parts switch
        {
            [.., var run, "builds", var id, "build.log"] => run == ProducerRunId && OutputCleanup.IsIsolatedOutputId(id),
            [.., var run, "build.log"] => run == ProducerRunId,
            _ => false,
        };
    }
}
