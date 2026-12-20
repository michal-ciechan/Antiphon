using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Antiphon.Nightly;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.Scripts.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-2641: release-checkout-retire (ReleaseCheckoutRetire), in-process. Every case builds real directories under a temp
/// release root: task-&lt;run&gt; launch records, state-&lt;run&gt; state roots, checkout-&lt;run&gt; checkouts with a .git directory and
/// the producer marker. Owners are a QualificationProcessWorld (the classification is the real
/// QualificationSupervision.Observation), and git is a recording FakeGit that answers rev-parse and status and records clean,
/// so nothing outside the temp root is read and nothing is deleted. Plan:
/// docs/superpowers/plans/2026-12-20-card-2641-release-checkout-retirement-plan.md (V-1..V-10).
/// </summary>
[Category("Unit")]
public sealed class ReleaseCheckoutRetireTests
{
    private const int Self = 4242;
    private const int Gone = 3100;
    private const string Sha = FakeGit.DefaultSha;
    private const string OtherSha = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private static readonly string[] Clean = ["clean", "-fdx", "-e", "/.antiphon-nightly-owned", "-e", "/.antiphon-release-owned", "-e", "/bin-launcher/"];

    private static readonly DateTime Now = QualificationWorld.Now.UtcDateTime;

    private sealed record Result(int Code, List<JsonObject> Lines, string Text)
    {
        public JsonObject? Entry(string path) => Lines.FirstOrDefault(line => line["path"]?.GetValue<string>() == path);

        public string Status(string path) => Entry(path)?["status"]?.GetValue<string>() + " " + Entry(path)?["reason"]?.GetValue<string>();

        public JsonObject? Summary => Lines.FirstOrDefault(line => line["summary"] != null);

        public string Token => Summary?["token"]?.GetValue<string>() ?? "0000000000000000";
    }

    // A release root under a QualificationWorld: Self is alive, Gone has exited; git answers HEAD = Sha and a clean status.
    private sealed class Releases : IDisposable
    {
        public readonly QualificationWorld World = QualificationWorld.Create("c2641");

        public Releases()
        {
            World.Processes.Set(Self, "alive");
            World.Processes.Set(Gone, "absent");
            Root = World.Directory("releases");
            World.Git.Reply(arguments => arguments.Contains("status"), new NightlyGitResult(0, ""));
            World.Git.Reply(arguments => arguments.Contains("clean"), new NightlyGitResult(0, "Removing bin/\n"));
            Directory.CreateDirectory(Path.Combine(Root, "candidates"));
            File.WriteAllText(Path.Combine(Root, "candidates", "rc.json"), "{\"candidate\":1}");
        }

        public string Root { get; }

        public string Checkout(string run) => Path.Combine(Root, "checkout-" + run);

        /// <summary>
        /// A run: task-&lt;run&gt;/launch-record.json naming checkoutRoot (default checkout-&lt;run&gt;, created with .git, the release
        /// marker and build output unless createCheckout is false), state-&lt;run&gt;, and the owner records for state completed
        /// (completedAt hoursAgo), running (live run.lock, fresh heartbeat) or unknown (last-run.json superseded by another run).
        /// </summary>
        public string Add(string run, string state = "completed", double hoursAgo = 72, string? checkoutRoot = null, bool createCheckout = true,
            bool marker = true, string? logRoot = null)
        {
            var task = Path.Combine(Root, "task-" + run);
            var stateRoot = Path.Combine(Root, "state-" + run);
            Directory.CreateDirectory(task);
            Directory.CreateDirectory(stateRoot);
            var checkout = checkoutRoot ?? Checkout(run);
            if (createCheckout) MakeCheckout(checkout, marker);
            var log = logRoot ?? Path.Combine(stateRoot, "logs");
            Write(Path.Combine(task, "launch-record.json"), new JsonObject
            {
                ["checkoutRoot"] = checkout,
                ["expectedSha"] = Sha,
                ["nightlyArguments"] = new JsonArray("-NoSync", "-Profile", "rc", "-RunId", run, "-StateRoot", stateRoot, "-LogRoot", log),
            });
            var owner = state == "running" ? Self : Gone;
            Write(Path.Combine(task, "supervisor-identity.json"), new JsonObject { ["pid"] = owner, ["processStartedAt"] = QualificationProcessWorld.StartedText(owner), ["runId"] = run });
            switch (state)
            {
                case "completed":
                    Write(Path.Combine(stateRoot, "last-run.json"), new JsonObject
                    {
                        ["runId"] = run, ["phase"] = "final", ["startedAt"] = Now.AddHours(-hoursAgo - 9).ToString("o"),
                        ["completedAt"] = Now.AddHours(-hoursAgo).ToString("o"), ["exitCode"] = 0,
                    });
                    break;
                case "running":
                    Write(Path.Combine(stateRoot, "run.lock"), new JsonObject { ["pid"] = Self, ["processStartedAt"] = QualificationProcessWorld.StartedText(Self), ["runId"] = run });
                    Write(Path.Combine(stateRoot, "last-run.json"), new JsonObject { ["runId"] = run, ["phase"] = "tests", ["startedAt"] = Now.AddHours(-3).ToString("o") });
                    Write(Path.Combine(task, "supervisor-heartbeat.json"), new JsonObject { ["observedAtUtc"] = Now.ToString("o"), ["hangSuspected"] = false });
                    break;
                case "unknown":
                    Write(Path.Combine(stateRoot, "last-run.json"), new JsonObject { ["runId"] = "someother", ["phase"] = "tests" });
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(state));
            }
            return checkout;
        }

        public static void MakeCheckout(string checkout, bool marker = true)
        {
            Directory.CreateDirectory(Path.Combine(checkout, ".git"));
            File.WriteAllText(Path.Combine(checkout, ".git", "HEAD"), "ref: refs/heads/master\n");
            if (marker) File.WriteAllText(Path.Combine(checkout, ".antiphon-release-owned"), "owned\n");
            Directory.CreateDirectory(Path.Combine(checkout, "src", "bin"));
            File.WriteAllBytes(Path.Combine(checkout, "src", "bin", "app.dll"), new byte[4096]);
        }

        public Result Run(params string[] extra)
        {
            World.ClearOutput();
            var options = ReleaseCheckoutRetireOptions.Parse(["--release-root", Root, .. extra]);
            var code = ReleaseCheckoutRetire.Run(options, World.Host(), World.Files);
            var lines = World.Out.Split('\n').Select(line => line.Trim()).Where(line => line.StartsWith('{'))
                .Select(line => JsonNode.Parse(line)!.AsObject()).ToList();
            return new Result(code, lines, World.Out);
        }

        public FakeGitCall[] Cleans => World.Git.Calls.Where(call => call.Arguments.Contains("clean")).ToArray();

        public void Dispose() => World.Dispose();
    }

    private static void Write(string path, JsonNode value) => QualificationWorld.WriteJson(path, value.ToJsonString());

    // V-1: the older settled run is eligible in preview (no clean); --apply <token> cleans exactly that checkout with
    // NightlyRun's exclusions. Apply without a token is a usage error; a wrong token cleans nothing (exit 3); a failing
    // clean (a held-open file) is reported, exit 1, not retried.
    [Test]
    public void V1_preview_marks_the_older_settled_checkout_eligible_and_apply_cleans_only_it()
    {
        using var releases = new Releases();
        var older = releases.Add("0a000001", hoursAgo: 72);
        releases.Add("0a000002", hoursAgo: 60);

        var preview = releases.Run();
        preview.Code.ShouldBe(0, preview.Text);
        preview.Status(older).ShouldBe("eligible ", preview.Text);
        preview.Entry(older)!["bytesBefore"]!.GetValue<long>().ShouldBeGreaterThanOrEqualTo(4096, preview.Text);
        releases.Cleans.ShouldBeEmpty("preview never cleans");

        Should.Throw<NightlyUsageException>(() => ReleaseCheckoutRetireOptions.Parse(["--release-root", releases.Root, "--apply"]));
        var wrong = releases.Run("--apply", "ffffffffffffffff");
        wrong.Code.ShouldBe(3, wrong.Text);
        releases.Cleans.ShouldBeEmpty("a token that does not match the eligible list cleans nothing");

        var apply = releases.Run("--apply", preview.Token);
        apply.Code.ShouldBe(0, apply.Text);
        apply.Status(older).ShouldBe("retired ", apply.Text);
        releases.Cleans.Length.ShouldBe(1, apply.Text);
        releases.Cleans[0].WorkingDirectory.ShouldBe(older);
        releases.Cleans[0].Arguments.ShouldBe(Clean);
        Directory.Exists(Path.Combine(older, ".git")).ShouldBeTrue();

        using var locked = new Releases();
        var held = locked.Add("0a000003", hoursAgo: 72);
        locked.Add("0a000004", hoursAgo: 60);
        locked.World.Git.Reply(arguments => arguments.Contains("clean"), new NightlyGitResult(1, "warning: failed to remove src/bin/app.dll: Permission denied\n"));
        var failed = locked.Run("--apply", locked.Run().Token);
        failed.Code.ShouldBe(1, failed.Text);
        failed.Entry(held)!["status"]!.GetValue<string>().ShouldBe("failed", failed.Text);
        locked.Cleans.Length.ShouldBe(1, "a failed clean is not retried");
    }

    // V-2: the newest completed run's checkout is always kept; a newer run settling after the preview changes the list, so
    // the old token cleans nothing.
    [Test]
    public void V2_newest_settled_checkout_is_refused_and_a_changed_list_voids_the_token()
    {
        using var releases = new Releases();
        releases.Add("0b000001", hoursAgo: 96);
        var newest = releases.Add("0b000002", hoursAgo: 72);

        var preview = releases.Run();
        preview.Status(newest).ShouldBe("refused newest-settled", preview.Text);

        releases.Add("0b000003", hoursAgo: 50);
        var stale = releases.Run("--apply", preview.Token);
        stale.Code.ShouldBe(3, stale.Text);
        releases.Cleans.ShouldBeEmpty("a list that changed since the preview cleans nothing");

        var again = releases.Run();
        var apply = releases.Run("--apply", again.Token);
        apply.Code.ShouldBe(0, apply.Text);
        apply.Status(releases.Checkout("0b000003")).ShouldBe("refused newest-settled", apply.Text);
        releases.Cleans.Select(call => call.WorkingDirectory).ShouldBe([releases.Checkout("0b000001"), newest], ignoreOrder: true);
    }

    // V-3: a live run and a run whose state was superseded (unknown) are never eligible.
    [Test]
    public void V3_running_and_unknown_runs_are_refused()
    {
        using var releases = new Releases();
        var running = releases.Add("0c000001", state: "running");
        var unknown = releases.Add("0c000002", state: "unknown");
        releases.Add("0c000003", hoursAgo: 50);

        var preview = releases.Run();
        preview.Status(running).ShouldBe("refused run-running", preview.Text);
        preview.Status(unknown).ShouldBe("refused run-unknown", preview.Text);
    }

    // V-4: a run completed 10 h ago is too young at 48 h, and --min-age-hours 12 is clamped to the 24 h floor.
    [Test]
    public void V4_young_runs_are_refused_and_the_age_floor_is_24_hours()
    {
        using var releases = new Releases();
        var young = releases.Add("0d000001", hoursAgo: 10);
        releases.Add("0d000002", hoursAgo: 5);

        releases.Run().Status(young).ShouldBe("refused too-young");
        ReleaseCheckoutRetireOptions.Parse(["--release-root", releases.Root, "--min-age-hours", "12"]).MinAgeHours.ShouldBe(24);
        var clamped = releases.Run("--min-age-hours", "12");
        clamped.Status(young).ShouldBe("refused too-young", clamped.Text);
    }

    // V-5: a checkout no launch record names is never touched; a checkout two records name is eligible only when both settled.
    [Test]
    public void V5_unowned_and_shared_with_a_live_run_checkouts_are_refused()
    {
        using var releases = new Releases();
        var orphan = releases.Checkout("0badc0de");
        Releases.MakeCheckout(orphan);
        var shared = releases.Add("0e000001", hoursAgo: 72);
        releases.Add("0e000002", state: "running", checkoutRoot: shared, createCheckout: false);
        releases.Add("0e000003", hoursAgo: 50);

        var preview = releases.Run();
        preview.Status(orphan).ShouldBe("refused no-launch-record", preview.Text);
        preview.Status(shared).ShouldBe("refused run-running", preview.Text);
    }

    // V-6: a tracked change (a hand repair) and a moved HEAD are refused.
    [Test]
    public void V6_tracked_changes_and_a_moved_head_are_refused()
    {
        using var releases = new Releases();
        var dirty = releases.Add("0f000001", hoursAgo: 80);
        var moved = releases.Add("0f000002", hoursAgo: 75);
        releases.Add("0f000003", hoursAgo: 50);
        releases.World.Git.Reply(arguments => arguments.Contains("status"),
            call => new NightlyGitResult(0, call.WorkingDirectory == dirty ? " M src/Program.cs\n" : ""));
        releases.World.Git.Reply(arguments => arguments.Contains("rev-parse"),
            call => new NightlyGitResult(0, (call.WorkingDirectory == moved ? OtherSha : Sha) + "\n"));

        var preview = releases.Run();
        preview.Status(dirty).ShouldBe("refused tracked-changes", preview.Text);
        preview.Status(moved).ShouldBe("refused head-moved", preview.Text);
    }

    // V-7: a checkout that is a link, a leaf outside the checkout-<8hex> pattern, a checkoutRoot outside the release root and
    // a checkoutRoot that escapes with .. are refused path-shape; nothing is cleaned through any of them.
    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void V7_links_odd_leaves_and_paths_outside_the_release_root_are_refused()
    {
        using var releases = new Releases();
        var target = releases.World.Directory("link-target");
        Releases.MakeCheckout(target);
        var link = releases.Checkout("01000001");
        Link(link, target);
        releases.Add("01000001", hoursAgo: 90, createCheckout: false);
        var odd = Path.Combine(releases.Root, "checkout-old");
        releases.Add("01000002", hoursAgo: 88, checkoutRoot: odd);
        var outside = Path.Combine(releases.World.Directory("elsewhere"), "checkout-01000003");
        releases.Add("01000003", hoursAgo: 86, checkoutRoot: outside);
        var real = releases.Add("01000004", hoursAgo: 84);
        var escape = Path.Combine(releases.Root, "sub", "..", "checkout-01000004");
        releases.Add("01000005", hoursAgo: 82, checkoutRoot: escape, createCheckout: false);
        releases.Add("01000006", hoursAgo: 50);

        var preview = releases.Run();
        preview.Status(link).ShouldBe("refused path-shape", preview.Text);
        preview.Status(odd).ShouldBe("refused path-shape", preview.Text);
        preview.Status(outside).ShouldBe("refused path-shape", preview.Text);
        preview.Status(real).ShouldBe("refused path-shape", preview.Text);
        var apply = releases.Run("--apply", preview.Token);
        apply.Code.ShouldBe(0, apply.Text);
        releases.Cleans.ShouldBeEmpty(apply.Text);
        File.Exists(Path.Combine(target, "src", "bin", "app.dll")).ShouldBeTrue();
    }

    // V-8: a run whose evidence (LogRoot) lies inside its checkout is refused.
    [Test]
    public void V8_evidence_inside_the_checkout_is_refused()
    {
        using var releases = new Releases();
        var checkout = releases.Checkout("02000001");
        releases.Add("02000001", hoursAgo: 72, logRoot: Path.Combine(checkout, "logs"));
        releases.Add("02000002", hoursAgo: 50);

        releases.Run().Status(checkout).ShouldBe("refused evidence-inside-checkout");
    }

    // V-9: a checkout without the producer's ownership marker is refused.
    [Test]
    public void V9_a_checkout_without_the_producer_marker_is_refused()
    {
        using var releases = new Releases();
        var checkout = releases.Add("03000001", hoursAgo: 72, marker: false);
        releases.Add("03000002", hoursAgo: 50);

        releases.Run().Status(checkout).ShouldBe("refused not-producer-owned");
    }

    // V-10: apply over a mixed tree leaves every task-*, state-* and candidates file byte-identical; git saw only rev-parse,
    // status and clean, and clean only in the eligible checkout.
    [Test]
    public void V10_apply_over_a_mixed_tree_touches_only_the_eligible_checkout()
    {
        using var releases = new Releases();
        var eligible = releases.Add("04000001", hoursAgo: 90);
        releases.Add("04000002", hoursAgo: 85, marker: false);
        releases.Add("04000003", state: "running");
        releases.Add("04000004", hoursAgo: 20);
        releases.Add("04000005", hoursAgo: 10);
        var before = Snapshot(releases.Root);

        var apply = releases.Run("--apply", releases.Run().Token);

        apply.Code.ShouldBe(0, apply.Text);
        Snapshot(releases.Root).ShouldBe(before);
        releases.World.Git.Calls.Select(call => call.Arguments[0]).Distinct().Order().ShouldBe(["clean", "rev-parse", "status"], apply.Text);
        releases.Cleans.Select(call => call.WorkingDirectory).ShouldBe([eligible], apply.Text);
    }

    // Every file under task-*, state-* and candidates: its path relative to the root and its SHA-256.
    private static Dictionary<string, string> Snapshot(string root) =>
        Directory.EnumerateDirectories(root)
            .Where(dir => Path.GetFileName(dir) is { } name && (name.StartsWith("task-", StringComparison.Ordinal) || name.StartsWith("state-", StringComparison.Ordinal) || name == "candidates"))
            .SelectMany(dir => Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            .ToDictionary(file => Path.GetRelativePath(root, file), file => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))));

    // A directory link: a junction on Windows (no privilege needed), a symbolic link elsewhere.
    private static void Link(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target])
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit(30000).ShouldBeTrue("mklink /J did not exit");
        process.ExitCode.ShouldBe(0, "mklink /J " + link + " " + target);
        (File.GetAttributes(link) & FileAttributes.ReparsePoint).ShouldBe(FileAttributes.ReparsePoint);
    }
}
