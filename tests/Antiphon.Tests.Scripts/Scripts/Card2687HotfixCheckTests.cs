using System.Text;
using Antiphon.Nightly;
using Antiphon.Scripts;
using Antiphon.Tests.Scripts.Nightly;
using Antiphon.Tests.TestHelpers;
using LibGit2Sharp;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-2687: hotfix-check compares a fix commit with a candidate picked onto the running build. V-1 reads a real
/// fixture repository through the production reader; every other method feeds scripted diff-tree output through the
/// same command boundary. Each refusal asserts its exit, its reason and that no success record was written.
/// </summary>
[Category("Integration")]
public sealed class Card2687HotfixCheckTests
{
    private const string Repo = "/fixture/repository";
    private static readonly string R = Sha("1a");
    private static readonly string P = Sha("2b");
    private static readonly string F = Sha("3c");
    private static readonly string H = Sha("4d");
    private static readonly string X = Sha("5e");
    private static readonly string Foreign = Sha("6f");
    private static readonly string P2 = Sha("7a");
    private static readonly string A1 = Sha("a1");
    private static readonly string A2 = Sha("a2");
    private static readonly string B1 = Sha("b1");
    private static readonly string B2 = Sha("b2");
    private static readonly string C1 = Sha("c1");
    private static readonly string C2 = Sha("c2");
    private static readonly string Zero = new('0', 40);

    private const string InterfacePath = "server/Application/Interfaces/IAgentSessionStore.cs";
    private const string ServicePath = "server/Application/Services/AgentSessionService.cs";
    private const string StorePath = "server/Infrastructure/Data/AgentSessionStore.cs";

    private static readonly string Body = Edit(ServicePath, A1, A2) + Edit(StorePath, B1, B2);

    [Test]
    [ParallelLimiter<GitProcessSpawnLimit>]
    public void ExactServerPick()
    {
        using var fixture = NightlyFixture.Create("c2687-hotfix");
        var root = fixture.PathOf("repository with spaces");
        using var repository = new Repository(Repository.Init(root));
        repository.Refs.UpdateTarget("HEAD", "refs/heads/main");
        repository.Config.Set("core.autocrlf", false);

        string r, p, f, h, s;
        using (TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "create hotfix fixture repository"))
        {
            Put(root, InterfacePath, "interface old");
            Put(root, ServicePath, "service old");
            Put(root, StorePath, "store old");
            Put(root, "server/Migrations/.gitkeep", "");
            r = Commit(repository);
            Put(root, "server/Migrations/20261201000000_Unrelated.cs", "unrelated migration");
            p = Commit(repository);
            Fixed(root);
            f = Commit(repository);
            Commands.Checkout(repository, repository.Lookup<Commit>(r));
            Fixed(root);
            h = Commit(repository);
            Commands.Checkout(repository, repository.Lookup<Commit>(r));
            Fixed(root);
            Put(root, "server/Migrations/20261202000000_Extra.cs", "extra migration");
            s = Commit(repository);
        }

        var pick = Check(HotfixCheckCommand.ReadCommit, Args(r, f, h, root));
        pick.Exit.ShouldBe(0, pick.Error);
        pick.Error.ShouldBeEmpty();
        var fields = Success(pick.Output);
        fields["running"].ShouldBe(r);
        fields["fix"].ShouldBe(f);
        fields["fix-parent"].ShouldBe(p);
        fields["candidate"].ShouldBe(h);
        fields["count"].ShouldBe("3");
        fields["scope"].ShouldBe("source-equality");
        fields["paths"].ShouldBe(InterfacePath + ";" + ServicePath + ";" + StorePath);

        var sibling = Check(HotfixCheckCommand.ReadCommit, Args(r, f, s, root));
        Refused(sibling, 1, "difference");

        static void Fixed(string root)
        {
            Put(root, InterfacePath, "interface new");
            Put(root, ServicePath, "service new");
            Put(root, StorePath, "store new");
        }
    }

    [Test]
    public void RequiresFullPins()
    {
        string[][] cases =
        [
            ["--repository", Repo, "--running", R, "--fix", F],
            ["--running", R, "--fix", F, "--candidate", H],
            [.. Args(), "--fix", F],
            [.. Args(), "--execute"],
            Args(running: R[..39]),
            Args(running: R + "1"),
            Args(fix: F.ToUpperInvariant()),
            Args(candidate: Sha("4g")),
        ];
        foreach (var args in cases)
        {
            var git = Scripted.Valid();
            var result = Check(git.Read, args);
            git.Log.ShouldBeEmpty(string.Join(" ", args));
            Refused(result, 2, "usage");
        }
    }

    [Test]
    public void BindsBothReads()
    {
        var control = Scripted.Valid();
        var ok = Check(control.Read, Args());
        ok.Exit.ShouldBe(0, ok.Error);
        control.Log.ShouldBe(new[] { Repo + " " + F, Repo + " " + H });
        Success(ok.Output)["candidate"].ShouldBe(H);

        var foreignFix = Scripted.Valid();
        foreignFix.Fix = Foreign + " " + P + "\n" + Body;
        Refused(Check(foreignFix.Read, Args()), 1, "identity");

        var foreignCandidate = Scripted.Valid();
        foreignCandidate.Candidate = Foreign + " " + R + "\n" + Body;
        Refused(Check(foreignCandidate.Read, Args()), 1, "identity");

        var failed = Scripted.Valid();
        failed.FixFailure = new TestSelectionRefusal("git-read-failed:diff-tree:128");
        var failedResult = Check(failed.Read, Args());
        failed.Log.ShouldBe(new[] { Repo + " " + F });
        Refused(failedResult, 1, "git-unverifiable");

        var timedOut = Scripted.Valid();
        timedOut.CandidateFailure = new TestSelectionRefusal("git-read-failed:diff-tree:-1");
        Refused(Check(timedOut.Read, Args()), 1, "git-unverifiable");

        var empty = Scripted.Valid();
        empty.Fix = "";
        Refused(Check(empty.Read, Args()), 1, "git-unverifiable");
    }

    [Test]
    public void SingleSourceParent()
    {
        foreach (var header in new[] { F + " ", F + " " + P + " " + P2 })
        {
            var git = Scripted.Valid();
            git.Fix = header + "\n" + Body;
            Refused(Check(git.Read, Args()), 1, "fix-parent");
        }
    }

    [Test]
    public void OnlyChildOfRunning()
    {
        foreach (var header in new[] { H + " " + X, H + " " + R + " " + X })
        {
            var git = Scripted.Valid();
            git.Candidate = header + "\n" + Body;
            Refused(Check(git.Read, Args()), 1, "candidate-parent");
        }
    }

    [Test]
    public void MatchesAllBlobs()
    {
        string[] bodies =
        [
            Body + Edit("server/Application/Services/AdvisoryChangePolicy.cs", C1, C2),
            Edit(ServicePath, A1, A2),
            Edit(ServicePath, A1, A2) + Edit(StorePath, B1, C2),
            Edit(ServicePath, A1, A2) + Edit(StorePath, C1, B2),
            Edit(ServicePath, A1, A2) + Edit("server/Infrastructure/Data/OtherStore.cs", B1, B2),
            Edit(ServicePath, A1, A2) + Record("100644", "100755", B1, B2, "M", StorePath),
        ];
        foreach (var body in bodies)
        {
            var git = Scripted.Valid();
            git.Candidate = H + " " + R + "\n" + body;
            Refused(Check(git.Read, Args()), 1, "difference");
        }
    }

    [Test]
    public void CompleteRecords()
    {
        string[] bodies =
        [
            "",
            ":100644 100644 " + A1 + " " + A2 + " M\0",
            Edit(ServicePath, A1, A2) + ":100644 100644 " + B1 + " " + B2 + " M\0" + StorePath,
            Record("100644", "100644", A1[..39], A2, "M", ServicePath),
        ];
        foreach (var body in bodies)
            Refused(Check(Scripted.With(body).Read, Args()), 1, "framing");
    }

    [Test]
    public void RegularEditsOnly()
    {
        string[] bodies =
        [
            Record("000000", "100644", Zero, A2, "A", ServicePath),
            Record("100644", "000000", A1, Zero, "D", ServicePath),
            Record("100644", "120000", A1, A2, "T", ServicePath),
            Record("100644", "100755", A1, A2, "M", ServicePath),
            Record("120000", "120000", A1, A2, "M", ServicePath),
            Record("100644", "100644", A1, A1, "M", ServicePath),
        ];
        foreach (var body in bodies)
            Refused(Check(Scripted.With(body).Read, Args()), 1, "edit");
    }

    [Test]
    public void ServerFilesOnly()
    {
        string[] paths =
        [
            "server/Migrations/AppDbContextModelSnapshot.cs",
            "server/Migrations/20261128220532_Baseline.cs",
            "server/Domain/Agents/RunnerBindingInvalidation.cs",
            "src/Antiphon.SessionRunner/Program.cs",
            "src/Antiphon.SessionRunner.Contracts/ProcessStopIntentDto.cs",
            "server/Api/Endpoints/AfterMergeEndpoints.cs",
            "server/Program.cs",
            "server/Infrastructure/Data/AppDbContext.cs",
            "server/Application/Services/Sub/X.cs",
            "server/application/services/X.cs",
            "server/Application/Services/../../Migrations/X.cs",
            "server/Infrastructure/Data/Migrations/XStore.cs",
            "server/Application/Services/X Y.cs",
            "server/Application/Services/X.cs.orig",
        ];
        foreach (var path in paths)
            Refused(Check(Scripted.With(Edit(path, A1, A2)).Read, Args()), 1, "scope");

        var neighbour = Check(Scripted.With(Edit(StorePath, B1, B2)).Read, Args());
        neighbour.Exit.ShouldBe(0, neighbour.Error);
        Success(neighbour.Output)["paths"].ShouldBe(StorePath);
    }

    private static string Sha(string pair) => string.Concat(Enumerable.Repeat(pair, 20));

    private static string Record(string oldMode, string newMode, string oldBlob, string newBlob, string status, string path) =>
        ":" + oldMode + " " + newMode + " " + oldBlob + " " + newBlob + " " + status + "\0" + path + "\0";

    private static string Edit(string path, string oldBlob, string newBlob) => Record("100644", "100644", oldBlob, newBlob, "M", path);

    private static string[] Args(string? running = null, string? fix = null, string? candidate = null, string repository = Repo) =>
        ["--repository", repository, "--running", running ?? R, "--fix", fix ?? F, "--candidate", candidate ?? H];

    private static Result Check(Func<string, string, string> read, string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = HotfixCheckCommand.Execute(args, output, error, read);
        return new Result(exit, output.ToString(), error.ToString());
    }

    private static void Refused(Result result, int exit, string reason)
    {
        result.Exit.ShouldBe(exit, result.Error);
        result.Error.TrimEnd().ShouldBe("hotfix-check: refused reason=" + reason);
        result.Output.ShouldBeEmpty();
    }

    private static Dictionary<string, string> Success(string output)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.TrimEnd('\r')).ToArray();
        lines.Length.ShouldBe(1, output);
        lines[0].ShouldStartWith("hotfix-check: ok ");
        return lines[0]["hotfix-check: ok ".Length..].Split(' ').Select(field => field.Split('=', 2))
            .ToDictionary(pair => pair[0], pair => pair.Length == 2 ? pair[1] : "", StringComparer.Ordinal);
    }

    private static void Put(string root, string path, string text)
    {
        var full = Path.Combine(new[] { root }.Concat(path.Split('/')).ToArray());
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text, new UTF8Encoding(false));
    }

    private static string Commit(Repository repository)
    {
        var author = new Signature("Fixture", "fixture@example.invalid", new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        Commands.Stage(repository, "*");
        return repository.Commit("fixture", author, author).Sha;
    }

    private sealed record Result(int Exit, string Output, string Error);

    /// <summary>Scripted diff-tree answers for F and H; each read is logged as "repository commit".</summary>
    private sealed class Scripted
    {
        public string Fix { get; set; } = "";
        public string Candidate { get; set; } = "";
        public Exception? FixFailure { get; set; }
        public Exception? CandidateFailure { get; set; }
        public List<string> Log { get; } = [];

        public static Scripted Valid() => With(Body);

        public static Scripted With(string body) =>
            new() { Fix = F + " " + P + "\n" + body, Candidate = H + " " + R + "\n" + body };

        public string Read(string repository, string commit)
        {
            Log.Add(repository + " " + commit);
            if (commit == F) return FixFailure is null ? Fix : throw FixFailure;
            if (commit == H) return CandidateFailure is null ? Candidate : throw CandidateFailure;
            throw new InvalidOperationException("unexpected read of " + commit);
        }
    }
}
