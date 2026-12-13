using System.Security.Claims;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2188 S3: the rules that let <c>Review:Auth:Mode=Oidc</c> boot and fail closed. The mode is known and stays off by
/// default; startup refuses an OIDC setup that cannot fail closed; the secret comes only from the OIDC key; the callback
/// claims the attempt before any exchange and admits only a linked, granted, same-issuer Replace result; a session
/// ticket must match the mode; the header is not an authenticator; a forged task token reads nothing. In-process fakes
/// only: no socket, no DNS, no file I/O.
/// </summary>
[Category("Unit")]
public sealed class OidcActivationModeTests
{
    private const string Authority = "https://idp.example";
    private const string OtherIssuer = "https://other.example";
    private const string GitHubIssuer = "https://api.github.com/";
    private const string Secret = "test-client-secret";
    private const string GitHubSecret = "github-secret-sentinel";
    private const string AccessToken = "access-token-sentinel";
    private const string Code = "code-sentinel";
    private const string Verifier = "verifier-sentinel-0123456789-abcdefghijklmnopqrstu";
    private const string RequestOrigin = "https://review.example.com";

    [Test]
    public void Oidc_is_a_known_mode_and_the_default_stays_none()
    {
        ReviewAuthModes.IsKnown(ReviewAuthModes.Oidc).ShouldBeTrue();
        ReviewAuthModes.IsKnown(" oidc ").ShouldBeTrue();
        var defaults = new ReviewAuthSettings();
        defaults.Mode.ShouldBe(ReviewAuthModes.None);
        defaults.Problem().ShouldBeNull();
        defaults.SignInRequired.ShouldBeFalse();
    }

    [Test]
    public void Unknown_mode_names_all_three_modes() =>
        new ReviewAuthSettings { Mode = "Saml" }.Problem().ShouldBe("Review:Auth:Mode 'Saml' is not None, GitHub or Oidc.");

    [Test]
    public void Oidc_startup_requires_authority_client_id_secret_and_key_ring()
    {
        ValidOidc().Problem().ShouldBeNull();

        var noAuthority = ValidOidc();
        noAuthority.Authority = " ";
        noAuthority.Problem().ShouldBe("Review:Auth:Mode is Oidc but Review:Auth:Authority is not set.");

        var noClient = ValidOidc();
        noClient.ClientId = null;
        noClient.Problem().ShouldBe("Review:Auth:Mode is Oidc but Review:Auth:ClientId is not set.");

        var noSecret = ValidOidc();
        noSecret.ClientSecret = "";
        noSecret.Problem().ShouldBe("Review:Auth:Mode is Oidc but the client secret (Review:Secrets:OidcClientSecret) is not set.");

        var noKeyRing = ValidOidc();
        noKeyRing.KeyRingPath = null;
        noKeyRing.Problem().ShouldBe(
            "Review:Auth:Mode is Oidc but Review:Auth:KeyRingPath is not set; consumed sign-in attempts must survive a restart.");
    }

    [Test]
    public void Oidc_startup_refuses_unusable_authority_scopes_and_login_claim()
    {
        var loopback = ValidOidc();
        loopback.Authority = "http://127.0.0.1:9";
        ReviewAuthStartup.Problem(loopback).ShouldBeNull();

        var plainHttp = ValidOidc();
        plainHttp.Authority = "http://idp.example";
        ReviewAuthStartup.Problem(plainHttp).ShouldNotBeNull().ShouldContain("provider settings are refused");

        var offline = ValidOidc();
        offline.Scopes.Add("offline_access");
        ReviewAuthStartup.Problem(offline).ShouldNotBeNull().ShouldContain("provider settings are refused");

        var email = ValidOidc();
        email.LoginClaim = "email";
        ReviewAuthStartup.Problem(email).ShouldNotBeNull().ShouldContain("provider settings are refused");
    }

    [Test]
    public void Oidc_startup_refuses_an_incomplete_binding()
    {
        const string sentence = "Review:Auth:OidcBindings[0] needs an Issuer, a Subject and a Login.";
        var noSubject = ValidOidc();
        noSubject.OidcBindings = [new OidcBinding { Issuer = Authority, Subject = null, Login = "octocat" }];
        noSubject.Problem().ShouldBe(sentence);

        var noIssuer = ValidOidc();
        noIssuer.OidcBindings = [new OidcBinding { Issuer = " ", Subject = "sub-octo", Login = "octocat" }];
        noIssuer.Problem().ShouldBe(sentence);

        var noLogin = ValidOidc();
        noLogin.OidcBindings = [new OidcBinding { Issuer = Authority, Subject = "sub-octo", Login = "" }];
        noLogin.Problem().ShouldBe(sentence);
    }

    [Test]
    public void Oidc_startup_refuses_a_repo_permission_it_cannot_check()
    {
        var write = ValidOidc();
        write.AllowedLogins = [];
        write.Problem().ShouldBe(
            "Review:Auth:Mode is Oidc and RequiredRepoPermission is 'write', but OIDC sign-in does not read repo access: list Review:Auth:AllowedLogins or set RequiredRepoPermission to none.");

        var none = ValidOidc();
        none.AllowedLogins = [];
        none.RequiredRepoPermission = "none";
        none.Problem().ShouldBeNull();

        var allowed = ValidOidc();
        allowed.AllowedLogins = ["octocat"];
        allowed.Problem().ShouldBeNull();
    }

    [Test]
    public void Oidc_secret_comes_only_from_the_oidc_key()
    {
        var both = new Dictionary<string, string?>
        {
            [ReviewAuthSettings.DefaultClientSecretConfigKey] = GitHubSecret,
            ["Review:Secrets:OidcClientSecret"] = Secret,
        };
        var oidc = new ReviewAuthSettings { Mode = ReviewAuthModes.Oidc };
        oidc.ResolveClientSecret(key => both.GetValueOrDefault(key));
        oidc.ClientSecret.ShouldBe(Secret);

        var gitHubOnly = new Dictionary<string, string?> { [ReviewAuthSettings.DefaultClientSecretConfigKey] = GitHubSecret };
        var oidcWithoutItsKey = new ReviewAuthSettings { Mode = ReviewAuthModes.Oidc };
        oidcWithoutItsKey.ResolveClientSecret(key => gitHubOnly.GetValueOrDefault(key));
        oidcWithoutItsKey.ClientSecret.ShouldBeNull();

        var gitHub = new ReviewAuthSettings { Mode = ReviewAuthModes.GitHub };
        gitHub.ResolveClientSecret(key => both.GetValueOrDefault(key));
        gitHub.ClientSecret.ShouldBe(GitHubSecret);
    }

    [Test]
    public void Sign_in_required_covers_github_and_oidc_only()
    {
        new ReviewAuthSettings { Mode = "Oidc" }.SignInRequired.ShouldBeTrue();
        new ReviewAuthSettings { Mode = "GitHub" }.SignInRequired.ShouldBeTrue();
        new ReviewAuthSettings { Mode = "None" }.SignInRequired.ShouldBeFalse();
        new ReviewAuthSettings { Mode = "" }.SignInRequired.ShouldBeFalse();
    }

    [Test]
    public void Session_issuer_is_the_configured_authority_in_oidc_mode()
    {
        new ReviewAuthSettings { Mode = ReviewAuthModes.Oidc, Authority = Authority + "/" }.SessionIssuer().ShouldBe(Authority);
        new ReviewAuthSettings { Mode = ReviewAuthModes.GitHub }.SessionIssuer().ShouldBe(GitHubIssuer);
        new ReviewAuthSettings { Mode = ReviewAuthModes.None, Authority = Authority }.SessionIssuer().ShouldBeNull();
    }

    [Test]
    public void Grant_admits_an_allowed_login_or_permission_none_only()
    {
        var write = ValidOidc();
        write.AllowedLogins = [];
        OidcSignInGrant.Decide(write, "octocat").Allowed.ShouldBeFalse();

        var allowed = ValidOidc();
        var granted = OidcSignInGrant.Decide(allowed, "octocat");
        granted.Allowed.ShouldBeTrue();
        granted.AllRepos.ShouldBeTrue();
        granted.RepositoryKeys.ShouldBeEmpty();

        var none = ValidOidc();
        none.AllowedLogins = [];
        none.RequiredRepoPermission = "none";
        var open = OidcSignInGrant.Decide(none, "octocat");
        open.Allowed.ShouldBeTrue();
        open.AllRepos.ShouldBeTrue();

        OidcSignInGrant.Decide(allowed, null).Allowed.ShouldBeFalse();
        OidcSignInGrant.Decide(none, null).Allowed.ShouldBeFalse();
        OidcSignInGrant.Decide(none, null).AllRepos.ShouldBeFalse();
    }

    [Test]
    public void Session_validation_rejects_a_foreign_issuer_in_oidc_mode()
    {
        var oidc = ValidOidc();
        ReviewSessionValidation.Accepts(oidc, OidcPrincipal(OtherIssuer)).ShouldBeFalse();
        ReviewSessionValidation.Accepts(oidc, GitHubPrincipal()).ShouldBeFalse();
        ReviewSessionValidation.Accepts(oidc, SessionPrincipal(issuer: null, subject: "sub-octo")).ShouldBeFalse();
        ReviewSessionValidation.Accepts(oidc, SessionPrincipal(issuer: Authority, subject: "")).ShouldBeFalse();
        ReviewSessionValidation.Accepts(oidc, null).ShouldBeFalse();
        ReviewSessionValidation.Accepts(oidc, OidcPrincipal(Authority + "/")).ShouldBeTrue();
        ReviewSessionValidation.Accepts(oidc, OidcPrincipal(Authority)).ShouldBeTrue();

        var gitHub = new ReviewAuthSettings { Mode = ReviewAuthModes.GitHub };
        ReviewSessionValidation.Accepts(gitHub, OidcPrincipal(Authority)).ShouldBeFalse();
        ReviewSessionValidation.Accepts(gitHub, GitHubPrincipal()).ShouldBeTrue();

        ReviewSessionValidation.Accepts(new ReviewAuthSettings(), OidcPrincipal(OtherIssuer)).ShouldBeTrue();
    }

    [Test]
    public async Task Unclaimed_attempt_stops_before_the_token_exchange()
    {
        var auth = ValidOidc();
        var client = new FakeSignIn(BoundSuccess());
        var protector = new FakeProtector(null);
        var consumption = new CountingConsumption(true);

        var outcome = await Callback(auth, client, protector, consumption);

        outcome.Reason.ShouldBe("state-expired");
        client.CompleteCalls.ShouldBe(0);
        consumption.Calls.ShouldBe(0);
        outcome.Principal.ShouldBeNull();
        outcome.ReturnPath.ShouldBeNull();

        var refused = new CountingConsumption(false);
        var replay = await Callback(auth, client, new FakeProtector(Attempt()), refused);
        replay.Reason.ShouldBe("state-expired");
        client.CompleteCalls.ShouldBe(0);
        refused.Calls.ShouldBe(1);
        replay.Principal.ShouldBeNull();
    }

    [Test]
    public async Task Failed_or_keep_results_do_not_become_a_session()
    {
        var auth = ValidOidc();
        var consumption = new CountingConsumption(true);
        var failing = new FakeSignIn(new OidcSignInResult(false, "audience-mismatch"));

        var failed = await Callback(auth, failing, new FakeProtector(Attempt()), consumption);

        failed.Reason.ShouldBe("audience-mismatch");
        failed.Principal.ShouldBeNull();
        consumption.Calls.ShouldBe(1);
        failing.CompleteCalls.ShouldBe(1);

        var keep = new FakeSignIn(BoundSuccess() with { SessionAction = OidcSessionAction.Keep });
        var kept = await Callback(auth, keep, new FakeProtector(Attempt()), new CountingConsumption(true));
        kept.Reason.ShouldBe("admission-refused");
        kept.Principal.ShouldBeNull();
    }

    [Test]
    public async Task Missing_or_foreign_issuer_results_do_not_become_a_session()
    {
        var auth = ValidOidc();
        var missing = await Callback(auth, new FakeSignIn(BoundSuccess() with { Issuer = "" }), new FakeProtector(Attempt()),
            new CountingConsumption(true));
        missing.Reason.ShouldBe("no-login");
        missing.Principal.ShouldBeNull();

        var foreign = await Callback(auth, new FakeSignIn(BoundSuccess() with { Issuer = OtherIssuer }), new FakeProtector(Attempt()),
            new CountingConsumption(true));
        foreign.Reason.ShouldBe("no-login");
        foreign.Principal.ShouldBeNull();

        var trusting = ValidOidc();
        trusting.TrustLoginClaim = true;
        trusting.RequiredRepoPermission = "none";
        var claimed = await Callback(trusting,
            new FakeSignIn(BoundSuccess() with { Issuer = OtherIssuer, Subject = "sub-stranger", Login = "stranger" }),
            new FakeProtector(Attempt()), new CountingConsumption(true));
        claimed.Reason.ShouldBe("admission-refused");
        claimed.Principal.ShouldBeNull();
    }

    [Test]
    public async Task Unlinked_login_gets_no_session_even_with_permission_none()
    {
        var auth = ValidOidc();
        auth.OidcBindings = [];
        auth.TrustLoginClaim = false;
        auth.RequiredRepoPermission = "none";

        var outcome = await Callback(auth, new FakeSignIn(BoundSuccess() with { Login = "octocat" }), new FakeProtector(Attempt()),
            new CountingConsumption(true));

        outcome.Reason.ShouldBe("no-login");
        outcome.Principal.ShouldBeNull();
    }

    [Test]
    public async Task Email_never_selects_the_login()
    {
        var auth = ValidOidc();
        var byEmail = await Callback(auth,
            new FakeSignIn(BoundSuccess() with { Subject = "sub-x", Login = null, Email = "octocat" }),
            new FakeProtector(Attempt()), new CountingConsumption(true));
        byEmail.Reason.ShouldBe("no-login");
        byEmail.Principal.ShouldBeNull();

        var trusting = ValidOidc();
        trusting.TrustLoginClaim = true;
        trusting.RequiredRepoPermission = "none";
        var claimed = await Callback(trusting,
            new FakeSignIn(BoundSuccess() with { Subject = "sub-x", Login = "someone", Email = "octocat" }),
            new FakeProtector(Attempt()), new CountingConsumption(true));
        claimed.Reason.ShouldBe("signed-in");
        (claimed.Principal?.Identity?.Name).ShouldBe("someone");
        (claimed.Principal?.Identity?.Name).ShouldNotBe("octocat");
    }

    [Test]
    public async Task Bound_login_becomes_an_all_repos_session_principal()
    {
        var auth = ValidOidc();
        var client = new FakeSignIn(new OidcSignInResult(true, null, Login: "raw-claim", LoginSource: "identity",
            Subject: "sub-octo", DisplayName: " Octo Cat ", Issuer: Authority, SessionAction: OidcSessionAction.Replace));
        var consumption = new CountingConsumption(true);

        var outcome = await Callback(auth, client, new FakeProtector(Attempt()), consumption);

        (outcome.Principal?.Identity?.Name).ShouldBe("octocat");
        outcome.Reason.ShouldBe("signed-in");
        var principal = outcome.Principal.ShouldNotBeNull();
        principal.Identity!.AuthenticationType.ShouldBe(ReviewViewer.AuthScheme);
        principal.Identity.IsAuthenticated.ShouldBeTrue();
        (principal.FindFirst(ClaimTypes.NameIdentifier)?.Value).ShouldBe("sub-octo");
        (principal.FindFirst(ReviewViewer.IssuerClaim)?.Value).ShouldBe(Authority);
        principal.HasClaim(ReviewViewer.AllReposClaim, "true").ShouldBeTrue();
        (principal.FindFirst(ReviewViewer.DisplayNameClaim)?.Value).ShouldBe("Octo Cat");
        foreach (var claim in principal.Claims)
        {
            claim.Value.ShouldNotContain(AccessToken);
            claim.Value.ShouldNotContain(Secret);
            claim.Value.ShouldNotContain(Code);
            claim.Value.ShouldNotContain("verifier-sentinel");
        }
        outcome.ReturnPath.ShouldBe("/review");
        consumption.Calls.ShouldBe(1);
        client.CompleteCalls.ShouldBe(1);
        client.LastCode.ShouldBe(Code);
        outcome.ToString().ShouldBe(nameof(OidcCallbackOutcome));
    }

    [Test]
    public async Task Header_viewer_is_not_an_authenticator_in_oidc_mode()
    {
        var settings = Review(ValidOidc());

        ReviewViewer.HeaderViewerLogin(settings, "boss").ShouldBeNull();
        (await ReviewViewer.MapHeaderAsync(settings, "boss", null, CancellationToken.None)).ShouldBeNull();
        var viewer = ReviewViewer.Resolve(settings, "boss", "admin");
        viewer.Login.ShouldBe("ops");
        viewer.LoginSource.ShouldNotBe("OIDC sign-in");
    }

    [Test]
    public void Oidc_session_principal_resolves_as_oidc_sign_in()
    {
        var settings = Review(ValidOidc());

        var viewer = ReviewViewer.Resolve(settings, "boss", "admin", OidcPrincipal(Authority));

        viewer.LoginSource.ShouldBe("OIDC sign-in");
        viewer.Login.ShouldBe("octocat");
        viewer.RepositoryKeys.ShouldBeNull();
    }

    [Test]
    public void Byoa_key_still_beats_the_oidc_session()
    {
        var settings = Review(ValidOidc());
        var byoa = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, "octocat"),
            new Claim(ByoaAuth.KeyIdClaim, Guid.NewGuid().ToString("D")),
            new Claim(ByoaAuth.IdentityClaim, "octocat"),
            new Claim(ReviewViewer.IssuerClaim, Authority),
            new Claim(ReviewViewer.AllReposClaim, "true"),
        ], ByoaAuth.Scheme, ClaimTypes.Name, ClaimTypes.Role));

        var viewer = ReviewViewer.Resolve(settings, "boss", "admin", byoa);

        viewer.LoginSource.ShouldBe(ByoaAuth.LoginSource);
        viewer.Login.ShouldBe("octocat");
    }

    [Test]
    public async Task Forged_task_token_reads_no_context_pack_in_oidc_mode()
    {
        var store = new InMemoryReviewStore();
        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "octo/repo", ProviderRepositoryKey = "key|1", Title = "t", AuthorLogin = "a",
        };
        var run = new ReviewRun { Id = Guid.NewGuid(), SubjectId = subject.Id, Subject = subject, Status = ReviewRunStatus.Running };
        store.Runs.Add(run);
        store.Packs.Add(new ReviewContextPack { Id = Guid.NewGuid(), RunId = run.Id, Iteration = 1, GroupKey = "g", Content = "pack-sentinel" });
        var defaultViewer = new ReviewViewer("ops", null, []);
        var forged = new string('a', 64);
        var ct = CancellationToken.None;

        (await Reads(store, ValidOidc()).GetContextPackAsync(defaultViewer, run.Id, 1, "g", forged, ct)).ShouldBeNull();
        (await Reads(store, new ReviewAuthSettings { Mode = ReviewAuthModes.GitHub })
            .GetContextPackAsync(defaultViewer, run.Id, 1, "g", forged, ct)).ShouldBeNull();
        (await Reads(store, new ReviewAuthSettings()).GetContextPackAsync(defaultViewer, run.Id, 1, "g", null, ct))
            .ShouldBe("pack-sentinel");
    }

    [Test]
    public void GitHub_problem_text_and_predicates_are_unchanged()
    {
        new ReviewAuthSettings { Mode = "GitHub" }.Problem().ShouldBe("Review:Auth:Mode is GitHub but Review:Auth:ClientId is not set.");
        var gitHub = new ReviewAuthSettings { Mode = "GitHub", ClientId = "Iv23test", ClientSecret = GitHubSecret };
        gitHub.Problem().ShouldBeNull();
        gitHub.SignInRequired.ShouldBeTrue();
        gitHub.SessionIssuer().ShouldBe(GitHubIssuer);
    }

    private static ReviewAuthSettings ValidOidc() => new()
    {
        Mode = ReviewAuthModes.Oidc,
        Authority = Authority,
        ClientId = "review-ui",
        ClientSecret = Secret,
        // A path string only; nothing in this class creates it.
        KeyRingPath = Path.Combine(Path.GetTempPath(), "antiphon-oidc-s3-unit-" + Guid.NewGuid().ToString("N"), "never-created"),
        AllowedLogins = ["octocat"],
        OidcBindings = [new OidcBinding { Issuer = Authority, Subject = "sub-octo", Login = "octocat" }],
    };

    private static ReviewSettings Review(ReviewAuthSettings auth) => new()
    {
        AllowViewerHeader = true,
        DefaultViewerLogin = "ops",
        Auth = auth,
    };

    private static ReviewReadScope Reads(InMemoryReviewStore store, ReviewAuthSettings auth) =>
        new(store, Options.Create(new ReviewSettings { Auth = auth }),
            new CodeHostRouter([], Options.Create(new ReviewCodeHostSettings())));

    private static OidcSignInResult BoundSuccess() => new(true, null, Login: "raw-claim", LoginSource: "identity",
        Subject: "sub-octo", DisplayName: "Octo Cat", Issuer: Authority, SessionAction: OidcSessionAction.Replace);

    private static OidcSignInAttempt Attempt() =>
        new("state-sentinel", "nonce-sentinel", Verifier, "challenge-sentinel", RequestOrigin + "/api/review-auth/callback", "/review");

    private static Task<OidcCallbackOutcome> Callback(ReviewAuthSettings auth, IOidcSignIn client, IOidcAttemptProtector protector,
        IOidcAttemptConsumption consumption) =>
        OidcCallbackFlow.CompleteAsync(auth, client, protector, consumption, "payload-sentinel", RequestOrigin, Code,
            "state-sentinel", null, CancellationToken.None);

    private static ClaimsPrincipal OidcPrincipal(string issuer)
    {
        var principal = OidcSessionAdmission.TryCreate(issuer,
            BoundSuccess() with { Issuer = issuer }, "octocat").ShouldNotBeNull();
        ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim(ReviewViewer.AllReposClaim, "true"));
        return principal;
    }

    private static ClaimsPrincipal GitHubPrincipal() =>
        ReviewSignInService.Principal(new GitHubSignInUser(42, "octocat", null, new Uri(GitHubIssuer)), new ReviewSignInDecision(true, true, []));

    private static ClaimsPrincipal SessionPrincipal(string? issuer, string subject)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, subject), new(ClaimTypes.Name, "octocat") };
        if (issuer is not null)
            claims.Add(new Claim(ReviewViewer.IssuerClaim, issuer));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, ReviewViewer.AuthScheme, ClaimTypes.Name, ClaimTypes.Role));
    }

    private sealed class FakeSignIn(OidcSignInResult result) : IOidcSignIn
    {
        public int CompleteCalls { get; private set; }
        public string? LastCode { get; private set; }

        public Task<OidcAuthorizeResult> BuildAuthorizeAsync(string requestOrigin, string localReturnPath, CancellationToken ct) =>
            Task.FromResult(new OidcAuthorizeResult(null, null, "unused"));

        public Task<OidcSignInResult> CompleteAsync(OidcSignInAttempt attempt, string requestOrigin, string? code, string? state,
            string? error, CancellationToken ct)
        {
            CompleteCalls++;
            LastCode = code;
            return Task.FromResult(result);
        }
    }

    private sealed class FakeProtector(OidcSignInAttempt? attempt) : IOidcAttemptProtector
    {
        public string Protect(OidcSignInAttempt value) => "protected";
        public OidcSignInAttempt? Unprotect(string? payload) => payload is null ? null : attempt;
    }

    private sealed class CountingConsumption(bool answer) : IOidcAttemptConsumption
    {
        public int Calls { get; private set; }

        public bool TryConsume(OidcSignInAttempt attempt)
        {
            Calls++;
            return answer;
        }
    }
}
