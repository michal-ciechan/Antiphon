using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #169: a provider's HTTP error body reads as one enumerated reason token, matched on known tokens only, so the
/// reason a span, a call record or a node summary carries is never the body's free text.
/// </summary>
[Category("Unit")]
public sealed class DecisionErrorReasonTests
{
    /// <summary>The body issue #169 saw: LiteLLM wraps jev's max_tokens_exceeded inside an invalid_request_error.</summary>
    private const string LiteLlmTooLarge =
        """{"error":{"message":"litellm.BadRequestError: TypesafeException - {\"detail\":{\"error_type\":\"max_tokens_exceeded\"}} ... No fallback was attempted.","type":"invalid_request_error","code":"400"}}""";

    [Test]
    [Arguments(400, LiteLlmTooLarge, DecisionErrorReason.MaxTokensExceeded)]
    [Arguments(400, """{"error":{"code":"context_length_exceeded","message":"This model's maximum context length is 8192 tokens"}}""", DecisionErrorReason.ContextLengthExceeded)]
    [Arguments(400, """{"type":"error","error":{"type":"invalid_request_error","message":"prompt is too long: 210000 tokens"}}""", DecisionErrorReason.ContextLengthExceeded)]
    [Arguments(401, """{"error":{"message":"Incorrect API key provided: sk-pr***","type":"invalid_request_error","code":"invalid_api_key"}}""", DecisionErrorReason.InvalidApiKey)]
    [Arguments(401, """{"type":"error","error":{"type":"authentication_error","message":"invalid x-api-key"}}""", DecisionErrorReason.AuthenticationError)]
    [Arguments(429, """{"error":{"type":"rate_limit_error","message":"slow down"}}""", DecisionErrorReason.RateLimit)]
    [Arguments(429, """{"error":{"code":"insufficient_quota"}}""", DecisionErrorReason.InsufficientQuota)]
    [Arguments(529, """{"type":"error","error":{"type":"overloaded_error"}}""", DecisionErrorReason.Overloaded)]
    [Arguments(404, """{"error":{"code":"model_not_found"}}""", DecisionErrorReason.ModelNotFound)]
    [Arguments(400, """{"error":{"code":"content_policy_violation"}}""", DecisionErrorReason.ContentFilter)]
    [Arguments(403, """{"error":{"type":"permission_error"}}""", DecisionErrorReason.PermissionDenied)]
    [Arguments(422, """{"error":{"type":"invalid_request_error","message":"bad field"}}""", DecisionErrorReason.InvalidRequest)]
    public void A_known_token_in_the_body_reads_as_its_reason(int status, string body, string expected)
    {
        DecisionErrorReason.From(status, body).ShouldBe(expected);
    }

    [Test]
    [Arguments(400, """{"detail":"Invalid score question sk-private-1234"}""")]
    [Arguments(400, "Proxy refused the request: secret detail")]
    [Arguments(500, "")]
    [Arguments(400, null)]
    public void A_body_naming_no_known_token_reads_unknown_and_never_its_text(int status, string? body)
    {
        var reason = DecisionErrorReason.From(status, body);

        reason.ShouldBe(DecisionErrorReason.Unknown);
        DecisionErrorReason.Known.ShouldContain(reason);
    }

    [Test]
    public void Status_alone_names_rate_limits_and_overload_and_no_status_names_nothing()
    {
        DecisionErrorReason.From(429, null).ShouldBe(DecisionErrorReason.RateLimit);
        DecisionErrorReason.From(529, "not json").ShouldBe(DecisionErrorReason.Overloaded);
        DecisionErrorReason.Of(null, null).ShouldBeNull("a timeout or transport failure has no HTTP reason");
        DecisionErrorReason.Of(503, null).ShouldBe(DecisionErrorReason.Unknown);
        DecisionErrorReason.Of(400, DecisionErrorReason.InvalidApiKey).ShouldBe(DecisionErrorReason.InvalidApiKey);
    }

    [Test]
    public void Every_reason_is_a_fixed_token()
    {
        DecisionErrorReason.Known.ShouldAllBe(token => token.All(c => char.IsAsciiLetterLower(c) || c == '_'));
    }

    [Test]
    public void A_rejection_message_names_the_status_and_a_known_reason_only()
    {
        DecisionChain.StatusText(400, DecisionErrorReason.MaxTokensExceeded).ShouldBe(" (400, max_tokens_exceeded)");
        DecisionChain.StatusText(400, DecisionErrorReason.Unknown).ShouldBe(" (400)", "an unknown reason keeps today's message");
        DecisionChain.StatusText(400, null).ShouldBe(" (400)");
        DecisionChain.StatusText(null, DecisionErrorReason.RateLimit).ShouldBe("");
    }
}
