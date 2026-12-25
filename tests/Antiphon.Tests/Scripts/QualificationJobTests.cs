using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-2743: run e9008ad2 died with the session whose Job Object held its supervisor, although start-supervisor.json said
/// detach new-console and alive. qualification-start-supervisor now reads its own Job Object membership; in any job it starts
/// the supervisor through Win32_Process Create (outside the job, its environment carried on a pipe) or refuses with the
/// command that starts the starter outside the job, and only the supervisor's own probe (supervisor-identity.json job)
/// proves it outside. The decision runs on every platform against QualificationTestHost; the environment pipe is real on
/// every platform; the real kill-on-close job, the native probe and Win32_Process Create run only on Windows
/// (A_starter_in_a_real_kill_on_close_job_leaves_it_or_refuses, skipped elsewhere and rostered in
/// tests/expected-platform-skips.json).
/// </summary>
[Category("Unit")]
public sealed class QualificationJobTests
{
    private const int SupervisorPid = 5100;

    private sealed class Start : IDisposable
    {
        public readonly QualificationWorld World = QualificationWorld.Create("c2743");
        public readonly string Task, State, Logs;

        public Start(string name)
        {
            Task = World.Directory(name + "-task");
            State = World.Directory(name + "-state");
            Logs = World.Directory(name + "-logs");
            File.WriteAllText(Path.Combine(Task, "launch-record.json"), "{}");
        }

        public QualificationStartOptions Options(string runId) =>
            QualificationStartOptions.Parse(["--task-root", Task, "--launch-record", Path.Combine(Task, "launch-record.json"), "--log-root", Logs, "--state-root", State, "--run-id", runId], "pwsh-fake");

        public int Run(string runId) => QualificationStartSupervisor.Run(Options(runId), World.Host(), World.Files);

        // The supervisor qualification-supervise would be: alive, its identity naming the run and its own job (null: none recorded).
        public IQualificationChild Supervisor(string runId, string? job)
        {
            var identity = new JsonObject { ["pid"] = SupervisorPid, ["processStartedAt"] = QualificationProcessWorld.StartedText(SupervisorPid), ["runId"] = runId };
            if (job != null) identity["job"] = job;
            File.WriteAllText(Path.Combine(Task, "supervisor-identity.json"), identity.ToJsonString());
            World.Processes.Set(SupervisorPid, "alive");
            return new QualificationFakeChild(SupervisorPid, QualificationProcessWorld.Started(SupervisorPid)) { OnWait = _ => false };
        }

        public JsonObject Record() => JsonNode.Parse(File.ReadAllText(Path.Combine(Task, "start-supervisor.json")))!.AsObject();

        public void Dispose() => World.Dispose();
    }

    private static string? S(JsonObject json, string name) => json[name]?.GetValueKind() == System.Text.Json.JsonValueKind.String ? json[name]!.GetValue<string>() : null;

    private static string Proof(JsonObject record) => string.Join(" ", S(record, "detach"), S(record, "starterJob"), S(record, "supervisorJob") ?? "null", S(record, "jobProof"));

    [Test]
    public void Only_a_process_in_no_job_is_proven_outside()
    {
        QualificationJob.Classify(false, null).ShouldBe(new QualificationJob(QualificationJob.None));
        QualificationJob.Classify(false, null).Outside.ShouldBeTrue();
        QualificationJob.Classify(true, 0x2000).ShouldBe(new QualificationJob(QualificationJob.KillOnClose, 0x2000));
        QualificationJob.Classify(true, 0x2000 | 0x800).State.ShouldBe(QualificationJob.KillOnClose, "breakaway-ok does not undo kill-on-close");
        var nested = QualificationJob.Classify(true, 0x800);
        nested.State.ShouldBe(QualificationJob.InJob);
        nested.Outside.ShouldBeFalse("an enclosing job of a nested one is not readable and may still end the process");
        QualificationJob.Classify(true, null).ShouldBe(new QualificationJob(QualificationJob.Unknown));
        QualificationJob.Classify(true, null).Outside.ShouldBeFalse();
        new QualificationJob(QualificationJob.NotWindows).Outside.ShouldBeFalse();
    }

    [Test]
    public void A_starter_in_no_job_starts_the_supervisor_directly_and_records_its_proof()
    {
        using var start = new Start("direct");
        start.World.Seams.OnStart = _ => start.Supervisor("c2743direct", QualificationJob.None);
        start.Run("c2743direct").ShouldBe(0, start.World.Out);
        start.World.Seams.JobProbes.ShouldBe(1);
        start.World.Seams.OutsideStarts.ShouldBeEmpty();
        start.World.Seams.Starts.Count.ShouldBe(1);
        start.World.Seams.Starts[0].Arguments.ShouldNotContain(QualificationEnvironmentCarry.Flag);
        Proof(start.Record()).ShouldBe("new-console none none outside");
        start.World.LastJson().ToJsonString().ShouldBe(start.Record().ToJsonString(), "the record is printed last");
    }

    // Any job counts: kill-on-close, a job whose enclosing jobs cannot be read, or a failed probe.
    [Test]
    [Arguments("kill-on-close")]
    [Arguments("job")]
    [Arguments("unknown")]
    public void A_starter_in_a_job_starts_the_supervisor_through_Win32_Process_Create(string starterJob)
    {
        using var start = new Start("leave-" + starterJob);
        start.World.Seams.JobAnswer = new QualificationJob(starterJob);
        start.World.Seams.OnStartOutsideJob = (_, _) => start.Supervisor("c2743leave", QualificationJob.None);
        start.Run("c2743leave").ShouldBe(0, start.World.Out);
        start.World.Seams.Starts.ShouldBeEmpty("no direct start: it would stay in the job");
        var (supervisor, pipe) = start.World.Seams.OutsideStarts.ShouldHaveSingleItem();
        pipe.ShouldStartWith("antiphon-qualification-env-");
        supervisor.Arguments[0].ShouldBe("qualification-supervise");
        supervisor.Arguments.TakeLast(4).ShouldBe(new[] { "--detach", "win32-process-create", QualificationEnvironmentCarry.Flag, pipe });
        supervisor.Arguments.Count(a => a == QualificationEnvironmentCarry.Flag).ShouldBe(1);
        supervisor.Environment.ShouldNotBeNull().Keys.ShouldBe(new[] { RcPrerequisiteBuild.Variable }, customMessage: "the additions ride the pipe with this environment, never argv");
        supervisor.StandardOutput.ShouldBe(Path.Combine(start.Task, "supervisor-stdout.log"));
        Proof(start.Record()).ShouldBe("win32-process-create " + starterJob + " none outside");
    }

    [Test]
    public void A_failed_Win32_Process_Create_refuses_with_the_command_that_starts_the_starter_outside_the_job()
    {
        using var start = new Start("nowmi");
        start.World.Seams.JobAnswer = new QualificationJob(QualificationJob.KillOnClose, 0x2000);
        start.World.Seams.OnStartOutsideJob = (_, _) => throw new InvalidOperationException("Win32_Process Create returned 2");
        start.Run("c2743nowmi").ShouldBe(1, start.World.Out);
        var line = start.World.Out.Replace("\r\n", "\n").Trim();
        line.ShouldStartWith(QualificationStartSupervisor.Prefix + "refused, this starter is in a Job Object (kill-on-close)");
        line.ShouldContain("Win32_Process Create returned 2");
        line.ShouldContain("Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{ CommandLine = 'antiphon-scripts qualification-start-supervisor --task-root ");
        line.ShouldContain("--run-id c2743nowmi");
        start.World.Seams.Starts.ShouldBeEmpty();
        File.Exists(Path.Combine(start.Task, "start-supervisor.json")).ShouldBeFalse();

        // The command quotes for CommandLineToArgvW, then doubles each single quote for PowerShell.
        var options = QualificationStartOptions.Parse(["--task-root", @"C:\it's task", "--launch-record", @"C:\r.json", "--log-root", @"C:\l", "--state-root", @"C:\s", "--run-id", "r1"], "pwsh");
        var command = QualificationStartSupervisor.OutsideCommand([@"C:\a b\antiphon-scripts.exe"], options, start.World.Files);
        command.ShouldStartWith(@"Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{ CommandLine = '""C:\a b\antiphon-scripts.exe"" qualification-start-supervisor --task-root ""C:\it''s task"" --launch-record C:\r.json ");
        command.ShouldContain(" --identity-timeout-seconds 60'; CurrentDirectory = '");
        command.ShouldEndWith("' }");
    }

    // The proof is the supervisor's own answer: a supervisor in a job, or one that recorded none, is refused (exit 1).
    [Test]
    public void A_supervisor_not_proven_outside_every_job_is_refused()
    {
        using var inside = new Start("inside");
        inside.World.Seams.JobAnswer = new QualificationJob(QualificationJob.KillOnClose, 0x2000);
        inside.World.Seams.OnStartOutsideJob = (_, _) => inside.Supervisor("c2743inside", QualificationJob.KillOnClose);
        inside.Run("c2743inside").ShouldBe(1, inside.World.Out);
        Proof(inside.Record()).ShouldBe("win32-process-create kill-on-close kill-on-close in-job");
        S(inside.Record(), "observation").ShouldBe("alive", "alive alone is no proof");
        inside.World.Out.ShouldContain(QualificationStartSupervisor.Prefix + "refused, the supervisor (pid 5100) is not proven outside every Job Object (job kill-on-close)");
        inside.World.Out.ShouldContain("Invoke-CimMethod -ClassName Win32_Process -MethodName Create");
        inside.World.LastJson().ToJsonString().ShouldBe(inside.Record().ToJsonString());

        using var silent = new Start("silent");
        silent.World.Seams.OnStart = _ => silent.Supervisor("c2743silent", null);
        silent.Run("c2743silent").ShouldBe(1, silent.World.Out);
        Proof(silent.Record()).ShouldBe("new-console none null unproven");
        silent.World.Out.ShouldContain("not proven outside every Job Object (job unrecorded)");
    }

    [Test]
    public void A_Unix_starter_has_no_job_to_leave()
    {
        using var start = new Start("unix");
        start.World.Probe.PlatformName = "linux";
        start.World.Seams.JobAnswer = new QualificationJob(QualificationJob.KillOnClose, 0x2000);
        start.World.Seams.OnStart = _ => start.Supervisor("c2743unix", QualificationJob.NotWindows);
        start.Run("c2743unix").ShouldBe(0, start.World.Out);
        start.World.Seams.JobProbes.ShouldBe(0);
        start.World.Seams.OutsideStarts.ShouldBeEmpty();
        Proof(start.Record()).ShouldBe("setsid not-applicable not-windows not-applicable");
    }

    // The supervisor records its own job and how its environment came; observe names a supervisor still in a job.
    [Test]
    public void The_supervisor_records_its_own_job_and_observe_names_it()
    {
        using var start = new Start("identity");
        var world = start.World;
        world.Seams.JobAnswer = new QualificationJob(QualificationJob.KillOnClose, 0x2000);
        world.Seams.OnStart = _ => new QualificationFakeChild(5200, QualificationWorld.Now.UtcDateTime, world.Clock);
        var options = QualificationSuperviseOptions.Parse(["--task-root", start.Task, "--launch-record", Path.Combine(start.Task, "launch-record.json"), "--log-root", start.Logs,
            "--state-root", start.State, "--run-id", "c2743id", "--detach", "win32-process-create", QualificationEnvironmentCarry.Flag, "pipe-1"]);
        options.EnvironmentPipe.ShouldBe("pipe-1");
        QualificationSupervise.Run(options, world.Host(), world.Files).ShouldBe(0);
        var identity = JsonNode.Parse(File.ReadAllText(Path.Combine(start.Task, "supervisor-identity.json")))!.AsObject();
        (S(identity, "detach") + " " + S(identity, "job") + " " + identity["jobLimitFlags"] + " " + S(identity, "environment")).ShouldBe("win32-process-create kill-on-close 8192 carried");
        world.ClearOutput();
        QualificationObserve.Run(QualificationObserveOptions.Parse(["--task-root", start.Task, "--state-root", start.State]), world.Host(), world.Files);
        S(world.LastJson(), "supervisorJob").ShouldBe(QualificationJob.KillOnClose);

        var plain = QualificationSuperviseOptions.Parse(["--task-root", "t", "--launch-record", "r", "--log-root", "l", "--state-root", "s", "--run-id", "c2743p"]);
        plain.EnvironmentPipe.ShouldBeNull();
        Should.Throw<NightlyUsageException>(() => QualificationSuperviseOptions.Parse(["--task-root", "t", "--launch-record", "r", "--log-root", "l", "--state-root", "s", "--run-id", "c2743p", "--detach", "wmi"]));

        // An identity from before CARD-2743 names no job.
        File.WriteAllText(Path.Combine(start.Task, "supervisor-identity.json"), new JsonObject { ["pid"] = SupervisorPid, ["runId"] = "c2743id" }.ToJsonString());
        world.ClearOutput();
        QualificationObserve.Run(QualificationObserveOptions.Parse(["--task-root", start.Task, "--state-root", start.State]), world.Host(), world.Files);
        world.LastJson()["supervisorJob"].ShouldBeNull();
    }

    // The real pipe on every platform: each value arrives exactly (newlines, '=', non-ASCII) once, and nothing is left to read.
    [Test]
    public async Task The_environment_pipe_carries_each_variable_once()
    {
        var name = QualificationEnvironmentCarry.NewPipeName();
        var sent = new Dictionary<string, string> { ["PATH"] = @"C:\a b;/usr/bin", ["MULTI"] = "one\r\ntwo\n", ["EQ"] = "a=b=c", ["WIDE"] = "caf\u00e9" };
        using (var server = QualificationEnvironmentCarry.Listen(name))
        {
            var connected = server.WaitForConnectionAsync();
            var received = Task.Run(() => QualificationEnvironmentCarry.Receive(name, TimeSpan.FromSeconds(30)));
            QualificationEnvironmentCarry.Send(server, connected, sent, TimeSpan.FromSeconds(30));
            server.Dispose();
            (await received).OrderBy(p => p.Key, StringComparer.Ordinal).ShouldBe(sent.OrderBy(p => p.Key, StringComparer.Ordinal));
        }
        Should.Throw<TimeoutException>(() => QualificationEnvironmentCarry.Receive(name, TimeSpan.FromMilliseconds(300)), "the pipe serves one client only");
        using (var lonely = QualificationEnvironmentCarry.Listen(QualificationEnvironmentCarry.NewPipeName()))
            Should.Throw<TimeoutException>(() => QualificationEnvironmentCarry.Send(lonely, lonely.WaitForConnectionAsync(), sent, TimeSpan.FromMilliseconds(300)));

        var calls = new List<string>();
        QualificationEnvironmentCarry.Apply(new Dictionary<string, string> { ["B"] = "2", ["PATH"] = "p", ["C"] = "3" }, ["A", "B", "PATH"], (n, v) => calls.Add(n + "=" + (v ?? "<removed>")));
        string.Join(",", calls).ShouldBe("A=<removed>,B=2,PATH=p,C=3", "the carried environment replaces the default one");
    }

    // The native witness (Windows only): the staged CLI's starter runs inside a real kill-on-close job. Either it leaves the
    // job through Win32_Process Create, its supervisor proves itself outside and runs to its own end after the job is closed,
    // or it refuses with the Win32_Process Create command. A plain child in the same job is the control that the close kills.
    [Test]
    public void A_starter_in_a_real_kill_on_close_job_leaves_it_or_refuses()
    {
        if (!OperatingSystem.IsWindows()) Skip.Test("CARD-2743: Job Objects and Win32_Process Create are Windows only");
        using var start = new Start("native");
        var runId = "c2743n" + Guid.NewGuid().ToString("N")[..8];
        var cli = Path.Combine(AppContext.BaseDirectory, "antiphon-scripts", "Antiphon.Scripts.dll");
        var output = Path.Combine(start.Task, "starter-output.log");
        int exit;
        using (var job = NativeJob.KillOnClose())
        {
            using var control = job.Start("cmd.exe /d /c ping -n 120 127.0.0.1", start.Task, null);
            using (var starter = job.Start(QualificationDetach.CommandLine(["dotnet", cli, "qualification-start-supervisor", "--task-root", start.Task,
                       "--launch-record", Path.Combine(start.Task, "launch-record.json"), "--log-root", start.Logs, "--state-root", start.State, "--run-id", runId,
                       "--powershell-path", "pwsh"]), start.Task, output))
            {
                starter.Wait(TimeSpan.FromSeconds(180)).ShouldBeTrue("the starter returns");
                exit = starter.ExitCode;
            }
            var text = File.ReadAllText(output);
            var recordPath = Path.Combine(start.Task, "start-supervisor.json");
            if (exit == 0)
            {
                Proof(start.Record()).ShouldBe("win32-process-create kill-on-close none outside", text);
                var identity = JsonNode.Parse(File.ReadAllText(Path.Combine(start.Task, "supervisor-identity.json")))!.AsObject();
                (S(identity, "job") + " " + S(identity, "environment")).ShouldBe("none carried");
            }
            else
            {
                exit.ShouldBe(1, text);
                text.ShouldContain("Invoke-CimMethod -ClassName Win32_Process -MethodName Create");
                if (File.Exists(recordPath)) S(start.Record(), "jobProof").ShouldNotBe("outside", text);
            }
            control.Wait(TimeSpan.Zero).ShouldBeFalse("the control runs until the job closes");
            job.Dispose();
            control.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue("closing the kill-on-close job ends the processes in it");
        }
        if (exit != 0) return;
        // The launch refuses the empty record at once, so the supervisor ends by itself: after the close it still writes its end.
        var log = Path.Combine(start.Task, "supervisor.log");
        var deadline = DateTime.UtcNow.AddSeconds(120);
        while (DateTime.UtcNow < deadline && !(File.Exists(log) && File.ReadAllText(log).Contains("SUPERVISOR-END", StringComparison.Ordinal))) Thread.Sleep(250);
        File.Exists(Path.Combine(start.Task, "commission-exit.txt")).ShouldBeTrue("the supervisor outside the job ran to its end");
        File.ReadAllText(log).ShouldContain("SUPERVISOR-END");
    }

    // A real Job Object with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE and children started suspended into it.
    private sealed class NativeJob : IDisposable
    {
        private IntPtr _handle;

        private NativeJob(IntPtr handle) => _handle = handle;

        public static NativeJob KillOnClose()
        {
            var handle = CreateJobObjectW(IntPtr.Zero, null);
            if (handle == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "CreateJobObject");
            var size = IntPtr.Size == 8 ? 144 : 112;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                for (var i = 0; i < size; i++) Marshal.WriteByte(buffer, i, 0);
                Marshal.WriteInt32(buffer, 16, unchecked((int)QualificationJob.KillOnCloseFlag));
                if (!SetInformationJobObject(handle, 9, buffer, (uint)size)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "SetInformationJobObject");
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
            return new NativeJob(handle);
        }

        // CREATE_SUSPENDED | CREATE_NO_WINDOW, assigned to the job before it runs; stdout and stderr to the file when given.
        public Child Start(string commandLine, string directory, string? output)
        {
            using var file = output == null ? null : File.OpenHandle(output, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            var startup = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() };
            if (file != null)
            {
                if (!SetHandleInformation(file.DangerousGetHandle(), 1, 1)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "SetHandleInformation");
                startup.flags = 0x100;
                startup.stdout = startup.stderr = file.DangerousGetHandle();
            }
            if (!CreateProcessW(null, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, file != null, 0x4 | 0x08000000, IntPtr.Zero, directory, ref startup, out var info))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "CreateProcess " + commandLine);
            try
            {
                if (!AssignProcessToJobObject(_handle, info.Process)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "AssignProcessToJobObject");
                ResumeThread(info.Thread);
            }
            catch
            {
                TerminateProcess(info.Process, 1);
                CloseHandle(info.Process);
                throw;
            }
            finally
            {
                CloseHandle(info.Thread);
            }
            return new Child(info.Process);
        }

        public void Dispose()
        {
            if (_handle != IntPtr.Zero) CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }

        public sealed class Child(IntPtr process) : IDisposable
        {
            public bool Wait(TimeSpan timeout) => WaitForSingleObject(process, (uint)timeout.TotalMilliseconds) == 0;

            public int ExitCode => GetExitCodeProcess(process, out var code) ? unchecked((int)code) : throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "GetExitCodeProcess");

            public void Dispose()
            {
                TerminateProcess(process, 1);
                CloseHandle(process);
            }
        }

        [StructLayout(LayoutKind.Sequential)] private struct StartupInfo { public int cb; public IntPtr reserved, desktop, title; public int x, y, cx, cy, charsX, charsY, fill, flags; public short show, reservedBytes; public IntPtr reserved2, stdin, stdout, stderr; }
        [StructLayout(LayoutKind.Sequential)] private struct ProcessInfo { public IntPtr Process, Thread; public uint Pid, Tid; }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetInformationJobObject(IntPtr job, int informationClass, IntPtr information, uint length);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool CreateProcessW(string? application, StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes, bool inherit, uint flags, IntPtr environment, string directory, ref StartupInfo startup, out ProcessInfo info);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern uint ResumeThread(IntPtr thread);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateProcess(IntPtr process, uint code);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetExitCodeProcess(IntPtr process, out uint code);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    }
}
