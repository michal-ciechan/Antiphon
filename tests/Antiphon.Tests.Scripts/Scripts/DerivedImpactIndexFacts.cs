using System.Text.Json;
using Shouldly;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// The capped paths of the committed derived impact index and the reads of an index that both halves of its tests use.
/// Antiphon.Tests.Scripts compiles this file, and Antiphon.Tests.Invariants links it for DerivedImpactIndexInvariantTests.
/// </summary>
internal static class DerivedImpactIndexFacts
{
    internal const string LeakSweepPath = "tests/Antiphon.SessionRunner.Tests/PtyHostLeakSweep.cs";
    internal const string LandingGitPath = "server/Infrastructure/Git/LandingGit.cs";
    internal const string NotificationServicePath = "server/Application/Services/AgentTaskLandNotificationService.cs";
    // The land-graph-audit command (unit 11 of 2026-11-22-remaining-ps1-to-csharp.md; it replaced the audit-land-verification-*.ps1).
    internal const string AuditCommandPath = "scripts/lib/Antiphon.Nightly/LandGraphAuditRun.cs";

    internal static List<string> Edge(DerivedImpactIndex index, string path) =>
        index.Edges.Single(edge => edge.Path == path).Classes.ToList();

    internal static void Capped(DerivedImpactIndex index, string path)
    {
        var row = index.CappedPaths.Single(item => item.Path == path);
        row.Reason.ShouldBe("cap", path);
        row.Classes.ShouldBeGreaterThan(DerivedImpactIndexBuilder.Cap, path);
    }

    internal static List<string> Strings(JsonElement root, string property) =>
        root.GetProperty(property).EnumerateArray().Select(item => item.GetString() ?? "").ToList();

    internal static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Antiphon.sln was not found.");
    }
}
