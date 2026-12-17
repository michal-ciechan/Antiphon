using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Learn;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #335: people's reactions on Antiphon's finding comments, read as feedback (meanings, merging reads, learn signals, counts).</summary>
[Category("Unit")]
public class ReviewReactionsTests
{
    private static readonly DateTime T0 = new(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);

    [Test]
    public void The_default_meanings_count_useful_and_noise_and_ignore_eyes_and_laugh_and_bad_settings_are_problems()
    {
        var settings = new ReviewReactionSettings();
        foreach (var content in new[] { "+1", "heart", "rocket", "hooray" })
            ReviewReactions.Meaning(content, settings).ShouldBe(ReviewReactions.Positive, content);
        foreach (var content in new[] { "-1", "confused" })
            ReviewReactions.Meaning(content, settings).ShouldBe(ReviewReactions.Negative, content);
        foreach (var content in new[] { "eyes", "laugh" })
            ReviewReactions.Meaning(content, settings).ShouldBe(ReviewReactions.Ignored, content);
        ReviewReactions.Problems("Review:Policy:Reactions", settings).ShouldBeEmpty();

        var custom = new ReviewReactionSettings { Positive = ["+1"], Negative = ["laugh"] };
        ReviewReactions.Meaning("heart", custom).ShouldBe(ReviewReactions.Ignored, "a configured list replaces the default");
        ReviewReactions.Meaning("laugh", custom).ShouldBe(ReviewReactions.Negative);

        var bad = new ReviewReactionSettings { Positive = ["+1", "thumbsup"], Negative = ["+1"], AuthorWeight = 1.5, MaxReadsPerSync = -1 };
        ReviewReactions.Problems("Review:Policy:Reactions", bad).ShouldBe([
            "Review:Policy:Reactions:Positive: 'thumbsup' is not a GitHub reaction (+1, -1, laugh, hooray, confused, heart, rocket, eyes).",
            "Review:Policy:Reactions: '+1' is in both Positive and Negative.",
            "Review:Policy:Reactions:AuthorWeight 1.5 is not between 0 and 1.",
            "Review:Policy:Reactions:MaxReadsPerSync -1 is outside 0 to 200.",
        ]);
    }

    [Test]
    public void A_read_adds_new_reactions_marks_gone_ones_removed_brings_back_returning_ones_and_skips_the_bots_own()
    {
        var settings = new ReviewReactionSettings();
        ReviewReactions.Due(null, null).ShouldBeFalse("a comment whose count was not read is not read");
        ReviewReactions.Due(null, 0).ShouldBeFalse("no reactions, nothing to read");
        ReviewReactions.Due(null, 2).ShouldBeTrue();

        var (first, added, removed) = ReviewReactions.ApplyAll(null,
        [
            new CodeHostReaction("dana", "+1", T0), new CodeHostReaction("sam", "-1", T0.AddMinutes(1)),
            new CodeHostReaction("antiphon-bot[bot]", "eyes", T0), new CodeHostReaction("kim", "eyes", T0),
        ], "antiphon-bot", settings, T0.AddMinutes(5));
        first.Total.ShouldBe(4, "the total is the comment's count, the bot's own included, so the next sync compares like with like");
        first.Items.Select(i => (i.Login, i.Content, i.Meaning)).ShouldBe([
            ("dana", "+1", ReviewReactions.Positive), ("sam", "-1", ReviewReactions.Negative), ("kim", "eyes", ReviewReactions.Ignored),
        ]);
        (first.Positive, first.Negative).ShouldBe((1, 1));
        added.Count.ShouldBe(3);
        removed.ShouldBeEmpty();
        var json = ReviewReactions.Write(first);
        ReviewReactions.Due(json, 4).ShouldBeFalse("the same count is not read again");
        ReviewReactions.Due(json, 3).ShouldBeTrue();

        var (second, added2, removed2) = ReviewReactions.ApplyAll(json,
            [new CodeHostReaction("dana", "+1", T0), new CodeHostReaction("kim", "eyes", T0)], "antiphon-bot", settings, T0.AddMinutes(9));
        added2.ShouldBeEmpty();
        removed2.Select(r => r.Login).ShouldBe(["sam"]);
        second.Items.Single(i => i.Login == "sam").RemovedAt.ShouldBe(T0.AddMinutes(9));
        (second.Positive, second.Negative).ShouldBe((1, 0), "a removed reaction is not counted");

        var (third, added3, _) = ReviewReactions.ApplyAll(ReviewReactions.Write(second),
            [new CodeHostReaction("dana", "+1", T0), new CodeHostReaction("SAM", "-1", T0.AddMinutes(1))], "antiphon-bot", settings, T0.AddMinutes(12));
        added3.Select(r => r.Login).ShouldBe(["sam"], "a reaction back again writes its signal again, over the withdrawal");
        var back = third.Items.Single(i => i.Login == "sam");
        (back.RemovedAt, back.ReactedAt).ShouldBe(((DateTime?)null, T0.AddMinutes(1)), "it is the same reaction, kept once");
        ReviewFindingReactionsDto.From(third).Items.Select(i => i.Login).ShouldBe(["dana", "sam"], "kim's eyes went, and removed ones are not listed");
    }

    [Test]
    public void Counted_reactions_write_weighted_learn_signals_a_withdrawn_one_replaces_its_signal_and_author_reactions_weigh_less()
    {
        var settings = new ReviewReactionSettings();
        var run = new ReviewRun { Id = Guid.NewGuid(), Subject = new ReviewSubject { Repo = "acme/widgets", PrNumber = 42, AuthorLogin = "dana" } };
        var finding = new ReviewFinding { Id = Guid.NewGuid(), RunId = run.Id, Key = "F1", CheckId = "SEED-0004", ExternalCommentId = "c1" };
        var (reactions, added, removed) = ReviewReactions.ApplyAll(null,
        [
            new CodeHostReaction("dana", "-1", T0), new CodeHostReaction("lee", "heart", T0), new CodeHostReaction("kim", "laugh", T0),
        ], "antiphon-bot", settings, T0);
        var signals = ReviewReactions.Signals(run, finding, reactions, added, removed, login => login == "dana", settings, T0);
        signals.Select(s => (s.ActorLogin, s.Outcome, s.Confidence, s.Kind, s.SourceCommentId)).ShouldBe([
            ("dana", ReviewReplyIntent.FalsePositive, (double?)0.5, "reaction", "c1"),
            ("lee", ReviewReplyIntent.Accepted, (double?)1, "reaction", "c1"),
        ], "the ignored laugh writes none; the author's negative weighs Reactions:AuthorWeight");

        // Two negatives by the author weigh 1 together: under the default two dismissals, no proposal.
        var other = new ReviewFinding { Id = Guid.NewGuid(), RunId = run.Id, Key = "F2", CheckId = "SEED-0004", ExternalCommentId = "c2" };
        var authorAgain = ReviewReactions.Signal(run, other, new ReviewFindingReaction("dana", "confused", ReviewReactions.Negative, T0, T0), true, settings, T0)!;
        var effective = ReviewLearnProposals.Effective([.. signals, authorAgain]);
        effective.Select(s => s.ActorLogin).ShouldBe(["dana", "dana"], "only dismissals count toward a change");
        ReviewLearnProposals.Group(effective, minDismissals: 2).ShouldBeEmpty();
        var reviewer = ReviewReactions.Signal(run, other, new ReviewFindingReaction("sam", "-1", ReviewReactions.Negative, T0, T0), false, settings, T0)!;
        ReviewLearnProposals.Group(ReviewLearnProposals.Effective([.. signals, authorAgain, reviewer]), minDismissals: 2).ShouldHaveSingleItem()
            .CheckId.ShouldBe("SEED-0004", "0.5 + 0.5 + 1 reaches two");

        // The author takes the 👎 back: the withdrawal is their latest reaction signal on F1, so it no longer counts.
        var (after, added2, removed2) = ReviewReactions.ApplyAll(ReviewReactions.Write(reactions),
            [new CodeHostReaction("lee", "heart", T0), new CodeHostReaction("kim", "laugh", T0)], "antiphon-bot", settings, T0.AddMinutes(3));
        var withdrawn = ReviewReactions.Signals(run, finding, after, added2, removed2, login => login == "dana", settings, T0.AddMinutes(3));
        withdrawn.Select(s => (s.ActorLogin, s.Outcome)).ShouldBe([("dana", ReviewReplyIntent.Other)]);
        ReviewLearnProposals.Effective([.. signals, .. withdrawn]).ShouldBeEmpty();
    }

    [Test]
    public void Counts_and_precision_add_up_over_findings()
    {
        var settings = new ReviewReactionSettings();
        string Json(params (string Login, string Content)[] reactions) => ReviewReactions.Write(ReviewReactions.Apply(null,
            reactions.Select(r => new CodeHostReaction(r.Login, r.Content, T0)).ToList(), null, settings, T0).Reactions);

        ReviewReactions.Count([Json(("a", "+1"), ("b", "-1")), null, Json(("c", "-1"), ("d", "confused"), ("e", "eyes")), "not json"])
            .ShouldBe((1, 3));
        ReviewReactions.Precision(1, 3).ShouldBe(0.25);
        ReviewReactions.Precision(0, 0).ShouldBeNull();
        ReviewReactions.Read("not json").ShouldBeNull();
    }
}
