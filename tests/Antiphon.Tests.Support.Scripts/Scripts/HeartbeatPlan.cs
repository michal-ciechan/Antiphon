using System.Text.Json.Nodes;

namespace Antiphon.Tests.Scripts;

/// <summary>The planned costs a qualification writes beside its groups, for the heartbeat and the watchdog that read them.</summary>
internal static class HeartbeatPlan
{
    internal static readonly string Source = new('a', 40);
    internal static readonly string Policy = new('b', 64);
    internal static readonly string CostFile = new('c', 64);
    internal static readonly string AssemblyDigest = new('d', 64);

    /// <summary>A suite's planned groups (groups-planned-&lt;suite&gt;.json) bound to the fixed digests.</summary>
    internal static string PlanJson(string suite, string runId, string attempt, params (string Chunk, double Seconds)[] groups) =>
        new JsonObject
        {
            ["version"] = 1, ["suite"] = suite, ["runId"] = runId, ["attempt"] = attempt, ["sourceDigest"] = Source, ["policyDigest"] = Policy,
            ["costFileDigest"] = CostFile, ["assemblyDigest"] = AssemblyDigest,
            ["groups"] = new JsonArray(groups.Select(g => (JsonNode)new JsonObject { ["chunk"] = g.Chunk, ["plannedSeconds"] = g.Seconds }).ToArray()),
        }.ToJsonString();

    /// <summary>The planned index (groups-planned-index.json) naming each suite's plan file.</summary>
    internal static string IndexJson(string runId, string attempt, params string[] suites) =>
        new JsonObject
        {
            ["version"] = 1, ["runId"] = runId, ["attempt"] = attempt,
            ["suites"] = new JsonArray(suites.Select(s => (JsonNode)new JsonObject
            {
                ["suite"] = s, ["file"] = "groups-planned-" + s + ".json", ["runId"] = runId, ["attempt"] = attempt, ["sourceDigest"] = Source,
                ["policyDigest"] = Policy, ["costFileDigest"] = CostFile, ["assemblyDigest"] = AssemblyDigest,
            }).ToArray()),
        }.ToJsonString();
}
