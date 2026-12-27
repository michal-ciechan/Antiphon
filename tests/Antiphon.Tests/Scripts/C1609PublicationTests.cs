using Antiphon.Nightly;
using Antiphon.Tests.Application;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

[Category("Unit")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class C1609PublicationTests
{
    [Test]
    public async Task Fleet_pushes_during_fetch_do_not_restart_or_mix_graphs()
    {
        using var f = await VolumeRetirementPublicationFixture.Create();
        await f.Publish(f.U, "refs/heads/required");
        await f.Publish(f.X, "refs/heads/other");
        await f.Git(f.Bare, "update-ref", "refs/tags/unrelated", f.A);
        var fetches = 0;
        C1609ProcessResult Push(IReadOnlyList<string> args, string cwd, Func<C1609ProcessResult> run)
        {
            var result = run();
            if (args.Contains("fetch"))
            {
                f.Git(f.Bare, "update-ref", "refs/heads/fleet-" + ++fetches, f.X).GetAwaiter().GetResult();
                if (fetches == 1) f.Git(f.Bare, "update-ref", "refs/heads/main", f.X).GetAwaiter().GetResult();
                if (fetches == 2) f.Git(f.Bare, "update-ref", "-d", "refs/tags/unrelated").GetAwaiter().GetResult();
            }
            return result;
        }

        var initial = await f.WriteProof(shim: Push);
        initial.Exit.ShouldBe(0, initial.Output);
        var rows = File.ReadAllLines(initial.File).Skip(11).ToArray();
        rows.ShouldContain(f.A + "\trefs/heads/main");
        rows.ShouldNotContain(r => r.Contains("fleet-", StringComparison.Ordinal));
        C1609HostProof.AssertBundleAdvertisement(await f.Git(f.Repo, "bundle", "list-heads", initial.File + ".bundle"), rows);

        var renewal = await f.WriteProof([(f.U, "commit")], initial.File, Push, freshGraph: true);
        renewal.Exit.ShouldBe(0, renewal.Output);
        File.ReadAllLines(renewal.File).Skip(11).ShouldBe([f.U + "\trefs/heads/required"]);
        fetches.ShouldBe(2);
        File.ReadAllText(Path.Combine(f.Root, "host-proof.log")).ShouldNotContain("reason=snapshot");
    }
}
