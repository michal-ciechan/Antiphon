// antiphon-scripts qualification-supervise --task-root <dir> --launch-record <json> --log-root <dir> --state-root <dir>
// --run-id <id> [--poll-seconds 30] [--progress-minutes 10] [--hang-minutes 20] [--detach new-console|win32-process-create|setsid|none]
// [--environment-pipe <name>] [--powershell-path <pwsh>]. The detached supervisor of one rc qualification launch (CARD-1667;
// Antiphon.Nightly.QualificationSupervise.Run on the production host); only qualification-start-supervisor starts it. It
// replaced scripts/qualification/supervise-rc.ps1 (deleted 2026-11-23, unit 7 of 2026-11-22-remaining-ps1-to-csharp.md).
// It observes and records (supervisor.log, the identity, the heartbeat, launch-child.json, own-last-run.json,
// commission-exit.txt) and never stops a process or clears a lock. CARD-2743: started through Win32_Process Create (with
// --environment-pipe) it has no inherited handles or environment: it writes its own supervisor-stdout.log and
// supervisor-stderr.log in the task root and replaces its environment with the one the starter serves on the pipe before
// anything else, or exits 2. Exit 0; 1 after SUPERVISOR-ERROR; 2 usage or no environment. ASCII only.
using System;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Text;
using Antiphon.Nightly;

namespace Antiphon.Scripts
{
    internal static class QualificationSuperviseCommand
    {
        internal const string Name = "qualification-supervise";

        internal const string Usage = QualificationSuperviseOptions.Usage;

        internal static int Run(string[] args)
        {
            var options = QualificationSuperviseOptions.Parse(args.Skip(1).ToArray());
            if (options.EnvironmentPipe != null)
            {
                Console.SetOut(Log(Path.Combine(options.TaskRoot, "supervisor-stdout.log")));
                Console.SetError(Log(Path.Combine(options.TaskRoot, "supervisor-stderr.log")));
                try
                {
                    var carried = QualificationEnvironmentCarry.Receive(options.EnvironmentPipe, QualificationEnvironmentCarry.Timeout);
                    QualificationEnvironmentCarry.Apply(carried, Environment.GetEnvironmentVariables().Keys.Cast<string>(), Environment.SetEnvironmentVariable);
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine(Name + ": the starter's environment did not arrive on its pipe (" + e.GetType().Name + "): " + e.Message);
                    return 2;
                }
            }
            return QualificationSupervise.Run(options, NightlyHost.Production(Console.Out, Console.Error), new FileSystem());
        }

        private static TextWriter Log(string path) =>
            new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(false)) { AutoFlush = true };
    }
}