using System.Diagnostics;
using Antiphon.SessionRunner;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// GitHub #263: herdr's <c>pane.process_info</c> on Windows lists one process per pane, so the client adds the pane
/// shell's other children from its own census before placement, launch and close read the list.
/// </summary>
public class HerdrPaneProcessCensusTests
{
    private static readonly DateTime T0 = new(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);

    [Test]
    public void A_nested_shell_an_editor_or_a_build_under_the_pane_shell_is_added_after_herdrs_own_entries()
    {
        // herdr 100 -> pane shell 200 -> nested pwsh 300 -> dotnet 301; and an editor 310 straight under the shell.
        var table = new Table(
            (100, 1, "herdr.exe", T0),
            (200, 100, "pwsh.exe", T0.AddSeconds(1)),
            (300, 200, "pwsh.exe", T0.AddSeconds(2)),
            (301, 300, "dotnet.exe", T0.AddSeconds(3)),
            (310, 200, "vim.exe", T0.AddSeconds(4)));
        table.Argvs[300] = ["pwsh", "-NoLogo", "-NoExit"];

        var result = HerdrPaneProcessCensus.Augment(ShellOnly(200), 100, T0, table, out var ran);

        ran.ShouldBeTrue();
        result.ForegroundProcesses!.Select(p => (p.Pid, p.Name, string.Join(' ', p.Argv!))).ShouldBe(
            new[] { (200, "pwsh.exe", "pwsh"), (300, "pwsh.exe", "pwsh -NoLogo -NoExit"), (310, "vim.exe", "vim.exe") },
            "herdr's entries first; a child whose command line cannot be read keeps its name as argv");
    }

    [Test]
    public void An_agent_herdr_recognised_stands_for_its_whole_branch()
    {
        // shell 200 -> cmd wrapper 300 -> node 301 (the agent herdr listed) -> git 302 and an MCP server 303.
        var table = new Table(
            (100, 1, "herdr.exe", T0),
            (200, 100, "pwsh.exe", T0.AddSeconds(1)),
            (300, 200, "cmd.exe", T0.AddSeconds(2)),
            (301, 300, "node.exe", T0.AddSeconds(3)),
            (302, 301, "git.exe", T0.AddSeconds(4)),
            (303, 301, "node.exe", T0.AddSeconds(5)));
        var agent = new HerdrPaneProcessInfo("w1:p1", 200, [new HerdrPaneProcess(301, "node.exe", ["node", "claude"])]);

        var result = HerdrPaneProcessCensus.Augment(agent, 100, T0, table, out var ran);

        ran.ShouldBeTrue();
        result.ShouldBeSameAs(agent, "the wrapper, git and the MCP server belong to the agent, so close checks see no foreign process");
    }

    [Test]
    public void An_idle_shell_gains_nothing()
    {
        var table = new Table((100, 1, "herdr.exe", T0), (200, 100, "pwsh.exe", T0.AddSeconds(1)));
        var idle = ShellOnly(200);

        HerdrPaneProcessCensus.Augment(idle, 100, T0, table, out var ran).ShouldBeSameAs(idle);
        ran.ShouldBeTrue();
    }

    [Test]
    public void Another_herdrs_pane_a_reused_pid_or_an_unreadable_table_is_left_as_herdr_reported_it()
    {
        var table = new Table(
            (100, 1, "herdr.exe", T0),
            (200, 100, "pwsh.exe", T0.AddSeconds(1)),
            (300, 200, "pwsh.exe", T0.AddSeconds(2)),
            (900, 1, "pwsh.exe", T0.AddSeconds(1)),
            (901, 900, "dotnet.exe", T0.AddSeconds(2)));

        HerdrPaneProcessCensus.Augment(ShellOnly(900), 100, T0, table, out var ran).ForegroundProcesses!.Count.ShouldBe(1);
        ran.ShouldBeFalse("the shell is not a child of the herdr we asked");
        HerdrPaneProcessCensus.Augment(ShellOnly(200), 100, T0.AddMinutes(1), table, out ran).ForegroundProcesses!.Count.ShouldBe(1);
        ran.ShouldBeFalse("a shell older than herdr is a reused pid");
        HerdrPaneProcessCensus.Augment(new HerdrPaneProcessInfo("w1:p1", null, []), 100, T0, table, out ran).ForegroundProcesses!.ShouldBeEmpty();
        ran.ShouldBeFalse("no shell pid");
        HerdrPaneProcessCensus.Augment(ShellOnly(200), 100, T0, new Table(), out ran).ForegroundProcesses!.Count.ShouldBe(1);
        ran.ShouldBeFalse("the shell is not in the table");
        HerdrPaneProcessCensus.Augment(ShellOnly(200), 100, T0, new Table { Unreadable = true }, out ran).ForegroundProcesses!.Count.ShouldBe(1);
        ran.ShouldBeFalse("the table could not be read");

        var reused = new Table(
            (100, 1, "herdr.exe", T0),
            (200, 100, "pwsh.exe", T0.AddSeconds(5)),
            (300, 200, "dotnet.exe", T0.AddSeconds(1)));
        HerdrPaneProcessCensus.Augment(ShellOnly(200), 100, T0, reused, out ran).ForegroundProcesses!.Count.ShouldBe(1,
            "a child that started before the shell names an earlier owner of the pid");
        ran.ShouldBeTrue();
    }

    [Test]
    public void The_connection_instance_id_carries_the_herdr_pid_and_start_time()
    {
        HerdrPaneProcessCensus.TryParseInstance($"1234:{T0.Ticks}", out var pid, out var started).ShouldBeTrue();
        (pid, started).ShouldBe((1234, (DateTime?)T0));
        HerdrPaneProcessCensus.TryParseInstance("77", out pid, out started).ShouldBeTrue();
        (pid, started).ShouldBe((77, (DateTime?)null));
        HerdrPaneProcessCensus.TryParseInstance(null, out _, out _).ShouldBeFalse();
        HerdrPaneProcessCensus.TryParseInstance("herdr:1", out _, out _).ShouldBeFalse();
        HerdrPaneProcessCensus.TryParseInstance("0:1", out _, out _).ShouldBeFalse();
    }

    [Test, Category("Integration")]
    [Timeout(60_000)]
    public async Task On_Windows_the_census_lists_a_real_child_of_a_shell_this_process_started(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            Skip.Test("GitHub #263: the census reads the Windows process table; herdr's Unix process_info lists the foreground job itself");

        // This test process plays herdr: it starts the pane shell, and the shell starts a child herdr would not list.
        using var self = Process.GetCurrentProcess();
        var herdrStarted = self.StartTime.ToUniversalTime();
        using var shell = Process.Start(new ProcessStartInfo("cmd.exe", "/d /c ping -n 30 127.0.0.1 >nul")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        try
        {
            var table = new WindowsHerdrProcessTable();
            var shellOnly = new HerdrPaneProcessInfo("w1:p1", shell.Id, [new HerdrPaneProcess(shell.Id, "cmd.exe", ["cmd.exe"])]);
            HerdrPaneProcess? ping = null;
            for (var i = 0; i < 200 && ping is null; i++)
            {
                var result = HerdrPaneProcessCensus.Augment(shellOnly, self.Id, herdrStarted, table, out var ran);
                ran.ShouldBeTrue("the shell is a child of this process");
                ping = result.ForegroundProcesses!.FirstOrDefault(p => p.Name.Equals("PING.EXE", StringComparison.OrdinalIgnoreCase));
                if (ping is null)
                    await Task.Delay(50, cancellationToken);
            }

            ping.ShouldNotBeNull("the census lists the shell's child");
            ping.Argv.ShouldNotBeNull().ShouldContain("127.0.0.1", "the command line is read from the process");
        }
        finally
        {
            try { shell.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await shell.WaitForExitAsync(CancellationToken.None);
        }
    }

    private static HerdrPaneProcessInfo ShellOnly(int shellPid) =>
        new("w1:p1", shellPid, [new HerdrPaneProcess(shellPid, "pwsh.exe", ["pwsh"])]);

    private sealed class Table(params (int Pid, int Parent, string Name, DateTime Started)[] rows) : IHerdrProcessTable
    {
        public bool Unreadable { get; init; }

        public Dictionary<int, IReadOnlyList<string>> Argvs { get; } = [];

        public IReadOnlyList<HerdrCensusProcess>? Snapshot() =>
            Unreadable ? null : rows.Select(r => new HerdrCensusProcess(r.Pid, r.Parent, r.Name)).ToList();

        public DateTime? StartedAtUtc(int pid) => rows.Where(r => r.Pid == pid).Select(r => (DateTime?)r.Started).FirstOrDefault();

        public IReadOnlyList<string>? Argv(int pid) => Argvs.GetValueOrDefault(pid);
    }
}
