using System.Security.Claims;
using Antiphon.Server.Api.Byoa;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.AspNetCore.Http;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Byoa;

/// <summary>
/// GitHub #133, without a server: where a request's key is read from (<c>X-Antiphon-Api-Key</c> or
/// <c>Authorization: Bearer byoa_...</c>, never an identity-provider bearer token), the key id a key principal's review
/// viewer carries, the "via BYOA" attribution on the code host, and the guide search.
/// </summary>
[Category("Unit")]
public sealed class ByoaBearerAndHistoryTests
{
    private const string Key = "byoa_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    [Test]
    public void No_key_header_and_no_bearer_key_is_not_a_key_request()
    {
        var presented = ByoaRequest.ReadKey(Request());
        presented.Present.ShouldBeFalse();
        presented.Key.ShouldBeNull();
    }

    [Test]
    public void The_key_header_and_a_bearer_key_are_read_alike()
    {
        ByoaRequest.ReadKey(Request(keyHeader: [Key])).ShouldBe(PresentedByoaKey.Of(Key));
        ByoaRequest.ReadKey(Request(authorization: ["Bearer " + Key])).ShouldBe(PresentedByoaKey.Of(Key));
        ByoaRequest.ReadKey(Request(authorization: ["bearer   " + Key + " "])).ShouldBe(PresentedByoaKey.Of(Key));
    }

    [Test]
    public void A_bearer_token_that_is_not_a_byoa_key_is_left_to_the_gateway()
    {
        ByoaRequest.ReadKey(Request(authorization: ["Bearer eyJhbGciOiJSUzI1NiJ9.payload.signature"])).Present.ShouldBeFalse();
        ByoaRequest.ReadKey(Request(authorization: ["Basic " + Key])).Present.ShouldBeFalse();
        ByoaRequest.ReadKey(Request(authorization: ["Bearer"])).Present.ShouldBeFalse();
        ByoaRequest.ReadKey(Request(authorization: ["Bearerbyoa_x"])).Present.ShouldBeFalse();
    }

    [Test]
    public void A_malformed_bearer_key_is_still_a_key_request_so_it_is_refused_not_ignored()
    {
        var presented = ByoaRequest.ReadKey(Request(authorization: ["Bearer byoa_short"]));
        presented.Present.ShouldBeTrue();
        presented.Key.ShouldBe("byoa_short");
    }

    [Test]
    public void Both_headers_or_two_keys_are_refused_rather_than_one_picked()
    {
        var both = ByoaRequest.ReadKey(Request(keyHeader: [Key], authorization: ["Bearer " + Key]));
        both.Present.ShouldBeTrue();
        both.Key.ShouldBeNull();
        both.Error.ShouldNotBeNull();

        var twoBearers = ByoaRequest.ReadKey(Request(authorization: ["Bearer " + Key, "Bearer " + Key]));
        twoBearers.Key.ShouldBeNull();
        twoBearers.Error.ShouldNotBeNull();

        var twoHeaders = ByoaRequest.ReadKey(Request(keyHeader: [Key, Key]));
        twoHeaders.Key.ShouldBeNull();
        twoHeaders.Error.ShouldNotBeNull();
    }

    [Test]
    public void A_key_principal_gives_a_viewer_that_carries_the_key_id()
    {
        var keyId = Guid.NewGuid();
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, "alice"),
            new Claim(ByoaAuth.KeyIdClaim, keyId.ToString("D")),
            new Claim(ReviewViewer.AllReposClaim, "true"),
        ], ByoaAuth.Scheme, ClaimTypes.Name, ClaimTypes.Role));

        var viewer = ReviewViewer.Resolve(new ReviewSettings(), null, "fallback", principal);
        viewer.Login.ShouldBe("alice");
        viewer.ByoaKeyId.ShouldBe(keyId);

        ReviewViewer.Resolve(new ReviewSettings(), null, "fallback").ByoaKeyId.ShouldBeNull();
    }

    [Test]
    public void A_reply_for_a_response_made_with_a_key_says_via_byoa()
    {
        var direct = new ReviewFindingEvent { Action = ReviewFindingAction.WillFix, ActorLogin = "alice", ActorDisplayName = "Alice" };
        ReviewFindingSync.ReplyText(direct).ShouldBe("Alice will fix this.");

        var viaKey = new ReviewFindingEvent
        {
            Action = ReviewFindingAction.WillFix, ActorLogin = "alice", ActorDisplayName = "Alice", ViaByoaKeyId = Guid.NewGuid(),
        };
        ReviewFindingSync.ReplyText(viaKey).ShouldBe("Alice via BYOA will fix this.");
    }

    [Test]
    public void Guide_search_finds_actions_by_every_word_and_fills_the_address()
    {
        var hits = ByoaGuides.Search("decide gate", "https://antiphon.example/");
        var hit = hits.ShouldHaveSingleItem();
        hit.Guide.Area.ShouldBe("reviews");
        hit.Scope.ShouldBe(ByoaScopes.ReviewsApprove);
        hit.Request.ShouldBe("POST https://antiphon.example/api/review-gates/{id}/decision");

        ByoaGuides.Search("TRANSCRIPT", "https://antiphon.example").ShouldContain(h => h.Guide.Area == "cards-and-agents");
        ByoaGuides.Search("decide nonsense-word", "https://antiphon.example").ShouldBeEmpty();
        ByoaGuides.Search("  ", "https://antiphon.example").ShouldBeEmpty();
    }

    [Test]
    public void Guide_search_finds_the_run_analysis_and_eval_routes_with_their_parameters()
    {
        // GitHub #167: traces, transcripts, artifacts, node outputs and the eval trace diff and artifacts are in the guides.
        const string root = "https://antiphon.example";
        var trace = ByoaGuides.Search("trace", root).Select(h => h.Request).ToList();
        trace.ShouldContain("GET https://antiphon.example/api/review-runs/{id}/trace?format=otlp&sessions=true&content=true");
        trace.ShouldContain("GET https://antiphon.example/api/review-runs/{id}/executions/{executionId}/trace?attempt=1&content=true");
        trace.ShouldContain("GET https://antiphon.example/api/review-evals/runs/{evalId}/trace-diff?baseline=<evalId>");
        // GitHub #199: the full-width transcript page sits beside the transcript API, so an agent can hand a person the link.
        ByoaGuides.Search("transcript full width", root).ShouldHaveSingleItem().Request
            .ShouldBe("https://antiphon.example/reviews/{id}/executions/{executionId}/transcript?attempt=1&content=true");

        var transcripts = ByoaGuides.Search("transcript", root);
        transcripts.ShouldContain(h => h.Guide.Area == "reviews"
            && h.Request == "GET https://antiphon.example/api/review-runs/{id}/executions/{executionId}/transcripts/{part}?attempt=1&offset=0");

        var artifacts = ByoaGuides.Search("artifact", root).Select(h => h.Request).ToList();
        artifacts.ShouldContain("GET https://antiphon.example/api/review-runs/{id}/artifacts.zip");
        artifacts.ShouldContain("GET https://antiphon.example/api/review-runs/{id}/executions/{executionId}/artifacts/{part}?attempt=1&offset=0");
        artifacts.ShouldContain("GET https://antiphon.example/api/review-evals/runs/{evalId}/artifacts");

        ByoaGuides.Search("output placement", root).ShouldHaveSingleItem().Request
            .ShouldBe("GET https://antiphon.example/api/review-runs/{id}/executions/{executionId}/output");
        var replay = ByoaGuides.Search("replay", root).ShouldHaveSingleItem();
        (replay.Guide.Area, replay.Scope).ShouldBe(("experiments", ByoaScopes.ExperimentsRead));
    }

    [Test]
    public void A_proxy_authorization_header_reports_only_its_scheme()
    {
        ByoaRequest.ProxyAuthorizationScheme(Request()).ShouldBeNull();
        ByoaRequest.ProxyAuthorizationScheme(Request(authorization: ["Bearer " + Key])).ShouldBeNull();
        ByoaRequest.ProxyAuthorizationScheme(Request(keyHeader: [Key])).ShouldBeNull();

        ByoaRequest.ProxyAuthorizationScheme(Request(authorization: ["Negotiate abc"])).ShouldBe("Negotiate");
        ByoaRequest.ProxyAuthorizationScheme(Request(authorization: ["Basic dXNlcjpwYXNz"])).ShouldBe("Basic");
        ByoaRequest.ProxyAuthorizationScheme(Request(authorization: ["Bearer eyJhbGciOiJSUzI1NiJ9.payload.signature"])).ShouldBe("Bearer");
        // The proxy's header beside the key in its own header: still a proxy.
        ByoaRequest.ProxyAuthorizationScheme(Request(keyHeader: [Key], authorization: ["Negotiate abc"])).ShouldBe("Negotiate");

        // A lone token may be a bare credential, so it is never repeated back.
        ByoaRequest.ProxyAuthorizationScheme(Request(authorization: ["abc123secret"])).ShouldBeNull();
        ByoaRequest.ProxyAuthorizationScheme(Request(authorization: ["   "])).ShouldBeNull();
    }

    [Test]
    public void The_agent_header_is_kept_trimmed_only_when_short_printable_ascii_and_single()
    {
        ByoaAuth.SanitizeAgent(["codex"]).ShouldBe("codex");
        ByoaAuth.SanitizeAgent(["  claude-code/2.1 (cli)  "]).ShouldBe("claude-code/2.1 (cli)");
        var longest = new string('a', ByoaKeyRequest.AgentMaxLength);
        ByoaAuth.SanitizeAgent([longest]).ShouldBe(longest);

        ByoaAuth.SanitizeAgent(null).ShouldBeNull();
        ByoaAuth.SanitizeAgent([]).ShouldBeNull();
        ByoaAuth.SanitizeAgent(["   "]).ShouldBeNull();
        ByoaAuth.SanitizeAgent([longest + "a"]).ShouldBeNull();
        ByoaAuth.SanitizeAgent(["codex\u0007"]).ShouldBeNull();
        ByoaAuth.SanitizeAgent(["code\tx"]).ShouldBeNull();
        ByoaAuth.SanitizeAgent(["cödex"]).ShouldBeNull();
        ByoaAuth.SanitizeAgent(["codex", "claude-code"]).ShouldBeNull();
    }

    private static HttpRequest Request(string[]? keyHeader = null, string[]? authorization = null)
    {
        var context = new DefaultHttpContext();
        if (keyHeader is not null)
            context.Request.Headers[ByoaAuth.HeaderName] = keyHeader;
        if (authorization is not null)
            context.Request.Headers.Authorization = authorization;
        return context.Request;
    }
}
