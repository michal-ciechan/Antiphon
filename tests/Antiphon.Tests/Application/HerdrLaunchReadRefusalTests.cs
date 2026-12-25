using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2445: named-tab preflight and herdr-attach inspection use the same one-shot capability
/// read. A limiter refusal must defer. A definite miss stays <c>herdr_refused</c>. Preflight has
/// no launch queue; the deferral is the 503 the Start caller receives.
/// </summary>
[Category("Unit")]
[NotInParallel("C2445GrokRulesLaunchRead")]
public sealed class HerdrLaunchReadRefusalTests
{
    [Test]
    [Timeout(60_000)]
    public async Task C2445_limiter_refused_named_tab_preflight_defers_without_placement()
    {
        var handler = new CapabilityProbeHandler(CapabilityProbeHandler.Answer.Limiter);
        using var transport = CapabilityProbeHttp.Open(handler);
        var routing = new RoutingSessionRunnerClient(new LocalRunnerDirectory(transport.Runner));

        var deferred = await Should.ThrowAsync<RunnerLaunchDeferredException>(() =>
            HerdrLane.PolicyOnly.PreflightNamedPlacementAsync(
                routing,
                new HerdrLaunchOptions("none", "Antiphon", null, "g", TabLabel: "Orch"),
                Guid.NewGuid(),
                waitForOldProcess: false,
                CancellationToken.None));

        deferred.Code.ShouldBe(RunnerLaunchDeferredException.ProblemCode);
        deferred.Reason.ShouldBe("limiter");
        deferred.Message.ShouldNotContain("does not advertise");
        handler.CapabilityReads.ShouldBeGreaterThanOrEqualTo(5);
        handler.Paths.ShouldAllBe(path => path == "/capabilities");
    }

    [Test]
    [Timeout(60_000)]
    public async Task C2445_definite_missing_named_tab_capability_is_still_a_conflict()
    {
        var handler = new CapabilityProbeHandler(CapabilityProbeHandler.Answer.MissingNamedTab);
        using var transport = CapabilityProbeHttp.Open(handler);
        var routing = new RoutingSessionRunnerClient(new LocalRunnerDirectory(transport.Runner));

        var conflict = await Should.ThrowAsync<ConflictException>(() =>
            HerdrLane.PolicyOnly.PreflightNamedPlacementAsync(
                routing,
                new HerdrLaunchOptions("none", "Antiphon", null, "g", TabLabel: "Orch"),
                Guid.NewGuid(),
                waitForOldProcess: false,
                CancellationToken.None));

        conflict.Code.ShouldBe(HerdrProblemTypes.Refused);
        conflict.Message.ShouldContain(RunnerCapabilityFeatures.HerdrNamedTabPlacement);
        handler.CapabilityReads.ShouldBe(1);
        handler.Paths.ShouldAllBe(path => path == "/capabilities");
    }

    [Test]
    [Timeout(60_000)]
    public async Task C2445_limiter_refused_attach_read_after_a_cached_snapshot_still_inspects()
    {
        var handler = new CapabilityProbeHandler(CapabilityProbeHandler.Answer.CachedHerdrThenLimiter);
        using var transport = CapabilityProbeHttp.Open(handler);

        var pane = await HerdrLane.PolicyOnly.InspectPaneAsync(
            transport.Runner, AgentKind.Grok, "pane-1", CancellationToken.None);

        pane.PaneId.ShouldBe("pane-1");
        pane.ExpectedKind.ShouldBe(HerdrAgentKinds.Grok);
        pane.Pid.ShouldBe(1);
        handler.Paths.ShouldContain(path => path.StartsWith("/herdr/panes/", StringComparison.Ordinal));
    }
}
