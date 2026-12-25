using Antiphon.Checkpoints;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
public sealed class RunStateStoreTests : CheckpointTestBase
{
    private const int Writes = 100;
    private const int MarkerStep = 60;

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
