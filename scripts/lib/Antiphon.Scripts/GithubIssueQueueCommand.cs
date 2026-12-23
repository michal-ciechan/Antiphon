// antiphon-scripts github-issues: the GitHub issue work queue (Antiphon.Nightly.GithubIssueQueue). It runs the signed-in
// gh CLI and git in the working directory; no token is read or printed. Exit 0 printed, 1 gh failed, 2 usage. ASCII only.
using System;
using System.Diagnostics;
using System.Linq;
using Antiphon.Nightly;

namespace Antiphon.Scripts
{
    internal static class GithubIssueQueueCommand
    {
        internal const string Name = "github-issues";

        internal const string Usage = GithubIssueQueueOptions.Usage;

        internal static int Run(string[] args) =>
            GithubIssueQueue.Run(GithubIssueQueueOptions.Parse(args.Skip(1).ToArray()), Gh, Git, Console.Out, Console.Error, DateTimeOffset.UtcNow);

        internal static string Gh(string[] arguments)
        {
            var (exit, output, error) = Exec("gh", arguments, TimeSpan.FromMinutes(2));
            if (exit != 0)
                throw new GithubIssueQueueException("gh " + string.Join(" ", arguments.Take(3)) + " failed: " + error.Trim());
            return output;
        }

        private static string Git(string[] arguments)
        {
            var (exit, output, _) = Exec("git", arguments, TimeSpan.FromMinutes(2));
            return exit == 0 ? output : "";
        }

        private static (int Exit, string Output, string Error) Exec(string file, string[] arguments, TimeSpan timeout)
        {
            var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);
            try
            {
                using var process = Process.Start(start);
                if (process is null)
                    return (-1, "", file + " did not start");
                var error = process.StandardError.ReadToEndAsync();
                var output = process.StandardOutput.ReadToEnd();
                if (!process.WaitForExit((int)timeout.TotalMilliseconds))
                {
                    try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                    return (-1, output, file + " timed out");
                }
                return (process.ExitCode, output, error.GetAwaiter().GetResult());
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                return (-1, "", file + " is not installed: " + ex.Message);
            }
        }
    }
}
