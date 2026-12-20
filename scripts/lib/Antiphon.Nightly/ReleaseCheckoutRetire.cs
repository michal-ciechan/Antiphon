// CARD-2641: release-checkout-retire. RED STUB (S1-red): the options parse; Run does nothing yet.
// ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO.Abstractions;

namespace Antiphon.Nightly
{
    /// <summary>The release-checkout-retire command's options.</summary>
    public sealed class ReleaseCheckoutRetireOptions
    {
        /// <summary>The CLI's usage line.</summary>
        public const string Usage = "release-checkout-retire --release-root <dir> [--min-age-hours 48] [--apply --token <preview token>]";

        /// <summary>The lowest age a checkout's run must have reached since completedAt; a smaller --min-age-hours is raised to it.</summary>
        public const double FloorAgeHours = 24;

        /// <summary>The default minimum age.</summary>
        public const double DefaultAgeHours = 48;

        /// <summary>The release root (C:\Antiphon\releases).</summary>
        public string ReleaseRoot { get; init; } = "";

        /// <summary>The minimum age after completedAt, never below FloorAgeHours.</summary>
        public double MinAgeHours { get; init; } = DefaultAgeHours;

        /// <summary>Run git clean in each eligible checkout (otherwise a preview).</summary>
        public bool Apply { get; init; }

        /// <summary>The token a preview printed; required with --apply.</summary>
        public string Token { get; init; } = "";

        /// <summary>The arguments after the command name.</summary>
        public static ReleaseCheckoutRetireOptions Parse(IReadOnlyList<string> arguments)
        {
            var flags = NightlyArgs.Parse(arguments, new[] { "--release-root", "--min-age-hours", "--token" }, new[] { "--apply" });
            var apply = flags.Switch("--apply");
            var token = flags.Value("--token") ?? "";
            if (apply && string.IsNullOrWhiteSpace(token)) throw new NightlyUsageException("--apply requires --token <token> from a preview of the same release root");
            if (!apply && flags.Has("--token")) throw new NightlyUsageException("--token is only valid with --apply");
            var age = QualificationFlags.Number(flags, "--min-age-hours", DefaultAgeHours, 0, 100000);
            return new ReleaseCheckoutRetireOptions
            {
                ReleaseRoot = flags.Required("--release-root"),
                MinAgeHours = Math.Max(FloorAgeHours, age),
                Apply = apply,
                Token = token.Trim(),
            };
        }
    }

    /// <summary>The release-checkout-retire command.</summary>
    public static class ReleaseCheckoutRetire
    {
        /// <summary>RED STUB: does nothing.</summary>
        public static int Run(ReleaseCheckoutRetireOptions options, NightlyHost host, IFileSystem files)
        {
            _ = CultureInfo.InvariantCulture;
            return 0;
        }
    }
}
