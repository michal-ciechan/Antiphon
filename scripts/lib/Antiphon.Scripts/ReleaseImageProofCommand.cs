using System;
using System.IO;
using System.Linq;
using Antiphon.Nightly;

namespace Antiphon.Scripts;

internal static class ReleaseImageProofCommand
{
    internal static int Run(string[] args)
    {
        try
        {
            return ReleaseImageProof.Run(args.Skip(1).ToArray(), SourceCheckout.Root() ?? Environment.CurrentDirectory,
                NightlyHost.Production(Console.Out, Console.Error), BuildSlotCommands.Runner());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine(ReleaseImageProof.Name + ": " + e.Message);
            return 1;
        }
    }
}
