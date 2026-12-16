using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public sealed class OidcSignInCoreTests
{
    private const string Authority = "https://idp.example";
    private const string ClientId = "review-ui";
    private const string Secret = "test-client-secret";
    private const string Code = "authorization-code-sentinel";
    private const string Access = "access-token-sentinel";
    private const string Refresh = "refresh-token-sentinel";
    private const string PublicOrigin = "https://review.example.com";
    private const string RequestOrigin = "http://localhost:9";
    private const string Callback = PublicOrigin + "/api/review-auth/callback";
    private const string FallbackCallback = RequestOrigin + "/api/review-auth/callback";
    private const string DiscoveryPath = "/.well-known/openid-configuration";
    private const string KeysPath = "/keys";
    private const string TokenPath = "/token";
    private const int ByteLimit = 262144;
    private static readonly Lazy<RSA> Rsa = new(() => RSA.Create(2048));
    private static readonly Lazy<ECDsa> Ec = new(() => ECDsa.Create(ECCurve.NamedCurves.nistP256));
    private static readonly byte[] HmacKey = new byte[32];

    [Test]
    public async Task Preferred_username_is_mapped_before_it_becomes_the_login()
    {
        using var f = new Provider();
        var result = await f.SignIn(claims => claims["preferred_username"] = " first.last ");
        result.Login.ShouldBe("first-last");
        result.LoginSource.ShouldBe("rule");
        result.Subject.ShouldBe("fixture-subject");
    }

    [Test]
    public async Task Saved_user_login_wins_over_the_claim()
    {
        using var f = new Provider();
        f.Catalog.Set("first.last", "github", "flast");
        var result = await f.SignIn(c => c["preferred_username"] = " first.last ");
        result.Login.ShouldBe("flast");
        result.LoginSource.ShouldBe("user");
        f.Catalog.Reads.ShouldBe(new[] { "first.last" });
    }

    [Test]
    public async Task State_mismatch_does_not_call_the_token_endpoint()
    {
        using var f = new Provider();
        var attempt = await f.Prepare();
        Refuse(await f.Exchange(attempt, state: "another-state"), "state-mismatch");
        f.Count(TokenPath).ShouldBe(0);
        Accept(await f.SignIn());
    }

    [Test]
    public async Task Nonce_mismatch_refuses_the_id_token()
    {
        using var f = new Provider();
        Refuse(await f.SignIn(c => c["nonce"] = "other-nonce"), "nonce-mismatch");
        f.Count(TokenPath).ShouldBe(1);
        Accept(await f.SignIn());
    }

    [Test]
    public async Task Token_post_sends_the_s256_verifier()
    {
        using var f = new Provider();
        var authorize = await f.Authorize();
        var attempt = authorize.Attempt.ShouldNotBeNull();
        var result = await f.Exchange(attempt);
        var form = f.Form();
        var verifier = form["code_verifier"].ToString();
        var advertised = Query(authorize.Location)["code_challenge"].ToString();
        (verifier.Length == 0 ? null : Challenge(verifier)).ShouldBe(advertised);
        verifier.ShouldBe(attempt.CodeVerifier);
        form["grant_type"].ToString().ShouldBe("authorization_code");
        form["code"].ToString().ShouldBe(Code);
        form["client_id"].ToString().ShouldBe(ClientId);
        form["client_secret"].ToString().ShouldBe(Secret);
        form["redirect_uri"].ToString().ShouldBe(Callback);
        f.Requests.Single(r => r.Uri.AbsolutePath == TokenPath).Method.ShouldBe("POST");
        f.Requests.Where(r => r.Uri.AbsolutePath != TokenPath).ShouldNotBeEmpty();
        foreach (var request in f.Requests.Where(r => r.Uri.AbsolutePath != TokenPath))
            request.ToString().ShouldNotContain(Secret);
        Accept(result);
    }

    [Test]
    public async Task Issuer_mismatch_refuses_the_id_token() =>
        await RejectClaim("iss", "https://other.example", "issuer-mismatch");

    [Test]
    public async Task Audience_mismatch_refuses_the_id_token() =>
        await RejectClaim("aud", "other-client", "audience-mismatch");

    [Test]
    public async Task Multi_audience_without_azp_is_refused()
    {
        using var f = new Provider();
        Refuse(await f.SignIn(c => c["aud"] = new[] { ClientId, "other" }), "audience-mismatch");
        Refuse(await f.SignIn(c =>
        {
            c["aud"] = new[] { ClientId, "other" };
            c["azp"] = "other";
        }), "audience-mismatch");
        Accept(await f.SignIn());
    }

    [Test]
    public async Task Bad_signature_refuses_the_id_token()
    {
        using var unrelated = RSA.Create(2048);
        using var f = new Provider();
        Refuse(await f.SignIn(signingKey: unrelated), "signature-invalid");
        f.Count(KeysPath).ShouldBe(1);
        Accept(await f.SignIn());
    }

    [Test]
    public async Task Alg_none_is_refused()
    {
        using var f = new Provider();
        Refuse(await f.SignIn(algorithm: "none"), "signature-invalid");
        Accept(await f.SignIn());
    }

    [Test]
    public async Task Alg_hs256_is_refused()
    {
        using var f = new Provider { Keys = _ => [RsaJwk(), SymmetricJwk()] };
        Refuse(await f.SignIn(algorithm: "HS256", kid: "hmac"), "signature-invalid");
        Refuse(await f.SignIn(algorithm: "RS384"), "signature-invalid");
        Accept(await f.SignIn());
    }

    [Test]
    public async Task Es256_id_token_is_accepted()
    {
        using var f = new Provider { Keys = _ => [EcJwk()] };
        Accept(await f.SignIn(algorithm: "ES256"));
    }

    [Test]
    public async Task Ps256_id_token_is_accepted()
    {
        using var f = new Provider();
        Accept(await f.SignIn(algorithm: "PS256"));
    }

    [Test]
    public async Task Unknown_kid_refreshes_once_and_then_refuses()
    {
        using var f = new Provider();
        var result = await f.SignIn(kid: "unknown");
        f.Count(KeysPath).ShouldBe(2);
        Refuse(result, "signature-invalid");
        Accept(await f.SignIn());
    }

    [Test]
    public async Task Rotated_kid_is_accepted_after_one_refresh()
    {
        using var rotated = RSA.Create(2048);
        using var f = new Provider { Keys = fetch => fetch == 1 ? [RsaJwk()] : [RsaJwk(rotated, "rotated")] };
        Accept(await f.SignIn(kid: "rotated", signingKey: rotated));
        f.Count(KeysPath).ShouldBe(2);
    }

    [Test]
    public async Task Token_expired_past_skew_is_refused()
    {
        using var f = new Provider();
        Refuse(await f.SignIn(c => c["exp"] = f.Now.AddMinutes(-3).ToUnixTimeSeconds()), "lifetime");
        Accept(await f.SignIn());
    }

    [Test]
    public async Task Token_expired_within_skew_is_accepted()
    {
        using var f = new Provider();
        Accept(await f.SignIn(c => c["exp"] = f.Now.AddSeconds(-90).ToUnixTimeSeconds()));
    }

    [Test]
    public async Task Jwks_with_nine_keys_is_refused()
    {
        using var f = new Provider { Keys = _ => [RsaJwk(), .. Enumerable.Range(1, 8).Select(i => RsaJwk(kid: $"key-{i}"))] };
        Refuse(await f.SignIn(), "jwks-bounds");
        f.Count(TokenPath).ShouldBe(0);
        using var valid = new Provider();
        Accept(await valid.SignIn());
    }

    [Test]
    public async Task Discovery_over_256_kib_is_refused()
    {
        using var f = new Provider();
        f.Override(DiscoveryPath, () => Json(f.Padded(DiscoveryPath, ByteLimit + 1)));
        Refuse(await f.SignIn(), "discovery-bounds");
        f.Count(KeysPath).ShouldBe(0);
        f.Count(TokenPath).ShouldBe(0);
    }

    [Test]
    public async Task Discovery_http_failure_fails_closed()
    {
        using var f = new Provider();
        f.Override(DiscoveryPath, () => Json(Secret, HttpStatusCode.ServiceUnavailable));
        Refuse(await f.SignIn(), "idp-unreachable");
        f.Count(KeysPath).ShouldBe(0);
        f.Count(TokenPath).ShouldBe(0);
    }

    [Test]
    public async Task Jwks_http_failure_fails_closed()
    {
        using var f = new Provider();
        f.Override(KeysPath, () => Json(Secret, HttpStatusCode.ServiceUnavailable));
        Refuse(await f.SignIn(), "idp-unreachable");
        f.Count(TokenPath).ShouldBe(0);
    }

    [Test]
    public async Task Discovery_redirect_is_refused()
    {
        using var f = new Provider();
        f.Override(DiscoveryPath, Redirect);
        Refuse(await f.SignIn(), "redirect-refused");
        f.Requests.Select(r => r.Uri.AbsolutePath).ShouldBe(new[] { DiscoveryPath });
    }

    [Test]
    public async Task Redirect_uri_matches_public_base_url_exactly()
    {
        using var f = new Provider();
        var result = await f.Authorize();
        Query(result.Location)["redirect_uri"].ToString().ShouldBe(Callback);
    }

    [Test]
    public void State_cookie_is_httponly_lax_and_secure()
    {
        var cookie = OidcStateCookie.Describe(false, PublicOrigin);
        cookie.HttpOnly.ShouldBeTrue();
        cookie.SameSite.ShouldBe(SameSiteMode.Lax);
        cookie.Secure.ShouldBeTrue();
        cookie.Path.ShouldBe("/api/review-auth");
        cookie.MaxAge.ShouldBe(TimeSpan.FromMinutes(10));
        OidcStateCookie.Describe(true, null).Secure.ShouldBeTrue();
        OidcStateCookie.Describe(false, RequestOrigin).Secure.ShouldBeFalse();
    }

    [Test]
    public async Task Success_result_does_not_contain_the_access_token()
    {
        using var f = new Provider();
        var result = await f.SignIn();
        result.Succeeded.ShouldBeTrue();
        var names = typeof(OidcSignInResult).GetProperties().Select(p => p.Name.ToLowerInvariant());
        names.ShouldNotContain(n => new[] { "token", "secret", "code", "verifier" }.Any(n.Contains));
        foreach (var sentinel in new[] { Access, Refresh, f.RawToken!, Code, Secret, f.LastAttempt!.CodeVerifier })
        {
            result.ToString().ShouldNotContain(sentinel);
            JsonSerializer.Serialize(result).ShouldNotContain(sentinel);
        }
        f.Auth.ClientSecret = Secret;
        var settings = JsonSerializer.Serialize(f.Auth);
        settings.ShouldContain("Review:Secrets:OidcClientSecret");
        settings.ShouldNotContain(Secret);
    }

    [Test]
    public async Task Login_claim_of_184_characters_does_not_call_map()
    {
        using var f = new Provider();
        Refuse(await f.SignIn(c => c["preferred_username"] = new string('a', 184)), "claim-bounds");
        f.Catalog.Reads.ShouldBeEmpty();
        OidcSignInClient.MaxClaimLength.ShouldBe(CurrentUserMiddleware.MaxRecordedProxyNameLength);
        Accept(await f.SignIn());
    }

    [Test]
    public async Task Mapped_login_of_40_characters_is_refused()
    {
        using var f = new Provider();
        f.Catalog.Set("octocat", "github", new string('a', 40));
        Refuse(await f.SignIn(), "login-invalid");
        f.Catalog.Set("octocat", "github", "a--b");
        Refuse(await f.SignIn(), "login-invalid");
        f.Catalog.Set("octocat", "github", new string('a', 39));
        Accept(await f.SignIn(), new string('a', 39));
    }

    [Test]
    public async Task Blank_login_claim_is_refused()
    {
        using var f = new Provider();
        Refuse(await f.SignIn(c => c["preferred_username"] = "   "), "claim-bounds");
        Refuse(await f.SignIn(c =>
        {
            c.Remove("preferred_username");
            c["email"] = "usable@example.test";
        }), "claim-missing");
        f.Catalog.Reads.ShouldBeEmpty();
        Accept(await f.SignIn());
    }

    [Test]
    public async Task Overlong_email_is_dropped_and_login_still_maps()
    {
        using var f = new Provider();
        foreach (var email in new[] { new string('a', 184), "a\nb", "\t" })
        {
            var result = await f.SignIn(c =>
            {
                c["preferred_username"] = "first.last";
                c["name"] = " First Last ";
                c["email"] = email;
            });
            result.Login.ShouldBe("first-last");
            result.Email.ShouldBeNull();
            result.DisplayName.ShouldBe("First Last");
        }
    }

    [Test]
    public void Oidc_session_beats_the_viewer_header()
    {
        var decision = OidcSignInPrecedence.Decide("Oidc", null, "session-user", "header-user");
        decision.Source.ShouldBe("session");
        decision.Login.ShouldBe("session-user");
    }

    [Test]
    public void Unsigned_oidc_request_does_not_become_the_header_viewer()
    {
        foreach (var decision in new[]
        {
            OidcSignInPrecedence.Decide("Oidc", null, null, "header-user"),
            OidcSignInPrecedence.Decide("None", null, "session-user", "header-user"),
        })
        {
            decision.Source.ShouldBe("unsigned");
            decision.Login.ShouldBeNull();
        }
    }

    [Test]
    public void Byoa_key_beats_oidc_session_and_the_header()
    {
        var decision = OidcSignInPrecedence.Decide("Oidc", "key-user", "session-user", "header-user");
        decision.Source.ShouldBe("byoa key");
        decision.Login.ShouldBe("key-user");
    }

    [Test]
    public void Logout_clears_the_session_and_has_no_redirect()
    {
        var result = OidcLogout.Describe();
        result.ClearSession.ShouldBeTrue();
        result.Redirect.ShouldBeNull();
    }

    [Test]
    public void Open_paths_stay_review_auth_version_and_byoa_guides() =>
        OidcRoutes.OpenPaths.ShouldBe(new[] { "/api/review-auth", "/api/version", "/api/byoa/guides", "/api/byoa" });

    [Test]
    public async Task Callback_replaces_any_existing_session()
    {
        using var f = new Provider();
        var result = await f.SignIn();
        result.SessionAction.ShouldBe(OidcSessionAction.Replace);
        result.Login.ShouldBe("octocat");
        typeof(IOidcSignIn).GetMethod(nameof(IOidcSignIn.CompleteAsync))!.GetParameters()
            .ShouldNotContain(p => p.ParameterType == typeof(System.Security.Claims.ClaimsPrincipal));
    }

    [Test]
    public void Http_authority_off_loopback_is_a_configuration_problem()
    {
        Problem(ValidAuth("http://idp.example")).ShouldNotBeNull();
        Problem(ValidAuth("http://127.0.0.1:9")).ShouldBeNull();
        Problem(ValidAuth("http://localhost:9")).ShouldBeNull();
    }

    [Test]
    public void Offline_access_scope_is_rejected()
    {
        var auth = ValidAuth();
        auth.Scopes.Add("offline_access");
        Problem(auth).ShouldNotBeNull();
        Problem(ValidAuth()).ShouldBeNull();
    }

    [Test]
    public void Mode_oidc_without_provider_settings_fails_startup()
    {
        // CARD-2188 S3 activates the mode; without its provider settings it still refuses to start (S3 D-5).
        var auth = new ReviewAuthSettings { Mode = "Oidc" };
        auth.Problem().ShouldBe("Review:Auth:Mode is Oidc but Review:Auth:Authority is not set.");
        ReviewAuthModes.IsKnown(auth.Mode).ShouldBeTrue();
        auth.IsOidc.ShouldBeTrue();
    }

    [Test]
    public void GitHub_without_a_client_id_keeps_its_problem_text() =>
        new ReviewAuthSettings { Mode = "GitHub" }.Problem()
            .ShouldBe("Review:Auth:Mode is GitHub but Review:Auth:ClientId is not set.");

    [Test]
    public void Default_mode_is_none_and_has_no_problem()
    {
        var auth = new ReviewAuthSettings();
        auth.Mode.ShouldBe("None");
        auth.Problem().ShouldBeNull();
    }

    [Test]
    public void Local_return_url_rejects_an_off_site_target()
    {
        foreach (var target in new[] { "https://evil.example", "//evil.example", "/\\evil", "/a\nb" })
            ReviewAuthEndpoints.LocalReturnUrl(target).ShouldBe("/");
        ReviewAuthEndpoints.LocalReturnUrl("/review?q=one").ShouldBe("/review?q=one");
    }

    [Test]
    public async Task Authorize_binds_distinct_attempts_and_required_scopes()
    {
        using var f = new Provider();
        var first = await f.Authorize();
        first.Location.ShouldNotBeNull();
        var second = await f.Authorize();
        second.Location.ShouldNotBeNull();
        var attempt = first.Attempt.ShouldNotBeNull();
        var next = second.Attempt.ShouldNotBeNull();
        foreach (var value in new[] { attempt.State, attempt.Nonce, attempt.CodeVerifier, next.State, next.Nonce, next.CodeVerifier })
        {
            value.ShouldMatch("^[A-Za-z0-9_-]{43}$");
            WebEncoders.Base64UrlDecode(value).Length.ShouldBe(32);
        }
        attempt.State.ShouldNotBe(next.State);
        attempt.Nonce.ShouldNotBe(next.Nonce);
        attempt.CodeVerifier.ShouldNotBe(next.CodeVerifier);
        var query = Query(first.Location);
        query["state"].ToString().ShouldBe(attempt.State);
        query["nonce"].ToString().ShouldBe(attempt.Nonce);
        query["code_challenge"].ToString().ShouldBe(Challenge(attempt.CodeVerifier));
        query["code_challenge_method"].ToString().ShouldBe("S256");
        query["response_type"].ToString().ShouldBe("code");
        query["client_id"].ToString().ShouldBe(ClientId);
        query["scope"].ToString().Split(' ').ShouldBe(new[] { "openid", "profile" });
        query.ContainsKey("client_secret").ShouldBeFalse();
        first.Location.AbsoluteUri.ShouldNotContain(Secret);
        attempt.ReturnPath.ShouldBe("/review?q=1");

        using var custom = new Provider(configure: auth => auth.Scopes = ["groups"]);
        Query((await custom.Authorize()).Location)["scope"].ToString().Split(' ').ShouldBe(new[] { "openid", "groups" });
    }

    [Test]
    public async Task Pkce_mismatch_stops_before_token_post()
    {
        using var f = new Provider();
        var attempt = await f.Prepare();
        Refuse(await f.Exchange(attempt with { CodeVerifier = new string('a', 43) }), "pkce-mismatch");
        f.Count(TokenPath).ShouldBe(0);
        Accept(await f.SignIn());
    }

    [Test]
    public async Task Token_post_uses_the_exact_authorize_redirect_uri()
    {
        using var f = new Provider(publicOrigin: null);
        var authorize = await f.Authorize();
        Query(authorize.Location)["redirect_uri"].ToString().ShouldBe(FallbackCallback);
        var attempt = authorize.Attempt.ShouldNotBeNull();
        Accept(await f.Exchange(attempt));
        f.Form()["redirect_uri"].ToString().ShouldBe(Query(authorize.Location)["redirect_uri"].ToString());
        Refuse(await f.Exchange(attempt with { RedirectUri = Callback }), "configuration");
        f.Count(TokenPath).ShouldBe(1);
    }

    [Test]
    public async Task Discovery_issuer_must_match_configured_authority()
    {
        using var invalid = new Provider { Issuer = "https://foreign.example" };
        Refuse(await invalid.SignIn(c => c["iss"] = invalid.Issuer), "issuer-mismatch");
        invalid.Count(TokenPath).ShouldBe(0);
        using var trailing = new Provider { Issuer = Authority + "/" };
        Accept(await trailing.SignIn(c => c["iss"] = trailing.Issuer));
        Refuse(await trailing.SignIn(), "issuer-mismatch");
    }

    [Test]
    public async Task Advertised_endpoints_must_use_an_allowed_scheme()
    {
        foreach (var (field, uri) in new[]
        {
            ("authorization_endpoint", "/relative"),
            ("jwks_uri", "http://other.example/keys"),
            ("token_endpoint", "file:///token"),
            ("token_endpoint", "http://127.0.0.1:9/token"),
        })
        {
            using var f = new Provider();
            f.Metadata[field] = uri;
            var authorize = await f.Authorize();
            authorize.Reason.ShouldBe("configuration", field);
            authorize.Location.ShouldBeNull();
            Refuse(await f.SignIn(), "configuration");
            f.Requests.All(r => r.Uri.AbsolutePath == DiscoveryPath).ShouldBeTrue();
        }
        using var loopback = new Provider(configure: a => a.Authority = "http://127.0.0.1:9");
        (await loopback.Authorize()).Location.ShouldNotBeNull();
        Accept(await loopback.SignIn());
    }

    [Test]
    public async Task Redirects_are_refused_at_jwks_and_token_boundaries()
    {
        foreach (var path in new[] { KeysPath, TokenPath })
        {
            using var f = new Provider();
            f.Override(path, Redirect);
            Refuse(await f.SignIn(), "redirect-refused");
            f.Count(path).ShouldBe(1);
            f.Count("/forbidden").ShouldBe(0);
            f.Requests.Last().Uri.AbsolutePath.ShouldBe(path);
        }
    }

    [Test]
    public async Task Streaming_body_limits_cover_discovery_jwks_and_token()
    {
        foreach (var (path, reason) in new[]
        {
            (DiscoveryPath, "discovery-bounds"), (KeysPath, "jwks-bounds"), (TokenPath, "idp-unreachable"),
        })
        {
            foreach (var extra in new[] { 0, 33 })
            {
                using var f = new Provider();
                ChunkStream? stream = null;
                f.Override(path, () =>
                {
                    stream = new ChunkStream(Encoding.UTF8.GetBytes(f.Padded(path, ByteLimit + extra)));
                    return Streamed(stream);
                });

                var result = await f.SignIn();
                if (extra == 0)
                    Accept(result);
                else
                {
                    Refuse(result, reason);
                    f.Requests.Last().Uri.AbsolutePath.ShouldBe(path);
                }
                stream.ShouldNotBeNull();
                stream.BytesRead.ShouldBe(ByteLimit + (extra == 0 ? 0 : 1));
                stream.Disposed.ShouldBeTrue();
            }
        }
    }

    [Test]
    public async Task Provider_deadlines_cancel_all_three_requests()
    {
        OidcSignInClient.HttpTimeout.ShouldBe(TimeSpan.FromSeconds(10));
        foreach (var path in new[] { DiscoveryPath, KeysPath, TokenPath })
        foreach (var readBody in new[] { false, true })
        foreach (var cancelCaller in new[] { false, true })
        {
            using var f = new Provider();
            using var cancellation = new CancellationTokenSource();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.WaitAt(path, readBody, entered, observed);
            var signIn = f.SignIn(ct: cancellation.Token);
            try
            {
                await Task.WhenAny(entered.Task, signIn);
                entered.Task.IsCompletedSuccessfully.ShouldBeTrue(path);
                if (cancelCaller)
                    cancellation.Cancel();
                else
                {
                    f.Clock.Advance(TimeSpan.FromSeconds(9));
                    observed.Task.IsCompleted.ShouldBeFalse(path);
                    signIn.IsCompleted.ShouldBeFalse(path);
                    f.Clock.Advance(TimeSpan.FromSeconds(1));
                }
                observed.Task.IsCompletedSuccessfully.ShouldBeTrue(path);
                Refuse(await signIn, cancelCaller ? "cancelled" : "idp-unreachable");
                f.Requests.Last().Uri.AbsolutePath.ShouldBe(path);
            }
            finally
            {
                // Release the fixture even if an assertion finds that cancellation never reached it.
                cancellation.Cancel();
                observed.TrySetCanceled();
                await signIn;
            }
        }
    }

    [Test]
    public async Task Required_lifetime_claims_and_future_nbf_are_checked()
    {
        using var f = new Provider();
        Refuse(await f.SignIn(c => c.Remove("exp")), "lifetime");
        Refuse(await f.SignIn(c => c["nbf"] = f.Now.AddMinutes(3).ToUnixTimeSeconds()), "lifetime");
        Accept(await f.SignIn(c => c["nbf"] = f.Now.AddSeconds(90).ToUnixTimeSeconds()));
    }

    [Test]
    public async Task Key_usage_and_missing_key_id_hold_the_boundary()
    {
        using var enc = new Provider { Keys = _ => [RsaJwk(use: "enc")] };
        Refuse(await enc.SignIn(), "signature-invalid");
        using var unique = new Provider();
        Accept(await unique.SignIn(kid: null));
        using var other = RSA.Create(2048);
        using var multiple = new Provider { Keys = _ => [RsaJwk(), RsaJwk(other, "other")] };
        Refuse(await multiple.SignIn(kid: null), "signature-invalid");
        multiple.Count(KeysPath).ShouldBe(1);
    }

    [Test]
    public async Task Provider_errors_fail_closed_without_revealing_payloads()
    {
        using var f = new Provider();
        var attempt = await f.Prepare();
        Refuse(await f.Exchange(attempt, error: Secret + Code), "cancelled");
        Refuse(await f.Exchange(attempt, code: null), "cancelled");
        f.Count(TokenPath).ShouldBe(0);
        foreach (Func<HttpResponseMessage> reply in new Func<HttpResponseMessage>[]
        {
            () => Json(Secret, HttpStatusCode.BadRequest),
            () => Json(Secret),
            () => Json(JsonSerializer.Serialize(new { access_token = Access })),
            () => throw new HttpRequestException(Secret + Access + Code),
        })
        {
            f.Override(TokenPath, reply);
            Refuse(await f.SignIn(), "idp-unreachable");
        }
        f.Count(TokenPath).ShouldBe(4);
        f.Requests.All(r => r.Uri.Host == "idp.example").ShouldBeTrue();
    }

    [Test]
    public async Task Subject_is_required_and_bounded()
    {
        using var f = new Provider();
        Refuse(await f.SignIn(c => c.Remove("sub")), "claim-missing");
        foreach (var sub in new[] { "   ", new string('a', 184) })
            Refuse(await f.SignIn(c => c["sub"] = sub), "claim-bounds");
        var result = await f.SignIn(c => c["sub"] = " accepted-subject ");
        Accept(result);
        result.Subject.ShouldBe("accepted-subject");
        result.Issuer.ShouldBe(Authority);
    }

    [Test]
    public async Task Email_and_display_claims_cannot_choose_the_login()
    {
        using var f = new Provider(configure: a => a.LoginClaim = "review_identity");
        foreach (var verified in new[] { false, true })
        {
            void SetMetadata(Dictionary<string, object> c)
            {
                c["name"] = " Display Name ";
                c["email"] = " alias@example.test ";
                c["email_verified"] = verified;
            }
            var result = await f.SignIn(c => { SetMetadata(c); c["review_identity"] = " first.last "; });
            Accept(result, "first-last");
            result.LoginSource.ShouldBe("rule");
            result.DisplayName.ShouldBe("Display Name");
            result.Email.ShouldBe("alias@example.test");
            Refuse(await f.SignIn(SetMetadata), "claim-missing");
        }
        f.Catalog.Reads.ShouldBe(new[] { "first.last", "first.last" });
    }

    [Test]
    public async Task Configuration_rejects_invalid_inputs_and_callback_origins()
    {
        foreach (var authority in new[] { "relative", "ftp://idp.example", "https://user@idp.example",
                     Authority + "?x=1", Authority + "#fragment" })
            Problem(ValidAuth(authority)).ShouldNotBeNull(authority);
        Problem(ValidAuth(), secret: null).ShouldNotBeNull();
        Problem(ValidAuth(), redirect: RequestOrigin).ShouldNotBeNull();
        var auth = ValidAuth();
        auth.ClientId = " ";
        Problem(auth).ShouldNotBeNull();
        auth.ClientId = ClientId;
        auth.LoginClaim = "";
        Problem(auth).ShouldNotBeNull();
        auth.LoginClaim = "email";
        Problem(auth).ShouldNotBeNull();
        foreach (var scope in new[] { "bad scope", "bad\tscope" })
        {
            auth.LoginClaim = "preferred_username";
            auth.Scopes = [scope];
            Problem(auth).ShouldNotBeNull();
        }
        Problem(ValidAuth()).ShouldBeNull();
        foreach (var origin in new[] { null, PublicOrigin + "/path", PublicOrigin + "/a/..", PublicOrigin + "?x=1",
                     PublicOrigin + "#f", "https://user@review.example.com" })
        {
            using var f = new Provider(publicOrigin: origin);
            Query((await f.Authorize()).Location)["redirect_uri"].ToString().ShouldBe(FallbackCallback);
        }
    }

    [Test]
    public async Task Failed_metadata_is_not_reused_as_success()
    {
        using var f = new Provider();
        f.Override(DiscoveryPath, () => Json("bad", HttpStatusCode.ServiceUnavailable));
        Refuse(await f.SignIn(), "idp-unreachable");
        f.Count(DiscoveryPath).ShouldBe(1);
        f.Count(TokenPath).ShouldBe(0);
        f.RemoveOverride(DiscoveryPath);
        f.Clock.Advance(TimeSpan.FromMinutes(5));
        Accept(await f.SignIn());
        Accept(await f.SignIn());
        f.Count(DiscoveryPath).ShouldBe(2);
        f.Count(KeysPath).ShouldBe(1);

        using var restarted = new Provider(configure: a => a.Authority = "https://second.example");
        var result = await restarted.SignIn();
        Accept(result);
        result.Issuer.ShouldBe("https://second.example");
        restarted.Count(DiscoveryPath).ShouldBe(1);
        restarted.Count(KeysPath).ShouldBe(1);
    }

    [Test]
    public async Task Metadata_refresh_cadence_is_bounded()
    {
        OidcSignInClient.MinimumRefreshInterval.ShouldBe(TimeSpan.FromMinutes(5));
        OidcSignInClient.AutomaticRefreshInterval.ShouldBe(TimeSpan.FromHours(1));
        using var f = new Provider();
        Accept(await f.SignIn());
        f.Clock.Advance(TimeSpan.FromMinutes(59));
        Accept(await f.SignIn());
        f.Count(DiscoveryPath).ShouldBe(1);
        f.Count(KeysPath).ShouldBe(1);
        f.Clock.Advance(TimeSpan.FromMinutes(1));
        Accept(await f.SignIn());
        f.Count(DiscoveryPath).ShouldBe(2);
        f.Count(KeysPath).ShouldBe(2);

        using var unavailable = new Provider();
        unavailable.Override(DiscoveryPath, () => Json("unavailable", HttpStatusCode.ServiceUnavailable));
        Refuse(await unavailable.SignIn(), "idp-unreachable");
        unavailable.RemoveOverride(DiscoveryPath);
        unavailable.Clock.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        Refuse(await unavailable.SignIn(), "idp-unreachable");
        unavailable.Count(DiscoveryPath).ShouldBe(1);
        unavailable.Clock.Advance(TimeSpan.FromSeconds(1));
        Accept(await unavailable.SignIn());
        unavailable.Count(DiscoveryPath).ShouldBe(2);
    }

    [Test]
    public async Task State_and_token_from_other_attempts_fail_binding()
    {
        using var f = new Provider();
        var first = await f.Authorize();
        first.Attempt.ShouldNotBeNull();
        var next = (await f.Authorize()).Attempt.ShouldNotBeNull();
        Accept(await f.Exchange(first.Attempt));
        Accept(await f.Exchange(next));
        Refuse(await f.Exchange(first.Attempt, state: next.State), "state-mismatch");
        f.Count(TokenPath).ShouldBe(2);
        Refuse(await f.Exchange(first.Attempt, claims: c => c["nonce"] = next.Nonce), "nonce-mismatch");
        f.Count(TokenPath).ShouldBe(3);
    }

    [Test]
    public async Task Multi_audience_with_matching_azp_is_accepted()
    {
        using var f = new Provider();
        Accept(await f.SignIn(c => { c["aud"] = new[] { ClientId, "other" }; c["azp"] = ClientId; }));
        Refuse(await f.SignIn(c => { c["aud"] = new[] { "other" }; c["azp"] = ClientId; }), "audience-mismatch");
    }

    private static async Task RejectClaim(string claim, string value, string reason)
    {
        using var f = new Provider();
        Refuse(await f.SignIn(c => c[claim] = value), reason);
        f.Count(TokenPath).ShouldBe(1);
        Accept(await f.SignIn());
    }

    private static void Accept(OidcSignInResult result, string login = "octocat")
    {
        result.Login.ShouldBe(login);
        result.Succeeded.ShouldBeTrue();
        result.Reason.ShouldBeNull();
        result.SessionAction.ShouldBe(OidcSessionAction.Replace);
    }

    private static void Refuse(OidcSignInResult result, string reason)
    {
        result.Reason.ShouldBe(reason);
        result.Succeeded.ShouldBeFalse();
        result.Login.ShouldBeNull();
        result.SessionAction.ShouldBe(OidcSessionAction.Keep);
        foreach (var sentinel in new[] { Secret, Code, Access, Refresh })
            result.ToString().ShouldNotContain(sentinel);
    }

    private static ReviewAuthSettings ValidAuth(string authority = Authority) =>
        new() { Mode = "Oidc", Authority = authority, ClientId = ClientId };

    private static string? Problem(ReviewAuthSettings auth, string? secret = Secret, string redirect = Callback) =>
        OidcConfigurationProblem.Check(auth, secret, PublicOrigin, RequestOrigin, redirect);

    private static string Challenge(string verifier) =>
        WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    private static IQueryCollection Query(Uri? uri) => new QueryCollection(QueryHelpers.ParseQuery(uri?.Query));

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Redirect() =>
        new(HttpStatusCode.Redirect) { Headers = { Location = new Uri(Authority + "/forbidden") } };

    private static HttpResponseMessage Streamed(Stream stream) =>
        new(HttpStatusCode.OK) { Content = new StreamContent(stream) };

    private static object RsaJwk(RSA? rsa = null, string kid = "rsa", string use = "sig")
    {
        var key = rsa ?? Rsa.Value;
        RSAParameters p;
        lock (key)
            p = key.ExportParameters(false);
        return new { kty = "RSA", kid, use, n = WebEncoders.Base64UrlEncode(p.Modulus!), e = WebEncoders.Base64UrlEncode(p.Exponent!) };
    }

    private static object EcJwk()
    {
        ECParameters p;
        lock (Ec.Value)
            p = Ec.Value.ExportParameters(false);
        return new { kty = "EC", kid = "rsa", use = "sig", crv = "P-256",
            x = WebEncoders.Base64UrlEncode(p.Q.X!), y = WebEncoders.Base64UrlEncode(p.Q.Y!) };
    }

    private static object SymmetricJwk() =>
        new { kty = "oct", kid = "hmac", use = "sig", k = WebEncoders.Base64UrlEncode(HmacKey) };

    // Build the fixture JWT independently from the production JWT library.
    private static string Sign(Dictionary<string, object> claims, string algorithm, string? kid, RSA? signingKey)
    {
        var protectedHeader = new Dictionary<string, string> { ["alg"] = algorithm, ["typ"] = "JWT" };
        if (kid is not null)
            protectedHeader["kid"] = kid;
        var input = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(protectedHeader)) + "." +
                    WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(claims));
        var bytes = Encoding.ASCII.GetBytes(input);
        if (algorithm == "none")
            return input + ".";
        var rsa = signingKey ?? Rsa.Value;
        byte[] signature;
        if (algorithm == "ES256")
        {
            lock (Ec.Value)
                signature = Ec.Value.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        else if (algorithm == "HS256")
        {
            signature = HMACSHA256.HashData(HmacKey, bytes);
        }
        else
        {
            lock (rsa)
                signature = rsa.SignData(bytes, algorithm == "RS384" ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA256,
                    algorithm == "PS256" ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1);
        }
        return input + "." + WebEncoders.Base64UrlEncode(signature);
    }

    private sealed class Provider : IDisposable
    {
        private readonly OidcSignInClient _client;
        private readonly Dictionary<string, Func<CancellationToken, Task<HttpResponseMessage>>> _overrides = new();
        private readonly string _callback;
        public ReviewAuthSettings Auth { get; }
        public RecordingCatalog Catalog { get; } = new();
        public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);
        public DateTimeOffset Now => Clock.GetUtcNow();
        public string Issuer { get; set; }
        public Dictionary<string, string> Metadata { get; }
        public Func<int, object[]> Keys { get; init; } = _ => [RsaJwk()];
        public List<RecordedRequest> Requests { get; } = [];
        public OidcSignInAttempt? LastAttempt { get; private set; }
        public string? RawToken { get; private set; }

        public Provider(Action<ReviewAuthSettings>? configure = null, string? publicOrigin = PublicOrigin)
        {
            Auth = ValidAuth();
            configure?.Invoke(Auth);
            Issuer = Auth.Authority!;
            Metadata = new()
            {
                ["authorization_endpoint"] = Issuer + "/authorize",
                ["jwks_uri"] = Issuer + KeysPath,
                ["token_endpoint"] = Issuer + TokenPath,
            };
            _callback = publicOrigin == PublicOrigin ? Callback : FallbackCallback;
            var settings = new ReviewSettings();
            settings.Identity.Rule = new ReviewIdentityRule { Replace = { ["."] = "-" } };
            var mapper = new ReviewIdentityMapper(new Monitor(settings), NullLogger<ReviewIdentityMapper>.Instance, catalog: Catalog);
            _client = new OidcSignInClient(Auth, Secret, publicOrigin, mapper, Clock, new Handler(this));
        }

        public Task<OidcAuthorizeResult> Authorize() =>
            _client.BuildAuthorizeAsync(RequestOrigin, ReviewAuthEndpoints.LocalReturnUrl("/review?q=1"), CancellationToken.None);

        // An independently constructed callback can exercise Complete even on the deliberately red authorize stub.
        public Task<OidcSignInAttempt> Prepare() =>
            Task.FromResult(new OidcSignInAttempt("fixture-state", "fixture-nonce", new string('v', 43),
                Challenge(new string('v', 43)), _callback, "/review?q=1"));

        public async Task<OidcSignInResult> SignIn(Action<Dictionary<string, object>>? claims = null, string algorithm = "RS256",
            string? kid = "rsa", RSA? signingKey = null, CancellationToken ct = default) =>
            await Exchange(await Prepare(), claims: claims, algorithm: algorithm, kid: kid, signingKey: signingKey, ct: ct);

        public Task<OidcSignInResult> Exchange(OidcSignInAttempt attempt, string? state = null, string? code = Code,
            string? error = null, Action<Dictionary<string, object>>? claims = null, string algorithm = "RS256",
            string? kid = "rsa", RSA? signingKey = null, CancellationToken ct = default)
        {
            LastAttempt = attempt;
            var body = new Dictionary<string, object>
            {
                ["iss"] = Auth.Authority!, ["sub"] = "fixture-subject", ["aud"] = ClientId,
                ["nonce"] = attempt.Nonce, ["preferred_username"] = "octocat",
                ["iat"] = Now.AddMinutes(-10).ToUnixTimeSeconds(), ["exp"] = Now.AddMinutes(5).ToUnixTimeSeconds(),
            };
            claims?.Invoke(body);
            RawToken = Sign(body, algorithm, kid, signingKey);
            return _client.CompleteAsync(attempt, RequestOrigin, code, state ?? attempt.State, error, ct);
        }

        public int Count(string path) => Requests.Count(r => r.Uri.AbsolutePath == path);
        public IQueryCollection Form() =>
            new QueryCollection(QueryHelpers.ParseQuery(Requests.LastOrDefault(r => r.Uri.AbsolutePath == TokenPath)?.Form));

        public void Override(string path, Func<HttpResponseMessage> reply) => _overrides[path] = _ => Task.FromResult(reply());
        public void RemoveOverride(string path) => _overrides.Remove(path);

        public void WaitAt(string path, bool readBody, TaskCompletionSource entered, TaskCompletionSource observed)
        {
            if (readBody)
            {
                Override(path, () => Streamed(new WaitingStream(entered, observed)));
                return;
            }
            _overrides[path] = async ct =>
            {
                await Wait(entered, observed, ct);
                return Json("");
            };
        }

        public string Padded(string path, int length)
        {
            var json = Body(path);
            return json + new string(' ', length - Encoding.UTF8.GetByteCount(json));
        }

        private string Body(string path) => path switch
        {
            DiscoveryPath => JsonSerializer.Serialize(new Dictionary<string, string>(Metadata) { ["issuer"] = Issuer }),
            KeysPath => JsonSerializer.Serialize(new { keys = Keys(Count(KeysPath)) }),
            TokenPath => JsonSerializer.Serialize(new { id_token = RawToken, access_token = Access, refresh_token = Refresh }),
            _ => throw new InvalidOperationException("Unexpected fixture endpoint."),
        };

        public void Dispose() => _client.Dispose();

        private sealed class Handler(Provider owner) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var uri = request.RequestUri!;
                var form = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
                owner.Requests.Add(new(uri, request.Method.Method, request.Headers.ToString(), form));
                var response = owner._overrides.TryGetValue(uri.AbsolutePath, out var reply)
                    ? await reply(cancellationToken)
                    : Json(owner.Body(uri.AbsolutePath));
                response.RequestMessage = request;
                return response;
            }
        }
    }

    private sealed record RecordedRequest(Uri Uri, string Method, string Headers, string? Form);

    private sealed class Monitor(ReviewSettings value) : IOptionsMonitor<ReviewSettings>
    {
        public ReviewSettings CurrentValue => value;
        public ReviewSettings Get(string? name) => value;
        public IDisposable? OnChange(Action<ReviewSettings, string?> listener) => null;
    }

    private sealed class RecordingCatalog : IReviewViewerIdentityCatalog
    {
        private readonly Dictionary<(string Identity, string Host), string> _saved = new();
        public List<string> Reads { get; } = [];
        public bool TryGet(string identity, string host, out string login)
        {
            Reads.Add(identity);
            return _saved.TryGetValue((identity, host), out login!);
        }

        public IReadOnlyList<string> FindByLogin(string login, string host) =>
            _saved.Where(entry => string.Equals(entry.Key.Host, host, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(entry.Value)
                    && string.Equals(entry.Value.Trim(), login, StringComparison.OrdinalIgnoreCase))
                .Select(entry => entry.Key.Identity)
                .Order(StringComparer.Ordinal)
                .ToArray();

        public void Set(string identity, string host, string login) => _saved[(identity, host)] = login;
        public void Remove(string identity, string host) => _saved.Remove((identity, host));
    }

    private abstract class FixtureStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
    }

    private sealed class ChunkStream(byte[] bytes) : FixtureStream
    {
        public int BytesRead { get; private set; }
        public bool Disposed { get; private set; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(Math.Min(4093, buffer.Length), bytes.Length - BytesRead);
            bytes.AsMemory(BytesRead, count).CopyTo(buffer);
            BytesRead += count;
            return ValueTask.FromResult(count);
        }
        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class WaitingStream(TaskCompletionSource entered, TaskCompletionSource observed) : FixtureStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Wait(entered, observed, cancellationToken);
            return 0;
        }
    }

    private static async Task Wait(TaskCompletionSource entered, TaskCompletionSource observed, CancellationToken ct)
    {
        using var registration = ct.Register(() => observed.TrySetResult());
        entered.TrySetResult();
        await observed.Task;
        ct.ThrowIfCancellationRequested();
    }
}
