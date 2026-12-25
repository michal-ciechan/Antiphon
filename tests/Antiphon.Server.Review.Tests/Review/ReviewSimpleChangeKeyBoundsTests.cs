using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;
using static Antiphon.Server.Application.Review.ReviewSimpleChange;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #365: a simple-change rule bounds each key's value on its own (<c>KeyBounds</c>): a pattern, a numeric range, and a
/// largest factor from the old value. The fixture is the issue's case, Kafka client tuning in an <c>appsettings</c> JSON file.
/// </summary>
[Category("Unit")]
public class ReviewSimpleChangeKeyBoundsTests
{
    private const string Path = "src/Orders/appsettings.Production.json";

    private const string Settings = """
        {
          "Kafka": {
            "ClientId": "orders",
            "Consumer": {
              "FetchMaxBytes": 1048576,
              "LingerMs": 50,
              "AutoOffsetReset": "earliest"
            }
          }
        }

        """;

    private static ReviewSimpleChangeRule Kafka(string onMismatch = "human") => new()
    {
        Id = "kafka-client-tuning",
        Files = ["**/appsettings*.json"],
        AllowedKeys = ["**.Kafka.ClientId"],
        ValuePattern = "^[a-z-]+$",
        KeyBounds =
        [
            new() { Key = "**.FetchMaxBytes", Pattern = "^[0-9]{6,10}$" },
            new() { Key = "**.LingerMs", Min = 0, Max = 1000, MaxFactor = 10 },
        ],
        OnPatternMismatch = onMismatch,
    };

    private static SimpleChangeVerdict Change(string from, string to, ReviewSimpleChangeRule? rule = null)
    {
        var before = Settings.ReplaceLineEndings("\n");
        before.ShouldContain(from);
        return Evaluate([new FileChange(Path, true, before, before.Replace(from, to, StringComparison.Ordinal))], [rule ?? Kafka()]);
    }

    [Test]
    public void A_bounded_key_is_allowed_and_checked_by_its_own_pattern_not_the_rule_pattern()
    {
        var verdict = Change("\"FetchMaxBytes\": 1048576", "\"FetchMaxBytes\": 2097152");

        verdict.Simple.ShouldBeTrue(verdict.Broken);
        verdict.Files.ShouldHaveSingleItem().Keys.ShouldBe(["Kafka.Consumer.FetchMaxBytes"]);
        verdict.Files[0].Values.ShouldHaveSingleItem().ShouldBe(new SimpleChangeValue("Kafka.Consumer.FetchMaxBytes", "1048576", "2097152"));
    }

    [Test]
    public void A_value_its_bound_pattern_refuses_is_a_mismatch_that_names_the_bound_pattern()
    {
        var verdict = Change("\"FetchMaxBytes\": 1048576", "\"FetchMaxBytes\": 1024");

        verdict.Simple.ShouldBeFalse();
        verdict.Broken.ShouldBe($"{Path}: kafka-client-tuning: key Kafka.Consumer.FetchMaxBytes value '1024' does not match ^[0-9]{{6,10}}$ (KeyBounds)");
        var mismatch = verdict.Mismatches.ShouldHaveSingleItem();
        mismatch.Kind.ShouldBe(SimpleChangeMismatchKinds.Refused);
        mismatch.RequiresHuman.ShouldBeTrue();
        mismatch.Reason.ShouldBe($"simple-change kafka-client-tuning: value '1024' of Kafka.Consumer.FetchMaxBytes in {Path} does not match ^[0-9]{{6,10}}$");
    }

    [Test]
    public void The_rule_pattern_still_checks_the_keys_no_bound_takes()
    {
        Change("\"ClientId\": \"orders\"", "\"ClientId\": \"orders-eu\"").Simple.ShouldBeTrue();

        var refused = Change("\"ClientId\": \"orders\"", "\"ClientId\": \"Orders_2\"");
        refused.Simple.ShouldBeFalse();
        refused.Mismatches.ShouldHaveSingleItem().Pattern.ShouldBe("^[a-z-]+$");
    }

    [Test]
    [Arguments("200")]
    [Arguments("500")]
    [Arguments("5")]
    public void A_number_within_the_range_and_the_factor_is_simple(string linger)
    {
        // 500 and 5 are exactly ten times and a tenth of 50: MaxFactor is inclusive.
        var verdict = Change("\"LingerMs\": 50", $"\"LingerMs\": {linger}");

        verdict.Simple.ShouldBeTrue(verdict.Broken);
    }

    [Test]
    public void A_number_outside_the_range_is_out_of_range()
    {
        var verdict = Change("\"LingerMs\": 50", "\"LingerMs\": 5000");

        var mismatch = verdict.Mismatches.ShouldHaveSingleItem();
        mismatch.Kind.ShouldBe(SimpleChangeMismatchKinds.OutOfRange);
        mismatch.Pattern.ShouldBe("0..1000");
        mismatch.Reason.ShouldBe($"simple-change kafka-client-tuning: value '5000' of Kafka.Consumer.LingerMs in {Path} is outside 0..1000");
        verdict.Broken.ShouldEndWith("key Kafka.Consumer.LingerMs value '5000' is outside 0..1000 (KeyBounds)");
    }

    [Test]
    public void A_change_beyond_the_factor_is_caught_even_inside_the_range()
    {
        // 50 ms to 600 ms is inside 0..1000, but twelve times the old value: seconds written as tenths, say.
        var mismatch = Change("\"LingerMs\": 50", "\"LingerMs\": 600").Mismatches.ShouldHaveSingleItem();

        mismatch.Kind.ShouldBe(SimpleChangeMismatchKinds.Factor);
        mismatch.Old.ShouldBe("50");
        mismatch.Value.ShouldBe("600");
        mismatch.Pattern.ShouldBe("MaxFactor 10");
        mismatch.Reason.ShouldBe(
            $"simple-change kafka-client-tuning: the value of Kafka.Consumer.LingerMs in {Path} went from '50' to '600': a factor of 12, more than MaxFactor 10");
    }

    [Test]
    public void A_change_down_by_more_than_the_factor_is_caught_too()
    {
        var bound = new ReviewSimpleChangeRule { Id = "r", Files = ["**/*.json"], KeyBounds = [new() { Key = "**.FetchMaxBytes", MaxFactor = 4 }] };

        Change("\"FetchMaxBytes\": 1048576", "\"FetchMaxBytes\": 262144", bound).Simple.ShouldBeTrue();
        var mismatch = Change("\"FetchMaxBytes\": 1048576", "\"FetchMaxBytes\": 131072", bound).Mismatches.ShouldHaveSingleItem();
        mismatch.Detail.ShouldBe("a factor of 8, more than MaxFactor 4");
        mismatch.RequiresHuman.ShouldBeFalse();
    }

    [Test]
    public void A_value_that_is_not_a_number_fails_a_range()
    {
        var mismatch = Change("\"LingerMs\": 50", "\"LingerMs\": \"fifty\"").Mismatches.ShouldHaveSingleItem();

        mismatch.Kind.ShouldBe(SimpleChangeMismatchKinds.NotANumber);
        mismatch.Reason.ShouldBe($"simple-change kafka-client-tuning: value 'fifty' of Kafka.Consumer.LingerMs in {Path} is not a number (0..1000, MaxFactor 10)");
    }

    [Test]
    public void A_new_key_has_no_old_value_for_a_factor_but_a_range_alone_takes_it()
    {
        const string before = "kafka:\n  clientId: orders\n";
        const string after = "kafka:\n  clientId: orders\n  lingerMs: 20\n";
        var ranged = new ReviewSimpleChangeRule { Id = "r", Files = ["*.yaml"], KeyBounds = [new() { Key = "kafka.lingerMs", Min = 0, Max = 1000 }] };
        var factored = new ReviewSimpleChangeRule { Id = "r", Files = ["*.yaml"], KeyBounds = [new() { Key = "kafka.lingerMs", MaxFactor = 10 }] };

        Evaluate([new FileChange("values.yaml", true, before, after)], [ranged]).Simple.ShouldBeTrue();
        var mismatch = Evaluate([new FileChange("values.yaml", true, before, after)], [factored]).Mismatches.ShouldHaveSingleItem();
        mismatch.Kind.ShouldBe(SimpleChangeMismatchKinds.Factor);
        mismatch.Old.ShouldBeNull();
        mismatch.Reason.ShouldBe(
            "simple-change r: the value of kafka.lingerMs in values.yaml went from nothing to '20': a new key has no old value to compare with MaxFactor 10");
    }

    [Test]
    public void A_change_to_or_from_zero_has_no_factor()
    {
        var verdict = Change("\"LingerMs\": 50", "\"LingerMs\": 0");

        verdict.Mismatches.ShouldHaveSingleItem().Detail.ShouldBe("a change to or from 0, or of sign, has no factor within MaxFactor 10");
    }

    [Test]
    public void A_removed_bounded_key_is_a_removed_mismatch()
    {
        var verdict = Change("\n      \"LingerMs\": 50,", "");

        var mismatch = verdict.Mismatches.ShouldHaveSingleItem();
        mismatch.Kind.ShouldBe(SimpleChangeMismatchKinds.Removed);
        mismatch.Key.ShouldBe("Kafka.Consumer.LingerMs");
    }

    [Test]
    public void A_key_outside_the_rule_and_its_bounds_is_not_allowed()
    {
        var verdict = Change("\"AutoOffsetReset\": \"earliest\"", "\"AutoOffsetReset\": \"latest\"");

        verdict.Simple.ShouldBeFalse();
        verdict.Broken.ShouldBe($"{Path}: kafka-client-tuning: key Kafka.Consumer.AutoOffsetReset is not an allowed key");
        verdict.Mismatches.ShouldBeEmpty();
    }

    [Test]
    public void A_bound_with_no_part_allows_its_key_with_no_value_check()
    {
        var rule = Kafka();
        rule.KeyBounds.Insert(0, new() { Key = "**.AutoOffsetReset" });

        Change("\"AutoOffsetReset\": \"earliest\"", "\"AutoOffsetReset\": \"Latest_1\"", rule).Simple.ShouldBeTrue();
    }

    [Test]
    public void The_first_bound_whose_key_matches_decides()
    {
        var rule = Kafka();
        rule.KeyBounds.Insert(0, new() { Key = "Kafka.Consumer.*", Max = 2_000_000 });

        Change("\"FetchMaxBytes\": 1048576", "\"FetchMaxBytes\": 1500000", rule).Simple.ShouldBeTrue();
        Change("\"FetchMaxBytes\": 1048576", "\"FetchMaxBytes\": 4194304", rule).Mismatches.ShouldHaveSingleItem().Pattern.ShouldBe("<= 2000000");
    }

    [Test]
    public void An_unusable_bound_is_a_mismatch_that_says_why_and_the_validator_refuses_it()
    {
        var rule = new ReviewSimpleChangeRule
        {
            Id = "r",
            Files = ["**/*.json"],
            KeyBounds = [new() { Key = "**.LingerMs", Min = 10, Max = 1 }, new() { Key = "**.FetchMaxBytes", MaxFactor = 0.5m }, new()],
            OnPatternMismatch = "human",
        };

        var mismatch = Change("\"LingerMs\": 50", "\"LingerMs\": 5", rule).Mismatches.ShouldHaveSingleItem();
        mismatch.Kind.ShouldBe(SimpleChangeMismatchKinds.Invalid);
        mismatch.RequiresHuman.ShouldBeTrue();
        mismatch.Reason.ShouldBe($"simple-change r: the bound for **.LingerMs has Min 10 above Max 1, so the value of Kafka.Consumer.LingerMs in {Path} was not checked");

        ReviewPolicySettingsValidator.Problems(new ReviewPolicySettings { SimpleChange = [rule] }).ShouldBe(
        [
            "Review:Policy:SimpleChange:0:KeyBounds:0 (rule 'r', key **.LingerMs) has Min 10 above Max 1, so no value could pass.",
            "Review:Policy:SimpleChange:0:KeyBounds:1:MaxFactor (rule 'r', key **.FetchMaxBytes) is 0.5; it must be at least 1.",
            "Review:Policy:SimpleChange:0:KeyBounds:2:Key (rule 'r') is empty; name the dotted key the bound applies to.",
        ]);
    }
}
