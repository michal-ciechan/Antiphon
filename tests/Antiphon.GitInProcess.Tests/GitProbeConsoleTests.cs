using System.Diagnostics;
using System.Runtime.InteropServices;
using Antiphon.GitInProcess;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// Group-110 round 41. The git config/var probes of the in-process reads (<see cref="GitProbeConsole"/>) keep a console
/// of their own (CreateNoWindow) unless the host opted in (the checkpoint tool), and then only while this process has a
/// console to share. The server and the session runner never opt in, so their probes start exactly as before. Real git
/// and real children: the console flag each probe started with is read through the probe's own start information.
/// </summary>
[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
[NotInParallel(nameof(GitProbeConsoleTests))]
public sealed class GitProbeConsoleTests
{
    [Test]
    public void probe_needs_its_own_console_unless_an_opted_in_windows_host_has_one()
    {
        GitProbeConsole.NeedsOwnConsole(shareRequested: false, windows: true, consoleProcesses: 2).ShouldBeTrue("the server's default");
        GitProbeConsole.NeedsOwnConsole(shareRequested: false, windows: true, consoleProcesses: 0).ShouldBeTrue();
        GitProbeConsole.NeedsOwnConsole(shareRequested: true, windows: true, consoleProcesses: 2).ShouldBeFalse("an opted-in host with a console");
        GitProbeConsole.NeedsOwnConsole(shareRequested: true, windows: true, consoleProcesses: 0).ShouldBeTrue("no console to share");
        GitProbeConsole.NeedsOwnConsole(shareRequested: true, windows: false, consoleProcesses: 2).ShouldBeTrue("off Windows the flag stays as it was");
    }

    [Test]
    [Timeout(60_000)]
    public void status_probes_keep_their_own_console_unless_the_host_opted_in(CancellationToken cancellationToken)
    {
        var shared = OperatingSystem.IsWindows() && GetConsoleProcessList(new uint[1], 1) > 0;
        var before = GitProbeConsole.ShareRequested;
        try
        {
            GitProbeConsole.ShareRequested = false;
            var server = ProbeStarts();
            server.ShouldNotBeEmpty("a fresh environment is asked of git");
            server.ShouldAllBe(own => own, "a host that did not opt in gives every probe a console of its own");

            GitProbeConsole.ShareRequested = true;
            var tool = ProbeStarts();
            tool.ShouldNotBeEmpty("a fresh environment is asked of git");
            tool.ShouldAllBe(own => own == !shared, shared ? "an opted-in host shares its console" : "no console here to share");
        }
        finally
        {
            GitProbeConsole.ShareRequested = before;
        }
    }

    // A probe that shared this console and ended with STATUS_CONTROL_C_EXIT took the host's interrupt: not asked. The same
    // exit from a probe with a console of its own is the child's answer, returned as before. No console event is sent.
    [Test]
    [Timeout(30_000)]
    public void shared_console_interrupt_exit_reads_as_not_asked(CancellationToken cancellationToken)
    {
        GitProbeConsole.EndedByConsoleInterrupt(sharedConsole: true, GitProbeConsole.StatusControlCExit).ShouldBeTrue();
        GitProbeConsole.EndedByConsoleInterrupt(sharedConsole: false, GitProbeConsole.StatusControlCExit).ShouldBeFalse();
        GitProbeConsole.EndedByConsoleInterrupt(sharedConsole: true, 1).ShouldBeFalse();
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("STATUS_CONTROL_C_EXIT is a Windows status");
            return;
        }

        ProcessStartInfo Exit() => new(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            ArgumentList = { "/d", "/c", "exit " + GitProbeConsole.StatusControlCExit.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
        };
        var before = GitProbeConsole.ShareRequested;
        try
        {
            GitProbeConsole.ShareRequested = false;
            GitProbeConsole.Run(Exit()).ShouldNotBeNull("a probe with its own console answers").Exit.ShouldBe(GitProbeConsole.StatusControlCExit);
            GitProbeConsole.ShareRequested = true;
            var shared = GetConsoleProcessList(new uint[1], 1) > 0;
            var result = GitProbeConsole.Run(Exit());
            if (shared) result.ShouldBeNull("a shared-console probe's interrupt exit is not an answer");
            else result.ShouldNotBeNull().Exit.ShouldBe(GitProbeConsole.StatusControlCExit);
        }
        finally
        {
            GitProbeConsole.ShareRequested = before;
        }
    }

    // Asks for the attribute files under an environment no earlier probe used (its GIT_CONFIG_* pair is new), so git is
    // really asked; returns, per probe started in this flow, whether it got a console of its own.
    private static List<bool> ProbeStarts()
    {
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            if (e.Key is string key && !key.StartsWith("GIT_CONFIG_", StringComparison.OrdinalIgnoreCase)) environment[key] = e.Value as string;
        environment["GIT_CONFIG_COUNT"] = "1";
        environment["GIT_CONFIG_KEY_0"] = "antiphon.probeconsole";
        environment["GIT_CONFIG_VALUE_0"] = Guid.NewGuid().ToString("N");
        var starts = new List<bool>();
        GitProbeConsole.ProbeStarting.Value = start => { lock (starts) starts.Add(start.CreateNoWindow); };
        try
        {
            GitStatusConfigAgreement.AttributeFiles(environment).ShouldNotBeNull("git answered the probes");
        }
        finally
        {
            GitProbeConsole.ProbeStarting.Value = null;
        }
        return starts;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetConsoleProcessList(uint[] processList, uint processCount);

    // git can be done before its standard error reader has started. The probe must still wait for that reader: closing the
    // process under it failed the reader with ObjectDisposedException, seen only as an unobserved task exception.
    [Test]
    public void A_probe_does_not_return_before_its_error_reader_is_done()
    {
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe") { ArgumentList = { "/d", "/c", "echo said>&2" } }
            : new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", "echo said >&2" } };
        start.UseShellExecute = false;
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        string? read = null;
        GitProbeConsole.ErrorReader.Value = reader =>
        {
            Thread.Sleep(500);
            read = reader.ReadToEnd();
        };
        try { GitProbeConsole.Run(start).ShouldNotBeNull().Exit.ShouldBe(0); }
        finally { GitProbeConsole.ErrorReader.Value = null; }
        read.ShouldNotBeNull("the reader finished, on an open process, before the probe returned").Trim().ShouldBe("said");
    }

    // The child is done at once, but a descendant keeps both of its pipes open for 15 seconds. The probe does not wait for
    // the descendant: it reads as not asked. A probe that waited would return the output instead of null.
    [Test]
    [Timeout(60_000)]
    public void A_probe_does_not_wait_for_a_descendant_that_holds_its_pipes(CancellationToken cancellationToken)
    {
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe") { ArgumentList = { "/d", "/c", "start /b ping -n 16 127.0.0.1" } }
            : new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", "sleep 15 & echo said" } };
        start.UseShellExecute = false;
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        GitProbeConsole.Run(start).ShouldBeNull();
    }
}
