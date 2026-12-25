using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Notifications;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TeamHome;

/// <summary>GitHub #235: the team home's pure rules (no database, no host).</summary>
[Category("Unit")]
public sealed class TeamHomeUnitTests
{
    [Test]
    public void Effective_team_keys_follow_overrides_and_spell_synced_teams_both_ways()
    {
        Team Synced(string key, bool active = true) => new() { Key = key, Organization = "lumen", Source = Team.SourceGitHub, Active = active };
        TeamMembership Row(string team, bool synced, string? @override = null) => new() { TeamKey = team, Login = "alice", Synced = synced, Override = @override };
        var teams = new[] { Synced("payments-core"), Synced("platform-sre"), Synced("retired", active: false), new Team { Key = "manual-crew" } };
        var keys = PersonDirectory.EffectiveTeamKeys(teams, [
            Row("payments-core", synced: true),
            Row("platform-sre", synced: true, TeamMembership.OverrideExclude),
            Row("retired", synced: true),
            Row("manual-crew", synced: false, TeamMembership.OverrideInclude),
        ]);
        keys.ShouldBe(["payments-core", "lumen/payments-core", "manual-crew"], ignoreOrder: true);
    }

    [Test]
    public void A_person_id_is_stable_per_login_and_case_insensitive()
    {
        PersonDirectory.IdFor("Alice").ShouldBe(PersonDirectory.IdFor(" alice "));
        PersonDirectory.IdFor("alice").ShouldNotBe(PersonDirectory.IdFor("bob"));
        PersonDirectory.IsAdmin("ADMIN").ShouldBeTrue();
    }

    [Test]
    public void Review_engine_gates_are_code_and_disputes_are_decisions()
    {
        static ReviewGateDto Gate(ReviewGateKind kind, params string[] reasons) => new(Guid.NewGuid(), Guid.NewGuid(), kind,
            ReviewQueueItemStatus.Unassigned, null, null, null, DateTime.UtcNow, null, null, null, null, reasons, [], false, null, []);
        // GitHub #237: a gate's wording no longer makes it architecture or UI; those come from flows.
        NeedsMeService.GateKind(Gate(ReviewGateKind.ApprovalGate, "Repo rule: architecture review required")).ShouldBe(NeedsMeKind.Code);
        NeedsMeService.GateKind(Gate(ReviewGateKind.ReviewGate, "UI review: screenshots changed")).ShouldBe(NeedsMeKind.Code);
        NeedsMeService.GateKind(Gate(ReviewGateKind.LearnProposal)).ShouldBe(NeedsMeKind.Decision);
        NeedsMeService.GateKind(Gate(ReviewGateKind.ApprovalGate, "Destructive migration")).ShouldBe(NeedsMeKind.Code);
        NeedsMeService.GateKind(Gate(ReviewGateKind.DisputedFindings)).ShouldBe(NeedsMeKind.Decision);
    }

    [Test]
    public void Audience_lists_mine_team_unowned_and_everyone_by_lens()
    {
        var mates = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "bob" };
        NeedsMeService.AudienceOf("Alice", "alice", mates, NeedsMeService.LensMe, false).ShouldBe("me");
        NeedsMeService.AudienceOf(null, "alice", mates, NeedsMeService.LensMe, false).ShouldBeNull();
        NeedsMeService.AudienceOf(null, "alice", mates, NeedsMeService.LensMe, true).ShouldBe("unowned");
        NeedsMeService.AudienceOf("bob", "alice", mates, NeedsMeService.LensMe, true).ShouldBeNull();
        NeedsMeService.AudienceOf("bob", "alice", mates, NeedsMeService.LensTeam, false).ShouldBe("team");
        NeedsMeService.AudienceOf("carol", "alice", mates, NeedsMeService.LensTeam, false).ShouldBeNull();
        NeedsMeService.AudienceOf("carol", "alice", mates, NeedsMeService.LensEveryone, false).ShouldBe("everyone");
        NeedsMeService.NormalizeLens("My-Team").ShouldBe(NeedsMeService.LensTeam);
        Should.Throw<Antiphon.Server.Application.Exceptions.ValidationException>(() => NeedsMeService.NormalizeLens("nobody"));
    }

    [Test]
    public void Vapid_authorization_is_an_es256_jwt_for_the_push_origin_signed_by_the_stored_key()
    {
        var dir = Directory.CreateTempSubdirectory("antiphon-vapid-");
        try
        {
            var settings = Options.Create(new TeamHomeSettings
            {
                Push = new WebPushSettings { KeyPath = Path.Combine(dir.FullName, "vapid.json"), Subject = "mailto:ops@example.test" },
            });
            var protection = new EphemeralDataProtectionProvider();
            var keys = new WebPushKeys(settings, protection, NullLogger<WebPushKeys>.Instance);
            var now = DateTimeOffset.Parse("2026-12-12T10:00:00Z");
            var header = keys.Authorization("https://fcm.googleapis.com/fcm/send/abc", now);

            header.ShouldStartWith("vapid t=");
            var parts = header["vapid t=".Length..].Split(", k=");
            parts[1].ShouldBe(keys.PublicKey);
            var jwt = parts[0].Split('.');
            var claims = JsonDocument.Parse(WebPushKeys.FromBase64Url(jwt[1])).RootElement;
            claims.GetProperty("aud").GetString().ShouldBe("https://fcm.googleapis.com");
            claims.GetProperty("sub").GetString().ShouldBe("mailto:ops@example.test");
            claims.GetProperty("exp").GetInt64().ShouldBe(now.AddHours(12).ToUnixTimeSeconds());

            var point = WebPushKeys.FromBase64Url(keys.PublicKey);
            using var verifier = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = point[1..33], Y = point[33..65] },
            });
            verifier.VerifyData(Encoding.ASCII.GetBytes($"{jwt[0]}.{jwt[1]}"), WebPushKeys.FromBase64Url(jwt[2]), HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation).ShouldBeTrue();

            // A second instance reads the same pair back (the private key is stored protected, not in plain text).
            File.ReadAllText(Path.Combine(dir.FullName, "vapid.json")).ShouldNotContain("\"d\"");
            new WebPushKeys(settings, protection, NullLogger<WebPushKeys>.Instance).PublicKey.ShouldBe(keys.PublicKey);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Test]
    public void An_organization_member_event_is_a_membership_change_and_other_actions_are_ignored()
    {
        static ReviewWebhookEvent Org(string action) => new("organization", action, JsonDocument.Parse(
            """{"organization":{"login":"lumen"},"membership":{"user":{"login":"bob"}}}""").RootElement, "d-1", false);
        var removed = ReviewWebhookEvents.Map(Org("member_removed"), "/antiphon");
        removed.Kind.ShouldBe(ReviewTriggerKind.TeamMembershipChanged);
        ReviewWebhookEvents.Map(Org("member_invited"), "/antiphon").Kind.ShouldBe(ReviewTriggerKind.Ignore);
    }
}
