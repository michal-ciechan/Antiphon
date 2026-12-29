using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Antiphon.Nightly;

namespace Antiphon.Scripts;

internal static class ReleaseImageProofCommand
{
    internal static int Run(string[] args)
    {
        try
        {
            using var cancellation = new CancellationTokenSource();
            using var interrupt = BuildSlotCommands.Register(PosixSignal.SIGINT, cancellation);
            using var terminate = BuildSlotCommands.Register(PosixSignal.SIGTERM, cancellation);
            return ReleaseImageProof.Run(args.Skip(1).ToArray(), SourceCheckout.Root() ?? Environment.CurrentDirectory,
                NightlyHost.Production(Console.Out, Console.Error),
                BuildSlot.Runner(BuildSlotCommands.Platform, Console.Out, Console.Error, cancellation.Token));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine(ReleaseImageProof.Name + ": " + e.Message);
            return 1;
        }
    }
}
