using System.Text.Json.Nodes;
using Antiphon.PtyHost.Protocol;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(30_000)]
public sealed class PtyHostAdoptionStopTests
{
    [Test]
    public async Task Missing_socket_never_stops_the_foreign_process_inside_the_liveness_window(CancellationToken ct)
    {
        await using var world = await PtyHostStrangerWorld.StartAsync(recordHostInstance: true, listen: false);
        var manifest = PtyHostManifest.TryLoad(world.ManifestPath)!;
        (manifest with { HostStartTimeUtc = manifest.HostStartTimeUtc.AddSeconds(-1) }).SaveAtomic(world.ManifestPath);
        new SystemProcessLivenessProbe().IsAlive(world.StandIn.Id, manifest.HostStartTimeUtc.AddSeconds(-1)).ShouldBeTrue();

        (await world.AdoptAsync(ct: ct)).ShouldBe(0);

        AssertSpared(world, world.SessionId, world.ManifestPath);
    }

    [Test]
    public async Task Failed_adoption_stops_the_matching_host(CancellationToken ct)
    {
        await using var world = await PtyHostStrangerWorld.StartWithHostAsync();
        var manifest = PtyHostManifest.TryLoad(world.ManifestPath)!;
        manifest.HostPid.ShouldBe(world.StandIn.Id);
        manifest.HostIdentity.ShouldNotBeNull();
        manifest.HostIdentity.Image.ShouldBe(world.StandIn.MainModule!.FileName);
        manifest.HostStartTimeUtc.ShouldNotBe(default);
        if (OperatingSystem.IsLinux())
        {
            var live = LinuxProcessIdentity.TryRead(world.StandIn.Id).ShouldNotBeNull();
            manifest.HostIdentity.LinuxStartTicks.ShouldBe(live.StartTicks);
            manifest.HostIdentity.BootId.ShouldBe(live.BootId);
            manifest.HostIdentity.PidNamespace.ShouldBe(new FileInfo("/proc/self/ns/pid").LinkTarget);
        }
        else
        {
            manifest.HostStartTimeUtc.ShouldBe(world.StandIn.StartTime.ToUniversalTime());
            Guid.Parse(manifest.HostIdentity.BootId).ShouldNotBe(Guid.Empty);
        }
        world.StandIn.HasExited.ShouldBeFalse();

        (await world.AdoptAsync(ct: ct)).ShouldBe(0);

        world.Requests.ShouldContain(nameof(StatusRequestMessage));
        world.StandIn.WaitForExit(5_000).ShouldBeTrue(world.Logger.Text);
        world.Runtime.Get(world.SessionId).Status.ShouldBe("Exited");
        File.Exists(world.ManifestPath).ShouldBeFalse();
        File.Exists(world.ManifestPath + ".unproven").ShouldBeFalse();
    }

    [Test]
    [Arguments("missing-start")]
    [Arguments("legacy")]
    [Arguments("boot")]
    [Arguments("generation")]
    [Arguments("image")]
    [Arguments("session")]
    [Arguments("namespace")]
    public async Task A_real_host_without_matching_manifest_proof_survives(string variant, CancellationToken ct)
    {
        await using var world = await PtyHostStrangerWorld.StartWithHostAsync();
        var row = JsonNode.Parse(File.ReadAllText(world.ManifestPath))!.AsObject();
        var id = world.SessionId;
        var proof = row["hostIdentity"].ShouldNotBeNull();
        switch (variant)
        {
            case "missing-start":
                row.Remove("hostStartTimeUtc").ShouldBeTrue();
                row.ContainsKey("hostStartTimeUtc").ShouldBeFalse();
                break;
            case "legacy": row.Remove("hostIdentity"); break;
            case "boot": proof["bootId"] = Guid.NewGuid().ToString(); break;
            case "generation":
                if (OperatingSystem.IsLinux()) proof["linuxStartTicks"] = 1;
                else row["hostStartTimeUtc"] = world.StandIn.StartTime.ToUniversalTime().AddSeconds(-1);
                break;
            case "image": proof["image"] = Path.Combine(world.Root, Path.GetFileName(world.StandIn.MainModule!.FileName)); break;
            case "namespace": proof["pidNamespace"] = "pid:[0]"; break;
            case "session":
                id = Guid.NewGuid();
                row["sessionId"] = id;
                // A bad pipe fails before hello, so only the host's own argv can name its session.
                row["pipeName"] = "";
                File.Delete(world.ManifestPath);
                break;
            default: throw new ArgumentException(variant);
        }
        var path = PtyHostManifest.PathFor(world.Settings.PtyHostManifestDir, id);
        File.WriteAllText(path, row.ToJsonString());

        (await world.AdoptAsync(ct: ct)).ShouldBe(0);

        AssertSpared(world, id, path);
    }

    [Test]
    public async Task An_adopted_legacy_host_gains_no_pid_kill_authority_on_timeout(CancellationToken ct)
    {
        await using var world = await PtyHostStrangerWorld.StartWithHostAsync(
            status: PtyHostStrangerWorld.StatusReplyMode.Running);
        var row = JsonNode.Parse(File.ReadAllText(world.ManifestPath))!.AsObject();
        row.Remove("hostIdentity");
        File.WriteAllText(world.ManifestPath, row.ToJsonString());
        (await world.AdoptAsync(ct: ct)).ShouldBe(1);

        await world.Runtime.KillAsync(world.SessionId, TimeSpan.Zero, ct);

        world.StandIn.HasExited.ShouldBeFalse();
        world.Logger.Text.ShouldContain("pty_host_stop_unproven");
        File.Exists(world.ManifestPath + ".unproven").ShouldBeTrue();
    }

    private static void AssertSpared(PtyHostStrangerWorld world, Guid id, string path)
    {
        world.StandIn.HasExited.ShouldBeFalse();
        world.Runtime.Get(id).Status.ShouldBe("Exited");
        world.Runtime.Get(id).ExitStopIntent.ShouldBeNull();
        world.Logger.Text.ShouldContain("pty_host_stop_unproven");
        File.Exists(path).ShouldBeFalse();
        File.Exists(path + ".unproven").ShouldBeTrue();
    }
}
