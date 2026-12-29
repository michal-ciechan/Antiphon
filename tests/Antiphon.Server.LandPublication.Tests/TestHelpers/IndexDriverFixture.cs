using System.Diagnostics;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;

namespace Antiphon.Tests.TestHelpers;

internal sealed class IndexDriverFixture : IBuildSlotGate
{
    internal const string Cut = "C2023";
    internal const string RequestVariable = "ANTIPHON_TEST_INDEX_STEP";
    internal sealed record Step(string Root, string Verb, string Block, int Worker);
    internal sealed record Observation(int Pid, int? Leaf, string? Temp, bool OwnedTemp, int? JournalPid,
        string? SharedCompilation, string? NodeReuseDisabled, string? UseBuildServer, string? NoBuildServer);
    internal int Releases { get; private set; }

    internal static DerivedImpactIndexRegenerator Generator(string root, string block, TimeProvider clock,
        IndexDriverFixture? slots = null) => new(slots ?? new IndexDriverFixture())
    {
        Clock = clock,
        ConfigureChild = start => ConfigurePayload(start, root, block),
    };

    internal static void ConfigurePayload(ProcessStartInfo start, string root, string block)
    {
        var step = new Step(root, start.ArgumentList[0], block, Environment.ProcessId);
        start.Environment.Remove(LandProtocolCrashWorker.Marker);
        start.Environment.Remove("ANTIPHON_C448_TEST_CONNECTION");
        start.Environment[RequestVariable] = JsonSerializer.Serialize(step);
        var assembly = typeof(IndexDriverFixture).Assembly.Location;
        start.Environment["DOTNET_STARTUP_HOOKS"] = assembly;
        start.ArgumentList.Clear();
        start.ArgumentList.Add(assembly);
    }

    internal static string Ready(string root) => Path.Combine(root, "index-ready.json");
    internal static string Children(string root) => Path.Combine(root, ".git", "antiphon", "children");
    internal static Observation Read(string root, string verb) =>
        JsonSerializer.Deserialize<Observation>(File.ReadAllText(Path.Combine(root, verb + ".json")))!;

    public Task<BuildSlotHold> AcquireAsync(string label, Action<string> report, CancellationToken ct) =>
        Task.FromResult(new BuildSlotHold(BuildSlotHoldOutcome.Granted, Guid.NewGuid(), 2, TimeSpan.Zero));

    public Task ReleaseAsync(BuildSlotHold hold, Action<string> report, CancellationToken ct)
    {
        Releases++;
        return Task.CompletedTask;
    }
}
