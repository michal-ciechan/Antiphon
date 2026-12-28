using System.Text.Json.Nodes;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Microsoft.Extensions.Time.Testing;

namespace Antiphon.Tests.Scripts;

/// <summary>The candidate cases' shared set-up: an owned clone, one cut over a git seam, a journal read back.</summary>
internal static class ReleaseCandidateCases
{
    public const string CandidateRef = "release/rc-20260923T083000Z";
    public const string CandidateId = "rc-20260923T083000Z";

    /// <summary>New-C599OwnedReleaseClone: Root/&lt;name&gt; with a .git directory naming origin and the .antiphon-release-owned marker.</summary>
    public static string OwnedClone(NightlyFixture fx, string name = "checkout")
    {
        var clone = fx.PathOf(name);
        Directory.CreateDirectory(Path.Combine(clone, ".git"));
        File.WriteAllText(Path.Combine(clone, ".git", "config"), "[remote \"origin\"]\n\turl = https://github.com/michal-ciechan/Antiphon\n");
        NightlyFixture.WriteJson(Path.Combine(clone, ReleaseCandidate.OwnedMarker), new { kind = "release-clone" });
        return clone;
    }

    /// <summary>ReleaseCandidate.Run of reference over git (the remote's git), with the fixture's host (clock: the given one, else the fixture's).</summary>
    public static ReleaseCandidateResult Cut(NightlyFixture fx, NightlyGit git, string releaseRoot, string checkout, string reference,
        Action<ReleaseCandidateOptions>? more = null, TimeProvider? clock = null)
    {
        var options = new ReleaseCandidateOptions { ReleaseRoot = releaseRoot, CheckoutRoot = checkout, Ref = reference };
        more?.Invoke(options);
        return ReleaseCandidate.Run(options, fx.Host(clock: clock), new System.IO.Abstractions.FileSystem(), new ReleaseGateRemote(git, null, null));
    }

    /// <summary>The fake remote's cut.</summary>
    public static ReleaseCandidateResult Cut(NightlyFixture fx, FakeCandidateRemote git, string releaseRoot, string checkout, string reference,
        Action<ReleaseCandidateOptions>? more = null, TimeProvider? clock = null) => Cut(fx, git.Run, releaseRoot, checkout, reference, more, clock);

    /// <summary>A JSON object file.</summary>
    public static JsonObject Journal(string path) => JsonNode.Parse(File.ReadAllText(path))!.AsObject();
}

/// <summary>
/// New-C599GitSeams in memory: ls-remote reads the branch table, push writes it, rev-parse answers the head SHA, and a
/// failing subcommand answers exit 1 (a failing push that commits anyway lands its write first: a lost response). Every
/// call is traced ("GIT &lt;arguments&gt;"); Remote is the independent observer read.
/// </summary>
internal sealed class FakeCandidateRemote(string headSha)
{
    private readonly HashSet<string> _failing = new(StringComparer.Ordinal);
    private readonly HashSet<string> _commitsAnyway = new(StringComparer.Ordinal);

    /// <summary>The branches on the remote: name (without refs/heads/) to SHA.</summary>
    public Dictionary<string, string> Refs { get; } = new(StringComparer.Ordinal);

    /// <summary>"GIT &lt;arguments&gt;" per call, in order.</summary>
    public List<string> Trace { get; } = [];

    /// <summary>Each call's working directory and arguments.</summary>
    public List<(string WorkingDirectory, string[] Arguments)> Calls { get; } = [];

    /// <summary>Runs at the start of each push (before the fault).</summary>
    public Action? OnPush { get; set; }

    /// <summary>Runs at the start of each ls-remote (before the fault).</summary>
    public Action? OnLsRemote { get; set; }

    /// <summary>Set-C599GitFailure: the subcommand fails; commitsAnyway: a push still lands.</summary>
    public void Fail(string subcommand, bool commitsAnyway = false)
    {
        _failing.Add(subcommand);
        if (commitsAnyway) _commitsAnyway.Add(subcommand);
    }

    /// <summary>Set-C599GitFailure -Clear.</summary>
    public void Clear(string subcommand)
    {
        _failing.Remove(subcommand);
        _commitsAnyway.Remove(subcommand);
    }

    /// <summary>Read-C599Remote: the SHA the remote holds for the ref, "" when absent.</summary>
    public string Remote(string reference) => Refs.TryGetValue(Key(reference), out var sha) ? sha : "";

    /// <summary>The NightlyGit.</summary>
    public NightlyGitResult Run(string workingDirectory, IReadOnlyList<string> arguments)
    {
        var argv = arguments.ToArray();
        Trace.Add("GIT " + string.Join(" ", argv));
        Calls.Add((workingDirectory, argv));
        var sub = argv.Length > 0 ? argv[0] : "";
        if (sub == "push") OnPush?.Invoke();
        if (sub == "ls-remote") OnLsRemote?.Invoke();
        if (_failing.Contains(sub))
        {
            if (sub == "push" && _commitsAnyway.Contains(sub)) Push(argv);
            return new NightlyGitResult(1, "injected failure");
        }
        switch (sub)
        {
            case "rev-parse":
            case "rev-list":
            case "show-ref":
                return new NightlyGitResult(0, headSha);
            case "ls-remote":
                var reference = argv[^1];
                return Refs.TryGetValue(Key(reference), out var sha) && sha.Length > 0
                    ? new NightlyGitResult(0, sha + "\t" + reference)
                    : new NightlyGitResult(0, "");
            case "push":
                Push(argv);
                return new NightlyGitResult(0, "");
            default:
                return new NightlyGitResult(0, "");
        }
    }

    private void Push(string[] argv)
    {
        var parts = argv[2].Split(':');
        Refs[Key(parts[^1])] = parts[0];
    }

    private static string Key(string reference) => reference.StartsWith("refs/heads/", StringComparison.Ordinal) ? reference["refs/heads/".Length..] : reference;
}
