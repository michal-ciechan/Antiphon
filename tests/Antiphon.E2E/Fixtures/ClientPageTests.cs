using System.IO.Abstractions;
using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.E2E.Fixtures;

/// <summary>
/// The page an E2E run serves (<see cref="ClientPage"/>) against a small client folder, a scripted build-slot broker and a
/// recording build command. Only <see cref="A_build_over_its_budget_is_killed_with_its_children"/> starts a process.
/// </summary>
[Category("Unit")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class ClientPageTests
{
    [Test]
    public void A_current_dist_is_served_without_node_a_slot_or_a_build()
    {
        using var w = new World();
        w.BuildDist();
        w.Write("src/App.test.tsx", World.Now);
        w.Write("src/lib/time.test.ts", World.Now);
        w.Write("src/App.stories.tsx", World.Now);
        w.Variables.Remove("PATH");

        w.Run().ShouldBe(w.PathOf("dist"));
        w.Calls.ShouldBeEmpty();
    }

    [Test]
    public void A_missing_dist_is_built_once_beside_it_and_the_next_run_reuses_the_page()
    {
        using var w = new World();

        var page = w.Run();

        File.ReadAllText(Path.Combine(page, "index.html")).ShouldBe("page 1");
        Directory.Exists(w.PathOf("dist")).ShouldBeFalse("client/dist belongs to the developer, the AppHost and qualification runs");
        w.Run().ShouldBe(page);
        w.Builds.ShouldBe(1);
        w.Calls.ShouldBe(["POST", "BUILD", "DELETE"], "one build, under one build slot");
    }

    [Test]
    [Arguments("src/pages/Board.tsx")]
    [Arguments("public/favicon.svg")]
    [Arguments("index.html")]
    [Arguments("package-lock.json")]
    [Arguments("vite.config.ts")]
    [Arguments("postcss.config.cjs")]
    public void A_dist_older_than_a_build_input_is_not_served_and_not_changed(string input)
    {
        using var w = new World();
        w.BuildDist();
        w.Save(input, World.Now.AddMinutes(-1));

        var page = w.Run();

        page.ShouldNotBe(w.PathOf("dist"));
        File.ReadAllText(Path.Combine(page, "index.html")).ShouldBe("page 1");
        File.ReadAllText(w.PathOf("dist/index.html")).ShouldBe("dist");
        File.GetLastWriteTimeUtc(w.PathOf("dist/index.html")).ShouldBe(World.DistBuilt);
    }

    [Test]
    public void A_changed_source_gets_a_new_folder_and_the_served_page_stays()
    {
        using var w = new World();
        var first = w.Run();
        w.Advance(TimeSpan.FromMinutes(2));
        w.Change();

        var second = w.Run();

        second.ShouldNotBe(first);
        File.ReadAllText(Path.Combine(first, "index.html")).ShouldBe("page 1", "a run may still serve it, and Windows cannot replace a folder with open files");
        File.ReadAllText(Path.Combine(second, "index.html")).ShouldBe("page 2");
    }

    [Test]
    public void A_page_unused_for_a_day_is_removed_by_the_next_build()
    {
        using var w = new World();
        var first = w.Run();
        w.Advance(TimeSpan.FromHours(20));
        w.Run().ShouldBe(first);
        w.Advance(TimeSpan.FromHours(20));
        w.Change();

        var second = w.Run();
        Directory.Exists(first).ShouldBeTrue("built 40 hours ago, but used 20 hours ago");

        w.Advance(TimeSpan.FromHours(5));
        w.Change();
        w.Run();
        Directory.Exists(first).ShouldBeFalse();
        Directory.Exists(second).ShouldBeTrue();
        Directory.EnumerateFiles(w.PathOf("node_modules/.tmp/e2e-page"), Path.GetFileName(first) + "*").ShouldBeEmpty();
    }

    [Test]
    public void A_page_that_another_run_serves_is_never_removed()
    {
        using var w = new World();
        using var running = w.Page();
        var served = running.Resolve();
        w.Advance(TimeSpan.FromHours(25));
        w.Change();

        w.Run();
        File.ReadAllText(Path.Combine(served, "index.html")).ShouldBe("page 1");

        // The run ends. The system does the same for a killed one.
        running.Dispose();
        w.Change();
        w.Run();
        Directory.Exists(served).ShouldBeFalse();
    }

    [Test]
    public void A_source_put_back_with_its_old_time_is_not_served_the_changed_page()
    {
        using var w = new World();
        var original = w.Run();
        File.Move(w.PathOf("src/App.tsx"), w.PathOf("src/App.tsx.bak"));
        w.Write("src/App.tsx", World.Now.AddMinutes(-1), "mutant");
        w.Advance(TimeSpan.FromMinutes(1));
        w.Run().ShouldNotBe(original);

        File.Move(w.PathOf("src/App.tsx.bak"), w.PathOf("src/App.tsx"), overwrite: true);

        w.Run().ShouldBe(original, "the page of exactly these sources exists already");
        w.Builds.ShouldBe(2);
    }

    [Test]
    [Arguments("src/Old.tsx", null)]
    [Arguments("src/New.tsx", "x")]
    [Arguments("src/App.tsx", "changed, with its old time")]
    [Arguments("public/favicon.svg", "changed, with its old time")]
    [Arguments("tsconfig.app.json", "x")]
    [Arguments(".env.local", "VITE_REVIEW_API=fake")]
    public void A_changed_new_or_deleted_input_makes_the_page_stale_whatever_its_time(string input, string? content)
    {
        using var w = new World();
        w.Write("src/Old.tsx", World.SourcesSaved);
        var first = w.Run();
        w.Advance(TimeSpan.FromMinutes(1));

        if (content is null) File.Delete(w.PathOf(input));
        else w.Write(input, World.SourcesSaved, content);

        w.Run().ShouldNotBe(first);
        w.Builds.ShouldBe(2);
    }

    [Test]
    public void A_variable_that_changes_the_build_makes_the_page_stale()
    {
        using var w = new World();
        var first = w.Run();
        w.Advance(TimeSpan.FromMinutes(1));
        w.Variables["VITE_REVIEW_API"] = "fake";
        w.Run().ShouldNotBe(first);
    }

    [Test]
    public void Inputs_saved_again_without_a_change_reuse_the_page()
    {
        using var w = new World();
        var page = w.Run();
        w.Advance(TimeSpan.FromMinutes(1));
        foreach (var input in new[] { "src/App.tsx", "package.json" }) w.Save(input, w.UtcNow);
        w.Write("src/App.test.tsx", w.UtcNow);

        w.Run().ShouldBe(page);
        w.Builds.ShouldBe(1);
    }

    // "x": changed and changed back, as git stash and git stash pop do.
    [Test]
    [Arguments("changed")]
    [Arguments("x")]
    public void A_source_saved_during_the_build_is_built_again_by_the_same_run(string content)
    {
        using var w = new World();
        w.OnBuild = _ =>
        {
            w.OnBuild = _ => 0;
            w.Advance(TimeSpan.FromSeconds(10));
            w.Write("src/App.tsx", w.UtcNow, content);
            return 0;
        };

        var page = w.Run();

        File.ReadAllText(Path.Combine(page, "index.html")).ShouldBe("page 2");
        w.Pages().ShouldBe([page], "the mixed page is gone");
        w.Calls.ShouldBe(["POST", "BUILD", "BUILD", "DELETE"], "both builds under one slot");
        w.Run().ShouldBe(page);
    }

    [Test]
    public void Sources_that_change_during_every_build_fail_the_run_with_a_changed_file()
    {
        using var w = new World();
        w.OnBuild = _ =>
        {
            w.Advance(TimeSpan.FromSeconds(10));
            w.Change();
            return 0;
        };

        var error = Should.Throw<InvalidOperationException>(() => w.Run()).Message;

        error.ShouldContain("src/App.tsx changed during the build");
        w.Builds.ShouldBe(2);
        w.Pages().ShouldBeEmpty();
        w.Calls[^1].ShouldBe("DELETE");
    }

    [Test]
    public async Task Two_runs_at_once_build_once_and_serve_the_same_page()
    {
        using var w = new World();
        using var building = new ManualResetEventSlim();
        using var secondWaits = new ManualResetEventSlim();
        w.OnBuild = _ =>
        {
            building.Set();
            secondWaits.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue("the second run never waited for the first");
            return 0;
        };
        var first = Task.Run(() => w.Run());
        building.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue("the first run never built");
        w.OnSleep = _ => secondWaits.Set(); // The clock stands still, so the wait has no end of its own.
        var second = Task.Run(() => w.Run());

        var pages = await Task.WhenAll(first, second);

        pages[1].ShouldBe(pages[0]);
        w.Builds.ShouldBe(1);
        w.Calls.Count(call => call == "DELETE").ShouldBe(2, "each run gives back the slot it took");
    }

    [Test]
    public void A_failed_build_names_the_command_and_its_output_and_publishes_nothing()
    {
        using var w = new World();
        w.OnBuild = child =>
        {
            w.Output.WriteLine("src/App.tsx(3,7): error TS2322: Type 'string' is not assignable to type 'number'.");
            return 2;
        };

        var error = Should.Throw<InvalidOperationException>(() => w.Run()).Message;

        error.ShouldContain("exit 2");
        error.ShouldContain("npm run build");
        error.ShouldContain("src/App.tsx(3,7): error TS2322");
        w.Calls.ShouldBe(["POST", "BUILD", "DELETE"], "a failed build gives its slot back");
        w.OnBuild = _ => 0;
        File.ReadAllText(Path.Combine(w.Run(), "index.html")).ShouldBe("page 2", "the failed output is never served");
    }

    [Test]
    public void A_build_that_exits_0_without_a_page_fails()
    {
        using var w = new World();
        w.OnBuild = child =>
        {
            File.Delete(Path.Combine(World.OutDir(child), "index.html"));
            return 0;
        };
        Should.Throw<InvalidOperationException>(() => w.Run()).Message.ShouldContain("index.html");
    }

    [Test]
    public void The_output_of_a_build_whose_run_was_killed_is_never_served()
    {
        using var w = new World();
        // The run dies while vite writes: the folder stays, nothing after the build happens.
        w.OnBuild = _ => throw new OutOfMemoryException("the run was killed");
        Should.Throw<OutOfMemoryException>(() => w.Run());
        w.OnBuild = _ => 0;

        File.ReadAllText(Path.Combine(w.Run(), "index.html")).ShouldBe("page 2");
    }

    [Test]
    public async Task A_build_over_its_budget_is_killed_with_its_children()
    {
        using var w = new World();
        w.UseSleepingNpm();
        var run = Task.Run(() => w.Run());
        int pid;
        try
        {
            SpinWait.SpinUntil(() => File.Exists(w.PathOf("grandchild.pid")) || run.IsCompleted, TimeSpan.FromSeconds(60)).ShouldBeTrue("npm never started its child");
            if (run.IsCompleted) await run;
            pid = int.Parse(File.ReadAllText(w.PathOf("grandchild.pid")));
            Alive(pid).ShouldBeTrue("the build still runs before the budget ends");
        }
        finally
        {
            w.Advance(ClientPage.Budget);
        }

        var error = (await Should.ThrowAsync<InvalidOperationException>(run)).Message;

        error.ShouldContain("was stopped");
        w.Calls.ShouldBe(["POST", "DELETE"]);
        SpinWait.SpinUntil(() => !Alive(pid), TimeSpan.FromSeconds(30)).ShouldBeTrue($"process {pid} of the killed build still runs");
    }

    /// <summary>TUnit ends a hook that takes longer without the build's output, and the runner, the database and the browser start after the page.</summary>
    [Test]
    public void The_whole_budget_ends_well_before_the_limit_of_a_hook() =>
        ClientPage.Budget.ShouldBeLessThanOrEqualTo(Defaults.HookTimeout - TimeSpan.FromMinutes(1));

    [Test]
    public void Waiting_for_the_slot_and_the_lock_counts_against_the_same_budget_as_the_build()
    {
        using var w = new World();
        w.SlotAnswer = () => w.UtcNow < World.Now.AddSeconds(90) ? World.SlotBusy : World.SlotFree;
        Directory.CreateDirectory(w.PathOf("node_modules/.tmp/e2e-page"));
        var otherRun = new FileStream(w.PathOf("node_modules/.tmp/e2e-page/build.lock"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        w.OnSleep = span =>
        {
            w.Advance(span);
            if (w.UtcNow > World.Now.AddSeconds(150)) otherRun.Dispose();
        };
        w.OnBuild = _ =>
        {
            w.Output.WriteLine("transforming (812) src/App.tsx");
            while (!w.Cancellation.IsCancellationRequested && w.UtcNow < World.Now.AddHours(1)) w.Advance(TimeSpan.FromSeconds(1));
            return BuildSlot.Interrupted;
        };

        var error = Should.Throw<InvalidOperationException>(() => w.Run()).Message;

        (w.UtcNow - World.Now).ShouldBeLessThanOrEqualTo(ClientPage.Budget + TimeSpan.FromSeconds(1));
        error.ShouldContain("was stopped");
        error.ShouldContain("waiting");
        error.ShouldContain("transforming (812) src/App.tsx");
    }

    [Test]
    public void A_lock_that_never_comes_free_ends_with_the_budget()
    {
        using var w = new World();
        Directory.CreateDirectory(w.PathOf("node_modules/.tmp/e2e-page"));
        using var otherRun = new FileStream(w.PathOf("node_modules/.tmp/e2e-page/build.lock"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);

        Should.Throw<InvalidOperationException>(() => w.Run()).Message.ShouldContain("build.lock");

        (w.UtcNow - World.Now).ShouldBeLessThanOrEqualTo(ClientPage.Budget + TimeSpan.FromSeconds(1));
        w.Calls.ShouldBe(["POST", "DELETE"]);
    }

    [Test]
    public void Without_node_the_run_stops_before_a_slot_or_a_build()
    {
        using var w = new World();
        w.Variables["PATH"] = w.PathOf("src");
        Refused(w).ShouldContain("Node.js is not on PATH");
    }

    [Test]
    public void Without_dependencies_the_run_stops_with_the_command_to_run()
    {
        using var w = new World();
        Directory.Delete(w.PathOf("node_modules"), recursive: true);
        Refused(w).ShouldContain($"client/node_modules is missing; run `npm --prefix \"{w.Client}\" ci`");
    }

    /// <summary>client/scripts/screens-capture.mjs links node_modules between checkouts like this.</summary>
    [Test]
    public void With_the_dependencies_of_another_checkout_the_run_stops_and_leaves_its_pages_alone()
    {
        using var other = new World();
        var otherPage = other.Run();
        using var w = new World();
        Directory.Delete(w.PathOf("node_modules"), recursive: true);
        Link(w.PathOf("node_modules"), other.PathOf("node_modules"));
        w.Advance(TimeSpan.FromHours(25));

        var error = Refused(w);

        error.ShouldContain("client/node_modules is a link");
        error.ShouldContain($"npm --prefix \"{w.Client}\" run build");
        File.Exists(Path.Combine(otherPage, "index.html")).ShouldBeTrue();
        w.BuildDist(w.UtcNow);
        w.Run().ShouldBe(w.PathOf("dist"));
    }

    [Test]
    public void With_dependencies_of_another_lock_the_run_stops_with_the_command_to_run()
    {
        using var w = new World();
        w.Write("package-lock.json", World.SourcesSaved, """{ "packages": { "": {}, "node_modules/vite": { "version": "9.0.0" } } }""");
        var error = Refused(w);
        error.ShouldContain("node_modules/vite: version locked 9.0.0, installed 8.0.0");
        error.ShouldContain($"npm --prefix \"{w.Client}\" ci");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void A_run_that_forbids_the_build_serves_only_client_dist(bool stale)
    {
        using var w = new World();
        w.Run(); // An earlier run's own page must not stand in for the dist this run was given.
        w.Calls.Clear();
        if (stale) w.BuildDist();
        if (stale) w.Write("src/App.tsx", World.Now.AddMinutes(-1));
        w.Variables[ClientPage.BuildVariable] = "never";

        var error = Refused(w);
        error.ShouldContain(ClientPage.BuildVariable);
        error.ShouldContain(stale ? "App.tsx" : "missing");

        w.BuildDist(World.Now);
        w.Run().ShouldBe(w.PathOf("dist"));
    }

    [Test]
    public void Inside_a_build_slot_the_build_takes_no_second_one()
    {
        using var w = new World();
        w.Variables[BuildSlotBroker.LeaseVariable] = "0d8f6f3a-8f0e-4c55-a2c1-6b8f5f0f7a11";
        w.Run();
        w.Calls.ShouldBe(["BUILD"]);
    }

    [Test]
    public void Without_a_free_slot_the_run_stops_instead_of_waiting_for_long()
    {
        using var w = new World { SlotAnswer = () => World.SlotBusy };
        var error = Should.Throw<InvalidOperationException>(() => w.Run()).Message;
        error.ShouldContain("build slot");
        error.ShouldContain("scripts/antiphon build-slot");
        w.Builds.ShouldBe(0);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void The_build_is_npm_run_build_into_an_own_folder(bool windows)
    {
        using var w = new World { Windows = windows };
        // npm.ps1 beside npm.cmd rebuilds its argument list from text, so Windows must start npm.cmd.
        foreach (var name in windows ? new[] { "npm.cmd", "npm.ps1", "node.exe" } : ["npm", "node"]) File.WriteAllText(Path.Combine(w.Bin, name), "");

        w.Run();

        var child = w.Children.ShouldHaveSingleItem();
        child.FileName.ShouldBe(Path.Combine(w.Bin, windows ? "npm.cmd" : "npm"));
        child.WorkingDirectory.ShouldBe(w.Client);
        child.Arguments.Take(4).ShouldBe(["run", "build", "--", "--outDir"]);
        child.Arguments[4].ShouldStartWith("node_modules/.tmp/", Case.Sensitive, "relative, so no path with spaces reaches cmd.exe");
    }

    private static string Refused(World w)
    {
        var error = Should.Throw<InvalidOperationException>(() => w.Run()).Message;
        w.Calls.ShouldBeEmpty();
        error.ShouldNotContain("\n");
        return error;
    }

    private static void Link(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }
        // A junction needs no privilege.
        using var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe") { ArgumentList = { "/d", "/c", "mklink", "/J", link, target } })!;
        mklink.WaitForExit();
        mklink.ExitCode.ShouldBe(0);
    }

    private static bool Alive(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private sealed class World : IDisposable, IBuildSlotChildren
    {
        public static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        public static readonly DateTime DistBuilt = Now.AddHours(-1);
        public static readonly DateTime SourcesSaved = Now.AddHours(-2);

        private readonly string _root = Directory.CreateTempSubdirectory("client-page-").FullName;
        private readonly ManualClock _clock = new() { Now = Now };
        private bool _realNpm;
        private int _changes;

        public World()
        {
            OnSleep = Advance;
            Directory.CreateDirectory(Bin);
            foreach (var name in new[] { "npm", "node" })
                File.WriteAllText(Path.Combine(Bin, OperatingSystem.IsWindows() ? name + (name == "npm" ? ".cmd" : ".exe") : name), "");
            Variables["PATH"] = Bin;
            // Nothing here may reach a real broker, even if the scripted one is left out by mistake.
            Variables["ANTIPHON_BUILD_SLOTS_URL"] = "http://127.0.0.1:1/build-slots";
            foreach (var source in new[] { "src/App.tsx", "public/favicon.svg", "index.html", "package.json", "vite.config.ts", "postcss.config.cjs" })
                Write(source, SourcesSaved);
            const string packages = """{ "packages": { "": {}, "node_modules/vite": { "version": "8.0.0" } } }""";
            Write("package-lock.json", SourcesSaved, packages);
            Write("node_modules/.package-lock.json", SourcesSaved, packages);
        }

        public string Client => Path.Combine(_root, "my checkout", "client");
        public string Bin => Path.Combine(_root, "bin");
        public Dictionary<string, string?> Variables { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Calls { get; } = [];
        public List<BuildSlotChild> Children { get; } = [];
        public int Builds => Children.Count;
        public bool Windows { get; init; } = OperatingSystem.IsWindows();
        public static readonly (int Status, string Body) SlotFree = (200, """{"leaseId":"5c0c5a4e-0f3e-4d3c-9a53-0f5d3c1f1b11","maxCpuCount":2}""");
        public static readonly (int Status, string Body) SlotBusy = (409, """{"type":"build_slot_busy","occupied":2,"budget":2,"queuePosition":1,"retryAfterMs":15000}""");
        public Func<(int Status, string Body)> SlotAnswer { get; set; } = () => SlotFree;
        public Func<BuildSlotChild, int> OnBuild { get; set; } = _ => 0;
        public Action<TimeSpan> OnSleep { get; set; }
        public CancellationToken Cancellation { get; private set; }
        public TextWriter Output { get; private set; } = TextWriter.Null;
        public DateTime UtcNow => _clock.Now;

        public string PathOf(string relative) => Path.Combine([Client, .. relative.Split('/')]);
        public static string OutDir(BuildSlotChild child) => Path.Combine(child.WorkingDirectory, child.Arguments[^1]);
        public void Advance(TimeSpan span) => _clock.Advance(span);

        public void Write(string relative, DateTime savedAt, string content = "x")
        {
            var path = PathOf(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            File.SetLastWriteTimeUtc(path, savedAt);
        }

        /// <summary>A source gets text it never had before.</summary>
        public void Change() => Write("src/App.tsx", UtcNow, "change " + ++_changes);

        /// <summary>Saves an existing file again, or a new one.</summary>
        public void Save(string relative, DateTime savedAt) =>
            Write(relative, savedAt, File.Exists(PathOf(relative)) ? File.ReadAllText(PathOf(relative)) : "x");

        public void BuildDist(DateTime? builtAt = null) => Write("dist/index.html", builtAt ?? DistBuilt, "dist");

        /// <summary>A run that stays until it is disposed.</summary>
        public ClientPage Page() => new(Client, Host);

        /// <summary>A whole run: resolves its page and ends.</summary>
        public string Run()
        {
            using var page = Page();
            return page.Resolve();
        }

        public string[] Pages() => Directory.GetDirectories(PathOf("node_modules/.tmp/e2e-page"));

        private BuildSlotHost Host(TextWriter output, CancellationToken cancellation)
        {
            Output = output;
            Cancellation = cancellation;
            return new BuildSlotHost
            {
                Out = output,
                Error = output,
                Clock = _clock,
                Sleep = span =>
                {
                    OnSleep(span);
                    Thread.Sleep(1);
                },
                Http = (method, _, _, _) =>
                {
                    Record(method);
                    return method == "DELETE" ? new NightlyReportHttpResponse(204, "") : new NightlyReportHttpResponse(SlotAnswer().Status, SlotAnswer().Body);
                },
                Children = _realNpm ? new BuildSlotProcesses(null, output, cancellation) : this,
                Processes = new NightlyProcessTable(),
                Variables = name => Variables.GetValueOrDefault(name),
                Files = new FileSystem(),
                Windows = Windows,
                Cancellation = cancellation,
            };
        }

        int IBuildSlotChildren.Run(BuildSlotChild child)
        {
            Record("BUILD");
            lock (Children) Children.Add(child);
            Directory.CreateDirectory(OutDir(child));
            File.WriteAllText(Path.Combine(OutDir(child), "index.html"), "page " + Children.Count);
            return OnBuild(child);
        }

        /// <summary>An npm that writes half a page, starts a child of its own and hangs.</summary>
        public void UseSleepingNpm()
        {
            _realNpm = true;
            if (OperatingSystem.IsWindows())
            {
                // cmd.exe runs npm.cmd, so this PowerShell is the grandchild.
                File.WriteAllText(Path.Combine(Bin, "npm.cmd"), "@echo off\r\n\"%SystemRoot%\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" -NoProfile -NonInteractive -Command \""
                    + "[void][IO.Directory]::CreateDirectory('%~5'); [IO.File]::WriteAllText('%~5/index.html', 'half'); "
                    + "[IO.File]::WriteAllText('pid.tmp', [string]$PID); [IO.File]::Move('pid.tmp', 'grandchild.pid'); Start-Sleep 120\"\r\n");
                return;
            }
            var npm = Path.Combine(Bin, "npm");
            File.WriteAllText(npm, "#!/bin/sh\nmkdir -p \"$5\"\necho half > \"$5/index.html\"\n/bin/sleep 120 &\necho $! > pid.tmp && mv pid.tmp grandchild.pid\nwait\n");
            File.SetUnixFileMode(npm, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Variables["PATH"] = Bin + ":/usr/bin:/bin";
        }

        private void Record(string call)
        {
            lock (Calls) Calls.Add(call);
        }

        /// <summary>Windows gives the folder of a killed process back a moment after its end.</summary>
        public void Dispose()
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    Directory.Delete(_root, recursive: true);
                    return;
                }
                catch (Exception e) when (attempt < 100 && e is (IOException or UnauthorizedAccessException))
                {
                    Thread.Sleep(100);
                }
            }
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<Alarm> _alarms = [];
        private DateTime _now;

        public DateTime Now
        {
            get { lock (_gate) return _now; }
            set => Set(_ => value);
        }

        public void Advance(TimeSpan span) => Set(now => now + span);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now.Ticks;
        public override DateTimeOffset GetUtcNow() => new(Now, TimeSpan.Zero);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var alarm = new Alarm(this, () => callback(state));
            alarm.Change(dueTime, period);
            lock (_gate) _alarms.Add(alarm);
            return alarm;
        }

        private void Set(Func<DateTime, DateTime> change)
        {
            List<Alarm> due;
            lock (_gate)
            {
                _now = change(_now);
                due = _alarms.Where(alarm => alarm.DueAt <= _now).ToList();
                _alarms.RemoveAll(due.Contains);
            }
            due.ForEach(alarm => alarm.Ring());
        }

        /// <summary>Rings once, when the clock is moved past its time.</summary>
        private sealed class Alarm(ManualClock clock, Action ring) : ITimer
        {
            public DateTime DueAt { get; private set; } = DateTime.MaxValue;
            public void Ring() => ring();

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock._gate) DueAt = dueTime < TimeSpan.Zero ? DateTime.MaxValue : clock._now + dueTime;
                return true;
            }

            public void Dispose()
            {
                lock (clock._gate) clock._alarms.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
