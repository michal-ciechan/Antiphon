// CARD-2641 red stub: release-checkout-retire. The implementation follows in the green commit. ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.IO.Abstractions;

namespace Antiphon.Nightly
{
    /// <summary>The release-checkout-retire command's options.</summary>
    public sealed class ReleaseCheckoutRetireOptions
    {
        /// <summary>The CLI's usage line.</summary>
        public const string Usage = "release-checkout-retire --release-root <dir> [--min-age-hours 48] [--apply <token>]";

        /// <summary>The release root.</summary>
        public string ReleaseRoot { get; init; } = "";

        /// <summary>The minimum age after completedAt.</summary>
        public double MinAgeHours { get; init; } = 48;

        /// <summary>The apply token.</summary>
        public string ApplyToken { get; init; }

        /// <summary>The arguments after the command name.</summary>
        public static ReleaseCheckoutRetireOptions Parse(IReadOnlyList<string> arguments)
        {
            var flags = NightlyArgs.Parse(arguments, new[] { "--release-root", "--min-age-hours", "--apply" }, Array.Empty<string>());
            return new ReleaseCheckoutRetireOptions
            {
                ReleaseRoot = flags.Required("--release-root"),
                MinAgeHours = QualificationFlags.Number(flags, "--min-age-hours", 48, 0, 8760),
                ApplyToken = flags.Value("--apply"),
            };
        }
    }

    /// <summary>The release-checkout-retire command (stub).</summary>
    public static class ReleaseCheckoutRetire
    {
        /// <summary>Stub: does nothing.</summary>
        public static int Run(ReleaseCheckoutRetireOptions options, NightlyHost host, IFileSystem files) => 0;
    }
}
