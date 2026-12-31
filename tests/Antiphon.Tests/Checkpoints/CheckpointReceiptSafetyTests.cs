using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;
using Antiphon.TestSupport;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class CheckpointReceiptSafetyTests : CheckpointTestBase
{
    [NativeLinuxOnly("Linux FIFO qualification requires Linux")]
    [Test]
    public async Task linux_fifo_receipts_refuse_within_four_seconds()
    {
        if (!OperatingSystem.IsLinux()) Skip.Test("Linux FIFO qualification requires Linux");
        await FileTypes("fifo");
    }

    [Test]
    public async Task symlink_and_directory_receipts_refuse_within_four_seconds()
    {
        await FileTypes("symlink");
        await FileTypes("directory");
    }

    private async Task FileTypes(string kind)
    {
        var failures = new List<string>();
        var (controlRoot, controlRun) = Fixture();
        var control = await Child(controlRoot, controlRun, "report-json");
        control.Exit.ShouldBe(0, "healthy native control: " + control.Output);
        foreach (var verb in new[] { "report", "report-json", "stop" })
        foreach (var name in new[] { "state.json", "report.json", "report.md" })
        {
            var (root, run) = Fixture();
            var path = Path.Combine(run, name);
            var original = File.ReadAllBytes(path);
            File.Delete(path);
            if (kind == "fifo") MkFifo(path, 0x180).ShouldBe(0);
            if (kind == "directory") Directory.CreateDirectory(path);
            if (kind == "symlink")
            {
                File.WriteAllBytes(path + ".target", original);
                File.CreateSymbolicLink(path, path + ".target");
            }
            try
            {
                // Group-110 round 13: a FIFO can block an open, so every FIFO case stays a killable native child. A
                // symlink or directory cannot block: state.json keeps one native child per verb and the report.json /
                // report.md cases run the same CLI dispatch in-process (six fewer dotnet children per kind).
                var result = kind == "fifo" || name == "state.json"
                    ? await Child(root, run, verb)
                    : await RunReceiptCommandAsync(root, run, verb);
                if (result.Exit != 2 || !result.Output.Contains("refused:", StringComparison.Ordinal))
                    failures.Add($"{kind}/{name}/{verb}: exit={result.Exit} {result.Output}");
                if (kind == "symlink") File.ReadAllBytes(path + ".target").ShouldBe(original);
            }
            finally
            {
                if (kind == "directory") Directory.Delete(path);
                else File.Delete(path);
            }
        }
        failures.ShouldBeEmpty(string.Join('\n', failures));
    }

    [Test]
    public async Task malformed_collection_and_string_shapes_return_named_refusals()
    {
        var failures = new List<string>();
        var (root, run) = Fixture();
        var snapshot = Snapshot(run);
        var fields = new Dictionary<string, string[]>
        {
            ["report.json"] = ["outputPaths", "builds", "rows", "unlisted", "cleanupRefusals", "outputNames",
                "runId", "manifestHash", "commit", "branch", "worktree", "verdict", "markdownSha256",
                "host.os", "host.loadAvg", "source.state", "source.buildSource", "source.start.captureStatus", "source.end.captureStatus",
                "builds.0.id", "builds.0.project", "builds.0.state", "builds.0.slot",
                "rows.0.id", "rows.0.state", "rows.0.failures", "rows.0.rerunLines", "rows.0.slowClasses"],
            ["state.json"] = ["builds", "rows", "runId", "toolOwner", "phase", "marker",
                "source.state", "source.buildSource", "source.start.captureStatus", "source.end.captureStatus",
                "builds.0.id", "builds.0.state", "builds.0.slot", "rows.0.id", "rows.0.state", "rows.0.slot"],
        };
        // Group-110 round 20 (option c): every shape is read by the shared receipt reader that report, report --json,
        // stop and status all call (SharedReceiptRefusal: RunStateStore.TryRead, then ReportWriter.RequiredReceiptRefusal),
        // and the named refusal is asserted exactly. One shape per receipt file (EndToEndShapes) also runs each of the
        // four verbs in-process: 8 Program.RunAsync runs prove each verb reaches that reader, prints "refused: " plus its
        // exact refusal and exits 2. This test ran about 600 verbs (15 s); the four verbs print one identical line per
        // shape (probe over the whole matrix, round 20), so the reader decides the outcome.
        foreach (var pair in fields)
        foreach (var field in pair.Value)
        foreach (var shape in new[] { "null", "wrong-type", "missing", "empty-required-string" })
        {
            if (shape == "empty-required-string" && field is not ("runId" or "toolOwner" or "phase" or "verdict" or "markdownSha256" or "source.state" or "source.buildSource" or "source.start.captureStatus" or "source.end.captureStatus")) continue;
            var path = Path.Combine(run, pair.Key);
            var json = JsonNode.Parse(snapshot[pair.Key])!.AsObject();
            var parts = field.Split('.');
            JsonNode parent = json;
            foreach (var part in parts[..^1]) parent = int.TryParse(part, out var index) ? parent[index]! : parent[part]!;
            if (shape == "missing") parent.AsObject().Remove(parts[^1]);
            else parent[parts[^1]] = shape == "null" ? null : shape == "empty-required-string" ? JsonValue.Create("") : JsonValue.Create(42);
            File.WriteAllText(path, json.ToJsonString());
            var label = $"{pair.Key}/{field}/{shape}";
            var refusal = ExpectNamedRefusal(failures, label, run, pair.Key);
            if (EndToEndShapes.Contains((pair.Key, field, shape)))
                foreach (var verb in new[] { "report", "report-json", "stop", "status" })
                    await ExpectVerbPrints(failures, label + "/" + verb, root, run, verb, refusal);
            File.WriteAllBytes(path, snapshot[pair.Key]);
        }
        foreach (var field in new[] { "outputPaths", "builds", "rows", "unlisted", "cleanupRefusals", "outputNames" })
        foreach (var variant in new[] { "null-element", "empty-element", "required-empty" })
        {
            // report, report --json and stop read these through the same reader (the end-to-end report.json shape above).
            if (variant != "null-element" && field != "outputPaths") continue;
            var path = Path.Combine(run, "report.json");
            var json = JsonNode.Parse(snapshot["report.json"])!.AsObject();
            json[field] = variant == "null-element" ? new JsonArray((JsonNode?)null)
                : variant == "empty-element" ? new JsonArray(JsonValue.Create("")) : new JsonArray();
            if (variant == "required-empty") json["outputNames"] = new JsonArray(JsonValue.Create("owned/"));
            File.WriteAllText(path, json.ToJsonString());
            ExpectNamedRefusal(failures, $"{field}/{variant}", run, "report.json");
            File.WriteAllBytes(path, snapshot["report.json"]);
        }
        failures.ShouldBeEmpty(string.Join('\n', failures));
    }

    // The shapes that also run each receipt verb end to end: one string field of report.json, one collection of state.json.
    private static readonly HashSet<(string File, string Field, string Shape)> EndToEndShapes =
        [("report.json", "runId", "null"), ("state.json", "rows", "null")];

    // The refusal the receipt verbs (report, report --json, report --merge, status, stop) print for a done run: a
    // state.json the state reader cannot read is state-receipt-unreadable; otherwise the required-receipt check's
    // refusal. Null when both accept the pair.
    private static string? SharedReceiptRefusal(string run)
    {
        var context = CheckpointCleanupDefaults.Context;
        var state = new RunStateStore(context).TryRead(Path.Combine(run, "state.json"), out _, CancellationToken.None);
        return state is null ? "state-receipt-unreadable: " + run : ReportWriter.RequiredReceiptRefusal(context, run, state);
    }

    // A malformed state.json is the state reader's refusal; a malformed report.json is the report parser's JsonException.
    // The state bytes stay as they were (the reader writes nothing).
    private static string? ExpectNamedRefusal(List<string> failures, string label, string run, string file)
    {
        var statePath = Path.Combine(run, "state.json");
        var before = File.ReadAllBytes(statePath);
        string? refusal;
        try { refusal = SharedReceiptRefusal(run); }
        catch (Exception ex) { failures.Add($"{label}: {ex.GetType().Name}: {ex.Message}"); return null; }
        var named = file == "state.json"
            ? refusal == "state-receipt-unreadable: " + run
            : refusal?.StartsWith("receipt-unreadable: JsonException: ", StringComparison.Ordinal) == true;
        if (!named) failures.Add($"{label}: reader refusal={refusal ?? "<accepted>"}");
        if (!File.ReadAllBytes(statePath).SequenceEqual(before)) failures.Add($"{label}: state changed");
        return refusal;
    }

    // The verb, run in-process over the same malformed pair, prints the reader's refusal as one "refused: " line, exits 2
    // and leaves state.json unchanged. A reader that accepted the shape (refusal null) still expects the verb to refuse.
    private static async Task ExpectVerbPrints(List<string> failures, string label, string root, string run, string verb, string? refusal)
    {
        var statePath = Path.Combine(run, "state.json");
        var before = File.ReadAllBytes(statePath);
        var output = new StringWriter();
        try
        {
            var code = await Antiphon.Checkpoints.Program.RunAsync(Args(root, run, verb), new CheckpointApp.Runtime { Output = output });
            var lines = output.ToString().Split('\n').Select(line => line.TrimEnd('\r'));
            var printed = refusal is null
                ? lines.Any(line => line.StartsWith("refused: ", StringComparison.Ordinal))
                : lines.Contains("refused: " + refusal, StringComparer.Ordinal);
            if (code != 2 || !printed)
                failures.Add($"{label}: expected exit=2 \"refused: {refusal ?? "<any>"}\", exit={code} {output}");
        }
        catch (Exception ex) { failures.Add($"{label}: {ex.GetType().Name}: {ex.Message}"); }
        if (!File.ReadAllBytes(statePath).SequenceEqual(before)) failures.Add($"{label}: state changed");
    }

    [Test]
    public async Task reused_receipt_fixture_matches_a_fresh_fixture_refusal()
    {
        var (freshRoot, freshRun) = Fixture();
        var freshNames = EntryNames(freshRun);
        freshNames.ShouldContain("report.md");
        var fresh = await StatusWithNullRunId(freshRoot, freshRun);
        fresh.Exit.ShouldBe(2);
        fresh.Output.ShouldContain("refused:");
        fresh.StateUnchanged.ShouldBeTrue();

        var (reusedRoot, reusedRun) = Fixture();
        var snapshot = Snapshot(reusedRun);
        snapshot.ContainsKey("report.md").ShouldBeTrue();
        File.WriteAllText(Path.Combine(reusedRun, "debris.txt"), "x");
        var debris = Path.Combine(reusedRun, "debris-dir");
        Directory.CreateDirectory(debris);
        File.WriteAllText(Path.Combine(debris, "nested.txt"), "y");
        File.WriteAllText(Path.Combine(reusedRun, "report.json"), "{}");
        Restore(reusedRun, snapshot);
        EntryNames(reusedRun).ShouldBe(freshNames);
        var reused = await StatusWithNullRunId(reusedRoot, reusedRun);
        reused.Exit.ShouldBe(fresh.Exit);
        reused.Output.ShouldBe(fresh.Output);
        reused.StateUnchanged.ShouldBeTrue();
    }

    // Group-110 round 12: the subject is fixture reuse (a restored receipt pair answers exactly like a fresh one), so
    // the fresh, first-reuse and second-reuse legs all run the CLI dispatch in-process (Program.RunAsync, as
    // RunReceiptCommandAsync). The out-of-process contract for each verb stays in
    // malformed_state_shape_by_verb_table_matches_documented_exits (one native child per verb). This test used 21
    // dotnet children (18 s).
    [Test]
    public async Task reused_state_fixture_matches_a_fresh_fixture_refusal()
    {
        await CompareReuse("status", json => json["rows"] = null);
        await CompareReuse("wait", json => json["rows"] = null);
        await CompareReuse("validate", json => json["rows"] = null);
        await CompareReuse("clean", json => json["rows"]![0]!["id"] = " ");
        await CompareReuse("report", json => { });
        await CompareReuse("report-merge", json => { }, "report.json");
        await CompareReuse("status", json => json["rows"]![0]!["id"] = "", "report.json");
    }

    private async Task CompareReuse(string verb, Action<JsonObject> mutate, string file = "state.json")
    {
        var (freshRoot, freshRun) = Fixture();
        var fresh = await MutatedRun(freshRoot, freshRun, verb, mutate, file);

        var (reusedRoot, reusedRun) = Fixture();
        var snapshot = Snapshot(reusedRun);
        snapshot.ContainsKey("state.json").ShouldBeTrue();
        snapshot.ContainsKey("report.md").ShouldBeTrue();
        File.WriteAllText(Path.Combine(reusedRun, "debris.txt"), "x");
        Directory.CreateDirectory(Path.Combine(reusedRun, "debris-dir"));
        File.WriteAllText(Path.Combine(Path.Combine(reusedRun, "debris-dir"), "nested.txt"), "y");
        File.WriteAllText(Path.Combine(reusedRun, "state.json"), "{}");
        Restore(reusedRun, snapshot);
        var first = await MutatedRun(reusedRoot, reusedRun, verb, mutate, file);
        Restore(reusedRun, snapshot);
        var second = await MutatedRun(reusedRoot, reusedRun, verb, mutate, file);

        first.Exit.ShouldBe(fresh.Exit, verb);
        first.Output.ShouldBe(fresh.Output, verb);
        first.Unchanged.ShouldBe(fresh.Unchanged, verb);
        second.Exit.ShouldBe(fresh.Exit, verb + "-again");
        second.Output.ShouldBe(fresh.Output, verb + "-again");
        second.Unchanged.ShouldBe(fresh.Unchanged, verb + "-again");
    }

    private static async Task<(int Exit, string Output, bool Unchanged)> MutatedRun(string root, string run, string verb, Action<JsonObject> mutate, string file)
    {
        var path = Path.Combine(run, file);
        var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        mutate(json);
        File.WriteAllText(path, json.ToJsonString());
        var before = Directory.GetFiles(run).ToDictionary(file => file, File.ReadAllBytes);
        var result = await RunReceiptCommandAsync(root, run, verb);
        var unchanged = before.All(pair => File.Exists(pair.Key) && File.ReadAllBytes(pair.Key).SequenceEqual(pair.Value));
        return (result.Exit, result.Output.Replace(root, "<root>", StringComparison.Ordinal), unchanged);
    }

    [Test]
    [Arguments("")]
    [Arguments(" \t\r\n")]
    [Arguments(null)]
    [Arguments("CP-fixture")]
    public async Task receipt_row_and_build_identities_refuse_blank_without_writing(string? identity)
    {
        var valid = identity == "CP-fixture";
        var failures = new List<string>();
        // Each entry gets its own complete receipt pair; only the selected identity changes.
        var (root, run) = Fixture();
        var snapshot = Snapshot(run);
        foreach (var receipt in new[] { "state.json", "report.json" })
        foreach (var collection in new[] { "rows", "builds" })
        foreach (var verb in new[] { "report", "report-json", "report-merge", "report-merge-json", "status", "stop", "wait", "clean", "validate" })
        {
            if (verb == "validate" && receipt == "state.json") continue; // validate accepts a report, not state.
            Restore(run, snapshot);
            var path = Path.Combine(run, receipt);
            var json = JsonNode.Parse(File.ReadAllText(path))!;
            json[collection]![0]!["id"] = identity;
            File.WriteAllText(path, json.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            var before = Directory.GetFiles(run).ToDictionary(file => file, File.ReadAllBytes);
            // Group-110 round 33: the identity refusal is decided inside Program.RunAsync, so every combination runs
            // in process except one: the empty identity's report.json/rows/validate runs as a native child, the one
            // out-of-process validate that refuses (exit 2, CHECKPOINT SOURCE INVALID). The out-of-process path of the
            // other verbs (and validate's exit 0) is malformed_state_shape_by_verb_table_matches_documented_exits, one
            // native child per verb. This test used 8 dotnet children (state.json status and report.json validate for
            // each identity); now 1.
            var native = identity == "" && (receipt, collection, verb) is ("report.json", "rows", "validate");
            var result = native ? await Child(root, run, verb) : await RunReceiptCommandAsync(root, run, verb);
            if (native && (result.Exit != 2 || !result.Output.Contains("CHECKPOINT SOURCE INVALID reason=", StringComparison.Ordinal)))
                failures.Add($"native {receipt}/{collection}/{verb}: expected exit=2 CHECKPOINT SOURCE INVALID, exit={result.Exit} {result.Output}");
            var expected = valid && verb != "clean" ? 0 : 2;
            if (result.Exit != expected)
                failures.Add($"{receipt}/{collection}/{verb}: expected={expected} exit={result.Exit} {result.Output}");
            if (!valid && !(result.Output.Contains("refused:", StringComparison.Ordinal)
                || verb == "validate" && result.Output.Contains("CHECKPOINT SOURCE INVALID reason=", StringComparison.Ordinal)))
                failures.Add($"{receipt}/{collection}/{verb}: missing named refusal: {result.Output}");
            if (!valid && verb == "clean" && !result.Output.Contains("receipt-", StringComparison.Ordinal))
                failures.Add($"{receipt}/{collection}/{verb}: refused only by cleanup policy, identity was accepted: {result.Output}");
            if (!valid)
            {
                if (!Directory.GetFiles(run).Order().SequenceEqual(before.Keys.Order()))
                    failures.Add($"{receipt}/{collection}/{verb}: file inventory changed");
                foreach (var file in before)
                    if (!File.Exists(file.Key) || !File.ReadAllBytes(file.Key).SequenceEqual(file.Value))
                        failures.Add($"{receipt}/{collection}/{verb}: bytes changed: {file.Key}");
            }
        }
        failures.ShouldBeEmpty(string.Join('\n', failures));
    }

    [Test]
    public async Task malformed_state_shape_by_verb_table_matches_documented_exits()
    {
        var failures = new List<string>();
        var (root, run) = Fixture();
        var snapshot = Snapshot(run);
        var path = Path.Combine(run, "state.json");
        foreach (var collection in new[] { "rows", "builds" })
        foreach (var shape in new[] { "null", "missing", "wrong-type", "null-element", "blank-identity" })
        {
            Restore(run, snapshot);
            var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            if (shape == "missing") json.Remove(collection);
            else if (shape == "null") json[collection] = null;
            else if (shape == "wrong-type") json[collection] = 42;
            else if (shape == "null-element") json[collection] = new JsonArray((JsonNode?)null);
            else json[collection]![0]!["id"] = " ";
            File.WriteAllText(path, json.ToJsonString());
            // Group-110 round 20 (option c): every shape is read by the state reader each verb calls first
            // (RunStateStore.TryRead). A verb's outcome depends only on whether that reader refuses and on whether the
            // refusal is an identity refusal (wait reports receipt-identity: itself and the rest as a dead executor), so
            // each shape asserts both directly. Two shapes run all nine verbs with the full exit, reason and byte
            // assertions: rows/missing as a native child per verb (the out-of-process contract for each verb) and
            // rows/blank-identity in-process (the identity refusal). This test ran 90 verbs. Round 39: one native child
            // per verb, not per report form: the report forms --json, --merge and --merge --json run in process (the same
            // dispatch after argument parsing); plain report keeps the verb's out-of-process exit.
            var state = new RunStateStore(CheckpointCleanupDefaults.Context).TryRead(path, out var refusal, CancellationToken.None);
            var identity = refusal?.Contains("receipt-identity:", StringComparison.Ordinal) == true;
            if (state is not null || refusal is null)
                failures.Add($"{collection}/{shape}: state reader accepted the shape (refusal={refusal ?? "<none>"})");
            if (identity != (shape == "blank-identity"))
                failures.Add($"{collection}/{shape}: identity refusal={identity}: {refusal}");
            if (collection != "rows" || shape is not ("missing" or "blank-identity")) continue;
            foreach (var verb in new[] { "report", "report-json", "report-merge", "report-merge-json", "status", "stop", "wait", "clean", "validate" })
            {
                Restore(run, snapshot);
                File.WriteAllText(path, json.ToJsonString());
                var before = Directory.GetFiles(run).ToDictionary(p => p, File.ReadAllBytes);
                var result = shape == "missing" && verb is not ("report-json" or "report-merge" or "report-merge-json")
                    ? await Child(root, run, verb)
                    : await RunReceiptCommandAsync(root, run, verb);
                // validate accepts report only; malformed-state wait retains the documented dead-executor exit 6.
                var expected = verb == "validate" ? 0 : verb == "wait" && !identity ? 6 : 2;
                var reason = verb == "validate" ? "CHECKPOINT SOURCE VALID"
                    : expected == 6 ? "executor died without phase=done"
                    : verb == "wait" ? "refused: " + refusal
                    : verb == "clean" ? "refused: state-receipt-unreadable"
                    : "refused: state-receipt-unreadable: " + run;
                if (result.Exit != expected || !result.Output.Contains(reason, StringComparison.Ordinal))
                    failures.Add($"{collection}/{shape}/{verb}: expected={expected} reason={reason}, exit={result.Exit} {result.Output}");
                if (expected == 2 && verb == "clean" && !result.Output.Contains("receipt-", StringComparison.Ordinal))
                    failures.Add($"{collection}/{shape}/{verb}: missing receipt refusal");
                foreach (var pair in before)
                    if (!File.Exists(pair.Key) || !File.ReadAllBytes(pair.Key).SequenceEqual(pair.Value)) failures.Add($"{collection}/{shape}/{verb}: bytes changed");
            }
        }
        failures.ShouldBeEmpty(string.Join('\n', failures));
    }

    private (string Root, string Run) Fixture()
    {
        var root = TempDir();
        var run = Path.Combine(root, "run");
        Directory.CreateDirectory(run);
        CheckpointFixtures.MarkRun(run, alive: false);
        var observation = new SourceObservation(new string('a', 40), 0, new string('1', 64), DateTimeOffset.UnixEpoch, "known");
        var source = new SourceEvidence { Start = observation, End = observation, State = "clean", BuildSource = "verified" };
        SafeWrite.Require(new RunStateStore().Write(Path.Combine(run, "state.json"), new RunState
        { RunId = "run", Phase = "done", ExitCode = 0, Source = source,
            Builds = [new BuildProgress { Id = "owned", State = "built", Slot = "granted" }],
            Rows = [new RowProgress { Id = "CP-fixture", State = "green", Slot = "granted" }] }));
        ReportWriter.WriteFiles(run, new ReportModel { RunId = "run", Commit = observation.Commit!, Source = source,
            Builds = [new ReportBuild { Id = "owned", Project = "fixture", State = "built", Slot = "granted", Source = source }],
            Rows = [new ReportRow { Id = "CP-fixture", State = "green", Source = source, Executed = 1, Passed = 1, Failed = 0, Skipped = 0,
                Line = "CHECKPOINT CP-fixture commit=" + observation.Commit + " source=" + observation.Commit
                    + " dirty=0 sourceState=clean buildSource=verified executed=1 passed=1 failed=0 skipped=0" }] });
        return (root, run);
    }

    private static Dictionary<string, byte[]> Snapshot(string run)
    {
        var snapshot = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(run))
            snapshot.Add(Path.GetFileName(file)!, File.ReadAllBytes(file));
        return snapshot;
    }

    private static void Restore(string run, IReadOnlyDictionary<string, byte[]> snapshot)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(run).ToArray())
        {
            var name = Path.GetFileName(entry)!;
            if (snapshot.ContainsKey(name) && File.Exists(entry))
                continue;
            if (Directory.Exists(entry))
                Directory.Delete(entry, recursive: true);
            else
                File.Delete(entry);
        }

        foreach (var pair in snapshot)
            File.WriteAllBytes(Path.Combine(run, pair.Key), pair.Value);
    }

    private static string[] EntryNames(string run) =>
        Directory.EnumerateFileSystemEntries(run).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray()!;

    private async Task<(int Exit, string Output, bool StateUnchanged)> StatusWithNullRunId(string root, string run)
    {
        var path = Path.Combine(run, "report.json");
        var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        json["runId"] = null;
        File.WriteAllText(path, json.ToJsonString());
        var before = File.ReadAllBytes(Path.Combine(run, "state.json"));
        var output = new StringWriter();
        var code = await Antiphon.Checkpoints.Program.RunAsync(Args(root, run, "status"), new CheckpointApp.Runtime { Output = output });
        return (code, output.ToString(), File.ReadAllBytes(Path.Combine(run, "state.json")).SequenceEqual(before));
    }

    private static string[] Args(string root, string run, string verb) =>
        verb == "validate" ? ["validate", "--evidence", Path.Combine(run, "report.json"), "--expected-source-sha", new string('a', 40), "--repo-root", root]
        : (verb.StartsWith("report", StringComparison.Ordinal)
            ? new[] { "report" }.Concat(verb.Contains("json", StringComparison.Ordinal) ? new[] { "--json" } : [])
                .Concat(verb.Contains("merge", StringComparison.Ordinal) ? new[] { "--merge" } : [])
            : new[] { verb }).Concat(new[] { "--repo-root", root, "--run", run, "--results-root", root }).ToArray();

    private static async Task<(int Exit, string Output)> RunReceiptCommandAsync(string root, string run, string verb)
    {
        using var output = new StringWriter();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var defaults = CheckpointCleanupDefaults.Context;
        var exit = await Antiphon.Checkpoints.Program.RunAsync(Args(root, run, verb), new CheckpointApp.Runtime
        {
            CleanupContext = new(defaults.Io, defaults.Git),
            CancellationToken = deadline.Token,
            Output = output,
        });
        return (exit, output.ToString());
    }

    [Test]
    [Arguments("LiveRoot")]
    [Arguments("ExitedStderr")]
    [Timeout(60_000)]
    public async Task C1233_FailurePaths(string scenario, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows())
            Skip.Test("The staged pipe fixture requires Linux process groups or Windows jobs.");

        static ProcessStartInfo Harness(string name, string directory)
        {
            var host = TestHelperOutput.PathOf("Antiphon.ScriptHarnessHost");
            // All control files are absolute. A Windows console host may retain the inherited
            // working directory briefly even after the three harness processes have exited.
            var start = new ProcessStartInfo("dotnet") { WorkingDirectory = Path.GetTempPath() };
            var nonce = Path.GetFileName(directory);
            File.WriteAllText(Path.Combine(directory, "nonce"), nonce);
            foreach (var arg in new[] { host, "-Case", name, "-ResultsDirectory", directory,
                         "-ObservationDirectory", directory, "-Nonce", nonce })
                start.ArgumentList.Add(arg);
            return start;
        }

        var control = await Child(Harness("Nonzero", TempDir())).WaitAsync(cancellationToken);
        control.Exit.ShouldBe(37, control.Output);
        control.Output.ShouldBe($"C806 stdout marker{Environment.NewLine}C806 stderr marker{Environment.NewLine}");

        var root = TempDir();
        var start = Harness(scenario, root);
        var nonce = Path.GetFileName(root);
        var probe = new ProcessIdentityProbe();
        var owner = probe.Current();
        // The harness renames each file into place, and the name is visible a moment before the rename's own handle is
        // closed. File.ReadAllText does not share deletion, so it is refused in that moment.
        string ReadPublished(string name)
        {
            using var stream = new FileStream(Path.Combine(root, name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        ProcessIdentity Identity(string role)
        {
            var fields = ReadPublished(role).Split(' ');
            if (OperatingSystem.IsWindows()) fields[0].ShouldBe(nonce);
            return owner with { Pid = int.Parse(fields[^3]), StartUtcTicks = long.Parse(OperatingSystem.IsLinux() ? fields[^1] : fields[^2]) };
        }

        bool StopIfAlive(ProcessIdentity id)
        {
            try
            {
                using var process = Process.GetProcessById(id.Pid);
                if (OperatingSystem.IsWindows()) _ = process.SafeHandle;
                if (probe.Observe(id).Verdict != ProcessVerdict.AliveSame) return false;
                process.Kill();
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return false; }
        }

        async Task AssertDeadAsync(ProcessIdentity[] identities, CancellationToken token)
        {
            var reap = Stopwatch.StartNew();
            foreach (var id in identities)
            {
                ProcessVerdict verdict;
                while ((verdict = probe.Observe(id).Verdict) == ProcessVerdict.AliveSame && reap.ElapsedMilliseconds < 30_000)
                    await Task.Delay(20, token);
                verdict.ShouldBeOneOf(ProcessVerdict.Dead, ProcessVerdict.ReusedPid);
            }
        }

        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        watchdog.CancelAfter(60_000);
        var clock = Stopwatch.StartNew();
        var call = Child(start);
        string[] roles = ["root", "child", "grandchild"];
        ProcessIdentity[] tree = [];
        try
        {
            var ready = Path.Combine(root, "ready");
            while (!File.Exists(ready) && !call.IsCompleted) await Task.Delay(20, watchdog.Token);
            ReadPublished("ready").ShouldBe(OperatingSystem.IsWindows() ? nonce + " " + scenario : scenario);
            var readyMs = clock.ElapsedMilliseconds;
            tree = roles.Select(Identity).ToArray();
            File.Move(Path.Combine(root, "nonce"), Path.Combine(root, "observed"));
            if (scenario == "LiveRoot")
            {
                // Orphan the pipe holder before the root times out so a tree walk misses it.
                StopIfAlive(tree[1]).ShouldBeTrue();
                await AssertDeadAsync([tree[1]], watchdog.Token);
                probe.Observe(tree[0]).Verdict.ShouldBe(ProcessVerdict.AliveSame);
            }
            else await AssertDeadAsync([tree[0]], watchdog.Token);
            probe.Observe(tree[2]).Verdict.ShouldBe(ProcessVerdict.AliveSame);

            var finished = await Task.WhenAny(call, Task.Delay(Timeout.Infinite, watchdog.Token));
            (finished == call).ShouldBeTrue(scenario + " waited for inherited EOF beyond the 60 s watchdog");
            var result = await call;
            var elapsedMs = clock.ElapsedMilliseconds;
            elapsedMs.ShouldBeLessThan(6_000);
            result.Exit.ShouldBe(-1, result.Output);
            result.Output.ShouldStartWith("HUNG:");
            if (OperatingSystem.IsWindows())
                foreach (var id in tree)
                    probe.Observe(id).Verdict.ShouldBeOneOf(ProcessVerdict.Dead, ProcessVerdict.ReusedPid);
            await AssertDeadAsync(tree, cancellationToken);
            Console.WriteLine($"{scenario} ready={readyMs}ms return={elapsedMs}ms deathCheck={clock.ElapsedMilliseconds - elapsedMs}ms");
        }
        catch
        {
            if (tree.Length == 0) tree = roles.Where(role => File.Exists(Path.Combine(root, role))).Select(Identity).ToArray();
            foreach (var id in tree) StopIfAlive(id);
            await call.WaitAsync(TimeSpan.FromSeconds(60));
            await AssertDeadAsync(tree, CancellationToken.None);
            throw;
        }
    }

    private static Task<(int Exit, string Output)> Child(string root, string run, string verb)
    {
        var start = new ProcessStartInfo("dotnet");
        var testAssembly = typeof(CheckpointReceiptSafetyTests).Assembly.Location;
        foreach (var arg in new[] { "exec", "--runtimeconfig", Path.ChangeExtension(testAssembly, ".runtimeconfig.json"),
            "--depsfile", Path.ChangeExtension(testAssembly, ".deps.json"), typeof(Antiphon.Checkpoints.Program).Assembly.Location }.Concat(Args(root, run, verb)))
            start.ArgumentList.Add(arg);
        return Child(start);
    }

    private static async Task<(int Exit, string Output)> Child(ProcessStartInfo start)
    {
        var launch = Stopwatch.StartNew();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            var result = await CheckpointFixtureProcess.RunAsync(start, deadline.Token);
            return (result.Exit, result.Stdout + result.Stderr);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return (-1, FormattableString.Invariant($"HUNG: four-second hard bound on exit and output drains (wall={launch.Elapsed.TotalSeconds:F3}s)"));
        }
    }

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MkFifo(string path, uint mode);
}
