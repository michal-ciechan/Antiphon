using System.Text.Json;
using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts.Nightly;

/// <summary>
/// The nightly and rc client install: npm install --no-save in place, never npm ci, verified against the lock, then
/// reused by later runs while package.json, the lock and node stay the same. The lint shares lint-client's cache.
/// </summary>
[Category("Integration")]
[NotInParallel("QualificationTimingTests")]
public sealed class NightlyClientInstallTests
{
    private static bool IsInstall(NightlyLaunch launch) =>
        launch.Arguments is { Count: > 2 } args && args[0] == "/c" && args[2] == "install";

    private static NightlyTestsResult RunClient(NightlyTestsWorld world, string name)
    {
        var logs = world.Fixture.PathOf("logs-" + name);
        Directory.CreateDirectory(logs);
        return NightlyTests.Run(world.Options(o => { o.Suites = ["client"]; o.Profile = "rc"; o.LogRoot = logs; }), world.Host(), NightlyTestsWorld.SeamedBindings());
    }

    private static JsonElement InstallRow(NightlyTestsResult result)
    {
        var builds = NightlyTestsWorld.Summary(result).GetProperty("builds");
        return builds.EnumerateArray().First(row => row.GetProperty("name").GetString() == "npm install");
    }

    /// <summary>A world whose npm install writes npm's record of installedVersion; every other launch passes.</summary>
    private static NightlyTestsWorld World(out string client, Func<string> installedVersion, int installExit = 0)
    {
        var world = NightlySelectionWorld.NpmWorld(out _, out client);
        var clientDir = client;
        var pass = NightlyTestsWorld.C487NativePass([], []);
        world.Behaviour = launch =>
        {
            if (!IsInstall(launch)) return pass(launch);
            if (installExit == 0) ClientInstallReuseTests.WriteInstalled(clientDir, installedVersion());
            return NightlyTestsWorld.Result(installExit);
        };
        return world;
    }

    [Test]
    public void A_new_checkout_installs_in_place_and_later_runs_reuse_it_until_the_lock_changes()
    {
        var installed = "1.0.0";
        using var world = World(out var client, () => installed);
        ClientInstallReuseTests.WriteClient(client);
        var cache = Path.Combine(client, "node_modules", ".tmp", "eslintcache");
        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        File.WriteAllText(cache, "stale");

        var first = RunClient(world, "first");
        var installs = world.Launcher.Launches.Where(IsInstall).ToArray();
        installs.ShouldHaveSingleItem().Arguments.Skip(2).ShouldBe(ClientInstallReuse.InstallArguments);
        world.Launcher.Launches.ShouldNotContain(l => l.Arguments.Count > 2 && l.Arguments[2] == "ci", "npm ci deletes node_modules");
        InstallRow(first).GetProperty("reused").GetBoolean().ShouldBeFalse();
        InstallRow(first).GetProperty("result").GetString().ShouldBe("pass");
        File.Exists(Path.Combine(client, "node_modules", ClientInstallReuse.StampName)).ShouldBeTrue("a verified install is stamped");
        File.Exists(cache).ShouldBeFalse("an install may change lint plugins, so the lint cache starts again");
        var lint = world.Launcher.Launches.Single(l => l.Arguments.Count > 3 && l.Arguments[2] == "run" && l.Arguments[3] == "lint");
        lint.Arguments.Skip(2).Take(8).ShouldBe(["run", "lint", "--", "--cache", "--cache-strategy", "content", "--cache-location", ClientInstallReuse.LintCache]);

        var second = RunClient(world, "second");
        world.Launcher.Launches.Count(IsInstall).ShouldBe(1, "the second run reuses node_modules");
        InstallRow(second).GetProperty("reused").GetBoolean().ShouldBeTrue();
        world.Launcher.Launches.Count(l => l.Arguments.Count > 3 && l.Arguments[3] == "build").ShouldBe(2, "a reused install still builds the client");

        ClientInstallReuseTests.WriteClient(client, "1.0.1");
        installed = "1.0.1";
        var third = RunClient(world, "third");
        world.Launcher.Launches.Count(IsInstall).ShouldBe(2, "a changed lock installs again");
        InstallRow(third).GetProperty("reused").GetBoolean().ShouldBeFalse();
        third.Reasons.ShouldNotContain("prerequisite-failed:npm install");
    }

    [Test]
    public void An_install_that_differs_from_the_lock_stops_the_prerequisites()
    {
        using var world = World(out var client, () => "9.9.9");
        ClientInstallReuseTests.WriteClient(client);

        var result = RunClient(world, "differs");
        result.Reasons.ShouldContain("prerequisite-failed:npm install");
        result.TestsPassed.ShouldBeFalse();
        InstallRow(result).GetProperty("result").GetString().ShouldBe("FAIL");
        world.Launcher.Launches.ShouldNotContain(l => l.Arguments.Count > 3 && l.Arguments[3] == "build", "the client build waits for a verified install");
        File.Exists(Path.Combine(client, "node_modules", ClientInstallReuse.StampName)).ShouldBeFalse();
    }

    [Test]
    public void A_failed_install_removes_the_old_stamp()
    {
        using var world = World(out var client, () => "1.0.0", installExit: 1);
        ClientInstallReuseTests.WriteClient(client);
        ClientInstallReuseTests.WriteInstalled(client);
        ClientInstallReuse.WriteStamp(client, "an older install");

        var result = RunClient(world, "failed");
        result.Reasons.ShouldContain("prerequisite-failed:npm install");
        File.Exists(Path.Combine(client, "node_modules", ClientInstallReuse.StampName)).ShouldBeFalse("an interrupted install is never reused");
    }
}
