// antiphon-scripts ux-votes: counts the UX votes people sent as GitHub issues (Antiphon.Nightly.UxVotes). Reads through the signed-in gh
// CLI and writes nothing. Exit 0 printed, 1 gh failed, 2 usage. ASCII only.
using System;
using System.Linq;
using Antiphon.Nightly;

namespace Antiphon.Scripts
{
    internal static class UxVotesCommand
    {
        internal const string Name = "ux-votes";

        internal const string Usage = UxVotes.Usage;

        internal static int Run(string[] args) => UxVotes.Run(args.Skip(1).ToArray(), GithubIssueQueueCommand.Gh, Console.Out, Console.Error);
    }
}
