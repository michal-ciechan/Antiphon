using System.Text.Json.Nodes;
using Antiphon.Messaging;
using Antiphon.Messaging.Teams;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public sealed class ReviewGateAskIdentityTests
{
    [Test]
    public async Task A_gate_ask_records_identities_and_does_not_add_recipients(CancellationToken ct)
    {
        var settings = new ReviewSettings();
        settings.Viewers["team-member"] = new() { Teams = ["ops"] };
        var catalog = new ReviewViewerIdentityCatalog(NullLogger<ReviewViewerIdentityCatalog>.Instance);
        catalog.Set("first.last", "github", "flast-gh");
        catalog.Set("erin", "github", "erin-other");
        catalog.Set("member-alias", "github", "team-member");
        catalog.Set("team-alias", "github", "ops");
        var mapper = new ReviewIdentityMapper(new OptionsMonitor(settings), NullLogger<ReviewIdentityMapper>.Instance, catalog: catalog);
        var service = Service(settings, mapper);
        var gate = new AskGateCandidate(Guid.NewGuid(), Guid.NewGuid(), ReviewGateKind.ApprovalGate, null, [], "flast-gh",
            null, DateTime.UtcNow, null, "acme/widgets", 7, "Lease", "author-gh", null, ["erin"], []);

        var baseline = Service(settings).GateAsk(gate);
        var request = service.GateAsk(gate);
        const string heading = "\n\nGitHub logins and the identities that map to them (this does not add a recipient):";
        const string assigneeLine = "\nflast-gh: first.last (user), flast-gh (identity)";
        const string assigneeData = "flast-gh=first.last:user,flast-gh:identity";
        request.Recipients.ShouldBe([new AskRecipientDto("flast-gh", "assigned to the gate")]);
        request.Actions.ShouldBe(AskActions.ReviewGate(ReviewGateKind.ApprovalGate));
        request.DedupeKey.ShouldBe($"review-gate:{gate.GateId:D}");
        request.Data!["widenTo"].ShouldBe("erin");
        request.Data["loginIdentities"].ShouldBe(assigneeData);
        request.Body.ShouldBe(baseline.Body + heading + assigneeLine);
        baseline.Data!.ContainsKey("loginIdentities").ShouldBeFalse();
        baseline.Body.ShouldNotContain(heading);
        baseline.Recipients.ShouldBe(request.Recipients);
        baseline.Data["widenTo"].ShouldBe("erin");

        catalog.Set("owner-person", "github", "owner-gh");
        catalog.Set("other-person", "github", "other-gh");
        var withOwners = gate with { OwnerUsers = ["FLAST-GH", "owner-gh", "other-gh"], OwnerTeams = ["ops"] };
        var annotated = service.GateAsk(withOwners);
        annotated.Body.ShouldBe(baseline.Body + heading + assigneeLine
            + "\nowner-gh: owner-person (user), owner-gh (identity)\nother-gh: other-person (user), other-gh (identity)");
        annotated.Data!["loginIdentities"].ShouldBe(assigneeData
            + ";owner-gh=owner-person:user,owner-gh:identity;other-gh=other-person:user,other-gh:identity");
        annotated.Recipients.ShouldBe(request.Recipients);
        annotated.Data["widenTo"].ShouldBe("FLAST-GH,owner-gh,other-gh,team-member");
        var again = service.GateAsk(withOwners);
        again.DedupeKey.ShouldBe(request.DedupeKey);
        again.Body.ShouldBe(annotated.Body);
        again.Data!.OrderBy(kv => kv.Key).ShouldBe(annotated.Data.OrderBy(kv => kv.Key));

        var ownerOnly = service.GateAsk(gate with { AssigneeLogin = null, OwnerUsers = ["flast-gh"] });
        ownerOnly.Recipients.ShouldBe([new AskRecipientDto("flast-gh", "code owner")]);
        ownerOnly.Data!["loginIdentities"].ShouldBe(assigneeData);

        var resolverSettings = new ReviewSettings();
        resolverSettings.Identity.ResolverUrl = "https://directory.example.invalid/logins";
        var resolverOnly = new ReviewIdentityMapper(new OptionsMonitor(resolverSettings), NullLogger<ReviewIdentityMapper>.Instance);
        var withoutMatches = Service(resolverSettings, resolverOnly).GateAsk(gate);
        withoutMatches.Body.ShouldBe(baseline.Body);
        withoutMatches.Recipients.ShouldBe(baseline.Recipients);
        withoutMatches.Data!.ContainsKey("loginIdentities").ShouldBeFalse();

        const string markdownIdentity = "[literal](https://example.invalid) **bold** _it_";
        catalog.Set(markdownIdentity, "github", "markdown-gate");
        var teamsAsk = service.GateAsk(gate with { AssigneeLogin = "markdown-gate" });
        using var httpHandler = new RecordingHttpHandler([
            new(200, """{"access_token":"fixture-token"}"""),
            new(200, """{"id":"gate-card"}"""),
        ]);
        using var http = new HttpClient(httpHandler);
        await using var teams = new TeamsChannelAdapter(http, new TeamsSettings
        {
            TokenUrl = "https://teams.example.invalid/token",
            ServiceUrl = "https://teams.example.invalid/",
        }, NullLogger<TeamsChannelAdapter>.Instance);
        var sent = await teams.SendAsync(new ChannelReply
        {
            Channel = "teams", ConversationId = "gate-conversation", Text = teamsAsk.Body,
            Ask = new AskReference { Id = teamsAsk.SubjectId, Version = 1 },
        }, ct);
        sent.Ok.ShouldBeTrue(sent.Error);
        var activity = JsonNode.Parse(httpHandler.Requests.Single(r => r.Uri.AbsolutePath.EndsWith("/activities", StringComparison.Ordinal))
            .BodyJson.ShouldNotBeNull());
        var textBlock = activity!["attachments"]![0]!["content"]!["body"]![0]!;
        ((string?)textBlock["type"]).ShouldBe("TextBlock");
        var cardText = ((string?)textBlock["text"]).ShouldNotBeNull();
        cardText.ShouldNotContain("[literal](https://example.invalid)");
        cardText.ShouldNotContain("**bold**");
        cardText.ShouldNotContain("_it_");
        cardText.ShouldEndWith(@"markdown-gate: `\u005Bliteral\u005D\u0028https://example.invalid\u0029 \u002A\u002Abold\u002A\u002A \u005Fit\u005F` (user), markdown-gate (identity)");
    }

    private static AskService Service(ReviewSettings settings, ReviewIdentityMapper? mapper = null) =>
        new(null!, null!, Options.Create(new AskSettings()), Options.Create(settings), TimeProvider.System,
            NullLogger<AskService>.Instance, mapper);

    private sealed class OptionsMonitor(ReviewSettings settings) : IOptionsMonitor<ReviewSettings>
    {
        public ReviewSettings CurrentValue => settings;
        public ReviewSettings Get(string? name) => settings;
        public IDisposable? OnChange(Action<ReviewSettings, string?> listener) => null;
    }
}
