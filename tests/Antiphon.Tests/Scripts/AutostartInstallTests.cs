using System.IO.Abstractions.TestingHelpers;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// The always-on installers: the install-autostart and install-cleanup-task commands (Antiphon.Nightly.AutostartInstall; unit 36
/// of docs/superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md deleted scripts/install-autostart.ps1 and
/// scripts/install-cleanup-task.ps1). In process on a mock file system with a recording Task Scheduler and docker: the same
/// task names, the actions that run each command through the hidden PowerShell host, a disabled task kept disabled, the triggers
/// and settings the cmdlets built, the -AppHostOnly / -NoWatchdog / -NoAppHost selection, uninstall, the PowerShell host
/// choice and runbook G-1. No real task is registered (ScheduledTaskRegistryTests reads one disabled throwaway task back);
/// AntiphonCliLauncherTests runs the registered actions against a checkout whose published CLI is cli-echo.
/// </summary>
[Category("Unit")]
public sealed class AutostartInstallTests
{
    private const string Root = @"C:\src\Antiphon";
    private static readonly string Pwsh7 = Path.Combine(@"C:\Program Files", "PowerShell", "7", "pwsh.exe");
    private static readonly string DockerSettings = Path.Combine(@"C:\Users\op\AppData\Roaming", "Docker");

    /// <summary>A recording Task Scheduler: the registered definitions by name and every call in order.</summary>
    internal sealed class RecordingTasks : IScheduledTaskRegistry
    {
        public Dictionary<string, ScheduledTaskDefinition?> Registered { get; } = new(StringComparer.Ordinal);
        public List<string> Calls { get; } = [];

        public bool Exists(string name) => Registered.ContainsKey(name);

        public bool Disabled(string name) => Registered.TryGetValue(name, out var definition) && definition is { Enabled: false };

        public void Delete(string name)
        {
            Calls.Add("delete " + name);
            Registered.Remove(name);
        }

        public void Register(ScheduledTaskDefinition definition)
        {
            Calls.Add("register " + definition.Name);
            Registered[definition.Name] = definition;
        }
    }

    private sealed class World
    {
        public MockFileSystem Files { get; } = new();
        public RecordingTasks Tasks { get; } = new();
        public Dictionary<string, string> Variables { get; } = new(StringComparer.Ordinal)
        {
            ["ProgramFiles"] = @"C:\Program Files", ["LOCALAPPDATA"] = @"C:\Users\op\AppData\Local", ["APPDATA"] = @"C:\Users\op\AppData\Roaming",
            ["USERDOMAIN"] = "DESKTOP", ["USERNAME"] = "op",
        };
        public Dictionary<string, string> OnPath { get; } = new(StringComparer.Ordinal) { ["powershell.exe"] = @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe" };
        public List<(string[] Arguments, bool Capture)> Docker { get; } = [];
        public int DockerInfo { get; set; }
        public int ComposeUp { get; set; }
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 11, 24, 8, 30, 15, TimeSpan.Zero));
        public StringWriter Out { get; } = new();
        public StringWriter Error { get; } = new();

        public string Checkout { get; }

        // The checkout holds the compose file and launchers. A bare fixture lacks the CLI entry.
        public World(bool entry = true, string checkout = Root)
        {
            Checkout = checkout;
            Files.AddFile(Path.Combine(checkout, "docker-compose.dev.yml"), new MockFileData("services:\n  postgres:\n    image: postgres\n  redpanda:\n    image: redpanda\n"));
            if (entry) Files.AddFile(Path.Combine(checkout, "scripts", "antiphon.cmd"), new MockFileData("@echo off"));
            Files.AddFile(Path.Combine(checkout, "scripts", "autostart-apphost.ps1"), new MockFileData(""));
            Files.AddFile(Path.Combine(checkout, "scripts", "watchdog-apphost.ps1"), new MockFileData(""));
            Files.AddFile(Path.Combine(checkout, "scripts", "lib", "antiphon-cli.ps1"), new MockFileData(""));
            Files.AddFile(Pwsh7, new MockFileData(""));
        }

        public AutostartInstallMachine Machine() => new(Files, Tasks, name => Variables.GetValueOrDefault(name)!, name => OnPath.GetValueOrDefault(name)!,
            (arguments, capture) =>
            {
                Docker.Add((arguments.ToArray(), capture));
                return arguments[0] == "info" ? DockerInfo : ComposeUp;
            });

        private NightlyHost Host() => new()
        {
            Clock = Clock, Git = new FakeGit().Run, Launcher = new RecordingLauncher(), Processes = new FakeProcessTable(), Probe = new FakeHostProbe(), Out = Out,
            Error = Error, Trace = TextWriter.Null,
        };

        public int Install(params string[] arguments) => AutostartInstall.Run(AutostartInstallOptions.Parse(arguments, Checkout), Host(), Machine());

        public int Cleanup(params string[] arguments) => AutostartInstall.RunCleanupTask(CleanupTaskInstallOptions.Parse(arguments, Checkout), Host(), Machine());

        public ScheduledTaskDefinition Task(string name) => Tasks.Registered[name].ShouldNotBeNull(name);
    }

    // The hidden host exits with the entry's exit code (9: the entry never started).
    private static string Cli(string tail, string checkout = Root) =>
        Entry("antiphon.cmd", " " + tail, checkout);

    [Test]
    [Arguments("autostart-apphost.ps1")]
    [Arguments("watchdog-apphost.ps1")]
    [Arguments("lib/antiphon-cli.ps1")]
    public void Missing_selected_launcher_or_helper_preserves_existing_tasks(string missing)
    {
        var world = new World();
        world.Install().ShouldBe(0);
        var installed = world.Tasks.Registered.ToArray();
        world.Tasks.Calls.Clear();
        world.Docker.Clear();
        var path = Path.Combine([Root, "scripts", ..missing.Split('/')]);
        world.Files.RemoveFile(path);

        world.Install().ShouldBe(1);

        world.Error.ToString().ShouldContain("Missing " + path);
        world.Tasks.Calls.ShouldBeEmpty();
        world.Tasks.Registered.ToArray().ShouldBe(installed);
        world.Docker.ShouldBeEmpty();
    }

    private static string Entry(string script, string tail = "", string checkout = Root) =>
        (script.EndsWith(".ps1", StringComparison.Ordinal) ? "-ExecutionPolicy Bypass " : "")
        + "-NoProfile -NonInteractive -WindowStyle Hidden -Command \"& '" + Path.Combine(checkout, "scripts", script).Replace("'", "''") + "'" + tail
        + "; if ($null -eq $LASTEXITCODE) { exit 9 }; exit $LASTEXITCODE\"";

    [Test]
    public void Install_registers_the_four_tasks_and_uses_native_launchers_for_apphost()
    {
        var world = new World();
        world.Install().ShouldBe(0, world.Out.ToString() + world.Error);
        world.Tasks.Calls.ShouldBe(["register Antiphon Session Runner", "register Antiphon AppHost", "register Antiphon AppHost Watchdog",
            "register Antiphon AppHost Watchdog State Observer"]);
        const string user = @"DESKTOP\op";

        var runner = world.Task("Antiphon Session Runner");
        // autostart-session-runner.ps1 passed its own PID; $PID is the task's process, the host, which stays the recorded supervisor.
        runner.Action.ShouldBe(new ScheduledTaskAction(Pwsh7, Cli("autostart-session-runner --supervisor-pid $PID"), Root));
        if (OperatingSystem.IsWindows())
            runner.Action.Arguments.ShouldBe(@"-NoProfile -NonInteractive -WindowStyle Hidden -Command ""& 'C:\src\Antiphon\scripts\antiphon.cmd' autostart-session-runner"
                + @" --supervisor-pid $PID; if ($null -eq $LASTEXITCODE) { exit 9 }; exit $LASTEXITCODE""");
        runner.Triggers.ShouldBe([new ScheduledTaskTrigger(ScheduledTaskTriggerKind.Logon, UserId: user)]);
        (runner.UserId, runner.Enabled).ShouldBe((user, true));
        runner.Settings.ShouldBe(new ScheduledTaskSettings(true, true, true, "PT0S", 3, "PT1M"));
        runner.Description.ShouldBe("Starts the Antiphon session-runner daemon (port 17204) at logon so agents can run.");

        var appHost = world.Task("Antiphon AppHost");
        appHost.Action.ShouldBe(new ScheduledTaskAction(Pwsh7, Entry("autostart-apphost.ps1"), Root));
        appHost.Triggers.ShouldBe([new ScheduledTaskTrigger(ScheduledTaskTriggerKind.Logon, UserId: user, Delay: "PT1M")]);
        appHost.Settings.ShouldBe(new ScheduledTaskSettings(true, true, true, "PT1H", 2, "PT5M"));

        // The watchdog and the observer: logon + 15 min repeating every 2 min, and a repeating once trigger 2 min after the install.
        ScheduledTaskTrigger[] repeating =
        [
            new(ScheduledTaskTriggerKind.Logon, UserId: user, Delay: "PT15M", RepetitionInterval: "PT2M", RepetitionDuration: "P3650D"),
            new(ScheduledTaskTriggerKind.Once, StartBoundary: "2026-11-24T08:32:15Z", RepetitionInterval: "PT2M", RepetitionDuration: "P3650D"),
        ];
        var watchdog = world.Task("Antiphon AppHost Watchdog");
        watchdog.Action.ShouldBe(new ScheduledTaskAction(Pwsh7, Entry("watchdog-apphost.ps1"), Root));
        watchdog.Triggers.ShouldBe(repeating);
        watchdog.Settings.ShouldBe(new ScheduledTaskSettings(true, true, true, "PT30M"));
        watchdog.Description.ShouldContain("restarts AppHost after confirmed local failure. Never touches the session-runner on 17204.");
        var observer = world.Task("Antiphon AppHost Watchdog State Observer");
        observer.Action.ShouldBe(new ScheduledTaskAction(Pwsh7, Cli("apphost-watchdog-state-observer"), Root));
        foreach (var batchTask in new[] { runner, observer })
            batchTask.Action.Arguments.ShouldNotContain(".ps1", Case.Insensitive, batchTask.Name);
        foreach (var task in world.Tasks.Registered.Values)
        {
            task!.Enabled.ShouldBeTrue(task.Name);
            task.Description.ShouldNotContain(".ps1", Case.Insensitive, task.Name);
        }
        observer.Triggers.ShouldBe(repeating);
        observer.Settings.ShouldBe(new ScheduledTaskSettings(true, true, true, "PT5M"));

        world.Docker.Select(call => string.Join(" ", call.Arguments)).ShouldBe(["info", "compose -f " + Path.Combine(Root, "docker-compose.dev.yml") + " up -d"]);
        world.Out.ToString().ShouldContain("  PowerShell host for task: " + Pwsh7);
        world.Out.ToString().ShouldContain("Tasks run the checkout's launchers hidden and return the command's exit code.");
        world.Out.ToString().ShouldContain("Remove auto-start later:                            scripts\\antiphon.cmd install-autostart --uninstall");
    }

    // Re-registration never re-enables a task: the CARD-1744 maintenance end state keeps the AppHost logon task and the watchdog
    // disabled, and the AppHost autostart does not read the maintenance marker.
    [Test]
    public void A_disabled_task_is_re_registered_disabled()
    {
        var world = new World();
        world.Install().ShouldBe(0);
        foreach (var name in new[] { "Antiphon AppHost", "Antiphon AppHost Watchdog" })
            world.Tasks.Registered[name] = world.Task(name) with { Enabled = false };
        world.Tasks.Calls.Clear();
        world.Install("--apphost-only").ShouldBe(0, world.Error.ToString());
        world.Tasks.Calls.ShouldBe(["delete Antiphon AppHost", "register Antiphon AppHost", "delete Antiphon AppHost Watchdog", "register Antiphon AppHost Watchdog",
            "delete Antiphon AppHost Watchdog State Observer", "register Antiphon AppHost Watchdog State Observer"]);
        world.Task("Antiphon AppHost").Enabled.ShouldBeFalse();
        world.Task("Antiphon AppHost").Action.ShouldBe(new ScheduledTaskAction(Pwsh7, Entry("autostart-apphost.ps1"), Root), "the new action, still disabled");
        world.Task("Antiphon AppHost Watchdog").Enabled.ShouldBeFalse();
        world.Task("Antiphon AppHost Watchdog State Observer").Enabled.ShouldBeTrue();
        world.Task("Antiphon Session Runner").Enabled.ShouldBeTrue();
        world.Out.ToString().ShouldContain("  Task was disabled: re-registered disabled (enable it on purpose: Enable-ScheduledTask -TaskName 'Antiphon AppHost Watchdog').");

        world.Tasks.Registered["Antiphon Build Junk Cleanup"] = world.Task("Antiphon AppHost") with { Name = "Antiphon Build Junk Cleanup" };
        world.Out.GetStringBuilder().Clear();
        world.Cleanup().ShouldBe(0);
        world.Task("Antiphon Build Junk Cleanup").Enabled.ShouldBeFalse();
        world.Out.ToString().ShouldEndWith("(disabled, as it was)" + Environment.NewLine);
    }

    // The checkout path is a PowerShell single-quoted literal (every quote PowerShell reads as one doubled); a path the action
    // cannot carry through PowerShell, cmd.exe and dotnet is refused before docker or the Task Scheduler is touched.
    [Test]
    public void The_checkout_path_is_quoted_for_powershell_or_refused()
    {
        AutostartInstall.Quote(@"C:\it's a $PID `dir (1) & ^ !").ShouldBe(@"'C:\it''s a $PID `dir (1) & ^ !'");
        AutostartInstall.Quote("a\u2018b\u2019c\u201Ad\u201Be").ShouldBe("'a\u2018\u2018b\u2019\u2019c\u201A\u201Ad\u201B\u201Be'");
        foreach (var carried in new[] { @"C:\src\Antiphon", @"C:\it's a dir (1)", @"C:\a&b^c!d,e=f", @"C:\$x`y" })
            AutostartInstall.PathRefusal(carried).ShouldBeNull(carried);
        foreach (var refused in new[] { @"C:\a%OS%b", @"C:\a;b", @"C:\a[1]", @"C:\a]b", "C:\\a\"b", "", "  " })
            AutostartInstall.PathRefusal(refused).ShouldNotBeNull(refused);

        var quoted = new World(checkout: @"C:\it's a checkout");
        quoted.Install("--no-apphost").ShouldBe(0, quoted.Error.ToString());
        quoted.Task("Antiphon Session Runner").Action
            .ShouldBe(new ScheduledTaskAction(Pwsh7, Cli("autostart-session-runner --supervisor-pid $PID", @"C:\it's a checkout"), @"C:\it's a checkout"));

        var refusedWorld = new World(checkout: @"C:\a%USERNAME%b");
        refusedWorld.Install().ShouldBe(1);
        refusedWorld.Error.ToString().Trim().ShouldBe(@"install-autostart: the checkout path holds '%', which a task action cannot carry through PowerShell, cmd.exe and dotnet"
            + @" (refused: % ; [ ] ""): C:\a%USERNAME%b");
        refusedWorld.Docker.ShouldBeEmpty();
        refusedWorld.Tasks.Calls.ShouldBeEmpty();
        refusedWorld.Cleanup().ShouldBe(1);
        refusedWorld.Error.ToString().ShouldContain("install-cleanup-task: the checkout path holds '%'");
        refusedWorld.Tasks.Calls.ShouldBeEmpty();
    }

    [Test]
    public void Reinstall_replaces_each_task_and_apphost_only_leaves_the_runner_alone()
    {
        var world = new World();
        world.Install().ShouldBe(0);
        world.Tasks.Calls.Clear();
        world.Install("--apphost-only").ShouldBe(0);
        world.Tasks.Calls.ShouldBe(["delete Antiphon AppHost", "register Antiphon AppHost", "delete Antiphon AppHost Watchdog", "register Antiphon AppHost Watchdog",
            "delete Antiphon AppHost Watchdog State Observer", "register Antiphon AppHost Watchdog State Observer"]);
        world.Out.ToString().ShouldContain("Existing 'Antiphon Session Runner' left untouched.");
    }

    [Test]
    public void Installer_keeps_observer_when_NoWatchdog_and_skips_it_only_for_NoAppHost()
    {
        var noWatchdog = new World();
        noWatchdog.Files.RemoveFile(Path.Combine(Root, "scripts", "watchdog-apphost.ps1"));
        noWatchdog.Install("--no-watchdog").ShouldBe(0);
        noWatchdog.Tasks.Registered.Keys.ShouldBe(["Antiphon Session Runner", "Antiphon AppHost", "Antiphon AppHost Watchdog State Observer"], ignoreOrder: true);
        var noAppHost = new World();
        noAppHost.Files.RemoveFile(Path.Combine(Root, "scripts", "autostart-apphost.ps1"));
        noAppHost.Files.RemoveFile(Path.Combine(Root, "scripts", "watchdog-apphost.ps1"));
        noAppHost.Files.RemoveFile(Path.Combine(Root, "scripts", "lib", "antiphon-cli.ps1"));
        noAppHost.Install("--no-apphost").ShouldBe(0);
        noAppHost.Tasks.Registered.Keys.ShouldBe(["Antiphon Session Runner"]);
        noAppHost.Out.ToString().ShouldContain(@"Start the app by hand with:  scripts\antiphon.cmd dev-aspire");
        var noObserver = new World();
        noObserver.Install("--no-watchdog-state-observer").ShouldBe(0);
        noObserver.Tasks.Registered.Keys.ShouldNotContain("Antiphon AppHost Watchdog State Observer");
        noObserver.Tasks.Registered.Keys.ShouldContain("Antiphon AppHost Watchdog");
        // Detection only: the installer never disables the watchdog (set-apphost-maintenance does, after its marker).
        noWatchdog.Tasks.Calls.ShouldNotContain(call => call.StartsWith("disable", StringComparison.Ordinal));
    }

    [Test]
    public void Uninstall_removes_the_selection_and_leaves_postgres()
    {
        var world = new World();
        world.Install().ShouldBe(0);
        world.Tasks.Calls.Clear();
        world.Docker.Clear();
        world.Install("--uninstall", "--apphost-only").ShouldBe(0);
        world.Tasks.Calls.ShouldBe(["delete Antiphon AppHost", "delete Antiphon AppHost Watchdog", "delete Antiphon AppHost Watchdog State Observer"]);
        world.Tasks.Registered.Keys.ShouldBe(["Antiphon Session Runner"]);
        world.Install("--uninstall").ShouldBe(0);
        world.Tasks.Registered.ShouldBeEmpty();
        world.Out.ToString().ShouldContain("No such task - nothing to do.");
        world.Out.ToString().ShouldContain("  docker compose -f \"" + Path.Combine(Root, "docker-compose.dev.yml") + "\" down");
        world.Docker.ShouldBeEmpty("uninstall never touches docker");
    }

    [Test]
    public void A_missing_cli_entry_or_a_failed_compose_registers_nothing()
    {
        var bare = new World(entry: false);
        bare.Install().ShouldBe(1);
        bare.Error.ToString().Trim().ShouldBe("install-autostart: Missing " + Path.Combine(Root, "scripts", "antiphon.cmd"));
        bare.Tasks.Calls.ShouldBeEmpty();
        bare.Docker.ShouldBeEmpty();
        bare.Cleanup().ShouldBe(1);
        bare.Error.ToString().ShouldContain("install-cleanup-task: Missing " + Path.Combine(Root, "scripts", "antiphon.cmd"));
        bare.Tasks.Calls.ShouldBeEmpty();

        var failed = new World { ComposeUp = 1 };
        failed.Install().ShouldBe(1);
        failed.Error.ToString().ShouldContain("docker compose up failed.");
        failed.Tasks.Calls.ShouldBeEmpty();

        // Docker Desktop down: the compose step is skipped and the tasks still registered.
        var down = new World { DockerInfo = 1 };
        down.Install().ShouldBe(0);
        var info = down.Docker.ShouldHaveSingleItem();
        (string.Join(" ", info.Arguments), info.Capture).ShouldBe(("info", true));
        down.Out.ToString().ShouldContain("Docker Desktop is not running - start it, then re-run this command.");
        down.Tasks.Registered.Count.ShouldBe(4);
    }

    [Test]
    public void Runbook_g1_keeps_the_desktop_postgres_down_and_docker_autostart_is_reported()
    {
        var world = new World();
        world.Variables[DevCompose.SkipVariable] = "1";
        world.Files.AddFile(Path.Combine(DockerSettings, "settings-store.json"), new MockFileData("{\"AutoStart\":true}"));
        world.Install().ShouldBe(0);
        world.Docker.Last().Arguments.ShouldBe(["compose", "-f", Path.Combine(Root, "docker-compose.dev.yml"), "up", "-d", "--no-deps", "redpanda"]);
        world.Out.ToString().ShouldContain("ANTIPHON_SKIP_DEV_POSTGRES=1: the desktop Postgres is not brought up");
        world.Out.ToString().ShouldContain("Docker Desktop AutoStart is ON");
        var off = new World();
        off.Files.AddFile(Path.Combine(DockerSettings, "settings-store.json"), new MockFileData("{\"Other\":1}"));
        off.Files.AddFile(Path.Combine(DockerSettings, "settings.json"), new MockFileData("{\"AutoStart\":false}"));
        off.Install().ShouldBe(0);
        off.Out.ToString().ShouldContain("appears OFF");
    }

    [Test]
    public void The_task_host_is_pwsh_7_never_a_pinned_msix_path()
    {
        var world = new World();
        AutostartInstall.PowerShellHost(world.Machine()).ShouldBe(Pwsh7);
        world.Files.RemoveFile(Pwsh7);
        var alias = Path.Combine(@"C:\Users\op\AppData\Local", "Microsoft", "WindowsApps", "pwsh.exe");
        world.Files.AddFile(alias, new MockFileData(""));
        AutostartInstall.PowerShellHost(world.Machine()).ShouldBe(alias, "the per-user alias is version-independent");
        world.Files.RemoveFile(alias);
        var pinned = @"C:\Program Files\WindowsApps\Microsoft.PowerShell_7.6.4.0_x64__8wekyb3d8bbwe\pwsh.exe";
        world.Files.AddFile(pinned, new MockFileData(""));
        world.OnPath["pwsh.exe"] = pinned;
        AutostartInstall.PowerShellHost(world.Machine()).ShouldBe(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe");
    }

    [Test]
    public void Cleanup_task_registers_the_weekly_and_logon_build_junk_cleanup()
    {
        var world = new World();
        world.OnPath["pwsh"] = @"C:\Tools\pwsh.exe";
        world.Cleanup().ShouldBe(0);
        var task = world.Task("Antiphon Build Junk Cleanup");
        // cleanup-build-junk.ps1's arguments (-RepoRoot, its checkout, and -SkipIfModifiedWithinMinutes 60); no working directory, as before.
        task.Action.ShouldBe(new ScheduledTaskAction(@"C:\Tools\pwsh.exe",
            Cli("cleanup-build-junk --repo-root '" + Root + "' --skip-if-modified-within-minutes 60"), null!));
        task.Triggers.ShouldBe([
            new ScheduledTaskTrigger(ScheduledTaskTriggerKind.Weekly, StartBoundary: "2026-11-24T09:00:00Z", DaysOfWeek: 2, WeeksInterval: 1),
            new ScheduledTaskTrigger(ScheduledTaskTriggerKind.Logon, UserId: @"DESKTOP\op"),
        ]);
        task.Settings.ShouldBe(new ScheduledTaskSettings(false, false, true, "PT2H"));
        world.Out.ToString().Trim().ShouldBe("Registered task 'Antiphon Build Junk Cleanup' (weekly Mon 09:00 + at logon) running "
            + Path.Combine(Root, "scripts", "antiphon.cmd") + " cleanup-build-junk");
        world.Cleanup().ShouldBe(0);
        world.Tasks.Calls.ShouldBe(["register Antiphon Build Junk Cleanup", "delete Antiphon Build Junk Cleanup", "register Antiphon Build Junk Cleanup"]);
        world.Cleanup("--uninstall").ShouldBe(0);
        world.Cleanup("--uninstall").ShouldBe(0, "an absent task is not an error");
        world.Tasks.Registered.ShouldBeEmpty();
        var noPwsh = new World();
        noPwsh.Cleanup().ShouldBe(0);
        noPwsh.Task("Antiphon Build Junk Cleanup").Action.Execute.ShouldBe("powershell.exe");
    }

    [Test]
    public void Start_boundaries_are_utc_to_the_second_as_the_cmdlets_wrote_them()
    {
        AutostartInstall.Boundary(new DateTimeOffset(2026, 7, 1, 9, 0, 0, TimeSpan.FromHours(1))).ShouldBe("2026-07-01T08:00:00Z");
        AutostartInstall.Boundary(new DateTimeOffset(2026, 11, 24, 7, 13, 47, 512, TimeSpan.Zero)).ShouldBe("2026-11-24T07:13:47Z");
        AutostartInstall.Duration(TimeSpan.FromDays(3650)).ShouldBe("P3650D");
        AutostartInstall.Duration(TimeSpan.Zero).ShouldBe("PT0S");
        AutostartInstall.Duration(TimeSpan.FromMinutes(2)).ShouldBe("PT2M");
    }
}
