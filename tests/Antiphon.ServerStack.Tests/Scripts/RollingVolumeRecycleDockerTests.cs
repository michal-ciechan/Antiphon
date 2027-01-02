using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;
using Antiphon.TestSupport;

namespace Antiphon.Tests.Scripts;

[NativeLinuxOnly("C994/C1008 real Docker lifecycle qualification requires native Linux inside its owned daemon (POSIX paths and process groups).")]
[Category("Integration")]
[Category("Slow")]
[ClassDataSource<RecycleDockerEnvironment>(Shared = SharedType.PerTestSession)]
public sealed class RollingVolumeRecycleDockerTests(RecycleDockerEnvironment environment)
{
    // This shard drives up to five real Docker worlds at once. Keep the
    // unrelated shell models out of its 90-second host steps.
    [Test, NotInParallel, ParallelLimiter<ProcessSpawnLimit>]
    public Task C1008_Real_docker_comparison() =>
        RunShard(1, TestContext.Current!.Execution.CancellationToken);

    [Test, ParallelLimiter<ProcessSpawnLimit>]
    public Task C1008_Real_docker_comparison_part_2(CancellationToken token) => RunShard(2, token);

    [Test, ParallelLimiter<ProcessSpawnLimit>]
    public Task C1008_Real_docker_comparison_part_3(CancellationToken token) => RunShard(3, token);

    [Test, ParallelLimiter<ProcessSpawnLimit>]
    public Task C1008_Real_docker_comparison_part_4(CancellationToken token) => RunShard(4, token);

    private async Task RunShard(int shard, CancellationToken token)
    {
        NativeLinuxGate.Require("C994/C1008 real Docker lifecycle qualification requires native Linux inside its owned daemon (POSIX paths and process groups).");
        int[] totals = [0, 12, 8, 7, 7], baselines = [0, 4, 0, 0, 1];
        var total = totals[shard]; var baseline = baselines[shard];
        string[] worlds = shard switch
        {
            1 => ["C-absent-null", "C-default", "C-prefix-neighbours", "C-four-alreadyAbsent",
                  "C-foreign-running", "C-foreign-stopped", "B-default", "B-absent-null",
                  "B-null-session-runner", "C-null-session-runner", "B-null-state-init", "C-null-state-init"],
            2 => ["C-git-published", "C-git-linked", "C-git-detached", "C-git-bare",
                  "C-git-branch", "C-git-tag", "C-git-dirty", "C-git-uid0"],
            3 => ["C-partial-1", "C-partial-2", "C-recorded-partial-up", "C-foreign-recreated-container", "C-recreated-volume-intrusion"],
            4 => ["C-low-disk-retire", "C-previous-generation-main", "C-main-reclaim-low-budget",
                  "C-previous-generation-foreign-mount", "B-low-disk-retire", "C-wrapper-absent-host-present", "C-census-error-empty"],
            _ => throw new ArgumentOutOfRangeException(nameof(shard))
        };
        var driver = Path.Combine(DockerStackDocuments.RepoRoot, "scripts/fixtures/c1008-recycle-real-cases.mjs");
        var rows = await environment.RunAsync(shard, driver, worlds, token);
        rows.Length.ShouldBe(total);
        rows.Select(x => x!["name"]!.GetValue<string>()).Distinct().Count().ShouldBe(total);
        rows.Count(x => x!["version"]!.GetValue<string>() == "B").ShouldBe(baseline);
        rows.Count(x => x!["version"]!.GetValue<string>() == "C").ShouldBe(total-baseline);
        if (shard == 4)
        {
            rows.ShouldContain(x => x!["name"]!.GetValue<string>() == "C-previous-generation-main" && x["accepted"]!.GetValue<bool>());
            rows.ShouldContain(x => x!["name"]!.GetValue<string>() == "C-previous-generation-foreign-mount"
                && x["diagnosis"]!.GetValue<string>() == "RecycleContainerStateUnknown"
                && x["accepted"]!.GetValue<bool>() == false);
        }
    }
}
