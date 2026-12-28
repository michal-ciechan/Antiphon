using System.Text.Json;
using Antiphon.Nightly;

namespace Antiphon.Tests.Scripts.Nightly;

/// <summary>The clone with an npm client and the sealed selection attempt that the nightly tests hop and the source stamp cases run on.</summary>
internal static class NightlySelectionWorld
{
    private static string Sha => NightlyTestsWorld.Sha;

    /// <summary>
    /// New-C1341NpmFixture: a clone with the policy and a stub test project per policy project row, a client directory, and
    /// npm.cmd under a "Program Files" directory first on the PATH the run reads.
    /// </summary>
    internal static NightlyTestsWorld NpmWorld(out string launcher, out string client)
    {
        var world = new NightlyTestsWorld("s15-c1341", copyProjects: false);
        using (var policy = JsonDocument.Parse(File.ReadAllText(world.PolicyPath)))
            foreach (var row in policy.RootElement.GetProperty("projectDispositions").EnumerateArray())
            {
                var stub = Path.Combine(world.Clone, row.GetProperty("project").GetString()!.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(stub)!);
                File.WriteAllText(stub, "<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>" + Environment.NewLine);
            }
        client = Path.Combine(world.Clone, "client");
        Directory.CreateDirectory(client);
        var launcherDir = world.Fixture.PathOf("Program Files", "nodejs");
        Directory.CreateDirectory(launcherDir);
        launcher = Path.Combine(launcherDir, "npm.cmd");
        File.WriteAllText(launcher, "@echo off\r\nexit /b 0\r\n");
        world.Variable("PATH", launcherDir + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
        return world;
    }

    /// <summary>
    /// A Full selection attempt and its selection written as Save-ReleaseSelectionAttempt writes them (canonical JSON under
    /// &lt;release root&gt;/candidates/&lt;id&gt;/attempts/&lt;run&gt;), and the request that binds them.
    /// An Impact attempt (CARD-2607) is sealed as Save-ReleaseSelectionAttempt seals one: effective mode and coverage scope
    /// Impact, the impact document retained beside the attempt (restart-selection.json) with its kind and digest in the
    /// selection, and the request naming that retained copy. <paramref name="impactJson"/> is the document (default: an
    /// empty complete release-uncapped selection).
    /// </summary>
    internal static ReleaseSelectionRequest SelectionFixture(NightlyFixture fixture, bool reuse = false, string runId = "run-1", string? timingRoot = null, string mode = "Full",
        string? impactJson = null)
    {
        var releaseRoot = fixture.PathOf("releases");
        var dir = Path.Combine(releaseRoot, "candidates", "cand-1", "attempts", runId);
        var attemptPath = Path.Combine(dir, "selection-attempt.json");
        var selectionPath = Path.Combine(dir, "selection.json");
        timingRoot ??= fixture.PathOf("timing");
        var impact = RcImpactSelection.Is(mode);
        var scope = impact ? "Impact" : "Full";
        var impactPath = impact ? ReleaseSelectionAttempt.Retained(attemptPath) : "";
        if (!reuse)
        {
            Directory.CreateDirectory(dir);
            var selection = new System.Collections.Specialized.OrderedDictionary
            {
                { "format", ReleaseSelectionAttempt.SelectionFormat }, { "candidateSha", Sha }, { "baselineSha", "" }, { "requestedMode", mode }, { "effectiveMode", scope },
                { "coverageScope", scope }, { "proposal", null }, { "fallbackReasons", new object[] { "baseline-absent" } }, { "executionEvidence", false },
            };
            if (impact)
            {
                File.WriteAllText(impactPath, impactJson ?? """{ "ok": true, "mode": "release-uncapped", "schema": 1, "complete": true, "classes": [] }""");
                selection["kind"] = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(impactPath))?["mode"]?.GetValue<string>();
                selection["impactDigest"] = NightlyPaths.FileSha256(impactPath);
            }
            var selectionText = NightlyDocuments.CanonicalJson(selection);
            File.WriteAllText(selectionPath, selectionText);
            var attempt = new System.Collections.Specialized.OrderedDictionary
            {
                { "format", ReleaseSelectionAttempt.AttemptFormat }, { "repository", "michal-ciechan/Antiphon" }, { "candidateId", "cand-1" }, { "candidateRef", "rc/2026-11-21" },
                { "candidateSha", Sha }, { "baselineSha", "" }, { "requestedMode", mode }, { "effectiveMode", scope }, { "coverageScope", scope }, { "profile", "rc" },
                { "runId", runId }, { "attempt", 1 }, { "selectionDigest", TestPhaseRecords.Sha256Text(selectionText) }, { "contract", null }, { "baselineDigest", "" },
                { "qualificationDigest", "" }, { "trainDigest", "" }, { "fallbackReasons", new object[] { "baseline-absent" } }, { "baselineReceiptPath", "" },
                { "qualificationPath", "" }, { "timingRoot", timingRoot }, { "releaseIntentPath", "" }, { "trainManifestPath", "" },
            };
            File.WriteAllText(attemptPath, NightlyDocuments.CanonicalJson(attempt));
        }
        return new ReleaseSelectionRequest
        {
            RepositoryRoot = fixture.PathOf("checkout"), CandidateSha = Sha, CandidateRef = "origin/rc/2026-11-21", Repository = "michal-ciechan/Antiphon", Profile = "rc",
            ReleaseRoot = releaseRoot, CandidateId = "cand-1", RunId = runId, SelectionMode = mode, BaselineSha = "", BaselineReceiptPath = "", QualificationPath = "",
            TimingRoot = timingRoot, TrainManifestPath = "", ReleaseIntentPath = "", SelectionAttemptPath = attemptPath,
            SelectionAttemptDigest = NightlyPaths.FileSha256(attemptPath), SelectionPath = selectionPath, SelectionDigest = TestPhaseRecords.Sha256Text(File.ReadAllText(selectionPath)),
            Attempt = "1", ImpactSelectionPath = impactPath,
        };
    }
}
