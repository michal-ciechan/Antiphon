using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class ReleaseImageProofTests
{
    private const string Line = "rc/2026-12-29";

    private static string Candidate(NightlyRunWorld world, string sha) =>
        ReleaseGateCredit.CandidateRoot(world.Releases, ReleaseGateCredit.Candidate(Line, sha).CandidateId);

    private static NightlyRunResult Launch(NightlyRunWorld world, string sha, string mode)
    {
        world.SelectionAttempts = _ => throw new NightlyRefusal("selection-reached");
        return world.Run(o =>
        {
            o.Profile = o.Trigger = "rc";
            o.Ref = Line;
            o.ReleaseRoot = world.Releases;
            o.ExpectedSha = sha;
            o.SelectionMode = mode;
            o.NoSync = true;
        });
    }

    [Test]
    [Arguments("Full", null, "missing")]
    [Arguments("Impact", "{", "invalid")]
    public void Refuses_before_start_and_preserves_previous_run(string mode, string? contents, string reason)
    {
        using var world = new NightlyRunWorld("image-admission");
        File.WriteAllText(world.LastRunPath, """{"runId":"earlier"}""");
        var candidate = Candidate(world, NightlyRunWorld.Sha);
        Directory.CreateDirectory(candidate);
        if (contents != null) File.WriteAllText(Path.Combine(candidate, "release-image-proof.json"), contents);

        var result = Launch(world, NightlyRunWorld.Sha, mode);

        result.Refusal.ShouldBe("release-image-proof-" + reason);
        result.ExitCode.ShouldBe(3);
        File.ReadAllText(world.LastRunPath).ShouldBe("""{"runId":"earlier"}""");
        world.Launcher.Launches.ShouldBeEmpty();
    }
}
