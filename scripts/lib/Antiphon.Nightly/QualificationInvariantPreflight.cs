using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Antiphon.Nightly;

public static class QualificationInvariantPreflight
{
    private sealed record Row(string Id, string Project, string TreenodeFilter)
    {
        [JsonIgnore] public int Min { get; init; } = 1;
    }

    private sealed record Selection(bool Ok, Row[] Filters, Row[] WindowsFilters);

    // CARD-2691: the main row names its six methods, so the plan-row guard joins without the rest of its class.
    private static readonly Row[] MergeRows =
    [
        new("CP-invariants-merge-main", "tests/Antiphon.Tests",
            "/*/Antiphon.Tests.Invariants/(TestLaneCategoryGuardTests*)|(DerivedImpactIndexInvariantTests*)|(PlanCheckpointClassSelectionGuardTests*)/"
            + "(every_test_class_is_tagged_unit_xor_integration*)|(source_census_reports_the_real_untagged_class_among_fixture_text*)"
            + "|(committed_index_matches_the_builder*)|(merge_process_names_the_regenerate_step*)"
            + "|(solution_build_produces_the_regenerate_driver*)|(Plan_checkpoint_rows_select_declared_test_classes_or_are_retired*)") { Min = 6 },
        new("CP-invariants-merge-cleanup", "tests/Antiphon.Tests.Invariants",
            "/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*")
    ];

    public static int Run(string[] args, string checkout, IFileSystem files, NightlyHost host,
        Func<(int Exit, string Json)> select, Func<string[], int> checkpoints)
    {
        var flags = NightlyArgs.Parse(args, ["--expected-source-sha"], ["--merge"]);
        var sha = flags.Required("--expected-source-sha");
        if (sha.Length != 40 || !sha.All(Uri.IsHexDigit))
            throw new NightlyUsageException("--expected-source-sha requires a full 40-hex commit");

        var rows = MergeRows;
        var incomplete = false;
        string plan;
        try
        {
            if (!flags.Switch("--merge"))
            {
                var (exit, json) = select();
                if (exit != 0) throw new InvalidDataException("invariant selector exited " + exit);
                var selection = JsonSerializer.Deserialize<Selection>(json, JsonSerializerOptions.Web);
                if (selection is not { Ok: true, Filters: not null, WindowsFilters: not null })
                    throw new InvalidDataException("expected successful invariant selection with both filter arrays");
                var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var row in selection.Filters.Concat(selection.WindowsFilters))
                {
                    if (row is null || !Regex.IsMatch(row.Id ?? "", @"\A[\w-][\w.-]*\z")
                        || !Regex.IsMatch(row.Project ?? "", @"\Atests/[\w-][\w.-]*\z")
                        || !Regex.IsMatch(row.TreenodeFilter ?? "", @"\A/\*/[^/\s`]+/[^/\s`]+/[^/\s`]+\z"))
                        throw new InvalidDataException("invalid invariant filter row");
                    if (!ids.Add(row.Id)) throw new InvalidDataException("duplicate invariant ID " + row.Id);
                }
                if (ids.Count == 0) throw new InvalidDataException("empty invariant selection");

                rows = selection.Filters;
                if (host.Probe.Platform() == "windows")
                    rows = [.. rows, .. selection.WindowsFilters];
                else if (selection.WindowsFilters.Length > 0)
                {
                    incomplete = true;
                    host.Error.WriteLine("Incomplete, outstanding Windows rows: " +
                        string.Join(", ", selection.WindowsFilters.Select(row => row.Id)));
                    if (rows.Length == 0) return 1;
                }
            }
            plan = WritePlan(files, checkout, rows);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            host.Error.WriteLine("Invariant preflight refused: " + e.Message);
            return 2;
        }

        host.Out.WriteLine("Invariant selection: " + plan);
        var result = checkpoints(["checkpoints", "run", "--plan", plan, "--expected-source-sha", sha,
            "--strict-source", "--analyzers", "--serial"]);
        return result == 0 && incomplete ? 1 : result;
    }

    private static string WritePlan(IFileSystem files, string checkout, Row[] rows)
    {
        var root = Path.Combine(checkout, ".antiphon");
        var directory = Path.Combine(root, "qualification-invariants");
        // Admit the owned directory once. Outside writers during a run are unsupported.
        foreach (var path in new[] { root, directory })
            if (files.Directory.Exists(path) && files.File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("linked plan directory " + path);
        files.Directory.CreateDirectory(directory);
        var plan = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".md");
        using var writer = new StreamWriter(files.File.Open(plan, FileMode.CreateNew, FileAccess.Write));
        writer.WriteLine("### Checkpoints");
        writer.WriteLine("| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |");
        writer.WriteLine("|---|---|---|---|---|---|---|---|---|");
        foreach (var row in rows)
        {
            var build = "bin-invariants-" + Path.GetFileName(row.Project) + "/";
            var filter = row.TreenodeFilter.Replace("|", @"\|");
            var minutes = row.Project == "tests/Antiphon.Tests" ? 10 : 2;
            writer.WriteLine($"| {row.Id} | S1 | `{row.Project} -> {build}` | invariants | `{filter}` | source scans | all pass | {row.Min} | {minutes} |");
        }
        return plan;
    }
}
