using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.Tui;
using Antiphon.Server.Infrastructure.Security;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.AgentTui;

/// <summary>
/// <see cref="AgentTuiMetrics.RenderAsync"/> over an in-memory <see cref="IAgentTuiMetricsStore"/> (CARD-1729 Phase 9):
/// the profile gauge takes the latest validation run of the active revision, and no profiles means no validation read.
/// AgentTuiApiTests covers the scrape route on PostgreSQL and Phase9AgentTuiMetricsStoreTests the queries.
/// </summary>
[Category("Unit")]
public sealed class AgentTuiMetricsUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Profile_gauge_uses_the_latest_validation_of_the_active_revision_and_cache_age()
    {
        var profileId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var store = new FakeStore(
            [new AgentTuiMetricsProfileRow(profileId, AgentKind.Codex, true, revisionId, AgentTuiAuthenticationMode.ManagedEnvironment)],
            [
                new AgentTuiMetricsValidationRow(profileId, revisionId, AgentTuiValidationStatus.Failed, Now.AddMinutes(-10)),
                new AgentTuiMetricsValidationRow(profileId, revisionId, AgentTuiValidationStatus.Succeeded, Now.AddMinutes(-5)),
                new AgentTuiMetricsValidationRow(profileId, Guid.NewGuid(), AgentTuiValidationStatus.TimedOut, Now),
            ],
            [new AgentTuiMetricsCacheRow(AgentKind.Codex, AgentTuiModelAvailability.Verified, Now.AddSeconds(-90))]);

        var text = await new AgentTuiMetrics().RenderAsync(store, Ready(), new FakeTimeProvider(Now), default);

        text.ShouldContain("antiphon_agent_tui_profiles{runner_type=\"codex\",enabled=\"true\","
            + "validation_state=\"succeeded\",auth_mode=\"managed_environment\"} 1\n");
        text.ShouldContain("antiphon_agent_tui_model_cache_age_seconds{runner_type=\"codex\",cache_result=\"verified\"} 90\n");
        store.Reads.ShouldBe(["profiles", "validations", "models"]);
        store.ValidationProfileIds.ShouldBe([profileId]);
    }

    [Test]
    public async Task No_profiles_skips_the_validation_read_and_renders_the_empty_samples()
    {
        var store = new FakeStore([], [], []);

        var text = await new AgentTuiMetrics().RenderAsync(store, Ready(), new FakeTimeProvider(Now), default);

        store.Reads.ShouldBe(["profiles", "models"]);
        text.ShouldContain("antiphon_agent_tui_profiles{runner_type=\"unknown\",enabled=\"false\","
            + "validation_state=\"never_run\",auth_mode=\"unknown\"} 0\n");
        text.ShouldContain("antiphon_agent_tui_model_cache_age_seconds{runner_type=\"unknown\",cache_result=\"no_cache\"} 0\n");
    }

    private static DataProtectionKeyRingReadiness Ready() => new(() => true);

    private sealed class FakeStore(
        AgentTuiMetricsProfileRow[] profiles,
        AgentTuiMetricsValidationRow[] validations,
        AgentTuiMetricsCacheRow[] models) : IAgentTuiMetricsStore
    {
        public List<string> Reads { get; } = [];
        public Guid[] ValidationProfileIds { get; private set; } = [];

        public Task<AgentTuiMetricsProfileRow[]> ListProfilesAsync(CancellationToken ct)
        {
            Reads.Add("profiles");
            return Task.FromResult(profiles);
        }

        public Task<AgentTuiMetricsValidationRow[]> ListValidationRunsAsync(Guid[] profileIds, CancellationToken ct)
        {
            Reads.Add("validations");
            ValidationProfileIds = profileIds;
            return Task.FromResult(validations.Where(v => profileIds.Contains(v.ProfileId)).ToArray());
        }

        public Task<AgentTuiMetricsCacheRow[]> ListDiscoveredModelsAsync(CancellationToken ct)
        {
            Reads.Add("models");
            return Task.FromResult(models);
        }
    }
}
