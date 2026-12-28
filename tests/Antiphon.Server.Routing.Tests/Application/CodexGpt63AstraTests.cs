using System.Text.RegularExpressions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Infrastructure;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2437: <c>gpt-6.3-astra</c> is launchable as an explicit Codex model on codex-cli 0.177.3+
/// (the first linux-x64 binary whose bundled catalog lists the slug;
/// docs/investigations/2026-12-13-card-2437-astra-6-3-cli.md). After explicit canaries succeeded on
/// both hosts the operator promoted Frontier to it (2026-12-15/16); High, Medium and Low keep their
/// slugs and <c>gpt-6.2-astra</c> stays an explicit alias. Slugs are literals here.
/// </summary>
[Category("Unit")]
public sealed class CodexGpt63AstraTests
{
    private const string Astra63 = "gpt-6.3-astra";
    private const string Floor63 = "0.177.3";

    [Test]
    public void Gpt_6_3_astra_is_a_delegatable_alias_and_only_the_frontier_rung()
    {
        ModelAlias.Normalize(AgentKind.Codex, Astra63).ShouldBe(Astra63);
        ModelAlias.Normalize(AgentKind.Codex, "GPT-6.3-Astra").ShouldBe(Astra63, "the catalog display_name folds to the slug");
        ModelAlias.Normalize(AgentKind.Codex, " gpt 6.3 astra ").ShouldBe(Astra63);
        ModelAlias.CanonicalHoldAlias(Astra63).ShouldBe(Astra63, "a hold can name the new slug");
        ModelAlias.CanonicalHoldAlias("GPT-6.3-ASTRA").ShouldBe(Astra63);

        // Neighbouring slugs keep their own identities.
        ModelAlias.Normalize(AgentKind.Codex, "gpt-6.2-astra").ShouldBe("gpt-6.2-astra");
        ModelAlias.Normalize(AgentKind.Codex, "astra").ShouldBe("gpt-6-astra", "bare astra stays historical");
        ModelAlias.Normalize(AgentKind.Codex, "gpt-6.3-sol").ShouldBeNull("no 6.3 Sol slug exists in the 0.177.x catalog");
        ModelAlias.Normalize(AgentKind.Codex, "gpt-6.3").ShouldBeNull();

        ModelAlias.DelegatableAliases
            .Where(entry => entry.Kind == AgentKind.Codex)
            .Select(entry => entry.Alias)
            .ShouldBe(["gpt-6-astra", "gpt-6.2-sol", "gpt-5.6-luna", "gpt-6.2-astra", Astra63]);
        ModelAlias.DelegatableAliases.Count(entry => entry.Alias == Astra63).ShouldBe(1);
        ModelAlias.DelegatableAliases.Single(entry => entry.Alias == Astra63).Kind.ShouldBe(AgentKind.Codex);

        // Operator 2026-12-15/16: Frontier resolves to the new slug; no other rung does.
        foreach (var level in Enum.GetValues<AgentModelLevel>().Where(level => level != AgentModelLevel.Frontier))
        {
            CodexModelLadder.ModelFor(level).ShouldNotBe(Astra63, level.ToString());
            ModelLevelAliases.For(AgentKind.Codex, level).ShouldNotBe(Astra63, level.ToString());
        }
        CodexModelLadder.ModelFor(AgentModelLevel.Frontier).ShouldBe(Astra63);
        ModelLevelAliases.For(AgentKind.Codex, AgentModelLevel.Frontier).ShouldBe(Astra63);
        ModelLevelAliases.ForLaunch(AgentKind.Codex, AgentModelLevel.Frontier).ShouldBe(Astra63);
        (CodexModelLadder.For(AgentModelLevel.Frontier).MinimumCliVersion?.ToString())
            .ShouldBe(Floor63, "the Frontier rung carries the 6.3 Astra floor");
        CodexModelLadder.ModelFor(AgentModelLevel.High).ShouldBe("gpt-6.2-sol");
        CodexModelLadder.ModelFor(AgentModelLevel.Medium).ShouldBe("gpt-6.2-sol");
        CodexModelLadder.ModelFor(AgentModelLevel.Low).ShouldBe("gpt-5.6-luna");
    }

    [Test]
    public void Gpt_6_3_astra_floor_is_the_first_cli_that_bundles_it()
    {
        string? Floor(string? model) => ModelLevelAliases.MinimumCodexCliVersion(AgentKind.Codex, model)?.ToString();

        Floor(Astra63).ShouldBe(Floor63);
        Floor("GPT-6.3-ASTRA").ShouldBe(Floor63);
        Floor(" gpt-6.3-astra ").ShouldBe(Floor63);
        Floor("gpt-6.2-astra").ShouldBe("0.169.1", "the 6.2 floors do not move");
        Floor("gpt-6.2-sol").ShouldBe("0.169.1");
        Floor("gpt-6.3-astra-preview").ShouldBeNull("only the exact slug carries the floor");

        var floor = ModelLevelAliases.MinimumCodexCliVersion(AgentKind.Codex, Astra63).ShouldNotBeNull();
        // 0.177.1 is the help-center ChatGPT-auth floor, but its linux-x64 binary does not carry the slug.
        floor.CompareTo(CodexCliVersion.Parse("0.177.1")).ShouldBeGreaterThan(0);
        floor.CompareTo(CodexCliVersion.Parse("0.177.3")).ShouldBe(0);
    }

    [Test]
    public void Codex_profile_offers_gpt_6_3_astra_next_to_6_2_astra()
    {
        var models = AgentKindIntegrations.Default.For(AgentKind.Codex).TuiRunnerProfile(null).ModelIdentifiers.ToList();
        models.ShouldContain(Astra63);
        models.Count(model => model == Astra63).ShouldBe(1);
        models.IndexOf(Astra63).ShouldBe(models.IndexOf("gpt-6.2-astra") + 1);
        models[0].ShouldBe("gpt-6.2-sol", "the profile's first suggestion does not move with the Frontier promotion");
    }

    [Test]
    public void Runner_image_and_docs_carry_a_cli_that_clears_the_gpt_6_3_astra_floor()
    {
        var body = DockerStackDocuments.Read("docker/session-runner-grok/Dockerfile").Replace("\r\n", "\n");
        var version = Regex.Match(body, @"ARG CODEX_VERSION=([0-9]+\.[0-9]+\.[0-9]+)\n");
        version.Success.ShouldBeTrue();
        var pinned = CodexCliVersion.Parse(version.Groups[1].Value).ShouldNotBeNull();
        var floor = ModelLevelAliases.MinimumCodexCliVersion(AgentKind.Codex, Astra63).ShouldNotBeNull();
        pinned.CompareTo(floor).ShouldBeGreaterThanOrEqualTo(0, "the image must launch every delegatable Codex slug");

        var kinds = DockerStackDocuments.Read("docs/agent-kinds.md").Replace("\r\n", "\n");
        kinds.ShouldContain("GPT-6.3 Astra requires codex-cli " + Floor63 + "+");
        kinds.ShouldContain("--model " + Astra63);
        var upgrade = DockerStackDocuments.Read("docs/cli-upgrade.md").Replace("\r\n", "\n");
        upgrade.ShouldContain("`" + Astra63 + "` and the observed CLI is older than " + Floor63);
    }
}
