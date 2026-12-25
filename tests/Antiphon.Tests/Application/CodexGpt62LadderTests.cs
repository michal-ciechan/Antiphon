using System.Text.RegularExpressions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Infrastructure;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// High and Medium use <c>gpt-6.2-sol</c>. Frontier used <c>gpt-6.2-astra</c> until the operator
/// promoted it to <c>gpt-6.3-astra</c> (2026-12-15/16); <c>gpt-6.2-astra</c> stays an explicit alias.
/// The runner image pin must clear the documented 0.169.1 floor of both 6.2 models and the 0.177.3
/// floor of <c>gpt-6.3-astra</c> (CARD-2437; see CodexGpt63AstraTests).
/// </summary>
[Category("Unit")]
public sealed class CodexGpt62LadderTests
{
    private const string Sol62 = "gpt-6.2-sol";
    private const string Astra62 = "gpt-6.2-astra";
    private const string Astra63 = "gpt-6.3-astra";
    private const string Floor63 = "0.177.3";
    private const string Sol61 = "gpt-6.1-sol";
    private const string Floor62 = "0.169.1";
    private const string Floor61 = "0.159.1";
    private const string DocumentedAstraFloor = "0.153.4";
    private const string ImageVersion = "0.177.4";
    private const string NpmIntegrity =
        "sha512-DRvCCqRt4krDATyxcEYVHHniCshGkSlDOAyZXp0APe1y9F3ZFlDnNKZSnGVtQVUPhjR/h5t4GeT8jCp/kUnfFw==";
    private const string ImageSha512 =
        "0d1bc20aa46de24ac3013cb17046151c79e20ac846912943380c995e9d003ded72f45dd91650e734a6529c656d41550f86347f879b7819e4fc8c2a7f9149df17";

    [Test]
    public void Codex_tiers_resolve_to_the_pinned_model_slugs()
    {
        CodexModelLadder.ModelFor(AgentModelLevel.High).ShouldBe(Sol62);
        CodexModelLadder.ModelFor(AgentModelLevel.Medium).ShouldBe(Sol62);
        CodexModelLadder.ModelFor((AgentModelLevel)999).ShouldBe(Sol62);
        CodexModelLadder.ModelFor(AgentModelLevel.Frontier).ShouldBe(Astra63);
        CodexModelLadder.ModelFor(AgentModelLevel.Low).ShouldBe(ModelAlias.Gpt56Luna);
        ModelLevelAliases.ForLaunch(AgentKind.Codex, AgentModelLevel.High).ShouldBe(Sol62);
        ModelLevelAliases.ForLaunch(AgentKind.Codex, AgentModelLevel.Medium).ShouldBe(Sol62);
        ModelLevelAliases.For(AgentKind.Codex, AgentModelLevel.High).ShouldBe(Sol62);
    }

    [Test]
    public void Floors_cover_6_2_sol_6_2_astra_and_historical_6_1_sol()
    {
        string? Floor(string? model) =>
            ModelLevelAliases.MinimumCodexCliVersion(AgentKind.Codex, model)?.ToString();

        CodexModelLadder.For(AgentModelLevel.High).ModelId.ShouldBe(Sol62);
        CodexModelLadder.For(AgentModelLevel.Medium).ModelId.ShouldBe(Sol62);
        (CodexModelLadder.For(AgentModelLevel.High).MinimumCliVersion?.ToString())
            .ShouldBe(Floor62);
        (CodexModelLadder.For(AgentModelLevel.Medium).MinimumCliVersion?.ToString())
            .ShouldBe(Floor62);
        Floor(Sol62).ShouldBe(Floor62);
        Floor("GPT-6.2-SOL").ShouldBe(Floor62);
        Floor(Astra62).ShouldBe(Floor62);
        Floor("GPT-6.2-ASTRA").ShouldBe(Floor62);
        Floor(Sol61).ShouldBe(Floor61);
        Floor("GPT-6.1-SOL").ShouldBe(Floor61);

        (CodexModelLadder.For(AgentModelLevel.Frontier).MinimumCliVersion?.ToString())
            .ShouldBe(Floor63);
        Floor(ModelAlias.Gpt6Astra).ShouldBeNull();
        CodexModelLadder.For(AgentModelLevel.Low).MinimumCliVersion.ShouldBeNull();
        Floor(ModelAlias.Gpt56Luna).ShouldBeNull();

        var kinds = DockerStackDocuments.Read("docs/agent-kinds.md").Replace("\r\n", "\n");
        kinds.ShouldContain(DocumentedAstraFloor);
        kinds.ShouldContain("Frontier requires codex-cli " + Floor63);
        kinds.ShouldContain(Sol62);
        kinds.ShouldContain(Floor62);
        kinds.ShouldNotContain("High and Medium both pin `gpt-6.1-sol`");
    }

    [Test]
    public void Bare_names_stay_historical_and_both_astra_slugs_are_delegatable()
    {
        ModelAlias.Normalize(AgentKind.Codex, "astra").ShouldBe(ModelAlias.Gpt6Astra);
        ModelAlias.Normalize(AgentKind.Codex, "sol").ShouldBe(ModelAlias.Gpt6Sol);
        ModelAlias.CanonicalHoldAlias("astra").ShouldBeNull();
        ModelAlias.CanonicalHoldAlias("sol").ShouldBeNull();
        ModelAlias.Normalize(AgentKind.Codex, "astra").ShouldNotBe(Astra62);
        ModelAlias.Normalize(AgentKind.Codex, "sol").ShouldNotBe(Sol62);

        ModelAlias.Normalize(AgentKind.Codex, Sol62).ShouldBe(Sol62);
        ModelAlias.Normalize(AgentKind.Codex, "GPT-6.2-Sol").ShouldBe(Sol62);
        ModelAlias.Normalize(AgentKind.Codex, Astra62).ShouldBe(Astra62);
        ModelAlias.Normalize(AgentKind.Codex, "GPT-6.2-Astra").ShouldBe(Astra62);
        ModelAlias.Normalize(AgentKind.Codex, Sol61).ShouldBe(ModelAlias.Gpt61Sol);

        ModelAlias.CanonicalHoldAlias(Sol62).ShouldBe(Sol62);
        ModelAlias.CanonicalHoldAlias(Astra62).ShouldBe(Astra62);
        ModelAlias.CanonicalHoldAlias(ModelAlias.Gpt6Astra).ShouldBe(ModelAlias.Gpt6Astra);
        ModelAlias.CanonicalHoldAlias(Sol61).ShouldBeNull("6.1 Sol remains recognizable, not current");

        var codex = ModelAlias.DelegatableAliases
            .Where(entry => entry.Kind == AgentKind.Codex)
            .Select(entry => entry.Alias)
            .ToArray();
        codex.ShouldBe([ModelAlias.Gpt6Astra, Sol62, ModelAlias.Gpt56Luna, Astra62, "gpt-6.3-astra"]);
        codex.ShouldNotContain(Sol61);
    }

    [Test]
    public void Dockerfile_pin_matches_the_published_tarball_and_clears_the_floor()
    {
        var body = DockerStackDocuments.Read("docker/session-runner-grok/Dockerfile").Replace("\r\n", "\n");
        var version = Regex.Match(body, @"ARG CODEX_VERSION=([0-9]+\.[0-9]+\.[0-9]+)\n");
        version.Success.ShouldBeTrue();
        version.Groups[1].Value.ShouldBe(ImageVersion);

        var digest = Regex.Match(body, @"ARG CODEX_SHA512=([0-9a-f]{128})\n");
        digest.Success.ShouldBeTrue();
        var published = Convert.ToHexStringLower(Convert.FromBase64String(NpmIntegrity["sha512-".Length..]));
        digest.Groups[1].Value.ShouldBe(published);
        digest.Groups[1].Value.ShouldBe(ImageSha512);

        var pinned = CodexCliVersion.Parse(version.Groups[1].Value).ShouldNotBeNull();
        var floor = CodexCliVersion.Parse(Floor62).ShouldNotBeNull();
        pinned.CompareTo(floor).ShouldBeGreaterThanOrEqualTo(0);
        var solFloor = ModelLevelAliases.MinimumCodexCliVersion(AgentKind.Codex, Sol62).ShouldNotBeNull();
        solFloor.ToString().ShouldBe(Floor62);
        pinned.CompareTo(solFloor).ShouldBeGreaterThanOrEqualTo(0);

        foreach (var helper in new[]
        {
            "package/vendor/x86_64-unknown-linux-musl/bin/codex",
            "package/vendor/x86_64-unknown-linux-musl/bin/codex-code-mode-host",
            "package/vendor/x86_64-unknown-linux-musl/codex-path/rg",
            "package/vendor/x86_64-unknown-linux-musl/codex-resources/bwrap",
            "package/vendor/x86_64-unknown-linux-musl/codex-package.json",
            "HOME=/opt/codex-probe CODEX_HOME=/opt/codex-probe/home",
        })
            body.ShouldContain(helper);
    }
}
