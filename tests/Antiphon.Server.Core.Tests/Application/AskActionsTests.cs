using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// GitHub #183: the actions catalogue per ask kind and the one command parser every channel shares: a gate offers accept, reject
/// with a reason, explain, defer and help (a merge gate's accept confirms and is UI-only); card questions offer one action per
/// option (<c>/a</c> for a single question, <c>/answer q2 B</c> for several, a text answer where there are no options); free text
/// is a prompt; <c>/defer</c> takes a time; a reason is required where the action needs one; unknown commands say what is offered.
/// </summary>
[Category("Unit")]
public sealed class AskActionsTests
{
    [Test]
    public void A_gate_offers_accept_reject_explain_defer_and_help_and_a_merge_gate_accept_is_confirmed_and_ui_only()
    {
        var approval = AskActions.ReviewGate(ReviewGateKind.ApprovalGate);
        approval.Select(a => a.Command).ShouldBe(["/accept", "/reject <reason>", "/explain", "/defer <time>", "/help"]);
        approval[0].UiOnly.ShouldBeFalse();
        approval.Where(a => a.Answers).Select(a => a.Id).ShouldBe(["accept", "reject"]);

        var merge = AskActions.ReviewGate(ReviewGateKind.MergeGate)[0];
        (merge.Confirm, merge.UiOnly, merge.Label).ShouldBe((true, true, "Accept and merge"));
    }

    [Test]
    public void A_finding_offers_fixed_wontfix_and_dispute_with_a_reason_explain_and_help()
    {
        var actions = AskActions.ReviewFinding();
        actions.Select(a => a.Command).ShouldBe(["/fixed", "/wontfix <reason>", "/dispute <reason>", "/fix [note]", "/explain", "/help"]);
        actions.Where(a => a.Answers).Select(a => a.Id).ShouldBe(["fixed", "wontfix", "dispute", "fix"]);
        AskActions.Parse("/fixed", null, null, actions).ShouldBeOfType<AskCommand.Act>().Action.Id.ShouldBe("fixed");
        var wontfix = AskActions.Parse("/wontfix the lock is gone next release", null, null, actions).ShouldBeOfType<AskCommand.Act>();
        (wontfix.Action.Id, wontfix.Reason).ShouldBe(("wontfix", "the lock is gone next release"));
        AskActions.Parse("/dispute", null, null, actions).ShouldBeOfType<AskCommand.Unknown>().Message.ShouldContain("needs a reason");
        AskActions.Parse("/explain", null, null, actions).ShouldBeOfType<AskCommand.Explain>();
        AskActions.Parse("/defer 1h", null, null, actions).ShouldBeOfType<AskCommand.Defer>("defer is parsed for every kind");

        var settings = new AskFindingSettings { Repos = { ["acme/quiet"] = new AskFindingRepoSettings { Enabled = false },
            ["acme/strict"] = new AskFindingRepoSettings { MinSeverity = ReviewSeverity.Minor } } };
        (settings.EnabledFor("acme/widgets"), settings.EnabledFor("ACME/quiet")).ShouldBe((true, false));
        // The grill's Q5: every posted finding including Minor by default.
        (settings.MinSeverityFor("acme/widgets"), settings.MinSeverityFor("acme/strict")).ShouldBe((ReviewSeverity.Minor, ReviewSeverity.Minor));
        settings.LowestMinSeverity().ShouldBe(ReviewSeverity.Minor);
        settings.MaxPerPullRequestRound.ShouldBe(3, "the same per-round cap by default");
    }

    [Test]
    public void The_grill_defaults_send_card_questions_to_chat_and_escalate_gates_at_4h_and_24h_and_the_rest_remind_once_then_expire()
    {
        var settings = new AskSettings();
        settings.Chat.Kinds.ShouldContain(AskKinds.CardQuestion, "Q1: card questions go to chat");
        (settings.Digest.IsImmediate(AskKinds.CardQuestion), settings.Digest.IsImmediate(AskKinds.ReviewFinding)).ShouldBe((false, false), "Q4: digested");

        // Q7: gates and agent questions remind after 4h, widen after 24h, and never expire or act on their own.
        foreach (var urgent in new[] { AskKinds.ReviewGate, AskKinds.AgentQuestion })
        {
            var k = settings.For(urgent);
            (k.RemindAfterMinutes, k.WidenAfterMinutes, k.ExpiresAfterMinutes, k.Escalation).ShouldBe((240, 1440, 0, "expire"));
        }

        // Card questions and findings remind once, then expire.
        var card = settings.For(AskKinds.CardQuestion);
        (card.RemindAfterMinutes, card.WidenAfterMinutes, card.ExpiresAfterMinutes).ShouldBe((1440, 0, 3 * 1440));
        var finding = settings.For(AskKinds.ReviewFinding);
        (finding.RemindAfterMinutes, finding.WidenAfterMinutes, finding.ExpiresAfterMinutes).ShouldBe((1440, 0, 2 * 1440));

        // A kind configured in part keeps the kind's defaults for the rest.
        settings.Kinds[AskKinds.ReviewGate] = new AskKindSettings { WidenAfterMinutes = 120, WidenTo = ["ops"] };
        var gate = settings.For("REVIEW-GATE");
        (gate.RemindAfterMinutes, gate.WidenAfterMinutes, gate.ExpiresAfterMinutes).ShouldBe((240, 120, 0));
        gate.WidenTo.ShouldBe(["ops"]);
    }

    [Test]
    public void The_self_check_names_each_missing_or_inconsistent_chat_setting_and_is_empty_when_complete()
    {
        var bare = new AskSettings();
        var problems = bare.SelfCheck(publicBaseUrl: null, messagingEnabled: false);
        problems.ShouldContain(p => p.StartsWith("Asks:Chat:Gateways is empty"));
        problems.ShouldContain(p => p.Contains("messaging bus is off"));
        problems.ShouldContain(p => p.StartsWith("Review:PublicBaseUrl is empty"));

        var complete = new AskSettings();
        complete.Chat.Gateways["gw-slack"] = new AskChatGatewaySettings { Secret = "a-long-test-only-secret" };
        complete.SelfCheck("https://antiphon.example", messagingEnabled: true).ShouldBeEmpty();

        complete.Chat.Gateways["gw-open"] = new AskChatGatewaySettings();
        complete.Chat.Kinds.Add("spend-approval");
        complete.Kinds[AskKinds.CardQuestion] = new AskKindSettings { RemindAfterMinutes = 5000, Escalation = "sometimes" };
        var inconsistent = complete.SelfCheck("https://antiphon.example", messagingEnabled: true);
        inconsistent.ShouldContain(p => p.StartsWith("Asks:Chat:Gateways:gw-open:Secret is empty"));
        inconsistent.ShouldContain(p => p.Contains("unknown kind 'spend-approval'"));
        inconsistent.ShouldContain(p => p.StartsWith("Asks:Kinds:card-question: RemindAfterMinutes (5000) is not before ExpiresAfterMinutes (4320)"));
        inconsistent.ShouldContain(p => p.StartsWith("Asks:Kinds:card-question:Escalation 'sometimes'"));
    }

    [Test]
    public void Quiet_hours_span_midnight_in_the_persons_time_zone_and_a_digest_interval_holds_until_it_passes()
    {
        AskQuietHours.TryParse("22:00-07:00", out var start, out var end).ShouldBeTrue();
        (start, end).ShouldBe((22 * 60, 7 * 60));
        AskQuietHours.TryParse("late", out _, out _).ShouldBeFalse();
        AskQuietHours.TryParse("09:00-09:00", out _, out _).ShouldBeFalse("an empty window");
        AskQuietHours.TryFindZone("Not/AZone", out _).ShouldBeFalse();

        var night = new Antiphon.Server.Domain.Entities.AskPreference { Login = "fiona", QuietHours = "22:00-07:00", TimeZone = "UTC" };
        AskQuietHours.IsQuiet(night, new DateTime(2026, 12, 8, 23, 30, 0, DateTimeKind.Utc)).ShouldBeTrue();
        AskQuietHours.IsQuiet(night, new DateTime(2026, 12, 9, 6, 59, 0, DateTimeKind.Utc)).ShouldBeTrue();
        AskQuietHours.IsQuiet(night, new DateTime(2026, 12, 9, 7, 0, 0, DateTimeKind.Utc)).ShouldBeFalse();
        // 22:00 in New York is 03:00 UTC (December): quiet there, not by UTC.
        var newYork = new Antiphon.Server.Domain.Entities.AskPreference { Login = "kim", QuietHours = "22:00-23:00", TimeZone = "America/New_York" };
        AskQuietHours.IsQuiet(newYork, new DateTime(2026, 12, 9, 3, 30, 0, DateTimeKind.Utc)).ShouldBeTrue();
        AskQuietHours.IsQuiet(newYork, new DateTime(2026, 12, 8, 22, 30, 0, DateTimeKind.Utc)).ShouldBeFalse();

        var hourly = new Antiphon.Server.Domain.Entities.AskPreference { Login = "lee", DigestMinutes = 60, LastDigestAt = new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc) };
        (AskQuietHours.UsesDigest(hourly), AskQuietHours.UsesDigest(null), AskQuietHours.UsesDigest(new() { Login = "x" })).ShouldBe((true, false, false));
        AskQuietHours.IsHolding(hourly, new DateTime(2026, 12, 8, 10, 30, 0, DateTimeKind.Utc)).ShouldBeTrue();
        AskQuietHours.IsHolding(hourly, new DateTime(2026, 12, 8, 11, 0, 0, DateTimeKind.Utc)).ShouldBeFalse();

        var digest = new AskDigestSettings();
        (digest.IsImmediate("review-gate"), digest.IsImmediate("agent-question"), digest.IsImmediate("review-finding")).ShouldBe((true, true, false));
    }

    [Test]
    public void Commands_parse_to_actions_prompts_help_explain_and_defer()
    {
        var actions = AskActions.ReviewGate(ReviewGateKind.ApprovalGate);
        (AskActions.Parse("/accept", null, null, actions) as AskCommand.Act).ShouldNotBeNull().Action.Id.ShouldBe("accept");
        var reject = AskActions.Parse("/reject  too risky for Friday ", null, null, actions).ShouldBeOfType<AskCommand.Act>();
        (reject.Action.Id, reject.Reason).ShouldBe(("reject", "too risky for Friday"));
        AskActions.Parse("/REJECT", null, null, actions).ShouldBeOfType<AskCommand.Unknown>().Message.ShouldContain("needs a reason");
        AskActions.Parse(null, "reject", "no tests", actions).ShouldBeOfType<AskCommand.Act>().Reason.ShouldBe("no tests");
        AskActions.Parse("why is a person needed?", null, null, actions).ShouldBeOfType<AskCommand.Prompt>().Text.ShouldBe("why is a person needed?");
        AskActions.Parse("/explain", null, null, actions).ShouldBeOfType<AskCommand.Explain>().Text.ShouldBeNull();
        AskActions.Parse("/explain the blast radius", null, null, actions).ShouldBeOfType<AskCommand.Explain>().Text.ShouldBe("the blast radius");
        AskActions.Parse("/help", null, null, actions).ShouldBeOfType<AskCommand.Help>();
        AskActions.Parse("/defer 2h", null, null, actions).ShouldBeOfType<AskCommand.Defer>().For.ShouldBe(TimeSpan.FromHours(2));
        AskActions.Parse("/defer 45 min", null, null, actions).ShouldBeOfType<AskCommand.Defer>().For.ShouldBe(TimeSpan.FromMinutes(45));
        AskActions.Parse("/defer soon", null, null, actions).ShouldBeOfType<AskCommand.Unknown>().Message.ShouldContain("/defer 30m");
        AskActions.Parse("/defer 90d", null, null, actions).ShouldBeOfType<AskCommand.Unknown>("longer than 30 days");
        var unknown = AskActions.Parse("/merge", null, null, actions).ShouldBeOfType<AskCommand.Unknown>();
        unknown.Message.ShouldContain("Unknown command /merge");
        unknown.Message.ShouldContain("/accept");
        AskActions.Parse("  ", null, null, actions).ShouldBeOfType<AskCommand.Unknown>();
        AskActions.HelpText(actions).ShouldContain("Anything else you type goes to an agent");
    }

    [Test]
    public void Card_questions_offer_one_action_per_option_and_a_text_answer_where_there_are_none()
    {
        AskQuestion Where() => new("q1", "Where do drafts live?", [new("A", "Postgres"), new("B", "Files")]);
        var single = AskActions.CardQuestions([Where()]);
        single.Where(a => a.Answers).Select(a => (a.Id, a.Command, a.Label)).ShouldBe([("q1:A", "/a", "A: Postgres"), ("q1:B", "/b", "B: Files")]);
        AskActions.Parse("/b", null, null, single).ShouldBeOfType<AskCommand.Act>().Action.Id.ShouldBe("q1:B");

        var several = AskActions.CardQuestions([Where(), new("q2", "Who may edit?", [new("A", "Owner"), new("B", "Anyone")]), new("q3", "Why?", [])]);
        several.Select(a => a.Command).ShouldContain("/answer q2 B");
        several.Select(a => a.Command).ShouldContain("/answer q3 <text>");
        var picked = AskActions.Parse("/answer q2 b because owners leave", null, null, several).ShouldBeOfType<AskCommand.Act>();
        (picked.Action.Id, picked.Reason).ShouldBe(("q2:B", "because owners leave"));
        var text = AskActions.Parse("/answer q3 drafts are shared", null, null, several).ShouldBeOfType<AskCommand.Act>();
        (text.Action.Id, text.Reason).ShouldBe(("q3:text", "drafts are shared"));
        AskActions.Parse("/answer q2 C", null, null, several).ShouldBeOfType<AskCommand.Unknown>().Message.ShouldContain("q2 has no option 'C'");
        AskActions.Parse("/answer q9 A", null, null, several).ShouldBeOfType<AskCommand.Unknown>().Message.ShouldContain("no question 'q9'");
    }

    [Test]
    public void An_agent_question_offers_its_options_or_a_free_text_answer_and_a_configured_escalation_is_kept()
    {
        var options = AskActions.AgentQuestion([new CreateAskOption("Yes", "Ship it"), new CreateAskOption("not yet", "Wait")]);
        options.Where(a => a.Answers).Select(a => a.Command).ShouldBe(["/yes", "/not-yet"]);
        AskActions.Parse("/not-yet the CI is red", null, null, options).ShouldBeOfType<AskCommand.Act>().Reason.ShouldBe("the CI is red");
        var free = AskActions.AgentQuestion(null);
        AskActions.Parse("/answer Tuesday", null, null, free).ShouldBeOfType<AskCommand.Act>().Reason.ShouldBe("Tuesday");

        var settings = new AskSettings();
        settings.Kinds[AskKinds.AgentQuestion] = new AskKindSettings { ExpiresAfterMinutes = 60, Escalation = "default:yes" };
        (settings.For("AGENT-QUESTION").Escalation, settings.For(AskKinds.AgentQuestion).ExpiresAfterMinutes).ShouldBe(("default:yes", 60));
        AskKindSettings.IsKnownEscalation("default:yes").ShouldBeTrue();
        AskKindSettings.IsKnownEscalation("remind").ShouldBeTrue("phase 1 values read as expire");
        AskKindSettings.IsKnownEscalation("default:").ShouldBeFalse();
    }
}
