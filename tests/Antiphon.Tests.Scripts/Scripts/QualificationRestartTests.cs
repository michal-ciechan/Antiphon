using System.Collections;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Antiphon.Nightly;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// Task 6ea4dc38: scripts/antiphon qualification-plan-restart, the restart planner of a continuous rc run. When master moves
/// past a live run's pin, the run stops after its chunk and a recut runs only the failed chunks (first), the unrun chunks and
/// the passed chunks the old..new range impacts; a passed chunk the range does not impact is skipped and carried (with the
/// SHA it passed at) into the next restart. A new SHA that does not descend from the old one refuses. The Impact executor
/// reads the restart selection through RcImpactSelection: it runs every chunk of a selected suite except the skipped ones,
/// matched by class so a re-planned chunk id cannot skip work. Each world is a small git repository (A, B, D on master; C
/// branched from A) and hand-built stopped runs (a plan file, owner.json and one TRX per chunk that ran). The exporter uses the
/// process-wide history link cache, so the class shares the stopped-seed tests' parallel key.
/// </summary>
[Category("Integration")]
[NotInParallel("nightly-history-statics")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class QualificationRestartTests
{
    private const string ReaderClass = "Fixture.ReaderTests";
    private const string VerdictPath = ".watch-qual-verdicts/9b71223166e443f29ab85bfd8e54b7b0";
    private const string ReaderUnrun = "COUNTS failed=0 unrun=1 impacted-passed=0 skipped-passed=0 carried=0";
    private const string ReaderSkipped = "COUNTS failed=0 unrun=0 impacted-passed=0 skipped-passed=1 carried=0";
    private static readonly DateTime FirstAttempt = new DateTime(2026, 12, 6, 0, 41, 39, DateTimeKind.Utc).AddMilliseconds(472);

    [Test]
    public void C2301_Later_nested_failure_overrides_stale_root_pass()
    {
        using var world = new World(useFakeGit: true);
        var run = world.ReaderRun("mixed", world.A);
        World.ReaderTrx(run, FirstAttempt, "Passed");
        World.ReaderTrx(Path.Combine(run, VerdictPath), FirstAttempt.AddMinutes(5), "Failed");
        var impact = world.Impacted();

        var direct = world.Plan(run, world.A, world.B, impact);
        direct.Code.ShouldBe(0, direct.Err);
        var replay = world.Plan(direct.SeedPath, world.A, world.B, impact, fromSeed: true);
        replay.Code.ShouldBe(0, replay.Err);

        foreach (var result in new[] { direct, replay })
            AssertReaderReruns(result, "failed", "COUNTS failed=1 unrun=0 impacted-passed=0 skipped-passed=0 carried=0");
        var failure = direct.SeedPayload()["failedTests"]!.AsArray().Single()!;
        (Field(failure, "suite"), Id(failure), Field(failure, "method"), Field(failure, "outcome"))
            .ShouldBe(("antiphon", "g-one", "Read", "Failed"));
    }

    [Test]
    public void C2301_Foreign_execution_cannot_earn_current_pin_credit()
    {
        using var world = new World(useFakeGit: true);
        var impact = world.Impacted();
        var negative = new List<(string Variant, PlanResult Result)>();
        foreach (var variant in new[] { "matching", "matching-timing", "replaced-timing", "missing-terminal-result", "foreign-sha",
                     "wrong-run", "wrong-attempt", "wrong-suite", "wrong-chunk", "digest-mismatch", "stale-publication",
                     "missing-projection", "changed-proof", "metadata-digest-mismatch" })
        {
            var run = world.ReaderRun(variant, world.B);
            var trx = World.ReaderTrx(run, FirstAttempt, "Passed");
            if (variant == "foreign-sha")
            {
                var foreign = world.ReaderRun("separately-pinned", world.A);
                File.Copy(World.ReaderTrx(foreign, FirstAttempt, "Passed"), trx, overwrite: true);
            }

            // Publish at the current timing path so the foreign SHA arm isolates the journal's source field.
            var timing = World.BindTimingRoot(run, world.B);
            string? timingDigest = null;
            if (variant is "matching-timing" or "replaced-timing")
            {
                World.WriteTiming(run, timing, trx, "complete", "", FirstAttempt.AddMinutes(1));
                timingDigest = RcChunkReceipt.FileDigest(Path.Combine(run, "antiphon-g-one.timing.json"));
            }
            if (variant != "missing-projection")
                World.Publish(run, timing, variant is "foreign-sha" or "metadata-digest-mismatch" ? world.A : world.B, variant == "wrong-attempt" ? "3" : "2",
                    [(variant == "wrong-chunk" ? "g-other" : "g-one", trx)],
                    runId: variant == "wrong-run" ? "other-run" : null,
                    suite: variant == "wrong-suite" ? "messaging" : "antiphon",
                    result: variant == "missing-terminal-result" ? null : "PASS", timingDigest: timingDigest);
            if (variant == "replaced-timing") World.WriteTiming(run, timing, trx, "complete", "", FirstAttempt.AddMinutes(3));
            if (variant == "digest-mismatch") File.AppendAllText(trx, " ");
            var projection = Path.Combine(timing, "groups-executed.json");
            if (variant == "stale-publication") File.AppendAllText(projection, " ");
            if (variant == "metadata-digest-mismatch")
            {
                var journal = TestPhaseJournal.JournalRoot(timing);
                var pointer = JsonNode.Parse(File.ReadAllText(Path.Combine(journal, "current.json")))!;
                var metadataPath = Path.Combine(journal, Field(pointer, "generation"), "metadata.json");
                var metadata = JsonNode.Parse(File.ReadAllText(metadataPath))!;
                Field(metadata, "source").ShouldBe(world.A);
                metadata["source"] = world.B;
                File.WriteAllText(metadataPath, metadata.ToJsonString());
                RcChunkReceipt.FileDigest(metadataPath).ShouldNotBe(Field(pointer, "metadataDigest"));
            }
            if (variant == "changed-proof")
                StoppedSeedFiles.ReadBarrier = path =>
                {
                    // The projection was read before the candidate. Only the final proof recheck sees this drift.
                    if (path == trx) File.AppendAllText(projection, " ");
                };

            PlanResult result;
            try { result = world.Plan(run, world.B, world.D, impact); }
            finally { StoppedSeedFiles.ReadBarrier = null; }
            if (variant == "changed-proof")
            {
                AssertInventoryRefusal(result);
                World.AgeEvidence(run, timing);
                result = world.Plan(run, world.B, world.D, impact);
            }
            if (variant is "matching" or "matching-timing") AssertReaderSkipped(result, world.B, world.D);
            else negative.Add((variant, result));
        }

        AssertReaderUnrun(negative);
    }

    [Test]
    public void C2301_Ambiguous_or_missing_terminal_evidence_runs_despite_prior_carry()
    {
        using var world = new World(useFakeGit: true);
        var impact = world.Impacted();
        var prior = world.ReaderRun("prior", world.A);
        var priorTrx = World.ReaderTrx(prior, FirstAttempt.AddMinutes(-10), "Passed");
        World.Publish(prior, World.BindTimingRoot(prior, world.A), world.A, "2", [("g-one", priorTrx)]);
        var priorPlan = world.Plan(prior, world.A, world.B, impact);
        AssertReaderSkipped(priorPlan, world.A, world.B);
        var carry = Path.Combine(priorPlan.Directory, QualificationRestart.CarryFile);

        var negative = new List<(string Variant, PlanResult Result)>();
        foreach (var variant in new[] { "tied-times", "overlap", "invalid-time", "invalid-finish", "no-offset", "unexpected-path",
                     "missing-expected-path", "later-launch", "open-trx", "changed-trx", "bound-no-offset", "path-only-mismatch",
                     "reversed-time", "nonzero-offset", "bound-overlap", "legacy-finish-only-failure" })
        {
            var run = world.ReaderRun(variant, world.B);
            var trx = variant switch
            {
                "bound-no-offset" => World.ReaderTrx(run, FirstAttempt, "Passed", startText: "2026-12-06T00:41:39.472", finishText: "2026-12-06T00:42:39.472"),
                "reversed-time" => World.ReaderTrx(run, FirstAttempt, "Passed", finishText: "2026-12-06T00:40:39.472Z"),
                "nonzero-offset" => World.ReaderTrx(run, FirstAttempt, "Passed", startText: "2026-12-06T02:41:39.472+02:00", finishText: "2026-12-05T19:42:39.472-05:00"),
                "legacy-finish-only-failure" => World.ReaderTrx(run, FirstAttempt, "Failed"),
                _ => World.ReaderTrx(run, FirstAttempt, "Passed"),
            };
            if (variant == "legacy-finish-only-failure")
            {
                var report = XDocument.Load(trx);
                report.Root!.Element(report.Root.Name.Namespace + "Times")!.Attribute("start")!.Remove();
                report.Save(trx);
            }
            var timing = World.BindTimingRoot(run, world.B);
            if (variant is "missing-expected-path" or "path-only-mismatch" or "bound-overlap")
            {
                var nested = World.ReaderTrx(Path.Combine(run, VerdictPath),
                    variant == "bound-overlap" ? FirstAttempt.AddSeconds(30) : FirstAttempt.AddMinutes(5), "Passed");
                World.Publish(run, timing, world.B, "2", [("g-one", nested)]);
                if (variant == "path-only-mismatch")
                {
                    File.Copy(nested, trx, overwrite: true);
                    RcChunkReceipt.FileDigest(trx).ShouldBe(RcChunkReceipt.FileDigest(nested));
                }
                if (variant != "bound-overlap") File.Delete(nested);
            }
            else World.Publish(run, timing, world.B, "2", [("g-one", trx)]);

            switch (variant)
            {
                case "tied-times":
                    World.ReaderTrx(Path.Combine(run, VerdictPath), FirstAttempt, "Passed");
                    break;
                case "overlap":
                    World.ReaderTrx(Path.Combine(run, VerdictPath), FirstAttempt.AddSeconds(30), "Passed");
                    break;
                case "invalid-time":
                    World.ReaderTrx(Path.Combine(run, VerdictPath), FirstAttempt.AddMinutes(5), "Passed", startText: "invalid-start");
                    break;
                case "invalid-finish":
                    World.ReaderTrx(Path.Combine(run, VerdictPath), FirstAttempt.AddMinutes(5), "Passed", finishText: "invalid-finish");
                    break;
                case "no-offset":
                    World.ReaderTrx(Path.Combine(run, VerdictPath), FirstAttempt.AddMinutes(5), "Passed", startText: "2026-12-06T00:46:39.472");
                    break;
                case "unexpected-path":
                    World.ReaderTrx(Path.Combine(run, "unexpected"), FirstAttempt.AddMinutes(5), "Passed");
                    break;
                case "later-launch":
                    File.WriteAllText(Path.Combine(run, "antiphon-g-one.timing.json"), new JsonObject
                    {
                        ["suite"] = "antiphon", ["chunk"] = "g-one", ["runId"] = variant, ["attempt"] = "2",
                        ["startedAt"] = FirstAttempt.AddMinutes(5).ToString("O", CultureInfo.InvariantCulture), ["lastPhase"] = "run",
                    }.ToJsonString());
                    break;
                case "open-trx":
                    var open = World.ReaderTrx(Path.Combine(run, VerdictPath), FirstAttempt.AddMinutes(5), "Passed");
                    File.WriteAllText(open, File.ReadAllText(open).Replace("</TestRun>", "", StringComparison.Ordinal));
                    break;
                case "changed-trx":
                    StoppedSeedFiles.ReadBarrier = path =>
                    {
                        if (path == trx) File.AppendAllText(trx, " ");
                    };
                    break;
            }

            try
            {
                var result = world.Plan(run, world.B, world.D, impact, carry);
                if (variant == "changed-trx")
                {
                    AssertInventoryRefusal(result);
                    StoppedSeedFiles.ReadBarrier = null;
                    World.AgeEvidence(run, timing);
                    result = world.Plan(run, world.B, world.D, impact, carry);
                }
                if (variant == "nonzero-offset") AssertReaderSkipped(result, world.B, world.D);
                else negative.Add((variant, result));
                if (variant == "legacy-finish-only-failure")
                {
                    result.Code.ShouldBe(0, result.Err);
                    var history = result.SeedPayload()["failedTests"]!.AsArray().Single();
                    (Field(history, "method"), Field(history, "outcome")).ShouldBe(("Read", "Failed"));
                    negative.Add((variant + "-replay", world.Plan(result.SeedPath, world.B, world.D, impact, carry, fromSeed: true)));
                }
            }
            finally { StoppedSeedFiles.ReadBarrier = null; }
        }

        if (OperatingSystem.IsLinux())
        {
            var linked = world.ReaderRun("linked-trx", world.B);
            var trx = World.ReaderTrx(Path.Combine(linked, VerdictPath), FirstAttempt, "Passed");
            World.Publish(linked, World.BindTimingRoot(linked, world.B), world.B, "2", [("g-one", trx)]);
            var target = Path.Combine(world.Root, "linked-target.trx");
            File.Move(trx, target);
            File.CreateSymbolicLink(trx, target);
            var result = world.Plan(linked, world.B, world.D, impact, carry);
            result.Code.ShouldBe(1);
            result.Err.ShouldContain("evidence-link");
            File.Exists(Path.Combine(result.Directory, QualificationRestart.SelectionFile)).ShouldBeFalse();
        }

        var terminal = world.ReaderRun("terminal", world.B);
        var terminalTrx = World.ReaderTrx(terminal, FirstAttempt, "Passed");
        World.Publish(terminal, World.BindTimingRoot(terminal, world.B), world.B, "2", [("g-one", terminalTrx)]);
        var source = world.Plan(terminal, world.B, world.D, impact);
        AssertReaderSkipped(source, world.B, world.D);
        foreach (var variant in new[] { "legacy-seed", "unknown-seed", "pre-terminal-seed" })
        {
            var envelope = JsonNode.Parse(File.ReadAllText(source.SeedPath))!;
            var payload = source.SeedPayload();
            var chunk = payload["chunks"]!.AsArray().Single()!.AsObject();
            chunk["completed"]!.GetValue<bool>().ShouldBeTrue();
            if (variant == "legacy-seed") chunk.Remove("restartEvidence");
            else if (variant == "unknown-seed") chunk["restartEvidence"] = "unknown";
            else payload.AsObject().Remove("restartCreditVersion").ShouldBeTrue();
            envelope["payload"] = payload.ToJsonString();
            envelope["contentHash"] = StoppedSeedFiles.ContentHash(NightlyJson.ParseText(envelope.ToJsonString(), 1024, true));
            var seed = Path.Combine(world.Root, variant + ".json");
            File.WriteAllText(seed, envelope.ToJsonString());
            negative.Add((variant, world.Plan(seed, world.B, world.D, impact, carry, fromSeed: true)));
        }

        AssertReaderUnrun(negative);
    }

    [Test]
    public void C2301_Pass_credit_requires_exact_passing_cases()
    {
        using var world = new World(useFakeGit: true);
        var impact = world.Impacted();
        var negative = new List<(string Variant, PlanResult Result)>();
        foreach (var (variant, id, outcome) in new[]
        {
            ("diagnostic-matching", "mtp-case", "Passed"),
            ("wrong-case-same-method", "other-case", "Passed"),
            ("skipped-case", "g-one", "NotExecuted"),
            ("diagnostic-digest-mismatch", "mtp-case", "Passed"),
            ("diagnostic-method-mismatch", "mtp-case", "Passed"),
            ("wrong-method-after-failure", "g-one", "Passed"),
        })
        {
            var run = world.ReaderRun(variant, world.A);
            string trx;
            if (variant == "wrong-method-after-failure")
            {
                World.ReaderTrx(run, FirstAttempt, "Failed");
                trx = World.ReaderTrx(Path.Combine(run, VerdictPath), FirstAttempt.AddMinutes(5), outcome, id, method: "Write");
            }
            else trx = World.ReaderTrx(run, FirstAttempt, outcome, id);
            World.Publish(run, World.BindTimingRoot(run, world.A), world.A, "2", [("g-one", trx)]);
            if (variant.StartsWith("diagnostic-", StringComparison.Ordinal)) World.PublishDiagnosticReceipt(run, trx, world.A, variant);
            var result = world.Plan(run, world.A, world.B, impact);
            if (variant == "diagnostic-matching") AssertReaderSkipped(result, world.A, world.B);
            else negative.Add((variant, result));
        }

        AssertReaderUnrun(negative);
    }

    [Test]
    public void C2301_Later_bound_pass_supersedes_an_earlier_failure()
    {
        using var world = new World(useFakeGit: true);
        var run = world.ReaderRun("fail-then-pass", world.A);
        var failed = World.ReaderTrx(run, FirstAttempt, "Failed");
        var timing = World.BindTimingRoot(run, world.A);
        World.Publish(run, timing, world.A, "1", [("g-one", failed)], result: "FAIL");
        var latest = World.ReaderTrx(Path.Combine(run, VerdictPath), FirstAttempt.AddMinutes(-5), "Passed");
        World.Publish(run, timing, world.A, "2", [("g-one", latest)]);

        var result = world.Plan(run, world.A, world.B, world.Impacted());
        AssertReaderSkipped(result, world.A, world.B);
        result.SeedPayload()["failedTests"]!.AsArray().ShouldBeEmpty();
    }

    [Test]
    public void C2301_Round2_Completed_but_hung_vetoes_both_case_identity_paths()
    {
        using var world = new World(useFakeGit: true);
        var impact = world.Impacted();
        var results = new List<(string Variant, PlanResult Result)>();
        foreach (var id in new[] { "g-one", "mtp-case" })
        foreach (var evidence in new[] { "all", "journal", "timing", "receipt" })
        {
            var run = world.ReaderRun("hung-" + id + "-" + evidence, world.A);
            var trx = World.ReaderTrx(run, FirstAttempt, "Passed", id);
            var timing = World.BindTimingRoot(run, world.A);
            World.Publish(run, timing, world.A, "2", [("g-one", trx)], result: evidence is "all" or "journal" ? "FAIL" : "PASS");
            if (evidence is "all" or "timing")
                World.WriteTiming(run, timing, trx, "timeout", "completed-but-hung", FirstAttempt.AddMinutes(2));
            if (id != "g-one" || evidence is "all" or "receipt")
                World.PublishDiagnosticReceipt(run, trx, world.A, "diagnostic-matching", result: evidence is "all" or "receipt" ? "FAIL" : "pass");
            results.Add((id + "/" + evidence, world.Plan(run, world.A, world.B, impact)));
        }

        AssertReaderUnrun(results);
    }

    [Test]
    public void C2301_Round2_Journal_tail_prevents_inheriting_an_older_pass()
    {
        using var world = new World(useFakeGit: true);
        var impact = world.Impacted();
        var prior = world.ReaderRun("prior-pass", world.A);
        var passingTrx = World.ReaderTrx(prior, FirstAttempt, "Passed");
        World.Publish(prior, World.BindTimingRoot(prior, world.A), world.A, "2", [("g-one", passingTrx)]);
        var priorPlan = world.Plan(prior, world.A, world.B, impact);
        AssertReaderSkipped(priorPlan, world.A, world.B);
        var carry = Path.Combine(priorPlan.Directory, QualificationRestart.CarryFile);

        var run = world.ReaderRun("journal-ahead", world.B);
        var timing = World.BindTimingRoot(run, world.B);
        World.Publish(run, timing, world.B, "2", [("g-other", Path.Combine(run, "antiphon-g-other.trx"))]);
        var projectionPaths = new[] { Path.Combine(timing, "groups-executed.json"), Path.Combine(timing, "groups-executed.state.json") };
        var previousProjection = projectionPaths.Select(File.ReadAllBytes).ToArray();
        var missingTrx = Path.Combine(run, "antiphon-g-one.trx");
        World.Publish(run, timing, world.B, "2", [("g-one", missingTrx)], result: "FAIL");
        for (var i = 0; i < projectionPaths.Length; i++) File.WriteAllBytes(projectionPaths[i], previousProjection[i]);
        File.Exists(missingTrx).ShouldBeFalse();

        var direct = world.Plan(run, world.B, world.D, impact, carry);
        direct.Code.ShouldBe(0, direct.Err);
        var replay = world.Plan(direct.SeedPath, world.B, world.D, impact, carry, fromSeed: true);
        foreach (var result in new[] { direct, replay })
        {
            result.Code.ShouldBe(0, result.Err);
            result.Restart("run").Where(row => Id(row) == "g-one").Select(row => Field(row, "why")).ShouldBe(["unrun"]);
            result.Restart("skip").ShouldNotContain(row => Id(row) == "g-one");
            result.Carry()["chunks"]!.AsArray().ShouldNotContain(row => Id(row) == "g-one");
        }
    }

    [Test]
    public void C2301_Round2_A_failed_retry_cannot_be_ordered_before_pass_by_its_clock()
    {
        using var world = new World(useFakeGit: true);
        var run = world.ReaderRun("skewed-retry", world.A);
        var pass = World.ReaderTrx(run, FirstAttempt, "Passed");
        World.Publish(run, World.BindTimingRoot(run, world.A), world.A, "2", [("g-one", pass)]);
        World.ReaderTrx(Path.Combine(run, VerdictPath), FirstAttempt.AddMinutes(-5), "Failed");

        var result = world.Plan(run, world.A, world.B, world.Impacted());
        AssertReaderScheduled(result);
    }

    [Test]
    public void C2301_Round2_A_new_candidate_during_export_vetoes_seed_and_replay()
    {
        using var world = new World(useFakeGit: true);
        var run = world.ReaderRun("late-candidate", world.A);
        var pass = World.ReaderTrx(run, FirstAttempt, "Passed");
        World.Publish(run, World.BindTimingRoot(run, world.A), world.A, "2", [("g-one", pass)]);
        var impact = world.Impacted();
        string? failure = null;
        StoppedSeedFiles.ReadBarrier = path =>
        {
            if (path == pass) failure = World.ReaderTrx(Path.Combine(run, VerdictPath), FirstAttempt.AddMinutes(5), "Failed");
        };
        PlanResult result;
        try { result = world.Plan(run, world.A, world.B, impact); }
        finally { StoppedSeedFiles.ReadBarrier = null; }

        File.Exists(failure).ShouldBeTrue();
        AssertInventoryRefusal(result);
        var retry = world.Plan(run, world.A, world.B, impact);
        AssertReaderScheduled(retry);
        AssertReaderScheduled(world.Plan(retry.SeedPath, world.A, world.B, impact, fromSeed: true));
    }

    [Test]
    public void C2301_Round3_Publication_after_final_directory_visit_refuses_the_export()
    {
        using var world = new World(useFakeGit: true);
        var (run, timing) = world.PassingReaderRun("final-directory-visit");
        var verdicts = Directory.CreateDirectory(Path.Combine(run, VerdictPath)).FullName;
        World.PrepareSeal(run, timing);
        var impact = world.Impacted();
        var visits = 0;
        string? failure = null;
        StoppedSeedFiles.ReadBarrier = path =>
        {
            if (path == verdicts && ++visits == 2)
                failure = World.ReaderTrx(verdicts, FirstAttempt.AddMinutes(5), "Failed");
        };
        PlanResult result;
        try { result = world.Plan(run, world.A, world.B, impact); }
        finally { StoppedSeedFiles.ReadBarrier = null; }

        File.Exists(failure).ShouldBeTrue("the closed TRX was published after the final directory visit");
        AssertInventoryRefusal(result);

        var retry = world.Plan(run, world.A, world.B, impact);
        AssertReaderScheduled(retry);
        AssertReaderScheduled(world.Plan(retry.SeedPath, world.A, world.B, impact, fromSeed: true));
    }

    [Test]
    public void C2301_Round3_Publication_after_seed_creation_vetoes_replay()
    {
        using var world = new World(useFakeGit: true);
        var (run, timing) = world.PassingReaderRun("stale-pass-seed");
        World.PrepareSeal(run, timing);
        var impact = world.Impacted();
        var direct = world.Plan(run, world.A, world.B, impact);
        AssertReaderSkipped(direct, world.A, world.B);

        World.ReaderTrx(Path.Combine(run, VerdictPath), FirstAttempt.AddMinutes(5), "Failed");

        AssertReaderReruns(world.Plan(direct.SeedPath, world.A, world.B, impact, fromSeed: true), "unrun", ReaderUnrun);

        var other = world.StoppedRun("selective-replay", world.A, ("g-one", ReaderClass, "Passed"),
            ("g-two", "Fixture.OtherTests", "Passed"));
        var seeded = world.Plan(other, world.A, world.B, impact);
        seeded.Code.ShouldBe(0, seeded.Err);
        seeded.Restart("skip").Select(Id).ShouldBe(["g-one", "g-two"]);
        World.ReaderTrx(Path.Combine(other, VerdictPath), FirstAttempt.AddMinutes(5), "Failed");
        var replay = world.Plan(seeded.SeedPath, world.A, world.B, impact, fromSeed: true);
        replay.Code.ShouldBe(0, replay.Err);
        replay.Restart("run").Select(row => (Id(row), Field(row, "why"))).ShouldBe([("g-one", "unrun")]);
        replay.Restart("skip").Select(Id).ShouldBe(["g-two"]);
        replay.AssertCounts("COUNTS failed=0 unrun=1 impacted-passed=0 skipped-passed=1 carried=0");
    }

    [Test]
    [Arguments("run-lock-held")]
    [Arguments("run-process-live")]
    [Arguments("evidence-recent")]
    [Arguments("run-state-not-terminal")]
    public void C2301_Round3_Unproven_quiescence_withholds_all_fresh_credit(string reason)
    {
        using var world = new World(useFakeGit: true);
        var (run, timing) = world.PassingReaderRun(reason);
        var (_, stateRoot) = World.PrepareSeal(run, timing,
            terminal: reason != "run-state-not-terminal", liveChild: reason == "run-process-live");
        using var held = reason == "run-lock-held"
            ? new FileStream(Path.Combine(stateRoot, "run.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)
            : null;
        if (reason == "evidence-recent")
            File.SetLastWriteTimeUtc(Path.Combine(timing, "groups-executed.json"), DateTime.UtcNow);

        var impact = world.Impacted();
        var direct = world.Plan(run, world.A, world.B, impact);
        AssertReaderReruns(direct, "unrun", ReaderUnrun, reason);
        Field(direct.SeedPayload()["restartSeal"], "reason").ShouldBe(reason);
        AssertReaderReruns(world.Plan(direct.SeedPath, world.A, world.B, impact, fromSeed: true), "unrun", ReaderUnrun);
    }

    [Test]
    public void C2301_Round3_Quiescent_inventory_seals_and_replays_the_pass()
    {
        using var world = new World(useFakeGit: true);
        var (run, timing) = world.PassingReaderRun("sealed-pass-seed");
        World.PrepareSeal(run, timing);
        var impact = world.Impacted();
        var direct = world.Plan(run, world.A, world.B, impact);
        AssertReaderSkipped(direct, world.A, world.B);
        AssertReaderSkipped(world.Plan(direct.SeedPath, world.A, world.B, impact, fromSeed: true), world.A, world.B);
        var seal = direct.SeedPayload()["restartSeal"];
        seal.ShouldNotBeNull("fresh pass credit must name its sealed evidence generation");
        DateTimeOffset.Parse(Field(seal, "sealedAt"), CultureInfo.InvariantCulture).ShouldBeLessThanOrEqualTo(DateTimeOffset.UtcNow);
        Field(seal, "inventoryDigest").Length.ShouldBe(64);
    }

    [Test]
    [Arguments("active")]
    [Arguments("owner")]
    public void C2301_Round3_Process_observation_alone_blocks_inherited_credit(string observation)
    {
        using var world = new World(useFakeGit: true);
        var prior = world.StoppedRun("ownership-prior", world.A, ("g-seen", ReaderClass, "Passed"),
            ("g-cold", "Fixture.ColdTests", "Passed"));
        var impact = world.Impacted();
        var first = world.Plan(prior, world.A, world.B, impact);
        first.Code.ShouldBe(0, first.Err);
        first.Restart("skip").Select(Id).ShouldBe(["g-seen", "g-cold"]);
        var carry = Path.Combine(first.Directory, QualificationRestart.CarryFile);

        var run = world.StoppedRun(observation + "-only", world.B, ("g-seen", ReaderClass, null),
            ("g-cold", "Fixture.ColdTests", null));
        var timing = World.BindTimingRoot(run, world.B);
        var runId = Path.GetFileName(run);
        if (observation == "active")
        {
            TestPhaseManifests.UpdatePlannedIndex(timing, "antiphon", "groups-planned-antiphon.json", runId, "1",
                "Antiphon.Tests", world.B, "", "", "", null);
            var marker = QualificationHeartbeat.WriteActiveChunkIdentity(timing, "antiphon", "g-seen", runId, "1");
            marker.Written.ShouldBeTrue(marker.Reason);
        }
        else
        {
            var verdict = PsValue.Record(("jobEmpty", true), ("childrenExited", true), ("outputDrained", true),
                ("rootExitedAtUtc", FirstAttempt.ToString("O", CultureInfo.InvariantCulture)));
            TestPhaseManifests.WriteOwnerObservation(verdict, run, "antiphon", "g-seen", runId, "1",
                new TestPhasePublicationScope { QualificationTimingRoot = timing });
            Directory.EnumerateFiles(timing, "owner-*.json").ShouldHaveSingleItem();
        }
        Directory.EnumerateFiles(run, "antiphon-g-seen.*").ShouldBeEmpty();
        World.PrepareSeal(run, timing, terminal: false);

        var direct = world.Plan(run, world.B, world.D, impact, carry);
        direct.Code.ShouldBe(0, direct.Err);
        var replay = world.Plan(direct.SeedPath, world.B, world.D, impact, carry, fromSeed: true);
        foreach (var result in new[] { direct, replay })
        {
            result.Code.ShouldBe(0, result.Err);
            result.Restart("run").Select(row => (Id(row), Field(row, "why"))).ShouldBe([("g-seen", "unrun")]);
            result.Restart("skip").Select(row => (Id(row), Field(row, "passedSha"))).ShouldBe([("g-cold", world.A)]);
            result.AssertCounts("COUNTS failed=0 unrun=1 impacted-passed=0 skipped-passed=1 carried=1");
        }
    }

    [Test]
    public void C6EA_Failed_chunks_come_first_and_are_always_included()
    {
        using var world = new World();
        var run = world.StoppedRun("run1", world.A, Standard);
        var plan = world.Plan(run, world.A, world.B, world.Impacted("Fx.HitTests"));

        plan.Code.ShouldBe(0, plan.Err);
        var runList = plan.Restart("run");
        runList[0]!["chunk"]!.GetValue<string>().ShouldBe("g-fail");
        runList[0]!["why"]!.GetValue<string>().ShouldBe("failed");
        plan.Out.ShouldContain("failed=1 unrun=1 impacted-passed=1 skipped-passed=1");
        // The prior-failures seed is the stopped run's export, its digest printed for -PriorFailuresDigest.
        var seed = Path.Combine(plan.Directory, QualificationRestart.SeedFile);
        plan.Out.ShouldContain("PRIOR-FAILURES " + seed + " SHA256 " + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(seed))));
    }

    [Test]
    public void C6EA_Unrun_chunks_are_included()
    {
        using var world = new World();
        var plan = world.Plan(world.StoppedRun("run1", world.A, Standard), world.A, world.B, world.Impacted());

        plan.Code.ShouldBe(0, plan.Err);
        plan.Restart("run").Select(Id).ShouldBe(["g-fail", "g-never"]);
        plan.Restart("run")[1]!["why"]!.GetValue<string>().ShouldBe("unrun");
    }

    [Test]
    public void C6EA_A_passed_chunk_whose_classes_the_range_impacts_is_included()
    {
        using var world = new World();
        var plan = world.Plan(world.StoppedRun("run1", world.A, Standard), world.A, world.B, world.Impacted("Antiphon.Tests.Fx.HitTests"));

        plan.Code.ShouldBe(0, plan.Err);
        var hit = plan.Restart("run").Single(row => Id(row) == "g-hit");
        hit!["why"]!.GetValue<string>().ShouldBe("impacted");
        plan.Restart("skip").Select(Id).ShouldNotContain("g-hit");
    }

    [Test]
    public void C6EA_A_passed_chunk_the_range_does_not_impact_is_excluded_and_carried_with_its_pass_sha()
    {
        using var world = new World();
        var plan = world.Plan(world.StoppedRun("run1", world.A, Standard), world.A, world.B, world.Impacted("Fx.HitTests"));

        plan.Code.ShouldBe(0, plan.Err);
        plan.Restart("run").Select(Id).ShouldNotContain("g-cold");
        plan.Restart("skip").Select(Id).ShouldBe(["g-cold"]);
        var carry = plan.Carry();
        carry["sha"]!.GetValue<string>().ShouldBe(world.B);
        var cold = carry["chunks"]!.AsArray().Single();
        (cold!["suite"]!.GetValue<string>(), Id(cold), cold["passedSha"]!.GetValue<string>()).ShouldBe(("antiphon", "g-cold", world.A));
    }

    [Test]
    public void C6EA_A_chained_restart_keeps_previously_passed_unimpacted_chunks_excluded()
    {
        using var world = new World();
        var first = world.Plan(world.StoppedRun("run1", world.A, Standard), world.A, world.B, world.Impacted("Fx.HitTests"));
        first.Code.ShouldBe(0, first.Err);
        var carryPath = Path.Combine(first.Directory, QualificationRestart.CarryFile);
        // The recut at B ran everything but g-cold (skipped), and everything it ran passed.
        var second = world.StoppedRun("run2", world.B, ("g-fail", "Fx.RedTests", "Passed"), ("g-hit", "Fx.HitTests", "Passed"),
            ("g-cold", "Fx.ColdTests", null), ("g-never", "Fx.NeverTests", "Passed"));

        var emptyImpact = world.Impacted();
        var chained = world.Plan(second, world.B, world.D, emptyImpact, carryPath);
        chained.Code.ShouldBe(0, chained.Err);
        var replay = world.Plan(chained.SeedPath, world.B, world.D, emptyImpact, carryPath, fromSeed: true);
        foreach (var result in new[] { chained, replay })
        {
            result.Code.ShouldBe(0, result.Err);
            result.Restart("run").ShouldBeEmpty();
            var passedAt = result.Carry()["chunks"]!.AsArray().ToDictionary(Id, row => Field(row, "passedSha"));
            passedAt.ShouldBe(new Dictionary<string, string> { ["g-fail"] = world.B, ["g-hit"] = world.B, ["g-cold"] = world.A, ["g-never"] = world.B });
            result.Restart("skip").ToDictionary(Id, row => Field(row, "passedSha")).ShouldBe(passedAt);
            result.AssertCounts("COUNTS failed=0 unrun=0 impacted-passed=0 skipped-passed=4 carried=1");
        }

        // A later change that impacts the carried chunk runs it again.
        var impacted = world.Plan(second, world.B, world.D, world.Impacted("Fx.ColdTests"), carryPath);
        impacted.Code.ShouldBe(0, impacted.Err);
        impacted.Restart("run").Select(Id).ShouldBe(["g-cold"]);
        Field(impacted.Restart("run").Single(), "why").ShouldBe("impacted");
        impacted.Carry()["chunks"]!.AsArray().Select(Id).ShouldNotContain("g-cold");
    }

    [Test]
    public void C6EA_A_new_sha_that_does_not_descend_from_the_old_sha_refuses()
    {
        using var world = new World();
        var run = world.StoppedRun("run2", world.B, Standard);
        var plan = world.Plan(run, world.B, world.C, world.Impacted());

        plan.Code.ShouldBe(1);
        plan.Err.ShouldContain("restart-not-descendant");
        File.Exists(Path.Combine(plan.Directory, QualificationRestart.SelectionFile)).ShouldBeFalse();

        // A directory that holds no stopped run refuses too.
        var empty = Directory.CreateDirectory(Path.Combine(world.Root, "runs", "empty")).FullName;
        var unknown = world.Plan(empty, world.B, world.D, world.Impacted());
        unknown.Code.ShouldBe(1);
        unknown.Err.ShouldContain("restart-stopped-run-unrecognised");
    }

    [Test]
    public void C6EA_The_Impact_executor_runs_every_chunk_but_the_skipped_ones_matched_by_class()
    {
        using var world = new World();
        var restart = world.Plan(world.StoppedRun("run1", world.A, Standard), world.A, world.B, world.Impacted("Fx.HitTests"));
        restart.Code.ShouldBe(0, restart.Err);

        var plan = RcImpactSelection.Plan(new RcImpactSelectionFile(Path.Combine(restart.Directory, QualificationRestart.SelectionFile)));
        object Chunk(string id, params string[] classes) => PsValue.Record(("id", id), ("classes", classes.Cast<object>().ToArray()));
        // The recut's plan: the stopped run's chunks, a new class, g-cold re-planned under another id, and a chunk mixing a
        // skipped class with an unrun one.
        object[] chunks =
        [
            Chunk("g-fail", "Fx.RedTests"), Chunk("g-hit", "Fx.HitTests"), Chunk("g-cold", "Fx.ColdTests"), Chunk("g-never", "Fx.NeverTests"),
            Chunk("g-new", "Fx.BrandNewTests"), Chunk("g-moved", "Antiphon.Tests.Fx.ColdTests"), Chunk("g-mixed", "Fx.ColdTests", "Fx.NeverTests"),
        ];
        var kept = RcImpactSelection.SelectChunks(plan, "tests/Antiphon.Tests", chunks, new HashSet<string>(), "antiphon");
        kept.Select(chunk => PsValue.Str(PsValue.Prop(chunk, "id"))).ShouldBe(["g-fail", "g-hit", "g-never", "g-new", "g-mixed"]);
        // Another suite's chunk of the same class is not skipped; a prior failure always runs.
        RcImpactSelection.SelectChunks(plan, "tests/Antiphon.SessionRunner.Tests", [Chunk("g-cold", "Fx.ColdTests")], new HashSet<string>(), "session-runner").Length.ShouldBe(1);
        RcImpactSelection.SelectChunks(plan, "tests/Antiphon.Tests", [Chunk("g-cold", "Fx.ColdTests")], new HashSet<string> { "g-cold" }, "antiphon").Length.ShouldBe(1);
    }

    // g-fail failed, g-hit and g-cold passed, g-never never started.
    private static readonly (string Chunk, string Class, string? Outcome)[] Standard =
    [
        ("g-fail", "Fx.RedTests", "Failed"), ("g-hit", "Fx.HitTests", "Passed"), ("g-cold", "Fx.ColdTests", "Passed"), ("g-never", "Fx.NeverTests", null),
    ];

    private static string Id(JsonNode? row) => row!["chunk"]!.GetValue<string>();

    private static string Field(JsonNode? row, string name) => row![name]!.GetValue<string>();

    private static void AssertReaderUnrun(IReadOnlyList<(string Variant, PlanResult Result)> cases)
    {
        foreach (var (variant, result) in cases) result.Code.ShouldBe(0, variant + ": " + result.Err);

        cases.Select(c => c.Variant + ": " + string.Join(", ", c.Result.Restart("run")
                .Select(row => Field(row, "suite") + "/" + Id(row) + "=" + Field(row, "why"))))
            .ShouldBe(cases.Select(c => c.Variant + ": antiphon/g-one=unrun").ToArray(), "Reader rerun decisions");
        foreach (var (variant, result) in cases) AssertReaderReruns(result, "unrun", ReaderUnrun, variant);
    }

    private static void AssertReaderScheduled(PlanResult result)
    {
        result.Code.ShouldBe(0, result.Err);
        result.Restart("run").Select(row => (Field(row, "suite"), Id(row))).ShouldBe([("antiphon", "g-one")]);
        result.Restart("skip").ShouldBeEmpty();
        result.Carry()["chunks"]!.AsArray().ShouldBeEmpty();
    }

    private static void AssertInventoryRefusal(PlanResult result)
    {
        result.Code.ShouldBe(1, "the changed inventory must refuse export before any seed or selection is published");
        result.Err.ShouldContain("seed-evidence-inventory-changed");
        File.Exists(result.SeedPath).ShouldBeFalse();
        File.Exists(Path.Combine(result.Directory, QualificationRestart.SelectionFile)).ShouldBeFalse();
        Directory.EnumerateFileSystemEntries(result.Directory).ShouldBeEmpty();
    }

    private static void AssertReaderSkipped(PlanResult result, string passedSha, string carrySha)
    {
        result.Code.ShouldBe(0, result.Err);
        result.Restart("run").ShouldBeEmpty(result.Out);
        foreach (var rows in new[] { result.Restart("skip"), result.Carry()["chunks"]!.AsArray() })
        {
            rows.Select(row => (Field(row, "suite"), Id(row), Field(row, "passedSha")))
                .ShouldBe([("antiphon", "g-one", passedSha)]);
        }
        Field(result.Carry(), "sha").ShouldBe(carrySha);
        result.AssertCounts(ReaderSkipped);
    }

    private static void AssertReaderReruns(PlanResult result, string reason, string counts, string? variant = null)
    {
        result.Code.ShouldBe(0, result.Err);
        result.Restart("run").Select(row => (Field(row, "suite"), Id(row), Field(row, "why")))
            .ShouldBe([("antiphon", "g-one", reason)], variant ?? result.Out);
        result.Restart("skip").ShouldBeEmpty();
        result.Carry()["chunks"]!.AsArray().ShouldBeEmpty();
        result.AssertCounts(counts);
    }

    private sealed record PlanResult(int Code, string Out, string Err, string Directory)
    {
        public string SeedPath => Path.Combine(Directory, QualificationRestart.SeedFile);

        public JsonNode SeedPayload() => JsonNode.Parse(Field(JsonNode.Parse(File.ReadAllText(SeedPath)), "payload"))!;

        public void AssertCounts(string counts)
        {
            using var lines = new StringReader(Out);
            lines.ReadLine();
            lines.ReadLine().ShouldBe(counts);
            File.ReadAllLines(Path.Combine(Directory, QualificationRestart.SummaryFile))[1].ShouldBe(counts);
        }

        public JsonArray Restart(string list) =>
            JsonNode.Parse(File.ReadAllText(Path.Combine(Directory, QualificationRestart.SelectionFile)))!["restart"]![list]!.AsArray();

        public JsonObject Carry() => JsonNode.Parse(File.ReadAllText(Path.Combine(Directory, QualificationRestart.CarryFile)))!.AsObject();
    }

    private sealed class World : IDisposable
    {
        private readonly DateTime now = DateTime.UtcNow;

        private readonly NightlyGit? plannerGit;

        public World(bool useFakeGit = false)
        {
            Root = Path.Combine(Path.GetTempPath(), "qr-" + Guid.NewGuid().ToString("N"));
            Repo = Directory.CreateDirectory(Path.Combine(Root, "repo")).FullName;
            if (useFakeGit)
            {
                A = new string('a', 40);
                B = new string('b', 40);
                C = new string('c', 40);
                D = new string('d', 40);
                plannerGit = (_, args) => args.ToArray() switch
                {
                    ["rev-parse", "--verify", "--quiet", var reference] => new NightlyGitResult(0, reference[..^9]),
                    ["merge-base", "--is-ancestor", _, _] => new NightlyGitResult(0, ""),
                    _ => throw new InvalidOperationException("Unexpected fixture Git command: " + string.Join(' ', args)),
                };
                return;
            }

            Git("init", "-q", "-b", "main");
            A = Commit("a");
            B = Commit("b");
            D = Commit("d");
            Git("checkout", "-q", "-b", "side", A);
            C = Commit("c");
        }

        public string Root { get; }

        public string Repo { get; }

        public string A { get; }

        public string B { get; }

        public string C { get; }

        public string D { get; }

        public string ReaderRun(string name, string sha)
        {
            var dir = StoppedRun(name, sha, ("g-one", ReaderClass, null));
            var plan = Path.Combine(dir, "groups-planned-antiphon.json");
            var doc = JsonNode.Parse(File.ReadAllText(plan))!;
            doc["attempt"] = "2";
            File.WriteAllText(plan, doc.ToJsonString());
            var owner = Path.Combine(dir, "owner.json");
            var ownerDoc = JsonNode.Parse(File.ReadAllText(owner))!;
            ownerDoc["startedAt"] = Stamp(FirstAttempt.AddMinutes(-20));
            File.WriteAllText(owner, ownerDoc.ToJsonString());
            return dir;
        }

        public (string Run, string Timing) PassingReaderRun(string name)
        {
            var run = ReaderRun(name, A);
            var timing = BindTimingRoot(run, A);
            Publish(run, timing, A, "2", [("g-one", ReaderTrx(run, FirstAttempt, "Passed"))]);
            return (run, timing);
        }

        public static (string TaskRoot, string StateRoot) PrepareSeal(string run, string? timing, bool terminal = true, bool liveChild = false)
        {
            var runId = Path.GetFileName(run);
            var taskRoot = Directory.CreateDirectory(run + "-task").FullName;
            var stateRoot = Directory.CreateDirectory(run + "-state").FullName;
            var owner = JsonNode.Parse(File.ReadAllText(Path.Combine(run, "owner.json")))!;
            var state = new JsonObject
            {
                ["runId"] = runId, ["logDir"] = run, ["sha"] = Field(owner, "sha"), ["phase"] = terminal ? "final" : "tests",
                ["completedAt"] = terminal ? Stamp(FirstAttempt.AddMinutes(10)) : null,
            }.ToJsonString();
            File.WriteAllText(Path.Combine(taskRoot, "own-last-run.json"), state);
            File.WriteAllText(Path.Combine(stateRoot, "last-run.json"), state);
            var processes = new NightlyProcessTable();
            var supervisor = new JsonObject { ["runId"] = runId, ["pid"] = int.MaxValue, ["processStartedAt"] = Stamp(FirstAttempt) };
            var driver = (JsonObject)supervisor.DeepClone();
            if (liveChild)
            {
                driver["pid"] = processes.CurrentPid;
                driver["processStartedAt"] = processes.StartTimeUtc(processes.CurrentPid)!.Value.ToString("O", CultureInfo.InvariantCulture);
            }
            File.WriteAllText(Path.Combine(taskRoot, "supervisor-identity.json"), supervisor.ToJsonString());
            File.WriteAllText(Path.Combine(taskRoot, "launch-child.json"), driver.ToJsonString());
            File.WriteAllText(Path.Combine(taskRoot, "commission-exit.txt"), "0");
            File.WriteAllText(Path.Combine(run, "restart-supervision.json"), new JsonObject
            {
                ["runId"] = runId, ["taskRoot"] = taskRoot, ["stateRoot"] = stateRoot,
                ["processScope"] = processes.RestartProcessScope(), ["bootId"] = processes.BootId(),
            }.ToJsonString());
            AgeEvidence(run, timing);
            return (taskRoot, stateRoot);
        }

        public static void AgeEvidence(string run, string? timing)
        {
            var enumeration = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var dir in timing == null ? new[] { run } : new[] { run, timing })
                foreach (var file in Directory.EnumerateFiles(dir, "*", enumeration))
                    File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-2));
        }

        public static string BindTimingRoot(string run, string sha)
        {
            var name = Path.GetFileName(run);
            var timing = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(run)!, "timing-" + name)).FullName;
            const string plan = "groups-planned-antiphon.json";
            File.Move(Path.Combine(run, plan), Path.Combine(timing, plan));
            File.WriteAllText(Path.Combine(run, "summary.json"), new JsonObject
            {
                ["runId"] = name, ["sha"] = sha, ["candidateId"] = "rc-fixture", ["timingRoot"] = timing,
            }.ToJsonString());
            return timing;
        }

        public static void Publish(string run, string timing, string sha, string attempt,
            IReadOnlyList<(string Chunk, string Trx)> results, string? runId = null, string suite = "antiphon", string? result = "PASS",
            string? timingDigest = null)
        {
            runId ??= Path.GetFileName(run);
            var scope = new TestPhasePublicationScope { QualificationTimingRoot = timing, TrxReadWatch = new Stopwatch() };
            var context = TestPhasePublication.Open(run, timing, runId, attempt, suite, sha, "", false, false, scope);
            context.Refused.ShouldBeFalse(context.Reason);
            try
            {
                // Terminal status and TRX bytes are independent evidence.
                var verdict = PsValue.Record(("ExitCode", 0), ("coverageComplete", true), ("testsPassed", true),
                    ("jobEmpty", true), ("childrenExited", true), ("outputDrained", true), ("rootExitedAtUtc", Stamp(FirstAttempt)));
                if (result != null)
                {
                    PsValue.SetNote(verdict, "result", result);
                    PsValue.SetNote(verdict, "sourceSha", sha);
                }
                if (timingDigest != null) PsValue.SetNote(verdict, "timingDigest", timingDigest);
                foreach (var (chunk, trx) in results)
                    TestPhaseManifests.WriteExecuted(verdict, run, trx, suite, chunk, runId, attempt, 60, context, scope).ShouldBeTrue(chunk);
                TestPhasePublication.CompleteProjection(context, "", scope);
            }
            finally { TestPhasePublication.Close(context); }

            TestPhaseJournal.PublicationQuality(run, timing, null).ShouldBeEmpty();
        }

        public static void WriteTiming(string run, string timing, string trx, string phase, string why, DateTime completedAt)
        {
            QualificationTiming.Update(new ChunkTimingUpdate
            {
                LogRoot = run, TimingRoot = timing, Suite = "antiphon", Chunk = "g-one", RunId = Path.GetFileName(run),
                Attempt = "2", TrxPath = trx, StartedAt = Stamp(FirstAttempt),
                CompletedAt = phase == "complete" ? Stamp(completedAt) : "", LastPhase = phase, Why = why, Terminal = true,
            }, completedAt);
        }

        public static void PublishDiagnosticReceipt(string run, string trx, string sha, string variant, string result = "pass")
        {
            var diagnostic = Path.Combine(run, "execution.json");
            File.WriteAllText(diagnostic, new JsonObject
            {
                ["format"] = NightlyDiagnosticLog.ExecutionFormat,
                ["tunitVersion"] = NightlyDiagnosticLog.SupportedTunit,
                ["mtpVersion"] = NightlyDiagnosticLog.SupportedMtp,
                ["nodes"] = new JsonArray(new JsonObject
                {
                    ["uid"] = "g-one", ["state"] = "Passed", ["type"] = "ReaderTests", ["method"] = "Read",
                    ["namespace"] = variant == "diagnostic-method-mismatch" ? "OtherNamespace" : "Fixture",
                }),
            }.ToJsonString());
            var row = new OrderedDictionary
            {
                ["runId"] = Path.GetFileName(run), ["attempt"] = "2", ["id"] = "antiphon", ["chunk"] = "antiphon/g-one",
                ["result"] = result, ["trx"] = trx, ["trxDigest"] = RcChunkReceipt.FileDigest(trx), ["executionDiagnostic"] = diagnostic,
                ["executionDiagnosticDigest"] = variant == "diagnostic-digest-mismatch" ? new string('0', 64) : RcChunkReceipt.FileDigest(diagnostic),
            };
            var content = RcChunkReceipt.ContentDigest("antiphon", "native", [new RcCaseIdentity("Fixture", ReaderClass, "Read", "g-one")]);
            RcChunkReceipt.Stamp(row, sha, content, new RcReceiptScope { Platform = RcReceiptScope.CurrentPlatform(), Profile = "rc" });
            RcChunkReceipt.Seal(Path.Combine(run, "rc-chunk-receipts.json"), sha, 2, new IDictionary[] { row });
        }

        public static string ReaderTrx(string directory, DateTime start, string outcome, string testId = "g-one", string? startText = null,
            string? finishText = null, string method = "Read")
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "antiphon-g-one.trx");
            WriteTrx(path, start, outcome, testId, ReaderClass, method, startText, finishText);
            return path;
        }

        private static void WriteTrx(string path, DateTime start, string outcome, string testId, string testClass, string method,
            string? startText = null, string? finishText = null)
        {
            XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
            var trx = new XElement(ns + "TestRun",
                new XElement(ns + "Times", new XAttribute("start", startText ?? Stamp(start)), new XAttribute("finish", finishText ?? Stamp(start.AddMinutes(1)))),
                new XElement(ns + "ResultSummary", new XAttribute("outcome", outcome == "Failed" ? "Failed" : "Completed"),
                    new XElement(ns + "Counters", new XAttribute("total", 1), new XAttribute("executed", outcome == "NotExecuted" ? 0 : 1))),
                new XElement(ns + "TestDefinitions", new XElement(ns + "UnitTest", new XAttribute("id", testId),
                    new XElement(ns + "TestMethod", new XAttribute("className", testClass), new XAttribute("name", method),
                        new XAttribute("codeBase", "Fixture.dll")))),
                new XElement(ns + "Results", new XElement(ns + "UnitTestResult", new XAttribute("testId", testId), new XAttribute("outcome", outcome))));
            trx.Save(path);
        }

        /// <summary>A stopped run of the antiphon suite pinned at sha: one chunk per row, a TRX when the chunk ran (Outcome).</summary>
        public string StoppedRun(string name, string sha, params (string Chunk, string Class, string? Outcome)[] chunks)
        {
            var dir = Directory.CreateDirectory(Path.Combine(Root, "runs", name)).FullName;
            var started = now.AddHours(-2);
            var groups = new JsonArray(chunks.Select(c => (JsonNode)new JsonObject
            {
                ["chunk"] = c.Chunk, ["classes"] = new JsonArray(c.Class), ["plannedTestIds"] = new JsonArray(c.Chunk),
            }).ToArray());
            File.WriteAllText(Path.Combine(dir, "groups-planned-antiphon.json"),
                new JsonObject { ["version"] = 1, ["runId"] = name, ["attempt"] = "1", ["suite"] = "antiphon", ["sourceDigest"] = sha, ["groups"] = groups }.ToJsonString());
            File.WriteAllText(Path.Combine(dir, "owner.json"),
                new JsonObject { ["runId"] = name, ["candidateId"] = "rc-fixture", ["sha"] = sha, ["startedAt"] = Stamp(started) }.ToJsonString());
            var results = new List<(string Chunk, string Trx)>();
            for (var i = 0; i < chunks.Length; i++)
            {
                var (chunk, cls, outcome) = chunks[i];
                if (outcome == null) continue;
                var start = started.AddMinutes(i);
                var path = Path.Combine(dir, "antiphon-" + chunk + ".trx");
                WriteTrx(path, start, outcome, chunk, cls, "Run");
                results.Add((chunk, path));
            }
            if (results.Count > 0) Publish(dir, BindTimingRoot(dir, sha), sha, "1", results);
            return dir;
        }

        /// <summary>An impacted-classes --release-uncapped --json document selecting these classes of tests/Antiphon.Tests.</summary>
        public string Impacted(params string[] classes)
        {
            var path = Path.Combine(Root, "impacted-" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(path, new JsonObject
            {
                ["ok"] = true, ["mode"] = "release-uncapped", ["schema"] = 1, ["complete"] = true,
                ["classes"] = new JsonArray(classes.Select(c => (JsonNode)new JsonObject { ["class"] = c, ["project"] = "tests/Antiphon.Tests" }).ToArray()),
                ["filters"] = new JsonArray(), ["owed"] = new JsonArray(),
            }.ToJsonString());
            return path;
        }

        public PlanResult Plan(string source, string oldSha, string newSha, string impacted, string? carry = null, bool fromSeed = false)
        {
            if (!fromSeed && File.Exists(Path.Combine(source, "owner.json"))
                && !File.Exists(Path.Combine(source, "restart-supervision.json")))
            {
                var timing = Path.Combine(Path.GetDirectoryName(source)!, "timing-" + Path.GetFileName(source));
                PrepareSeal(source, Directory.Exists(timing) ? timing : null);
            }
            var directory = Path.Combine(Root, "out-" + Guid.NewGuid().ToString("N"));
            List<string> args = [fromSeed ? "--seed" : "--stopped-run-directory", source, "--old-sha", oldSha, "--new-sha", newSha,
                "--repo", Repo, "--impacted", impacted, "--output-directory", directory];
            if (carry != null) args.AddRange(["--carry", carry]);
            var output = new StringWriter();
            var error = new StringWriter();
            var code = QualificationRestart.Run(args, output, error, plannerGit);
            return new PlanResult(code, output.ToString(), error.ToString(), directory);
        }

        public void Dispose()
        {
            try { ReadOnlyDirectory.Delete(Root); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static string Stamp(DateTime value) => value.ToString("yyyy-MM-ddTHH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

        private string Commit(string name)
        {
            File.WriteAllText(Path.Combine(Repo, name + ".txt"), name);
            Git("add", ".");
            Git("-c", "user.name=fixture", "-c", "user.email=fixture@example.invalid", "commit", "-q", "-m", name);
            return Git("rev-parse", "HEAD").Trim();
        }

        private string Git(params string[] args)
        {
            var start = new ProcessStartInfo("git") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("-C");
            start.ArgumentList.Add(Repo);
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var git = Process.Start(start)!;
            var text = git.StandardOutput.ReadToEnd();
            var err = git.StandardError.ReadToEnd();
            git.WaitForExit();
            if (git.ExitCode != 0) throw new InvalidOperationException("git " + string.Join(' ', args) + ": " + err);
            return text;
        }
    }
}
