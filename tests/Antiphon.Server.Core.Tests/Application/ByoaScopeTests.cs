using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// GitHub #113: BYOA scopes fail closed. Unknown scopes are refused when a key is made, a route no rule names is refused,
/// the never-for-keys routes stay refused whatever the scopes, and implications go only one way (write grants read, read
/// never grants write).
/// </summary>
[Category("Unit")]
public sealed class ByoaScopeTests
{
    [Test]
    public void Normalize_expands_an_area_wildcard_dedupes_and_sorts()
    {
        ByoaScopes.Normalize(["experiments.*", "reviews.read", " Reviews.Read "])
            .ShouldBe(new[] { "experiments.read", "experiments.run", "experiments.write", "reviews.read" });
    }

    [Test]
    public void Normalize_refuses_unknown_scopes_an_unknown_area_and_an_empty_list()
    {
        Should.Throw<ValidationException>(() => ByoaScopes.Normalize(["reviews.read", "reviews.admin"]));
        Should.Throw<ValidationException>(() => ByoaScopes.Normalize(["secrets.*"]));
        Should.Throw<ValidationException>(() => ByoaScopes.Normalize(["*"]));
        Should.Throw<ValidationException>(() => ByoaScopes.Normalize([]));
        Should.Throw<ValidationException>(() => ByoaScopes.Normalize(null));
        Should.Throw<ValidationException>(() => ByoaScopes.Normalize(["  "]));
    }

    [Test]
    public void Grants_follows_the_one_way_implications()
    {
        ByoaScopes.Grants(["reviews.write"], "reviews.read").ShouldBeTrue();
        ByoaScopes.Grants(["reviews.write"], "reviews.dryrun").ShouldBeTrue();
        ByoaScopes.Grants(["reviews.dryrun"], "reviews.read").ShouldBeTrue();
        ByoaScopes.Grants(["reviews.approve"], "reviews.read").ShouldBeTrue();
        ByoaScopes.Grants(["experiments.run"], "experiments.read").ShouldBeTrue();

        ByoaScopes.Grants(["reviews.read"], "reviews.write").ShouldBeFalse();
        ByoaScopes.Grants(["reviews.read"], "reviews.dryrun").ShouldBeFalse();
        ByoaScopes.Grants(["reviews.dryrun"], "reviews.write").ShouldBeFalse();
        ByoaScopes.Grants(["reviews.write"], "reviews.approve").ShouldBeFalse();
        ByoaScopes.Grants(["experiments.write"], "reviews.read").ShouldBeFalse();
        ByoaScopes.Grants(["cards.write"], "agents.write").ShouldBeFalse();
    }

    [Test]
    public void Grants_never_grants_a_null_or_unknown_requirement()
    {
        ByoaScopes.Grants(ByoaScopes.All.Select(s => s.Name), null).ShouldBeFalse();
        ByoaScopes.Grants(ByoaScopes.All.Select(s => s.Name), "admin.everything").ShouldBeFalse();
        ByoaScopes.Grants([], ByoaScopes.ReviewsRead).ShouldBeFalse();
    }

    [Test]
    [Arguments("GET", "/api/review-runs/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11", "reviews.read")]
    [Arguments("GET", "/api/review-runs/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11/findings/dropped", "reviews.read")]
    [Arguments("GET", "/api/review-runs", "reviews.read")]
    [Arguments("POST", "/api/review-runs", "reviews.dryrun")]
    [Arguments("POST", "/api/review-runs/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11/publish-dry-run", "reviews.write")]
    [Arguments("POST", "/api/review-runs/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11/rounds", "reviews.write")]
    [Arguments("POST", "/api/review-gates/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11/decision", "reviews.approve")]
    [Arguments("POST", "/api/review-runs/publish-dry-runs", "reviews.read")]
    [Arguments("GET", "/api/review-runs/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11/config", "reviews.read")]
    [Arguments("POST", "/api/review-config/preview", "reviews.read")]
    [Arguments("POST", "/api/review-config/diff", "reviews.read")]
    // GitHub #202: resolving a check id only reads.
    [Arguments("GET", "/api/review-checks/DATA_CHECK", "reviews.read")]
    [Arguments("GET", "/api/review-runs/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11/prompts", "reviews.read")]
    [Arguments("POST", "/api/review-config/prompts", "reviews.read")]
    [Arguments("POST", "/api/review-config/prompts/diff", "reviews.read")]
    [Arguments("GET", "/api/review-prompt-changes", "reviews.read")]
    [Arguments("GET", "/api/review-prompt-changes/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11", "reviews.read")]
    [Arguments("POST", "/api/review-prompt-changes", "reviews.write")]
    [Arguments("POST", "/api/review-prompt-changes/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11/confirm", "reviews.write")]
    [Arguments("POST", "/api/review-runs/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11/promote-dry-run", "reviews.write")]
    [Arguments("GET", "/api/review-evals/suites", "experiments.read")]
    // GitHub #207: checking a suite reads its case files only.
    [Arguments("GET", "/api/review-evals/suites/golden/validate", "experiments.read")]
    [Arguments("POST", "/api/review-evals/runs", "experiments.run")]
    // GitHub #167: grading posted bundles calls no model and stores nothing; the run-analysis reads are review reads.
    [Arguments("POST", "/api/review-evals/replay", "experiments.read")]
    [Arguments("POST", "/api/review-evals/compare-packs", "experiments.read")]
    [Arguments("GET", "/api/review-evals/runs/e-1/trace-diff", "experiments.read")]
    [Arguments("GET", "/api/review-runs/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11/executions/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f12/output", "reviews.read")]
    [Arguments("GET", "/api/review-runs/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11/artifacts.zip", "reviews.read")]
    [Arguments("GET", "/api/cards/CARD-0001", "cards.read")]
    [Arguments("PATCH", "/api/cards/CARD-0001", "cards.write")]
    [Arguments("POST", "/api/cards/CARD-0001/spawn", "agents.write")]
    // GitHub #182: grills, proposals and agent pages on cards; the skill, its upstream and the inbox.
    [Arguments("POST", "/api/cards/CARD-0001/grill", "cards.write")]
    [Arguments("GET", "/api/cards/CARD-0001/grill/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11", "cards.read")]
    [Arguments("POST", "/api/cards/CARD-0001/grill/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11/patch", "cards.write")]
    [Arguments("POST", "/api/cards/CARD-0001/grill/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11/answers", "cards.write")]
    [Arguments("POST", "/api/cards/CARD-0001/grill/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11/questions/q3/settle", "cards.write")]
    [Arguments("GET", "/api/cards/CARD-0001/grill/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11/page/state", "cards.read")]
    [Arguments("POST", "/api/cards/CARD-0001/grill/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11/page/send", "cards.write")]
    [Arguments("POST", "/api/cards/CARD-0001/proposals/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11/accept", "cards.write")]
    [Arguments("POST", "/api/cards/CARD-0001/agent-pages/visual/bridge", "cards.write")]
    [Arguments("GET", "/api/cards/CARD-0001/decisions", "cards.read")]
    [Arguments("GET", "/api/card-grill/upstream", "cards.read")]
    [Arguments("GET", "/api/inbox", "cards.read")]
    [Arguments("POST", "/api/inbox/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11/read", "cards.write")]
    // GitHub #183: the asks inbox.
    [Arguments("GET", "/api/asks", "cards.read")]
    [Arguments("GET", "/api/asks/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11", "cards.read")]
    [Arguments("POST", "/api/asks", "cards.write")]
    [Arguments("POST", "/api/asks/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11/act", "cards.write")]
    [Arguments("POST", "/api/asks/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11/reply", "cards.write")]
    // GitHub #183 phase 2: chat links (listing is under GET /api/asks/**).
    [Arguments("GET", "/api/asks/links", "cards.read")]
    [Arguments("PUT", "/api/asks/links/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11", "cards.write")]
    [Arguments("DELETE", "/api/asks/links/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11", "cards.write")]
    // GitHub #183 phase 3: ask preferences (reading is under GET /api/asks/**).
    [Arguments("GET", "/api/asks/preferences", "cards.read")]
    [Arguments("PUT", "/api/asks/preferences", "cards.write")]
    [Arguments("GET", "/api/sessions/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11/transcript", "agents.read")]
    [Arguments("POST", "/api/agent-tasks", "agents.write")]
    public void Resolve_names_the_scope_each_route_needs(string method, string path, string scope)
    {
        var decision = ByoaRouteScopes.Resolve(method, path);
        decision.Mapped.ShouldBeTrue();
        decision.Denied.ShouldBeFalse();
        decision.Scope.ShouldBe(scope);
        decision.Allows([scope]).ShouldBeTrue();
        decision.Allows([]).ShouldBeFalse();
    }

    [Test]
    public void Publishing_a_dry_run_posts_to_the_code_host_so_a_dry_run_scope_does_not_reach_it()
    {
        // GitHub #144: publish-dry-run posts the recorded review (and with approve=true an approval); it is not a preview.
        var decision = ByoaRouteScopes.Resolve("POST", "/api/review-runs/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11/publish-dry-run");
        decision.Allows([ByoaScopes.ReviewsDryRun]).ShouldBeFalse();
        decision.Allows([ByoaScopes.ReviewsRead]).ShouldBeFalse();
        decision.Allows([ByoaScopes.ReviewsWrite]).ShouldBeTrue();
        ByoaRouteScopes.RoutesFor(ByoaScopes.ReviewsDryRun).ShouldNotContain(r => r.Contains("publish-dry-run"));
        ByoaRouteScopes.RoutesFor(ByoaScopes.ReviewsWrite).ShouldContain("POST /api/review-runs/{id}/publish-dry-run");
    }

    [Test]
    [Arguments("GET", "/api/byoa/keys")]
    [Arguments("POST", "/api/byoa/keys")]
    [Arguments("POST", "/api/byoa/keys/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11/revoke")]
    [Arguments("GET", "/api/api-keys")]
    [Arguments("POST", "/api/delegation-capabilities")]
    [Arguments("GET", "/api/agent-tasks/current-assignment")]
    [Arguments("GET", "/api/settings")]
    [Arguments("GET", "/api/review-auth/status")]
    [Arguments("GET", "/api/agent-tui/profiles")]
    [Arguments("GET", "/hubs/antiphon/negotiate")]
    [Arguments("POST", "/api/asks/links/code")]
    [Arguments("POST", "/api/asks/smoke-test")]
    public void Resolve_keeps_keys_secrets_and_settings_out_of_reach_whatever_the_scopes(string method, string path)
    {
        var decision = ByoaRouteScopes.Resolve(method, path);
        decision.Denied.ShouldBeTrue();
        decision.Allows(ByoaScopes.All.Select(s => s.Name)).ShouldBeFalse();
    }

    [Test]
    [Arguments("DELETE", "/api/agents/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11")]
    [Arguments("POST", "/api/sessions/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11/kill")]
    [Arguments("POST", "/api/review-runs/demo")]
    [Arguments("POST", "/api/review-polling/poll")]
    [Arguments("POST", "/api/agent-tasks/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11/land")]
    [Arguments("GET", "/api/some-future-route")]
    public void Resolve_refuses_an_api_route_no_rule_names(string method, string path)
    {
        var decision = ByoaRouteScopes.Resolve(method, path);
        decision.Mapped.ShouldBeFalse();
        decision.Allows(ByoaScopes.All.Select(s => s.Name)).ShouldBeFalse();
        decision.Reason.ShouldNotBeNull().ShouldContain("not open to BYOA keys");
    }

    [Test]
    public void Resolve_allows_any_key_on_the_guides_version_and_the_ui_files()
    {
        ByoaRouteScopes.Resolve("GET", "/api/version").Allows([]).ShouldBeTrue();
        ByoaRouteScopes.Resolve("GET", "/api/byoa/me").Allows([]).ShouldBeTrue();
        ByoaRouteScopes.Resolve("GET", "/api/byoa/guides/reviews").Allows([]).ShouldBeTrue();
        ByoaRouteScopes.Resolve("GET", "/byoa/reviews.md").Allows([]).ShouldBeTrue();
        ByoaRouteScopes.Resolve("GET", "/reviews/0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11").Allows([]).ShouldBeTrue();
        ByoaRouteScopes.Resolve("GET", "/api/byoa/activity").Allows([]).ShouldBeFalse();
    }

    [Test]
    public void Every_rule_names_a_known_scope()
    {
        foreach (var rule in ByoaRouteScopes.Rules.Where(r => r.Scope is not null))
            ByoaScopes.IsKnown(rule.Scope!).ShouldBeTrue($"{rule.Method} {rule.Pattern} names {rule.Scope}");
    }

    [Test]
    public void Key_format_generates_unique_keys_finds_the_prefix_and_compares_hashes()
    {
        var (key, prefix, hash) = ByoaKeyFormat.Generate();
        var (other, _, otherHash) = ByoaKeyFormat.Generate();
        key.ShouldStartWith("byoa_");
        key.Length.ShouldBe(48);
        key.ShouldNotBe(other);
        hash.Length.ShouldBe(ByoaKeyFormat.HashLength);
        hash.ShouldNotContain(key);
        ByoaKeyFormat.PrefixOf(key).ShouldBe(prefix);
        ByoaKeyFormat.Matches(key, hash).ShouldBeTrue();
        ByoaKeyFormat.Matches(key, otherHash).ShouldBeFalse();
        ByoaKeyFormat.Matches(other, hash).ShouldBeFalse();
        ByoaKeyFormat.Matches(key, "").ShouldBeFalse();
    }

    [Test]
    [Arguments("")]
    [Arguments("byoa_")]
    [Arguments("byoa_short")]
    [Arguments("Bearer byoa_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [Arguments("live_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [Arguments("byoa_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa!")]
    public void Key_format_refuses_malformed_text(string presented)
    {
        ByoaKeyFormat.PrefixOf(presented).ShouldBeNull();
    }

    [Test]
    public void Auth_mode_detects_header_identity_only_when_the_header_arrived()
    {
        ByoaAuth.ResolveMode("auto", gitHubSignIn: false, viewerHeaderHonoured: true, viewerHeaderPresent: true).ShouldBe(ByoaAuth.Modes.HeaderIdentity);
        ByoaAuth.ResolveMode("auto", gitHubSignIn: false, viewerHeaderHonoured: true, viewerHeaderPresent: false).ShouldBe(ByoaAuth.Modes.Direct);
        ByoaAuth.ResolveMode("auto", gitHubSignIn: false, viewerHeaderHonoured: false, viewerHeaderPresent: true).ShouldBe(ByoaAuth.Modes.Direct);
        ByoaAuth.ResolveMode(null, gitHubSignIn: true, viewerHeaderHonoured: false, viewerHeaderPresent: false).ShouldBe(ByoaAuth.Modes.SignIn);
        ByoaAuth.ResolveMode("header-identity", gitHubSignIn: false, viewerHeaderHonoured: false, viewerHeaderPresent: false).ShouldBe(ByoaAuth.Modes.HeaderIdentity);

        ByoaAuth.KeysReachApp(ByoaAuth.Modes.HeaderIdentity, gatewayPassesKeyHeader: false).ShouldBeFalse();
        ByoaAuth.KeysReachApp(ByoaAuth.Modes.HeaderIdentity, gatewayPassesKeyHeader: true).ShouldBeTrue();
        ByoaAuth.KeysReachApp(ByoaAuth.Modes.Direct, gatewayPassesKeyHeader: false).ShouldBeTrue();
    }

    [Test]
    public void Settings_defaults_validate_and_bad_values_are_named()
    {
        new ByoaSettings().Problems().ShouldBeEmpty();
        new ByoaSettings { Keys = { DefaultRateLimitPerMinute = 0 } }.Problems().ShouldContain(p => p.Contains("Byoa:Keys:DefaultRateLimitPerMinute"));
        new ByoaSettings { Keys = { DefaultLifetime = TimeSpan.FromDays(30), MaxLifetime = TimeSpan.FromDays(7) } }.Problems()
            .ShouldContain(p => p.Contains("Byoa:Keys:MaxLifetime"));
        new ByoaSettings { Gateway = { Mode = "oidc" } }.Problems().ShouldContain(p => p.Contains("Byoa:Gateway:Mode"));
    }
}
