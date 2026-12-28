// merge-subset-plan: the checkpoint table for one rc cut or merge batch. The selector still chooses
// the rows. This command prices them from nightly-class-costs.json.
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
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
            var selection = new StringWriter();
            var error = new StringWriter();
            var options = ImpactedClassesOptions.Parse(new[] { "--merge-subset", "--range", range, "--json", "--repo", repo }, repo, repo);
            var code = ImpactedClasses.Run(options, NightlyHost.Production(selection, error));
            if (code != 0)
            {
                Console.Error.Write(error.ToString());
                return code;
            }
            List<MergeSubsetPlan.RequestRow> rows;
            try { rows = ReadRows(selection.ToString(), platform == "windows"); }
            catch (JsonException e)
            {
                Console.Error.WriteLine("merge-subset-plan: selector JSON refused: " + e.Message);
                return 1;
            }
            var classes = MergeSubsetCatalog.Load(repo, rows, costs);
            var plan = MergeSubsetPlan.Plan(rows, classes, platform);
            Console.Out.Write(MergeSubsetPlan.Render(plan));
            return 0;
        }

        private static List<MergeSubsetPlan.RequestRow> ReadRows(string json, bool windows)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
                throw new JsonException("selector did not return ok");
            var rows = new List<MergeSubsetPlan.RequestRow>();
            Add(rows, root, "filters");
            if (windows) Add(rows, root, "windowsFilters");
            return rows;
        }

        private static void Add(List<MergeSubsetPlan.RequestRow> rows, JsonElement root, string name)
        {
            if (!root.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array) return;
            foreach (var item in list.EnumerateArray())
            {
                rows.Add(new MergeSubsetPlan.RequestRow
                {
                    Id = item.GetProperty("id").GetString(),
                    Project = item.GetProperty("project").GetString(),
                    Filter = item.GetProperty("treenodeFilter").GetString(),
                });
            }
        }
    }
}
