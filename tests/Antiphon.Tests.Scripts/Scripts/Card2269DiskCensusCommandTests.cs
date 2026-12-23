using System.Text;
using Antiphon.Scripts;
using Antiphon.Tests.Application;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-2269: the read-only disk census in process. Fixture paths stay under /fixture. The IO double has no write
/// method, the probe double starts no process, and the writer must withhold every path on incomplete input.
/// </summary>
[Category("Unit")]
public sealed class Card2269DiskCensusCommandTests
{
    private const string Root = "/fixture/work";
    private const string Temp = "/fixture/tmp";
    private const string CloneName = "antiphon-0123abcd-master.suffix";
    private const string Clone = Temp + "/" + CloneName;
    private const string Evidence = "/fixture/work/evidence/task-0123abcd";

    private static readonly FakeTimeProvider Clock = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public void eligible_clone_is_listed_only_when_old_unheld_and_complete()
    {
        var old = Run(EligibleTemp(49), Clear, proof: [Clone]);
        Complete(old.Report).ShouldBe("complete=true");
        old.Exit.ShouldBe(0);
        Lines(old.Stdout).ShouldBe(new[] { Clone });

        var exact = Run(EligibleTemp(48), Clear, proof: [Clone]);
        Complete(exact.Report).ShouldBe("complete=true");
        exact.Exit.ShouldBe(0);
        Lines(exact.Stdout).ShouldBe(new[] { Clone });

        var young = Run(EligibleTemp(47), Clear, proof: [Clone]);
        young.Report.ShouldContain("refused:too_young " + Clone);
        Complete(young.Report).ShouldBe("complete=true");
        young.Exit.ShouldBe(0);
        Lines(young.Stdout).ShouldBeEmpty();

        var newer = EligibleTemp(49);
        newer.Dir(Clone, 1654, Now, "payload.txt", "nested");
        EligibleClone(newer, Clone + "/nested", 47);
        Run(newer, Clear, proof: [Clone]).Report.ShouldContain("refused:too_young " + Clone);

        var empty = TempRoot(CloneName);
        empty.Dir(Clone, 1654, Now);
        var unproven = Run(empty, Clear, proof: [Clone]);
        unproven.Report.ShouldContain("refused:too_young " + Clone);
        Complete(unproven.Report).ShouldBe("complete=true");
        Lines(unproven.Stdout).ShouldBeEmpty();

        var wrongUid = TempRoot(CloneName);
        wrongUid.Dir(Clone, 1655, Now, "payload.txt");
        wrongUid.File(Clone + "/payload.txt", 1654, Age(49));
        var uid = Run(wrongUid, Clear, proof: [Clone]);
        uid.Report.ShouldContain("refused:wrong_uid " + Clone);
        Complete(uid.Report).ShouldBe("complete=true");
        uid.Exit.ShouldBe(0);
        Lines(uid.Stdout).ShouldBeEmpty();

        var repo = DelegateScriptRunner.RepoRoot;
        var census = File.ReadAllText(Path.Combine(repo, "scripts/lib/Antiphon.Scripts/DiskCensus.cs"));
        var command = File.ReadAllText(Path.Combine(repo, "scripts/lib/Antiphon.Scripts/DiskCensusCommand.cs"));
        foreach (var token in new[] { "Directory.Delete", "File.Delete", "Directory.Move", "File.Move" })
        {
            census.ShouldNotContain(token);
            command.ShouldNotContain(token);
        }
        foreach (var token in new[] { "RunnerWorktreeRetention", "runner-retention" })
        {
            census.ShouldNotContain(token);
            command.ShouldNotContain(token);
        }
        var program = File.ReadAllText(Path.Combine(repo, "scripts/lib/Antiphon.Scripts/Program.cs"));
        program.ShouldContain("\"disk-census\"");
        program.ShouldContain("disk-census --root <dir> --temp <dir>");
    }

    [Test]
    public void a_holder_line_refuses_the_candidate()
    {
        foreach (var stdout in new[] { "42 f", "42 c" })
        {
            var run = Run(EligibleTemp(49), Fixed(new DiskCensusObservation { PathExisted = true, ExitCode = 0, Stdout = stdout }), proof: [Clone]);
            run.Report.ShouldContain("refused:holder " + Clone);
            Complete(run.Report).ShouldBe("complete=true");
            run.Exit.ShouldBe(0);
            Lines(run.Stdout).ShouldBeEmpty();
        }

        var (path, pid, mode) = DiskCensusProbe.StartArguments(Clone, 4242);
        path.ShouldBe(Clone);
        pid.ShouldBe("4242");
        mode.ShouldBe("0");
    }

    [Test]
    public void missing_probe_is_unknown_and_prints_no_delete_list()
    {
        var observations = new[]
        {
            new DiskCensusObservation { PathExisted = false, Stdout = "" },
            new DiskCensusObservation { PathExisted = true, ExitCode = 1, Stdout = "" },
            new DiskCensusObservation { PathExisted = true, Cancelled = true },
            new DiskCensusObservation { PathExisted = true, TimedOut = true, Stdout = "" },
            new DiskCensusObservation { PathExisted = true, ExitCode = 0, Stdout = "42 x" },
            new DiskCensusObservation { PathExisted = true, ExitCode = 0, Stdout = "0 f" },
        };
        foreach (var observation in observations)
        {
            var run = Run(Pair(), path => path == Clone ? Clear(path) : observation, proof: [Clone, Sibling]);
            run.Io.Probes.ShouldBe(new[] { Clone, Sibling });
            Complete(run.Report).ShouldBe("complete=false");
            run.Exit.ShouldBe(1);
            Lines(run.Stdout).ShouldBeEmpty();
            run.Stdout.ShouldNotContain(Clone);
        }
    }

    [Test]
    public void unclassified_antiphon_name_blocks_the_delete_list()
    {
        var worldA = TempRoot("antiphon-rc25-abcdef12", CloneName);
        EligibleClone(worldA, Clone, 49);
        var first = Run(worldA, Clear, proof: [Clone]);
        Complete(first.Report).ShouldBe("complete=false");
        first.Exit.ShouldBe(1);
        first.Report.ShouldContain("unclassified /fixture/tmp/antiphon-rc25-abcdef12");
        Lines(first.Stdout).ShouldBeEmpty();

        var worldB = TempRoot("antiphon-0123abcd", "antiphon-abcdef01-master.sibling");
        EligibleClone(worldB, Temp + "/antiphon-abcdef01-master.sibling", 49);
        var second = Run(worldB, Clear, proof: [Sibling]);
        second.Report.ShouldContain("unclassified /fixture/tmp/antiphon-0123abcd");
        Lines(second.Stdout).ShouldBeEmpty();

        var worldC = TempRoot("antiphon-pty", "antiphon-abcdef01-master.sibling");
        EligibleClone(worldC, Temp + "/antiphon-abcdef01-master.sibling", 49);
        var third = Run(worldC, Clear, proof: [Sibling]);
        third.Report.ShouldContain("unclassified /fixture/tmp/antiphon-pty");
        Lines(third.Stdout).ShouldBeEmpty();
    }

    [Test]
    public void known_keep_names_are_not_candidates()
    {
        var keeps = new[]
        {
            "antiphon-pwsh-cache-x",
            "antiphon-checkpoint-libgit2-noconfig-1",
            "antiphon-git-config-probe",
            "antiphon-libgit2-noconfig",
            "antiphon-pty-hosts",
            "antiphon-pty-1",
        };
        var names = keeps.Concat(new[] { CloneName, "c2152-red-wt" }).ToArray();
        var io = TempRoot(names);
        EligibleClone(io, Clone, 49);
        var run = Run(io, Clear, proof: [Clone]);
        foreach (var name in keeps)
            run.Report.ShouldContain("keep " + Temp + "/" + name);
        keeps.ToList().ForEach(name => run.Stdout.ShouldNotContain(Temp + "/" + name));
        run.Report.ShouldNotContain("c2152-red-wt");
        run.Stdout.ShouldNotContain("c2152-red-wt");
        Complete(run.Report).ShouldBe("complete=true");
        run.Exit.ShouldBe(0);
        Lines(run.Stdout).ShouldBe(new[] { Clone });
    }

    [Test]
    public void evidence_child_without_proof_is_owner_unproven()
    {
        var missing = Run(EvidenceTree(), Clear, proof: Array.Empty<string>());
        missing.Report.ShouldContain("refused:owner_unproven " + Evidence);
        Complete(missing.Report).ShouldBe("complete=true");
        missing.Exit.ShouldBe(0);
        Lines(missing.Stdout).ShouldBeEmpty();

        var prefix = Run(EvidenceTree(), Clear, proof: new[] { "/fixture/work/evidence/task-0123abc" });
        prefix.Report.ShouldContain("refused:owner_unproven " + Evidence);
        Lines(prefix.Stdout).ShouldBeEmpty();

        var slash = Run(EvidenceTree(), Clear, proof: new[] { Evidence + "/" });
        slash.Report.ShouldContain("refused:owner_unproven " + Evidence);
        Lines(slash.Stdout).ShouldBeEmpty();

        var outside = Run(EvidenceTree(), Clear, proof: new[] { "/fixture/work/retained/task-0123abcd" });
        outside.Report.ShouldContain("refused:owner_unproven " + Evidence);
        Lines(outside.Stdout).ShouldBeEmpty();

        var exact = Run(EvidenceTree(), Clear, proof: new[] { Evidence });
        Complete(exact.Report).ShouldBe("complete=true");
        exact.Exit.ShouldBe(0);
        Lines(exact.Stdout).ShouldBe(new[] { Evidence });
        exact.Report.ShouldNotContain("/fixture/work/review-evidence");
        exact.Report.ShouldNotContain("/fixture/work/code-evidence");
        exact.Report.ShouldNotContain("/fixture/work/merge-evidence");
        exact.Report.ShouldNotContain("/fixture/work/test-evidence");
    }

    [Test]
    public void a_symlink_candidate_is_refused_and_not_followed()
    {
        const string sibling = Temp + "/antiphon-abcdef01-master.sibling";
        var io = TempRoot(CloneName, "antiphon-abcdef01-master.sibling");
        io.Link(Clone, "/fixture/outside/secret");
        io.Dir("/fixture/outside/secret", 1654, Now, "secret.txt");
        io.File("/fixture/outside/secret/secret.txt", 1654, Age(49));
        EligibleClone(io, sibling, 49);
        var run = Run(io, Clear, proof: [Clone, sibling]);
        run.Report.ShouldContain("refused:symlink " + Clone);
        run.Io.Calls.ShouldAllBe(call => !call.Contains("/fixture/outside", StringComparison.Ordinal));
        Complete(run.Report).ShouldBe("complete=true");
        run.Exit.ShouldBe(0);
        run.Stdout.ShouldNotContain(Clone);
        Lines(run.Stdout).ShouldBe(new[] { sibling });

        var file = TempRoot(CloneName);
        file.File(Clone, 1654, Age(49));
        var regular = Run(file, Clear, proof: [Clone]);
        regular.Report.ShouldContain("refused:not_directory " + Clone);
        regular.Stdout.ShouldNotContain(Clone);
        Complete(regular.Report).ShouldBe("complete=true");
        regular.Exit.ShouldBe(0);
    }

    [Test]
    public void an_entry_cap_is_incomplete()
    {
        var names = new[]
        {
            "antiphon-0123abcd-master.one",
            "antiphon-0123abcd-master.two",
            "antiphon-0123abcd-master.three",
        };
        var children = TempRoot(names);
        foreach (var name in names)
            EligibleClone(children, Temp + "/" + name, 49);
        var childCap = Run(children, Clear, proof: names.Select(n => Temp + "/" + n).ToArray(), limits: new DiskCensusLimits(2, DiskCensusLimits.DefaultMaxWalkedEntries, DiskCensusLimits.DefaultMaxDepth));
        Complete(childCap.Report).ShouldBe("complete=false");
        childCap.Exit.ShouldBe(1);
        Lines(childCap.Stdout).ShouldBeEmpty();

        var entries = TempRoot(CloneName);
        entries.Dir(Clone, 1654, Now, "a.txt", "nest");
        entries.File(Clone + "/a.txt", 1654, Age(49));
        entries.Dir(Clone + "/nest", 1654, Now, "b.txt", "nest2");
        entries.File(Clone + "/nest/b.txt", 1654, Age(49));
        entries.Dir(Clone + "/nest/nest2", 1654, Now, "c.txt");
        entries.File(Clone + "/nest/nest2/c.txt", 1654, Age(49));
        var entryCap = Run(entries, Clear, proof: [Clone], limits: new DiskCensusLimits(DiskCensusLimits.DefaultMaxDirectChildren, 2, DiskCensusLimits.DefaultMaxDepth));
        Complete(entryCap.Report).ShouldBe("complete=false");
        entryCap.Exit.ShouldBe(1);
        Lines(entryCap.Stdout).ShouldBeEmpty();

        var deep = TempRoot(CloneName);
        deep.Dir(Clone, 1654, Now, "d1");
        deep.Dir(Clone + "/d1", 1654, Now, "d2");
        deep.Dir(Clone + "/d1/d2", 1654, Now, "old.txt");
        deep.File(Clone + "/d1/d2/old.txt", 1654, Age(49));
        var depthCap = Run(deep, Clear, proof: [Clone], limits: new DiskCensusLimits(DiskCensusLimits.DefaultMaxDirectChildren, DiskCensusLimits.DefaultMaxWalkedEntries, 2));
        Complete(depthCap.Report).ShouldBe("complete=false");
        depthCap.Exit.ShouldBe(1);
        Lines(depthCap.Stdout).ShouldBeEmpty();

        const string bad = Temp + "/antiphon-deadbeef-master.bad";
        var unreadable = TempRoot("antiphon-deadbeef-master.bad", CloneName);
        unreadable.ThrowOn(bad);
        EligibleClone(unreadable, Clone, 49);
        var stat = Run(unreadable, Clear, proof: [Clone]);
        Complete(stat.Report).ShouldBe("complete=false");
        stat.Exit.ShouldBe(1);
        stat.Stdout.ShouldNotContain(bad);
        stat.Stdout.ShouldNotContain(Clone);

        DiskCensusLimits.DefaultMaxDirectChildren.ShouldBe(10000);
        DiskCensusLimits.DefaultMaxWalkedEntries.ShouldBe(100000);
        DiskCensusLimits.DefaultMaxDepth.ShouldBe(16);
    }

    private const string SiblingName = "antiphon-abcdef01-master.sibling";
    private const string Sibling = Temp + "/" + SiblingName;
    private static readonly string[] HistoricalKeeps =
    [
        "antiphon-waf", "antiphon-checkpoints-baseline", "antiphon-1234abcd.Ab123456",
        "antiphon-c2554-1234abcd-Ab123456", "antiphon-c2554-r1-1234abcd-Ab123456",
        "antiphon-c2571-1234abcd.Ab123456", "antiphon-task-1234abcd-rescue-Ab123456",
        "antiphon-tests-bin.Ab123456", "antiphon-tests-bin.xYz98765",
    ];

    private static CensusIo Pair()
    {
        var io = TempRoot(CloneName, SiblingName);
        EligibleClone(io, Clone, 49);
        EligibleClone(io, Sibling, 49);
        return io;
    }

    private static void Listed(RunResult result)
    {
        result.Exit.ShouldBe(0, result.Report);
        Complete(result.Report).ShouldBe("complete=true");
        result.Stdout.ShouldBe(Clone + "\n");
    }

    private static void Veto(RunResult result, string cause)
    {
        Complete(result.Report).ShouldBe("complete=false", result.Report + result.Stdout);
        result.Exit.ShouldBe(1);
        result.Stdout.Length.ShouldBe(0);
        result.Report.ShouldContain(cause);
    }

    private static void RefusedBeforeTraversal(RunResult result, string cause)
    {
        Veto(result, cause);
        result.Report.ShouldContain("total bytes=0 ");
        result.Io.Calls.ShouldNotContain(call => call.StartsWith("list ", StringComparison.Ordinal));
        result.Io.Probes.ShouldBeEmpty();
    }

    [Test]
    public void C2269_population_limits()
    {
        var incident = EligibleTemp(49);
        incident.Stream(Temp, Enumerable.Range(0, 52657).Select(i => "other-" + i)
            .Concat(HistoricalKeeps).Append(CloneName));
        Listed(Run(incident, Clear, proof: [Clone]));

        DiskCensusLimits.DefaultMaxRaw.ShouldBe(100000);
        var raw = new DiskCensusLimits(10, 10, 16, maxRaw: 2);
        var direct = EligibleTemp(49);
        direct.Stream(Temp, [CloneName, "unrelated"]);
        Listed(Run(direct, Clear, raw, [Clone]));
        direct.Stream(Temp, [CloneName, "unrelated", "extra"]);
        Veto(Run(direct, Clear, raw, [Clone]), $"population={Temp} cause=raw count=3 cap=2");

        var two = new DiskCensusLimits(2, 2, 16);
        var boundary = TempRoot(CloneName, "antiphon-waf");
        EligibleClone(boundary, Clone, 49);
        Listed(Run(boundary, Clear, two, [Clone]));
        boundary.Stream(Temp, [CloneName, "antiphon-waf", "antiphon-pty-1"]);
        Veto(Run(boundary, Clear, two, [Clone]), "matching count=3 cap=2");

        var walk = EligibleTemp(49);
        walk.Dir(Clone, 1654, Now, "payload.txt", "second");
        walk.File(Clone + "/second", 1654, Age(49));
        Veto(Run(walk, Clear, two, [Clone]), "walk count=3 cap=2");

        static IEnumerable<string> GuardTail(params string[] names)
        {
            foreach (var name in names) yield return name;
            throw new InvalidOperationException("enumerated beyond cap");
        }
        direct.Stream(Temp, GuardTail(CloneName, "other", "extra"));
        Veto(Run(direct, Clear, raw, [Clone]), "raw count=3 cap=2");
        boundary.Stream(Temp, GuardTail(CloneName, "antiphon-waf", "antiphon-pty-1"));
        Veto(Run(boundary, Clear, two, [Clone]), "matching count=3 cap=2");
        walk.Stream(Clone, GuardTail("payload.txt", "second"));
        Veto(Run(walk, Clear, two, [Clone]), "walk count=3 cap=2");

        foreach (var depth in new[] { 14, 16, 17 })
        {
            var tree = TempRoot(CloneName);
            var dir = Clone;
            for (int i = 1; i < depth; i++)
            {
                tree.Dir(dir, 1654, Now, "d");
                dir += "/d";
            }
            EligibleClone(tree, dir, 49);
            var run = Run(tree, Clear, proof: [Clone]);
            if (depth <= 16) Listed(run);
            else Veto(run, "depth count=17 cap=16");
        }
    }

    [Test]
    public void C2269_known_keeps_and_unknown()
    {
        var io = TempRoot([CloneName, .. HistoricalKeeps]);
        EligibleClone(io, Clone, 49);
        var known = Run(io, Clear, proof: [Clone]);
        Listed(known);
        foreach (var name in HistoricalKeeps)
        {
            known.Report.ShouldContain("keep " + Temp + "/" + name);
            io.Calls.ShouldAllBe(call => !call.Contains(name, StringComparison.Ordinal));
        }
        io.Probes.ShouldBe(new[] { Clone });
        foreach (var unknown in new[] { "antiphon-new", "antiphon-tests-binxAb123456", "antiphon-waf-extra",
            "antiphon-c2571-1234ABCD.Ab123456", "antiphon-tests-bin.Ab12345é" })
        {
            var mixed = TempRoot(CloneName, unknown);
            EligibleClone(mixed, Clone, 49);
            Veto(Run(mixed, Clear, proof: [Clone]), "unclassified " + Temp + "/" + unknown);
            mixed.Probes.ShouldContain(Clone);
        }
    }

    [Test]
    public void C2269_proof_and_custody()
    {
        foreach (var proof in new[] { Array.Empty<string>(), new[] { Clone[..^1] }, new[] { Clone.ToUpperInvariant() },
            new[] { Clone + "/" }, new[] { Root + "/" + CloneName } })
        {
            var unproved = Run(EligibleTemp(49), Clear, proof: proof);
            unproved.Report.ShouldContain("refused:owner_unproven " + Clone);
            unproved.Exit.ShouldBe(0);
            unproved.Stdout.ShouldBeEmpty();
        }
        Listed(Run(EligibleTemp(49), Clear, proof: [Clone, Clone]));
        foreach (var mark in new[] { "foreign", "link", "mount", "bind", ".git", "credentials", "state", "checkout", "secrets", "pgdata", "quarantine", "recovery" })
        {
            var io = Pair();
            var path = Sibling + "/" + mark;
            io.Dir(Sibling, 1654, Now, "payload.txt", mark);
            if (mark == "foreign") io.File(path, 1655, Age(49));
            else if (mark == "link") io.Link(path, "/fixture/outside");
            else if (mark == ".git") io.File(path, 1654, Age(49));
            else EligibleClone(io, path, 49);
            if (mark is "mount" or "bind") io.Mount(path, mark == "bind");
            var kept = Run(io, Clear, proof: [Clone, Sibling]);
            io.Calls.ShouldNotContain("list " + path);
            Listed(kept);
            io.Probes.ShouldBe(new[] { Clone });
        }
    }

    [Test]
    [Arguments("debug-evidence")]
    [Arguments("retained")]
    public void C2269_overlapping_populations_refuse_before_traversal(string name)
    {
        var population = Root + "/" + name;
        var path = population + "/" + CloneName;
        var io = TempRoot(CloneName);
        io.Dir(population, 1654, Now, CloneName);
        foreach (var child in new[] { path, Clone })
        {
            io.Dir(child, 1654, Now, "payload.txt");
            io.File(child + "/payload.txt", 1654, Age(49), 7);
        }
        foreach (var temp in new[] { population, path, Root })
            RefusedBeforeTraversal(Run(io, Clear, proof: [path], temp: temp), "cause=overlapping_populations");

        // The same directory is visible at a different path, even without a mount flag.
        io.Alias(Temp, population);
        RefusedBeforeTraversal(Run(io, Clear, proof: [Clone]), "cause=overlapping_populations");
        io.Mount(Temp, bind: true);
        RefusedBeforeTraversal(Run(io, Clear, proof: [Clone]), "cause=mount");

        // A bind of a parent can expose a subdirectory with its own distinct inode.
        io.Dir(Temp + "/nested", 1654, Now);
        RefusedBeforeTraversal(Run(io, Clear, temp: Temp + "/nested"), "cause=overlapping_populations");

        var sibling = population + "-other";
        io.Dir(sibling, 1654, Now);
        var separate = Run(io, Clear, proof: [path], temp: sibling);
        separate.Exit.ShouldBe(0);
        separate.Report.ShouldContain($"refused:report_only {path} bytes=7");
        separate.Report.ShouldContain("total bytes=7 ");
        separate.Stdout.ShouldBeEmpty();
    }

    [Test]
    public void C2269_report_only_and_partial_failures()
    {
        const string debug = Root + "/debug-evidence/task-0123abcd";
        const string retained = Root + "/retained/0123abcd0123abcd0123abcd0123abcd";
        var io = TempRoot("antiphon-1f38be41-master", "antiphon-36404b5a-s1-MMedzmA0");
        foreach (var path in new[] { debug, retained, Root + "/evidence/irregular" })
        {
            io.Dir(Path.GetDirectoryName(path)!.Replace('\\', '/'), 1654, Now, Path.GetFileName(path));
            EligibleClone(io, path, 49);
        }
        io.Dir(debug, 1654, Now, "payload.txt", "nested");
        io.File(debug + "/payload.txt", 1654, Age(49), 3);
        io.Dir(debug + "/nested", 1654, Now, "x");
        io.File(debug + "/nested/x", 1654, Age(49), 5);
        io.File(retained + "/payload.txt", 1654, Age(49), 7);
        io.File(Root + "/evidence/irregular/payload.txt", 1654, Age(49), 11);
        const string master = Temp + "/antiphon-1f38be41-master", stage = Temp + "/antiphon-36404b5a-s1-MMedzmA0";
        EligibleClone(io, master, 49);
        EligibleClone(io, stage, 49);
        io.File(master + "/payload.txt", 1654, Age(49), 13);
        io.File(stage + "/payload.txt", 1654, Age(49), 17);
        var run = Run(io, Clear, proof: [debug, retained]);
        run.Stdout.ShouldBeEmpty();
        run.Report.ShouldContain("population=" + Root + "/debug-evidence");
        run.Report.ShouldContain("population=" + Root + "/retained");
        run.Exit.ShouldBe(0);
        run.Report.ShouldContain($"population={Root}/debug-evidence bytes=8 measured=1 skipped=0 incomplete=0");
        run.Report.ShouldContain($"population={Root}/retained bytes=7");
        run.Report.ShouldContain($"population={Root}/evidence bytes=11 measured=1 skipped=0 incomplete=0 unattributed=1 unattributedBytes=11");
        run.Report.ShouldContain($"population={Temp} bytes=30");
        run.Report.ShouldContain($"refused:owner_unproven {master} bytes=13");
        run.Report.ShouldContain($"refused:owner_unproven {stage} bytes=17");
        run.Report.ShouldContain("total bytes=56 ");
        io.Probes.ShouldBeEmpty();
        var protectedTree = Pair();
        protectedTree.Dir(Sibling, 1654, Now, ".git");
        EligibleClone(protectedTree, Sibling + "/.git", 49);
        var resultWithGit = Run(protectedTree, Clear, proof: [Clone, Sibling]);
        Listed(resultWithGit);
        protectedTree.Calls.ShouldNotContain("list " + Sibling + "/.git");
        resultWithGit.Report.ShouldContain("measured=1 skipped=1 incomplete=0");
        resultWithGit.Report.ShouldContain("skippedContent=unmeasured");
        DiskCensusCommand.Run(["disk-census", "--bad-option"]).ShouldBe(2);

        Listed(Run(EligibleTemp(49), Clear, proof: [Clone]));
        foreach (var fault in new[] { "stat", "link", "file", "mount", "identity" })
        {
            var bad = EligibleTemp(49);
            if (fault == "stat") bad.ThrowOn(Root + "/review-evidence");
            if (fault == "link") bad.Link(Root + "/evidence", "/fixture/outside");
            if (fault == "file") bad.File(Root + "/evidence", 1654, Age(49));
            if (fault == "mount") bad.Mount(Root + "/retained", bind: true);
            if (fault == "identity") bad.UnknownIdentity(Root + "/retained");
            RefusedBeforeTraversal(Run(bad, Clear, proof: [Clone]), fault switch
            {
                "stat" => "cause=IOException",
                "mount" => "cause=mount",
                _ => "cause=invalid_root",
            });
        }
        foreach (var fault in new[] { "iterator", "stat", "probe", "control" })
        {
            var bad = EligibleTemp(49);
            if (fault == "iterator") bad.Stream(Temp, LateFailure());
            if (fault == "stat")
            {
                bad.Dir(Root + "/evidence", 1654, Now, "task-0123abcd");
                bad.ThrowOn(Evidence);
            }
            if (fault == "probe") bad = Pair();
            if (fault == "control")
            {
                bad.Stream(Temp, [CloneName, SiblingName + "\nunsafe"]);
                EligibleClone(bad, Sibling + "\nunsafe", 49);
            }
            var result = Run(bad, p => p == Sibling ? new() { PathExisted = true, Stdout = "42 x" } : Clear(p),
                proof: [Clone, Sibling]);
            Veto(result, "incomplete");
            bad.Probes.ShouldContain(Clone);
            if (fault == "control")
            {
                result.Report.ShouldContain("cause=unsafe_name");
                result.Report.ShouldContain("measured=1 skipped=0 incomplete=1");
                result.Report.ShouldNotContain(Sibling + "\nunsafe");
            }
        }

        static IEnumerable<string> LateFailure()
        {
            yield return CloneName;
            throw new IOException("late failure");
        }
    }

    private static DateTime Age(int hours) => Now.AddHours(-hours);

    private static DiskCensusObservation Clear(string path) => new() { PathExisted = true, ExitCode = 0, Stdout = "" };

    private static Func<string, DiskCensusObservation> Fixed(DiskCensusObservation observation) => _ => observation;

    private static CensusIo TempRoot(params string[] names)
    {
        var io = new CensusIo();
        io.Dir(Temp, 1654, Now, names);
        return io;
    }

    private static CensusIo EligibleTemp(int hours)
    {
        var io = TempRoot(CloneName);
        EligibleClone(io, Clone, hours);
        return io;
    }

    private static void EligibleClone(CensusIo io, string path, int hours, int directoryUid = 1654)
    {
        io.Dir(path, directoryUid, Now, "payload.txt");
        io.File(path + "/payload.txt", 1654, Age(hours));
    }

    private static CensusIo EvidenceTree()
    {
        var io = new CensusIo();
        io.Dir(Temp, 1654, Now);
        io.Dir("/fixture/work/evidence", 1654, Now, "task-0123abcd");
        io.Dir(Evidence, 1654, Now, "payload.txt");
        io.File(Evidence + "/payload.txt", 1654, Age(49));
        return io;
    }

    private static RunResult Run(CensusIo io, Func<string, DiskCensusObservation> probe, DiskCensusLimits? limits = null,
        IReadOnlyList<string>? proof = null, string temp = Temp)
    {
        var before = io.Snapshot();
        var stdout = new StringWriter();
        var report = new StringWriter();
        var exit = DiskCensusCommand.Execute(io, Clock, path => { io.Probes.Add(path); return probe(path); }, 1654, limits ?? DiskCensusLimits.Production, Root, temp, proof ?? Array.Empty<string>(), stdout, report);
        io.Snapshot().ShouldBe(before);
        var outText = stdout.ToString();
        var reportText = report.ToString();
        if (exit == 1) outText.Length.ShouldBe(0);
        outText.ShouldNotContain("\r");
        reportText.ShouldNotContain("\r");
        return new RunResult(exit, outText, reportText, io);
    }

    private static string Complete(string report)
    {
        var text = report.EndsWith('\n') ? report[..^1] : report;
        var split = text.Split('\n');
        return split[0];
    }

    private static string[] Lines(string text)
    {
        if (text.EndsWith('\n')) text = text[..^1];
        if (text.Length == 0) return Array.Empty<string>();
        return text.Split('\n');
    }

    private sealed record RunResult(int Exit, string Stdout, string Report, CensusIo Io);

    private sealed class CensusIo : DiskCensusIo
    {
        private readonly Dictionary<string, DiskCensusNode> _nodes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string[]> _children = new(StringComparer.Ordinal);
        private readonly List<string> _calls = new();
        private string? _throwOn;
        private ulong _inode;

        private readonly Dictionary<string, IEnumerable<string>> _streams = new();
        public void Stream(string path, IEnumerable<string> names) => _streams[path] = names;
        public List<string> Probes { get; } = [];
        public IReadOnlyList<string> Calls => _calls;

        public void Dir(string path, int uid, DateTime mtime, params string[] childNames)
        {
            _nodes[path] = new DiskCensusNode(DiskCensusKind.Directory, uid, mtime, null) { Inode = ++_inode };
            _children[path] = childNames;
        }

        public CensusIo()
        {
            Dir("/fixture", 1654, Now);
            Dir(Root, 1654, Now);
        }

        public void Alias(string path, string target) => _nodes[path] =
            new(DiskCensusKind.Directory, 1654, Now, null, device: _nodes[target].Device) { Inode = _nodes[target].Inode };

        public void UnknownIdentity(string path) => _nodes[path] = new(DiskCensusKind.Directory, 1654, Now, null);

        public void Mount(string path, bool bind) => _nodes[path] =
            new(DiskCensusKind.Directory, 1654, Now, null, device: bind ? 0UL : 2UL) { Inode = ++_inode, MountPoint = bind };

        public void File(string path, int uid, DateTime mtime, long size = 0) =>
            _nodes[path] = new DiskCensusNode(DiskCensusKind.File, uid, mtime, null, size);

        public void Link(string path, string target) =>
            _nodes[path] = new DiskCensusNode(DiskCensusKind.Symlink, 0, default, target);

        public void ThrowOn(string path) => _throwOn = path;

        public string Snapshot()
        {
            var builder = new StringBuilder();
            foreach (var key in _nodes.Keys.OrderBy(item => item, StringComparer.Ordinal))
            {
                var node = _nodes[key];
                builder.Append(key).Append('|').Append(node.Kind).Append('|').Append(node.Uid).Append('|')
                    .Append(node.MountPoint).Append('|').Append(node.Device).Append('|').Append(node.Inode).Append('|')
                    .Append(node.Size).Append('|').Append(node.LastWriteTimeUtc.Ticks).Append('|').Append(node.SymlinkTarget).Append('\n');
            }
            foreach (var key in _children.Keys.OrderBy(item => item, StringComparer.Ordinal))
                builder.Append(key).Append('>').Append(string.Join(",", _children[key])).Append('\n');
            return builder.ToString();
        }

        public DiskCensusNode Stat(string path)
        {
            _calls.Add("stat " + path);
            if (_throwOn is not null && string.Equals(path, _throwOn, StringComparison.Ordinal))
                throw new IOException("unreadable");
            return _nodes.TryGetValue(path, out var node)
                ? node
                : new DiskCensusNode(DiskCensusKind.Absent, 0, default, null);
        }

        public IEnumerable<string> ListChildren(string path)
        {
            _calls.Add("list " + path);
            if (_streams.TryGetValue(path, out var source)) return source;
            return _children.TryGetValue(path, out var names) ? names : Array.Empty<string>();
        }
    }
}
