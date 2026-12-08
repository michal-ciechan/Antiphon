using System.Text;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// GitHub #208: BYOA behind an authenticating gateway. Which set-up the drawer names (A key pass-through, B device flow,
/// C server-issued token), where the opt-in credential comes from (never the forwarded token unless the operator allows
/// it), the Envoy snippet for set-up A, and reading a token response. Every token here is a fake built in the test.
/// </summary>
[Category("Unit")]
public sealed class ByoaGatewayTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);

    /// <summary>An unsigned, fake JWT: header.payload.signature, base64url.</summary>
    internal static string FakeJwt(string payloadJson) =>
        $"{B64("{\"alg\":\"none\"}")}.{B64(payloadJson)}.fake-signature";

    private static string B64(string text) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [Test]
    public void Setup_names_A_B_or_C_behind_a_header_identity_gateway_and_nothing_elsewhere()
    {
        const string gw = ByoaAuth.Modes.HeaderIdentity;
        ByoaGateway.Setup(gw, new ByoaGatewaySettings { PassesApiKeyHeader = true, TokenCommand = "mint" }, true).ShouldBe("A");
        ByoaGateway.Setup(gw, new ByoaGatewaySettings { TokenCommand = "mint", DeviceFlowCommand = "dev" }, false).ShouldBe("C");
        ByoaGateway.Setup(gw, new ByoaGatewaySettings { AllowForwardedToken = true, DeviceFlowCommand = "dev" }, true).ShouldBe("C");
        // Echoing is allowed but nothing was forwarded: the device flow is what is left.
        ByoaGateway.Setup(gw, new ByoaGatewaySettings { AllowForwardedToken = true, DeviceFlowCommand = "dev" }, false).ShouldBe("B");
        ByoaGateway.Setup(gw, new ByoaGatewaySettings(), true).ShouldBeNull();
        ByoaGateway.Setup(ByoaAuth.Modes.Direct, new ByoaGatewaySettings { PassesApiKeyHeader = true }, true).ShouldBeNull();
    }

    [Test]
    public void Credential_source_prefers_a_key_then_the_command_then_the_exchange_and_echoes_only_when_allowed()
    {
        var exchange = new ByoaTokenExchangeSettings { Endpoint = "https://idp.example.test/token", ClientId = "antiphon" };
        ByoaGateway.CredentialSource(true, new ByoaGatewaySettings { TokenCommand = "mint" }, true).ShouldBe(ByoaGateway.Sources.OneOffKey);
        ByoaGateway.CredentialSource(false, new ByoaGatewaySettings { TokenCommand = "mint", TokenExchange = exchange }, true)
            .ShouldBe(ByoaGateway.Sources.TokenCommand);
        ByoaGateway.CredentialSource(false, new ByoaGatewaySettings { TokenExchange = exchange, AllowForwardedToken = true }, true)
            .ShouldBe(ByoaGateway.Sources.TokenExchange);
        // An exchange needs a forwarded token to exchange.
        ByoaGateway.CredentialSource(false, new ByoaGatewaySettings { TokenExchange = exchange }, false).ShouldBeNull();
        ByoaGateway.CredentialSource(false, new ByoaGatewaySettings { AllowForwardedToken = true }, true).ShouldBe(ByoaGateway.Sources.ForwardedToken);
        // Off by default: a forwarded token alone is never echoed.
        ByoaGateway.CredentialSource(false, new ByoaGatewaySettings(), true).ShouldBeNull();
    }

    [Test]
    public void The_envoy_snippet_matches_the_key_header_and_strips_client_sent_identity_headers()
    {
        var snippet = ByoaGateway.EnvoyKeyPassThroughSnippet("X-Corp-User", "antiphon.corp.test");
        snippet.ShouldContain("kind: HTTPRoute");
        snippet.ShouldContain("name: x-antiphon-api-key");
        snippet.ShouldContain("^byoa_.+");
        snippet.ShouldContain("- antiphon.corp.test");
        snippet.ShouldContain("- X-Corp-User");
        snippet.ShouldContain("- Authorization");
        snippet.ShouldContain("PassesApiKeyHeader");
        snippet.ShouldContain("SecurityPolicy");
    }

    [Test]
    public void A_jwt_expiry_and_scope_are_read_without_validation_and_anything_else_is_null()
    {
        var exp = Now.AddMinutes(45).ToUnixTimeSeconds();
        var jwt = FakeJwt($"{{\"exp\":{exp},\"scope\":\"antiphon.read\"}}");
        ByoaGateway.JwtExpiry(jwt).ShouldBe(DateTimeOffset.FromUnixTimeSeconds(exp));
        ByoaGateway.JwtScope(jwt).ShouldBe("antiphon.read");
        ByoaGateway.JwtScope(FakeJwt("{\"scp\":[\"a\",\"b\"]}")).ShouldBe("a b");
        ByoaGateway.JwtExpiry("not-a-jwt").ShouldBeNull();
        ByoaGateway.JwtExpiry("a.%%%.c").ShouldBeNull();
        ByoaGateway.JwtExpiry(FakeJwt("[1,2]")).ShouldBeNull();
        ByoaGateway.JwtExpiry(null).ShouldBeNull();
    }

    [Test]
    public void A_token_response_is_json_or_a_bare_token_and_its_record_never_prints_the_token()
    {
        var json = ByoaGateway.ParseTokenResponse("{\"access_token\":\"fake-exchanged\",\"expires_in\":900,\"scope\":\"antiphon.read\"}", Now)!;
        json.Token.ShouldBe("fake-exchanged");
        json.ExpiresAt.ShouldBe(Now.AddSeconds(900));
        json.Scope.ShouldBe("antiphon.read");
        json.ToString().ShouldNotContain("fake-exchanged");

        var exp = Now.AddMinutes(10).ToUnixTimeSeconds();
        var bare = ByoaGateway.ParseTokenResponse("  " + FakeJwt($"{{\"exp\":{exp}}}") + "\n", Now)!;
        bare.ExpiresAt.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(exp));
        bare.Scope.ShouldBeNull();

        ByoaGateway.ParseTokenResponse("", Now).ShouldBeNull();
        ByoaGateway.ParseTokenResponse("two words", Now).ShouldBeNull();
        ByoaGateway.ParseTokenResponse("{\"error\":\"invalid_grant\"}", Now).ShouldBeNull();
        ByoaGateway.ParseTokenResponse("{not json", Now).ShouldBeNull();
    }

    [Test]
    public void Gateway_settings_problems_name_a_bad_exchange_endpoint_a_missing_client_and_a_bad_timeout()
    {
        new ByoaSettings().Problems().ShouldBeEmpty();
        var bad = new ByoaSettings
        {
            Gateway = new ByoaGatewaySettings
            {
                TokenCommandTimeoutSeconds = 0,
                TokenExchange = new ByoaTokenExchangeSettings { Endpoint = "idp/token" },
            },
        };
        var problems = bad.Problems();
        problems.ShouldContain(p => p.Contains("TokenCommandTimeoutSeconds"));
        problems.ShouldContain(p => p.Contains("TokenExchange:Endpoint"));
        problems.ShouldContain(p => p.Contains("TokenExchange:ClientId"));
    }
}
