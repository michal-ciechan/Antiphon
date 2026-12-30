using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

// Unit 20 of docs/superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md: the checkpoint tool's own readers, probed in a
// process of their own because each probe changes what is process-wide (PATH, the in-process git switch) or is supervised
// and killed from outside. They replaced the pwsh probes scripts/test-checkpoint-bounded-reader.ps1 and
// scripts/test-checkpoint-git-encoding.ps1, which loaded the same tool build and, beside it, run-checkpoint.ps1's own
// readers (deleted with it). The tool assembly is loaded from its file, its private readers by reflection.
internal static class CheckpointProbes
{
    private const BindingFlags Private = BindingFlags.Static | BindingFlags.NonPublic;

    public static bool Matches(string[] args) =>
        args.Length == 2 && args[0] == "checkpoint-hold-dll"
        || args.Length == 7 && args[0] == "checkpoint-bounded-reader"
        || args.Length == 3 && args[0] == "checkpoint-detach"
        || args.Length == 4 && args[0] == "checkpoint-timing-journal";

    public static int Run(string[] args) => args[0] switch
    {
        "checkpoint-hold-dll" => HoldDll(args[1]),
        "checkpoint-bounded-reader" => BoundedReader(Load(args[1]), args[2], args[3], args[4] == "held", int.Parse(args[5]), args[6]),
        "checkpoint-detach" => Reported(() => ObserveDetached(args[1], args[2])),
        _ => Reported(() => TimingJournalChild(Load(args[1]), args[2], args[3])),
    };

    private static int HoldDll(string path)
    {
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Console.WriteLine(Environment.ProcessId);
        // Release on the parent's signal or EOF if the test host dies.
        return Console.ReadLine() == "release" ? 0 : 1;
    }

    // Only this isolated probe adopts the executor when the test kills the starter group.
    // The test bounds the whole tree, drains inherited stderr and checks the marker.
    private static int ObserveDetached(string tool, string marker)
    {
        const int PrSetChildSubreaper = 36;
        if (!OperatingSystem.IsLinux() || prctl(PrSetChildSubreaper, 1, 0, 0, 0) != 0)
            throw new InvalidOperationException("cannot adopt detached executor");

        using var starter = Process.Start(new ProcessStartInfo("setsid")
        {
            ArgumentList = { "dotnet", tool, "smoke-detach", marker },
            RedirectStandardOutput = true,
        })!;
        var line = starter.StandardOutput.ReadLine();
        Console.WriteLine($"starter={starter.Id} {line}");
        starter.WaitForExit();
        Console.Error.WriteLine($"starter {starter.Id} exit={starter.ExitCode}");
        if (line?.StartsWith("executor=", StringComparison.Ordinal) != true)
            return 1;
        var pid = int.Parse(line["executor=".Length..]);
        int result, status;
        do { result = waitpid(pid, out status, 0); }
        while (result < 0 && Marshal.GetLastPInvokeError() == 4); // EINTR
        if (result != pid)
            throw new InvalidOperationException($"waitpid({pid}) failed errno={Marshal.GetLastPInvokeError()}");

        Console.Error.WriteLine($"executor {pid} " + ((status & 127) == 0
            ? $"exit={status >> 8}" : $"signal={status & 127}"));
        return status == 0 ? 0 : 1;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int prctl(int option, nuint arg2, nuint arg3, nuint arg4, nuint arg5);

    [DllImport("libc", SetLastError = true)]
    private static extern int waitpid(int pid, out int status, int options);

    private static Assembly Load(string toolDll)
    {
        Assembly.LoadFrom(Path.Combine(Path.GetDirectoryName(toolDll)!, "Antiphon.HostCleanup.dll"));
        return Assembly.LoadFrom(toolDll);
    }

    private static object? Field(object value, string name) => value.GetType().GetProperty(name)!.GetValue(value);

    // CARD-1199/CARD-1381 (CheckpointBoundedReaderTests; scripts/test-checkpoint-bounded-readers.mjs supervises, times and
    // rescues this process). project: the static project-reference read of ProjectWriteRoots, over a FIFO when held (refused
    // as not regular, never waited on); only the read is timed, a pre-read delay standing in for startup (C1381).
    private static int BoundedReader(Assembly tool, string mode, string fixture, bool held, int delayMs, string nonce)
    {
        switch (mode)
        {
            case "project":
            {
                if (nonce.Length != 32) throw new ArgumentException("project timing nonce required");
                var read = tool.GetType("Antiphon.Checkpoints.ProjectWriteRoots", throwOnError: true)!.GetMethod("TryReadReferences", Private)!;
                var delay = Stopwatch.StartNew();
                if (delayMs > 0) Thread.Sleep(delayMs);
                delay.Stop();
                object?[] call = [Path.Combine(fixture, "fixture.csproj"), null];
                var clock = Stopwatch.StartNew();
                Exception? refused = null;
                var admitted = false;
                try { admitted = (bool)read.Invoke(null, call)!; }
                catch (TargetInvocationException ex) { refused = ex.InnerException ?? ex; }
                finally
                {
                    clock.Stop();
                    Console.Error.WriteLine($"C1381_READ {nonce} project {(held ? "held" : "ordinary")} {clock.ElapsedMilliseconds} {delay.ElapsedMilliseconds}");
                }
                if (held)
                {
                    if (refused is null || !refused.Message.Contains("not regular", StringComparison.Ordinal))
                        throw new InvalidOperationException("held project admitted: " + (refused?.Message ?? "no refusal"));
                }
                else if (refused is not null || !admitted || call[1] is not List<string> { Count: 1 } references || references[0] != "child.csproj")
                    throw new InvalidOperationException("project value mismatch: " + refused?.Message);
                break;
            }
            default:
                throw new ArgumentException("unknown mode " + mode);
        }
        Console.WriteLine($"PASS {mode} held={held}");
        return 0;
    }

    // C2103 (TimingJournalTests): a second process writing or reading the same timing journal, the cross-process half of
    // the journal's custody. It replaced the pwsh child journal-child.ps1, which loaded the same tool build and made the
    // same calls; a dotnet child starts in a fraction of pwsh's CPU. replay: print "ready", then the replay's coverage
    // reason. stage: append one event whose partial stage is held open (the test kills this process). recover: write
    // ready-<pid> beside the journal, wait for "go" there, then import the spool (two run at once).
    // A failure is written to stderr and exits 1: an unhandled exception would abort the process (SIGABRT, a core dump
    // on Linux) and the test would see a signal instead of the reason.
    private static int Reported(Func<int> probe)
    {
        try { return probe(); }
        catch (Exception ex)
        {
            Console.Error.WriteLine((ex is TargetInvocationException { InnerException: { } inner } ? inner : ex).ToString());
            return 1;
        }
    }

    private static int TimingJournalChild(Assembly tool, string mode, string journalRoot)
    {
        var journalType = tool.GetType("Antiphon.Checkpoints.TimingJournal", throwOnError: true)!;
        var journal = journalType.GetMethod("Open", BindingFlags.Static | BindingFlags.Public, [typeof(string)])!.Invoke(null, [journalRoot])!;
        switch (mode)
        {
            case "replay":
            {
                var read = tool.GetType("Antiphon.Checkpoints.BuildObservationReplay", throwOnError: true)!.GetMethod("ReadAsync", Private)!;
                Console.WriteLine("ready");
                var task = (Task)read.Invoke(null, [journalRoot, CancellationToken.None, null])!;
                task.GetAwaiter().GetResult();
                var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
                Console.WriteLine(Field(result, "CoverageReason"));
                return 0;
            }
            case "stage":
            {
                var blocked = Task.Delay(30_000);
                journalType.GetProperty("AfterPartialStage")!.SetValue(journal, new Func<string, Task>(_ => blocked));
                var ev = Activator.CreateInstance(tool.GetType("Antiphon.Checkpoints.TimingEvent", throwOnError: true)!)!;
                ev.GetType().GetProperty("EventId")!.SetValue(ev, "partial");
                ev.GetType().GetProperty("RunId")!.SetValue(ev, "run");
                ev.GetType().GetProperty("EventKind")!.SetValue(ev, "build-observed");
                ((Task)journalType.GetMethod("AppendAsync")!.Invoke(journal, [ev, CancellationToken.None])!).GetAwaiter().GetResult();
                return 0;
            }
            case "recover":
            {
                var root = Path.GetDirectoryName(journalRoot)!;
                File.WriteAllText(Path.Combine(root, "ready-" + Environment.ProcessId), "");
                while (!File.Exists(Path.Combine(root, "go"))) Thread.Sleep(25);
                ((Task)journalType.GetMethod("ImportSpoolAsync")!.Invoke(journal, [CancellationToken.None])!).GetAwaiter().GetResult();
                return 0;
            }
            default: throw new ArgumentException("unknown mode " + mode);
        }
    }
}
