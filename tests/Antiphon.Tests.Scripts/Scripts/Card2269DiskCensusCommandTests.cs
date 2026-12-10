using System.Text;
using Antiphon.Scripts;
using Antiphon.Tests.Application;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-2269: the read-only disk census in process. Fixture paths stay under /fixture. The IO double has no write
/// method, the probe double starts no process, and the eight methods are the whole CP-1 roster.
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
        var old = Run(EligibleTemp(49), Clear);
        Complete(old.Report).ShouldBe("complete=true");
        old.Exit.ShouldBe(0);
        Lines(old.Stdout).ShouldBe(new[] { Clone });

        var exact = Run(EligibleTemp(48), Clear);
        Complete(exact.Report).ShouldBe("complete=true");
        exact.Exit.ShouldBe(0);
        Lines(exact.Stdout).ShouldBe(new[] { Clone });

        var young = Run(EligibleTemp(47), Clear);
        young.Report.ShouldContain("refused:too_young " + Clone);
        Complete(young.Report).ShouldBe("complete=true");
        young.Exit.ShouldBe(0);
        Lines(young.Stdout).ShouldBeEmpty();

        var empty = TempRoot(CloneName);
        empty.Dir(Clone, 1654, Now);
        var unproven = Run(empty, Clear);
        unproven.Report.ShouldContain("refused:too_young " + Clone);
        Complete(unproven.Report).ShouldBe("complete=true");
        Lines(unproven.Stdout).ShouldBeEmpty();

        var wrongUid = TempRoot(CloneName);
        wrongUid.Dir(Clone, 1655, Now, "payload.txt");
        wrongUid.File(Clone + "/payload.txt", 1654, Age(49));
        var uid = Run(wrongUid, Clear);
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
            var run = Run(EligibleTemp(49), Fixed(new DiskCensusObservation { PathExisted = true, ExitCode = 0, Stdout = stdout }));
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
            new DiskCensusObservation { PathExisted = true, TimedOut = true, Stdout = "" },
            new DiskCensusObservation { PathExisted = true, ExitCode = 0, Stdout = "42 x" },
            new DiskCensusObservation { PathExisted = true, ExitCode = 0, Stdout = "0 f" },
        };
        foreach (var observation in observations)
        {
            var run = Run(EligibleTemp(49), Fixed(observation));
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
        var first = Run(worldA, Clear);
        Complete(first.Report).ShouldBe("complete=false");
        first.Exit.ShouldBe(1);
        first.Report.ShouldContain("unclassified /fixture/tmp/antiphon-rc25-abcdef12");
        Lines(first.Stdout).ShouldBeEmpty();

        var worldB = TempRoot("antiphon-0123abcd", "antiphon-abcdef01-master.sibling");
        EligibleClone(worldB, Temp + "/antiphon-abcdef01-master.sibling", 49);
        var second = Run(worldB, Clear);
        second.Report.ShouldContain("unclassified /fixture/tmp/antiphon-0123abcd");
        Lines(second.Stdout).ShouldBeEmpty();

        var worldC = TempRoot("antiphon-pty", "antiphon-abcdef01-master.sibling");
        EligibleClone(worldC, Temp + "/antiphon-abcdef01-master.sibling", 49);
        var third = Run(worldC, Clear);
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
        var run = Run(io, Clear);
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
        var run = Run(io, Clear);
        run.Report.ShouldContain("refused:symlink " + Clone);
        run.Io.Calls.ShouldAllBe(call => !call.Contains("/fixture/outside", StringComparison.Ordinal));
        Complete(run.Report).ShouldBe("complete=true");
        run.Exit.ShouldBe(0);
        run.Stdout.ShouldNotContain(Clone);
        Lines(run.Stdout).ShouldBe(new[] { sibling });

        var file = TempRoot(CloneName);
        file.File(Clone, 1654, Age(49));
        var regular = Run(file, Clear);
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
        var childCap = Run(children, Clear, limits: new DiskCensusLimits(2, DiskCensusLimits.DefaultMaxWalkedEntries, DiskCensusLimits.DefaultMaxDepth));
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
        var entryCap = Run(entries, Clear, limits: new DiskCensusLimits(DiskCensusLimits.DefaultMaxDirectChildren, 2, DiskCensusLimits.DefaultMaxDepth));
        Complete(entryCap.Report).ShouldBe("complete=false");
        entryCap.Exit.ShouldBe(1);
        Lines(entryCap.Stdout).ShouldBeEmpty();

        var deep = TempRoot(CloneName);
        deep.Dir(Clone, 1654, Now, "d1");
        deep.Dir(Clone + "/d1", 1654, Now, "d2");
        deep.Dir(Clone + "/d1/d2", 1654, Now, "old.txt");
        deep.File(Clone + "/d1/d2/old.txt", 1654, Age(49));
        var depthCap = Run(deep, Clear, limits: new DiskCensusLimits(DiskCensusLimits.DefaultMaxDirectChildren, DiskCensusLimits.DefaultMaxWalkedEntries, 2));
        Complete(depthCap.Report).ShouldBe("complete=false");
        depthCap.Exit.ShouldBe(1);
        Lines(depthCap.Stdout).ShouldBeEmpty();

        const string bad = Temp + "/antiphon-deadbeef-master.bad";
        var unreadable = TempRoot("antiphon-deadbeef-master.bad", CloneName);
        unreadable.ThrowOn(bad);
        EligibleClone(unreadable, Clone, 49);
        var stat = Run(unreadable, Clear);
        Complete(stat.Report).ShouldBe("complete=false");
        stat.Exit.ShouldBe(1);
        stat.Stdout.ShouldNotContain(bad);
        stat.Stdout.ShouldNotContain(Clone);

        DiskCensusLimits.DefaultMaxDirectChildren.ShouldBe(10000);
        DiskCensusLimits.DefaultMaxWalkedEntries.ShouldBe(100000);
        DiskCensusLimits.DefaultMaxDepth.ShouldBe(8);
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

    private static RunResult Run(CensusIo io, Func<string, DiskCensusObservation> probe, DiskCensusLimits? limits = null, IReadOnlyList<string>? proof = null)
    {
        var before = io.Snapshot();
        var stdout = new StringWriter();
        var report = new StringWriter();
        var exit = DiskCensusCommand.Execute(io, Clock, probe, 1654, limits ?? DiskCensusLimits.Production, Root, Temp, proof ?? Array.Empty<string>(), stdout, report);
        io.Snapshot().ShouldBe(before);
        var outText = stdout.ToString();
        var reportText = report.ToString();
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

        public IReadOnlyList<string> Calls => _calls;

        public void Dir(string path, int uid, DateTime mtime, params string[] childNames)
        {
            _nodes[path] = new DiskCensusNode(DiskCensusKind.Directory, uid, mtime, null);
            _children[path] = childNames;
        }

        public void File(string path, int uid, DateTime mtime) =>
            _nodes[path] = new DiskCensusNode(DiskCensusKind.File, uid, mtime, null);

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
                    .Append(node.LastWriteTimeUtc.Ticks).Append('|').Append(node.SymlinkTarget).Append('\n');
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

        public IReadOnlyList<string> ListChildren(string path)
        {
            _calls.Add("list " + path);
            return _children.TryGetValue(path, out var names) ? names : Array.Empty<string>();
        }
    }
}
