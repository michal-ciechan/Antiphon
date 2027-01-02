using Antiphon.Nightly;
using Antiphon.Tests.Application;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

[Category("Unit")]
public sealed class C1609PublicationRaceTests
{
    // One set of advertisements for the desktop reader and the Bash proof consumer.
    internal static IEnumerable<(string Text, string Verdict)> Advertisements()
    {
        var oid = new string('1', 40);
        var head = oid + "\trefs/heads/main";
        var body = new string('A', 19);
        var salvage = $"refs/antiphon/salvage/{Guid.Empty}/";
        var rows = new (string Ref, string? Rule)[]
        {
            ("refs/heads/fix/card-2867-signin-live-token", null),
            ("refs/heads/password-secret", null),
            ("refs/tags/ghp_" + body + "-more", null),
            ("refs/heads/gho_" + body + "_more", null),
            ("refs/heads/github_pat_" + body, null),
            ("refs/heads/é-GhP_" + body + "0", "credential-like"),
            ("refs/heads/gho_" + body + "z", "credential-like"),
            ("refs/tags/ghu_" + body + "Z^{}", "credential-like"),
            ("refs/heads/ghs_" + body + "00", "credential-like"),
            ("refs/heads/ghr_" + body + "0", "credential-like"),
            ("refs/heads/GitHub_PAT_" + body + "_", "credential-like"),
            ("refs/heads/main", "twice"),
            ("refs/heads/space here", "format"),
            ("refs/remotes/origin/main", "ref-kind"),
            (salvage + oid, null),
            (salvage + new string('2', 40), "salvage-object")
        };
        foreach (var (reference, rule) in rows)
        {
            var line = oid + "\t" + reference;
            yield return ($"{head}\n{line}\n", rule == null ? "pass" :
                $"advertisement rule={rule} line=2 length={System.Text.Encoding.UTF8.GetByteCount(line)}");
        }
        yield return (oid + "\trefs/tags/only\n", "advertisement rule=no-head line=0 length=0");
    }

    [Test]
    public void C2953_Desktop_classifies_advertisements_without_disclosing_lines()
    {
        var examples = Advertisements().ToArray();
        var actual = examples.Select(example =>
        {
            try
            {
                var rows = C1609HostProof.ReadAdvertisement(example.Text);
                rows.ShouldBe(example.Text.TrimEnd('\n').Split('\n').Order(StringComparer.Ordinal));
                return "pass";
            }
            catch (C1609Refusal e) { return e.Message; }
        }).ToArray();
        actual.ShouldBe(examples.Select(e => e.Verdict));
    }

    [Test]
    public void Large_or_pattern_queries_keep_the_full_origin_read()
    {
        const string origin = VolumeRetirementPublicationFixture.Origin;
        var names = Enumerable.Range(0, 129).Select(i => "refs/heads/task-" + i).ToArray();
        var full = new[] { "ls-remote", origin, "refs/heads/*", "refs/tags/*", "refs/antiphon/salvage/*" };
        C1609HostProof.LiveQuery(origin, names.Take(128)).Skip(2).ShouldBe(names.Take(128));
        C1609HostProof.LiveQuery(origin, names).ShouldBe(full);
        C1609HostProof.LiveQuery(origin, ["refs/tags/" + new string('a', 8192)]).ShouldBe(full);
        C1609HostProof.LiveQuery(origin, ["refs/heads/a*"]).ShouldBe(full);
    }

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

        var fetched = "";
        var renewed = await f.WriteProof([(f.U, "commit")], previous: initial.File, freshGraph: true, shim: (args, scratch, run) =>
        {
            if (!args.Contains("fetch")) return run();
            f.Git(f.Bare, "update-ref", "refs/heads/other", f.A).GetAwaiter().GetResult();
            var result = run();
            fetched = f.Git(scratch, "for-each-ref", "--format=%(refname)").GetAwaiter().GetResult();
            f.Git(f.Bare, "update-ref", "refs/heads/other", f.X).GetAwaiter().GetResult();
            fetches++;
            return result;
        });
        renewed.Exit.ShouldBe(0, renewed.Output);
        fetches.ShouldBe(2);
        fetched.ShouldBe("refs/heads/required");
        (await File.ReadAllLinesAsync(renewed.File)).Skip(11).ShouldBe([f.U + "\trefs/heads/required"]);
        (await f.Git(f.Bare, "bundle", "list-heads", renewed.File + ".bundle")).ShouldBe(f.U + " refs/heads/required");
    }

    [Test, ParallelLimiter<ProcessSpawnLimit>]
    public async Task Git_deadline_is_distinct_from_origin_churn()
    {
        using var f = await VolumeRetirementPublicationFixture.Create();
        var run = await f.WriteProof(shim: (_, _, _) => throw new C1609Refusal("deadline"));
        run.Exit.ShouldBe(2);
        run.Output.Trim().ShouldMatch(@"reason=deadline: 1 attempt, [0-9]+ seconds$");
        C1609HostProof.SafeAuditDiagnosis(run.Output.Trim()).ShouldBeTrue();
    }

    [Test, ParallelLimiter<ProcessSpawnLimit>]
    public async Task Live_query_names_the_branch_and_unpeeled_tag_and_detects_the_last_head_disappearing()
    {
        using var f = await VolumeRetirementPublicationFixture.Create();
        await f.Git(f.Repo, "tag", "-a", "v1", "-m", "release");
        await f.Publish("refs/tags/v1", "refs/tags/v1");
        var proof = await f.WriteProof();
        proof.Exit.ShouldBe(0, proof.Output);
        var patterns = new List<string>();
        var live = await f.WriteProof(previous: proof.File, finalCheck: true, shim: (args, _, run) =>
        {
            patterns.AddRange(args.SkipWhile(a => a != "ls-remote").Skip(2));
            return run();
        });
        live.Exit.ShouldBe(0, live.Output);
        patterns.Order().ShouldBe(["refs/heads/main", "refs/tags/v1"]);
        await f.Git(f.Bare, "update-ref", "-d", "refs/heads/main");
        var refused = await f.WriteProof(previous: proof.File, finalCheck: true);
        refused.Exit.ShouldBe(2);
        refused.Output.ShouldContain("ref=refs/heads/main old=" + f.A + " new=deleted");
    }
}
