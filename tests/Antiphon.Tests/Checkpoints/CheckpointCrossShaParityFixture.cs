using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using Antiphon.Tests.TestHelpers;
using LibGit2Sharp;
using Shouldly;

namespace Antiphon.Tests.Checkpoints;

internal sealed class CheckpointCrossShaParityFixture : IDisposable
{
    internal const string CaseId = "C2378.Probe.ValueIsTwo";
    private const string Project = "App/Parity.App.csproj";
    private const string AppDll = "Parity.App.dll";
    private const string LibDll = "Parity.Lib.dll";
    private const string Legacy = "legacy.txt";
    private const string Candidate = "bin/checkpoint-head-v1/parity-app/release-net10-sdk";
    private const string Oracle = "App/bin-c2378-oracle";
    private const string CommitA = "9f1476717ba02cae407b8d0f321caf5659fcc686";
    private const string CommitB = "d3566a1e8c25d3395e7e333051ffce3f3b201142";
    private static readonly StringComparison NativePathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] Recipe =
    [
        "--property:Deterministic=true",
        "--property:DebugType=none",
        "--property:DebugSymbols=false",
        "--property:IncludeSourceRevisionInInformationalVersion=false",
        "--property:EnableSourceLink=false",
        "--property:UseAppHost=false",
        "--property:UseSharedCompilation=false",
        "--property:NuGetAudit=false",
    ];

    private readonly string _scratch;
    private readonly string _root;
    private readonly string _state;
    private readonly string _probeDirectory;
    private readonly string _evidenceDirectory;
    private readonly string _dotnet;
    private readonly Repository _repo;
    private readonly Dictionary<string, DiskSample> _disk = new(StringComparer.Ordinal);
    private readonly string _attempt = Guid.NewGuid().ToString("N");
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    internal CheckpointCrossShaParityFixture(string scratch)
    {
        _scratch = scratch;
        _root = Path.Combine(scratch, "repo");
        _state = Path.Combine(scratch, "sdk-state");
        _probeDirectory = Path.Combine(scratch, "probe");
        _evidenceDirectory = Path.Combine(scratch, "evidence");
        foreach (var path in new[] { _root, _probeDirectory, _evidenceDirectory, State("home"), State("packages"), State("tmp"), State("http") })
            Directory.CreateDirectory(path);
        _dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host
            ? Path.GetFullPath(host) : "dotnet";

        FixtureGitInProcess.TryRun(_root, ["init", "-b", "parity"]).ShouldBe("");
        _repo = new Repository(_root);
        _repo.Config.Set("core.autocrlf", false);
        _repo.Config.Set("core.filemode", false);
    }

    internal Experiment Run(CancellationToken cancellationToken)
    {
        WriteInputs();
        var a = Commit("A", 0, CommitA);
        Write("Lib/Value.cs", Source(2));
        Write(Project, AppProject(copyLegacy: false));
        Commands.Remove(_repo, "App/legacy.txt");
        var b = Commit("B", 1, CommitB);
        b.Parents.Single().Sha.ShouldBe(a.Sha);
        a.Parents.ShouldBeEmpty();
        Commands.Checkout(_repo, a);

        var sdk = RunChild("sdk-version", _root, 10_000, cancellationToken, "--version");
        sdk.Exit.ShouldBe(0, sdk.Stdout + sdk.Stderr);
        var sdkVersion = sdk.Stdout.Trim();

        foreach (var directory in new[] { "App/bin", "App/obj", "Lib/bin", "Lib/obj" })
            Write(directory + "/sentinel.txt", directory + "\n");
        var neighbor = Directory.CreateDirectory(Path.Combine(_scratch, "neighbor")).FullName;
        File.WriteAllText(Path.Combine(neighbor, "sentinel.txt"), "neighbor\n");
        var candidate = Path.Combine(_root, Candidate);
        var oracle = BuildConfinement.LayoutFor(_root, Project, "bin-c2378-oracle/");
        var candidateLayout = new BuildConfinement.OutputLayout(candidate, Path.Combine(candidate, "artifacts"));
        _repo.Ignore.IsPathIgnored("bin/checkpoint-head-v1/parity-app/release-net10-sdk/artifacts/").ShouldBeTrue();
        _repo.Ignore.IsPathIgnored("bin/").ShouldBeTrue();
        var outside = Outside();
        Sample("before-seed");
        var seed = BuildAndProbe("a", a, candidateLayout, cancellationToken);
        Sample("after-a");
        Outside().ShouldBe(outside, "A must preserve paths outside its graph");

        Commands.Checkout(_repo, b);
        outside = Outside();
        Identity(candidate).SameAs(seed.RootIdentity).ShouldBeTrue("A root survived checkout B");
        var retained = Snapshot(candidate);
        retained.ShouldBe(seed.AfterHost, "A output survived checkout B");
        foreach (var project in new[] { "Parity.App", "Parity.Lib" })
            retained.Keys.ShouldContain("artifacts/obj/" + project + "/project.assets.json");
        Sample("before-warm-b");

        var warm = BuildAndProbe("warm-b", b, candidateLayout, cancellationToken);
        Sample("after-warm-b");
        Outside().ShouldBe(outside, "writes outside the two owned graph roots");
        warm.RootIdentity.SameAs(seed.RootIdentity).ShouldBeTrue("warm B must keep the A root");
        Directory.Exists(oracle.Owned).ShouldBeFalse("fresh oracle root existed before its build");
        File.Exists(oracle.Owned).ShouldBeFalse("fresh oracle output path was already occupied");
        var fresh = BuildAndProbe("fresh-b", b, oracle, cancellationToken);
        Directory.GetFileSystemEntries(Path.GetDirectoryName(candidate)!).ShouldBe([candidate], "one candidate recipe root");
        Sample("after-fresh-b");
        Snapshot(candidate).ShouldBe(warm.AfterHost, "oracle must leave the warm graph untouched");
        Outside().ShouldBe(outside, "builds and probes must preserve native and neighboring paths");

        var binding = CheckpointBuildBinding.Expected(_root, Project, _evidenceDirectory,
            Recipe, warm.BuildEnd);
        Directory.CreateDirectory(binding.OutputPath);
        File.WriteAllText(binding.PathName, JsonSerializer.Serialize(binding, CheckpointApp.Json));
        var bindingResult = binding.Check();
        bindingResult.ShouldBe("verified", "stale-binding control requires matching B metadata");

        return new Experiment(_attempt, sdkVersion, sdk.Milliseconds, seed, warm, fresh, bindingResult, _disk, _clock.ElapsedMilliseconds);
    }

    private Leg BuildAndProbe(string name, Commit expected, BuildConfinement.OutputLayout layout,
        CancellationToken cancellationToken)
    {
        var buildStart = Capture();
        var sourceMtime = File.GetLastWriteTimeUtc(Path.Combine(_root, "Lib", "Value.cs"));
        var build = RunChild(name + "-build", _root, OperatingSystem.IsWindows() ? 60_000 : 45_000,
            cancellationToken, [
                "build", Project, "--configuration", "Release", "--nologo", "-nodeReuse:false", "-maxcpucount:1",
                "--property:UseArtifactsOutput=true", "--property:ArtifactsPath=" + layout.Artifacts,
                "--property:RestoreConfigFile=" + Path.Combine(_root, "NuGet.Config"),
                "--property:PathMap=" + _root + "=/_/parity", .. Recipe,
            ]);
        var buildEnd = Capture();
        build.Exit.ShouldBe(0, build.Stdout + build.Stderr);
        var rootIdentity = Identity(layout.Owned);
        var runtime = Path.GetFullPath(Path.Combine(layout.Artifacts, "bin", "Parity.App", "release"));
        var hashClock = Stopwatch.StartNew();
        var images = Snapshot(runtime);
        foreach (var required in new[] { AppDll, LibDll, "Parity.App.deps.json", "Parity.App.runtimeconfig.json" })
            images.Keys.ShouldContain(required);
        var assets = ReadAssets(layout);
        var beforeHost = Snapshot(layout.Owned);
        hashClock.Stop();

        var probeStart = Capture();
        var probe = RunChild(name + "-probe", _probeDirectory, 10_000, cancellationToken, "exec", Path.Combine(runtime, AppDll));
        var probeEnd = Capture();
        probe.Stderr.ShouldBeEmpty();
        var records = probe.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<ProbeCase>(line, Json) ?? throw new InvalidDataException("null probe case")).ToArray();
        hashClock.Start();
        var afterHost = Snapshot(layout.Owned);
        hashClock.Stop();
        Identity(layout.Owned).SameAs(rootIdentity).ShouldBeTrue("probe replaced build root");
        return new Leg(name, expected.Sha, expected.Tree.Sha, layout.Owned, runtime, rootIdentity, buildStart,
            buildEnd, probeStart, probeEnd, sourceMtime, build.Exit, build.Milliseconds, build.Stdout.Trim(), hashClock.ElapsedMilliseconds,
            probe.Exit, probe.Milliseconds, records, images, beforeHost, afterHost, assets);
    }

    internal static void WriteRecord(Experiment run, string status, IReadOnlyList<string> differences, string scratch,
        long teardownMilliseconds)
    {
        var record = new
        {
            Protocol = 1,
            run.Attempt,
            QualificationAttempt = Environment.GetEnvironmentVariable("C2378_QUALIFICATION_ATTEMPT"),
            CandidateSha = Environment.GetEnvironmentVariable("C2378_CANDIDATE_SHA"),
            Platform = OperatingSystem.IsWindows() ? "windows" : "linux",
            run.Sdk,
            run.SdkMilliseconds,
            Configuration = "Release",
            TargetFramework = "net10.0",
            Recipe,
            Status = status,
            Differences = differences,
            run.Binding,
            Seed = Evidence(run.Seed),
            Warm = Evidence(run.Warm),
            Fresh = Evidence(run.Fresh),
            run.Disk,
            Teardown = new
            {
                Scratch = scratch,
                RootRemoved = !Directory.Exists(scratch),
                Milliseconds = teardownMilliseconds,
                FreeBytes = new DriveInfo(Path.GetPathRoot(scratch)!).AvailableFreeSpace,
            },
            run.Milliseconds,
        };
        // Native lanes retain process stdout even when TUnit suppresses a passed case's captured output.
        using var stdout = new StreamWriter(Console.OpenStandardOutput(), leaveOpen: true);
        stdout.WriteLine("C2378_PARITY " + JsonSerializer.Serialize(record, Json));
    }

    private static object Evidence(Leg leg) => new
    {
        leg.Name, leg.Commit, leg.Tree, leg.Root, leg.RuntimeRoot, leg.RootIdentity,
        leg.BuildStart, leg.BuildEnd, leg.ProbeStart, leg.ProbeEnd, leg.SourceMtimeUtc,
        leg.BuildExit, leg.BuildMilliseconds, leg.BuildOutput, leg.InventoryMilliseconds,
        leg.Exit, leg.ProbeMilliseconds, leg.Cases, leg.Runtime,
        Intermediate = leg.BeforeHost.Where(file => file.Key.StartsWith("artifacts/obj/", StringComparison.Ordinal))
            .ToDictionary(file => file.Key, file => file.Value.Bytes),
        RestoreGraph = leg.Assets.ToDictionary(item => item.Key, item => JsonNode.Parse(item.Value)),
        HostPreservedGraph = HostKeptGraph(leg),
        RestoreMilliseconds = (long?)null,
        CompileMilliseconds = (long?)null,
    };

    internal static string? CalibrationFailure(Leg seed, Leg fresh)
    {
        if (seed.Runtime[LibDll].Sha256 == fresh.Runtime[LibDll].Sha256) return "identical Lib digests";
        return null;
    }

    internal static void RequireWitnessControls(Experiment run)
    {
        var (seed, warm, fresh) = (run.Seed, run.Warm, run.Fresh);
        foreach (var leg in new[] { seed, warm, fresh })
        {
            SourceMatches(leg, leg == seed ? CommitA : CommitB).ShouldBeTrue("actual source for " + leg.Name);
            RosterMatches(leg).ShouldBeTrue("actual case roster for " + leg.Name);
            OutcomeIsValid(leg).ShouldBeTrue("actual process protocol for " + leg.Name);
            LoadedOwnAssemblies(leg).ShouldBeTrue("actual assembly origin for " + leg.Name);
            HostKeptGraph(leg).ShouldBeTrue("actual writer boundary for " + leg.Name);
        }
        seed.Cases.Single().Value.ShouldBe(1);
        seed.Runtime.Keys.ShouldContain(Legacy);
        fresh.Cases.Single().Value.ShouldBe(2);
        fresh.Runtime.Keys.ShouldNotContain(Legacy);
        CalibrationFailure(seed, fresh).ShouldBeNull("fixture calibration");
        CalibrationFailure(seed with { Runtime = ReplaceDigest(seed.Runtime, fresh.Runtime[LibDll]) }, fresh)
            .ShouldNotBeNull("distinct-fixture-bytes");

        // Stale bytes and actual failing inner result with a verified B stamp and
        // unchanged physical candidate root. The seed observation remains in the record.
        var stale = warm with
        {
            Runtime = seed.Runtime,
            Cases = seed.Cases,
            Exit = seed.Exit,
        };
        var rejection = Compare(stale, fresh, seed.RootIdentity, run.Binding);
        rejection.ShouldNotBeEmpty("stale-binding");
    }

    internal static List<string> Compare(Leg candidate, Leg oracle, FilesystemIdentity seedRoot, string binding)
    {
        // Committed V-1 baseline: a matching B stamp alone admits A's outcome and bytes.
        return binding == "verified" ? [] : ["source-binding"];
    }

    private static bool SourceMatches(Leg leg, string expected) =>
        leg.Commit == expected &&
        SourceEvidence.StateOf(leg.BuildStart, leg.BuildEnd) == "clean" &&
        SourceEvidence.StateOf(leg.BuildStart, leg.ProbeStart) == "clean" &&
        SourceEvidence.StateOf(leg.BuildStart, leg.ProbeEnd) == "clean" &&
        leg.BuildStart.Commit == expected && !string.IsNullOrEmpty(leg.BuildStart.Fingerprint);

    private static bool RosterMatches(Leg leg) =>
        leg.Cases.Length == 1 && leg.Cases[0].Id == CaseId;

    private static bool OutcomeIsValid(Leg leg) =>
        leg.Cases.FirstOrDefault() is { } c && (c.Value == 2
            ? c.Outcome == "passed" && leg.Exit == 0
            : c.Outcome == "failed" && leg.Exit == 23);

    private static bool LoadedOwnAssemblies(Leg leg) =>
        leg.Cases.FirstOrDefault() is { } c &&
        string.Equals(Path.Combine(leg.RuntimeRoot, AppDll), c.AppAssembly, NativePathComparison) &&
        string.Equals(Path.Combine(leg.RuntimeRoot, LibDll), c.LibAssembly, NativePathComparison);

    private static bool HostKeptGraph(Leg leg) => leg.BeforeHost.SequenceEqual(leg.AfterHost);

    private Dictionary<string, string> ReadAssets(BuildConfinement.OutputLayout layout)
    {
        var graphs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var project in new[] { "Parity.App", "Parity.Lib" })
        {
            var path = Path.Combine(layout.Artifacts, "obj", project, "project.assets.json");
            var assets = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            var restore = assets["project"]!["restore"]!.AsObject();
            foreach (var field in new[] { "projectUniqueName", "projectPath", "outputPath", "packagesPath" })
                restore[field] = Normalize(restore[field]!.GetValue<string>());
            var configs = restore["configFilePaths"]!.AsArray();
            for (var i = 0; i < configs.Count; i++)
                configs[i] = Normalize(configs[i]!.GetValue<string>());
            var folders = new JsonObject();
            foreach (var (key, value) in assets["packageFolders"]!.AsObject())
                folders.Add(Normalize(key), value?.DeepClone());
            assets["packageFolders"] = folders;
            graphs.Add(project, assets.ToJsonString(Json));
        }
        return graphs;

        string Normalize(string value)
        {
            var path = Path.GetFullPath(value).Replace('\\', '/').TrimEnd('/');
            foreach (var (prefix, token) in new[] { (layout.Owned, "<output>"), (_root, "<checkout>"), (_state, "<state>") })
            {
                var root = Path.GetFullPath(prefix).Replace('\\', '/').TrimEnd('/');
                if (path.Equals(root, NativePathComparison) || path.StartsWith(root + "/", NativePathComparison))
                    return token + path[root.Length..];
            }
            return value;
        }
    }

    private ChildResult RunChild(string phase, string cwd, int timeout, CancellationToken cancellationToken,
        params string[] args)
    {
        var start = new ProcessStartInfo(_dotnet) { WorkingDirectory = cwd };
        // The package-free probe inherits only what the installed host and native loader need.
        start.Environment.Clear();
        foreach (var name in new[] { "PATH", "SystemRoot", "WINDIR", "ComSpec", "PATHEXT", "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_ARM64" })
            if (Environment.GetEnvironmentVariable(name) is { } value)
                start.Environment[name] = value;
        foreach (var name in new[] { "HOME", "USERPROFILE", "DOTNET_CLI_HOME" })
            start.Environment[name] = State("home");
        foreach (var name in new[] { "TEMP", "TMP", "TMPDIR" })
            start.Environment[name] = State("tmp");
        start.Environment["NUGET_PACKAGES"] = State("packages");
        start.Environment["NUGET_HTTP_CACHE_PATH"] = State("http");
        start.Environment["DOTNET_NOLOGO"] = "1";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "true";
        start.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en-US";
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        using var timing = TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, phase);
        var clock = Stopwatch.StartNew();
        var result = CheckpointFixtureProcess.Run(start, timeout, cancellationToken);
        return new ChildResult(result.Exit, result.Stdout, result.Stderr, clock.ElapsedMilliseconds);
    }

    private SourceObservation Capture() => SourceSnapshot.CaptureHead(_root);

    private static FilesystemIdentity Identity(string path)
    {
        var identity = FilesystemIdentityReader.Read(CheckpointCleanupDefaults.Context.Io, path);
        identity.IsBound.ShouldBeTrue("filesystem identity for " + path);
        return identity;
    }

    private SortedDictionary<string, Image> Outside()
    {
        var outside = Snapshot(_root, Candidate, Oracle, ".git");
        foreach (var (key, info) in Snapshot(Path.Combine(_scratch, "neighbor")))
            outside.Add("../neighbor/" + key, info);
        return outside;
    }

    private static SortedDictionary<string, Image> Snapshot(string root, params string[] excluded)
    {
        var files = new SortedDictionary<string, Image>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Walk(root);
        return files;

        void Walk(string directory)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (excluded.Contains(relative, StringComparer.Ordinal)) continue;
                names.Add(relative).ShouldBeTrue("case-aliased inventory path " + relative);
                var attributes = File.GetAttributes(path);
                attributes.HasFlag(FileAttributes.ReparsePoint).ShouldBeFalse("linked inventory path " + path);
                if (attributes.HasFlag(FileAttributes.Directory))
                    Walk(path);
                else
                {
                    var info = new FileInfo(path);
                    using var contents = info.OpenRead();
                    files.Add(relative, new Image(Convert.ToHexString(SHA256.HashData(contents)), info.Length, info.LastWriteTimeUtc));
                }
            }
        }
    }

    private void Sample(string phase)
    {
        var graph = new[] { Candidate, Oracle }.Select(path => Path.Combine(_root, path))
            .Where(Directory.Exists).SelectMany(path => Snapshot(path)).ToArray();
        var runtime = graph.Where(file => file.Key.StartsWith("artifacts/bin/", StringComparison.Ordinal));
        var intermediates = graph.Where(file => !file.Key.StartsWith("artifacts/bin/", StringComparison.Ordinal));
        _disk.Add(phase, new DiskSample(new DriveInfo(Path.GetPathRoot(_scratch)!).AvailableFreeSpace,
            Usage.Of(runtime), Usage.Of(intermediates), Usage.Of(Snapshot(_state)),
            Usage.Of(Snapshot(_probeDirectory)), Usage.Of(Snapshot(_evidenceDirectory))));
    }

    private static SortedDictionary<string, Image> ReplaceDigest(SortedDictionary<string, Image> runtime, Image lib) =>
        new(runtime, StringComparer.Ordinal) { [LibDll] = runtime[LibDll] with { Sha256 = lib.Sha256 } };

    private Commit Commit(string suffix, int second, string pin)
    {
        Commands.Stage(_repo, "*");
        var who = new Signature("Parity Fixture", "parity@example.invalid", new DateTimeOffset(2000, 1, 1, 0, 0, second, TimeSpan.Zero));
        var commit = _repo.Commit("C2378 " + suffix, who, who);
        commit.Sha.ShouldBe(pin, "fixture commit " + suffix);
        _repo.Index.All(entry => entry.Mode == Mode.NonExecutableFile).ShouldBeTrue("fixture file modes");
        return commit;
    }

    private string State(string path) => Path.Combine(_state, path);

    private void Write(string relative, string text)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private void WriteInputs()
    {
        Write(".gitignore", "/bin/\n/App/bin-c2378-oracle/\n/App/bin/\n/App/obj/\n/Lib/bin/\n/Lib/obj/\n");
        Write("global.json", """{"sdk":{"version":"10.0.204","rollForward":"latestMinor"}}""" + "\n");
        foreach (var file in new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props" })
            Write(file, "<Project />\n");
        Write("NuGet.Config", "<configuration><packageSources><clear /></packageSources><auditSources><clear /></auditSources></configuration>\n");
        Write("Lib/Parity.Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>\n");
        Write("Lib/Value.cs", Source(1));
        Write(Project, AppProject(copyLegacy: true));
        Write("App/legacy.txt", "legacy-A\n");
        Write("App/Program.cs", """
            using System;
            using System.Text.Json;
            using Parity;

            var value = Value.Current;
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                id = "C2378.Probe.ValueIsTwo", outcome = value == 2 ? "passed" : "failed", value,
                appAssembly = typeof(Program).Assembly.Location, libAssembly = typeof(Value).Assembly.Location
            }));
            return value == 2 ? 0 : 23;
            """.ReplaceLineEndings("\n") + "\n");
    }

    private static string Source(int value) => $"namespace Parity; public static class Value {{ public static int Current => {value}; }}\n";

    private static string AppProject(bool copyLegacy) => """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup>
          <ItemGroup><ProjectReference Include="../Lib/Parity.Lib.csproj" /></ItemGroup>
        """.ReplaceLineEndings("\n") + "\n" + (copyLegacy
        ? "  <ItemGroup><None Update=\"legacy.txt\" CopyToOutputDirectory=\"PreserveNewest\" /></ItemGroup>\n"
        : "") + "</Project>\n";

    public void Dispose() => _repo.Dispose();

    private sealed record ChildResult(int Exit, string Stdout, string Stderr, long Milliseconds);
    internal sealed record Image(string Sha256, long Bytes, DateTime ModifiedUtc);
    internal sealed record ProbeCase(string Id, string Outcome, int Value, string AppAssembly, string LibAssembly);
    internal sealed record Leg(string Name, string Commit, string Tree, string Root, string RuntimeRoot, FilesystemIdentity RootIdentity,
        SourceObservation BuildStart, SourceObservation BuildEnd, SourceObservation ProbeStart, SourceObservation ProbeEnd,
        DateTime SourceMtimeUtc, int BuildExit, long BuildMilliseconds, string BuildOutput, long InventoryMilliseconds, int Exit, long ProbeMilliseconds,
        ProbeCase[] Cases, SortedDictionary<string, Image> Runtime, SortedDictionary<string, Image> BeforeHost,
        SortedDictionary<string, Image> AfterHost, Dictionary<string, string> Assets);
    internal sealed record Experiment(string Attempt, string Sdk, long SdkMilliseconds, Leg Seed, Leg Warm, Leg Fresh, string Binding,
        Dictionary<string, DiskSample> Disk, long Milliseconds);
    internal sealed record Usage(int Count, long LogicalBytes, long? AllocatedBytes)
    {
        internal static Usage Of(IEnumerable<KeyValuePair<string, Image>> files) => new(files.Count(), files.Sum(file => file.Value.Bytes), null);
    }
    internal sealed record DiskSample(long FreeBytes, Usage BuildBin, Usage Intermediates, Usage Ephemeral, Usage Probe, Usage Evidence);
}
