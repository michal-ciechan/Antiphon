using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #360: a gate ask goes to the gate team's synced members (with Review:Viewers as an extra source), not to whoever started the
/// review; a service account is never asked, as a code owner or a team member; the starter is asked only when no one else resolves.
/// </summary>
[Category("Unit")]
public sealed class ReviewGateAskRecipientTests
{
    private static readonly AskGateCandidate Gate = new(Guid.NewGuid(), Guid.NewGuid(), ReviewGateKind.ApprovalGate, null, [], null,
        "acme/payments", DateTime.UtcNow, "starter", "acme/widgets", 7, "Lease", "author", null, [], []);

    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> Synced = new Dictionary<string, IReadOnlySet<string>>
    {
        ["acme/payments"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ana", "ben", "author", "svc-deploy" },
    };

    [Test]
    public void A_team_gate_asks_the_synced_members_not_the_starter()
    {
        var ask = Service(Settings()).GateAsk(Gate, Synced);

        ask.Recipients.ShouldBe([new AskRecipientDto("ana", "on team acme/payments"), new AskRecipientDto("ben", "on team acme/payments")],
            "the author and the service account are not asked");
        ask.Data!["widenTo"].ShouldBe("ana,ben");
    }

    [Test]
    public void Review_viewers_still_add_members_and_a_member_is_asked_once()
    {
        var settings = Settings();
        settings.Viewers["cleo"] = new() { Teams = ["acme/payments"] };
        settings.Viewers["ana"] = new() { Teams = ["acme/payments"] };

        Service(settings).GateAsk(Gate, Synced).Recipients.Select(r => r.Login).ShouldBe(["cleo", "ana", "ben"]);
        Service(settings).GateAsk(Gate).Recipients.Select(r => r.Login).ShouldBe(["cleo", "ana"], "no synced memberships: Review:Viewers only");
    }

    [Test]
    public void A_service_account_code_owner_is_never_asked()
    {
        var gate = Gate with { TeamKey = null, OwnerUsers = ["svc-deploy", "dana", "renovate[bot]"] };

        Service(Settings()).GateAsk(gate, Synced).Recipients.ShouldBe([new AskRecipientDto("dana", "code owner")]);
        Service(Settings()).GateAsk(gate with { OwnerUsers = ["svc-deploy"] }, Synced).Recipients
            .ShouldBe([new AskRecipientDto("starter", "started the review")], "with only service accounts, no one else resolves");
    }

    [Test]
    public void An_assigned_gate_and_a_named_code_owner_are_unchanged()
    {
        Service(Settings()).GateAsk(Gate with { AssigneeLogin = "zoe" }, Synced).Recipients.ShouldBe([new AskRecipientDto("zoe", "assigned to the gate")]);
        Service(Settings()).GateAsk(Gate with { TeamKey = null, OwnerUsers = ["dana"] }, Synced).Recipients
            .ShouldBe([new AskRecipientDto("dana", "code owner")]);
        Service(Settings()).GateAsk(Gate with { TeamKey = null }, Synced).Recipients
            .ShouldBe([new AskRecipientDto("starter", "started the review")], "no owner and no team: the starter, as before");
    }

    private static ReviewSettings Settings()
    {
        var settings = new ReviewSettings();
        settings.RunsList.ServiceAccounts = ["svc-*", "*[bot]"];
        return settings;
    }

    private static AskService Service(ReviewSettings settings) =>
        new(null!, null!, Options.Create(new AskSettings()), Options.Create(settings), TimeProvider.System, NullLogger<AskService>.Instance);
}
