using System.Diagnostics;
using System.Globalization;
using System.IO.Abstractions;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Antiphon.Nightly;
using Antiphon.Scripts;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.Scripts.Nightly;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

[Category("Unit")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class ServerTestsCommandTests
{
    private const string ServerProject = "tests/Antiphon.Tests";
    private const string PtyProject = "tests/Antiphon.Agents.Pty.Tests";

    [Test]
    public async Task Test_server_help_is_available()
    {
        var scratch = Directory.CreateTempSubdirectory("server-test-help-");
        try
        {
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = scratch.FullName,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.Environment.Remove("ANTIPHON_CLI_CHECK");
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "antiphon-scripts", "Antiphon.Scripts.dll"));
            start.ArgumentList.Add("test-server");
            start.ArgumentList.Add("--help");

            var clock = Stopwatch.StartNew();
            using var child = Process.Start(start) ?? throw new InvalidOperationException("The staged CLI did not start.");
            var started = clock.Elapsed;
            var stdout = child.StandardOutput.ReadToEndAsync();
            var stderr = child.StandardError.ReadToEndAsync();
            await child.WaitForExitAsync();
            var exited = clock.Elapsed;
            var output = await stdout;
            var errors = await stderr;
            Console.WriteLine($"test-server help timings: start={started.TotalMilliseconds:F1}ms "
                + $"exit={(exited - started).TotalMilliseconds:F1}ms drain={(clock.Elapsed - exited).TotalMilliseconds:F1}ms");

            child.ExitCode.ShouldBe(0);
            output.ShouldContain("test-server");
            output.ShouldContain("--server-filter");
            output.ShouldContain("--pty-filter");
            output.ShouldContain("--headed");
            errors.ShouldBeEmpty();
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void Builds_and_runs_in_order_with_literal_filters_and_explicit_headed_selection(bool headed)
    {
        const string serverFilter = "/*/*/(ServerBehaviorTests)|(OtherServerTests)/*";
        const string ptyFilter = "/*/*/PtyBehaviorTests/*[DisplayName=case with spaces]";
        string[] arguments = ["--server-filter", serverFilter, "--pty-filter", ptyFilter];
        if (headed) arguments = ["--headed", .. arguments];
        var checkout = Path.GetFullPath("checkout with spaces");
        var calls = new List<BuildSlotOptions>();
        using var error = new StringWriter();

        ServerTestsCommand.Run(arguments, checkout, Record(calls, 0, 0, 0, 0), TextWriter.Null,
            error, CancellationToken.None).ShouldBe(0);

        calls.Count.ShouldBe(4);
        calls.ShouldAllBe(call => call.WorkingDirectory == checkout && !call.NoSlot);
        calls[0].Command.ShouldBe(["dotnet", "build", ServerProject]);
        calls[1].Command.ShouldBe(["dotnet", "run", "--project", ServerProject, "--no-build", "--", "--treenode-filter", serverFilter]);
        calls[2].Command.ShouldBe(["dotnet", "build", PtyProject]);
        calls[3].Command.ShouldBe(["dotnet", "run", "--project", PtyProject, "--no-build", "--", "--treenode-filter", ptyFilter]);
        calls[0].Environment.ShouldBeNull();
        calls[2].Environment.ShouldBeNull();
        foreach (var host in new[] { calls[1], calls[3] })
        {
            host.Environment.Keys.ShouldBe(["ANTIPHON_HEADED_TESTS", "ANTIPHON_CODEX_HEADED_TESTS"], ignoreOrder: true);
            host.Environment["ANTIPHON_HEADED_TESTS"].ShouldBe(headed ? "1" : null);
            host.Environment["ANTIPHON_CODEX_HEADED_TESTS"].ShouldBeNull();
        }
        error.ToString().ShouldBeEmpty();
    }

    [Test]
    [Arguments(0, 0, 0)]
    [Arguments(17, 0, 17)]
    [Arguments(0, 23, 23)]
    [Arguments(17, 23, 17)]
    public void Unfiltered_hosts_return_the_first_failure_and_report_every_failed_phase(int serverExit, int ptyExit,
        int expectedExit)
    {
        var calls = new List<BuildSlotOptions>();
        using var error = new StringWriter();

        ServerTestsCommand.Run([], AppContext.BaseDirectory, Record(calls, 0, serverExit, 0, ptyExit),
            TextWriter.Null, error, CancellationToken.None).ShouldBe(expectedExit);

        calls.Count.ShouldBe(4);
        calls[1].Command.ShouldBe(["dotnet", "run", "--project", ServerProject, "--no-build"]);
        calls[3].Command.ShouldBe(["dotnet", "run", "--project", PtyProject, "--no-build"]);
        var expectedFailures = new[] { (ServerProject, serverExit), (PtyProject, ptyExit) }
            .Where(failure => failure.Item2 != 0).ToArray();
        var diagnostics = error.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        diagnostics.Length.ShouldBe(expectedFailures.Length);
        for (var index = 0; index < expectedFailures.Length; index++)
        {
            var (project, code) = expectedFailures[index];
            AssertFailure(diagnostics[index], project, "run", code);
        }
    }

    [Test]
    public void A_failed_build_skips_its_host_and_the_other_project_still_runs()
    {
        var calls = new List<BuildSlotOptions>();
        using var error = new StringWriter();

        ServerTestsCommand.Run([], AppContext.BaseDirectory, Record(calls, 4, 0, 23), TextWriter.Null, error,
            CancellationToken.None).ShouldBe(4);

        calls.Count.ShouldBe(3);
        calls[0].Command.ShouldBe(["dotnet", "build", ServerProject]);
        calls[1].Command.ShouldBe(["dotnet", "build", PtyProject]);
        calls[2].Command.ShouldBe(["dotnet", "run", "--project", PtyProject, "--no-build"]);
        var diagnostics = error.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        diagnostics.Length.ShouldBe(2);
        AssertFailure(diagnostics[0], ServerProject, "build", 4);
        AssertFailure(diagnostics[1], PtyProject, "run", 23);
    }

    [Test]
    public async Task Cancellation_takes_precedence_and_stops_later_phases()
    {
        var calls = new List<BuildSlotOptions>();
        using var cancellation = new CancellationTokenSource();
        var record = Record(calls, 0, 17, 0);

        var exit = ServerTestsCommand.Run([], AppContext.BaseDirectory, (options, capture) =>
        {
            var phaseExit = record(options, capture);
            if (calls.Count == 3) cancellation.Cancel();
            return phaseExit;
        }, TextWriter.Null, TextWriter.Null, cancellation.Token);

        exit.ShouldBe(130);
        calls.Count.ShouldBe(3);
        calls[2].Command.ShouldBe(["dotnet", "build", PtyProject]);

        if (OperatingSystem.IsLinux())
        {
            using var fixture = new PhaseFixture();
            var native = await fixture.Run("cancel");

            fixture.HelperIsAlive.ShouldBeFalse("exit 130 must confirm cleanup of the live detached helper");
            fixture.Phases.ShouldBe(["server build", "server run"]);
            fixture.Requests.ShouldBe(["POST", "DELETE", "POST", "DELETE"]);
            native.Exit.ShouldBe(130, native.Output + native.Error);
        }
    }

    [Test]
    public async Task A_missed_delete_stops_before_the_holder_can_reacquire_its_old_lease()
    {
        using var fixture = new PhaseFixture(missDelete: true);
        var result = await fixture.Run("normal");

        fixture.Requests.ShouldBe(["POST", "DELETE"],
            "the same holder can reacquire an unreleased lease, bypassing admission for the next phase");
        result.Exit.ShouldBe(1);
        result.Output.ShouldContain("release failed");
        result.Error.ShouldContain("build slot release could not be confirmed");
        fixture.Phases.ShouldBe(["server build"]);
    }

    [Test]
    public async Task A_lost_grant_reply_stops_before_any_phase_can_use_the_old_lease()
    {
        using var fixture = new PhaseFixture(loseFirstGrant: true);
        var result = await fixture.Run("normal");

        fixture.GrantedLeases.ShouldBeGreaterThan(0, "the broker recorded the grant before losing its reply");
        result.Exit.ShouldBe(1, "admission is uncertain after a lost grant reply. Requests: "
            + string.Join(", ", fixture.Requests) + ". Phases: " + string.Join(", ", fixture.Phases));
        fixture.Requests.ShouldBe(["POST"]);
        fixture.Phases.ShouldBeEmpty();
    }

    [Test]
    [NativeLinuxOnly("Linux verifies the private phase supervisor through procfs.")]
    public async Task Linux_phase_has_an_exclusive_supervisor_separate_from_the_lease_holder()
    {
        using var fixture = new PhaseFixture();
        var result = await fixture.Run("normal");

        result.Exit.ShouldBe(0, result.Output + result.Error);
        fixture.PhaseParents.Length.ShouldBe(4);
        foreach (var parent in fixture.PhaseParents)
            parent.ShouldNotBe(fixture.HolderPid, "a phase must have a private reaper that cannot adopt unrelated children when the CLI is PID 1");
    }

    [Test]
    public void Legacy_blank_lease_returns_without_stopping_renewal()
    {
        using var renewalEntered = new ManualResetEventSlim();
        using var leaveRenewal = new ManualResetEventSlim();
        using var renewalExited = new ManualResetEventSlim();
        CancellationToken renewalToken = default;
        var requests = new List<string>();
        var host = new BuildSlotHost
        {
            Out = TextWriter.Null,
            Error = TextWriter.Null,
            Clock = TimeProvider.System,
            Sleep = _ => { },
            Http = (method, _, _, _) =>
            {
                requests.Add(method);
                return new NightlyReportHttpResponse(200, """{"leaseId":" ","maxCpuCount":2,"renewEverySeconds":1}""");
            },
            Children = new RecordingChild(() => renewalEntered.Wait(TimeSpan.FromSeconds(5)).ShouldBeTrue()),
            Processes = new FakeProcessTable(),
            Variables = _ => null,
            Files = new FileSystem(),
            Windows = OperatingSystem.IsWindows(),
            RenewWait = (_, token) =>
            {
                renewalToken = token;
                renewalEntered.Set();
                try
                {
                    WaitHandle.WaitAny([leaveRenewal.WaitHandle, token.WaitHandle], TimeSpan.FromSeconds(5));
                    return false;
                }
                finally { renewalExited.Set(); }
            },
        };

        try
        {
            BuildSlot.Run(new BuildSlotOptions { Command = [Environment.ProcessPath!] }, host).ShouldBe(0);
            renewalToken.IsCancellationRequested.ShouldBeFalse("the legacy blank lease ID check precedes renewal stop");
            requests.ShouldBe(["POST"]);
        }
        finally
        {
            leaveRenewal.Set();
            renewalExited.Wait(TimeSpan.FromSeconds(5)).ShouldBeTrue();
        }
    }

    private sealed class RecordingChild(Action run) : IBuildSlotChildren
    {
        public int Run(BuildSlotChild child)
        {
            run();
            return 0;
        }
    }

    [Test]
    public async Task A_failed_host_leaves_no_live_helper_when_the_pty_phase_starts()
    {
        using var fixture = new PhaseFixture();
        var result = await fixture.Run("fail");

        result.Exit.ShouldBe(17, result.Output + result.Error);
        fixture.Phases.ShouldBe(["server build", "server run", "pty build", "pty run"]);
        fixture.HelperWasStarted.ShouldBeTrue();
        fixture.HelperWasAliveAtPtyAdmission.ShouldBeFalse("the failed host's helper must be gone before PTY admission");
        fixture.HelperIsAlive.ShouldBeFalse();
    }

    [Test]
    public void Invalid_arguments_return_usage_without_requesting_a_slot()
    {
        const string filter = "/*/*/SelectedTests/*";
        string[][] invalid =
        [
            ["--server-filter", filter],
            ["--pty-filter", filter],
            ["--server-filter"],
            ["--server-filter", filter, "--pty-filter", ""],
            ["--server-filter", "   ", "--pty-filter", filter],
            ["--server-filter", "--headed", "--pty-filter", filter],
            ["--server-filter", filter, "--server-filter", filter, "--pty-filter", filter],
            ["--headed", "--headed"],
            ["--server-filter", filter, "--pty-filter", filter, "--unexpected"],
            ["--help", "--headed"],
        ];
        var calls = new List<BuildSlotOptions>();
        var record = Record(calls);
        foreach (var arguments in invalid)
        {
            using var error = new StringWriter();
            ServerTestsCommand.Run(arguments, AppContext.BaseDirectory, record, TextWriter.Null, error,
                CancellationToken.None).ShouldBe(2, string.Join(' ', arguments));
            error.ToString().ShouldContain("--server-filter");
            error.ToString().ShouldContain("--pty-filter");
        }
        calls.ShouldBeEmpty();
    }

    private static BuildSlotRunner Record(List<BuildSlotOptions> calls, params int[] exits)
    {
        var pendingExits = new Queue<int>(exits);
        return (options, capture) =>
        {
            capture.ShouldBeNull();
            calls.Add(options);
            pendingExits.Count.ShouldBeGreaterThan(0, $"Unexpected slot request for {options.Label}");
            return pendingExits.Dequeue();
        };
    }

    private static void AssertFailure(string diagnostic, string project, string phase, int exitCode)
    {
        diagnostic.ShouldContain(project);
        diagnostic.ShouldContain($" {phase} ");
        diagnostic.ShouldContain($" {exitCode}");
    }

    private sealed class PhaseFixture : IDisposable
    {
        private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("server-test-phases-");
        private readonly HttpListener _listener;
        private readonly Task _broker;
        private readonly string _url;
        private readonly bool _missDelete;
        private readonly bool _loseFirstGrant;
        private string? _holder;
        private string? _lease;

        internal PhaseFixture(bool missDelete = false, bool loseFirstGrant = false)
        {
            _missDelete = missDelete;
            _loseFirstGrant = loseFirstGrant;
            if (OperatingSystem.IsWindows())
            {
                File.WriteAllText(Path.Combine(_scratch.FullName, "dotnet.ps1"), """
                    $command = $args
                    $phase = if ($command[0] -eq 'build') { 'build' } else { 'run' }
                    $project = if ($command -contains 'tests/Antiphon.Tests') { 'server' } else { 'pty' }
                    Add-Content -LiteralPath "$env:C0275_FIXTURE/phases" "$project $phase"
                    if ($project -eq 'server' -and $phase -eq 'run' -and $env:C0275_MODE -eq 'fail') {
                        $helper = Start-Process -FilePath (Join-Path $PSHOME 'pwsh.exe') -ArgumentList '-NoProfile -Command "Start-Sleep -Seconds 90"' -RedirectStandardOutput "$env:C0275_FIXTURE/helper.out" -RedirectStandardError "$env:C0275_FIXTURE/helper.err" -PassThru
                        Set-Content -LiteralPath "$env:C0275_FIXTURE/helper" "$($helper.Id) $($helper.StartTime.ToUniversalTime().Ticks)"
                        exit 17
                    }
                    """);
            }
            else
            {
                var driver = Path.Combine(_scratch.FullName, "dotnet");
                File.WriteAllText(driver, """
                    #!/bin/sh
                    phase=$1
                    project=pty
                    for arg do
                        if [ "$arg" = tests/Antiphon.Tests ]; then project=server; fi
                    done
                    echo "$project $phase" >> "$C0275_FIXTURE/phases"
                    read -r _ _ _ phase_parent _ < "/proc/$$/stat"
                    echo "$phase_parent" >> "$C0275_FIXTURE/phase-parents"
                    if [ "$project $phase" = "server run" ] && [ "$C0275_MODE" != normal ]; then
                        ( setsid /bin/sh -c '
                            start=$(cut -d " " -f 22 "/proc/$$/stat")
                            printf "%s %s\n" "$$" "$start" > "$C0275_FIXTURE/helper"
                            exec /bin/sleep 90
                        ' </dev/null >/dev/null 2>&1 & )
                        while [ ! -s "$C0275_FIXTURE/helper" ]; do /bin/sleep .01; done
                        if [ "$C0275_MODE" = fail ]; then exit 17; fi
                        exec /bin/sleep 90
                    fi
                    """.Replace("\r\n", "\n"));
                File.SetUnixFileMode(driver, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            _url = EphemeralHttpListener.BindLoopback(out _listener);
            _broker = ServeBroker();
        }

        internal List<string> Requests { get; } = [];
        internal int HolderPid { get; private set; }
        internal int GrantedLeases { get; private set; }
        internal string[] Phases => File.Exists(Path.Combine(_scratch.FullName, "phases"))
            ? File.ReadAllLines(Path.Combine(_scratch.FullName, "phases")) : [];
        internal int[] PhaseParents => File.ReadAllLines(Path.Combine(_scratch.FullName, "phase-parents"))
            .Select(value => int.Parse(value, CultureInfo.InvariantCulture)).ToArray();
        internal bool HelperWasAliveAtPtyAdmission { get; private set; }
        internal bool HelperWasStarted => HelperIdentity is not null;
        private (int Pid, long Start)? HelperIdentity
        {
            get
            {
                var path = Path.Combine(_scratch.FullName, "helper");
                if (!File.Exists(path)) return null;
                var fields = File.ReadAllText(path).Trim().Split(' ');
                return fields.Length == 2 && int.TryParse(fields[0], out var pid)
                    && long.TryParse(fields[1], out var start) ? (pid, start) : null;
            }
        }

        internal bool HelperIsAlive
        {
            get
            {
                if (HelperIdentity is not { } identity) return false;
                try
                {
                    if (OperatingSystem.IsLinux())
                    {
                        var stat = File.ReadAllText($"/proc/{identity.Pid}/stat");
                        var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
                        return fields[0] is not ("Z" or "X" or "x")
                            && fields[19] == identity.Start.ToString(CultureInfo.InvariantCulture);
                    }
                    using var helper = Process.GetProcessById(identity.Pid);
                    return !helper.HasExited && helper.StartTime.ToUniversalTime().Ticks == identity.Start;
                }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException or FileNotFoundException or DirectoryNotFoundException)
                {
                    return false;
                }
            }
        }

        internal async Task<(int Exit, string Output, string Error)> Run(string mode)
        {
            var executable = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
            if (string.IsNullOrEmpty(executable))
                executable = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                    .Select(directory => Path.Combine(directory, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"))
                    .First(File.Exists);
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "antiphon-scripts", "Antiphon.Scripts.dll"));
            start.ArgumentList.Add("test-server");
            start.Environment.Remove("ANTIPHON_CLI_CHECK");
            start.Environment["PATH"] = _scratch.FullName + Path.PathSeparator + start.Environment["PATH"];
            start.Environment["C0275_FIXTURE"] = _scratch.FullName;
            start.Environment["C0275_MODE"] = mode;
            start.Environment["ANTIPHON_BUILD_SLOTS_URL"] = _url + "build-slots";
            if (_loseFirstGrant) start.Environment["C589_SLOT_GRACE_SECONDS"] = "0";
            using var command = Process.Start(start) ?? throw new InvalidOperationException("The staged CLI did not start.");
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var output = command.StandardOutput.ReadToEndAsync(budget.Token);
            var error = command.StandardError.ReadToEndAsync(budget.Token);
            try
            {
                if (mode == "cancel")
                {
                    while (!HelperIsAlive) await Task.Delay(20, budget.Token);
                    SendSignal(command.Id, 15).ShouldBe(0);
                }
                await command.WaitForExitAsync(budget.Token);
                return (command.ExitCode, await output, await error);
            }
            finally
            {
                if (!command.HasExited)
                {
                    command.Kill(entireProcessTree: true);
                    await command.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
        }

        private async Task ServeBroker()
        {
            while (true)
            {
                HttpListenerContext request;
                try { request = await _listener.GetContextAsync(); }
                catch (HttpListenerException) { return; }
                catch (ObjectDisposedException) { return; }

                Requests.Add(request.Request.HttpMethod);
                if (request.Request.HttpMethod == "POST" && request.Request.Url?.AbsolutePath == "/build-slots")
                {
                    using var body = await JsonDocument.ParseAsync(request.Request.InputStream);
                    HolderPid = body.RootElement.GetProperty("pid").GetInt32();
                    var holder = body.RootElement.GetProperty("pid").GetRawText()
                        + body.RootElement.GetProperty("processStartUtc").GetRawText();
                    if (_holder != holder || _lease is null)
                    {
                        _holder = holder;
                        _lease = Guid.NewGuid().ToString();
                        GrantedLeases++;
                        if (_loseFirstGrant && GrantedLeases == 1)
                        {
                            request.Response.Abort();
                            continue;
                        }
                    }
                    if (body.RootElement.GetProperty("label").GetString() == $"test-server {PtyProject} build")
                        HelperWasAliveAtPtyAdmission = HelperIsAlive;
                    request.Response.ContentType = "application/json";
                    await request.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(
                        $$"""{"leaseId":"{{_lease}}","maxCpuCount":2}"""));
                }
                else if (request.Request.HttpMethod == "DELETE" && _lease != null
                    && request.Request.Url?.AbsolutePath == "/build-slots/" + _lease)
                {
                    request.Response.StatusCode = _missDelete ? 503 : 204;
                    if (!_missDelete) _lease = null;
                }
                else request.Response.StatusCode = 404;
                request.Response.Close();
            }
        }

        [DllImport("libc", EntryPoint = "kill")]
        private static extern int SendSignal(int pid, int signal);

        public void Dispose()
        {
            _listener.Close();
            try { _broker.GetAwaiter().GetResult(); }
            finally
            {
                if (HelperIsAlive && HelperIdentity is { } identity)
                {
                    using var helper = Process.GetProcessById(identity.Pid);
                    helper.Kill(entireProcessTree: true);
                    helper.WaitForExit(5000);
                }
                _scratch.Delete(recursive: true);
            }
        }
    }
}
