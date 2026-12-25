// GitHub #255: antiphon-scripts herdr-upstream-check. The daily herdr upstream check (Antiphon.Nightly.HerdrUpstreamCheck),
// run by a Command schedule on the maintainers' own instance (#257). Reads GitHub and, for a new stable release on
// Windows, runs the real herdr contract rows. GitHub allows 60 unauthenticated requests an hour per address, so the token
// is GH_TOKEN, else GITHUB_TOKEN, else what a signed-in `gh auth token` prints (the runner's own gh sign-in); it is only
// sent to api.github.com and never printed. Exit 0 ok or changed, 1 failed, 2 usage; the last stdout line is the JSON
// summary. ASCII only.
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Antiphon.Nightly;

namespace Antiphon.Scripts
{
    internal static class HerdrUpstreamCheckCommand
    {
        internal const string Name = "herdr-upstream-check";

        internal const string Usage = HerdrUpstreamOptions.Usage;

        internal static int Run(string[] args)
        {
            var options = HerdrUpstreamOptions.Parse(args.Skip(1).ToArray(), Environment.CurrentDirectory, Environment.GetEnvironmentVariable);
            var token = Environment.GetEnvironmentVariable("GH_TOKEN") ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN") ?? GhToken();
            using var api = GitHubHerdrUpstreamSource.CreateClient(token);
            using var download = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            download.DefaultRequestHeaders.UserAgent.ParseAdd("antiphon-herdr-upstream-check");
            var source = new GitHubHerdrUpstreamSource(api, options.Upstream);
            var result = HerdrUpstreamCheck.RunAsync(options, source, new ProcessHerdrContractRunner(download), () => DateTimeOffset.UtcNow,
                Console.Out, CancellationToken.None).GetAwaiter().GetResult();
            return result.ExitCode;
        }

        /// <summary>The signed-in gh CLI's token, or null when gh is missing, signed out or slow. Never printed.</summary>
        private static string GhToken()
        {
            try
            {
                var start = new ProcessStartInfo("gh") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                start.ArgumentList.Add("auth");
                start.ArgumentList.Add("token");
                using var gh = Process.Start(start);
                if (gh is null)
                    return null;
                var text = gh.StandardOutput.ReadToEnd();
                if (!gh.WaitForExit(10000))
                {
                    try { gh.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                    return null;
                }

                return gh.ExitCode == 0 && text.Trim().Length > 0 ? text.Trim() : null;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return null;
            }
        }
    }
}
