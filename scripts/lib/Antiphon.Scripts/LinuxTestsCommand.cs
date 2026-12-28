// test-linux (CARD-2810): every Linux-only test and the Integration lane in one command, on a Linux host, as a normal
// user. The behaviour is Antiphon.Nightly's (LinuxTestsRun); this file binds the build slot's platform and turns Ctrl+C,
// SIGTERM and a closed connection (SIGHUP) into the run's cancellation: the running hosts are killed, their slots
// released, and the summary says "not complete". ASCII only.
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Antiphon.Nightly;

namespace Antiphon.Scripts
{
    internal static class LinuxTestsCommand
    {
        internal const string Name = LinuxTestsOptions.Name;
        internal const string Usage = LinuxTestsOptions.Usage;

        internal static int Run(string[] args)
        {
            if (args is [_, "--help"])
            {
                Console.Out.WriteLine(Usage + " | " + Name + " --help");
                return 0;
            }
            var options = LinuxTestsOptions.Parse(args.Skip(1).ToArray());
            var checkout = SourceCheckout.Root() ?? Environment.CurrentDirectory;
            if (options.TakeCosts != null)
            {
                try { return LinuxTestsCosts.Take(options.TakeCosts, checkout, Console.Out); }
                catch (Exception e) when (e is NightlyRefusal || e is IOException || e is UnauthorizedAccessException)
                {
                    Console.Error.WriteLine(Name + ": refused: " + e.Message);
                    return LinuxTestsSummary.RefusedExit;
                }
            }
            // Read before the registration below replaces what the shell set.
            var hangupIgnored = OperatingSystem.IsLinux() && LinuxTestsMachine.HangupIgnored(File.ReadAllText("/proc/self/status"));
            using var cancellation = new CancellationTokenSource();
            using var interrupt = BuildSlotCommands.Register(PosixSignal.SIGINT, cancellation);
            using var terminate = BuildSlotCommands.Register(PosixSignal.SIGTERM, cancellation);
            using var hangup = BuildSlotCommands.Register(PosixSignal.SIGHUP, cancellation);
            var output = new DetachableWriter(Console.Out);
            var error = new DetachableWriter(Console.Error);
            try
            {
                var inputs = LinuxTestsInputs.Of(checkout);
                var machine = new LinuxTestsMachine(checkout, inputs.Policy, BuildSlot.Runner(BuildSlotCommands.Platform, output, error, cancellation.Token), output, hangupIgnored,
                    cancellation.Token, LinuxSlotHolder.Start);
                return LinuxTestsRun.Execute(options, inputs, machine, output, error, TimeProvider.System, cancellation.Token);
            }
            catch (NightlyRefusal e)
            {
                error.WriteLine(Name + ": refused: " + e.Message);
                return LinuxTestsSummary.RefusedExit;
            }
        }

        // After the connection closed, a write to the terminal fails. The run must still stop its hosts and write its summary.
        private sealed class DetachableWriter : TextWriter
        {
            private readonly TextWriter _inner;

            internal DetachableWriter(TextWriter inner) => _inner = inner;

            public override Encoding Encoding => _inner.Encoding;

            public override void Write(char value) => Write(value.ToString());

            public override void Write(string value)
            {
                try { _inner.Write(value); }
                catch (IOException) { }
            }

            public override void WriteLine(string value) => Write(value + NewLine);
        }
    }
}
