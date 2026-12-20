// antiphon-scripts release-checkout-retire --release-root <dir> [--min-age-hours 48] [--apply <token>] (CARD-2641).
// Retires the build output of settled rc release checkouts (<release-root>\checkout-<run>) with the producer's own reset,
// `git clean -fdx` with NightlyRun's exclusions; it never removes a checkout folder or its .git. Preview by default (one
// JSON line per checkout and a summary with a token); --apply <token> cleans only when the eligible list still matches the
// previewed token, re-checking every guard per checkout first. Antiphon.Nightly.ReleaseCheckoutRetire.Run on the
// production host and the real file system. Exit 0 done (nothing eligible included), 1 a git clean failed, 2 usage or an
// unreadable release root, 3 the eligible list changed since the preview (nothing cleaned). Docs: docs/release-gates.md
// "Retiring settled release checkouts (CARD-2641)". ASCII only.
using System;
using System.IO.Abstractions;
using System.Linq;
using Antiphon.Nightly;

namespace Antiphon.Scripts
{
    internal static class ReleaseCheckoutRetireCommand
    {
        internal const string Name = "release-checkout-retire";

        internal const string Usage = ReleaseCheckoutRetireOptions.Usage;

        internal static int Run(string[] args) =>
            ReleaseCheckoutRetire.Run(ReleaseCheckoutRetireOptions.Parse(args.Skip(1).ToArray()), NightlyHost.Production(Console.Out, Console.Error), new FileSystem());
    }
}
