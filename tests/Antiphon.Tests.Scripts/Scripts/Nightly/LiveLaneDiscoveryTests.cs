using System.Text.Json;
using Antiphon.Nightly;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts.Nightly;

/// <summary>
/// W2-nightly S24. The live-lane discovery, roster, export, receipt and scratch of the old live-lane-manifest.ps1, compiled
/// (scripts/lib/Antiphon.Nightly/LiveLane*.cs): the old ExtraArgumentDecoyFirst, ExportPending, ProducerReceipt,
/// ScratchResidue, BindManifest and WriteFixture cases of the old driver (scripts/test-live-lane-manifest.ps1), in-process. The
/// roster rows themselves are LiveClaudeCoreRosterTests.ExactCoreRoster (the live Claude project, unit 60) and
/// LiveClaudeInventoryTests.ExactPtyCoreRoster.
/// Scratch lives under .antiphon/live-lane-capture and is removed.
/// </summary>
[Category("Unit")]
public sealed class LiveLaneDiscoveryTests
{
    private static string Repo => LiveLaneInventoryTests.LiveLaneProcess.FindRepo();

    [Test]
    [Arguments(3)]
    [Arguments(7)]
    [Arguments(10)]
    [Arguments(15)]
    public void The_roster_command_fails_when_its_listing_fails(int exit)
    {
        using var fixture = NightlyFixture.Create("failed-roster");
        var assembly = fixture.PathOf("test.dll");
        File.WriteAllText(assembly, "assembly");

        var result = LiveLaneRoster.RunCase(Repo, LiveLaneRoster.LiveClaudeProject, assembly, fixture.Root,
            new LiveLaneContext(), inner: new RecordingLauncher(_ => new NightlyLaunchResult
            {
                ExitCode = exit, ChildrenExited = true, LogText = "last roster line"
            }));

        result.DiscoveryOk.ShouldBeFalse();
        result.Error.ShouldContain("exit " + exit);
        if (exit == 7)
        {
            result.Error.ShouldContain("the test host ended abnormally");
            result.Error.ShouldContain("last roster line");
        }
        result.ExitCode.ShouldNotBe(0);
    }

    [Test]
    public void ExtraArgumentDecoyFirst()
    {
        var failures = LiveLaneRoster.ExtraArgumentDecoyFirstWitness(Repo);
        failures.ShouldBeEmpty(string.Join('\n', failures));
    }

    [Test]
    public void ExportPending()
    {
        var problems = LiveLaneExports.ExportPendingWitness(Repo);
        problems.ShouldBeEmpty(string.Join('\n', problems));
    }

    /// <summary>The receipt shapes, and the census refusing a red receipt (census-skipped-receipt, W2-nightly S25).</summary>
    [Test]
    public void ProducerReceipt()
    {
        var problems = LiveLaneReceipt.ProducerReceiptWitness(Repo, LiveLaneCensus.RefusesRedReceipt);
        problems.ShouldBeEmpty(string.Join('\n', problems));
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void ScratchResidue()
    {
        var repo = Repo;
        var problems = LiveLaneScratch.ScratchResidueWitness(repo, LiveLaneManifestFiles.FixtureRel, LiveLaneCensus.ProtectedPaths);
        problems.ShouldBeEmpty(string.Join('\n', problems));
    }

    /// <summary>
    /// The captures bound to the committed core identities, each with the uid and categories the committed manifest
    /// has, give back tests/live-lanes.json byte for byte; a missing or doubled node and a missing capture refuse.
    /// </summary>
    [Test]
    public void BindManifest()
    {
        var repo = Repo;
        var scratch = new LiveLaneScratch();
        try
        {
            var capture = scratch.NewOwned(repo, "bindmanifest" + Guid.NewGuid().ToString("N"));
            var committedPath = Path.Combine(repo, "tests", "live-lanes.json");
            using var committed = JsonDocument.Parse(File.ReadAllText(committedPath));
            var core = committed.RootElement.GetProperty("core").EnumerateArray().ToList();
            core.Count.ShouldBe(LiveLaneContract.Core.Count);
            List<LiveLaneNode> Nodes(string project) => core.Where(row => row.GetProperty("project").GetString() == project).Select(row => new LiveLaneNode
            {
                Project = project,
                Uid = row.GetProperty("uid").GetString()!,
                Namespace = row.GetProperty("namespace").GetString()!,
                Type = row.GetProperty("class").GetString()!,
                Method = row.GetProperty("method").GetString()!,
                Arguments = row.GetProperty("arguments").EnumerateArray().Select(a => a.GetString()!).ToArray(),
                Categories = row.GetProperty("categories").EnumerateArray().Select(a => a.GetString()!).ToArray(),
            }).ToList();
            // Every core row names the live Claude project (unit 60): one capture binds them all.
            core.ShouldAllBe(row => row.GetProperty("project").GetString() == LiveLaneRoster.LiveClaudeProject);
            var live = Nodes(LiveLaneRoster.LiveClaudeProject);
            // A decoy of the same method under another argument is not a second hit.
            var submit = live.Single(n => n.Method == "Submitting_via_two_writes_completes_a_turn");
            live.Insert(0, new LiveLaneNode { Project = submit.Project, Uid = "decoy", Namespace = submit.Namespace, Type = submit.Type, Method = submit.Method, Arguments = ["fakeclaude"] });
            WriteCapture(capture, LiveLaneRoster.LiveClaudeProject, live);

            var output = Path.Combine(capture, "live-lanes.json");
            LiveLaneManifestFiles.BindManifest(repo, capture, output).ShouldBe(output);
            File.ReadAllText(output).ReplaceLineEndings("\n").ShouldBe(File.ReadAllText(committedPath).ReplaceLineEndings("\n"));

            WriteCapture(capture, LiveLaneRoster.LiveClaudeProject, live.Where(n => n.Uid != submit.Uid).ToList());
            Refusal(() => LiveLaneManifestFiles.BindManifest(repo, capture, output)).ShouldBe("bind-miss Submitting_via_two_writes_completes_a_turn count=0");
            WriteCapture(capture, LiveLaneRoster.LiveClaudeProject, live.Concat([submit]).ToList());
            Refusal(() => LiveLaneManifestFiles.BindManifest(repo, capture, output)).ShouldBe("bind-miss Submitting_via_two_writes_completes_a_turn count=2");
            File.Delete(Path.Combine(capture, LiveLaneRoster.LiveClaudeProject + ".discovery.json"));
            Refusal(() => LiveLaneManifestFiles.BindManifest(repo, capture, output)).ShouldBe("capture-missing Antiphon.LiveClaude.Tests");
        }
        finally
        {
            scratch.Clear();
        }
    }

    /// <summary>
    /// The committed census fixture's nodes, split back into the two roster captures, give back the fixture byte for
    /// byte (its producing source and per-project hashes from the captures); a missing capture refuses.
    /// </summary>
    [Test]
    public void WriteFixture()
    {
        var repo = Repo;
        var scratch = new LiveLaneScratch();
        try
        {
            var capture = scratch.NewOwned(repo, "writefixture" + Guid.NewGuid().ToString("N"));
            var committedPath = Path.Combine(repo, LiveLaneManifestFiles.FixtureRel);
            var committedText = File.ReadAllText(committedPath);
            using (var committed = JsonDocument.Parse(committedText))
            {
                var producing = committed.RootElement.GetProperty("producing");
                var nodes = committed.RootElement.GetProperty("nodes").EnumerateArray().ToList();
                foreach (var project in producing.GetProperty("projects").EnumerateArray())
                {
                    var name = project.GetProperty("project").GetString()!;
                    WriteCaptureElements(capture, name, project.GetProperty("assemblyHash").GetString()!,
                        nodes.Where(n => n.TryGetProperty("project", out var p) && p.GetString() == name));
                }
                var output = Path.Combine(capture, "fixture", "full-discovery-before.json");
                LiveLaneManifestFiles.WriteFixture(repo, capture, producing.GetProperty("sourceSha").GetString(), output).ShouldBe(output);
                var written = File.ReadAllText(output).ReplaceLineEndings("\n");
                var expected = committedText.ReplaceLineEndings("\n");
                var at = 0;
                while (at < written.Length && at < expected.Length && written[at] == expected[at]) at++;
                string Near(string text) => text.Substring(Math.Max(0, at - 80), Math.Min(text.Length, at + 80) - Math.Max(0, at - 80));
                (at == written.Length && at == expected.Length).ShouldBeTrue("the rewritten fixture differs at " + at + ": written=" + Near(written) + " committed=" + Near(expected));
            }
            File.Delete(Path.Combine(capture, LiveLaneRoster.PtyProject + ".discovery.json"));
            Should.Throw<FileNotFoundException>(() => LiveLaneManifestFiles.WriteFixture(repo, capture, "sha", Path.Combine(capture, "other.json")));
        }
        finally
        {
            scratch.Clear();
        }
    }


    /// <summary>
    /// CARD-2491 (duplicates CARD-2354, CARD-2421): a --list-tests child without --results-directory makes an empty
    /// TestResults folder beside the listed assembly. The assembly census lists the test assemblies
    /// in their build outputs, and a later --no-build row refused that unsealed folder (output_custody_unverified).
    /// The real staged timing-probe host is listed from a private copy; nothing may appear next to it.
    /// </summary>
    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void Discovery_leaves_no_results_directory_beside_the_listed_assembly()
    {
        var staged = Path.GetDirectoryName(C1514Support.StagedProbe())!;
        File.Exists(C1514Support.StagedProbe()).ShouldBeTrue("timing probe must be staged by the parent build");
        var scratch = OwnedTempRoot.CreateOwned();
        try
        {
            var host = Path.Combine(scratch, "host");
            foreach (var file in Directory.EnumerateFiles(staged, "*", SearchOption.AllDirectories))
            {
                var destination = Path.Combine(host, Path.GetRelativePath(staged, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination);
            }
            var before = Directory.EnumerateFileSystemEntries(host).Order(StringComparer.Ordinal).ToArray();
            var assembly = Path.Combine(host, Path.GetFileName(C1514Support.StagedProbe()));

            var discovery = LiveLaneDiscovery.Run(Repo, "Antiphon.TestTiming.Probe", assembly, Path.Combine(scratch, "capture"));

            discovery.Ok.ShouldBeTrue(discovery.Error);
            discovery.Nodes.ShouldNotBeEmpty();
            Directory.EnumerateFileSystemEntries(host).Order(StringComparer.Ordinal).ToArray()
                .ShouldBe(before, "the listing must not write into the listed assembly's directory");
        }
        finally
        {
            OwnedTempRoot.Release(scratch);
        }
    }

    private static string Refusal(Action action) => Should.Throw<InvalidOperationException>(action).Message;

    // A roster capture as LiveLaneDiscovery.Run writes it (only the fields the writers read).
    private static void WriteCapture(string capture, string project, IReadOnlyList<LiveLaneNode> nodes)
    {
        using var stream = File.Create(Path.Combine(capture, project + ".discovery.json"));
        using var writer = new Utf8JsonWriter(stream);
        writer.WriteStartObject();
        writer.WriteString("format", "antiphon-live-lane-discovery-capture-v1");
        writer.WriteString("project", project);
        writer.WriteString("assemblyHash", new string('a', 64));
        writer.WriteStartArray("nodes");
        foreach (var node in nodes)
        {
            writer.WriteStartObject();
            writer.WriteString("project", node.Project);
            writer.WriteString("uid", node.Uid);
            writer.WriteString("namespace", node.Namespace);
            writer.WriteString("type", node.Type);
            writer.WriteString("method", node.Method);
            writer.WriteStartArray("arguments");
            foreach (var a in node.Arguments) writer.WriteStringValue(a);
            writer.WriteEndArray();
            writer.WriteStartArray("categories");
            foreach (var c in node.Categories) writer.WriteStringValue(c);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteCaptureElements(string capture, string project, string assemblyHash, IEnumerable<JsonElement> nodes)
    {
        using var stream = File.Create(Path.Combine(capture, project + ".discovery.json"));
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        writer.WriteStartObject();
        writer.WriteString("project", project);
        writer.WriteString("assemblyHash", assemblyHash);
        writer.WritePropertyName("nodes");
        writer.WriteStartArray();
        foreach (var node in nodes) node.WriteTo(writer);
        writer.WriteEndArray();
        writer.WriteEndObject();
    }
}
