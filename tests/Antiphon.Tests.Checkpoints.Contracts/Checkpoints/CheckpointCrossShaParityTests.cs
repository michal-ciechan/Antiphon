using System.Diagnostics;
using System.Text.Json;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// CARD-2378 CP-1 (V-1, V-2, R-1, R-2): does a warm build at B, in the one stable root that already holds A's output,
// earn the same verdict as an independent fresh build of B? A matching B binding stamp alone must never certify it.
// The decisive assertions are named after the guards in C2378Guard; SourceLanding Mutation binds PC-1..PC-10 to them.
// Portable: the same case runs on native Linux and Windows (CP-1, and the Windows Full checkpoints suite that discovers
// it). The witness is a test only: no Linux rc or CI companion runs it and it publishes no CI status; the CI gate is
// deferred to CARD-2380.
[Category("Integration")]
[Category("Slow")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class CheckpointCrossShaParityTests : CheckpointTestBase
{
    private static readonly string[] InvalidWitnessGuards =
    [
        C2378Guard.SourceBinding, C2378Guard.IndependentOracle, C2378Guard.CaseRoster,
        C2378Guard.LoadedAssemblyOrigin, C2378Guard.OutputOwnership,
    ];

    [Test]
    [Timeout(240_000)]
    public async Task C2378_Warm_candidate_agrees_with_the_fresh_oracle(CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(OperatingSystem.IsWindows() ? 180 : 120));
        var fixture = new CheckpointCrossShaParityFixture(TempDir());
        var record = fixture.Record;
        record["protocol"] = "c2378-parity/1";
        record["attempt"] = Guid.NewGuid().ToString("N");
        record["test"] = nameof(CheckpointCrossShaParityTests) + "." + nameof(C2378_Warm_candidate_agrees_with_the_fresh_oracle);
        record["os"] = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : "other";
        record["runtime"] = System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier;
        record["completed"] = false;
        try
        {
            await Task.Run(() => Witness(fixture, deadline.Token), deadline.Token);
            record["completed"] = true;
        }
        finally
        {
            record["elapsedMs"] = watch.ElapsedMilliseconds;
            record["children"] = fixture.Children;
            record["phases"] = fixture.Phases;
            record["disk"] = fixture.Disk;
            // Exactly one structured record per witness execution, joined to this TRX case by attempt id.
            Console.WriteLine("C2378_PARITY " + JsonSerializer.Serialize(record));
        }
    }

    private static void Witness(CheckpointCrossShaParityFixture fixture, CancellationToken token)
    {
        var record = fixture.Record;
        fixture.CreateRepository();
        record["fixture"] = new Dictionary<string, object?>
        {
            ["commitA"] = fixture.ObservedCommitA, ["treeA"] = fixture.ObservedTreeA,
            ["commitB"] = fixture.ObservedCommitB, ["treeB"] = fixture.ObservedTreeB,
            ["entryKey"] = fixture.EntryKey, ["recipeKey"] = fixture.RecipeKey,
        };
        new[] { fixture.ObservedCommitA, fixture.ObservedTreeA, fixture.ObservedCommitB, fixture.ObservedTreeB }.ShouldBe(
            new[] { CheckpointCrossShaParityFixture.CommitA, CheckpointCrossShaParityFixture.TreeA,
             CheckpointCrossShaParityFixture.CommitB, CheckpointCrossShaParityFixture.TreeB },
            "fixture-ids: the committed fixture literals no longer produce the pinned object IDs");
        fixture.IgnoresCandidateRoot().ShouldBeTrue("fixture-ignore: Git must report the stable root under its ignored bin/ candidate");
        fixture.ResolveSdk(token);
        record["sdk"] = fixture.SdkVersion;
        record["dotnet"] = fixture.Dotnet;
        fixture.PlantSentinels();
        fixture.MeasureDisk("before-seed");

        // Seed: A, cold, in the reserved stable root.
        var seedIdentity = CheckpointCrossShaParityFixture.ReserveRoot(fixture.CandidateRoot);
        var seedA = Leg(fixture, "seed-A", CheckpointCrossShaParityFixture.CommitA, "seed", fixture.CandidateRoot, seedIdentity,
            emptyBefore: true, seedObserved: false, token);
        fixture.MeasureDisk("after-A");
        // A's own captures, retained, and verified against pinned commit A before its output seeds the warm root.
        record["seedSource"] = Captures(seedA);
        var seedSource = ParityComparator.SeedSource(seedA, CheckpointCrossShaParityFixture.CommitA);
        seedSource.ShouldBeEmpty("seed-source: A's build and probe captures must name pinned commit A, clean and stable: "
            + string.Join("; ", seedSource));

        // Same physical checkout moves to B. The warm root must still hold A's graph before B builds into it.
        fixture.CheckoutB();
        var runtime = CheckpointCrossShaParityFixture.RuntimeDirectoryOf(fixture.CandidateRoot);
        var continuity = new Dictionary<string, bool>
        {
            ["identity"] = CheckpointCrossShaParityFixture.RootIdentity(fixture.CandidateRoot) == seedIdentity,
            ["seed-lib"] = CheckpointCrossShaParityFixture.RuntimeInventory(runtime).FirstOrDefault(f => f.Path == ParityComparator.LibFile)?.Sha256
                == seedA.Digest(ParityComparator.LibFile),
            ["seed-legacy"] = File.Exists(Path.Combine(runtime, ParityComparator.LegacyFile)),
            ["app-assets"] = File.Exists(Path.Combine(fixture.CandidateRoot, "obj", "Parity.App", "project.assets.json")),
            ["lib-assets"] = File.Exists(Path.Combine(fixture.CandidateRoot, "obj", "Parity.Lib", "project.assets.json")),
        };
        record["continuity"] = continuity;
        continuity.Where(p => !p.Value).Select(p => p.Key).ShouldBeEmpty("candidate-continuity: the warm root lost A's graph before B");
        fixture.MeasureDisk("before-warm-B");
        var warmB = Leg(fixture, "warm-B", CheckpointCrossShaParityFixture.CommitB, "continuation", fixture.CandidateRoot, seedIdentity,
            emptyBefore: false, seedObserved: true, token);
        fixture.MeasureDisk("after-warm-B");

        // Independent reference: B, fresh, in a never-used isolated root.
        var oracleParent = Path.GetDirectoryName(fixture.OracleRoot)!;
        var oracleUnused = !Directory.Exists(oracleParent);
        var oracleIdentity = CheckpointCrossShaParityFixture.ReserveRoot(fixture.OracleRoot);
        var freshB = Leg(fixture, "fresh-B", CheckpointCrossShaParityFixture.CommitB, "fresh", fixture.OracleRoot, oracleIdentity,
            emptyBefore: oracleUnused, seedObserved: false, token);
        fixture.MeasureDisk("after-fresh-B");
        record["legs"] = new[] { seedA, warmB, freshB }.Select(Describe).ToArray();

        // Reachable controls and custody, observed directly from the real legs.
        new[] { seedA.BuildExit, warmB.BuildExit, freshB.BuildExit }.ShouldBe(new[] { 0, 0, 0 }, "build-exit");
        fixture.ChangedSentinels().ShouldBeEmpty("native-sentinels: a build or host wrote a project-local bin/obj or the neighbour");
        foreach (var native in new[] { "App/bin", "App/obj", "Lib/bin", "Lib/obj", "bin/c2378-neighbor" })
            Directory.EnumerateFileSystemEntries(Path.Combine(fixture.Repo, native.Replace('/', Path.DirectorySeparatorChar)))
                .Select(p => Path.GetFileName(p)!).ToArray().ShouldBe(new[] { "c2378-sentinel.txt" }, "unowned-writes: " + native);
        Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(fixture.CandidateRoot)!).Select(p => Path.GetFileName(p)!).ToArray()
            .ShouldBe(new[] { fixture.RecipeKey }, "single-recipe-root: no SHA-keyed sibling of the stable root");

        // Matching B binding metadata: the build record's source fields and properties for B, as a --no-build row compares
        // them (2026-12-21: the record's assembly stats are left out; this witness builds in its own roots, not bin/).
        var properties = fixture.BuildProperties(fixture.CandidateRoot);
        var expectedB = CheckpointBuildBinding.Expected(fixture.Repo, CheckpointCrossShaParityFixture.EntryProject, properties, warmB.BuildStart);
        var recordedB = CheckpointBuildBinding.Expected(fixture.Repo, CheckpointCrossShaParityFixture.EntryProject, properties, warmB.BuildEnd);
        var verdict = expectedB.Commit == recordedB.Commit && expectedB.Fingerprint == recordedB.Fingerprint
            && expectedB.SourceState == recordedB.SourceState && expectedB.Properties.SequenceEqual(recordedB.Properties)
            ? "verified" : "mismatch";
        record["binding"] = verdict;
        verdict.ShouldBe("verified", "binding-check: the B stamp must match for the stale control to mean anything");

        // R-1 / V-1: exact B binding metadata paired with A's actual runtime result and bytes.
        var aAsB = seedA with
        {
            Role = "A-as-B", ExpectedCommit = warmB.ExpectedCommit, Lineage = "continuation", SeedObservedBeforeBuild = true,
            BuildStart = warmB.BuildStart, BuildEnd = warmB.BuildEnd, ProbeStart = warmB.ProbeStart, ProbeEnd = warmB.ProbeEnd,
        };
        var stale = ParityComparator.Evaluate(seedA, aAsB, freshB, verdict);
        record["staleControl"] = stale.Describe();
        // The rejection itself is decided here; its exact guard list is checked after the isolated controls, so a
        // single disabled guard (PC-4, PC-5, PC-6) is reported by its own isolated assertion, not by this aggregate.
        stale.Guards.ShouldNotBeEmpty("stale-binding: a verified B stamp over A's executed result and bytes must be rejected: " + stale.Describe());
        stale.Status.ShouldBe(C2378Status.Held, "parity-status: a rejected comparison must hold adoption: " + stale.Describe());

        // G-9 calibration: A and fresh B are different executables at all.
        var calibration = ParityComparator.Calibrate(seedA, freshB);
        calibration.ShouldBeEmpty("calibration: " + string.Join("; ", calibration));
        var aLibAsB = seedA with { Runtime = Replace(seedA.Runtime, ParityComparator.LibFile, freshB.Digest(ParityComparator.LibFile)!) };
        ParityComparator.Calibrate(aLibAsB, freshB).Select(m => m.Guard).Distinct().ToArray().ShouldBe(new[] { C2378Guard.DistinctFixtureBytes },
            "distinct-fixture-bytes: equal Lib digests must fail calibration");

        // Known-good comparator control: the reference against itself (facts only), then a valid independent pair.
        ParityComparator.CompareArtifacts(freshB, freshB).Status.ShouldBe(C2378Status.Equal, "known-good: reference facts against themselves");
        var warmCase = warmB.Cases.Single();
        var knownGood = warmB with
        {
            Cases = [.. freshB.Cases.Select(c => c with { AppPath = warmCase.AppPath, LibPath = warmCase.LibPath })],
            ProbeExit = freshB.ProbeExit, MalformedCaseLines = [], Runtime = freshB.Runtime,
        };
        var good = ParityComparator.Evaluate(seedA, knownGood, freshB, verdict);
        good.Mismatches.ShouldBeEmpty("known-good: a valid independent B pair must be accepted: " + good.Describe());
        good.Status.ShouldBe(C2378Status.Equal, "known-good");

        // R-2: isolated one-field controls, each from the valid pair, each rejected by exactly its own guard.
        var good0 = knownGood.Cases.Single();
        // Seed A: a dirty, unknown or changed capture of A's own build or probe refuses before A seeds anything.
        var seedVariants = new (string Name, ParityLeg Leg)[]
        {
            ("dirty", seedA with { BuildEnd = seedA.BuildEnd with { DirtyFiles = 1 } }),
            ("unknown", seedA with { ProbeStart = SourceObservation.Unknown("c2378-control") }),
            ("changed", seedA with { ProbeEnd = seedA.ProbeEnd with { Commit = CheckpointCrossShaParityFixture.CommitB, Fingerprint = freshB.ProbeEnd.Fingerprint } }),
        };
        foreach (var (name, variant) in seedVariants)
        {
            ParityComparator.SeedSource(variant, CheckpointCrossShaParityFixture.CommitA).Select(m => m.Guard).Distinct().ToArray()
                .ShouldBe(new[] { C2378Guard.SourceBinding }, "seed-source: a " + name + " A capture must refuse the seed");
            Control(C2378Guard.SourceBinding, knownGood, seed: variant);
            ParityComparator.Calibrate(variant, freshB).Select(m => m.Guard).Distinct().ToArray().ShouldBe(new[] { C2378Guard.DistinctFixtureBytes },
                "calibration-source: a " + name + " A capture must fail calibration, not only its declared commit");
        }
        Control(C2378Guard.SourceBinding, knownGood with
        {
            BuildStart = seedA.BuildStart, BuildEnd = seedA.BuildEnd, ProbeStart = seedA.ProbeStart, ProbeEnd = seedA.ProbeEnd,
        });
        Control(C2378Guard.SourceBinding, knownGood with { BuildEnd = knownGood.BuildEnd with { Fingerprint = new string('0', 64) } });
        Control(C2378Guard.IndependentOracle, knownGood, freshB with { RootIdentity = knownGood.RootIdentity });
        Control(C2378Guard.CaseRoster, knownGood with { Cases = [good0, good0] });
        Control(C2378Guard.CaseOutcome, knownGood with { Cases = [good0 with { Outcome = "failed", Value = 1 }], ProbeExit = 23 });
        Control(C2378Guard.RuntimeBytes, knownGood with
        {
            Runtime = Replace(knownGood.Runtime, ParityComparator.LibFile, seedA.Digest(ParityComparator.LibFile)!),
        });
        Control(C2378Guard.RuntimePaths, knownGood with
        {
            Runtime = [.. knownGood.Runtime, seedA.Runtime.Single(f => f.Path == ParityComparator.LegacyFile)],
        });
        var owned = knownGood.PostHost.Keys.Order(StringComparer.Ordinal).First(k => k.EndsWith(ParityComparator.LibFile, StringComparison.Ordinal));
        Control(C2378Guard.OutputOwnership, knownGood with
        {
            PostHost = knownGood.PostHost.ToDictionary(p => p.Key, p => p.Key == owned ? new string('f', 64) : p.Value, StringComparer.Ordinal),
        });
        Control(C2378Guard.LoadedAssemblyOrigin, knownGood with { Cases = [good0 with { LibPath = freshB.Cases.Single().LibPath }] });

        // Lineage is observed after the build and probe, never taken from the caller: a "build" that recreates the warm
        // root at the same path (B's output, no seed marker) must hold, even though the caller reserved that root.
        var recreatedRoot = Path.Combine(fixture.Scratch, "c2378-recreated", "root");
        var recreatedIdentity = CheckpointCrossShaParityFixture.ReserveRoot(recreatedRoot);
        var recreated = Leg(fixture, "recreated-B", CheckpointCrossShaParityFixture.CommitB, "continuation", recreatedRoot, recreatedIdentity,
            emptyBefore: false, seedObserved: true, token, build: root =>
            {
                Directory.Move(root, root + "-displaced");
                CopyTree(fixture.CandidateRoot, root, skip: ".c2378-root-id");
                return new CheckpointFixtureProcess.Output(0, "", "");
            });
        var lost = ParityComparator.Evaluate(seedA with { RootPath = recreatedRoot, RootIdentity = recreatedIdentity }, recreated, freshB, verdict);
        record["recreatedRootControl"] = lost.Describe();
        lost.Guards.ShouldContain(C2378Guard.IndependentOracle,
            "root-identity: a warm root recreated by its build must not pass as the seed's root: " + lost.Describe());
        lost.Status.ShouldBe(C2378Status.Held, "root-identity: " + lost.Describe());

        if (!OperatingSystem.IsWindows())
        {
            // On Linux "obj/Parity.App/x" and "obj/Parity.App\x" are distinct paths: moving a file between them with
            // unchanged bytes is a real ownership change and must stay visible in both inventories.
            var moveRoot = Path.Combine(fixture.Scratch, "c2378-separator");
            var nested = Path.Combine(moveRoot, "obj", "Parity.App", "c2378-moved.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(nested)!);
            File.WriteAllText(nested, "c2378 unchanged bytes\n");
            var beforeMove = CheckpointCrossShaParityFixture.Snapshot(moveRoot);
            var runtimeBefore = string.Join("|", CheckpointCrossShaParityFixture.RuntimeInventory(moveRoot).Select(f => f.Path));
            File.Move(nested, Path.Combine(moveRoot, "obj", "Parity.App\\c2378-moved.txt"));
            var afterMove = CheckpointCrossShaParityFixture.Snapshot(moveRoot);
            var runtimeAfter = string.Join("|", CheckpointCrossShaParityFixture.RuntimeInventory(moveRoot).Select(f => f.Path));
            var moved = knownGood with
            {
                AsBuilt = knownGood.AsBuilt.Concat(beforeMove).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
                PostHost = knownGood.PostHost.Concat(afterMove).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
            };
            var separator = ParityComparator.Evaluate(seedA, moved, freshB, verdict);
            separator.Status.ShouldBe(C2378Status.Held, "inventory-separator: a same-bytes move across a literal backslash must hold: " + separator.Describe());
            Control(C2378Guard.OutputOwnership, moved);
            runtimeAfter.ShouldNotBe(runtimeBefore, "inventory-separator: a literal backslash must survive the runtime inventory");
        }

        // R-1 aggregate, after every isolated control has reached its own assertion.
        stale.Guards.ToArray().ShouldBe(new[] { C2378Guard.CaseOutcome, C2378Guard.RuntimeBytes, C2378Guard.RuntimePaths },
            "stale-binding-guards: the stale pair must be rejected by exactly the result and byte guards: " + stale.Describe());

        // Restore audit: both projects' warm and fresh inputs are required before anything is credited; owned
        // root prefixes are the only normalisation, so a config file or project-reference difference survives.
        var audit = fixture.RestoreAudit();
        record["restoreAudit"] = audit;
        audit.Missing.ShouldBeEmpty("restore-audit-inputs: every project.assets.json input must exist");
        audit.Complete.ShouldBeTrue("restore-audit-inputs");
        fixture.RestoreAudit(fixture.CandidateRoot, Path.Combine(fixture.Scratch, "c2378-absent-oracle")).Complete
            .ShouldBeFalse("restore-audit-inputs: a missing oracle input must leave the audit incomplete");
        var freshApp = File.ReadAllText(CheckpointCrossShaParityFixture.AssetsPath(fixture.OracleRoot, "Parity.App"));
        fixture.CompareAssets(MoveRoot(freshApp, fixture.OracleRoot, fixture.CandidateRoot), fixture.CandidateRoot, freshApp, fixture.OracleRoot)
            .ShouldBe("equal", "restore-audit-prefix: the same graph under the other owned root must normalise equal");
        fixture.CompareAssets(EditAssets(freshApp, n => n["project"]!["restore"]!["configFilePaths"]!.AsArray()
                .Add(Path.Combine(fixture.Repo, "Other", "NuGet.Config"))), fixture.OracleRoot, freshApp, fixture.OracleRoot)
            .ShouldStartWith("differs", Case.Sensitive, "restore-audit-config: a different config file must not normalise away");
        fixture.CompareAssets(EditAssets(freshApp, n =>
            {
                foreach (var (_, framework) in n["project"]!["restore"]!["frameworks"]!.AsObject())
                    framework!["projectReferences"] = new System.Text.Json.Nodes.JsonObject();
            }), fixture.OracleRoot, freshApp, fixture.OracleRoot)
            .ShouldStartWith("differs", Case.Sensitive, "restore-audit-references: a dropped project reference must not normalise away");
        fixture.CompareAssets(EditAssets(freshApp, n => n["c2378Presence"] = null), fixture.OracleRoot, freshApp, fixture.OracleRoot)
            .ShouldBe("differs: c2378Presence", "restore-audit-presence: an explicit JSON null must not compare equal to an absent property");
        if (!OperatingSystem.IsWindows())
        {
            // On Linux a backslash is a filename character: root + "\x" names a sibling of the root, not a path under it.
            string Sibling(string text, string root) => EditAssets(text, n => n["project"]!["restore"]!["configFilePaths"]!.AsArray()
                .Add(root + "\\c2378-sibling"));
            fixture.CompareAssets(Sibling(MoveRoot(freshApp, fixture.OracleRoot, fixture.CandidateRoot), fixture.CandidateRoot),
                    fixture.CandidateRoot, Sibling(freshApp, fixture.OracleRoot), fixture.OracleRoot)
                .ShouldStartWith("differs", Case.Sensitive, "restore-audit-separator: a backslash-named sibling must not collapse into the owned root");
        }

        // V-2: the real warm pair, through the same verdict. Invalid observations fail the witness; a real
        // byte or result difference is reported as held with its diff.
        var real = ParityComparator.Evaluate(seedA, warmB, freshB, verdict);
        record["parity"] = real.Status;
        record["mismatches"] = real.Mismatches.Select(m => m.ToString()).ToArray();
        real.Guards.Intersect(InvalidWitnessGuards).ShouldBeEmpty("witness-validity: " + real.Describe());
        real.Status.ShouldBeOneOf(new[] { C2378Status.Equal, C2378Status.Held }, "parity-status");
        Console.WriteLine("C2378 real warm pair: " + real.Describe());

        void Control(string guard, ParityLeg candidate, ParityLeg? reference = null, ParityLeg? seed = null)
        {
            var comparison = ParityComparator.Evaluate(seed ?? seedA, candidate, reference ?? freshB, verdict);
            comparison.Guards.ToArray().ShouldBe(new[] { guard }, guard + ": the isolated control must be rejected by exactly this guard: " + comparison.Describe());
        }
    }

    private static ParityLeg Leg(CheckpointCrossShaParityFixture fixture, string role, string commit, string lineage, string root,
        string identity, bool emptyBefore, bool seedObserved, CancellationToken token,
        Func<string, CheckpointFixtureProcess.Output>? build = null)
    {
        var buildStart = fixture.CaptureSource();
        var built = build is null ? fixture.Build("build-" + role, root, token) : build(root);
        var buildEnd = fixture.CaptureSource();
        if (built.Exit != 0)
            Console.WriteLine("C2378 build " + role + " exit " + built.Exit + "\n" + built.Stdout + built.Stderr);
        var identityAfterBuild = CheckpointCrossShaParityFixture.RootIdentity(root);
        var runtimeDirectory = CheckpointCrossShaParityFixture.RuntimeDirectoryOf(root);
        var asBuilt = CheckpointCrossShaParityFixture.Snapshot(root);
        var runtime = CheckpointCrossShaParityFixture.RuntimeInventory(runtimeDirectory);
        var probeStart = fixture.CaptureSource();
        var (probe, cases, malformed) = fixture.Probe("probe-" + role, root, token);
        var probeEnd = fixture.CaptureSource();
        var postHost = CheckpointCrossShaParityFixture.Snapshot(root);
        var identityAfterProbe = CheckpointCrossShaParityFixture.RootIdentity(root);
        // The recorded identity is observed, never the caller's: a root that lost or replaced its reserved marker during
        // the build or the probe is recorded as lost, which the lineage guard rejects.
        var observed = identityAfterBuild == identity && identityAfterProbe == identity
            ? identity
            : CheckpointCrossShaParityFixture.LostIdentity(role, identityAfterBuild, identityAfterProbe);
        return new ParityLeg
        {
            Role = role, ExpectedCommit = commit, Lineage = lineage, RootPath = root, RootIdentity = observed,
            RootEmptyBeforeBuild = emptyBefore, SeedObservedBeforeBuild = seedObserved,
            BuildStart = buildStart, BuildEnd = buildEnd, ProbeStart = probeStart, ProbeEnd = probeEnd,
            BuildExit = built.Exit, ProbeExit = probe.Exit, RuntimeDirectory = runtimeDirectory,
            Cases = cases, MalformedCaseLines = malformed, Runtime = runtime, AsBuilt = asBuilt, PostHost = postHost,
        };
    }

    // The recreated-root control's stand-in for output written into a new directory: copies only, never deletes.
    private static void CopyTree(string from, string to, string skip)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(from, file);
            if (relative == skip) continue;
            var target = Path.Combine(to, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    private static Dictionary<string, SourceObservation> Captures(ParityLeg leg) => new(StringComparer.Ordinal)
    {
        ["buildStart"] = leg.BuildStart, ["buildEnd"] = leg.BuildEnd, ["probeStart"] = leg.ProbeStart, ["probeEnd"] = leg.ProbeEnd,
    };

    private static string EditAssets(string text, Action<System.Text.Json.Nodes.JsonNode> edit)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(text)!;
        edit(node);
        return node.ToJsonString();
    }

    // Re-roots every string and property name that starts with one owned root under another (JSON-level, so
    // Windows separators need no escaping).
    private static string MoveRoot(string text, string from, string to)
    {
        System.Text.Json.Nodes.JsonNode? Walk(System.Text.Json.Nodes.JsonNode? node) => node switch
        {
            System.Text.Json.Nodes.JsonObject o => new System.Text.Json.Nodes.JsonObject(o.Select(p =>
                KeyValuePair.Create(Move(p.Key), Walk(p.Value)))),
            System.Text.Json.Nodes.JsonArray a => new System.Text.Json.Nodes.JsonArray(a.Select(Walk).ToArray()),
            System.Text.Json.Nodes.JsonValue v when v.TryGetValue<string>(out var s) => System.Text.Json.Nodes.JsonValue.Create(Move(s)),
            _ => node?.DeepClone(),
        };
        string Move(string s) => s.StartsWith(from, StringComparison.Ordinal) ? to + s[from.Length..] : s;
        return Walk(System.Text.Json.Nodes.JsonNode.Parse(text))!.ToJsonString();
    }

    private static IReadOnlyList<ParityFile> Replace(IReadOnlyList<ParityFile> files, string path, string digest) =>
        [.. files.Select(f => f.Path == path ? f with { Sha256 = digest } : f)];

    private static Dictionary<string, object?> Describe(ParityLeg leg) => new()
    {
        ["role"] = leg.Role, ["commit"] = leg.BuildStart.Commit, ["fingerprint"] = leg.BuildStart.Fingerprint,
        ["fingerprintEnd"] = leg.ProbeEnd.Fingerprint, ["buildExit"] = leg.BuildExit, ["probeExit"] = leg.ProbeExit,
        ["root"] = leg.RootPath, ["cases"] = leg.Cases, ["malformed"] = leg.MalformedCaseLines,
        ["runtime"] = leg.Runtime.ToDictionary(f => f.Path, f => f.Sha256),
        ["rootFiles"] = leg.AsBuilt.Count,
    };
}
