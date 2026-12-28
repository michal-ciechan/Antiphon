using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Shouldly;
using TUnit.Core;
using TUnit.Core.Exceptions;

namespace Antiphon.Tests.Application;

/// <summary>
/// The advisory file lease that mitigates Shared being the default: two delegates writing the same
/// area are serialised rather than racing on read-modify-write.
/// </summary>
[Category("Unit")]
public class DelegationScopeLeaseTests
{
    private static readonly string DirA = Path.Combine("C:", "src", "antiphon");
    private static readonly string DirB = Path.Combine("C:", "src", "other");

    [Test]
    public void identical_scopes_in_the_same_directory_intersect()
    {
        AgentTaskDispatcher.ScopesIntersect((DirA, "docs/**"), (DirA, "docs/**")).ShouldBeTrue();
    }

    [Test]
    public void a_scope_nested_inside_another_intersects()
    {
        AgentTaskDispatcher.ScopesIntersect((DirA, "docs/**"), (DirA, "docs/features/*.md")).ShouldBeTrue();
    }

    [Test]
    public void sibling_scopes_do_not_intersect()
    {
        AgentTaskDispatcher.ScopesIntersect((DirA, "docs/**"), (DirA, "server/**")).ShouldBeFalse();
    }

    [Test]
    public void the_same_scope_in_a_different_directory_does_not_intersect()
    {
        // Cross-repo tasks must run concurrently — that is the point of agent-per-repo.
        AgentTaskDispatcher.ScopesIntersect((DirA, "docs/**"), (DirB, "docs/**")).ShouldBeFalse();
    }

    // ---- CARD-0063: the list is a list, and a name is a name ---------------------------------

    [Test]
    public void comma_lists_intersect_when_they_share_one_element()
    {
        // The five holds the old single-token rule MISSED, in shape: callers have written lists
        // since 2026-08-17, and a list only string-prefixes another list by accident.
        AgentTaskDispatcher.ScopesIntersect(
            (DirA, "server/Application/Services/SessionMessageQueueService.cs,docs/delivery.md"),
            (DirA, "AGENTS.md,server/Application/Services/SessionMessageQueueService.cs"))
            .ShouldBeTrue();
    }

    [Test]
    public void comma_lists_that_share_no_element_do_not_intersect()
    {
        AgentTaskDispatcher.ScopesIntersect(
            (DirA, "server/Migrations/**,docs/schema.md"),
            (DirA, "client/src/features/home/**,docs/home.md"))
            .ShouldBeFalse();
    }

    [Test]
    public void a_label_is_matched_exactly_not_by_string_prefix()
    {
        // The ONE hold in 623 live tasks was this pair: CARD-0054 slice 3 waited 579 seconds
        // behind slice 2 because "card-reopen-client".StartsWith("card-reopen-cli").
        AgentTaskDispatcher.ScopesIntersect((DirA, "card-reopen-cli"), (DirA, "card-reopen-client"))
            .ShouldBeFalse();
    }

    [Test]
    public void identical_labels_intersect_regardless_of_case()
    {
        AgentTaskDispatcher.ScopesIntersect((DirA, "delivery"), (DirA, "Delivery")).ShouldBeTrue();
    }

    [Test]
    public void a_label_inside_a_list_intersects_the_same_label_in_another_list()
    {
        AgentTaskDispatcher.ScopesIntersect((DirA, "merge,deploy"), (DirA, "deploy,planning"))
            .ShouldBeTrue();
    }

    [Test]
    public void a_path_element_intersects_a_path_under_it()
    {
        AgentTaskDispatcher.ScopesIntersect((DirA, "a.cs,tests/**"), (DirA, "tests/Foo.cs"))
            .ShouldBeTrue();
    }

    [Test]
    public void a_label_never_intersects_a_path_without_an_area_map()
    {
        // With no map a name resolves to itself as an opaque label; it cannot claim a subtree.
        AgentTaskDispatcher.ScopesIntersect((DirA, "docs"), (DirA, "docs/setup.md")).ShouldBeFalse();
    }

    [Test]
    public void a_blank_scope_intersects_nothing()
    {
        AgentTaskDispatcher.ScopesIntersect((DirA, ""), (DirA, "docs/**")).ShouldBeFalse();
        AgentTaskDispatcher.ScopesIntersect((DirA, " , "), (DirA, " , ")).ShouldBeFalse();
    }

    [Test]
    public void the_lease_key_is_the_repo_not_the_declared_working_directory()
    {
        // A task dispatched with `-Dir <repo>/client` used to compare with nothing at all, because
        // the old rule keyed on WorkingDirectory. Both tasks are in one checkout.
        var subdirectory = Path.Combine(DirA, "client");
        ScopeResolver.KeyFor(DirA, subdirectory).ShouldBe(DirA);
        AgentTaskDispatcher.ScopesIntersect(
            (ScopeResolver.KeyFor(DirA, subdirectory), "client/**"),
            (ScopeResolver.KeyFor(DirA, DirA), "client/src/App.tsx"))
            .ShouldBeTrue();
    }

    [Test]
    public void a_non_git_directory_falls_back_to_its_working_directory_as_the_key()
    {
        ScopeResolver.KeyFor(null, DirB).ShouldBe(DirB);
        ScopeResolver.KeyFor("   ", DirB).ShouldBe(DirB);
    }

    [Test]
    public void read_only_is_outside_the_lease_in_both_directions()
    {
        ScopeResolver.ParticipatesInLease(WorkspaceMode.ReadOnly).ShouldBeFalse();
        ScopeResolver.ParticipatesInLease(WorkspaceMode.Shared).ShouldBeTrue();
        ScopeResolver.ParticipatesInLease(WorkspaceMode.Worktree).ShouldBeTrue();
    }

    [Test]
    public void parsing_classifies_names_and_paths()
    {
        var tokens = ScopeResolver.Parse("delivery, server/Migrations/**, a.cs , merge");

        tokens.Count.ShouldBe(4);
        tokens[0].ShouldBe(new ScopeToken("delivery", IsPath: false));
        tokens[1].ShouldBe(new ScopeToken("server/Migrations/**", IsPath: true));
        tokens[2].ShouldBe(new ScopeToken("a.cs", IsPath: true));
        tokens[3].ShouldBe(new ScopeToken("merge", IsPath: false));
    }
}

/// <summary>
/// The shipped pool timings are product decisions, not incidental values: reserved for the caller
/// for FIVE minutes (follow-ups keep their context), back in the general pool after, retired after
/// an HOUR idle. A refactor that silently shortens these turns warm reuse back into cold starts.
/// </summary>
[Category("Unit")]
public class DelegationPoolDefaultsTests
{
    [Test]
    public void the_shipped_pool_timings_are_five_minutes_reserved_and_an_hour_to_retire()
    {
        var settings = new DelegationSettings();
        settings.PoolEnabled.ShouldBeTrue();
        settings.PoolReservedForCallerMinutes.ShouldBe(5);
        settings.PoolIdleRetireMinutes.ShouldBe(60);
        settings.PoolMaxIdlePerDirectory.ShouldBe(3);
    }
}

/// <summary>
/// A delegate that ends its turn asking something needs an ANSWER, not a retry — so it comes back
/// Blocked rather than Succeeded. Deliberately conservative: a report that merely mentions a
/// question mid-text is still a finished report.
/// </summary>
[Category("Unit")]
public class DelegationQuestionDetectionTests
{
    [Test]
    public void a_trailing_question_reads_as_blocked()
    {
        AgentTaskReplyService.LooksLikeAQuestion(
            "Added Fizz(int).\n\nBuzz throws on negatives — should Fizz match that?").ShouldBeTrue();
    }

    [Test]
    public void a_question_mark_buried_mid_report_does_not_block()
    {
        AgentTaskReplyService.LooksLikeAQuestion(
            "Fixed the parser: it mishandled '?' in query strings.\n\n142 passed, 0 failed.").ShouldBeFalse();
    }

    [Test]
    public void a_plain_outcome_report_is_not_a_question()
    {
        AgentTaskReplyService.LooksLikeAQuestion("142 passed, 0 failed. Build clean.").ShouldBeFalse();
    }

    [Test]
    public void an_empty_report_is_not_a_question()
    {
        AgentTaskReplyService.LooksLikeAQuestion("").ShouldBeFalse();
    }

    [Test]
    public void the_incident_approval_sentence_is_not_a_question()
    {
        // CARD-0294: the Codex wait that sat idle 8 hours. LooksLikeAQuestion stays the
        // trailing-`?` gate; this sentence is the exhibit that an approval wait is a statement.
        AgentTaskReplyService.LooksLikeAQuestion(
            "Please approve this design and I'll begin the recorded TDD cycles.")
            .ShouldBeFalse();
    }

    [Test]
    public void asks_uses_the_extracted_question_when_a_trailing_mark_exists()
    {
        BlockedNote.ExtractAsks("Added Fizz(int).\n\nShould I accept negatives?")
            .ShouldBe("Should I accept negatives?");
    }

    [Test]
    public void asks_uses_the_last_non_empty_line_when_there_is_no_question_mark()
    {
        BlockedNote.ExtractAsks(
            "Please approve this design and I'll begin the recorded TDD cycles.")
            .ShouldBe("Please approve this design and I'll begin the recorded TDD cycles.");
    }

    [Test]
    public void asks_is_capped_at_240_characters()
    {
        var line = new string('q', 300) + "?";
        var asks = BlockedNote.ExtractAsks(line);
        asks.Length.ShouldBe(240);
        asks.ShouldBe(line[..240]);
    }
}

[Category("Unit")]
public class UnmarkedWaitingContractTests
{
    [Test]
    public void unmarked_waiting_evidence_is_appended_as_six()
    {
        ((int)AgentTaskReportEvidence.UnmarkedWaiting).ShouldBe(6);
    }

    [Test]
    public void unmarked_waiting_attention_kind_is_appended_after_report_unsettled()
    {
        ((int)AttentionKind.ReportUnsettled).ShouldBe(22);
        ((int)AttentionKind.UnmarkedWaiting).ShouldBe(23);
        ((int)AttentionKind.ModelAvailabilityHold).ShouldBe(24);
        ((int)AttentionKind.RoutingExhausted).ShouldBe(25);
        ((int)AttentionKind.ScheduleMisfired).ShouldBe(26);
        ((int)AttentionKind.LivenessProbeFailed).ShouldBe(27);
        ((int)AttentionKind.ImportedIssueNeedsReview).ShouldBe(28);

        // CARD-0475 S1: the 0..28 prefix is a frozen name/value map. Later members may append
        // with values > 28; they must not reuse or renumber a prefix slot.
        var prefix = new Dictionary<string, int>
        {
            ["BlockedQuestion"] = 0,
            ["ParkedMessage"] = 1,
            ["DeadSession"] = 2,
            ["NeverStarted"] = 3,
            ["UncorrelatedReport"] = 4,
            ["PastExpectedIdle"] = 5,
            ["ChecksSpent"] = 6,
            ["SessionDisagreement"] = 7,
            ["RecentCriticalIncident"] = 8,
            ["RecentFailure"] = 9,
            ["Overdue"] = 10,
            ["BriefUndelivered"] = 11,
            ["ProgressStalled"] = 12,
            ["CardNeedsDecision"] = 13,
            ["CardStalled"] = 14,
            ["FailureUnacknowledged"] = 15,
            ["OrchestratorInvestigation"] = 16,
            ["InboundUnconsumed"] = 17,
            ["CallerNoteUndelivered"] = 18,
            ["CardlessDetailsNoPrompt"] = 19,
            ["QueuedInputStuck"] = 20,
            ["AgentOutlivedTask"] = 21,
            ["ReportUnsettled"] = 22,
            ["UnmarkedWaiting"] = 23,
            ["ModelAvailabilityHold"] = 24,
            ["RoutingExhausted"] = 25,
            ["ScheduleMisfired"] = 26,
            ["LivenessProbeFailed"] = 27,
            ["ImportedIssueNeedsReview"] = 28,
        };
        foreach (var (name, value) in prefix)
        {
            Enum.IsDefined(typeof(AttentionKind), value).ShouldBeTrue(name + " must keep value " + value);
            Enum.Parse<AttentionKind>(name).ShouldBe((AttentionKind)value);
            ((int)Enum.Parse<AttentionKind>(name)).ShouldBe(value);
        }
        foreach (var name in Enum.GetNames<AttentionKind>())
        {
            var value = (int)Enum.Parse<AttentionKind>(name);
            if (prefix.TryGetValue(name, out var expected))
                value.ShouldBe(expected, name + " is in the protected 0..28 prefix");
            else
                value.ShouldBeGreaterThan(28, name + " must append after ImportedIssueNeedsReview=28");
        }
    }

    [Test]
    public void unmarked_waiting_minutes_default_is_five()
    {
        new DelegationSettings().UnmarkedWaitingMinutes.ShouldBe(5);
    }

    [Test]
    public void answer_origin_authority_is_appended_as_three()
    {
        ((int)AnswerOrigin.Channel).ShouldBe(2);
        ((int)AnswerOrigin.Authority).ShouldBe(3);
    }

    [Test]
    public void attention_action_continue_is_appended_after_clear_hold()
    {
        ((int)AttentionAction.ClearHold).ShouldBe(10);
        ((int)AttentionAction.Continue).ShouldBe(11);

        // CARD-0294 froze ClearHold/Continue at 10/11, not the enum's maximum forever.
        // CARD-1892 appended AbandonMessage=12. Protect the shipped prefix while allowing
        // future actions to append, as the AttentionKind contract above does.
        var prefix = new Dictionary<string, int>
        {
            ["Reply"] = 0,
            ["Retry"] = 1,
            ["Cancel"] = 2,
            ["Escalate"] = 3,
            ["SendNow"] = 4,
            ["CancelMessage"] = 5,
            ["OpenDrawer"] = 6,
            ["KillSession"] = 7,
            ["OpenAgent"] = 8,
            ["OpenCard"] = 9,
            ["ClearHold"] = 10,
            ["Continue"] = 11,
            ["AbandonMessage"] = 12,
        };
        foreach (var (name, value) in prefix)
            ((int)Enum.Parse<AttentionAction>(name)).ShouldBe(value, name + " must keep value " + value);
        foreach (var name in Enum.GetNames<AttentionAction>())
        {
            var value = (int)Enum.Parse<AttentionAction>(name);
            if (prefix.TryGetValue(name, out var expected))
                value.ShouldBe(expected, name + " is in the protected 0..12 prefix");
            else
                value.ShouldBeGreaterThan(12, name + " must append after AbandonMessage=12");
        }
    }
}

/// <summary>
/// The tier ladder — the cost decision the whole design turns on — and the four-counter pricing
/// that CARD-0023 fixed. The per-root ceiling gates DISPATCH on these numbers, so a rate edit that
/// silently reintroduced the 10x error would throttle real runs on spend that never happened.
/// </summary>
[Category("Unit")]
public class DelegationCostTests
{
    private static readonly DelegationPricingSettings Pricing = new();

    /// <summary>Inside the Sonnet introductory window; every test states its own instant.</summary>
    private static readonly DateTime DuringPromo = new(2026, 8, 10, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime AfterPromo = new(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    [Test]
    public void the_cheap_tier_costs_far_less_than_the_frontier_tier_for_the_same_work()
    {
        var work = new TokenSpend(100_000, 0, 0, 10_000);
        var frontier = DelegationCost.Estimate(Pricing, AgentModelLevel.Frontier, work, AfterPromo);
        var low = DelegationCost.Estimate(Pricing, AgentModelLevel.Low, work, AfterPromo);

        low.ShouldBeLessThan(frontier / 8, "the ladder only pays off if the bottom rung is far cheaper");
    }

    [Test]
    public void zero_tokens_cost_nothing()
    {
        DelegationCost.Estimate(Pricing, AgentModelLevel.Frontier, TokenSpend.Zero, AfterPromo).ShouldBe(0m);
    }

    [Test]
    public void the_shipped_rate_table_is_the_published_list_price()
    {
        // Pinned so a table edit is a deliberate act. Per million tokens, in/out:
        // Fable 5 $10/$50, Opus 5 $5/$25, Sonnet 5 $3/$15, Haiku 4.5 $1/$5.
        var expected = new (AgentModelLevel Level, decimal In, decimal Out)[]
        {
            (AgentModelLevel.Frontier, 10m, 50m),
            (AgentModelLevel.High, 5m, 25m),
            (AgentModelLevel.Medium, 3m, 15m),
            (AgentModelLevel.Low, 1m, 5m),
        };

        foreach (var (level, input, output) in expected)
        {
            var rates = DelegationCost.RatesFor(Pricing, level, AfterPromo);
            rates.InputPerMillion.ShouldBe(input, $"{level} input rate");
            rates.OutputPerMillion.ShouldBe(output, $"{level} output rate");
        }
    }

    [Test]
    public void a_cache_read_is_a_tenth_of_input_and_a_cache_write_is_a_quarter_more()
    {
        // The multipliers ARE the fix. Cache read ~0.1x base input; cache write 1.25x at the
        // 5-minute TTL Claude Code uses (2x at 1h — see DelegationPricingSettings).
        var rates = DelegationCost.RatesFor(Pricing, AgentModelLevel.High, AfterPromo);

        rates.CacheReadPerMillion.ShouldBe(rates.InputPerMillion * 0.10m);
        rates.CacheWritePerMillion.ShouldBe(rates.InputPerMillion * 1.25m);
    }

    [Test]
    public void the_sonnet_introductory_price_applies_inside_its_window_and_not_after()
    {
        DelegationCost.RatesFor(Pricing, AgentModelLevel.Medium, DuringPromo).InputPerMillion
            .ShouldBe(2m, "Sonnet 5 runs an introductory $2/$10 through 2026-08-31");
        DelegationCost.RatesFor(Pricing, AgentModelLevel.Medium, DuringPromo).OutputPerMillion.ShouldBe(10m);

        DelegationCost.RatesFor(Pricing, AgentModelLevel.Medium, AfterPromo).InputPerMillion
            .ShouldBe(3m, "list price resumes the instant the window closes");
        DelegationCost.RatesFor(Pricing, AgentModelLevel.Medium, AfterPromo).OutputPerMillion.ShouldBe(15m);
    }

    /// <summary>
    /// The measured CARD-0023 session (task 0b0f558c, Medium/sonnet, 6.5 minutes), deduplicated
    /// per API call: 114 uncached input, 5,642,467 cache reads, 96,552 cache writes, 27,735 output.
    /// It was reported as $31.29. This pins the honest figure so a future rate or multiplier edit
    /// cannot quietly put the order of magnitude back.
    /// </summary>
    [Test]
    public void a_cache_heavy_session_is_priced_at_cache_rates_not_input_rates()
    {
        var measured = new TokenSpend(114, 5_642_467, 96_552, 27_735);

        // At list ($3/$15): 0.000342 + 1.6927401 + 0.362070 + 0.416025
        var atList = DelegationCost.Estimate(Pricing, AgentModelLevel.Medium, measured, AfterPromo);
        atList.ShouldBe(2.471177m);

        // Inside the introductory window ($2/$10) the same session is cheaper again.
        var atPromo = DelegationCost.Estimate(Pricing, AgentModelLevel.Medium, measured, DuringPromo);
        atPromo.ShouldBe(1.647451m);

        // The regression guard: the old model collapsed the three input counters and applied the
        // full input rate to the sum. Whatever the rates become, that must stay far more expensive.
        var collapsed = new TokenSpend(measured.TotalInputTokens, 0, 0, measured.OutputTokens);
        var asFreshInput = DelegationCost.Estimate(Pricing, AgentModelLevel.Medium, collapsed, AfterPromo);
        asFreshInput.ShouldBeGreaterThan(
            atList * 5m, "pricing cache reads as fresh input is what overstated a run by ~10x");
    }

    [Test]
    public void an_unknown_tier_falls_back_to_a_real_rate_rather_than_to_zero()
    {
        // A mistyped or emptied config must not make every task free — that would put the per-root
        // ceiling permanently out of reach.
        var emptied = new DelegationPricingSettings { Rates = new() };

        DelegationCost.Estimate(emptied, AgentModelLevel.Medium, new TokenSpend(1_000_000, 0, 0, 0), AfterPromo)
            .ShouldBeGreaterThan(0m);
    }
}

/// <summary>
/// CARD-0084 S5 — the per-KIND rate overlay. The tier ladder is an abstraction over model families
/// that are priced nothing alike, so before this existed a Grok task was billed at whatever Claude
/// model shares its rung: a Grok Frontier delegate priced at fable's $10/$50 instead of grok-4.7's
/// $2/$6, wrong by ~3.8x on a real cache-heavy session. That error runs in the CONSERVATIVE
/// direction — the per-root ceiling gates dispatch on the sum of these figures, so an inflated one
/// blocks work on spend that never happened.
///
/// Rates are xAI's published list prices (https://docs.x.ai/docs/models, retrieved 2026-08-18).
/// Everything here also exists to pin the other half of the contract: with the overlay shipped,
/// Claude prices IDENTICALLY to before, for every tier, promo window and fallback.
/// </summary>
[Category("Unit")]
public class DelegationKindPricingTests
{
    private static readonly DelegationPricingSettings Pricing = new();

    private static readonly DateTime DuringPromo = new(2026, 8, 10, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime AfterPromo = new(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly AgentModelLevel[] AllLevels =
        [AgentModelLevel.Frontier, AgentModelLevel.High, AgentModelLevel.Medium, AgentModelLevel.Low];

    /// <summary>A real Grok delegate's shape: mostly cache reads, which is where kind matters most.</summary>
    private static readonly TokenSpend Session = new(18_400, 742_000, 61_500, 12_300);

    [Test]
    public void omitting_the_kind_prices_exactly_as_claude_code_at_every_tier_and_in_the_promo_window()
    {
        // The whole safety claim of this slice: every pre-existing caller passes no kind, and every
        // stored row carries the column default. Neither may move by a cent.
        foreach (var level in AllLevels)
        {
            foreach (var at in new[] { DuringPromo, AfterPromo })
            {
                DelegationCost.RatesFor(Pricing, level, at)
                    .ShouldBe(DelegationCost.RatesFor(Pricing, level, at, AgentKind.ClaudeCode), $"{level} @ {at:d}");
                DelegationCost.Estimate(Pricing, level, Session, at)
                    .ShouldBe(DelegationCost.Estimate(Pricing, level, Session, at, AgentKind.ClaudeCode));
            }
        }
    }

    [Test]
    public void the_claude_ladder_still_reads_its_published_list_price_with_the_overlay_shipped()
    {
        // Duplicated from DelegationCostTests deliberately: that test proves the table, this one
        // proves the OVERLAY did not shadow it. Fable $10/$50, Opus $5/$25, Sonnet $3/$15, Haiku $1/$5.
        var expected = new (AgentModelLevel Level, decimal In, decimal Out)[]
        {
            (AgentModelLevel.Frontier, 10m, 50m),
            (AgentModelLevel.High, 5m, 25m),
            (AgentModelLevel.Medium, 3m, 15m),
            (AgentModelLevel.Low, 1m, 5m),
        };

        foreach (var (level, input, output) in expected)
        {
            var rates = DelegationCost.RatesFor(Pricing, level, AfterPromo, AgentKind.ClaudeCode);
            rates.InputPerMillion.ShouldBe(input, $"{level} input rate");
            rates.OutputPerMillion.ShouldBe(output, $"{level} output rate");
        }
    }

    [Test]
    public void the_shipped_grok_table_is_xais_published_list_price()
    {
        // https://docs.x.ai/docs/models, retrieved 2026-08-18, sub-200k tier:
        //   grok-4.7  $2.00 in / $6.00 out / $0.50 cached input   (every level — ForGrok, CARD-0169)
        // grok-4.5 no longer has a rung on the ladder to price; all four levels share one rate.
        // Cache WRITE is $2.00: xAI publishes no cache-write price, so a cache write is ordinary
        // input — Anthropic's 1.25x TTL premium does not exist here.
        var expected = new (AgentModelLevel Level, decimal CachedIn)[]
        {
            (AgentModelLevel.Frontier, 0.50m),
            (AgentModelLevel.High, 0.50m),
            (AgentModelLevel.Medium, 0.50m),
            (AgentModelLevel.Low, 0.50m),
        };

        foreach (var (level, cachedIn) in expected)
        {
            var rates = DelegationCost.RatesFor(Pricing, level, AfterPromo, AgentKind.Grok);
            rates.InputPerMillion.ShouldBe(2m, $"{level} input rate");
            rates.OutputPerMillion.ShouldBe(6m, $"{level} output rate");
            rates.CacheReadPerMillion.ShouldBe(cachedIn, $"{level} cached-input rate");
            rates.CacheWritePerMillion.ShouldBe(
                2m, $"{level} cache-write rate — xAI publishes none, so it is billed as input");
        }
    }

    [Test]
    public void the_claude_cache_multipliers_do_not_leak_onto_grok()
    {
        // Both would be wrong, in opposite directions: 0.10x would price grok-4.7's cached input at
        // $0.20 against a published $0.50, and 1.25x would invent a cache-write premium xAI does
        // not charge. Pinned because the multipliers are what a rate entry falls back to when a
        // future edit drops the explicit pins.
        var rates = DelegationCost.RatesFor(Pricing, AgentModelLevel.High, AfterPromo, AgentKind.Grok);

        rates.CacheReadPerMillion.ShouldNotBe(rates.InputPerMillion * Pricing.CacheReadMultiplier);
        rates.CacheWritePerMillion.ShouldBe(rates.InputPerMillion, "no TTL premium is published");
    }

    [Test]
    public void the_sonnet_introductory_window_does_not_reach_grok()
    {
        // The promo is a property of a Claude rate ENTRY, and Grok's entries carry none — so the
        // Medium rung must read the same price inside the window as outside it.
        DelegationCost.RatesFor(Pricing, AgentModelLevel.Medium, DuringPromo, AgentKind.Grok)
            .ShouldBe(DelegationCost.RatesFor(Pricing, AgentModelLevel.Medium, AfterPromo, AgentKind.Grok));
    }

    [Test]
    public void a_grok_escalation_at_any_level_costs_the_same_because_every_rung_is_grok_4_7()
    {
        // CARD-0169: ForGrok maps every level to the same model. The ladder still buys a fresh
        // context; it does not buy a dearer one, and the price must say so rather than imply
        // otherwise — asserted across all six pairs, not just the two that were already equal.
        var frontier = DelegationCost.Estimate(Pricing, AgentModelLevel.Frontier, Session, AfterPromo, AgentKind.Grok);
        var high = DelegationCost.Estimate(Pricing, AgentModelLevel.High, Session, AfterPromo, AgentKind.Grok);
        var medium = DelegationCost.Estimate(Pricing, AgentModelLevel.Medium, Session, AfterPromo, AgentKind.Grok);
        var low = DelegationCost.Estimate(Pricing, AgentModelLevel.Low, Session, AfterPromo, AgentKind.Grok);

        frontier.ShouldBe(high);
        frontier.ShouldBe(medium);
        frontier.ShouldBe(low);
    }

    /// <summary>
    /// The worked example, priced by hand from the published rates. A Grok 4.6 delegate's
    /// dispatch-to-settle window as <c>GrokTranscriptNormalizer</c> records it — one
    /// <c>turn_completed.usage</c> per turn, four counters each, summed by
    /// <see cref="DelegationUsageRollup"/>: 18,400 uncached input, 742,000 cached reads, 61,500
    /// cache writes, 12,300 output.
    /// </summary>
    [Test]
    public void a_grok_session_is_priced_from_grok_rates_not_from_the_claude_rung_it_shares()
    {
        //  18,400 / 1M x $2.00 = 0.036800
        // 742,000 / 1M x $0.50 = 0.371000
        //  61,500 / 1M x $2.00 = 0.123000
        //  12,300 / 1M x $6.00 = 0.073800
        var grok = DelegationCost.Estimate(Pricing, AgentModelLevel.Frontier, Session, AfterPromo, AgentKind.Grok);
        grok.ShouldBe(0.604600m);

        // CARD-0169: Medium is grok-4.7 too now, so it prices identically to Frontier — grok-4.5's
        // cheaper cached-input rate ($0.30) no longer applies to any level.
        DelegationCost.Estimate(Pricing, AgentModelLevel.Medium, Session, AfterPromo, AgentKind.Grok)
            .ShouldBe(0.604600m);

        // What the same session cost before this slice — the fable rung it happens to share.
        var asClaudeFrontier = DelegationCost.Estimate(Pricing, AgentModelLevel.Frontier, Session, AfterPromo);
        asClaudeFrontier.ShouldBe(2.309750m);
        asClaudeFrontier.ShouldBeGreaterThan(grok * 3m, "the miss this slice closes is roughly 3.8x");
    }

    [Test]
    public void a_kind_with_no_overlay_prices_on_the_claude_ladder_rather_than_at_zero()
    {
        // Codex and OpenCode are not dispatchable kinds today (S2's allowlist) and have no rates.
        // A wrong-but-real number keeps the per-root ceiling reachable; zero would not.
        foreach (var kind in new[] { AgentKind.Codex, AgentKind.OpenCode, AgentKind.Raw })
        {
            DelegationCost.RatesFor(Pricing, AgentModelLevel.Medium, AfterPromo, kind)
                .ShouldBe(DelegationCost.RatesFor(Pricing, AgentModelLevel.Medium, AfterPromo), kind.ToString());
        }
    }

    [Test]
    public void a_tier_missing_from_a_kinds_overlay_falls_back_to_that_kinds_high_rate()
    {
        // NOT to Claude's rate for the tier — a partial overlay is still the right provider.
        var partial = new DelegationPricingSettings
        {
            KindRates = new()
            {
                [nameof(AgentKind.Grok)] = new()
                {
                    [nameof(AgentModelLevel.High)] = new() { InputPerMillion = 2m, OutputPerMillion = 6m },
                },
            },
        };

        var medium = DelegationCost.RatesFor(partial, AgentModelLevel.Medium, AfterPromo, AgentKind.Grok);
        medium.InputPerMillion.ShouldBe(2m, "the kind's own High rung, not Sonnet's $3");
        medium.OutputPerMillion.ShouldBe(6m);
    }

    [Test]
    public void an_overlay_with_nothing_usable_in_it_falls_through_to_the_tier_ladder()
    {
        // A config edit that leaves an empty (or wholly mistyped) kind block must land on the
        // Claude ladder — wrong for the provider, but a real rate. Pricing at zero would make the
        // per-root ceiling unreachable, which is the failure this fallback chain exists to prevent.
        var emptyBlock = new DelegationPricingSettings
        {
            KindRates = new() { [nameof(AgentKind.Grok)] = new() },
        };

        DelegationCost.RatesFor(emptyBlock, AgentModelLevel.Medium, AfterPromo, AgentKind.Grok)
            .ShouldBe(DelegationCost.RatesFor(emptyBlock, AgentModelLevel.Medium, AfterPromo));
    }

    [Test]
    public void a_grok_task_with_every_table_emptied_still_costs_more_than_nothing()
    {
        // Both tables gone: the last resort is the built-in High rate, for a kind as for a tier.
        var emptied = new DelegationPricingSettings { Rates = new(), KindRates = new() };

        DelegationCost.Estimate(
            emptied, AgentModelLevel.Medium, new TokenSpend(1_000_000, 0, 0, 0), AfterPromo, AgentKind.Grok)
            .ShouldBeGreaterThan(0m);
    }

    [Test]
    public void a_kind_key_is_matched_without_regard_to_case()
    {
        // The shipped table is OrdinalIgnoreCase, so a hand-written "grok" in appsettings.json
        // overrides the shipped block instead of quietly sitting beside it.
        Pricing.KindRates.ContainsKey("grok").ShouldBeTrue();
        Pricing.KindRates.ContainsKey("GROK").ShouldBeTrue();
        Pricing.KindRates[nameof(AgentKind.Grok)].ContainsKey("high").ShouldBeTrue();
    }
}
