// merge-subset-plan: the checkpoint table for one rc cut or merge batch. The selector still chooses
// the rows. This command prices them from nightly-class-costs.json.
#nullable disable
using System;
using System.IO;
using System.Linq;
using Antiphon.Nightly;

namespace Antiphon.Scripts
{
    internal static class MergeSubsetPlanCommand
    {
        internal const string Name = "merge-subset-plan";

        internal const string Usage =
            "merge-subset-plan --range <base>..<tip> --platform <windows|linux> [--repo <dir>] [--costs <json>]";

        internal static int Run(string[] args)
        {
            string range = null;
            string platform = null;
            string repo = null;
            string costs = null;
            var rest = args.Skip(1).ToArray();
            for (var i = 0; i < rest.Length; i++)
            {
                var flag = rest[i];
                if (flag == "--range" && i + 1 < rest.Length) range = rest[++i];
                else if (flag == "--platform" && i + 1 < rest.Length) platform = rest[++i];
                else if (flag == "--repo" && i + 1 < rest.Length) repo = rest[++i];
                else if (flag == "--costs" && i + 1 < rest.Length) costs = rest[++i];
                else
                {
                    Console.Error.WriteLine("usage: antiphon-scripts " + Usage);
                    return 2;
                }
            }
            if (string.IsNullOrWhiteSpace(range)
                || (platform != "windows" && platform != "linux"))
            {
                Console.Error.WriteLine("usage: antiphon-scripts " + Usage);
                return 2;
            }
            repo = string.IsNullOrWhiteSpace(repo) ? SourceCheckout.Root() ?? Environment.CurrentDirectory : Path.GetFullPath(repo);
            var options = ImpactedClassesOptions.Parse(new[] { "--merge-subset", "--range", range, "--repo", repo }, repo, repo);
            var code = MergeSubsetCatalog.Select(options, NightlyHost.Production(Console.Out, Console.Error), costs, out var catalog);
            if (code != 0) return code;
            try
            {
                Console.Out.Write(MergeSubsetPlan.Render(catalog.Plan(platform)));
                return 0;
            }
            catch (NightlyRefusal e)
            {
                Console.Error.WriteLine("merge-subset-plan refused: " + e.Message);
                return 1;
            }
        }
    }
}
