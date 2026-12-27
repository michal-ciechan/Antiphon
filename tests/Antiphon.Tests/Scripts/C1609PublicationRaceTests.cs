using Antiphon.Nightly;
using Antiphon.Tests.Application;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

[Category("Unit")]
public sealed class C1609PublicationRaceTests
{
    [Test, ParallelLimiter<ProcessSpawnLimit>]
    public async Task Fleet_pushes_on_both_sides_of_fetch_do_not_restart_the_proof()
    {
        using var f = await VolumeRetirementPublicationFixture.Create();
        await f.Publish(f.U, "refs/heads/required");
        await f.Publish(f.X, "refs/heads/other");
        var fetches = 0;
        var initial = await f.WriteProof(shim: (args, _, run) =>
        {
            if (!args.Contains("fetch")) return run();
            var result = run();
            f.Git(f.Bare, "update-ref", "refs/heads/new-" + ++fetches, f.A).GetAwaiter().GetResult();
            return result;
        });
        initial.Exit.ShouldBe(0, initial.Output);
        fetches.ShouldBe(1);
        (await File.ReadAllTextAsync(initial.File)).ShouldNotContain("refs/heads/new-1");

        var renewed = await f.WriteProof([(f.U, "commit")], previous: initial.File, freshGraph: true, shim: (args, _, run) =>
        {
            if (!args.Contains("fetch")) return run();
            f.Git(f.Bare, "update-ref", "refs/heads/other", f.A).GetAwaiter().GetResult();
            var result = run();
            f.Git(f.Bare, "update-ref", "refs/heads/other", f.X).GetAwaiter().GetResult();
            fetches++;
            return result;
        });
        renewed.Exit.ShouldBe(0, renewed.Output);
        fetches.ShouldBe(2);
        (await File.ReadAllLinesAsync(renewed.File)).Skip(11).ShouldBe([f.U + "\trefs/heads/required"]);
        (await f.Git(f.Bare, "bundle", "list-heads", renewed.File + ".bundle")).ShouldBe(f.U + " refs/heads/required");
    }

    [Test, ParallelLimiter<ProcessSpawnLimit>]
    public async Task Git_deadline_is_distinct_from_origin_churn()
    {
        using var f = await VolumeRetirementPublicationFixture.Create();
        var run = await f.WriteProof(shim: (_, _, _) => throw new C1609Refusal("deadline"));
        run.Exit.ShouldBe(2);
        run.Output.Trim().ShouldMatch(@"reason=deadline: 1 attempts, [0-9]+ seconds$");
        C1609HostProof.SafeAuditDiagnosis(run.Output.Trim()).ShouldBeTrue();
    }
}
