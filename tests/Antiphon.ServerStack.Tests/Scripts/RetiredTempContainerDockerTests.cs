using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;
using Antiphon.TestSupport;

namespace Antiphon.Tests.Scripts;

[NativeLinuxOnly("C994/C1008 real Docker lifecycle qualification requires native Linux inside its owned daemon (POSIX paths and process groups).")]
[Category("Integration")]
[Category("Slow")]
[ClassDataSource<RecycleDockerEnvironment>(Shared = SharedType.PerTestSession)]
public sealed class RetiredTempContainerDockerTests(RecycleDockerEnvironment environment)
{
    [Test, ParallelLimiter<ProcessSpawnLimit>]
    public Task C994_Real_retired_temp_lifecycle(CancellationToken token) => RunShard(1, token);

    [Test, ParallelLimiter<ProcessSpawnLimit>]
    public Task C994_Real_retired_temp_lifecycle_part_2(CancellationToken token) => RunShard(2, token);

    private async Task RunShard(int shard, CancellationToken token)
    {
        NativeLinuxGate.Require("C994/C1008 real Docker lifecycle qualification requires native Linux inside its owned daemon (POSIX paths and process groups).");
        var total = shard == 1 ? 4 : 6; var baseline = shard == 1 ? 1 : 0;
        string[] worlds = shard == 1 ? ["RD-2", "RD-1"] : ["RD-5", "RD-7", "RD-8", "RD-9", "RD-6", "RD-10"];
        var results = await environment.RunAsync(shard, true, worlds, token);
        var rows = results.OrderBy(row => int.Parse(row["name"]!.GetValue<string>()[3..], System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        rows.Length.ShouldBe(total);
        rows.Select(x => x!["name"]!.GetValue<string>()).Distinct().Count().ShouldBe(total);
        rows.Count(x => x!["version"]!.GetValue<string>() == "B").ShouldBe(baseline);
        rows.Count(x => x!["version"]!.GetValue<string>() == "C").ShouldBe(total-baseline);
        rows.Select(x => x!["name"]!.GetValue<string>()).ShouldBe(Enumerable.Range(shard == 1 ? 1 : 5, total).Select(i=>"RD-"+i), "c994-real-effects: exact RD roster");
    }
}
