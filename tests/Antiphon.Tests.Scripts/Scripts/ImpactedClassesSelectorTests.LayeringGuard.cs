using System.Text.Json;
using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

// CARD-2422. C1729LayeringGuardTests censuses every tracked server/**/*.cs file (git ls-files -- server) against
// src/Antiphon.Analyzers/Layering/{layers,allowlist}.txt (since 2026-12-26 by path: LayeringAnalyzer checks the names when the
// server builds), so a server file added or moved can break it. Before the analyzer, a source edit could too: 277440a2c (CARD-2126)
// added an Infrastructure -> Application edge that first went red in the rc/2026-12-07.28 Full run, and two Code
// branches (CARD-2424 S4, CARD-2418 S4) went red on it only at Review or the rc gate. The derived index reaches the
// class only through the few server files the test names, so the layering-guard hand row selects it for every path
// the guard reads.
public sealed partial class ImpactedClassesSelectorTests
{
    private const string LayeringGuardClass = "C1729LayeringGuardTests";

    [Test]
    [Arguments("server/Infrastructure/Agents/SessionRunner/C2422SyntheticInfrastructureEdge.cs")]
    [Arguments("server/Infrastructure/Orchestration/C2422SyntheticInfrastructureEdge.cs")]
    [Arguments("server/Application/Services/C2422SyntheticApplicationEdge.cs")]
    [Arguments("server/Domain/Entities/C2422SyntheticCoreEdge.cs")]
    [Arguments("server/Api/Endpoints/C2422SyntheticHostEdge.cs")]
    [Arguments("server/Composition/C2422SyntheticHostEdge.cs")]
    [Arguments("server/Program.cs")]
    [Arguments("src/Antiphon.Analyzers/Layering/allowlist.txt")]
    [Arguments("src/Antiphon.Analyzers/Layering/layers.txt")]
    public async Task C2422_layer_root_paths_select_the_layering_guard(string path)
    {
        var ran = await RunAsync(Root(), "--path", path, "--json");
        ran.Exit.ShouldBe(0, ran.Text);
        using var json = JsonDocument.Parse(ran.Stdout);
        Strings(json.RootElement, "kinds").ShouldContain("layering-guard", path + "\n" + ran.Stdout);
        Strings(json.RootElement, "classes").ShouldContain(LayeringGuardClass, path + "\n" + ran.Stdout);
        FilterRows(json.RootElement, "filters").Single(row => row.Project == "tests/Antiphon.Tests").Filter
            .ShouldContain("(" + LayeringGuardClass + "*)", Case.Sensitive, path);
    }

    // The rc/2026-12-07.28 miss itself: the CARD-2126 commit that added the PhoneHomeRunnerDirectory -> HostStatsCache edge.
    [Test]
    public async Task C2422_the_rc28_infrastructure_edge_commit_selects_the_layering_guard()
    {
        const string commit = "277440a2c5bc256206d3a5296a63ba35238370c1";
        var root = Root();
        Git(root, "diff", "--name-only", commit + "^.." + commit)
            .ShouldContain("server/Infrastructure/Agents/SessionRunner/PhoneHomeRunnerDirectory.cs");
        using var selected = await SelectAsync(root, commit + "^.." + commit);
        Names(selected, "kinds").ShouldContain("layering-guard", selected.RootElement.GetRawText());
        Names(selected, "classes").ShouldContain(LayeringGuardClass, selected.RootElement.GetRawText());
    }

    // The row stays scoped to what the guard reads: a client, docs or migration path (the census skips server/Migrations)
    // does not pay for it.
    [Test]
    [Arguments("client/src/main.tsx")]
    [Arguments("docs/testing-and-build.md")]
    [Arguments("server/Migrations/C2422SyntheticMigration.cs")]
    public async Task C2422_paths_outside_the_layer_roots_do_not_select_the_layering_row(string path)
    {
        var ran = await RunAsync(Root(), "--path", path, "--json");
        ran.Exit.ShouldBe(0, ran.Text);
        using var json = JsonDocument.Parse(ran.Stdout);
        Strings(json.RootElement, "kinds").ShouldNotContain("layering-guard", path + "\n" + ran.Stdout);
    }

    // The row covers the whole census, today and after a new server top-level directory: every tracked server file the
    // guard reads (C1729LayeringRepository: git ls-files -- server, *.cs, not server/Migrations, no bin/obj) matches one
    // of its globs, and so do the two files embedded in the analyzer.
    [Test]
    public async Task C2422_layering_row_globs_cover_every_file_the_guard_reads()
    {
        var root = Root();
        using var table = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, "tests", "impacted-classes.json")));
        var row = table.RootElement.GetProperty("kinds").EnumerateArray()
            .Single(kind => kind.GetProperty("id").GetString() == "layering-guard");
        Strings(row, "classes").ShouldBe([LayeringGuardClass]);
        var globs = Strings(row, "globs").Select(ImpactedGlob.Regex).ToArray();
        var census = Git(root, "-c", "core.fsmonitor=false", "ls-files", "--", "server")
            .Where(p => p.EndsWith(".cs", StringComparison.Ordinal))
            .Where(p => !p.StartsWith("server/Migrations/", StringComparison.Ordinal)
                && !p.Split('/').Any(s => s is "bin" or "obj" || s.StartsWith("bin-", StringComparison.Ordinal)))
            .Concat(["src/Antiphon.Analyzers/Layering/layers.txt", "src/Antiphon.Analyzers/Layering/allowlist.txt"])
            .ToArray();
        census.Length.ShouldBeGreaterThan(1000, "nonempty-census");
        census.Where(path => !globs.Any(glob => glob.IsMatch(path))).ShouldBeEmpty("guard-read files the layering row misses");
    }
}
