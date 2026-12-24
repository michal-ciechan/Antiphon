using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0324: one Critical incident per GROK_HOME; a later registry-path Grok ready launch
/// closes the episode. A standing profile (TuiProfileRevisionId set) must not close it.
/// Rows live in an in-memory store (CARD-1729 Phase 9); the EF store has its own Postgres test.
/// </summary>
[Category("Unit")]
public class GrokSignInIncidentTests
{
    [Test]
    public async Task An_open_episode_stays_open_until_a_registry_Grok_session_is_Running()
    {
        var home = Path.Combine(Path.GetTempPath(), $"antiphon-grok-home-{Guid.NewGuid():N}");
        var db = new InMemoryProviderSignInIncidentStore();
        var now = DateTime.UtcNow;
        var incidentId = Guid.NewGuid();
        db.Incidents.Insert(new AgentIncident
        {
            Id = incidentId,
            Kind = AgentIncidentKind.ProviderSignInRequired,
            Severity = AlertSeverity.Critical,
            Message = "sign in",
            FailureReason = GrokSignInIncident.EpisodeKey(home),
            CreatedAt = now.AddMinutes(-5),
        });

        (await GrokSignInIncident.HasOpenEpisodeAsync(db, home, CancellationToken.None))
            .ShouldBeTrue("no later ready launch yet");

        var failedId = Guid.NewGuid();
        db.Sessions.Insert(Session(failedId, AgentKind.Grok, SessionStatus.Failed, now.AddMinutes(-1)));
        (await GrokSignInIncident.HasOpenEpisodeAsync(db, home, CancellationToken.None))
            .ShouldBeTrue("a Failed Grok corpse is not a ready launch");

        var claudeId = Guid.NewGuid();
        db.Sessions.Insert(Session(claudeId, AgentKind.ClaudeCode, SessionStatus.Running, now));
        (await GrokSignInIncident.HasOpenEpisodeAsync(db, home, CancellationToken.None))
            .ShouldBeTrue("a Claude session is a different provider");

        var readyId = Guid.NewGuid();
        db.Sessions.Insert(Session(readyId, AgentKind.Grok, SessionStatus.Running, now));
        (await GrokSignInIncident.HasOpenEpisodeAsync(db, home, CancellationToken.None))
            .ShouldBeFalse("a later registry-path Grok Running session closes the episode");
    }

    private static AgentSession Session(
        Guid id, AgentKind kind, SessionStatus status, DateTime created) => new()
    {
        Id = id,
        DefinitionName = kind == AgentKind.Grok ? "grok" : "claude",
        AgentKind = kind,
        Status = status,
        Cwd = Path.GetTempPath(),
        Cols = 120,
        Rows = 30,
        CreatedAt = created,
        StartedAt = created,
        LastSeenAt = created,
    };
}
