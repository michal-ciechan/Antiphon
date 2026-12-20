using System.IO.Abstractions;

namespace Antiphon.Nightly;

public static class ReleaseCheckoutRetire
{
    public const string Usage = "release-checkout-retire --release-root <absolute-path> [--min-age-hours 48] [--apply <previewToken>]";
    public static int Run(string[] args, NightlyHost host, IFileSystem files) => 0;
}
