using System.Text.Json.Nodes;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

[Category("Unit")]
public sealed class ReleaseCheckoutRetireTests
{
    private sealed class Tree : IDisposable
    {
        public QualificationWorld World { get; } = QualificationWorld.Create("retire");
        public string Root { get; }
        public string Checkout(string id) => Path.Combine(Root, "checkout-" + id);
        public string State(string id) => Path.Combine(Root, "state-" + id);
        public string TaskRoot(string id) => Path.Combine(Root, "task-" + id);
        public string Logs => Path.Combine(Root, "candidates", "logs");
        public FakeGitCall[] Cleans => World.Git.Calls.Where(c => c.Arguments.Contains("clean")).ToArray();
        public JsonObject Summary => World.LastJson();
        public string Token => Summary["previewToken"]!.GetValue<string>();
        public const string Output = "server/bin/Debug/net9.0/Example.dll";
        public const string List = "server/obj/Debug/net9.0/Example.csproj.FileListAbsolute.txt";
        public Dictionary<string, string> Untracked { get; } = [];

        public Tree()
        {
            Root = World.Directory("releases");
            Directory.CreateDirectory(Logs);
            File.WriteAllText(Path.Combine(Logs, "summary.json"), "retained");
            World.Git.Reply("status", new NightlyGitResult(0, ""));
            World.Git.Reply(args => args.Contains("--ignored") && args.Contains("--untracked-files=all") &&
                args.Contains("-z") && !args.Contains("--"), call => new NightlyGitResult(0,
                    "!! .antiphon-nightly-owned\0" + Untracked.GetValueOrDefault(call.WorkingDirectory)));
            World.Git.Reply(args => args.Contains("--show-toplevel"), call =>
                new NightlyGitResult(0, call.WorkingDirectory.Replace('\\', '/') + "\n"));
        }

        public string Add(string id, int? hours = 72, string? path = null, string? log = null)
        {
            path ??= Checkout(id);
            Directory.CreateDirectory(Path.Combine(path, ".git"));
            Directory.CreateDirectory(Path.Combine(path, ".git", "logs"));
            File.WriteAllText(Path.Combine(path, ".antiphon-nightly-owned"), "{}");
            Record(id, path, hours, log);
            return path;
        }

        public string Build(string path)
        {
            var output = Path.GetFullPath(Output, path);
            var list = Path.GetFullPath(List, path);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            Directory.CreateDirectory(Path.GetDirectoryName(list)!);
            File.WriteAllText(Path.Combine(path, "server", "Example.csproj"), "<Project/>");
            File.WriteAllBytes(output, [1, 2, 3]);
            File.WriteAllLines(list, [output]);
            Untracked[path] = "!! " + Output + "\0!! " + List + "\0";
            return output;
        }

        public void BuildClient(string path)
        {
            const string packages = "{\"packages\":{\"node_modules/@tiptap/pm\":{\"version\":\"3.22.2\"}," +
                "\"node_modules/vite/node_modules/@scope/tool\":{\"version\":\"1.0.0\",\"bin\":{\"tool\":\"index.js\"}}," +
                "\"node_modules/vite\":{\"version\":\"8.0.0\",\"bin\":{\"vite\":\"bin/vite.js\"}}}}";
            Directory.CreateDirectory(Path.Combine(path, "client", "public"));
            File.WriteAllText(Path.Combine(path, "client", "package-lock.json"), packages);
            File.WriteAllText(Path.Combine(path, "client", "public", "favicon.svg"), "favicon.svg");
            foreach (var file in new[]
            {
                "client/dist/index.html", "client/dist/assets/index-9o3S8rUT.css", "client/dist/favicon.svg",
                "client/node_modules/.package-lock.json", "client/node_modules/.bin/vite.cmd",
                "client/node_modules/.tmp/tsconfig.app.tsbuildinfo", "client/node_modules/vite/package.json",
                "client/node_modules/vite/node_modules/@scope/tool/package.json",
                "client/node_modules/vite/node_modules/@scope/tool/index.js", "client/node_modules/vite/node_modules/.bin/tool.cmd",
                "client/node_modules/vite/dist/node/index.js", "client/node_modules/@tiptap/pm/package.json"
            })
            {
                var full = Path.GetFullPath(file, path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, file.EndsWith(".package-lock.json") ? packages : Path.GetFileName(file));
                Untracked[path] += "!! " + file + "\0";
            }
        }

        public void Record(string id, string path, int? hours = 72, string? log = null, string? timing = null,
            string? coordination = null)
        {
            Directory.CreateDirectory(TaskRoot(id));
            Directory.CreateDirectory(State(id));
            List<string> arguments = ["-RunId", id, "-StateRoot", State(id), "-LogRoot", log ?? Logs];
            if (timing != null) arguments.AddRange(["-TimingRoot", timing]);
            if (coordination != null) arguments.AddRange(["-CoordinationRoot", coordination]);
            QualificationWorld.WriteJson(Path.Combine(TaskRoot(id), "launch-record.json"), new
            {
                checkoutRoot = path, expectedSha = FakeGit.DefaultSha,
                nightlyArguments = arguments
            });
            QualificationWorld.WriteJson(Path.Combine(TaskRoot(id), "supervisor-identity.json"), Owner(id, 101));
            QualificationWorld.WriteJson(Path.Combine(State(id), "last-run.json"), new
            {
                runId = id, completedAt = hours.HasValue ? QualificationWorld.Now.AddHours(-hours.Value).ToString("o") : null
            });
        }

        private static object Owner(string id, int pid) =>
            new { runId = id, pid, processStartedAt = QualificationProcessWorld.StartedText(pid) };

        public void Live(string id)
        {
            World.Processes.Set(101, "alive").Set(102, "alive");
            QualificationWorld.WriteJson(Path.Combine(State(id), "run.lock"), Owner(id, 102));
            QualificationWorld.WriteJson(Path.Combine(TaskRoot(id), "supervisor-heartbeat.json"),
                new { observedAtUtc = QualificationWorld.Now });
        }

        public int Invoke(params string[] args)
        {
            World.ClearOutput();
            return ReleaseCheckoutRetire.Run(["--release-root", Root, .. args], World.Host(), World.Files);
        }

        public JsonObject Row(string path)
        {
            var rows = World.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonNode.Parse(line)!.AsObject()).Where(row => row["path"]?.ToString() == path).ToArray();
            rows.Length.ShouldBe(1, "Expected a decision for " + path);
            return rows.Single();
        }

        public void Refused(string path, string reason)
        {
            Row(path)["status"]!.ToString().ShouldBe("refused");
            Row(path)["reason"]!.ToString().ShouldBe(reason);
            Cleans.ShouldNotContain(c => c.WorkingDirectory == path);
        }

        public string[] Evidence() => Directory.GetDirectories(Root)
            .Where(dir => !Path.GetFileName(dir).StartsWith("checkout-", StringComparison.Ordinal))
            .SelectMany(dir => Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            .Order(StringComparer.Ordinal).Select(file => file + "=" + Convert.ToBase64String(File.ReadAllBytes(file))).ToArray();

        public void Dispose() => World.Dispose();
    }

    [Test]
    public void V1_only_previewed_producer_outputs_can_be_cleaned()
    {
        using var tree = new Tree();
        var old = tree.Add("aaaaaaaa");
        tree.Add("bbbbbbbb", 60);
        var output = tree.Build(old);
        var bytes = Directory.EnumerateFiles(old, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length);
        tree.Invoke().ShouldBe(0);
        tree.Row(old)["status"]!.ToString().ShouldBe("eligible");
        tree.Row(old)["bytesBefore"]!.GetValue<long>().ShouldBe(bytes);
        tree.Row(old)["outputs"].ShouldNotBeNull().AsArray().Select(n => n!.ToString()).ShouldBe(new[] { Tree.Output });
        var token = tree.Token;
        token.ShouldNotBeNullOrWhiteSpace();
        tree.Cleans.ShouldBeEmpty();
        tree.Invoke("--apply").ShouldBe(2);
        tree.Invoke("--apply", "wrong").ShouldBe(2);
        tree.Invoke("--apply", token, "--min-age-hours", "50").ShouldBe(2);
        var timestamp = File.GetLastWriteTimeUtc(output);
        File.WriteAllBytes(output, [4, 5, 6]);
        File.SetLastWriteTimeUtc(output, timestamp);
        tree.Invoke().ShouldBe(0);
        tree.Token.ShouldNotBe(token);
        tree.Invoke("--apply", token).ShouldBe(2);
        File.WriteAllBytes(output, [4, 5, 6, 7]);
        tree.Invoke("--apply", token).ShouldBe(2);
        File.WriteAllBytes(output, [1, 2, 3]);
        tree.Invoke().ShouldBe(0);
        token = tree.Token;
        var added = tree.Add("cccccccc", 96);
        tree.Invoke("--apply", token).ShouldBe(2);
        tree.Cleans.ShouldBeEmpty();
        File.Delete(Path.Combine(added, ".antiphon-nightly-owned"));
        tree.Invoke().ShouldBe(0);
        if (!OperatingSystem.IsWindows())
        {
            tree.Invoke("--apply", tree.Token).ShouldBe(2);
            tree.World.Error.ShouldContain("Windows");
            tree.Cleans.ShouldBeEmpty();
            File.ReadAllBytes(output).ShouldBe(new byte[] { 1, 2, 3 });
            return;
        }
        tree.World.Git.Reply(a => a.Contains("clean"), _ =>
        {
            File.Delete(output);
            return new NightlyGitResult(0, "");
        });
        tree.Invoke("--apply", tree.Token).ShouldBe(0);
        tree.Cleans.Single().WorkingDirectory.ShouldBe(old);
        tree.Cleans.Single().Arguments.ShouldBe(new[]
        {
            "clean", "-fx", "-e", "/.antiphon-nightly-owned", "-e", "/.antiphon-release-owned",
            "-e", "/bin-launcher/", "--", ":(top,literal)" + Tree.Output
        });
        tree.Row(old)["bytesAfter"]!.GetValue<long>().ShouldBe(bytes - 3);
        tree.Summary["bytesFreed"]!.GetValue<long>().ShouldBe(3);
    }

    [Test]
    public void V1_mixed_client_and_msbuild_inventory_selects_only_recorded_binaries()
    {
        using var tree = new Tree();
        var old = tree.Add("aaaaaaaa");
        tree.Add("bbbbbbbb", 60);
        var dll = tree.Build(old);
        const string symbols = "server/bin/Debug/net9.0/Example.pdb";
        var pdb = Path.GetFullPath(symbols, old);
        File.WriteAllBytes(pdb, [4, 5]);
        File.AppendAllLines(Path.Combine(old, Tree.List), [pdb]);
        tree.Untracked[old] += "!! " + symbols + "\0";
        tree.BuildClient(old);
        // This dependency ships JavaScript under a directory literally called state.
        const string module = "client/node_modules/@tiptap/pm/dist/state/index.js";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(module, old))!);
        File.WriteAllText(Path.Combine(old, module), "export {}");
        tree.Untracked[old] += "!! " + module + "\0";
        string[] ClientFiles() => Directory.GetFiles(Path.Combine(old, "client"), "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal).Select(file => file + "=" + File.ReadAllText(file)).ToArray();
        var before = ClientFiles();

        tree.Invoke().ShouldBe(0);
        var row = tree.Row(old);
        row["status"]!.ToString().ShouldBe("eligible", row["reason"]?.ToString());
        row["outputs"]!.AsArray().Select(n => n!.ToString()).ShouldBe(new[] { Tree.Output, symbols });
        tree.Cleans.ShouldBeEmpty();
        tree.World.Git.Reply(a => a.Contains("clean"), call =>
        {
            call.WorkingDirectory.ShouldBe(old);
            call.Arguments.ShouldBe(new[]
            {
                "clean", "-fx", "-e", "/.antiphon-nightly-owned", "-e", "/.antiphon-release-owned",
                "-e", "/bin-launcher/", "--", ":(top,literal)" + Tree.Output, ":(top,literal)" + symbols
            });
            File.Delete(dll);
            File.Delete(pdb);
            return new NightlyGitResult(0, "");
        });
        var token = tree.Token;
        tree.World.ClearOutput();
        var result = ReleaseCheckoutRetire.Run(["--release-root", tree.Root, "--apply", token],
            tree.World.Host(), tree.World.Files);
        if (OperatingSystem.IsWindows())
        {
            result.ShouldBe(0);
            tree.Cleans.Length.ShouldBe(1);
            tree.Row(old)["status"]!.ToString().ShouldBe("cleaned");
            tree.Summary["bytesFreed"]!.GetValue<long>().ShouldBe(5);
        }
        else
        {
            result.ShouldBe(2);
            tree.World.Error.ShouldContain("Windows");
            tree.Cleans.ShouldBeEmpty();
            File.Exists(dll).ShouldBeTrue();
            File.Exists(pdb).ShouldBeTrue();
        }
        ClientFiles().ShouldBe(before);
    }

    [Test]
    [Arguments("?? ", "unpublished.cs")]
    [Arguments("!! ", "review.env")]
    [Arguments("!! ", "server/bin/Debug/net9.0/unlisted.dll")]
    [Arguments("!! ", "server/bin/Debug/net9.0/repair.patch")]
    [Arguments("!! ", "client/dist/notes.txt")]
    [Arguments("!! ", "client/dist-old/index.html")]
    [Arguments("!! ", "client/node_modules/unknown/index.js")]
    [Arguments("!! ", "client/node_modules/vite/node_modules/unknown/package.json")]
    [Arguments("!! ", "client/node_modules/vite/node_modules/@scope/tool/node_modules/vite/index.js")]
    [Arguments("!! ", "client/node_modules/vite/node_modules/.bin/vite.cmd")]
    [Arguments("!! ", "client/node_modules/.bin/tool.cmd")]
    [Arguments("!! ", "client/node_modules/vite/bin/unlisted.dll")]
    [Arguments("!! ", "client/node_modules/vite/state/last.json")]
    [Arguments("!! ", "client/node_modules/vite/.env")]
    [Arguments("?? ", "client/dist/assets/index-Ac3sP5aA.js")]
    public void V1_unpublished_ignored_or_unproven_content_blocks_retirement(string code, string relative)
    {
        using var tree = new Tree();
        var old = tree.Add("aaaaaaaa");
        tree.Add("bbbbbbbb", 60);
        tree.Build(old);
        if (relative.StartsWith("client/", StringComparison.Ordinal)) tree.BuildClient(old);
        tree.Invoke().ShouldBe(0);
        var row = tree.Row(old);
        row["status"]!.ToString().ShouldBe("eligible", row["reason"]?.ToString());
        var file = Path.GetFullPath(relative, old);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "retain");
        tree.Untracked[old] += code + relative + "\0";
        tree.Invoke().ShouldBe(0);
        tree.Refused(old, "protected-content");
        tree.Invoke("--apply", tree.Token).ShouldBe(0);
        tree.Refused(old, "protected-content");
        File.ReadAllText(file).ShouldBe("retain");
    }

    [Test]
    public void V1_apply_requires_native_mount_and_holder_custody()
    {
        using var tree = new Tree();
        var old = tree.Add("aaaaaaaa");
        tree.Add("bbbbbbbb", 60);
        var output = tree.Build(old);
        tree.Invoke().ShouldBe(0);
        tree.Row(old)["status"]!.ToString().ShouldBe("eligible");
        var token = tree.Token;
        token.ShouldNotBeNullOrWhiteSpace();
        tree.World.ClearOutput();
        tree.World.Git.Reply(a => a.Contains("clean"), _ =>
        {
            File.Delete(output);
            return new NightlyGitResult(0, "");
        });
        var result = ReleaseCheckoutRetire.Run(["--release-root", tree.Root, "--apply", token],
            tree.World.Host(), tree.World.Files);
        if (OperatingSystem.IsWindows())
        {
            result.ShouldBe(0);
            tree.Cleans.Single().WorkingDirectory.ShouldBe(old);
            File.Exists(output).ShouldBeFalse();
        }
        else
        {
            result.ShouldBe(2);
            tree.World.Error.ShouldContain("Windows");
            tree.Cleans.ShouldBeEmpty();
            File.Exists(output).ShouldBeTrue();
        }
    }

    [Test]
    public void V2_newest_completed_and_ties_are_kept_even_when_old()
    {
        using var tree = new Tree();
        var newest = tree.Add("bbbbbbbb", 60);
        var tie = tree.Add("cccccccc", 60);
        tree.Invoke().ShouldBe(0);
        tree.Refused(newest, "newest-settled");
        tree.Invoke("--apply", tree.Token).ShouldBe(0);
        tree.Refused(newest, "newest-settled");
        tree.Refused(tie, "newest-settled");
        tree.World.Git.Calls.ShouldBeEmpty();
    }

    [Test]
    public void V3_live_unfinished_or_superseded_without_completion_never_qualify()
    {
        using var tree = new Tree();
        var running = tree.Add("aaaaaaaa", null);
        var lost = tree.Add("bbbbbbbb", null);
        var absent = tree.Add("cccccccc", null);
        var finishing = tree.Add("dddddddd");
        tree.Add("eeeeeeee", 60);
        tree.Live("aaaaaaaa");
        tree.Live("dddddddd");
        // completedAt can be published before the writer releases run.lock.
        QualificationWorld.WriteJson(Path.Combine(tree.TaskRoot("dddddddd"), "supervisor-identity.json"),
            new { runId = "dddddddd", pid = 103, processStartedAt = QualificationProcessWorld.StartedText(103) });
        QualificationWorld.WriteJson(Path.Combine(tree.TaskRoot("bbbbbbbb"), "own-last-run.json"),
            new { runId = "bbbbbbbb", phase = "build" });
        QualificationWorld.WriteJson(Path.Combine(tree.State("bbbbbbbb"), "last-run.json"), new { runId = "foreign" });
        tree.Invoke().ShouldBe(0);
        tree.Refused(running, "run-running");
        tree.Refused(lost, "run-unknown");
        tree.Refused(absent, "run-unknown");
        tree.Refused(finishing, "run-in-use");
        tree.World.Git.Calls.ShouldBeEmpty();
    }

    [Test]
    public void V4_minimum_age_is_since_completion_and_clamped_at_24_hours()
    {
        using var tree = new Tree();
        var young = tree.Add("aaaaaaaa", 10);
        var day = tree.Add("bbbbbbbb", 24);
        var less = tree.Add("cccccccc", 23);
        tree.Add("dddddddd", 2);
        tree.Invoke("--min-age-hours", "48").ShouldBe(0);
        tree.Refused(young, "too-young");
        tree.Refused(day, "too-young");
        tree.Invoke("--min-age-hours", "12").ShouldBe(0);
        tree.Refused(young, "too-young");
        tree.Refused(less, "too-young");
        tree.Row(day)["status"]!.ToString().ShouldBe("eligible");
    }

    [Test]
    public void V5_missing_shared_and_misbound_owners_fail_closed()
    {
        using var tree = new Tree();
        var orphan = Directory.CreateDirectory(tree.Checkout("aaaaaaaa")).FullName;
        var shared = tree.Add("bbbbbbbb");
        tree.Record("cccccccc", shared, null);
        tree.Live("cccccccc");
        tree.Add("eeeeeeee", 60);
        var wrong = tree.Add("dddddddd");
        QualificationWorld.WriteJson(Path.Combine(tree.TaskRoot("dddddddd"), "supervisor-identity.json"), new { runId = "other" });
        QualificationWorld.WriteJson(Path.Combine(tree.State("dddddddd"), "last-run.json"),
            new { runId = "other", completedAt = QualificationWorld.Now.AddDays(-4) });
        tree.Invoke().ShouldBe(0);
        tree.Refused(orphan, "no-launch-record");
        tree.Refused(shared, "run-running");
        tree.Refused(wrong, "run-unknown");
        tree.World.Git.Calls.ShouldBeEmpty();
    }

    [Test]
    public void V6_changed_source_moved_head_and_redirected_worktree_are_refused()
    {
        using var tree = new Tree();
        var dirty = tree.Add("aaaaaaaa");
        var moved = tree.Add("bbbbbbbb");
        var redirected = tree.Add("cccccccc");
        tree.Add("dddddddd", 60);
        tree.World.Git.Reply(a => a.Contains("status"), c => new NightlyGitResult(0, c.WorkingDirectory == dirty ? " M Program.cs" : ""));
        tree.World.Git.Reply(a => a.Contains("HEAD"), c => new NightlyGitResult(0,
            c.WorkingDirectory == moved ? new string('b', 40) : FakeGit.DefaultSha));
        tree.World.Git.Reply(a => a.Contains("--show-toplevel"), c =>
            new NightlyGitResult(0, c.WorkingDirectory == redirected ? tree.Root : c.WorkingDirectory));
        tree.Invoke().ShouldBe(0);
        tree.Refused(dirty, "tracked-changes");
        tree.Refused(moved, "head-moved");
        tree.Refused(redirected, "not-producer-owned");
    }

    [Test]
    public void V7_nested_link_alone_refuses_an_otherwise_eligible_checkout()
    {
        using var tree = new Tree();
        var nested = tree.Add("dddddddd");
        tree.Add("ffffffff", 60);
        tree.Invoke().ShouldBe(0);
        tree.Row(nested)["status"]!.ToString().ShouldBe("eligible");
        var calls = tree.World.Git.Calls.Count;
        using var inside = DirectoryLink.TryCreate(Path.Combine(nested, "obj"), tree.Logs);
        inside.ShouldNotBeNull();
        tree.Invoke().ShouldBe(0);
        tree.Refused(nested, "path-shape");
        tree.World.Git.Calls.Count.ShouldBe(calls);
    }

    [Test]
    public void V7_malformed_leaf_alone_is_refused_while_a_literal_sibling_qualifies()
    {
        using var tree = new Tree();
        var control = tree.Add("aaaaaaaa");
        var wrong = tree.Add("bbbbbbbb", path: Path.Combine(tree.Root, "checkout-old"));
        tree.Add("ffffffff", 60);
        tree.Invoke().ShouldBe(0);
        tree.Refused(wrong, "path-shape");
        tree.Row(control)["status"]!.ToString().ShouldBe("eligible");
        tree.World.Git.Calls.ShouldNotContain(c => c.WorkingDirectory == wrong);
    }

    [Test]
    [Arguments("outside")]
    [Arguments("link")]
    [Arguments("nonliteral")]
    public void V7_bad_path_and_its_effect_on_other_owners_are_distinct(string kind)
    {
        using var tree = new Tree();
        var control = tree.Add("aaaaaaaa");
        tree.Add("ffffffff", 60);
        tree.Invoke().ShouldBe(0);
        tree.Row(control)["status"]!.ToString().ShouldBe("eligible");
        var calls = tree.World.Git.Calls.Count;
        var bad = kind switch
        {
            "outside" => tree.World.Directory("checkout-bbbbbbbb"),
            "link" => tree.Checkout("bbbbbbbb"),
            _ => Path.Combine(tree.Root, ".", "checkout-bbbbbbbb")
        };
        using var link = kind == "link" ? DirectoryLink.TryCreate(bad, control) : null;
        if (kind == "link")
        {
            link.ShouldNotBeNull();
            tree.Record("bbbbbbbb", bad);
        }
        else tree.Add("bbbbbbbb", path: bad);
        tree.Invoke().ShouldBe(0);
        tree.Refused(bad, "path-shape");
        tree.Refused(control, "ambiguous-owner");
        tree.World.Git.Calls.Count.ShouldBe(calls);
    }

    [Test]
    public void V8_live_cross_owner_coordination_with_a_closed_handle_blocks_retirement()
    {
        using var tree = new Tree();
        var old = tree.Add("aaaaaaaa");
        tree.Add("bbbbbbbb", 60);
        var running = tree.Add("cccccccc", null);
        var root = Path.Combine(old, "shared");
        tree.Record("cccccccc", running, null, coordination: root);
        tree.Live("cccccccc");
        QualificationWorld.WriteJson(Path.Combine(tree.TaskRoot("aaaaaaaa"), "supervisor-identity.json"),
            new { runId = "aaaaaaaa", pid = 103, processStartedAt = QualificationProcessWorld.StartedText(103) });
        tree.World.Processes.Set(tree.World.Processes.CurrentPid, "alive");
        var gate = new ReleaseGateNativeLock(tree.World.Host());
        gate.Enter(root, "cccccccc", "rc").OwnsLock.ShouldBeTrue();
        var file = ReleaseGateNativeLock.LockPath(root);
        using (var probe = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None)) probe.Length.ShouldBeGreaterThan(0L);
        tree.Invoke().ShouldBe(0);
        tree.Refused(running, "run-running");
        tree.Refused(old, "evidence-inside-checkout");
        tree.Invoke("--apply", tree.Token).ShouldBe(0);
        tree.Refused(old, "evidence-inside-checkout");
        File.Exists(file).ShouldBeTrue();
    }

    [Test]
    public void V8_coordination_root_is_bound_even_before_lock_creation()
    {
        using var tree = new Tree();
        var old = tree.Add("aaaaaaaa");
        var other = tree.Add("bbbbbbbb", 60);
        tree.Invoke().ShouldBe(0);
        var token = tree.Token;
        tree.Record("bbbbbbbb", other, 60, coordination: Path.Combine(tree.Root, "shared"));
        tree.Invoke().ShouldBe(0);
        tree.Row(old)["status"]!.ToString().ShouldBe("eligible");
        tree.Token.ShouldNotBe(token);
        tree.Invoke("--apply", token).ShouldBe(2);
        tree.Record("bbbbbbbb", other, 60, coordination: Path.Combine(old, "shared"));
        tree.Invoke().ShouldBe(0);
        tree.Refused(old, "evidence-inside-checkout");
        tree.Record("bbbbbbbb", other, 60, coordination: "");
        tree.Invoke().ShouldBe(2);
        tree.Cleans.ShouldBeEmpty();
    }

    [Test]
    public void V8_native_lock_without_a_launch_owner_is_protected()
    {
        using var tree = new Tree();
        var old = tree.Add("aaaaaaaa");
        tree.Add("bbbbbbbb", 60);
        File.WriteAllText(ReleaseGateNativeLock.LockPath(old), "{}");
        tree.Invoke().ShouldBe(0);
        tree.Refused(old, "protected-content");
        tree.World.Git.Calls.ShouldBeEmpty();
    }

    [Test]
    public void V8_evidence_of_any_owner_and_database_files_are_protected()
    {
        using var tree = new Tree();
        var own = tree.Add("aaaaaaaa", log: Path.Combine(tree.Checkout("aaaaaaaa"), "log"));
        var other = tree.Add("bbbbbbbb");
        tree.Add("cccccccc", 60, log: Path.Combine(other, "results"));
        var timings = tree.Add("11111111");
        tree.Record("22222222", other, timing: Path.Combine(timings, "measurements"));
        var db = tree.Add("dddddddd");
        File.WriteAllText(Path.Combine(db, "production.sqlite"), "retain");
        var git = tree.Add("eeeeeeee");
        Directory.CreateDirectory(Path.Combine(git, "nested", ".git"));
        var evidence = tree.Add("ffffffff");
        tree.Untracked[evidence] = "!! docs/evidence/results.trx\0";
        tree.Invoke().ShouldBe(0);
        tree.Refused(own, "evidence-inside-checkout");
        tree.Refused(other, "evidence-inside-checkout");
        tree.Refused(timings, "evidence-inside-checkout");
        tree.Refused(db, "protected-content");
        tree.Refused(git, "protected-content");
        tree.Refused(evidence, "protected-content");
    }

    [Test]
    public void V9_unmarked_or_held_checkout_and_stale_preview_cannot_clean()
    {
        using var tree = new Tree();
        var unmarked = tree.Add("aaaaaaaa");
        File.Delete(Path.Combine(unmarked, ".antiphon-nightly-owned"));
        var held = tree.Add("bbbbbbbb");
        tree.Add("cccccccc", 60);
        var file = Path.Combine(held, "artifact");
        File.WriteAllText(file, "open");
        tree.Invoke().ShouldBe(0);
        tree.Refused(unmarked, "not-producer-owned");
        tree.Row(held)["status"]!.ToString().ShouldBe("eligible");
        var token = tree.Token;
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            tree.Invoke("--apply", token).ShouldBe(2);
            tree.Invoke().ShouldBe(0);
            tree.Refused(held, "held-or-unreadable");
        }
        if (OperatingSystem.IsWindows())
        {
            using var watcher = new FileSystemWatcher(held) { EnableRaisingEvents = true };
            watcher.EnableRaisingEvents.ShouldBeTrue();
            tree.World.ClearOutput();
            ReleaseCheckoutRetire.Run(["--release-root", tree.Root], tree.World.Host(), tree.World.Files).ShouldBe(0);
            tree.Refused(held, "held-or-unreadable");
        }
        tree.Cleans.ShouldBeEmpty();
    }

    [Test]
    public void V10_apply_rechecks_each_path_and_never_writes_records_or_retries()
    {
        using var tree = new Tree();
        var first = tree.Add("aaaaaaaa");
        var later = tree.Add("bbbbbbbb");
        tree.Add("cccccccc", 60);
        tree.Build(first);
        tree.Build(later);
        var before = tree.Evidence();
        tree.Invoke().ShouldBe(0);
        tree.Row(first)["status"]!.ToString().ShouldBe("eligible");
        tree.Row(later)["status"]!.ToString().ShouldBe("eligible");
        if (!OperatingSystem.IsWindows())
        {
            tree.Invoke("--apply", tree.Token).ShouldBe(2);
            tree.World.Error.ShouldContain("Windows");
            tree.Cleans.ShouldBeEmpty();
            tree.Evidence().ShouldBe(before);
            return;
        }
        tree.World.Git.Reply(a => a.Contains("clean"), _ =>
        {
            File.Delete(Path.Combine(later, ".antiphon-nightly-owned"));
            return new NightlyGitResult(1, "failed");
        });
        tree.Invoke("--apply", tree.Token).ShouldBe(1);
        tree.Evidence().ShouldBe(before);
        tree.Cleans.Single().WorkingDirectory.ShouldBe(first);
        tree.Row(first)["status"]!.ToString().ShouldBe("failed");
        tree.Refused(later, "not-producer-owned");
        tree.World.Git.Calls.All(c => c.Arguments[0] is "rev-parse" or "status" or "clean").ShouldBeTrue();
        tree.World.Git.Calls.Select(c => c.WorkingDirectory).Distinct().Order().ShouldBe(new[] { first, later });
    }
}
