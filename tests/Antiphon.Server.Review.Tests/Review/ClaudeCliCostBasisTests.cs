using Antiphon.Server.Application.Review;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #76: a claude-cli call on an API key or a metered gateway is billed, not a seat.</summary>
[Category("Unit")]
public class ClaudeCliCostBasisTests
{
    private static Func<string, string?> Env(params (string Name, string Value)[] set) =>
        name => set.FirstOrDefault(v => v.Name == name).Value;

    [Test]
    public void The_environment_decides_unless_the_provider_says()
    {
        ClaudeCliCostBasis.Resolve(null, Env()).ShouldBe("api-equivalent", "a subscription sign-in is a seat");
        ClaudeCliCostBasis.Resolve(null, Env(("CLAUDE_CODE_OAUTH_TOKEN", "oauth"))).ShouldBe("api-equivalent");
        ClaudeCliCostBasis.Resolve(null, Env(("ANTHROPIC_API_KEY", "sk-test"))).ShouldBe("actual");
        ClaudeCliCostBasis.Resolve(null, Env(("ANTHROPIC_BASE_URL", "https://gateway.example"))).ShouldBe("actual");
        ClaudeCliCostBasis.Resolve(null, Env(("ANTHROPIC_AUTH_TOKEN", "t"))).ShouldBe("actual");
        ClaudeCliCostBasis.Resolve(null, Env(("ANTHROPIC_API_KEY", "  "))).ShouldBe("api-equivalent", "a blank variable is not a key");

        ClaudeCliCostBasis.Resolve("api-equivalent", Env(("ANTHROPIC_API_KEY", "sk-test"))).ShouldBe("api-equivalent", "a gateway that does not bill");
        ClaudeCliCostBasis.Resolve(" Actual ", Env()).ShouldBe("actual");
        ClaudeCliCostBasis.Resolve("seat", Env(("ANTHROPIC_API_KEY", "sk"))).ShouldBe("api-equivalent");
        ClaudeCliCostBasis.Resolve("nonsense", Env(("ANTHROPIC_API_KEY", "sk"))).ShouldBe("actual", "an unknown setting falls back to the environment");
    }

    [Test]
    public void A_multiplier_scales_the_list_price()
    {
        ClaudeCliCostBasis.Price(1.00m, null).ShouldBe(1.00m);
        ClaudeCliCostBasis.Price(1.00m, 0.5).ShouldBe(0.50m);
        ClaudeCliCostBasis.Price(1.00m, 0).ShouldBe(0m);
        ClaudeCliCostBasis.Price(1.00m, -1).ShouldBe(1.00m, "a negative multiplier is ignored");
    }
}
