using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #351: a PR comment that addresses the bot by name is a review request.</summary>
[Category("Unit")]
public sealed class ReviewMentionTests
{
    private static readonly IReadOnlyList<string> Handles = ReviewMentions.Handles(["review-bot"]);

    private static string Comment(string body, string author = "lee", string association = "MEMBER") =>
        $$$"""
        {"eventType":"issue_comment","payload":{"action":"created","issue":{"number":42,"pull_request":{"html_url":"x"}},
         "comment":{"id":9001,"body":{{{System.Text.Json.JsonSerializer.Serialize(body)}}},"author_association":"{{{association}}}","user":{"login":"{{{author}}}"}},
         "repository":{"id":1001,"full_name":"example-org/example-repo"}},"isRedacted":false}
        """;

    private static ReviewTriggerAction Map(string value, IReadOnlyCollection<string>? mentions = null)
    {
        var (evt, error) = ReviewWebhookEvents.Decode(null, new Dictionary<string, string>(), value,
            new ReviewKafkaEnvelopeSettings { Kind = "Wrapped", EventType = "field:eventType", Payload = "field:payload", Redacted = "field:isRedacted" });
        evt.ShouldNotBeNull(error);
        return ReviewWebhookEvents.Map(evt, "/antiphon", mentions ?? Handles);
    }

    [Test]
    public void A_mention_maps_to_a_command_and_plain_comments_and_prefix_commands_map_as_before()
    {
        var mention = Map(Comment("@review-bot can you approve this pr"));
        (mention.Kind, mention.Reason, mention.PrNumber).ShouldBe((ReviewTriggerKind.Command, "PR mention", (int?)42));
        Map(Comment("@Review-Bot, please look")).Kind.ShouldBe(ReviewTriggerKind.Command);
        Map(Comment("/antiphon review focus")).Reason.ShouldBe("PR comment command");
        Map(Comment("Looks good")).Reason.ShouldBe("PR comment");
        // Mentions off (no handles): a plain comment.
        Map(Comment("@review-bot can you approve this pr"), []).Reason.ShouldBe("PR comment");
    }

    [Test]
    [Arguments("@review-bot-staging please review")]
    [Arguments("ping foo@review-bot.example")]
    [Arguments("> @review-bot can you approve this pr\n\nI agree")]
    [Arguments("Run `@review-bot review` to ask")]
    [Arguments("```\n@review-bot review\n```")]
    [Arguments("~~~\n@review-bot review\n~~~\nno mention here")]
    public void Prefix_collisions_quotes_and_code_are_not_mentions(string body) =>
        Map(Comment(body)).Reason.ShouldBe("PR comment");

    [Test]
    public void The_bot_and_other_bots_never_trigger_themselves()
    {
        Map(Comment("Thanks @review-bot", author: "review-bot")).Reason.ShouldBe("PR comment");
        Map(Comment("cc @review-bot", author: "dependabot[bot]")).Reason.ShouldBe("PR comment");
    }

    [Test]
    public void The_steer_is_the_comment_without_the_mention()
    {
        ReviewMentions.Steer("@review-bot can you approve this pr", Handles).ShouldBe("can you approve this pr");
        ReviewMentions.Steer("@review-bot: focus on errors", Handles).ShouldBe("focus on errors");
        ReviewMentions.Steer("Hey @review-bot", Handles).ShouldBe("Hey");
        ReviewMentions.Steer("@review-bot", Handles).ShouldBe("");
        ReviewMentions.Steer("no mention", Handles).ShouldBeNull();

        var command = ReviewCommand.Parse("@review-bot focus on errors", "/antiphon", Handles, "lee");
        command.ShouldNotBeNull();
        (command.Verb, command.Steer, command.IsMention, command.IsAddressedRequest).ShouldBe((ReviewCommand.Review, "focus on errors", true, true));
        ReviewCommand.Parse("@review-bot", "/antiphon", Handles, "lee")!.Steer.ShouldBeNull();
        ReviewCommand.Parse("/antiphon recheck @review-bot", "/antiphon", Handles, "lee")!.IsMention.ShouldBeFalse();
    }

    [Test]
    public void An_app_login_is_addressed_by_its_slug_and_handles_are_normalised()
    {
        ReviewMentions.Handles(["Antiphon-App[bot]", "@alias", " ", null, "alias"]).ShouldBe(["antiphon-app[bot]", "antiphon-app", "alias"]);
        var app = ReviewMentions.Handles(["antiphon-app[bot]"]);
        ReviewMentions.Steer("@antiphon-app review this", app).ShouldBe("review this");
        ReviewMentions.Steer("@antiphon-app[bot] review this", app).ShouldBe("review this");
        ReviewMentions.StartsReview(null).ShouldBeTrue();
        ReviewMentions.StartsReview("Review").ShouldBeTrue();
        ReviewMentions.StartsReview("off").ShouldBeFalse();
        ReviewMentions.StartsReview("reply").ShouldBeFalse();
    }
}
