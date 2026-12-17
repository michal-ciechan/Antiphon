// antiphon-scripts rebase-onto <upstream> | --continue [--repo <dir>] [--no-build] (2026-12-17): a rebase that regenerates
// tests/derived-impact-index.json instead of stopping on it. The behaviour is Antiphon.Nightly.RebaseOnto on the production
// host and the real file system. This file reads the environment and passes it in: the checkout this executable was built in
// (else the current directory's), the current directory (a relative --repo) and ANTIPHON_BUILD_SLOT_MAXCPUCOUNT (the index
// driver build's -maxcpucount). It sets GIT_EDITOR=true for its own children: git rebase --continue opens the editor on a
// commit it replays after a conflict, and GIT_EDITOR outranks the core.editor the library passes. Exit 0 rebased and the
// index current; 1 a stop handed back, a git or regeneration failure, or an index left changed; 2 usage. ASCII only.
using System;
using System.IO.Abstractions;
using System.Linq;
using Antiphon.Nightly;

namespace Antiphon.Scripts
{
    internal static class RebaseOntoCommand
    {
        internal const string Name = "rebase-onto";

        internal const string Usage = RebaseOntoOptions.Usage;

        internal static int Run(string[] args)
        {
            var current = Environment.CurrentDirectory;
            var options = RebaseOntoOptions.Parse(args.Skip(1).ToArray(), SourceCheckout.Root() ?? current, current,
                Environment.GetEnvironmentVariable("ANTIPHON_BUILD_SLOT_MAXCPUCOUNT"));
            Environment.SetEnvironmentVariable("GIT_EDITOR", "true");
            return RebaseOnto.Run(options, NightlyHost.Production(Console.Out, Console.Error), new FileSystem());
        }
    }
}
