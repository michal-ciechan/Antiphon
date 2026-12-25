using System.Text.Json;
using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts.Nightly;

/// <summary>
/// W2-nightly S23. The compiled gate catalog writer (antiphon-scripts live-lane-scan-gates, the old ScanGates case of
/// scripts/test-live-lane-manifest.ps1) over the repository's own sources, policy and tests/live-lanes.json. The
/// catalog may lag the sources (a new gate has no row yet: EveryLiveGateHasDisposition reports it), so the rewrite is
/// compared row by row: the core and additiveContract rows come back as committed, every committed row of a gate the
/// scan still finds comes back with the same text, and there is one row per scanned gate.
/// </summary>
[Category("Unit")]
public sealed class LiveLaneGateScanTests
{

    [Test]
    public void DetectsHeadedLookupWhenTargetIsNamedFirst()
    {
        var scan = ScanHeadedGateCases($$"""
            [Test]
            public void RequiresFlagWithTargetFirst()
            {
                if (Environment.GetEnvironmentVariable(target: EnvironmentVariableTarget.Process, variable: "{{HeadedFlag}}") != "1")
                    throw new InvalidOperationException();
            }

            [Test]
            public void RequiresFlagWithVariableFirst()
            {
                if (Environment.GetEnvironmentVariable(variable: "{{HeadedFlag}}") != "1")
                    throw new InvalidOperationException();
            }

            [Test]
            public void SeedsChildEnvironment()
            {
                var childEnvironment = new Dictionary<string, string> { ["{{HeadedFlag}}"] = "1" };
                _ = Environment.GetEnvironmentVariable(target: EnvironmentVariableTarget.Process, variable: "OTHER_FLAG");
            }
            """);

        scan.Gates.Select(gate => gate.Method).ShouldBe(["RequiresFlagWithTargetFirst", "RequiresFlagWithVariableFirst"]);
        foreach (var gate in scan.Gates)
            gate.Shapes.ShouldBe([HeadedFlag]);
    }

    [Test]
    public void IgnoresPrintedLookupTextButDetectsExecutableLookup()
    {
        var scan = ScanHeadedGateCases($$"""
            [Test]
            public void PrintsLookupText() =>
                Console.WriteLine("Environment.GetEnvironmentVariable(variable: {{HeadedFlag}})");

            [Test]
            public void PrintsQuotedLookupText() =>
                Console.WriteLine("Environment.GetEnvironmentVariable(\"{{HeadedFlag}}\")");

            [Test]
            public void RequiresFlagFromLookupResult()
            {
                if ($"{Environment.GetEnvironmentVariable("{{HeadedFlag}}")}" != "1")
                    throw new InvalidOperationException();
            }
            """);

        scan.Gates.Select(gate => gate.Method).ShouldBe(["RequiresFlagFromLookupResult"]);
        scan.Gates.Single().Shapes.ShouldBe([HeadedFlag]);
    }

    [Test]
    public void Scan_reads_only_project_files_that_can_hold_a_gate_in_project_order()
    {
        using var fixture = NightlyFixture.Create("live-lane-prefilter");
        void Write(string relative, string text)
        {
            var path = fixture.PathOf(relative.Split('/'));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        string Gate(string name) => "namespace Scratch;\n" + ExplicitAttribute + "\npublic class " + name + "\n{\n    [Test]\n    public void Run() { }\n}\n";
        Write("tests/Antiphon.Herdr.Tests/HerdrGate.cs", Gate("HerdrGate"));
        Write("tests/Antiphon.Tests/Live/TestsGate.cs", Gate("TestsGate"));
        Write("tests/Antiphon.Tests/Plain.cs", "namespace Scratch;\n// explicit only in a comment\npublic class Plain\n{\n    [Test]\n    public void Run() { }\n}\n");
        // Build output and ignored folders are never scanned; neither is a project the scan does not list.
        Write("tests/Antiphon.Tests/bin/Debug/BinCopy.cs", Gate("BinCopy"));
        Write("tests/Antiphon.Tests/obj/ObjCopy.cs", Gate("ObjCopy"));
        Write("tests/Antiphon.Tests/bin-verify/BinVerifyCopy.cs", Gate("BinVerifyCopy"));
        Write("tests/Antiphon.Tests/.gitignore", "Ignored/\n");
        Write("tests/Antiphon.Tests/Ignored/IgnoredGate.cs", Gate("IgnoredGate"));
        Write("tests/Unlisted.Tests/UnlistedGate.cs", Gate("UnlistedGate"));

        var scan = LiveLaneGateScan.Scan(fixture.Root);

        scan.Unresolved.ShouldBe(0);
        scan.Gates.Select(gate => gate.Project + "|" + gate.Class).ShouldBe(["Antiphon.Tests|TestsGate", "Antiphon.Herdr.Tests|HerdrGate"]);
        scan.Gates.ShouldAllBe(gate => gate.Shapes.SequenceEqual(new[] { "Explicit" }));
    }

    // Split the names so that the repository scan does not inspect the fixture templates.
    private const string HeadedFlag = "ANTIPHON_" + "HEADED_TESTS";
    private const string ExplicitAttribute = "[" + "Explicit]";

    private static LiveLaneGateScanResult ScanHeadedGateCases(string methods)
    {
        using var fixture = NightlyFixture.Create("live-lane-headed-gates");
        var source = fixture.PathOf("HeadedGateCases.cs");
        File.WriteAllText(source, $$"""
            namespace Scratch;
            [Category("Unit")]
            public class HeadedGateCases
            {
                {{methods}}
            }
            """);

        var scan = LiveLaneGateScan.Scan(fixture.Root, source);
        scan.Unresolved.ShouldBe(0);
        return scan;
    }

    internal static string Key(JsonElement row) =>
        LiveLaneGateScan.IdentityKey(row.GetProperty("project").GetString(), row.GetProperty("namespace").GetString(),
            row.GetProperty("class").GetString(), row.GetProperty("method").GetString(),
            row.GetProperty("arguments").EnumerateArray().Select(a => a.GetString() ?? ""));
}
