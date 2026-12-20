using System;
using System.IO.Abstractions;
using System.Linq;
using Antiphon.Nightly;

namespace Antiphon.Scripts;

internal static class ReleaseCheckoutRetireCommand
{
    internal const string Name = "release-checkout-retire";
    internal const string Usage = ReleaseCheckoutRetire.Usage;

    internal static int Run(string[] args)
    {
        // Keep the preview read-only. In particular, status must not refresh the clone's index.
        var previous = Environment.GetEnvironmentVariable("GIT_OPTIONAL_LOCKS");
        try
        {
            Environment.SetEnvironmentVariable("GIT_OPTIONAL_LOCKS", "0");
            return ReleaseCheckoutRetire.Run(args.Skip(1).ToArray(),
                NightlyHost.Production(Console.Out, Console.Error), new FileSystem());
        }
        finally
        {
            Environment.SetEnvironmentVariable("GIT_OPTIONAL_LOCKS", previous);
        }
    }
}
