using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Checkpoints;
using LibGit2Sharp;

namespace Antiphon.Tests.Checkpoints;

// CARD-2378 S1: the cross-SHA warm output parity witness. A synthetic two-commit SDK graph (A, then B) is
// built twice at B: once warm in the one stable root that already holds A's output, once fresh in a never-used
// isolated root. The comparator below decides whether the warm candidate earned the fresh oracle's verdict.
// Everything here is test harness: no product API or receipt format changes (plan
// docs/superpowers/plans/2026-12-08-card-2378-head-mode-warm-output-plan.md, Verification design).

/// <summary>The guard names a parity comparison can raise. Each maps to one SourceLanding positive control (PC-n).</summary>
internal static class C2378Guard
{
    public const string SourceBinding = "source-binding";            // G-1 / PC-1
    public const string IndependentOracle = "independent-oracle";    // G-2 / PC-2
    public const string CaseRoster = "case-roster";                  // G-3 / PC-3
    public const string CaseOutcome = "case-outcome";                // G-4 / PC-4
    public const string RuntimeBytes = "runtime-bytes";              // G-5 / PC-5
    public const string RuntimePaths = "runtime-paths";              // G-6 / PC-6
    public const string OutputOwnership = "output-ownership";        // G-7 / PC-7
    public const string ParityStatus = "parity-status";              // G-8 / PC-8 (the classifier)
    public const string DistinctFixtureBytes = "distinct-fixture-bytes"; // G-9 / PC-9 (calibration)
    public const string LoadedAssemblyOrigin = "loaded-assembly-origin"; // G-10 / PC-10
}

internal static class C2378Status
{
    public const string Equal = "equal";
    public const string Held = "held";
}

/// <summary>One parsed inner case record the probe printed.</summary>
internal sealed record ParityCase(string Id, string Outcome, int Value, string AppPath, string LibPath);

/// <summary>One file of a leg's runtime directory: forward-slash relative path and raw SHA-256.</summary>
internal sealed record ParityFile(string Path, string Sha256);

internal sealed record ParityMismatch(string Guard, string Detail)
{
    public override string ToString() => Guard + ": " + Detail;
}

internal sealed record ParityComparison(IReadOnlyList<ParityMismatch> Mismatches, string Status)
{
    public IReadOnlyList<string> Guards => Mismatches.Select(m => m.Guard).Distinct().Order(StringComparer.Ordinal).ToArray();
    public string Describe() => Status + " [" + string.Join("; ", Mismatches) + "]";
}

/// <summary>
/// Everything observed about one build+probe leg. Variants for the isolated controls are made with <c>with</c>
/// from the real captured legs, changing only the field a control targets.
/// </summary>
internal sealed record ParityLeg
{
    public required string Role { get; init; }                 // seed-A, warm-B, fresh-B
    public required string ExpectedCommit { get; init; }
    public required string Lineage { get; init; }              // seed, continuation, fresh
    public required string RootPath { get; init; }
    public required string RootIdentity { get; init; }         // reserved marker token observed after build and probe, else lost:...
    public required bool RootEmptyBeforeBuild { get; init; }
    public required bool SeedObservedBeforeBuild { get; init; }
    public required SourceObservation BuildStart { get; init; }
    public required SourceObservation BuildEnd { get; init; }
    public required SourceObservation ProbeStart { get; init; }
    public required SourceObservation ProbeEnd { get; init; }
    public required int BuildExit { get; init; }
    public required int ProbeExit { get; init; }
    public required string RuntimeDirectory { get; init; }
    public required IReadOnlyList<ParityCase> Cases { get; init; }
    public required IReadOnlyList<string> MalformedCaseLines { get; init; }
    public required IReadOnlyList<ParityFile> Runtime { get; init; }
    public required IReadOnlyDictionary<string, string> AsBuilt { get; init; }
    public required IReadOnlyDictionary<string, string> PostHost { get; init; }

    public string? Digest(string relative) => Runtime.FirstOrDefault(f => f.Path == relative)?.Sha256;
}

/// <summary>
/// The parity decision. <see cref="Evaluate"/> judges a warm candidate against an independent fresh reference;
/// <see cref="Calibrate"/> proves the fixture's A and B executables are distinguishable at all;
/// <see cref="Classify"/> maps the facts to the status. A matching binding stamp is necessary, never sufficient.
/// </summary>
internal static class ParityComparator
{
    public const string ExpectedCase = "C2378.Probe.ValueIsTwo";
    public const string AppFile = "Parity.App.dll";
    public const string LibFile = "Parity.Lib.dll";
    public const string LegacyFile = "legacy.txt";

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static ParityComparison Evaluate(ParityLeg seed, ParityLeg candidate, ParityLeg reference, string binding)
    {
        var mismatches = new List<ParityMismatch>();
        // G-1: the exact B source, clean and stable around every build and host boundary of both legs, and the
        // seed's own A captures, so a dirty or changed A build or probe never seeds a comparison.
        if (binding != "verified")
            mismatches.Add(new(C2378Guard.SourceBinding, "binding=" + binding));
        SourceGuard(seed, mismatches);
        SourceGuard(candidate, mismatches);
        SourceGuard(reference, mismatches);
        if (candidate.ExpectedCommit != reference.ExpectedCommit)
            mismatches.Add(new(C2378Guard.SourceBinding, "candidate commit " + candidate.ExpectedCommit + " != reference " + reference.ExpectedCommit));
        if (candidate.BuildStart.Fingerprint != reference.BuildStart.Fingerprint)
            mismatches.Add(new(C2378Guard.SourceBinding, "candidate fingerprint " + candidate.BuildStart.Fingerprint + " != reference " + reference.BuildStart.Fingerprint));

        // G-2: the reference is an independent fresh graph; the candidate is the seed's own root, continued.
        LineageGuard(seed, candidate, reference, mismatches);

        // G-3: exactly one well-formed record of the one expected case on each side.
        RosterGuard(candidate, mismatches);
        RosterGuard(reference, mismatches);

        // G-4: the executed result (outcome, observed value, process exit) equals the fresh oracle's.
        var c = candidate.Cases.FirstOrDefault();
        var r = reference.Cases.FirstOrDefault();
        if (c is not null && r is not null)
        {
            if (c.Id != r.Id || c.Outcome != r.Outcome || c.Value != r.Value)
                mismatches.Add(new(C2378Guard.CaseOutcome, $"candidate {c.Id}/{c.Outcome}/{c.Value} != reference {r.Id}/{r.Outcome}/{r.Value}"));
        }
        if (candidate.ProbeExit != reference.ProbeExit)
            mismatches.Add(new(C2378Guard.CaseOutcome, $"candidate exit {candidate.ProbeExit} != reference exit {reference.ProbeExit}"));

        // G-10: each host loaded its assemblies from its own observed runtime directory.
        OriginGuard(candidate, mismatches);
        OriginGuard(reference, mismatches);

        // G-6: complete runtime path set equality, with no duplicate or case-aliased paths.
        PathGuard(candidate, mismatches);
        PathGuard(reference, mismatches);
        var candidatePaths = candidate.Runtime.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        var referencePaths = reference.Runtime.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        foreach (var extra in candidatePaths.Except(referencePaths).Order(StringComparer.Ordinal))
            mismatches.Add(new(C2378Guard.RuntimePaths, "extra candidate path " + extra));
        foreach (var missing in referencePaths.Except(candidatePaths).Order(StringComparer.Ordinal))
            mismatches.Add(new(C2378Guard.RuntimePaths, "missing candidate path " + missing));

        // G-5: raw bytes of every common runtime path.
        foreach (var path in candidatePaths.Intersect(referencePaths).Order(StringComparer.Ordinal))
        {
            var cd = candidate.Digest(path);
            var rd = reference.Digest(path);
            if (cd != rd)
                mismatches.Add(new(C2378Guard.RuntimeBytes, $"{path} candidate {cd} != reference {rd}"));
        }

        // G-7: the host only read its graph: the post-host inventory equals the as-built one.
        OwnershipGuard(candidate, mismatches);
        OwnershipGuard(reference, mismatches);

        return new ParityComparison(mismatches, Classify(mismatches));
    }

    /// <summary>The known-good comparator control: result and runtime facts only, no lineage.</summary>
    public static ParityComparison CompareArtifacts(ParityLeg candidate, ParityLeg reference)
    {
        var mismatches = new List<ParityMismatch>();
        RosterGuard(candidate, mismatches);
        RosterGuard(reference, mismatches);
        var c = candidate.Cases.FirstOrDefault();
        var r = reference.Cases.FirstOrDefault();
        if (c is null || r is null || c.Id != r.Id || c.Outcome != r.Outcome || c.Value != r.Value || candidate.ProbeExit != reference.ProbeExit)
            mismatches.Add(new(C2378Guard.CaseOutcome, "result differs"));
        var cp = candidate.Runtime.ToDictionary(f => f.Path, f => f.Sha256, StringComparer.Ordinal);
        var rp = reference.Runtime.ToDictionary(f => f.Path, f => f.Sha256, StringComparer.Ordinal);
        if (!cp.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(rp.Keys))
            mismatches.Add(new(C2378Guard.RuntimePaths, "path sets differ"));
        foreach (var (path, digest) in cp)
            if (rp.TryGetValue(path, out var other) && other != digest)
                mismatches.Add(new(C2378Guard.RuntimeBytes, path));
        return new ParityComparison(mismatches, Classify(mismatches));
    }

    /// <summary>
    /// G-9: the fixture can tell A from B at all. A fails (value 1, exit 23) with its copied file and its own Lib
    /// bytes; fresh B passes (value 2, exit 0) without the copied file and with different Lib bytes.
    /// </summary>
    public static IReadOnlyList<ParityMismatch> Calibrate(ParityLeg seedA, ParityLeg freshB)
    {
        var mismatches = new List<ParityMismatch>();
        void Require(bool ok, string detail)
        {
            if (!ok) mismatches.Add(new(C2378Guard.DistinctFixtureBytes, detail));
        }
        Require(seedA.ExpectedCommit != freshB.ExpectedCommit, "A and B name the same commit");
        // The captured sources, not only the declared commits: each leg built and ran its own clean, stable commit.
        foreach (var leg in new[] { seedA, freshB })
        {
            var sourceMismatches = new List<ParityMismatch>();
            SourceGuard(leg, sourceMismatches);
            foreach (var mismatch in sourceMismatches)
                Require(false, "captured source: " + mismatch.Detail);
        }
        Require(seedA.BuildStart.Commit is not null && seedA.BuildStart.Commit != freshB.BuildStart.Commit
                && seedA.BuildStart.Fingerprint != freshB.BuildStart.Fingerprint,
            $"captured A {seedA.BuildStart.Commit} and B {freshB.BuildStart.Commit} sources are not distinct");
        Require(seedA.Cases is [{ Outcome: "failed", Value: 1 }] && seedA.ProbeExit == 23,
            "A did not fail with value 1 and exit 23: exit " + seedA.ProbeExit);
        Require(freshB.Cases is [{ Outcome: "passed", Value: 2 }] && freshB.ProbeExit == 0,
            "fresh B did not pass with value 2 and exit 0: exit " + freshB.ProbeExit);
        var aLib = seedA.Digest(LibFile);
        var bLib = freshB.Digest(LibFile);
        Require(aLib is not null && bLib is not null && aLib != bLib, $"Lib digests not distinct: A {aLib} B {bLib}");
        Require(seedA.Digest(LegacyFile) is not null, "A runtime lacks the copied " + LegacyFile);
        Require(freshB.Digest(LegacyFile) is null, "fresh B runtime carries " + LegacyFile);
        return mismatches;
    }

    /// <summary>
    /// G-1 for the seed: A's own build and probe captures name pinned commit A, clean and stable, before A's
    /// output is used as the warm root's seed.
    /// </summary>
    public static IReadOnlyList<ParityMismatch> SeedSource(ParityLeg seed, string pinnedCommit)
    {
        var mismatches = new List<ParityMismatch>();
        if (seed.Lineage != "seed" || seed.ExpectedCommit != pinnedCommit)
            mismatches.Add(new(C2378Guard.SourceBinding, $"{seed.Role} lineage={seed.Lineage} expected={seed.ExpectedCommit} pinned={pinnedCommit}"));
        SourceGuard(seed with { ExpectedCommit = pinnedCommit }, mismatches);
        return mismatches;
    }

    /// <summary>G-8: <c>equal</c> only when the comparison found nothing; any mismatch holds adoption.</summary>
    public static string Classify(IReadOnlyList<ParityMismatch> mismatches) =>
        mismatches.Count == 0 ? C2378Status.Equal : C2378Status.Held;

    private static void SourceGuard(ParityLeg leg, List<ParityMismatch> mismatches)
    {
        var captures = new[] { ("build-start", leg.BuildStart), ("build-end", leg.BuildEnd), ("probe-start", leg.ProbeStart), ("probe-end", leg.ProbeEnd) };
        foreach (var (name, capture) in captures)
        {
            if (capture.CaptureStatus != "known" || capture.DirtyFiles != 0 || capture.Commit != leg.ExpectedCommit || capture.Fingerprint is null)
                mismatches.Add(new(C2378Guard.SourceBinding,
                    $"{leg.Role} {name}: status={capture.CaptureStatus} dirty={capture.DirtyFiles} commit={capture.Commit} expected={leg.ExpectedCommit}"));
        }
        if (captures.Select(c => c.Item2.Fingerprint).Distinct().Count() != 1)
            mismatches.Add(new(C2378Guard.SourceBinding, leg.Role + " fingerprint changed across boundaries"));
    }

    private static void LineageGuard(ParityLeg seed, ParityLeg candidate, ParityLeg reference, List<ParityMismatch> mismatches)
    {
        void Fail(string detail) => mismatches.Add(new(C2378Guard.IndependentOracle, detail));
        foreach (var leg in new[] { seed, candidate, reference })
            if (!CheckpointCrossShaParityFixture.IsReservedIdentity(leg.RootIdentity))
                Fail(leg.Role + " root identity was not kept across its build and probe: " + leg.RootIdentity);
        if (reference.Lineage != "fresh" || !reference.RootEmptyBeforeBuild)
            Fail($"reference lineage={reference.Lineage} emptyBefore={reference.RootEmptyBeforeBuild}");
        if (reference.RootIdentity == candidate.RootIdentity || reference.RootIdentity == seed.RootIdentity)
            Fail("reference shares a root identity with the candidate or seed");
        if (Overlaps(reference.RootPath, candidate.RootPath))
            Fail("reference root " + reference.RootPath + " overlaps candidate root " + candidate.RootPath);
        if (candidate.Lineage != "continuation" || !candidate.SeedObservedBeforeBuild)
            Fail($"candidate lineage={candidate.Lineage} seedObserved={candidate.SeedObservedBeforeBuild}");
        if (candidate.RootIdentity != seed.RootIdentity || !string.Equals(candidate.RootPath, seed.RootPath, PathComparison))
            Fail("candidate is not the seed's root");
    }

    private static bool Overlaps(string a, string b)
    {
        var x = Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)) + Path.DirectorySeparatorChar;
        var y = Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)) + Path.DirectorySeparatorChar;
        return x.StartsWith(y, PathComparison) || y.StartsWith(x, PathComparison);
    }

    private static void RosterGuard(ParityLeg leg, List<ParityMismatch> mismatches)
    {
        if (leg.Cases.Count != 1 || leg.MalformedCaseLines.Count != 0 || leg.Cases.Any(c => c.Id != ExpectedCase))
            mismatches.Add(new(C2378Guard.CaseRoster,
                $"{leg.Role}: {leg.Cases.Count} records [{string.Join(",", leg.Cases.Select(c => c.Id))}], {leg.MalformedCaseLines.Count} malformed"));
    }

    private static void OriginGuard(ParityLeg leg, List<ParityMismatch> mismatches)
    {
        foreach (var record in leg.Cases)
        {
            foreach (var (loaded, file) in new[] { (record.AppPath, AppFile), (record.LibPath, LibFile) })
            {
                var expected = Path.GetFullPath(Path.Combine(leg.RuntimeDirectory, file));
                if (!string.Equals(Path.GetFullPath(loaded), expected, PathComparison) || leg.Digest(file) is null)
                    mismatches.Add(new(C2378Guard.LoadedAssemblyOrigin, $"{leg.Role} loaded {loaded}, expected {expected}"));
            }
        }
    }

    private static void PathGuard(ParityLeg leg, List<ParityMismatch> mismatches)
    {
        var paths = leg.Runtime.Select(f => f.Path).ToArray();
        if (paths.Length != paths.Distinct(StringComparer.Ordinal).Count())
            mismatches.Add(new(C2378Guard.RuntimePaths, leg.Role + " has duplicate runtime paths"));
        else if (paths.Length != paths.Distinct(StringComparer.OrdinalIgnoreCase).Count())
            mismatches.Add(new(C2378Guard.RuntimePaths, leg.Role + " has case-aliased runtime paths"));
        if (paths.Any(p => p.Contains('\\') || p.StartsWith('/') || p.Split('/').Contains("..")))
            mismatches.Add(new(C2378Guard.RuntimePaths, leg.Role + " has a non-relative runtime path"));
    }

    private static void OwnershipGuard(ParityLeg leg, List<ParityMismatch> mismatches)
    {
        if (leg.AsBuilt.Count == 0)
            mismatches.Add(new(C2378Guard.OutputOwnership, leg.Role + " has no as-built inventory"));
        var changed = leg.AsBuilt.Keys.Union(leg.PostHost.Keys, StringComparer.Ordinal)
            .Where(k => !leg.AsBuilt.TryGetValue(k, out var a) || !leg.PostHost.TryGetValue(k, out var p) || a != p)
            .Order(StringComparer.Ordinal).ToArray();
        if (changed.Length > 0)
            mismatches.Add(new(C2378Guard.OutputOwnership, leg.Role + " graph changed across the host: " + string.Join(",", changed)));
    }
}

/// <summary>
/// The fixture world: one synthetic SHA-1 repository with commits A and B, the stable warm root and the fresh
/// oracle root, three serial real SDK builds and three probe launches. Children are bounded through
/// <see cref="CheckpointFixtureProcess"/>; the scratch lives in the caller's owned checkpoint scope.
/// </summary>
internal sealed class CheckpointCrossShaParityFixture
{
    // Pinned fixture object IDs (CARD-2378 Code): libgit2 commits of the literals below.
    public const string CommitA = "564d35a033da4cb5507e0daf119c63e7951ebc65";
    public const string CommitB = "5a27f41958a580685a2b29b0c9dc570053c512a4";
    public const string TreeA = "8c5b57eb94b50bd1aac6fcc877f3f306ab32f01e";
    public const string TreeB = "3ef00d3a29156b7cf1aafd8860c0481c339ac9a9";

    public const string EntryProject = "App/Parity.App.csproj";
    public const string OracleRelative = "App/bin-c2378-oracle/artifacts";
    private static readonly DateTimeOffset TimeA = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset TimeB = new(2000, 1, 1, 0, 0, 1, TimeSpan.Zero);
    private static readonly DateTime SentinelTime = new(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public string Scratch { get; }
    public string Repo { get; }
    public string CandidateRoot { get; }
    public string OracleRoot { get; }
    public string EntryKey { get; }
    public string RecipeKey { get; }
    public string Dotnet { get; }
    public string SdkVersion { get; private set; } = "unknown";
    public string ObservedCommitA { get; private set; } = "";
    public string ObservedCommitB { get; private set; } = "";
    public string ObservedTreeA { get; private set; } = "";
    public string ObservedTreeB { get; private set; } = "";
    public Dictionary<string, object?> Record { get; } = new(StringComparer.Ordinal);
    public List<Dictionary<string, object?>> Phases { get; } = [];
    public List<Dictionary<string, object?>> Disk { get; } = [];
    public Dictionary<string, (string Sha, DateTime Mtime)> Sentinels { get; } = new(StringComparer.Ordinal);
    public int Children { get; private set; }

    private readonly TimeSpan _buildCap;
    private readonly TimeSpan _probeCap;
    private readonly IReadOnlyList<string> _properties;

    public CheckpointCrossShaParityFixture(string scratch)
    {
        Scratch = scratch;
        Repo = Path.Combine(scratch, "repo");
        Directory.CreateDirectory(Repo);
        _buildCap = TimeSpan.FromSeconds(OperatingSystem.IsWindows() ? 60 : 45);
        _probeCap = TimeSpan.FromSeconds(10);
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        Dotnet = !string.IsNullOrEmpty(host) && File.Exists(host) ? host : "dotnet";
        EntryKey = "parity-app-" + Hex(SHA256.HashData(Encoding.UTF8.GetBytes(EntryProject)))[..12];
        _properties = ["Configuration=Release", "PathMap=" + Repo + "=/_/"];
        // The recipe key is stable across source changes: entry, configuration, TFM and the mapped properties.
        RecipeKey = "r-" + Hex(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",
            new[] { EntryProject, "net10.0", "Release", "PathMap=<repo>=/_/", "UseArtifactsOutput" }))))[..16];
        CandidateRoot = Path.Combine(Repo, "bin", "checkpoint-head-v1", EntryKey, RecipeKey);
        OracleRoot = Path.Combine(Repo, OracleRelative.Replace('/', Path.DirectorySeparatorChar));
    }

    public static string RuntimeDirectoryOf(string root) => Path.Combine(root, "bin", "Parity.App", "release");

    // ---- repository -------------------------------------------------------------------------------

    private static readonly string CommonProperties = string.Join("", [
        "<TargetFramework>net10.0</TargetFramework>",
        "<ImplicitUsings>disable</ImplicitUsings><Nullable>enable</Nullable>",
        "<Deterministic>true</Deterministic><DebugType>none</DebugType><DebugSymbols>false</DebugSymbols>",
        "<GenerateDocumentationFile>false</GenerateDocumentationFile>",
        "<IncludeSourceRevisionInInformationalVersion>false</IncludeSourceRevisionInInformationalVersion>",
        "<EnableSourceLink>false</EnableSourceLink><EnableSourceControlManagerQueries>false</EnableSourceControlManagerQueries>",
        "<UseAppHost>false</UseAppHost><UseSharedCompilation>false</UseSharedCompilation>",
        "<NuGetAudit>false</NuGetAudit>",
        "<DefaultItemExcludes>$(DefaultItemExcludes);bin/**;obj/**;bin-*/**</DefaultItemExcludes>",
    ]);

    private static IReadOnlyDictionary<string, string> FilesA() => new SortedDictionary<string, string>(StringComparer.Ordinal)
    {
        [".gitignore"] = "/bin/\n/App/bin-c2378-oracle/\n/App/bin/\n/App/obj/\n/Lib/bin/\n/Lib/obj/\n",
        ["global.json"] = "{\n  \"sdk\": {\n    \"version\": \"10.0.204\",\n    \"rollForward\": \"latestMinor\"\n  }\n}\n",
        ["NuGet.Config"] = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<configuration>\n  <packageSources>\n    <clear />\n  </packageSources>\n  <auditSources>\n    <clear />\n  </auditSources>\n</configuration>\n",
        ["Directory.Build.props"] = "<Project />\n",
        ["Directory.Build.targets"] = "<Project />\n",
        ["Directory.Packages.props"] = "<Project />\n",
        ["Lib/Parity.Lib.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>" + CommonProperties + "<RootNamespace>Parity</RootNamespace></PropertyGroup>\n</Project>\n",
        ["Lib/Value.cs"] = "namespace Parity;\n\npublic static class Value\n{\n    public static int Current => 1;\n}\n",
        ["App/Parity.App.csproj"] = AppProject(copyLegacy: true),
        ["App/Program.cs"] = string.Join("\n", [
            "var value = Parity.Value.Current;",
            "var passed = value == 2;",
            "var app = System.Reflection.Assembly.GetEntryAssembly()!.Location;",
            "var lib = typeof(Parity.Value).Assembly.Location;",
            "System.Console.WriteLine(\"C2378_CASE\\t" + ParityComparator.ExpectedCase + "\\t\" + (passed ? \"passed\" : \"failed\") + \"\\t\" + value + \"\\t\" + app + \"\\t\" + lib);",
            "return passed ? 0 : 23;",
            ""]),
        ["App/legacy.txt"] = "legacy-A\n",
    };

    private static string AppProject(bool copyLegacy) =>
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>" + CommonProperties + "<OutputType>Exe</OutputType></PropertyGroup>\n" +
        "  <ItemGroup>\n    <ProjectReference Include=\"../Lib/Parity.Lib.csproj\" />\n  </ItemGroup>\n" +
        (copyLegacy ? "  <ItemGroup>\n    <None Update=\"legacy.txt\" CopyToOutputDirectory=\"PreserveNewest\" />\n  </ItemGroup>\n" : "") +
        "</Project>\n";

    /// <summary>Commits A (root) and B (child of A) with fixed identities and times, then checks out A.</summary>
    public void CreateRepository()
    {
        Repository.Init(Repo);
        using var repo = new Repository(Repo);
        repo.Config.Set("core.autocrlf", false);
        repo.Config.Set("core.filemode", false);
        repo.Config.Set("maintenance.auto", false);
        foreach (var (relative, text) in FilesA())
            WriteText(relative, text);
        Commands.Stage(repo, "*");
        var a = repo.Commit("C2378 A", Signature(TimeA), Signature(TimeA), new CommitOptions());
        repo.CreateBranch("c2378-a", a);

        WriteText("Lib/Value.cs", "namespace Parity;\n\npublic static class Value\n{\n    public static int Current => 2;\n}\n");
        WriteText("App/Parity.App.csproj", AppProject(copyLegacy: false));
        Commands.Remove(repo, "App/legacy.txt");
        Commands.Stage(repo, "*");
        var b = repo.Commit("C2378 B", Signature(TimeB), Signature(TimeB), new CommitOptions());
        repo.CreateBranch("c2378-b", b);
        ObservedCommitA = a.Sha;
        ObservedCommitB = b.Sha;
        ObservedTreeA = a.Tree.Sha;
        ObservedTreeB = b.Tree.Sha;
        Commands.Checkout(repo, repo.Branches["c2378-a"]);
    }

    public void CheckoutB()
    {
        using var repo = new Repository(Repo);
        Commands.Checkout(repo, repo.Branches["c2378-b"]);
    }

    public bool IgnoresCandidateRoot()
    {
        using var repo = new Repository(Repo);
        return repo.Ignore.IsPathIgnored("bin/") &&
               repo.Ignore.IsPathIgnored(Path.GetRelativePath(Repo, CandidateRoot).Replace('\\', '/') + "/") &&
               repo.Ignore.IsPathIgnored(OracleRelative + "/");
    }

    private static LibGit2Sharp.Signature Signature(DateTimeOffset when) => new("Parity Fixture", "parity@example.invalid", when);

    private void WriteText(string relative, string text)
    {
        var path = Path.Combine(Repo, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new UTF8Encoding(false).GetBytes(text.ReplaceLineEndings("\n")));
    }

    // ---- sentinels, roots and inventories ----------------------------------------------------------

    /// <summary>Byte and mtime sentinels in the project-local native roots and an owned neighbouring directory.</summary>
    public void PlantSentinels()
    {
        foreach (var relative in new[] { "App/bin", "App/obj", "Lib/bin", "Lib/obj", "bin/c2378-neighbor" })
        {
            var path = Path.Combine(Repo, relative.Replace('/', Path.DirectorySeparatorChar), "c2378-sentinel.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "sentinel " + relative + " " + Guid.NewGuid().ToString("N") + "\n");
            File.SetLastWriteTimeUtc(path, SentinelTime);
            Sentinels[relative] = (Hash(path), File.GetLastWriteTimeUtc(path));
        }
    }

    public IReadOnlyList<string> ChangedSentinels() => Sentinels
        .Where(pair =>
        {
            var path = Path.Combine(Repo, pair.Key.Replace('/', Path.DirectorySeparatorChar), "c2378-sentinel.txt");
            return !File.Exists(path) || Hash(path) != pair.Value.Sha || File.GetLastWriteTimeUtc(path) != pair.Value.Mtime;
        })
        .Select(pair => pair.Key).ToArray();

    /// <summary>Creates an empty owned root with a fresh identity token; returns the token.</summary>
    public static string ReserveRoot(string root)
    {
        if (Directory.Exists(root) || File.Exists(root))
            throw new InvalidOperationException("root already exists: " + root);
        Directory.CreateDirectory(root);
        var token = Guid.NewGuid().ToString("N");
        File.WriteAllText(Path.Combine(root, ".c2378-root-id"), token);
        return token;
    }

    public static string? RootIdentity(string root)
    {
        var path = Path.Combine(root, ".c2378-root-id");
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    /// <summary>A token <see cref="ReserveRoot"/> could have issued (32 lowercase hex); a lost identity never is.</summary>
    public static bool IsReservedIdentity(string identity) =>
        identity.Length == 32 && identity.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>The recorded identity of a root whose reserved marker went missing or changed during its leg.</summary>
    public static string LostIdentity(string role, string? afterBuild, string? afterProbe) =>
        "lost:" + role + ":build=" + (afterBuild ?? "missing") + ":probe=" + (afterProbe ?? "missing");

    public static IReadOnlyList<ParityFile> RuntimeInventory(string runtimeDirectory) =>
        Directory.Exists(runtimeDirectory)
            ? Directory.EnumerateFiles(runtimeDirectory, "*", SearchOption.AllDirectories)
                .Select(path => new ParityFile(PortableRelative(runtimeDirectory, path), Hash(path)))
                .OrderBy(f => f.Path, StringComparer.Ordinal).ToArray()
            : [];

    public static IReadOnlyDictionary<string, string> Snapshot(string root) =>
        Directory.Exists(root)
            ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .ToDictionary(path => PortableRelative(root, path), Hash, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);

    // Only this OS's own directory separator becomes '/': on Windows '\' and '/' stay equivalent, while on Linux a
    // literal '\' is a filename character and is kept, so "a/b" and "a\b" remain distinct inventory keys.
    private static string PortableRelative(string root, string path) =>
        Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');

    public static string Hash(string path) => Hex(SHA256.HashData(File.ReadAllBytes(path)));

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    public void MeasureDisk(string point)
    {
        static (int Files, long Bytes) Size(string root) => Directory.Exists(root)
            ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Aggregate((0, 0L), (acc, f) => (acc.Item1 + 1, acc.Item2 + new FileInfo(f).Length))
            : (0, 0L);
        var candidate = Size(CandidateRoot);
        var oracle = Size(OracleRoot);
        var ephemeral = Size(Path.Combine(Scratch, "state"));
        var evidence = Size(Path.Combine(Scratch, "probe"));
        long? free = null;
        try { free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(Scratch))!).AvailableFreeSpace; } catch (Exception) { }
        Disk.Add(new()
        {
            ["point"] = point,
            ["candidateFiles"] = candidate.Files, ["candidateBytes"] = candidate.Bytes,
            ["oracleFiles"] = oracle.Files, ["oracleBytes"] = oracle.Bytes,
            ["ephemeralFiles"] = ephemeral.Files, ["ephemeralBytes"] = ephemeral.Bytes,
            ["evidenceFiles"] = evidence.Files, ["evidenceBytes"] = evidence.Bytes,
            ["allocatedBytes"] = "unobserved", ["freeBytes"] = free,
        });
    }

    // ---- source observation ------------------------------------------------------------------------

    public SourceObservation CaptureSource() => SourceSnapshot.CaptureHead(Repo);

    // ---- SDK children ------------------------------------------------------------------------------

    /// <summary>An offline SDK child: private CLI home, package folder, temp and user config; ambient build and
    /// restore overrides removed so nothing above the fixture shapes the graph.</summary>
    public ProcessStartInfo Sdk(string workingDirectory, params string[] args)
    {
        var start = new ProcessStartInfo(Dotnet) { WorkingDirectory = workingDirectory, StandardOutputEncoding = new UTF8Encoding(false) };
        foreach (var key in start.Environment.Keys.ToArray())
        {
            if (key.StartsWith("MSBUILD", StringComparison.OrdinalIgnoreCase) || key.StartsWith("NUGET", StringComparison.OrdinalIgnoreCase)
                || (key.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase) && !key.StartsWith("DOTNET_ROOT", StringComparison.OrdinalIgnoreCase))
                || key.StartsWith("VSTEST", StringComparison.OrdinalIgnoreCase) || key.StartsWith("TESTINGPLATFORM", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)
                || key is "Configuration" or "Platform" or "TargetFramework" or "RuntimeIdentifier" or "OutDir" or "OutputPath"
                    or "BaseOutputPath" or "BaseIntermediateOutputPath" or "IntermediateOutputPath" or "ArtifactsPath" or "UseArtifactsOutput"
                    or "RestoreSources" or "RestorePackagesPath")
                start.Environment.Remove(key);
        }
        var state = Path.Combine(Scratch, "state");
        var home = Path.Combine(state, "home");
        var temp = Path.Combine(state, "tmp");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(temp);
        start.Environment["DOTNET_CLI_HOME"] = Path.Combine(state, "cli-home");
        start.Environment["NUGET_PACKAGES"] = Path.Combine(state, "packages");
        start.Environment["NUGET_HTTP_CACHE_PATH"] = Path.Combine(state, "http-cache");
        start.Environment["NUGET_PLUGINS_CACHE_PATH"] = Path.Combine(state, "plugins-cache");
        start.Environment["DOTNET_NOLOGO"] = "1";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        start.Environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
        start.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false";
        start.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["HOME"] = home;
        start.Environment["TMPDIR"] = temp;
        start.Environment["TEMP"] = temp;
        start.Environment["TMP"] = temp;
        if (OperatingSystem.IsWindows())
        {
            start.Environment["APPDATA"] = Path.Combine(home, "AppData", "Roaming");
            start.Environment["LOCALAPPDATA"] = Path.Combine(home, "AppData", "Local");
        }
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        return start;
    }

    public CheckpointFixtureProcess.Output RunChild(string phase, ProcessStartInfo start, TimeSpan cap, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        Children++;
        CheckpointFixtureProcess.Output? output = null;
        try
        {
            output = CheckpointFixtureProcess.Run(start, (int)cap.TotalMilliseconds, cancellationToken);
            return output;
        }
        finally
        {
            Phases.Add(new()
            {
                ["phase"] = phase, ["exit"] = output?.Exit, ["ms"] = watch.ElapsedMilliseconds, ["capMs"] = (long)cap.TotalMilliseconds,
            });
        }
    }

    public void ResolveSdk(CancellationToken cancellationToken)
    {
        var output = RunChild("sdk-version", Sdk(Repo, "--version"), TimeSpan.FromSeconds(10), cancellationToken);
        if (output.Exit != 0)
            throw new InvalidOperationException("dotnet --version failed: " + output.Stdout + output.Stderr);
        SdkVersion = output.Stdout.Trim();
    }

    public IReadOnlyList<string> BuildProperties(string root) =>
        [.. _properties.Select(p => "--property:" + p), "--property:ArtifactsPath=" + root];

    public CheckpointFixtureProcess.Output Build(string phase, string root, CancellationToken cancellationToken)
    {
        var args = new List<string> { "build", EntryProject, "-nologo", "-nodeReuse:false" };
        args.AddRange(BuildProperties(root));
        var start = Sdk(Repo, [.. args]);
        // Every leg is still a real build into its own root (the oracle a fresh one); only the compiler process is the
        // session's warm server (group-110). The fixture projects set UseSharedCompilation=false, so the warm switch is
        // a global property; without a warm server (Linux, or a failed warm-up) the build stays cold as before.
        CheckpointWarmCompiler.ApplyAsync(start, cancellationToken).GetAwaiter().GetResult();
        if (start.Environment.TryGetValue("SharedCompilationId", out var pipe) && !string.IsNullOrEmpty(pipe))
        {
            start.ArgumentList.Add("-p:UseSharedCompilation=true");
            start.ArgumentList.Add("-p:SharedCompilationId=" + pipe);
        }
        else
            start.ArgumentList.Add("-p:UseSharedCompilation=false");
        return RunChild(phase, start, _buildCap, cancellationToken);
    }

    /// <summary>Launches the leg's App once with dotnet exec and an absolute path, from a run-owned directory.</summary>
    public (CheckpointFixtureProcess.Output Output, List<ParityCase> Cases, List<string> Malformed) Probe(string phase, string root, CancellationToken cancellationToken)
    {
        var cwd = Path.Combine(Scratch, "probe", phase);
        Directory.CreateDirectory(cwd);
        var dll = Path.Combine(RuntimeDirectoryOf(root), ParityComparator.AppFile);
        var output = RunChild(phase, Sdk(cwd, "exec", dll), _probeCap, cancellationToken);
        var cases = new List<ParityCase>();
        var malformed = new List<string>();
        foreach (var line in output.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')))
        {
            if (!line.StartsWith("C2378_CASE", StringComparison.Ordinal)) continue;
            var parts = line.Split('\t');
            if (parts.Length == 6 && parts[0] == "C2378_CASE" && parts[2] is "passed" or "failed"
                && int.TryParse(parts[3], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value))
                cases.Add(new ParityCase(parts[1], parts[2], value, parts[4], parts[5]));
            else
                malformed.Add(line);
        }
        return (output, cases, malformed);
    }

    // ---- restore audit -----------------------------------------------------------------------------

    public static readonly string[] AuditedProjects = ["Parity.App", "Parity.Lib"];

    public static string AssetsPath(string root, string project) => Path.Combine(root, "obj", project, "project.assets.json");

    /// <summary>Intermediate audit of both project.assets.json graphs, warm root against the fresh oracle, with
    /// only the owned physical prefixes normalised. The comparison is recorded, not a parity guard; a missing
    /// input makes the audit incomplete, and an incomplete audit never credits the receipt.</summary>
    public RestoreAuditResult RestoreAudit() => RestoreAudit(CandidateRoot, OracleRoot);

    public RestoreAuditResult RestoreAudit(string candidateRoot, string oracleRoot)
    {
        var projects = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var missing = new List<string>();
        foreach (var project in AuditedProjects)
        {
            var warm = AssetsPath(candidateRoot, project);
            var fresh = AssetsPath(oracleRoot, project);
            foreach (var input in new[] { warm, fresh })
                if (!File.Exists(input))
                    missing.Add(Path.GetRelativePath(Scratch, input).Replace('\\', '/'));
            projects[project] = File.Exists(warm) && File.Exists(fresh)
                ? CompareAssets(File.ReadAllText(warm), candidateRoot, File.ReadAllText(fresh), oracleRoot)
                : "missing";
        }
        return new RestoreAuditResult(missing.Count == 0, projects, missing);
    }

    /// <summary>"equal" or "differs: k1,k2" (the differing top-level sections) after owned-prefix normalisation.</summary>
    public string CompareAssets(string warmText, string warmRoot, string freshText, string freshRoot)
    {
        var w = Normalise(warmText, warmRoot) as JsonObject;
        var f = Normalise(freshText, freshRoot) as JsonObject;
        if (w is null || f is null)
            return "differs: unparsed";
        var keys = w.Select(p => p.Key).Union(f.Select(p => p.Key), StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Where(k => !Same(k)).ToArray();
        return keys.Length == 0 ? "equal" : "differs: " + string.Join(",", keys);

        // Key presence is part of the document: an absent property and an explicit JSON null differ.
        bool Same(string key)
        {
            var inWarm = w.TryGetPropertyValue(key, out var warmValue);
            var inFresh = f.TryGetPropertyValue(key, out var freshValue);
            return inWarm == inFresh && JsonNode.DeepEquals(warmValue, freshValue);
        }

        // The whole document is kept. Only a string or property name that starts with an owned prefix (this leg's
        // root, then the fixture repository, then the scratch) has that prefix replaced by a token.
        JsonNode? Normalise(string text, string root)
        {
            var prefixes = new[] { (root, "<root>"), (Repo, "<repo>"), (Scratch, "<scratch>") };
            return Walk(JsonNode.Parse(text));

            JsonNode? Walk(JsonNode? node) => node switch
            {
                JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(Owned(p.Key), Walk(p.Value)))),
                JsonArray a => new JsonArray(a.Select(Walk).ToArray()),
                JsonValue v when v.TryGetValue<string>(out var s) => JsonValue.Create(Owned(s)),
                _ => node?.DeepClone(),
            };

            string Owned(string value)
            {
                foreach (var (prefix, token) in prefixes)
                {
                    var bare = Path.TrimEndingDirectorySeparator(prefix);
                    if (value.Length >= bare.Length && value.StartsWith(bare, ParityPathComparison)
                        && (value.Length == bare.Length || IsNativeSeparator(value[bare.Length])))
                        return token + value[bare.Length..];
                }
                return value;
            }
        }
    }

    // Only this OS's own separators end an owned prefix: on Linux '\' is a filename character, so root + "\x"
    // names a sibling of the root and must keep its physical path.
    private static bool IsNativeSeparator(char c) => c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar;

    private static StringComparison ParityPathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}

/// <summary>The restore audit: per-project verdicts and every missing input (relative to the scratch).</summary>
internal sealed record RestoreAuditResult(bool Complete, IReadOnlyDictionary<string, string> Projects, IReadOnlyList<string> Missing);
