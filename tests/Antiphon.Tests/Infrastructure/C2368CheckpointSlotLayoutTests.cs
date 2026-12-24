using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Checkpoints;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.Checkpoints;
using Shouldly;
using TUnit.Core;
using Scratch = Antiphon.SessionRunner.Tests.C0824SlotScratch;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-2368. Fresh Linux checkpoint output must not leave a name the runner's Linux reset guard protects
/// (a direct <c>refs</c> child, or a <c>.Git</c>-suffixed project directory), so a released workspace slot
/// returns Free and is leased again instead of being quarantined. Every method reads real build output or
/// real SDK evaluation; the slot cycles run the production pool, Git and the image-installed holder observer.
/// Plan: docs/superpowers/plans/2026-12-08-card-2368-checkpoint-output-layout-plan.md.
/// </summary>
// Provisional budgets (plan, Performance budget): a slot cycle is a few seconds of Git and observer starts;
// an SDK evaluation is 1-2 s. Timeouts are about 2x the provisional estimate per method.
[Category("Integration")]
[NativeLinuxOnly("CARD-2368 Linux-only by construction: the Linux workspace slot reset and the /proc holder observer")]
// Not [SharedCheckoutChild]: that marker is for the Checkpoints split. The SDK evaluations start in the shared checkout,
// so the class keeps the assembly-local process limiter.
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class C2368CheckpointSlotLayoutTests
{
    private const string LegacyGitProject = "Antiphon.Server.Git";
    private const string GitProjectName = "Antiphon.Server.GitOperations";
    private const string GitProjectPath = "src/" + GitProjectName + "/" + GitProjectName + ".csproj";
    private const string LegacyGitProjectPath = "src/" + LegacyGitProject + "/" + LegacyGitProject + ".csproj";
    private const string GitAssembly = "Antiphon.Server.Git";
    private const string CopyLeaf = "compilation-references";
    private const string Folder = "RefAssembliesFolderName";
    private const string Observer = "/usr/local/lib/antiphon-workspace-holder-probe";
    private static readonly TimeSpan EvaluationTimeout = TimeSpan.FromMinutes(2);

    // CP-1 (red before the producer fix) and CP-2 (green after). R-1, R-3, V-1, V-2, R-5.
    [Test]
    [Explicit]
    [Timeout(240_000)]
    public async Task C2368_CheckpointOutputReleasesAndReusesSlot(CancellationToken ct)
    {
        var build = ProducerBuild.Read();
        var direct = build.ReferenceAssembly();
        var intermediate = build.GitAssets();

        // Since 2026-12-21 the checkpoint output is the standard bin/, which a warm reset keeps on purpose (KeepList), so the
        // guarded Linux delete that refuses a refs entry only meets the reference copy on a cold reset (or a CARD-2682 trim,
        // which uses the same delete). Both cycles are cold: each must still delete the payload and reuse the slot.
        var records = new List<CycleRecord>
        {
            await CycleAsync("direct-reference-copy", direct.Relative.Replace("/compilation-references/", "/refs/"), direct.Source, cold: true, ct),
            await CycleAsync("git-project-intermediate", intermediate.Relative, intermediate.Source, cold: true, ct),
        };

        var violations = new List<string>();
        if (direct.Leaf != CopyLeaf)
            violations.Add($"direct: reference copy leaf '{direct.Leaf}', expected '{CopyLeaf}'");
        if (Directory.Exists(Path.Combine(build.Output, "refs")))
            violations.Add("direct: the fresh output still holds a direct refs child");
        if (intermediate.ProjectPath != GitProjectPath)
            violations.Add($"intermediate: Git assets project path '{intermediate.ProjectPath}', expected '{GitProjectPath}'");
        foreach (var record in records)
            violations.AddRange(ReuseViolations(record));

        violations.ShouldBeEmpty("slot reuse contract\n" + Describe(build, direct, intermediate, records));
    }

    // G-1 / PC-1. Since 2026-12-21 the folder is a tracked definition (Directory.Build.props, every non-Windows build),
    // so checkpoint and ordinary builds share one standard bin/ and the checkpoint step adds nothing to its command line.
    [Test]
    [Explicit]
    [Timeout(30_000)]
    public void C2368_ReferenceFolderIsATrackedLinuxDefault()
    {
        var build = BuildStep.BuildArguments("tests/Antiphon.Tests", BuildStep.PropertyArguments([]), 0);
        FolderValue(build).ShouldBe("absent", "the checkpoint build command line");
        File.ReadAllText(Path.Combine(CheckpointFixtures.RepoRoot, "Directory.Build.props")).ShouldContain(
            "<RefAssembliesFolderName>" + CopyLeaf + "</RefAssembliesFolderName>");
    }

    // G-2 / PC-2. Real SDK evaluation of the restored Antiphon.Tests project: the tracked definition names the folder on
    // native Linux, the SDK default stays elsewhere, and an explicit global value keeps its own name.
    [Test]
    [Explicit]
    [Timeout(240_000)]
    public async Task C2368_TrackedReferenceFolderReachesSdk(CancellationToken ct)
    {
        string[] names = [Folder, "PreserveCompilationContext", "PreserveCompilationReferences"];
        var project = Path.Combine(CheckpointFixtures.RepoRoot, "tests", "Antiphon.Tests", "Antiphon.Tests.csproj");
        var plain = await EvaluateAsync(project, [], names, ct);
        var explicitFolder = await EvaluateAsync(project, [Folder + "=custom-refs"], names, ct);
        foreach (var evaluation in new[] { plain, explicitFolder })
        {
            evaluation["PreserveCompilationContext"].ShouldBe("true", "MVC compilation context is preserved");
            evaluation["PreserveCompilationReferences"].ShouldBe("true", "MVC reference copy is preserved");
        }

        plain[Folder].ShouldBe(OperatingSystem.IsLinux() ? CopyLeaf : "refs", "the tracked definition, Linux only");
        explicitFolder[Folder].ShouldBe("custom-refs", "an explicit value keeps its own name");
    }

    // ---- slot cycle -------------------------------------------------------------------------------------------

    private sealed record CycleRecord(
        string Name, string Relative, string Candidate, bool CandidateEligible, bool Cold, string? ColdPending,
        long Bytes, string Sha256, string OriginalSlot, string OriginalPath, int OriginalGeneration, string OriginalIdentity,
        int OriginalLease, string Outcome, string? OutcomeDetail, string? SlotState, string? SlotPath, int? SlotGeneration,
        string? LastResetKind, List<string> OpenQuarantines, bool PayloadRetained, string? NextSlot, string? NextPath,
        int? NextLease, string? NextIdentity, string? NextHead, string? NextBranch, string ExpectedHead,
        List<string> QuarantinesAfterRelease, Dictionary<string, long> PhaseMs);

    private static async Task<CycleRecord> CycleAsync(string name, string relative, string source, bool cold, CancellationToken ct)
    {
        File.Exists(Observer).ShouldBeTrue("prerequisite: the image-installed holder observer at " + Observer);
        var phases = new Dictionary<string, long>(StringComparer.Ordinal);
        var clock = Stopwatch.StartNew();
        void Phase(string phase) { phases[phase] = clock.ElapsedMilliseconds; clock.Restart(); }

        using var scratch = Scratch.Create();
        var probe = new ProcWorkspaceSlotProcessProbe();
        var pool = scratch.Pool(processes: probe);
        Phase("fixture");
        var request = scratch.RequestA();
        var lease = await pool.LeaseAsync(request, ct);
        var leased = pool.Ledger().Slot(lease.SlotId) ?? throw new InvalidOperationException("prerequisite: leased slot record");
        var originalPath = leased.Path;
        var originalGeneration = leased.DirectoryGeneration;
        var originalIdentity = Identity(lease.Path);
        Phase("lease");

        string? pending = null;
        if (cold)
        {
            var reset = await pool.ColdResetAsync(new PhoneHomeWorkspaceSlotColdResetRequest(
                Guid.NewGuid(), [lease.SlotId], false, "c2368", "cold reset of the intermediate-output fixture"), ct);
            pending = reset.Slots.Single().Outcome;
        }

        var target = Path.Combine(lease.Path, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(source, target);
        var bytes = await File.ReadAllBytesAsync(target, ct);
        var sha = Convert.ToHexString(SHA256.HashData(bytes));
        var status = Scratch.Git(lease.Path, "status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignored=matching");
        var candidates = status.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(entry => entry.StartsWith("!! ", StringComparison.Ordinal))
            .Select(entry => entry[3..])
            .Where(path => relative == path || path.EndsWith('/') && relative.StartsWith(path, StringComparison.Ordinal))
            .ToList();
        candidates.Count.ShouldBe(1, $"prerequisite: one ignored Git status candidate holds {relative}; status: {status.Replace('\0', '|')}");
        var candidate = candidates[0];
        var eligible = cold || !WorkspaceSlotResetPolicy.IsKeepListPath(candidate);
        eligible.ShouldBeTrue("prerequisite: the candidate is eligible for reset: " + candidate);
        var scan = probe.Scan(lease.Path, ct);
        scan.Complete.ShouldBeTrue("prerequisite: a complete production holder scan before release");
        scan.Holders.ShouldBeEmpty("prerequisite: no holder of the slot before release");
        Phase("plant");

        var release = await pool.ReleaseAsync(
            new PhoneHomeWorkspaceSlotReleaseRequest(lease.SlotId, lease.Generation, Scratch.TaskA), ct);
        Phase("release");
        var afterRelease = pool.Ledger();
        var slot = afterRelease.Slot(lease.SlotId);
        var open = afterRelease.QuarantinedDirectories.Where(entry => entry.IsOpen)
            .Select(entry => $"{entry.Class}/{entry.Reason} {entry.Error} @ {entry.Path} g{entry.DirectoryGeneration}")
            .ToList();
        var retained = File.Exists(target);

        var next = await pool.LeaseAsync(scratch.RequestB(), ct);
        var nextRecord = pool.Ledger().Slot(next.SlotId);
        var head = Scratch.Git(next.Path, "rev-parse", "HEAD").Trim();
        var branch = Scratch.Git(next.Path, "rev-parse", "--abbrev-ref", "HEAD").Trim();
        var afterLease = pool.Ledger().QuarantinedDirectories.Where(entry => entry.IsOpen)
            .Select(entry => $"{entry.Class}/{entry.Reason} {entry.Error}").ToList();
        Phase("re-lease");

        return new CycleRecord(name, relative, candidate, eligible, cold, pending, bytes.LongLength, sha, lease.SlotId,
            originalPath, originalGeneration, originalIdentity, lease.Generation, release.Outcome, release.Detail,
            slot?.State, slot?.Path, slot?.DirectoryGeneration, slot?.LastResetKind, open, retained, next.SlotId,
            nextRecord?.Path, next.Generation, Identity(next.Path), head, branch, scratch.ShaB, afterLease, phases);
    }

    private static List<string> ReuseViolations(CycleRecord record)
    {
        var violations = new List<string>();
        void Require(bool condition, string text)
        {
            if (!condition)
                violations.Add(record.Name + ": " + text);
        }

        Require(record.Outcome == "released", $"release outcome '{record.Outcome}', expected 'released'");
        Require(record.OpenQuarantines.Count == 0, "open quarantines after release: " + string.Join("; ", record.OpenQuarantines));
        Require(record.SlotState == WorkspaceSlotStates.Free, $"slot state '{record.SlotState}', expected Free");
        Require(record.SlotPath == record.OriginalPath, $"slot path '{record.SlotPath}', expected the original '{record.OriginalPath}'");
        Require(record.SlotGeneration == record.OriginalGeneration,
            $"directory generation {record.SlotGeneration}, expected the original {record.OriginalGeneration}");
        Require(!record.PayloadRetained, "the copied payload was retained");
        if (record.Cold)
        {
            Require(record.ColdPending == "pending", $"cold request outcome '{record.ColdPending}', expected 'pending'");
            Require(record.LastResetKind == "cold", $"last reset kind '{record.LastResetKind}', expected 'cold'");
        }

        Require(record.NextSlot == record.OriginalSlot && record.NextPath == record.OriginalPath,
            $"next lease {record.NextSlot} at '{record.NextPath}', expected {record.OriginalSlot} at the original path");
        Require(record.NextLease > record.OriginalLease, $"next lease generation {record.NextLease} not above {record.OriginalLease}");
        Require(record.NextIdentity == record.OriginalIdentity, "the next lease is a different physical directory");
        Require(record.NextHead == record.ExpectedHead, $"next lease HEAD {record.NextHead}, expected {record.ExpectedHead}");
        Require(record.QuarantinesAfterRelease.Count == 0, "open quarantines after re-lease: " + string.Join("; ", record.QuarantinesAfterRelease));
        return violations;
    }

    private static string Identity(string path) =>
        Antiphon.SessionRunner.RunnerWorkspaceNoFollowDelete.ReadLinuxLeaf(Path.GetFullPath(path).TrimEnd('/')).Identity;

    // ---- producer build -------------------------------------------------------------------------------------

    private sealed record Artifact(string Source, string Relative, string Leaf, string ProjectPath);

    private sealed record ProducerBuild(string Repository, string Output, string Commit, List<string> Properties,
        string IntermediateRoot, string Layout)
    {
        public static ProducerBuild Read()
        {
            // The test assembly's folder is tests/Antiphon.Tests' standard output (bin/<config>/<tfm>); the checkpoint build
            // that produced it leaves its record in the project's obj/ (operator, 2026-12-21: warm builds).
            var output = CheckpointBuildBinding.NormalizeDirectory(AppContext.BaseDirectory);
            var project = CheckpointBuildBinding.NormalizeDirectory(Path.Combine(output, "..", "..", ".."));
            var stampPath = Path.Combine(project, "obj", CheckpointBuildBinding.FileName);
            File.Exists(stampPath).ShouldBeTrue("prerequisite: a checkpoint build record in the project's obj/: " + stampPath);
            var stamp = JsonSerializer.Deserialize<CheckpointBuildBinding>(File.ReadAllText(stampPath), CheckpointApp.Json)
                ?? throw new InvalidOperationException("prerequisite: unreadable checkpoint build record");
            stamp.OutputPath.ShouldBe(CheckpointBuildBinding.NormalizeDirectory(Path.Combine(project, "obj")),
                "prerequisite: the record binds this project");
            stamp.SourceState.ShouldBe("clean", "prerequisite: a clean source-bound build");
            stamp.Commit.ShouldNotBeNullOrEmpty("prerequisite: the record names its commit");
            var repository = CheckpointBuildBinding.NormalizeDirectory(stamp.RepositoryRoot);
            output.ShouldStartWith(repository + "/", Case.Sensitive, "prerequisite: the output lies in the repository");
            var root = Path.Combine(repository, "src", GitProjectName, "obj");
            Directory.Exists(root).ShouldBeTrue("prerequisite: the Git project's standard intermediates exist: " + root);
            return new ProducerBuild(repository, output, stamp.Commit!, stamp.Properties.ToList(), root, "standard");
        }

        public Artifact ReferenceAssembly()
        {
            var found = FindReferenceAssembly(Output);
            return found with { Relative = Path.GetRelativePath(Repository, found.Source).Replace('\\', '/') };
        }

        public Artifact GitAssets()
        {
            var matches = new List<(string Path, string Project)>();
            foreach (var assets in Directory.EnumerateFiles(IntermediateRoot, "project.assets.json", SearchOption.AllDirectories))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(assets));
                if (!document.RootElement.TryGetProperty("project", out var project)
                    || !project.TryGetProperty("restore", out var restore)
                    || !restore.TryGetProperty("projectPath", out var projectPath))
                    continue;
                var relative = Path.GetRelativePath(Repository, projectPath.GetString() ?? "").Replace('\\', '/');
                if (relative is GitProjectPath or LegacyGitProjectPath)
                    matches.Add((assets, relative));
            }

            matches.Count.ShouldBe(1, $"prerequisite: one Git project assets file under {IntermediateRoot} ({Layout})");
            var (path, projectRelative) = matches[0];
            new FileInfo(path).Length.ShouldBeGreaterThan(0, "prerequisite: nonempty Git project assets");
            new FileInfo(path).LinkTarget.ShouldBeNull("prerequisite: an ordinary assets file");
            var gitDll = Path.Combine(Output, GitAssembly + ".dll");
            System.Reflection.AssemblyName.GetAssemblyName(gitDll).Name.ShouldBe(GitAssembly, "prerequisite: the Git layer identity in this output");
            return new Artifact(path, Path.GetRelativePath(Repository, path).Replace('\\', '/'), Layout, projectRelative);
        }
    }

    private static Artifact FindReferenceAssembly(string output)
    {
        var leaves = new List<(string Leaf, string Dll)>();
        foreach (var directory in Directory.EnumerateDirectories(output).Order(StringComparer.Ordinal))
        {
            var dll = Directory.EnumerateFiles(directory, "*.dll").Order(StringComparer.Ordinal).FirstOrDefault(IsReferenceAssembly);
            if (dll is not null)
                leaves.Add((Path.GetFileName(directory), dll));
        }

        leaves.Count.ShouldBe(1, "prerequisite: one direct output folder of copied reference assemblies: "
            + string.Join(", ", leaves.Select(item => item.Leaf)));
        new FileInfo(leaves[0].Dll).LinkTarget.ShouldBeNull("prerequisite: an ordinary reference assembly file");
        return new Artifact(leaves[0].Dll, Path.GetRelativePath(output, leaves[0].Dll), leaves[0].Leaf, "");
    }

    private static bool IsReferenceAssembly(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata)
                return false;
            var metadata = pe.GetMetadataReader();
            if (!metadata.IsAssembly)
                return false;
            foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
            {
                var constructor = metadata.GetCustomAttribute(handle).Constructor;
                StringHandle typeName = default, typeNamespace = default;
                if (constructor.Kind == HandleKind.MemberReference)
                {
                    var parent = metadata.GetMemberReference((MemberReferenceHandle)constructor).Parent;
                    if (parent.Kind != HandleKind.TypeReference)
                        continue;
                    var type = metadata.GetTypeReference((TypeReferenceHandle)parent);
                    (typeName, typeNamespace) = (type.Name, type.Namespace);
                }
                else if (constructor.Kind == HandleKind.MethodDefinition)
                {
                    var type = metadata.GetTypeDefinition(metadata.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType());
                    (typeName, typeNamespace) = (type.Name, type.Namespace);
                }
                else
                {
                    continue;
                }

                if (metadata.GetString(typeName) == "ReferenceAssemblyAttribute"
                    && metadata.GetString(typeNamespace) == "System.Runtime.CompilerServices")
                    return true;
            }

            return false;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }

    // ---- SDK evaluation -------------------------------------------------------------------------------------

    private static async Task<Dictionary<string, string>> EvaluateAsync(string project, IEnumerable<string> properties,
        IReadOnlyList<string> names, CancellationToken ct)
    {
        File.Exists(project).ShouldBeTrue("prerequisite: the evaluated project exists: " + project);
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = CheckpointFixtures.RepoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("msbuild");
        start.ArgumentList.Add(project);
        start.ArgumentList.Add("-nologo");
        start.ArgumentList.Add("-nodeReuse:false");
        foreach (var property in properties)
            start.ArgumentList.Add("-property:" + property);
        start.ArgumentList.Add("-getProperty:" + string.Join(',', names));
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_NOLOGO"] = "1";
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        using var child = Process.Start(start) ?? throw new InvalidOperationException("dotnet msbuild did not start");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(EvaluationTimeout);
        var stdout = child.StandardOutput.ReadToEndAsync(deadline.Token);
        var stderr = child.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await child.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync(CancellationToken.None);
            throw new TimeoutException($"dotnet msbuild evaluation of {project} exceeded {EvaluationTimeout}");
        }

        var text = await stdout;
        child.ExitCode.ShouldBe(0, $"dotnet msbuild evaluation of {project}: {text}{await stderr}");
        var start0 = text.IndexOf('{');
        start0.ShouldBeGreaterThanOrEqualTo(0, "evaluation JSON: " + text);
        using var document = JsonDocument.Parse(text[start0..]);
        var values = document.RootElement.GetProperty("Properties");
        return names.ToDictionary(name => name, name => values.GetProperty(name).GetString() ?? "", StringComparer.Ordinal);
    }

    // ---- helpers --------------------------------------------------------------------------------------------

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private static string FolderValue(IReadOnlyList<string> arguments) =>
        arguments.Where(item => item.StartsWith("--property:" + Folder + "=", StringComparison.Ordinal))
            .Select(item => item[("--property:" + Folder + "=").Length..]).SingleOrDefault() ?? "absent";

    private static string Describe(ProducerBuild build, Artifact direct, Artifact intermediate, List<CycleRecord> records)
    {
        var text = new StringBuilder();
        text.AppendLine($"layout={build.Layout} commit={build.Commit} output={build.Output}");
        text.AppendLine($"intermediateRoot={build.IntermediateRoot}");
        text.AppendLine($"properties={string.Join(' ', build.Properties)}");
        text.AppendLine($"direct: leaf={direct.Leaf} relative={direct.Relative}");
        text.AppendLine($"intermediate: project={intermediate.ProjectPath} relative={intermediate.Relative}");
        text.AppendLine("expected: each release 'released', zero open quarantines, Free at the original path and generation,");
        text.AppendLine($"  payload absent, the next lease in the same directory at B's SHA; leaf '{CopyLeaf}', project '{GitProjectPath}'.");
        text.AppendLine("observed:");
        text.AppendLine(JsonSerializer.Serialize(records, Indented));
        return text.ToString();
    }

    private static void DeleteFixture(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
