using System.Reflection;
using System.Text.Json;
using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using Antiphon.Tests.Infrastructure;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
public sealed class RunStateStoreTests : CheckpointTestBase
{
    private const int Writes = 100;
    private const int MarkerStep = 60;

    [Test]
    public void sixty_rows_keep_every_transition_inside_the_evidence_budget()
    {
        // Use real appends here. VirtualCheckpointIo copies its entire file on every append.
        var root = Directory.CreateDirectory(Path.Combine(TempDir(), "run")).FullName;
        var path = Path.Combine(root, "state.json");
        var history = Path.Combine(root, "state.history.jsonl");
        var store = new RunStateStore();
        var state = new RunState { RunId = "cut", StartedAt = DateTimeOffset.UnixEpoch };
        void Publish() => store.Write(path, state).ShouldBeNull();
        Publish();
        state.Rows = Enumerable.Range(1, 60).Select(i => new RowProgress { Id = $"CP-{i}" }).ToList();
        state.Builds = state.Rows.Select(row => new BuildProgress { Id = "bin-" + row.Id }).ToList();
        Publish();
        var initial = new FileInfo(history).Length;
        var previous = initial;
        var sizes = new List<long>();
        var observation = CheckpointFixtures.CleanSource();
        foreach (var (row, build) in state.Rows.Zip(state.Builds))
        {
            build.State = "building";
            Publish();
            build.Slot = "acquiring";
            Publish();
            build.Slot = "granted";
            Publish();
            build.State = "ok";
            build.Source = new() { Start = observation, End = observation, State = "clean", BuildSource = "verified" };
            Publish();
            row.State = "running";
            row.Slot = "acquiring";
            Publish();
            row.Slot = "granted";
            Publish();
            row.State = "green";
            row.Line = $"CHECKPOINT {row.Id} source={observation.Commit} dirty=0 sourceState=clean buildSource=verified executed=1 passed=1 failed=0 skipped=0";
            row.Timings = new PhaseTimings { ProducingBuild = build.Id, TestsWallSeconds = 1 };
            Publish();
            var length = new FileInfo(history).Length;
            sizes.Add(length - previous);
            previous = length;
        }
        state.Phase = "done";
        Publish();
        var bytes = new FileInfo(history).Length;
        var measurements = $"bytes={bytes} setup={initial} row1={sizes[0]} row30={sizes[29]} row60={sizes[59]} mean={sizes.Average():F0}";
        Console.WriteLine(measurements);
        bytes.ShouldBeLessThan(1L << 20, measurements);
        EvidenceContentPolicy.RequirePack(root, CheckpointCleanupDefaults.Context.Io, _ => null, CancellationToken.None);
        var events = File.ReadLines(history).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToList();
        events.Count.ShouldBe(423);
        events[^1].GetProperty("phase").GetString().ShouldBe("done");
        events[1].GetProperty("rows").GetArrayLength().ShouldBe(60);
        events[1].GetProperty("builds").GetArrayLength().ShouldBe(60);
        for (var i = 0; i < state.Rows.Count; i++)
        {
            JsonElement Entry(int offset, string key)
            {
                var entry = events[2 + i * 7 + offset].GetProperty(key).EnumerateObject().Single();
                entry.Name.ShouldBe(i.ToString());
                return entry.Value;
            }
            Entry(0, "builds").GetProperty("state").GetString().ShouldBe("building");
            Entry(1, "builds").GetProperty("slot").GetString().ShouldBe("acquiring");
            Entry(2, "builds").GetProperty("slot").GetString().ShouldBe("granted");
            Entry(3, "builds").GetProperty("state").GetString().ShouldBe("ok");
            Entry(4, "rows").GetProperty("slot").GetString().ShouldBe("acquiring");
            Entry(5, "rows").GetProperty("slot").GetString().ShouldBe("granted");
            var completed = Entry(6, "rows");
            completed.GetProperty("state").GetString().ShouldBe("green");
            completed.GetProperty("line").GetString().ShouldBe(state.Rows[i].Line);
        }
        store.TryRead(path)!.Rows.Select(row => row.Line).ShouldBe(state.Rows.Select(row => row.Line));
    }

    [Test]
    public void history_changes_follow_the_last_successful_append_and_restart_with_a_snapshot()
    {
        var f = new HostCleanupReceiptFixture(seed: false);
        var history = Path.Combine(f.Run, "state.history.jsonl");
        var store = new RunStateStore(f.Context);
        store.Write(f.StatePath, f.State).ShouldBeNull();
        f.State.Builds[0].Source.BuildSource = "unknown";
        f.State.Rows[0].Slot = "released";
        f.State.ExitCode = null;
        store.Write(f.StatePath, f.State).ShouldBeNull();
        new RunStateStore(f.Context).Write(f.StatePath, f.State).ShouldBeNull();

        var lines = f.Io.Text(history).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.Length.ShouldBe(3);
        var delta = JsonSerializer.Deserialize<JsonElement>(lines[1]);
        delta.GetProperty("delta").GetBoolean().ShouldBeTrue();
        delta.TryGetProperty("source", out _).ShouldBeFalse();
        delta.GetProperty("builds").GetProperty("0").GetProperty("source").GetProperty("buildSource").GetString().ShouldBe("unknown");
        delta.GetProperty("rows").GetProperty("0").GetProperty("slot").GetString().ShouldBe("released");
        delta.GetProperty("exitCode").ValueKind.ShouldBe(JsonValueKind.Null);
        JsonSerializer.Deserialize<RunState>(lines[2], RunStateStore.Json)!.Rows.Single().Slot.ShouldBe("released");
    }

    [Test]
    public void an_interrupted_append_restarts_with_all_intervening_changes()
    {
        var f = new HostCleanupReceiptFixture(seed: false);
        var store = new RunStateStore(f.Context);
        store.Write(f.StatePath, f.State).ShouldBeNull();
        f.Io.Before = (operation, _) => { if (operation == "append") throw new IOException("history unavailable"); };
        f.State.Builds[0].Source.BuildSource = "unknown";
        store.Write(f.StatePath, f.State).ShouldBeNull();
        f.Io.Before = null;
        f.State.Rows[0].Slot = "released";
        store.Write(f.StatePath, f.State).ShouldBeNull();
        f.State.Nonce++;
        store.Write(f.StatePath, f.State).ShouldBeNull();
        var lines = f.Io.Text(Path.Combine(f.Run, "state.history.jsonl")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.Length.ShouldBe(3);
        var resumed = JsonSerializer.Deserialize<RunState>(lines[1], RunStateStore.Json)!;
        resumed.Builds.Single().Source.BuildSource.ShouldBe("unknown");
        resumed.Rows.Single().Slot.ShouldBe("released");
        var next = JsonSerializer.Deserialize<JsonElement>(lines[2]);
        next.GetProperty("nonce").GetInt32().ShouldBe(1);
        next.TryGetProperty("builds", out _).ShouldBeFalse();
    }

    [Test]
    public void a_new_writer_respects_the_bytes_already_in_a_legacy_history()
    {
        var f = new HostCleanupReceiptFixture();
        f.Io.Environment[EvidenceContentPolicy.FileLimitVariable] = "1";
        var history = Path.Combine(f.Run, "state.history.jsonl");
        var legacy = JsonSerializer.Serialize(f.State, new JsonSerializerOptions(RunStateStore.Json) { WriteIndented = false });
        var prefix = legacy.PadRight((1 << 20) - 101) + "\n";
        f.Io.Put(history, prefix);
        var store = new RunStateStore(f.Context);
        store.TryRead(f.StatePath)!.RunId.ShouldBe("verified-run");
        store.Write(f.StatePath, f.State).ShouldBeNull();
        f.State.Nonce++;
        store.Write(f.StatePath, f.State).ShouldBeNull();
        store.TryRead(f.StatePath)!.Nonce.ShouldBe(1);
        f.Io.Length(history).ShouldBeLessThan(1L << 20);
        var lines = f.Io.Text(history).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.Length.ShouldBe(2);
        lines[0].ShouldBe(prefix.TrimEnd('\n'));
        JsonSerializer.Deserialize<JsonElement>(lines[1]).GetProperty("historyLimitReached").GetBoolean().ShouldBeTrue();
    }

    [Test]
    public void a_torn_history_line_gets_a_line_end_before_the_next_snapshot()
    {
        var f = new HostCleanupReceiptFixture(seed: false);
        var history = Path.Combine(f.Run, "state.history.jsonl");
        f.Io.Put(history, "{\"torn\":true}");
        new RunStateStore(f.Context).Write(f.StatePath, f.State).ShouldBeNull();
        var lines = f.Io.Text(history).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.Length.ShouldBe(2);
        lines[0].ShouldBe("{\"torn\":true}");
        JsonSerializer.Deserialize<JsonElement>(lines[1]).GetProperty("runId").GetString().ShouldBe("verified-run");
    }

    [Test]
    public void history_changes_record_a_top_level_property_the_previous_snapshot_omitted()
    {
        var previous = JsonSerializer.Deserialize<JsonElement>("{\"runId\":\"a\"}");
        var current = JsonSerializer.Deserialize<JsonElement>("{\"runId\":\"a\",\"phase\":\"done\"}");
        var changes = InvokeChanges(previous, current);
        changes.ContainsKey("runId").ShouldBeFalse();
        ((JsonElement)changes["phase"]).GetString().ShouldBe("done");
    }

    private static Dictionary<string, object> InvokeChanges(JsonElement previous, JsonElement current)
    {
        var method = typeof(RunStateStore).GetMethod("Changes", BindingFlags.NonPublic | BindingFlags.Static);
        method.ShouldNotBeNull();
        return (Dictionary<string, object>)method.Invoke(null, [previous, current])!;
    }

    [Test]
    public async Task readers_never_see_a_partial_file()
    {
        var path = Path.Combine(TempDir(), "state.json");
        var store = new RunStateStore();
        var failures = 0;
        var reads = 0;
        var stop = false;
        var reader = Task.Run(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                string text;
                try
                {
                    if (!File.Exists(path))
                        continue;
                    using var stream = new FileStream(
                        path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var streamReader = new StreamReader(stream);
                    text = streamReader.ReadToEnd();
                }
                catch (IOException)
                {
                    continue;
                }

                Interlocked.Increment(ref reads);
                if (!IsComplete(text))
                    Interlocked.Increment(ref failures);
            }
        });
        try
        {
            // Group-110 round 13: 100 custody writes (was 300) over the same 60 B..6 KB size range. The reader spins on
            // the file for the whole loop, so the write count set this test's cost (13 s, 20 s CPU alone).
            for (var i = 1; i <= Writes; i++)
            {
                store.Write(path, new RunState { RunId = i.ToString(), Marker = new string('x', i * MarkerStep), Phase = "running" });
                if (i % 4 == 0)
                    await Task.Yield();
            }
        }
        finally
        {
            Volatile.Write(ref stop, true);
            await reader;
        }
        failures.ShouldBe(0);
        reads.ShouldBeGreaterThan(0);
        Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp").ShouldBeEmpty();
    }

    private static bool IsComplete(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        try
        {
            var state = System.Text.Json.JsonSerializer.Deserialize<RunState>(text, RunStateStore.Json);
            return state is not null && int.TryParse(state.RunId, out var n) && state.Marker.Length == n * MarkerStep;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }
}
