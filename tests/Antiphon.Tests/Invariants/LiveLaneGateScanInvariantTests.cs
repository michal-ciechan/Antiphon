using Antiphon.Tests.Scripts;
using System.Text.Json;
using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;
using Antiphon.Tests.Scripts.Nightly;
using static Antiphon.Tests.Scripts.Nightly.LiveLaneGateScanTests;

namespace Antiphon.Tests.Invariants;

[Category("Unit")]
[Category("RepositoryInvariant")]
public sealed class LiveLaneGateScanInvariantTests
{
    // One catalog written over this checkout: the two tests compare the same file with different things.
    private static readonly Lazy<(bool AtRequestedPath, int Count, int Unresolved, string Text)> Catalog = new(() =>
    {
        var output = Path.Combine(Path.GetTempPath(), "antiphon-gate-catalog-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var written = LiveLaneGateScan.WriteCatalog(LiveLaneInventoryTests.LiveLaneProcess.FindRepo(), output);
            return (written.Path == output, written.Count, written.Unresolved, File.ReadAllText(output).ReplaceLineEndings("\n"));
        }
        finally
        {
            File.Delete(output);
        }
    });

    [Test]
    public void ScanGates()
    {
        var repo = LiveLaneInventoryTests.LiveLaneProcess.FindRepo();
        var written = Catalog.Value;
        written.AtRequestedPath.ShouldBeTrue();
        var scan = CheckoutSnapshot.LiveGates(); // a second scan of its own, not the one behind the catalog
        written.Count.ShouldBe(scan.Gates.Count);
        written.Unresolved.ShouldBe(scan.Unresolved);

        var committedText = File.ReadAllText(Path.Combine(repo, "tests", "live-lanes.json")).ReplaceLineEndings("\n");
        var rewrittenText = written.Text;
        using var committed = JsonDocument.Parse(committedText);
        using var rewritten = JsonDocument.Parse(rewrittenText);
        rewrittenText.ShouldStartWith("{\n  \"format\": \"antiphon-live-lanes-v1\",\n  \"core\": [");
        rewrittenText.ShouldEndWith("\n}\n");
        foreach (var name in new[] { "core", "additiveContract" })
            rewritten.RootElement.GetProperty(name).GetRawText().ShouldBe(committed.RootElement.GetProperty(name).GetRawText(), name);

        var rows = rewritten.RootElement.GetProperty("gates").EnumerateArray().ToList();
        rows.Count.ShouldBe(scan.Gates.Count);
        var byKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows) byKey.TryAdd(Key(row), row.GetRawText());
        foreach (var gate in scan.Gates) byKey.ShouldContainKey(gate.Key);
        var carried = 0;
        foreach (var row in committed.RootElement.GetProperty("gates").EnumerateArray())
        {
            if (!byKey.TryGetValue(Key(row), out var text)) continue;
            text.ShouldBe(row.GetRawText(), Key(row));
            carried++;
        }
        carried.ShouldBeGreaterThan(0);
    }

    /// <summary>
    /// rc run 885ee26d chunk antiphon/invariant-invariant-all-group-1 (CARD-0599 exclusion added to the rc policy
    /// without re-running the scanner): the committed tests/live-lanes.json is exactly what
    /// `scripts/antiphon live-lane-scan-gates` would write, so a policy or gate change that moves a disposition,
    /// adds or drops a gate fails here, not in an rc run. Line ends are compared normalised.
    /// </summary>
    [Test]
    public void CommittedCatalogIsWhatTheScannerWrites()
    {
        var repo = LiveLaneInventoryTests.LiveLaneProcess.FindRepo();
        var committed = File.ReadAllText(Path.Combine(repo, "tests", "live-lanes.json")).ReplaceLineEndings("\n").Split('\n');
        var rewritten = Catalog.Value.Text.Split('\n');
        var first = Enumerable.Range(0, Math.Min(committed.Length, rewritten.Length))
            .FirstOrDefault(i => !string.Equals(committed[i], rewritten[i], StringComparison.Ordinal), -1);
        if (first < 0 && committed.Length != rewritten.Length) first = Math.Min(committed.Length, rewritten.Length);
        first.ShouldBe(-1, first < 0 ? "" : "tests/live-lanes.json is stale from line " + (first + 1)
            + ": committed '" + (first < committed.Length ? committed[first] : "<end>") + "', scanner '"
            + (first < rewritten.Length ? rewritten[first] : "<end>")
            + "'; run scripts/antiphon live-lane-scan-gates and commit the result");
    }
}
