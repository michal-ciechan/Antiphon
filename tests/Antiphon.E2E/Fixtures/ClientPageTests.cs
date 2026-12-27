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

        w.Page().Resolve().ShouldBe(w.PathOf("dist"));
        w.Calls.ShouldBeEmpty();
    }

    [Test]
    public void A_missing_dist_is_built_once_beside_it_and_the_next_run_reuses_the_page()
    {
        using var w = new World();

        var page = w.Page().Resolve();

        File.ReadAllText(Path.Combine(page, "index.html")).ShouldBe("page 1");
        Directory.Exists(w.PathOf("dist")).ShouldBeFalse("client/dist belongs to the developer, the AppHost and qualification runs");
        w.Page().Resolve().ShouldBe(page);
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

        var page = w.Page().Resolve();

        page.ShouldNotBe(w.PathOf("dist"));
        File.ReadAllText(Path.Combine(page, "index.html")).ShouldBe("page 1");
        File.ReadAllText(w.PathOf("dist/index.html")).ShouldBe("dist");
        File.GetLastWriteTimeUtc(w.PathOf("dist/index.html")).ShouldBe(World.DistBuilt);
    }

    [Test]
    public void A_newer_source_gets_a_new_folder_and_the_served_page_stays()
    {
        using var w = new World();
        var first = w.Page().Resolve();
        w.Advance(TimeSpan.FromMinutes(2));
        w.Write("src/App.tsx", w.UtcNow.AddMinutes(-1));

        var second = w.Page().Resolve();

        second.ShouldNotBe(first);
        File.ReadAllText(Path.Combine(first, "index.html")).ShouldBe("page 1", "a run may still serve it, and Windows cannot replace a folder with open files");
        File.ReadAllText(Path.Combine(second, "index.html")).ShouldBe("page 2");
    }

    [Test]
    public void A_page_older_than_a_day_is_removed_by_the_next_build()
    {
        using var w = new World();
        var first = w.Page().Resolve();
        w.Advance(TimeSpan.FromHours(25));
        w.Write("src/App.tsx", w.UtcNow.AddMinutes(-1));

        var second = w.Page().Resolve();

        Directory.Exists(first).ShouldBeFalse();
        w.Page().Resolve().ShouldBe(second);
    }

    [Test]
    public void A_source_saved_during_the_build_makes_the_page_stale()
    {
        using var w = new World();
        w.OnBuild = _ =>
        {
            w.Advance(TimeSpan.FromSeconds(10));
            w.Write("src/App.tsx", w.UtcNow.AddSeconds(-5));
            return 0;
        };
        w.Page().Resolve();
        w.OnBuild = _ => 0;

        File.ReadAllText(Path.Combine(w.Page().Resolve(), "index.html")).ShouldBe("page 2");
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
        var first = Task.Run(() => w.Page().Resolve());
        building.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue("the first run never built");
        w.OnSleep = secondWaits.Set;
        var second = Task.Run(() => w.Page().Resolve());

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

        var error = Should.Throw<InvalidOperationException>(() => w.Page().Resolve()).Message;

        error.ShouldContain("exit 2");
        error.ShouldContain("npm run build");
        error.ShouldContain("src/App.tsx(3,7): error TS2322");
        w.Calls.ShouldBe(["POST", "BUILD", "DELETE"], "a failed build gives its slot back");
        w.OnBuild = _ => 0;
        File.ReadAllText(Path.Combine(w.Page().Resolve(), "index.html")).ShouldBe("page 2", "the failed output is never served");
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
        Should.Throw<InvalidOperationException>(() => w.Page().Resolve()).Message.ShouldContain("index.html");
    }

    [Test]
    public void The_output_of_a_build_whose_run_was_killed_is_never_served()
    {
        using var w = new World();
        // The run dies while vite writes: the folder stays, nothing after the build happens.
        w.OnBuild = _ => throw new OutOfMemoryException("the run was killed");
        Should.Throw<OutOfMemoryException>(() => w.Page().Resolve());
        w.OnBuild = _ => 0;

        File.ReadAllText(Path.Combine(w.Page().Resolve(), "index.html")).ShouldBe("page 2");
    }

    [Test]
    public void A_build_over_its_budget_is_killed_with_its_children()
    {
        using var w = new World();
        w.UseSleepingNpm();

        var error = Should.Throw<InvalidOperationException>(() => w.Page(TimeSpan.FromSeconds(2)).Resolve()).Message;

        error.ShouldContain("did not finish within");
        w.Calls.ShouldBe(["POST", "DELETE"]);
        // Absent when this host needed the whole budget to start the shell: then there was no grandchild either.
        if (File.Exists(w.PathOf("grandchild.pid")))
        {
            var pid = int.Parse(File.ReadAllText(w.PathOf("grandchild.pid")));
            SpinWait.SpinUntil(() => !Alive(pid), TimeSpan.FromSeconds(30)).ShouldBeTrue($"process {pid} of the killed build still runs");
        }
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
        w.Page().Resolve(); // An earlier run's own page must not stand in for the dist this run was given.
        w.Calls.Clear();
        if (stale) w.BuildDist();
        if (stale) w.Write("src/App.tsx", World.Now.AddMinutes(-1));
        w.Variables[ClientPage.BuildVariable] = "never";

        var error = Refused(w);
        error.ShouldContain(ClientPage.BuildVariable);
        error.ShouldContain(stale ? "App.tsx" : "missing");

        w.BuildDist(World.Now);
        w.Page().Resolve().ShouldBe(w.PathOf("dist"));
    }

    [Test]
    public void Inside_a_build_slot_the_build_takes_no_second_one()
    {
        using var w = new World();
        w.Variables[BuildSlotBroker.LeaseVariable] = "0d8f6f3a-8f0e-4c55-a2c1-6b8f5f0f7a11";
        w.Page().Resolve();
        w.Calls.ShouldBe(["BUILD"]);
    }

    [Test]
    public void Without_a_free_slot_the_run_stops_instead_of_waiting_for_long()
    {
        using var w = new World { SlotAnswer = (409, """{"type":"build_slot_busy","occupied":2,"budget":2,"queuePosition":1,"retryAfterMs":15000}""") };
        var error = Should.Throw<InvalidOperationException>(() => w.Page().Resolve()).Message;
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

        w.Page().Resolve();

        var child = w.Children.ShouldHaveSingleItem();
        child.FileName.ShouldBe(Path.Combine(w.Bin, windows ? "npm.cmd" : "npm"));
        child.WorkingDirectory.ShouldBe(w.Client);
        child.Arguments.Take(4).ShouldBe(["run", "build", "--", "--outDir"]);
        child.Arguments[4].ShouldStartWith("node_modules/.tmp/", Case.Sensitive, "relative, so no path with spaces reaches cmd.exe");
    }

    private static string Refused(World w)
    {
        var error = Should.Throw<InvalidOperationException>(() => w.Page().Resolve()).Message;
        w.Calls.ShouldBeEmpty();
        error.ShouldNotContain("\n");
        return error;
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

        public World()
        {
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
        public (int Status, string Body) SlotAnswer { get; init; } = (200, """{"leaseId":"5c0c5a4e-0f3e-4d3c-9a53-0f5d3c1f1b11","maxCpuCount":2}""");
        public Func<BuildSlotChild, int> OnBuild { get; set; } = _ => 0;
        public Action OnSleep { get; set; } = () => { };
        public TextWriter Output { get; private set; } = TextWriter.Null;
        public DateTime UtcNow => _clock.Now;

        public string PathOf(string relative) => Path.Combine([Client, .. relative.Split('/')]);
        public static string OutDir(BuildSlotChild child) => Path.Combine(child.WorkingDirectory, child.Arguments[^1]);
        public void Advance(TimeSpan span) => _clock.Now += span;

        public void Write(string relative, DateTime savedAt, string content = "x")
        {
            var path = PathOf(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            File.SetLastWriteTimeUtc(path, savedAt);
        }

        /// <summary>Saves an existing file again, or a new one.</summary>
        public void Save(string relative, DateTime savedAt) =>
            Write(relative, savedAt, File.Exists(PathOf(relative)) ? File.ReadAllText(PathOf(relative)) : "x");

        public void BuildDist(DateTime? builtAt = null) => Write("dist/index.html", builtAt ?? DistBuilt, "dist");

        public ClientPage Page(TimeSpan? budget = null) =>
            new(Client, Host) { BuildBudget = budget ?? TimeSpan.FromMinutes(3) };

        private BuildSlotHost Host(TextWriter output, CancellationToken cancellation)
        {
            Output = output;
            return new BuildSlotHost
            {
                Out = output,
                Error = output,
                Clock = _clock,
                Sleep = span =>
                {
                    OnSleep();
                    Thread.Sleep(1);
                    _clock.Now += span;
                },
                Http = (method, _, _, _) =>
                {
                    Record(method);
                    return method == "DELETE" ? new NightlyReportHttpResponse(204, "") : new NightlyReportHttpResponse(SlotAnswer.Status, SlotAnswer.Body);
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
                File.WriteAllText(Path.Combine(Bin, "npm.cmd"), "@echo off\r\nmkdir \"%~5\"\r\necho half> \"%~5\\index.html\"\r\n"
                    + "\"%SystemRoot%\\System32\\ping.exe\" -n 120 127.0.0.1 >nul\r\n");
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

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }

    private sealed class ManualClock : TimeProvider
    {
        private readonly object _gate = new();
        private DateTime _now;

        public DateTime Now
        {
            get { lock (_gate) return _now; }
            set { lock (_gate) _now = value; }
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now.Ticks;
        public override DateTimeOffset GetUtcNow() => new(Now, TimeSpan.Zero);
    }
}
