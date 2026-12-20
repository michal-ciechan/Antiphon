using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-2641: release-checkout-retire (ReleaseCheckoutRetire), in-process. The release root, its task-*, state-* and
/// candidates folders and the checkout-* clones are real directories under a temp root; run owners are a
/// QualificationProcessWorld, and git is a recording FakeGit that answers rev-parse and status and records clean (nothing
/// is deleted). V-1..V-10 of docs/superpowers/plans/2026-12-20-card-2641-release-checkout-retirement-plan.md.
/// </summary>
[Category("Unit")]
public sealed class ReleaseCheckoutRetireTests
{
    private const int Self = 4242;
    private const int Gone = 3100;
    private const string Newest = "000000ff";

    private static readonly DateTime Now = QualificationWorld.Now.UtcDateTime;

    private static readonly string[] CleanArguments =
        ["clean", "-fdx", "-e", "/.antiphon-nightly-owned", "-e", "/.antiphon-release-owned", "-e", "/bin-launcher/"];

    private sealed record Result(int Code, IReadOnlyList<JsonObject> Lines, string Text)
    {
        public JsonObject Summary => Lines.Single(line => line["summary"] != null);

        public JsonObject For(string path) => Lines.SingleOrDefault(line => (string?)line["path"] == path)
            ?? throw new ShouldAssertException("no line for " + path + " in:\n" + Text);

        public string Token => (string?)Summary["token"] ?? "";
    }

    private sealed class Releases : IDisposable
    {
        public readonly QualificationWorld World = QualificationWorld.Create("c2641");
        public readonly string Root;

        public Releases()
        {
            Root = World.Directory("releases");
            World.Processes.Set(Self, "alive");
            World.Processes.Set(Gone, "absent");
            World.Git.Reply("status", new NightlyGitResult(0, ""));
        }

        public string CheckoutPath(string id) => Path.Combine(Root, "checkout-" + id);

        /// <summary>A producer clone: .git, the ownership marker (unless marker is false) and some build output.</summary>
        public string Clone(string path, bool marker = true)
        {
            Directory.CreateDirectory(Path.Combine(path, ".git"));
            Directory.CreateDirectory(Path.Combine(path, "bin"));
            File.WriteAllBytes(Path.Combine(path, "bin", "out.dll"), new byte[4096]);
            File.WriteAllText(Path.Combine(path, ".git", "HEAD"), "ref: refs/heads/master\n");
            if (marker) File.WriteAllText(Path.Combine(path, ".antiphon-nightly-owned"), "{\"kind\":\"nightly-clone\"}");
            return path;
        }

        /// <summary>
        /// A run's launch record (task-id), state root (state-id) and log root (candidates/id/logs). kind completed:
        /// last-run.json with completedAt hoursAgo; running: run.lock and supervisor alive, fresh heartbeat; superseded:
        /// last-run.json names another run (unknown state-superseded).
        /// </summary>
        public string Run(string id, string kind = "completed", double hoursAgo = 72, string? checkout = null, string? logRoot = null, bool clone = true, bool marker = true)
        {
            var task = World.Directory("releases/task-" + id);
            var state = World.Directory("releases/state-" + id);
            var log = logRoot ?? World.Directory("releases/candidates/" + id + "/logs");
            Directory.CreateDirectory(log);
            File.WriteAllText(Path.Combine(log, "summary.json"), "{\"runId\":\"" + id + "\"}");
            checkout ??= CheckoutPath(id);
            if (clone && !Directory.Exists(checkout)) Clone(checkout, marker);
            Write(Path.Combine(task, "launch-record.json"), new JsonObject
            {
                ["checkoutRoot"] = checkout,
                ["expectedSha"] = FakeGit.DefaultSha,
                ["nightlyArguments"] = new JsonArray("-NoSync", "-Profile", "rc", "-RunId", id, "-StateRoot", state, "-LogRoot", log),
            });
            var started = Now.AddHours(-hoursAgo - 6);
            switch (kind)
            {
                case "completed":
                    Write(Path.Combine(task, "supervisor-identity.json"), Owner(Gone, id));
                    Write(Path.Combine(state, "last-run.json"), new JsonObject
                    {
                        ["runId"] = id, ["phase"] = "final", ["startedAt"] = started.ToString("o"), ["completedAt"] = Now.AddHours(-hoursAgo).ToString("o"), ["exitCode"] = 0,
                    });
                    break;
                case "running":
                    Write(Path.Combine(task, "supervisor-identity.json"), Owner(Self, id));
                    Write(Path.Combine(state, "run.lock"), Owner(Self, id));
                    Write(Path.Combine(state, "last-run.json"), new JsonObject { ["runId"] = id, ["phase"] = "tests", ["startedAt"] = started.ToString("o") });
                    Write(Path.Combine(task, "supervisor-heartbeat.json"), new JsonObject { ["observedAtUtc"] = Now.ToString("o"), ["hangSuspected"] = false });
                    break;
                case "superseded":
                    Write(Path.Combine(task, "supervisor-identity.json"), Owner(Gone, id));
                    Write(Path.Combine(task, "launch-child.json"), new JsonObject { ["pid"] = 1, ["processStartedAt"] = started.ToString("o"), ["runId"] = id });
                    Write(Path.Combine(state, "last-run.json"), new JsonObject { ["runId"] = "eeeeeeee", ["phase"] = "final" });
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
            }
            return checkout;
        }

        private static JsonObject Owner(int pid, string id) =>
            new() { ["pid"] = pid, ["processStartedAt"] = QualificationProcessWorld.StartedText(pid), ["runId"] = id };

        public Result Retire(params string[] arguments)
        {
            World.ClearOutput();
            var options = ReleaseCheckoutRetireOptions.Parse(["--release-root", Root, .. arguments]);
            var code = ReleaseCheckoutRetire.Run(options, World.Host(), World.Files);
            var lines = World.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(line => line.StartsWith('{')).Select(line => JsonNode.Parse(line)!.AsObject()).ToList();
            return new Result(code, lines, World.Out);
        }

        /// <summary>Preview, then apply with the preview's token.</summary>
        public Result PreviewThenApply()
        {
            var preview = Retire();
            preview.Code.ShouldBe(0, preview.Text);
            return Retire("--apply", "--token", preview.Token);
        }

        public IReadOnlyList<FakeGitCall> Cleans => World.Git.Calls.Where(call => call.Arguments.Count > 0 && call.Arguments[0] == "clean").ToList();

        public void Dispose() => World.Dispose();
    }

    private static void Write(string path, JsonNode value) => QualificationWorld.WriteJson(path, value.ToJsonString());

    private static void Refused(Result result, string path, string reason) =>
        ((string?)result.For(path)["status"] + " " + (string?)result.For(path)["reason"]).ShouldBe("refused " + reason, result.Text);

    // V-1: the older of two settled runs is eligible in a preview (no clean); --apply needs the preview's token, refuses a
    // stale one (exit 3, nothing cleaned) and with the right one runs exactly one git clean with NightlyRun's exclusions.
    [Test]
    public async Task OlderSettledCheckoutIsEligibleInPreviewAndCleanedOnceOnApply()
    {
        using var releases = new Releases();
        var older = releases.Run("0000000a", hoursAgo: 72);
        releases.Run(Newest, hoursAgo: 50);

        var preview = releases.Retire();
        preview.Code.ShouldBe(0, preview.Text);
        ((string?)preview.For(older)["status"]).ShouldBe("eligible", preview.Text);
        ((long?)preview.For(older)["bytesBefore"] ?? 0).ShouldBeGreaterThan(0, preview.Text);
        ((string?)preview.Summary["mode"]).ShouldBe("preview", preview.Text);
        preview.Token.ShouldNotBeNullOrWhiteSpace(preview.Text);
        releases.Cleans.ShouldBeEmpty("a preview never cleans");

        Should.Throw<NightlyUsageException>(() => ReleaseCheckoutRetireOptions.Parse(["--release-root", releases.Root, "--apply"]))
            .Message.ShouldContain("--token");

        var stale = releases.Retire("--apply", "--token", "0123456789abcdef");
        stale.Code.ShouldBe(3, stale.Text);
        ((string?)stale.Summary["status"]).ShouldBe("preview-changed", stale.Text);
        releases.Cleans.ShouldBeEmpty("a token that does not match the current eligible list cleans nothing");

        var applied = releases.Retire("--apply", "--token", preview.Token);
        applied.Code.ShouldBe(0, applied.Text);
        ((string?)applied.For(older)["status"]).ShouldBe("retired", applied.Text);
        var clean = releases.Cleans.ShouldHaveSingleItem();
        clean.WorkingDirectory.ShouldBe(older);
        clean.Arguments.ShouldBe(CleanArguments);
        await Task.CompletedTask;
    }

    // V-2: the newest completed run's checkout is always kept, even when it is old enough.
    [Test]
    public async Task NewestSettledCheckoutIsKept()
    {
        using var releases = new Releases();
        var older = releases.Run("0000000a", hoursAgo: 72);
        var newest = releases.Run(Newest, hoursAgo: 60);

        var preview = releases.Retire();
        Refused(preview, newest, "newest-settled");
        var applied = releases.PreviewThenApply();
        Refused(applied, newest, "newest-settled");
        releases.Cleans.Select(call => call.WorkingDirectory).ShouldBe(new[] { older });
        await Task.CompletedTask;
    }

    // V-3: a running run and an unknown (state-superseded) run keep their checkouts.
    [Test]
    public async Task RunningAndUnknownRunsAreRefused()
    {
        using var releases = new Releases();
        releases.Run(Newest, hoursAgo: 50);
        var running = releases.Run("0000000b", "running");
        var unknown = releases.Run("0000000c", "superseded");

        var applied = releases.PreviewThenApply();
        Refused(applied, running, "run-running");
        Refused(applied, unknown, "run-unknown");
        releases.Cleans.ShouldBeEmpty(applied.Text);
        await Task.CompletedTask;
    }

    // V-4: a run settled less than --min-age-hours ago is refused too-young; a value under 24 is raised to 24.
    [Test]
    public async Task YoungRunIsRefusedAndMinimumAgeIsClampedTo24Hours()
    {
        using var releases = new Releases();
        releases.Run("0000000a", hoursAgo: 100);
        var eighteen = releases.Run("0000000b", hoursAgo: 18);
        var ten = releases.Run(Newest, hoursAgo: 10);

        var preview = releases.Retire("--min-age-hours", "48");
        Refused(preview, eighteen, "too-young");
        Refused(preview, ten, "too-young");

        var clamped = releases.Retire("--min-age-hours", "12");
        ((double?)clamped.Summary["minAgeHours"]).ShouldBe(24, clamped.Text);
        Refused(clamped, eighteen, "too-young");
        await Task.CompletedTask;
    }

    // V-5: a checkout no launch record names is never touched; one named by two records is refused while either is live.
    [Test]
    public async Task CheckoutWithoutOwnerOrWithAnyLiveOwnerIsRefused()
    {
        using var releases = new Releases();
        releases.Run(Newest, hoursAgo: 50);
        var orphan = releases.Clone(releases.CheckoutPath("0000000c"));
        var shared = releases.Run("0000000d", hoursAgo: 72);
        releases.Run("0000000e", "running", checkout: shared);

        var applied = releases.PreviewThenApply();
        Refused(applied, orphan, "no-launch-record");
        Refused(applied, shared, "run-running");
        releases.Cleans.ShouldBeEmpty(applied.Text);
        await Task.CompletedTask;
    }

    // V-6: a tracked change (a hand repair) or a HEAD that is not the record's expectedSha keeps the checkout.
    [Test]
    public async Task TrackedChangeAndMovedHeadAreRefused()
    {
        using var releases = new Releases();
        releases.Run(Newest, hoursAgo: 50);
        var dirty = releases.Run("0000000a", hoursAgo: 72);
        var moved = releases.Run("0000000b", hoursAgo: 80);
        releases.World.Git.Reply(arguments => arguments.Contains("status"),
            call => new NightlyGitResult(0, call.WorkingDirectory == dirty ? " M src/Program.cs" : ""));
        releases.World.Git.Reply(arguments => arguments.Contains("rev-parse"),
            call => new NightlyGitResult(0, call.WorkingDirectory == moved ? "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" : FakeGit.DefaultSha));

        var applied = releases.PreviewThenApply();
        Refused(applied, dirty, "tracked-changes");
        Refused(applied, moved, "head-moved");
        releases.Cleans.ShouldBeEmpty(applied.Text);
        await Task.CompletedTask;
    }

    // V-7: a checkout that is a symbolic link, a leaf other than checkout-<8hex>, a checkoutRoot outside the release root
    // and one that escapes through ".." are each refused path-shape. Windows without the symlink privilege cannot create the
    // link; that sub-case then records why and the other three still run.
    [Test]
    public async Task PathShapeRefusesLinksOddLeavesOutsidePathsAndDotDotEscapes()
    {
        using var releases = new Releases();
        releases.Run(Newest, hoursAgo: 50);
        var link = releases.CheckoutPath("0000000e");
        var target = releases.Clone(releases.World.Directory("elsewhere/target"));
        var linked = true;
        try
        {
            Directory.CreateSymbolicLink(link, target);
        }
        catch (Exception e) when (OperatingSystem.IsWindows() && e is UnauthorizedAccessException or IOException)
        {
            linked = false;
        }
        if (linked) releases.Run("0000000e", hoursAgo: 72, checkout: link, clone: false);
        var odd = releases.Run("0000000a", hoursAgo: 72, checkout: Path.Combine(releases.Root, "checkout-old"));
        var outside = releases.Run("0000000b", hoursAgo: 72, checkout: Path.Combine(releases.World.Directory("outside"), "checkout-0000000b"));
        releases.Clone(releases.CheckoutPath("0000000c"));
        var escape = Path.Combine(releases.Root, "..", "releases", "checkout-0000000c");
        releases.Run("0000000c", hoursAgo: 72, checkout: escape, clone: false);

        var applied = releases.PreviewThenApply();
        if (linked) Refused(applied, link, "path-shape");
        Refused(applied, odd, "path-shape");
        Refused(applied, outside, "path-shape");
        Refused(applied, releases.CheckoutPath("0000000c"), "path-shape");
        releases.Cleans.ShouldBeEmpty(applied.Text);
        Directory.EnumerateFileSystemEntries(target).ShouldNotBeEmpty();
        await Task.CompletedTask;
    }

    // V-8: a run whose LogRoot lies inside its checkout keeps the checkout.
    [Test]
    public async Task EvidenceInsideCheckoutIsRefused()
    {
        using var releases = new Releases();
        releases.Run(Newest, hoursAgo: 50);
        var checkout = releases.Clone(releases.CheckoutPath("0000000a"));
        releases.Run("0000000a", hoursAgo: 72, logRoot: Path.Combine(checkout, "logs", "run"));

        var applied = releases.PreviewThenApply();
        Refused(applied, checkout, "evidence-inside-checkout");
        releases.Cleans.ShouldBeEmpty(applied.Text);
        await Task.CompletedTask;
    }

    // V-9: a clone without an .antiphon-*-owned marker is not producer-owned and is kept.
    [Test]
    public async Task CheckoutWithoutProducerMarkerIsRefused()
    {
        using var releases = new Releases();
        releases.Run(Newest, hoursAgo: 50);
        var unmarked = releases.Run("0000000a", hoursAgo: 72, marker: false);

        var applied = releases.PreviewThenApply();
        Refused(applied, unmarked, "not-producer-owned");
        releases.Cleans.ShouldBeEmpty(applied.Text);
        await Task.CompletedTask;
    }

    // V-10: over a mixed tree, --apply leaves every file under task-*, state-* and candidates byte-identical, and git sees
    // only rev-parse, status and clean, with clean only in the eligible checkouts.
    [Test]
    public async Task ApplyLeavesRecordsStateAndEvidenceUntouchedAndCleansOnlyEligibleCheckouts()
    {
        using var releases = new Releases();
        var first = releases.Run("0000000a", hoursAgo: 72);
        var second = releases.Run("0000000b", hoursAgo: 80);
        releases.Run(Newest, hoursAgo: 50);
        releases.Run("0000000c", "running");
        releases.Run("0000000d", hoursAgo: 90, marker: false);
        var before = Snapshot(releases.Root);

        var applied = releases.PreviewThenApply();
        applied.Code.ShouldBe(0, applied.Text);
        Snapshot(releases.Root).ShouldBe(before);
        releases.World.Git.Calls.Select(call => call.Arguments[0]).Distinct().ShouldAllBe(verb => verb == "rev-parse" || verb == "status" || verb == "clean");
        releases.Cleans.Select(call => call.WorkingDirectory).OrderBy(path => path, StringComparer.Ordinal).ShouldBe(new[] { first, second }.OrderBy(path => path, StringComparer.Ordinal));
        releases.Cleans.ShouldAllBe(call => call.Arguments.SequenceEqual(CleanArguments));
        await Task.CompletedTask;
    }

    // Every file under task-*, state-* and candidates, with the SHA-256 of its bytes.
    private static SortedDictionary<string, string> Snapshot(string root)
    {
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var top in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(top);
            if (!name.StartsWith("task-", StringComparison.Ordinal) && !name.StartsWith("state-", StringComparison.Ordinal) && name != "candidates") continue;
            foreach (var file in Directory.EnumerateFiles(top, "*", SearchOption.AllDirectories))
                map[Path.GetRelativePath(root, file)] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
        }
        map.Count.ShouldBeGreaterThan(0);
        return map;
    }
}
