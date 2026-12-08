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

        var records = new List<CycleRecord>
        {
            await CycleAsync("direct-reference-copy", direct.Relative, direct.Source, cold: false, ct),
            await CycleAsync("git-project-intermediate", intermediate.Relative, intermediate.Source, cold: true, ct),
        };

        var violations = new List<string>();
        if (!build.Properties.Contains(Folder + "=" + CopyLeaf, StringComparer.Ordinal))
            violations.Add("build stamp: the global " + Folder + "=" + CopyLeaf + " is absent from the producer properties");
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

    // R-2 fallback projection (rc only). Legacy calibration cases must refuse at the protected project path;
    // the evaluated candidate project name must release and reuse.
    [Test]
    [Explicit]
    [Timeout(480_000)]
    public async Task C2368_FallbackProjectPathReleasesAndReusesSlot(CancellationToken ct)
    {
        var evaluated = await FallbackEvaluationAsync(ct);
        var output = Path.GetFullPath(AppContext.BaseDirectory);
        var reference = FindReferenceAssembly(output);
        var gitDll = Path.Combine(output, GitAssembly + ".dll");
        File.Exists(gitDll).ShouldBeTrue("prerequisite: the Git layer assembly in the test output");
        const string root = "tests/Antiphon.Tests/bin-c2368-fallback/artifacts/obj/";
        var legacyRefusal = "clean: protected_repository: artifacts/obj/" + LegacyGitProject;
        var cases = new (string Name, string Relative, string Source, string? Refusal)[]
        {
            ("legacy-project", root + LegacyGitProject + "/debug/" + GitAssembly + ".dll", gitDll, legacyRefusal),
            ("legacy-composite", root + LegacyGitProject + "/debug/refs/" + Path.GetFileName(reference.Source), reference.Source, legacyRefusal),
            ("candidate-project", root + evaluated["ArtifactsProjectName"] + "/debug/" + GitAssembly + ".dll", gitDll, null),
            ("candidate-composite", root + evaluated["ArtifactsProjectName"] + "/debug/" + reference.Leaf + "/" + Path.GetFileName(reference.Source), reference.Source, null),
        };

        var records = new List<CycleRecord>();
        foreach (var item in cases)
            records.Add(await CycleAsync(item.Name, item.Relative, item.Source, cold: false, ct));

        var violations = new List<string>();
        if (evaluated["ArtifactsProjectName"] != GitProjectName)
            violations.Add($"evaluated ArtifactsProjectName '{evaluated["ArtifactsProjectName"]}', expected '{GitProjectName}'");
        for (var i = 0; i < cases.Length; i++)
        {
            if (cases[i].Refusal is { } refusal)
            {
                var record = records[i];
                if (record.Outcome != "quarantined" || record.OpenQuarantines.Count != 1
                    || record.OpenQuarantines[0] != $"filesystem/reset {refusal} @ {record.OriginalPath} g{record.OriginalGeneration}"
                    || !record.PayloadRetained)
                    violations.Add($"{record.Name}: expected one open filesystem/reset '{refusal}' at the original directory with the payload retained");
            }
            else
            {
                violations.AddRange(ReuseViolations(records[i]));
            }
        }

        violations.ShouldBeEmpty("fallback projection contract\n" + JsonSerializer.Serialize(new { evaluated, records }, Indented));
    }

    // G-1 / PC-1. The checkpoint step carries the reference folder as a command-line global property on native Linux
    // (no tracked definition sets or reads it); a Windows-model call never emits it and an explicit row value stays.
    [Test]
    [Explicit]
    [Timeout(30_000)]
    public void C2368_ReferenceFolderIsOnLinuxCommandLine()
    {
        var linux = BuildStep.BuildArguments("tests/Antiphon.Tests", "bin-x/", BuildStep.PropertyArguments([], isWindows: false), 0);
        var windows = BuildStep.BuildArguments("tests/Antiphon.Tests", "bin-x/", BuildStep.PropertyArguments([], isWindows: true), 0);
        var explicitFolder = BuildStep.PropertyArguments([new(Folder, "custom-refs")], isWindows: false);
        var expected = OperatingSystem.IsLinux() ? CopyLeaf : "absent";
        FolderValue(linux).ShouldBe(expected, "native Linux checkpoint build command line");
        FolderValue(windows).ShouldBe("absent", "Windows-model checkpoint build command line");
        FolderValue(explicitFolder).ShouldBe("custom-refs", "an explicit row value keeps its own name");
    }

    // G-1b (Review 85f3c8b8). A global property wins over a project assignment, so a project that selects its own reference
    // folder (in the project file, a Directory.Build.props above it, or a file it imports) must not receive the Linux
    // default: the checkpoint command line (and so the build stamp, which records the same list) omits it, and real SDK
    // evaluation of that command line keeps the project's folder. A plain project still gets the default (control).
    [Test]
    [Explicit]
    [Timeout(120_000)]
    [Arguments("project-file")]
    [Arguments("directory-build-props")]
    [Arguments("imported-props")]
    [Arguments("plain")]
    public async Task C2368_ProjectDeclaredReferenceFolderIsKept(string variant, CancellationToken ct)
    {
        const string Declared = "project-references";
        var declaration = $"<PropertyGroup><{Folder}>{Declared}</{Folder}></PropertyGroup>";
        var root = Path.Combine(Path.GetTempPath(), "c2368-declared-" + Guid.NewGuid().ToString("N"));
        try
        {
            var projectDirectory = Path.Combine(root, "src", "App");
            Directory.CreateDirectory(Path.Combine(projectDirectory, "build"));
            var body = variant switch
            {
                "project-file" => declaration,
                "imported-props" => "<Import Project=\"$(MSBuildThisFileDirectory)build/folder.props\" />",
                _ => "",
            };
            await File.WriteAllTextAsync(Path.Combine(projectDirectory, "App.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework>" +
                "<PreserveCompilationContext>true</PreserveCompilationContext></PropertyGroup>" + body + "</Project>", ct);
            if (variant == "directory-build-props")
                await File.WriteAllTextAsync(Path.Combine(root, "Directory.Build.props"), "<Project>" + declaration + "</Project>", ct);
            if (variant == "imported-props")
                await File.WriteAllTextAsync(Path.Combine(projectDirectory, "build", "folder.props"), "<Project>" + declaration + "</Project>", ct);

            var properties = BuildStep.PropertyArguments([], isWindows: false, workingDirectory: root, project: "src/App");
            var command = BuildStep.BuildArguments("src/App", "bin-x/", properties, 0);
            var declared = variant != "plain";
            var expectedCommand = declared || !OperatingSystem.IsLinux() ? "absent" : CopyLeaf;
            FolderValue(command).ShouldBe(expectedCommand,
                $"{variant}: the checkpoint build command line (and the stamp, which records the same list)");

            var global = properties
                .Where(item => item.StartsWith("--property:", StringComparison.Ordinal))
                .Select(item => item["--property:".Length..]);
            var evaluated = await EvaluateAsync(Path.Combine(projectDirectory, "App.csproj"), global,
                [Folder, "PreserveCompilationReferences"], ct);
            var expectedFolder = declared ? Declared : OperatingSystem.IsLinux() ? CopyLeaf : "refs";
            evaluated[Folder].ShouldBe(expectedFolder, $"{variant}: the SDK evaluates the checkpoint command line");
            evaluated["PreserveCompilationReferences"].ShouldBe("true", $"{variant}: the reference copy stays enabled");
        }
        finally
        {
            DeleteFixture(root);
        }
    }

    // G-2 / PC-2. Real SDK evaluation of the restored Antiphon.Tests project. Review cbbb803b: the evaluations bind
    // the producer's stamped layout properties, so they read the MVC targets restored in the producer's intermediate
    // partition (scheduled cache or artifacts fallback), not the default obj; only the global folder property varies.
    [Test]
    [Explicit]
    [Timeout(240_000)]
    public async Task C2368_GlobalReferenceFolderReachesSdk(CancellationToken ct)
    {
        const string Extensions = "MSBuildProjectExtensionsPath";
        string[] names = [Folder, "PreserveCompilationContext", "PreserveCompilationReferences", Extensions];
        var build = ProducerBuild.Read();
        var project = Path.Combine(build.Repository, "tests", "Antiphon.Tests", "Antiphon.Tests.csproj");
        var layout = build.Properties
            .Where(item => !item.StartsWith(Folder + "=", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var plain = await EvaluateAsync(project, layout, names, ct);
        var global = await EvaluateAsync(project, [.. layout, Folder + "=" + CopyLeaf], names, ct);
        foreach (var evaluation in new[] { plain, global })
        {
            var restored = CheckpointBuildBinding.NormalizeDirectory(
                Path.GetFullPath(evaluation[Extensions], Path.GetDirectoryName(project)!));
            restored.ShouldStartWith(build.IntermediateRoot + "/", Case.Sensitive,
                $"prerequisite: evaluated against the producer's restored intermediates ({build.Layout})");
            File.Exists(Path.Combine(restored, "Antiphon.Tests.csproj.nuget.g.targets"))
                .ShouldBeTrue("prerequisite: the producer's restore output at " + restored);
            evaluation["PreserveCompilationContext"].ShouldBe("true", "MVC compilation context is preserved");
            evaluation["PreserveCompilationReferences"].ShouldBe("true", "MVC reference copy is preserved");
        }

        plain["RefAssembliesFolderName"].ShouldBe("refs", "without the global property the SDK default stays (no tracked definition)");
        global["RefAssembliesFolderName"].ShouldBe(CopyLeaf, "the SDK honours the global reference folder");
    }

    // G-3 / PC-3. The SDK artifacts fallback (no cache import) names the Git project's intermediates.
    [Test]
    [Explicit]
    [Timeout(120_000)]
    public async Task C2368_FallbackArtifactsPathIsSafe(CancellationToken ct)
    {
        var evaluated = await FallbackEvaluationAsync(ct);
        evaluated["AssemblyName"].ShouldBe(GitAssembly);
        evaluated["RootNamespace"].ShouldBe(GitAssembly);
        evaluated["PackageId"].ShouldBe(GitAssembly);
        var path = evaluated["BaseIntermediateOutputPath"].Replace('\\', '/');
        var relative = path[(path.IndexOf("/artifacts/", StringComparison.Ordinal) + 1)..].TrimEnd('/');
        relative.ShouldBe("artifacts/obj/" + GitProjectName, "the evaluated fallback intermediate path");
        relative.Split('/').Where(ProtectedName).ShouldBeEmpty("no protected component in the fallback path");
    }

    // G-4 / PC-4. The generated scheduled-cache props select the Git project's full relative path.
    [Test]
    [Explicit]
    [Timeout(120_000)]
    public async Task C2368_WarmProjectPathIsSafe(CancellationToken ct)
    {
        var repo = CheckpointFixtures.RepoRoot;
        var temp = Path.Combine(Path.GetTempPath(), "c2368-warm-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(temp);
            var props = Path.Combine(temp, "CheckpointIntermediates.props");
            await File.WriteAllTextAsync(props, CheckpointIntermediateCache.PropsText, ct);
            var cacheRoot = Path.Combine(temp, "obj", "p");
            var evaluated = await EvaluateAsync(Path.Combine(repo, GitProjectPath),
                [
                    "CustomBeforeDirectoryBuildProps=" + props, "AntiphonCheckpointRepositoryRoot=" + repo,
                    CheckpointIntermediateCache.RootProperty + "=" + cacheRoot, "UseAppHost=false",
                    "UseArtifactsOutput=true", "ArtifactsPath=" + Path.Combine(temp, "artifacts"),
                ],
                ["BaseIntermediateOutputPath", "MSBuildProjectFullPath"], ct);
            var path = evaluated["BaseIntermediateOutputPath"].Replace('\\', '/');
            path.ShouldStartWith(cacheRoot.Replace('\\', '/') + "/", Case.Sensitive, "the cache partition selects the path");
            var relative = path[(cacheRoot.Length + 1)..].TrimEnd('/');
            relative.ShouldBe(GitProjectPath + "/apphost-false", "the evaluated cache component path");
            relative.Split('/').Where(ProtectedName).ShouldBeEmpty("no protected component in the cache path");
        }
        finally
        {
            DeleteFixture(temp);
        }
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
            var output = CheckpointBuildBinding.NormalizeDirectory(AppContext.BaseDirectory);
            var stampPath = Path.Combine(output, "checkpoint-build-source.json");
            File.Exists(stampPath).ShouldBeTrue("prerequisite: a checkpoint build stamp beside the test assembly: " + stampPath);
            var stamp = JsonSerializer.Deserialize<CheckpointBuildBinding>(File.ReadAllText(stampPath), CheckpointApp.Json)
                ?? throw new InvalidOperationException("prerequisite: unreadable checkpoint build stamp");
            stamp.OutputPath.ShouldBe(output, "prerequisite: the stamp binds this output");
            stamp.SourceState.ShouldBe("clean", "prerequisite: a clean source-bound build");
            stamp.Commit.ShouldNotBeNullOrEmpty("prerequisite: the stamp names its commit");
            var repository = CheckpointBuildBinding.NormalizeDirectory(stamp.RepositoryRoot);
            output.ShouldStartWith(repository + "/", Case.Sensitive, "prerequisite: the output lies in the repository");
            var properties = stamp.Properties.ToList();
            string? Property(string name) => properties.Where(value => value.StartsWith(name + "=", StringComparison.Ordinal))
                .Select(value => value[(name.Length + 1)..]).SingleOrDefault();

            string root, layout;
            if (Property(CheckpointIntermediateCache.RootProperty) is { } cacheRoot)
            {
                root = CheckpointBuildBinding.NormalizeDirectory(cacheRoot);
                root.ShouldStartWith(Path.Combine(repository, ".antiphon", "checkpoint-obj") + "/", Case.Sensitive,
                    "prerequisite: the stamped intermediate partition is this worktree's cache");
                layout = "scheduled-cache";
            }
            else
            {
                var artifacts = Property("ArtifactsPath") ?? throw new InvalidOperationException("prerequisite: stamped ArtifactsPath");
                root = Path.Combine(CheckpointBuildBinding.NormalizeDirectory(artifacts), "obj");
                root.ShouldStartWith(output + "/", Case.Sensitive, "prerequisite: the fallback intermediates lie in the owned output");
                layout = "artifacts-fallback";
            }

            Directory.Exists(root).ShouldBeTrue("prerequisite: the producer's intermediate root exists: " + root);
            return new ProducerBuild(repository, output, stamp.Commit!, properties, root, layout);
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

    private static async Task<Dictionary<string, string>> FallbackEvaluationAsync(CancellationToken ct)
    {
        var temp = Path.Combine(Path.GetTempPath(), "c2368-fallback-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(temp);
            return await EvaluateAsync(Path.Combine(CheckpointFixtures.RepoRoot, GitProjectPath),
                ["UseArtifactsOutput=true", "ArtifactsPath=" + Path.Combine(temp, "artifacts").Replace('\\', '/')],
                ["BaseIntermediateOutputPath", "ArtifactsProjectName", "AssemblyName", "RootNamespace", "PackageId"], ct);
        }
        finally
        {
            DeleteFixture(temp);
        }
    }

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

    private static bool ProtectedName(string component) =>
        component == "refs" || component.EndsWith(".git", StringComparison.OrdinalIgnoreCase);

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
