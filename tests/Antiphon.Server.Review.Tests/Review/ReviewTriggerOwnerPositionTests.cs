using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #271: owner rules that match only the primary (first-listed) code owner, and the layer-team selector.</summary>
[Category("Unit")]
public sealed class ReviewTriggerOwnerPositionTests
{
    private static readonly ReviewTriggerFacts Bob = new("bob", false, "main", [], "head");

    private static readonly Dictionary<string, ReviewTriggerFileOwners> Owners = new()
    {
        ["primary.cs"] = new(["@acme/payments", "@acme/platform"], [], "CODEOWNERS", "@acme/payments"),
        ["secondary.cs"] = new(["@acme/platform", "@acme/payments"], [], "CODEOWNERS", "@acme/platform"),
        ["fallback.cs"] = new(["@acme/payments"], [], "Review:Owners fallback"),
        ["alice-second.cs"] = new([], ["bob", "alice"], "CODEOWNERS", "bob"),
        ["alice-first.cs"] = new([], ["alice", "bob"], "CODEOWNERS", "alice"),
    };

    [Test]
    public void C271_owner_rules_with_position_first_apply_only_where_the_owner_is_listed_first()
    {
        var off = Rule(ReviewTriggerScope.Org, "acme", new() { Start = ReviewStartMode.Off });
        var first = Rule(ReviewTriggerScope.Team, "acme/payments",
            new() { AppliesTo = ["owners"], OwnerPosition = ReviewOwnerPositions.First, Start = ReviewStartMode.Auto });
        var any = first with { Settings = first.Settings with { OwnerPosition = null } };

        var primary = Decide("primary.cs", off, first);
        primary.Result.ShouldBe(ReviewTriggerResult.StartRun);
        var match = primary.Files!.ShouldHaveSingleItem().OwnerRules.ShouldNotBeNull().ShouldHaveSingleItem();
        match.Rule.Key.ShouldBe("acme/payments");
        match.Position.ShouldBe(ReviewOwnerPositions.First);

        var secondary = Decide("secondary.cs", off, first);
        secondary.Result.ShouldBe(ReviewTriggerResult.Ignore);
        secondary.Files!.ShouldHaveSingleItem().OwnerRules.ShouldBeNull();
        Decide("fallback.cs", off, first).Result.ShouldBe(ReviewTriggerResult.Ignore);

        var anyPosition = Decide("secondary.cs", off, any);
        anyPosition.Result.ShouldBe(ReviewTriggerResult.StartRun);
        anyPosition.Files!.Single().OwnerRules!.Single().Position.ShouldBe(ReviewOwnerPositions.Any);
        Decide("fallback.cs", off, any).Result.ShouldBe(ReviewTriggerResult.StartRun);

        var alice = Rule(ReviewTriggerScope.User, "alice",
            new() { AppliesTo = ["owners"], OwnerPosition = ReviewOwnerPositions.First, Start = ReviewStartMode.Auto });
        Decide("alice-second.cs", off, alice).Result.ShouldBe(ReviewTriggerResult.Ignore);
        Decide("alice-first.cs", off, alice).Result.ShouldBe(ReviewTriggerResult.StartRun);
    }

    [Test]
    public void C271_path_rules_with_position_first_match_the_primary_owner_and_explain_names_the_position()
    {
        var off = Rule(ReviewTriggerScope.Org, "acme", new() { Start = ReviewStartMode.Off });
        var repo = Rule(ReviewTriggerScope.Repo, "widgets", new()
        {
            Paths = [new() { Owners = ["@acme/payments"], OwnerPosition = ReviewOwnerPositions.First, Start = ReviewStartMode.Auto }],
        });

        var primary = Decide("primary.cs", off, repo);
        primary.Result.ShouldBe(ReviewTriggerResult.StartRun);
        var row = primary.Files!.ShouldHaveSingleItem();
        row.MatchedPathRuleIndex.ShouldBe(0);
        row.OwnerPosition.ShouldBe(ReviewOwnerPositions.First);

        var secondary = Decide("secondary.cs", off, repo);
        secondary.Result.ShouldBe(ReviewTriggerResult.Ignore);
        secondary.Files!.Single().MatchedPathRuleIndex.ShouldBeNull();

        var anyRepo = repo with { Settings = repo.Settings with { Paths = [repo.Settings.Paths![0] with { OwnerPosition = null }] } };
        var any = Decide("secondary.cs", off, anyRepo);
        any.Result.ShouldBe(ReviewTriggerResult.StartRun);
        any.Files!.Single().OwnerPosition.ShouldBe(ReviewOwnerPositions.Any);

        Should.Throw<FormatException>(() => ReviewTriggerPaths.Compile(
            [new() { Match = ["docs/"], OwnerPosition = ReviewOwnerPositions.First }])).Message.ShouldContain("ownerPosition");
        Should.Throw<FormatException>(() => ReviewTriggerPaths.Compile(
            [new() { Owners = ["@acme/payments"], OwnerPosition = "second" }])).Message.ShouldContain("ownerPosition");
    }

    [Test]
    public void C271_primary_owner_repo_file_and_layer_team_selector()
    {
        ReviewTriggerSnapshot.PrimaryOwner(["@acme/payments", "alice"]).ShouldBe("@acme/payments");
        ReviewTriggerSnapshot.PrimaryOwner(["@alice", "@acme/payments"]).ShouldBe("alice");
        ReviewTriggerSnapshot.PrimaryOwner(["dev@example.com", "@acme/payments"]).ShouldBeNull();
        ReviewTriggerSnapshot.PrimaryOwner([]).ShouldBeNull();

        var file = ReviewTriggerRepoFile.Parse("one",
            "triggers: { paths: [{ owners: ['@acme/payments'], ownerPosition: first, start: auto }] }", DateTimeOffset.UnixEpoch, null);
        file.Error.ShouldBeNull();
        file.Triggers!.Paths!.ShouldHaveSingleItem().OwnerPosition.ShouldBe(ReviewOwnerPositions.First);
        ReviewTriggerRepoFile.Parse("two", "triggers: { paths: [{ owners: ['@acme/payments'], ownerPosition: second }] }",
            DateTimeOffset.UnixEpoch, file).Error.ShouldNotBeNull().ShouldContain("ownerPosition");

        var repo = new ReviewTriggerRepository(ReviewHost.GitHub, "id", "acme/widget", "acme", false,
            Metadata: new(["service"], null));
        var layer = new ReviewRepositorySelector(LayerTeam: "acme/payments");
        layer.Matches(repo, "acme/payments").ShouldBeTrue();
        new ReviewRepositorySelector(LayerTeam: "@Acme/Payments").Matches(repo, "acme/payments").ShouldBeTrue();
        layer.Matches(repo, "acme/platform").ShouldBeFalse();
        layer.Matches(repo, null).ShouldBeFalse();
        layer.Describe().ShouldBe("layer team acme/payments");
        var both = new ReviewRepositorySelector(Topic: "service", LayerTeam: "acme/payments");
        both.Matches(repo, "acme/payments").ShouldBeTrue();
        both.Matches(repo with { Metadata = new(["library"], null) }, "acme/payments").ShouldBeFalse();
        both.Describe().ShouldBe("layer team acme/payments and topic service");
    }

    private static ReviewTriggerOutcome Decide(string file, params ReviewTriggerRule[] rules) =>
        ReviewTriggerResolver.Decide(true, ReviewTrackedState.None, Bob with
        {
            ChangedPaths = [file],
            FileOwners = new Dictionary<string, ReviewTriggerFileOwners> { [file] = Owners[file] },
        }, ReviewTriggerEvent.Opened, rules);

    private static ReviewTriggerRule Rule(ReviewTriggerScope scope, string key, ReviewTriggerRuleSettings settings) =>
        new(Guid.NewGuid(), new(scope, key, "database", 2), settings);
}
