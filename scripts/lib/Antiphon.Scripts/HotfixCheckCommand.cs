#nullable enable

using System;
using System.IO;
using Antiphon.Nightly;

namespace Antiphon.Scripts
{
    /// <summary>
    /// CARD-2687 hotfix-check: read-only source equality of a fix commit and a candidate picked onto the running build.
    /// S1 shell: refuses every input without reading Git, so no success record can be printed.
    /// </summary>
    internal static class HotfixCheckCommand
    {
        internal const string Name = "hotfix-check";
        internal const string Usage = "hotfix-check --repository <local-repo> --running <sha> --fix <sha> --candidate <sha>";

        internal static int Run(string[] args) => Execute(args[1..], Console.Out, Console.Error, ReadCommit);

        /// <summary>The raw diff-tree output of one commit (S1: unavailable).</summary>
        internal static string ReadCommit(string repository, string commit) => throw new TestSelectionRefusal("unavailable");

        internal static int Execute(string[] args, TextWriter output, TextWriter error, Func<string, string, string> read)
        {
            error.WriteLine("hotfix-check: refused reason=unavailable");
            return 1;
        }
    }
}
