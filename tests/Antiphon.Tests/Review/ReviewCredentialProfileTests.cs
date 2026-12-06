using System.Net;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Cache;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #157: credential profiles. A run's profile is chosen most specific first and refused when it is not configured or not
/// allowed for the repo; under a profile the HTTP providers send its key, base URL, headers and gateway metadata, a CLI gets its
/// key in its own variables, a delegated reviewer gets a <c>{{key:NAME}}</c> placeholder, a profile past its spend cap makes no
/// call, and the model-call cache key never sees the credential. Fake keys, fake handlers and a recording CLI only.
/// </summary>
[Category("Unit")]
public sealed class ReviewCredentialProfileTests
{
    private const string ProviderKey = "fake-provider-key";
    private const string ProfileKey = "fake-profile-key";

    private static readonly CompletionRequest Request = new("Say whether each finding holds.", [new CompletionInput("diff", "+ x")], "decision-response/1.0");

    private static ReviewCredentialSettings Credentials() => new()
    {
        Profiles =
        {
            ["ab-tests"] = new() { ApiKey = ProfileKey, AllowedRepos = ["acme/*"] },
            ["team-b"] = new() { ApiKey = "fake-team-key" },
        },
        Triggers = { ["polling"] = "team-b" },
    };

    [Test]
    public void The_profile_is_the_runs_then_the_trigger_sources_then_the_repos_then_the_instances_then_default()
    {
        var credentials = Credentials();
        var policy = new ReviewPolicySettings { CredentialProfile = "team-b" };
        policy.Repos["acme/widgets"] = new ReviewRepoPolicySettings { CredentialProfile = "ab-tests" };

        ReviewService.SelectCredentialProfile(credentials, policy, "AB-TESTS", "polling", "acme/widgets").ShouldBe("ab-tests");
        ReviewService.SelectCredentialProfile(credentials, policy, null, "polling", "acme/widgets").ShouldBe("team-b");
        ReviewService.SelectCredentialProfile(credentials, policy, null, "comment", "acme/widgets").ShouldBe("ab-tests");
        ReviewService.SelectCredentialProfile(credentials, policy, null, null, "other/repo").ShouldBe("team-b");
        ReviewService.SelectCredentialProfile(credentials, new ReviewPolicySettings(), null, null, "other/repo").ShouldBeNull();
        ReviewService.SelectCredentialProfile(null, new ReviewPolicySettings(), "Default", null, "other/repo").ShouldBeNull();
    }

    [Test]
    public void A_profile_that_is_not_configured_or_not_allowed_for_the_repo_is_refused_at_intake()
    {
        var credentials = Credentials();
        var policy = new ReviewPolicySettings();

        var unknown = Should.Throw<ValidationException>(() =>
            ReviewService.SelectCredentialProfile(credentials, policy, "nope", null, "acme/widgets"));
        unknown.Errors.ShouldContainKey("credentialProfile");
        credentials.Problem("nope", "acme/widgets").ShouldBe(
            "Credential profile 'nope' is not configured (Review:Credentials:Profiles). Known: 'Default', 'ab-tests', 'team-b'.");
        credentials.Problem("ab-tests", "other/repo")!.ShouldContain("is not allowed for repo 'other/repo'");
        Should.Throw<ValidationException>(() => ReviewService.SelectCredentialProfile(credentials, policy, "ab-tests", null, "other/repo"));
        credentials.Problem("ab-tests", "ACME/widgets").ShouldBeNull();

        // A repo policy that names a profile the repo may not use is refused too, and says where the choice came from.
        policy.Repos["other/*"] = new ReviewRepoPolicySettings { CredentialProfile = "ab-tests" };
        var fromPolicy = Should.Throw<ValidationException>(() => ReviewService.SelectCredentialProfile(credentials, policy, null, null, "other/repo"));
        fromPolicy.Errors["credentialProfile"].ShouldHaveSingleItem().ShouldEndWith("(chosen by Review:Policy:Repos:other/*)");
    }

    [Test]
    public void Startup_validation_names_a_bad_cap_a_doubled_key_and_a_bad_trigger()
    {
        var settings = new ReviewCredentialSettings
        {
            Profiles =
            {
                ["capped"] = new() { SpendCapUsd = -1, SpendCapDays = 0 },
                ["both"] = new() { ApiKey = "fake", SecretRef = "stored" },
            },
            Triggers = { ["webhook"] = "capped", ["kafka"] = "missing" },
        };

        settings.Problems().ShouldBe([
            "Review:Credentials:Profiles:capped:SpendCapUsd must be 0 or more.",
            "Review:Credentials:Profiles:capped:SpendCapDays must be 1 or more (leave it unset for all time).",
            "Review:Credentials:Profiles:both names its key more than once; use one of ApiKeyFile, ApiKeyConfigKey and SecretRef.",
            "Review:Credentials:Triggers:webhook is not a trigger source; use one of polling, kafka, comment, schedule.",
            "Review:Credentials:Triggers:kafka names credential profile 'missing', which is not configured.",
        ]);
        Credentials().Problems().ShouldBeEmpty();
    }

    [Test]
    public async Task Without_a_profile_the_http_provider_sends_its_own_key_as_before()
    {
        var handler = new Handler();
        var model = new OpenAiChatCompletionModel(new HttpClient(handler), Settings());

        await model.CompleteAsync(Request, new CompletionOptions("litellm-chat"), CancellationToken.None);

        var sent = handler.Sent.ShouldHaveSingleItem();
        sent.Uri.ShouldBe("https://llm.example/v1/chat/completions");
        sent.Headers["Authorization"].ShouldBe("Bearer " + ProviderKey);
        sent.Headers.ShouldNotContainKey("x-antiphon-metadata");
    }

    [Test]
    public async Task Under_a_profile_the_http_provider_sends_the_profile_key_base_url_headers_and_metadata()
    {
        var handler = new Handler();
        var model = new OpenAiChatCompletionModel(new HttpClient(handler), Settings());
        var scope = new ReviewCredentialScope("ab-tests",
            new ReviewCredential(ProfileKey, "https://gateway.example/ab", new Dictionary<string, string> { ["x-litellm-tags"] = "ab-tests" }),
            metadataHeader: "x-antiphon-metadata", metadataValue: """{"run_id":"r1","profile":"ab-tests","experiment_id":"e1"}""");

        using (ReviewCredentialScope.Enter(scope))
            await model.CompleteAsync(Request, new CompletionOptions("litellm-chat"), CancellationToken.None);

        var sent = handler.Sent.ShouldHaveSingleItem();
        sent.Uri.ShouldBe("https://gateway.example/ab/v1/chat/completions");
        sent.Headers["Authorization"].ShouldBe("Bearer " + ProfileKey);
        sent.Headers["x-litellm-tags"].ShouldBe("ab-tests");
        sent.Headers["x-antiphon-metadata"].ShouldContain("\"experiment_id\":\"e1\"");
        ReviewCredentialScope.Current.ShouldBeNull("the scope ends with the step");
    }

    [Test]
    public async Task A_per_provider_entry_overrides_the_profile_key_for_that_provider_only()
    {
        var profile = new ReviewCredentialProfileSettings { ApiKey = ProfileKey };
        profile.Providers["anthropic"] = new ReviewCredentialEndpointSettings { ApiKey = "fake-anthropic-key" };
        var scope = new ReviewCredentialScope("ab-tests", profile.Merge(null, null, null),
            new Dictionary<string, ReviewCredential> { ["anthropic"] = profile.Merge(profile.Providers["anthropic"], null, null) });
        var handler = new Handler(anthropic: true);
        var settings = Settings(s => s.Providers["anthropic"] = new ReviewCompletionProvider
        {
            Dialect = ReviewCompletionDialects.AnthropicMessages, ApiKey = ProviderKey, Model = "haiku",
        });

        using (ReviewCredentialScope.Enter(scope))
        {
            await new AnthropicMessagesCompletionModel(new HttpClient(handler), settings)
                .CompleteAsync(Request, new CompletionOptions("anthropic"), CancellationToken.None);
            await new OpenAiChatCompletionModel(new HttpClient(handler), settings)
                .CompleteAsync(Request, new CompletionOptions("litellm-chat"), CancellationToken.None);
        }

        handler.Sent[0].Headers["x-api-key"].ShouldBe("fake-anthropic-key");
        handler.Sent[1].Headers["Authorization"].ShouldBe("Bearer " + ProfileKey);
    }

    [Test]
    public async Task A_profile_past_its_spend_cap_refuses_the_call_before_anything_is_sent()
    {
        var handler = new Handler();
        var model = new OpenAiChatCompletionModel(new HttpClient(handler), Settings());
        var refusal = ReviewCredentialSpend.CapReached("ab-tests", 51.234m, 50m, 30)!;
        refusal.ShouldBe("Credential profile 'ab-tests' reached its spend cap: $51.23 of $50.00 in the last 30 days. No new model call is made "
            + "under it (raise Review:Credentials:Profiles:ab-tests:SpendCapUsd, or set FallbackToDefault).");
        ReviewCredentialSpend.CapReached("ab-tests", 49.99m, 50m, null).ShouldBeNull();
        ReviewCredentialSpend.CapReached("ab-tests", 1_000m, null, null).ShouldBeNull();

        CompletionProviderException failure;
        using (ReviewCredentialScope.Enter(new ReviewCredentialScope("ab-tests", refusal: refusal)))
            failure = await Should.ThrowAsync<CompletionProviderException>(() =>
                model.CompleteAsync(Request, new CompletionOptions("litellm-chat"), CancellationToken.None));

        failure.Kind.ShouldBe(DecisionFailureKind.Rejected);
        failure.Message.ShouldBe(refusal);
        handler.Sent.ShouldBeEmpty();
        Should.Throw<ReviewCredentialRefusedException>(() =>
        {
            using (ReviewCredentialScope.Enter(new ReviewCredentialScope("ab-tests", refusal: refusal)))
                ReviewCredentialScope.ThrowIfRefused();
        }).Profile.ShouldBe("ab-tests");
    }

    [Test]
    public void A_cli_gets_the_profile_key_in_its_own_variables_and_nothing_changes_without_a_profile()
    {
        var claude = CliProfileAdapters.For(ReviewCliProfiles.ClaudeCode);
        var request = new ClaudeCliRequest("prompt", "sonnet", [], ".", TimeSpan.FromMinutes(1));
        ClaudeCliProcess.LaunchEnvironment(claude, request, ReviewCredentialEnvironment.ForCurrent(ReviewCliProfiles.ClaudeCode))
            .ShouldBeSameAs(claude.Environment);

        var scope = new ReviewCredentialScope("ab-tests",
            new ReviewCredential(ProfileKey, "https://gateway.example", new Dictionary<string, string> { ["x-litellm-tags"] = "ab" }));
        using (ReviewCredentialScope.Enter(scope))
        {
            var env = ClaudeCliProcess.LaunchEnvironment(claude, request, ReviewCredentialEnvironment.ForCurrent(ReviewCliProfiles.ClaudeCode));
            env["ANTHROPIC_API_KEY"].ShouldBe(ProfileKey);
            env["ANTHROPIC_BASE_URL"].ShouldBe("https://gateway.example");
            env["ANTHROPIC_CUSTOM_HEADERS"].ShouldBe("x-litellm-tags: ab");
            env.ShouldContainKey("CLAUDECODE", "the nesting markers are still removed");

            var codex = ReviewCredentialEnvironment.ForCurrent(ReviewCliProfiles.Codex);
            codex["OPENAI_API_KEY"].ShouldBe(ProfileKey);
            codex["CODEX_API_KEY"].ShouldBe(ProfileKey);
            codex["OPENAI_BASE_URL"].ShouldBe("https://gateway.example");
        }
    }

    [Test]
    public async Task A_one_shot_reviewer_started_under_a_profile_runs_its_cli_under_it_and_records_a_metered_call()
    {
        var cli = new RecordingCli();
        var root = Path.Combine(Path.GetTempPath(), "antiphon-157-" + Guid.NewGuid().ToString("N"));
        using var runner = new CliReviewAgentRunner(cli, new NoCheckout(), Options.Create(new ReviewAgentSettings()), TimeProvider.System,
            NullLogger<CliReviewAgentRunner>.Instance, root);
        var request = new ReviewAgentRequest(Guid.NewGuid(), 1, 1, "correctness", "## Diff\n+ x", "abcdef0123456789", ["SEED-0001"],
            "acme/widgets", 7, new string('b', 40), 1);

        ReviewAgentResult started;
        using (ReviewCredentialScope.Enter(new ReviewCredentialScope("ab-tests", new ReviewCredential(ProfileKey, null, new Dictionary<string, string>()))))
            started = await runner.RunAsync(request, CancellationToken.None);
        await runner.Completion(started.Handle!)!.WaitAsync(TimeSpan.FromSeconds(30));
        var done = await runner.RunAsync(request with { Handle = started.Handle }, CancellationToken.None);

        cli.Profiles.ShouldHaveSingleItem().ShouldBe("ab-tests");
        done.Usage!.CostBasis.ShouldBe(ClaudeCliCostBasis.Actual);
    }

    [Test]
    public void A_delegated_reviewer_takes_the_profile_as_a_stored_key_placeholder_and_never_the_value()
    {
        var request = new ReviewAgentRequest(Guid.NewGuid(), 1, 1, "correctness", "## Diff\n+ x", "abcdef0123456789", ["SEED-0001"],
            "acme/widgets", 7, new string('b', 40), 1, NodeExecutionId: Guid.NewGuid());
        var options = new ReviewAgentSettings();
        DelegationReviewAgentRunner.BuildCreateRequest(request, options).LaunchEnvOverride.ShouldBeNull();
        DelegationReviewAgentRunner.CredentialProblem().ShouldBeNull();

        using (ReviewCredentialScope.Enter(new ReviewCredentialScope("ab-tests",
                   new ReviewCredential(ProfileKey, null, new Dictionary<string, string>(), SecretRef: "anthropic-ab"))))
        {
            DelegationReviewAgentRunner.CredentialProblem().ShouldBeNull();
            var env = DelegationReviewAgentRunner.BuildCreateRequest(request, options).LaunchEnvOverride!;
            env["ANTHROPIC_API_KEY"].ShouldBe("{{key:anthropic-ab}}");
            JsonSerializer.Serialize(env).ShouldNotContain(ProfileKey);
        }

        using (ReviewCredentialScope.Enter(new ReviewCredentialScope("ab-tests", new ReviewCredential(ProfileKey, null, new Dictionary<string, string>()))))
            DelegationReviewAgentRunner.CredentialProblem()!.ShouldContain("set SecretRef");
    }

    [Test]
    public void The_model_cache_key_is_the_same_under_every_profile()
    {
        var provider = new ReviewCompletionProvider
        {
            Dialect = ReviewCompletionDialects.OpenAiChat, BaseUrl = "https://llm.example", ApiKey = ProviderKey, Model = "luna",
        };
        var plain = ReviewModelCacheKey.Hash(ReviewModelCacheKey.Completion("epoch", "litellm-chat", provider, null, null, Request));

        string profiled;
        using (ReviewCredentialScope.Enter(new ReviewCredentialScope("ab-tests",
                   new ReviewCredential(ProfileKey, "https://gateway.example", new Dictionary<string, string> { ["x-tag"] = "ab" }))))
            profiled = ReviewModelCacheKey.Hash(ReviewModelCacheKey.Completion("epoch", "litellm-chat", provider, null, null, Request));

        profiled.ShouldBe(plain);
        ReviewModelCacheKey.Canonical(ReviewModelCacheKey.Completion("epoch", "litellm-chat", provider, null, null, Request))
            .ShouldNotContain(ProviderKey);
    }

    private static IOptions<ReviewCompletionSettings> Settings(Action<ReviewCompletionSettings>? configure = null)
    {
        var settings = new ReviewCompletionSettings();
        settings.Providers["litellm-chat"] = new ReviewCompletionProvider
        {
            Dialect = ReviewCompletionDialects.OpenAiChat, BaseUrl = "https://llm.example", ApiKey = ProviderKey, Model = "luna",
        };
        configure?.Invoke(settings);
        return Options.Create(settings);
    }

    private sealed record SentRequest(string Uri, IReadOnlyDictionary<string, string> Headers);

    private sealed class Handler(bool anthropic = false) : HttpMessageHandler
    {
        public List<SentRequest> Sent { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            Sent.Add(new SentRequest(request.RequestUri!.ToString(), headers));
            var isAnthropic = anthropic && request.RequestUri!.AbsolutePath.EndsWith("/v1/messages", StringComparison.Ordinal);
            var body = isAnthropic
                ? JsonSerializer.Serialize(new { content = new[] { new { type = "text", text = "ok" } }, usage = new { input_tokens = 3, output_tokens = 1 } })
                : JsonSerializer.Serialize(new
                {
                    choices = new[] { new { message = new { content = "ok" }, finish_reason = "stop" } },
                    usage = new { prompt_tokens = 3, completion_tokens = 1 },
                });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class RecordingCli : IClaudeCli
    {
        public List<string> Profiles { get; } = [];

        public Task<ClaudeCliResult> RunAsync(ClaudeCliRequest request, CancellationToken ct)
        {
            lock (Profiles)
                Profiles.Add(ReviewCredentialScope.Current?.Profile ?? "(none)");
            return Task.FromResult(new ClaudeCliResult("@abf 1 review-findings/1.0\n=== end", "claude-sonnet", 10, 5, 0m));
        }
    }

    private sealed class NoCheckout : IReviewCheckout
    {
        public Task AddAsync(string repoPath, ReviewCheckoutRemote? remote, int? prNumber, string headSha, string directory, CancellationToken ct) =>
            throw new InvalidOperationException("no checkout is configured in these tests");

        public Task RemoveAsync(string repoPath, string directory, CancellationToken ct) => Task.CompletedTask;
    }
}
