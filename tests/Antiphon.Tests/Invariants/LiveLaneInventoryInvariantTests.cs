using System.Diagnostics;
using Antiphon.Nightly;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;
using Antiphon.Tests.Scripts;
using static Antiphon.Tests.Scripts.LiveLaneInventoryTests;

namespace Antiphon.Tests.Invariants;

[Category("Unit")]
[Category("RepositoryInvariant")]
public sealed class LiveLaneInventoryInvariantTests
{
    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void ExactCoreRoster()
    {
        var result = LiveLaneProcess.Roster("ExactCoreRoster", LiveLaneRoster.LiveClaudeProject, LiveClaudeAssembly);
        result.Failures.ShouldBeEmpty(string.Join('\n', result.Failures));
    }

    [Test]
    public void EveryLiveGateHasDisposition()
    {
        var failures = Antiphon.Nightly.LiveLaneGateScan.Matrix(LiveLaneProcess.FindRepo());
        failures.ShouldBeEmpty(string.Join('\n', failures));
    }

    /// <summary>
    /// Windows Full 557cdb63: an [Explicit] gate left "diagnostic" stays required in the rc census, but a class filter
    /// never runs an [Explicit] test, so Full reports it missing (RcManifestScaleTests). Every Explicit gate is core or
    /// policy-excluded.
    /// </summary>
    [Test]
    public void ExplicitGatesAreNeverFullRequired()
    {
        var repo = LiveLaneProcess.FindRepo();
        var exclusions = Antiphon.Nightly.LiveLaneGateScan.RcExclusions(repo);
        var required = Antiphon.Nightly.LiveLaneGateScan.Scan(repo).Gates
            .Where(gate => gate.Shapes.Contains("Explicit", StringComparer.Ordinal))
            .Where(gate => Antiphon.Nightly.LiveLaneGateScan.Disposition(gate, exclusions).Disposition == "diagnostic")
            .Select(gate => gate.Key)
            .ToArray();
        required.ShouldBeEmpty(string.Join('\n', required));
    }

    /// <summary>The gate shapes that skip without a live CLI or headed opt-in (a field, so the gate scan of this test's
    /// body does not read the shape names as a gate of its own).</summary>
    static readonly string[] SelfSkippingShapes = ["ANTIPHON_HEADED_TESTS", "SkipIfNotEligible"];

    /// <summary>
    /// rc run e4e44164 chunk agents-pty/ordinary-all-profile-77: the disposition names a policy-excluded gate by class,
    /// but an exclusion row with methods excludes only those methods. A self-skipping live gate
    /// (the eligibility or headed-environment shape) whose method that row leaves out stays rc-required, skips
    /// without the real CLI, and fails its chunk (Zero tests ran, exit 8). Every such gate's method is excluded.
    /// </summary>
    [Test]
    public void PolicyExcludedSkipGatesAreExcludedByMethod()
    {
        var repo = LiveLaneProcess.FindRepo();
        var exclusions = Antiphon.Nightly.LiveLaneGateScan.RcExclusions(repo);
        var required = Antiphon.Nightly.LiveLaneGateScan.Scan(repo).Gates
            .Where(gate => gate.Shapes.Any(SelfSkippingShapes.Contains))
            .Where(gate => Antiphon.Nightly.LiveLaneGateScan.Disposition(gate, exclusions).Disposition == "policy-excluded")
            .Where(gate => !exclusions.Any(row => string.Equals(row.Class, gate.Class, StringComparison.OrdinalIgnoreCase)
                && ((row.Methods ?? []).Length == 0 || (row.Methods ?? []).Contains(gate.Method, StringComparer.Ordinal))))
            .Select(gate => gate.Key)
            .ToArray();
        required.ShouldBeEmpty(string.Join('\n', required));
    }
}
