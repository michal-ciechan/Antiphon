using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #158: credential keys are picked up while the server runs. A key in a mounted file or in configuration is read when
/// each HTTP call or CLI launch starts (a file within <c>KeyCacheSeconds</c>, or at once after a reload); a call already in
/// flight keeps the key it started with; a profile added to the configuration is used by the next step; each key's fingerprint
/// (last 4 characters, SHA-256 prefix) is listed, logged on change and recorded for the step, and the value never is.
/// Fake keys, temp files, an in-memory configuration and a fake HTTP handler only.
/// </summary>
[Category("Unit")]
public sealed class ReviewCredentialHotReloadTests
{
    private const string OldKey = "fake-hot-reload-key-before-0001";
    private const string NewKey = "fake-hot-reload-key-after-0002";
    private const string ProviderKey = "fake-provider-own-key";

    private static readonly CompletionRequest Request = new("Say whether each finding holds.", [new CompletionInput("diff", "+ x")], "decision-response/1.0");

    [Test]
    public void A_fingerprint_is_the_last_four_characters_and_a_sha256_prefix_never_the_key()
    {
        var fingerprint = ReviewKeyFingerprint.Of(OldKey)!;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(OldKey))).ToLowerInvariant();

        fingerprint.Last4.ShouldBe("0001");
        fingerprint.Sha256Prefix.ShouldBe(hash[..8]);
        fingerprint.ToString().ShouldBe($"...0001 sha256:{hash[..8]}");
        ReviewKeyFingerprint.Of("short").ShouldNotBeNull().Last4.ShouldBeEmpty("a short key shows no characters");
        ReviewKeyFingerprint.Of(null).ShouldBeNull();
        ReviewKeyFingerprint.Append("a", "a").ShouldBe("a");
        ReviewKeyFingerprint.Append("a", "b").ShouldBe("a, b");
        ReviewKeyFingerprint.Append(new string('x', ReviewKeyFingerprint.MaxRecordedLength), "b")!.Length
            .ShouldBe(ReviewKeyFingerprint.MaxRecordedLength, "the recorded list stays within the column");
    }

    [Test]
    public async Task A_changed_key_file_reaches_the_next_call_while_the_call_in_flight_keeps_the_key_it_started_with()
    {
        using var file = new TempKeyFile(OldKey);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
        var log = new ListLogger<ReviewCredentialKeys>();
        var settings = new Monitor(Settings(new ReviewCredentialProfileSettings { ApiKeyFile = file.Path }));
        using var keys = new ReviewCredentialKeys(settings, new ConfigurationBuilder().Build(), clock, log);
        var scope = await ScopeAsync(settings, keys, clock);

        var handler = new GatedHandler();
        var model = new OpenAiChatCompletionModel(new HttpClient(handler), Provider());
        Task<CompletionResult> first;
        using (ReviewCredentialScope.Enter(scope))
            first = model.CompleteAsync(Request, new CompletionOptions("litellm-chat"), CancellationToken.None);
        await handler.FirstArrived.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // The secret is updated in place while the first call is still waiting for its answer.
        file.Write(NewKey);
        using (ReviewCredentialScope.Enter(scope))
            await model.CompleteAsync(Request, new CompletionOptions("litellm-chat"), CancellationToken.None);
        handler.Authorizations[1].ShouldBe("Bearer " + OldKey, "within KeyCacheSeconds the cached key is used");

        clock.Advance(TimeSpan.FromSeconds(11));
        using (ReviewCredentialScope.Enter(scope))
            await model.CompleteAsync(Request, new CompletionOptions("litellm-chat"), CancellationToken.None);
        handler.Release.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(30));

        handler.Authorizations[0].ShouldBe("Bearer " + OldKey, "the call in flight finished with the key it started with");
        handler.Authorizations[2].ShouldBe("Bearer " + NewKey, "the next call after the cache expired used the new key");
        scope.Fingerprints.ShouldBe($"{ReviewKeyFingerprint.Of(OldKey)}, {ReviewKeyFingerprint.Of(NewKey)}");
        log.Lines.ShouldContain(l => l.Contains("key changed") && l.Contains(ReviewKeyFingerprint.Of(NewKey)!.ToString()));
        log.Lines.ShouldAllBe(l => !l.Contains(OldKey) && !l.Contains(NewKey));
    }

    [Test]
    public async Task A_reload_drops_the_cached_file_and_rereads_configuration_so_the_next_cli_launch_gets_the_new_key()
    {
        using var file = new TempKeyFile(OldKey);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Review:Secrets:CodexKey"] = OldKey,
        }).Build();
        var profile = new ReviewCredentialProfileSettings { ApiKeyFile = file.Path };
        profile.Providers["codex-cli"] = new ReviewCredentialEndpointSettings { ApiKeyConfigKey = "Review:Secrets:CodexKey" };
        var settings = new Monitor(Settings(profile));
        using var keys = new ReviewCredentialKeys(settings, configuration, clock, NullLogger<ReviewCredentialKeys>.Instance);
        var scope = await ScopeAsync(settings, keys, clock);

        (IReadOnlyDictionary<string, string> Environment, string? Fingerprint) claude, codex;
        using (ReviewCredentialScope.Enter(scope))
        {
            claude = ReviewCredentialEnvironment.ForLaunch(ReviewCliProfiles.ClaudeCode);
            codex = ReviewCredentialEnvironment.ForLaunch(ReviewCliProfiles.Codex);
        }
        claude.Environment["ANTHROPIC_API_KEY"].ShouldBe(OldKey);
        claude.Fingerprint.ShouldBe(ReviewKeyFingerprint.Of(OldKey)!.ToString());
        codex.Environment["OPENAI_API_KEY"].ShouldBe(OldKey);

        file.Write(NewKey);
        configuration["Review:Secrets:CodexKey"] = NewKey;
        var listing = keys.Reload();

        using (ReviewCredentialScope.Enter(scope))
        {
            ReviewCredentialEnvironment.ForLaunch(ReviewCliProfiles.ClaudeCode).Environment["ANTHROPIC_API_KEY"].ShouldBe(NewKey,
                "a reload drops the cached file at once");
            ReviewCredentialEnvironment.ForLaunch(ReviewCliProfiles.Codex).Environment["CODEX_API_KEY"].ShouldBe(NewKey);
        }
        claude.Environment["ANTHROPIC_API_KEY"].ShouldBe(OldKey, "a process already launched keeps its environment");

        listing.Select(k => (k.Profile, k.Slot, k.Source)).ShouldBe([("ab-tests", "profile", "file"), ("ab-tests", "Providers:codex-cli", "config")]);
        listing.ShouldAllBe(k => k.Fingerprint == ReviewKeyFingerprint.Of(NewKey)!.ToString() && k.Last4 == "0002"
            && k.LastChangedAt == clock.GetUtcNow().UtcDateTime && k.Problem == null);
        JsonSerializer.Serialize(listing).ShouldNotContain("fake-hot-reload-key");
    }

    [Test]
    public async Task A_profile_added_while_running_is_used_by_the_next_step_and_a_missing_file_falls_back_to_the_provider_key()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
        var settings = new Monitor(new ReviewCredentialSettings());
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Review:Secrets:ProviderKey"] = OldKey,
        }).Build();
        using var keys = new ReviewCredentialKeys(settings, configuration, clock, NullLogger<ReviewCredentialKeys>.Instance);
        var resolver = new ReviewCredentialResolver(settings, keys, clock, NullLogger<ReviewCredentialResolver>.Instance);
        var run = new ReviewRun { Id = Guid.NewGuid(), CredentialProfile = "ab-tests" };

        // Not configured yet: the run makes no model call under it.
        (await resolver.ForStepAsync(null!, run, CancellationToken.None)).Scope!.Refusal.ShouldNotBeNull();

        var missing = Path.Combine(Path.GetTempPath(), "antiphon-158-missing-" + Guid.NewGuid().ToString("N"));
        settings.Set(Settings(new ReviewCredentialProfileSettings { ApiKeyFile = missing }));
        var scope = (await resolver.ForStepAsync(null!, run, CancellationToken.None)).Scope!;
        scope.Refusal.ShouldBeNull();
        scope.AttributedProfile.ShouldBe("ab-tests");

        // The profile names a file that is not there: the call uses the provider's own key, read from configuration now.
        var handler = new GatedHandler(gateFirst: false);
        var provider = Provider(p => p.ApiKeyConfigKey = "Review:Secrets:ProviderKey");
        using (ReviewCredentialScope.Enter(scope))
            await new OpenAiChatCompletionModel(new HttpClient(handler), provider)
                .CompleteAsync(Request, new CompletionOptions("litellm-chat"), CancellationToken.None);
        configuration["Review:Secrets:ProviderKey"] = NewKey;
        using (ReviewCredentialScope.Enter(scope))
            await new OpenAiChatCompletionModel(new HttpClient(handler), provider)
                .CompleteAsync(Request, new CompletionOptions("litellm-chat"), CancellationToken.None);

        // A provider's own ApiKeyConfigKey is read per call too.
        handler.Authorizations.ShouldBe(["Bearer " + OldKey, "Bearer " + NewKey]);
        keys.Status().Single(k => k.Slot == "profile").Problem!.ShouldContain("does not exist");
    }

    [Test]
    public void The_credential_admin_endpoints_need_an_instance_administrator_and_no_byoa_key()
    {
        var open = new ReviewReadScope(null!, Options.Create(new ReviewSettings()), null!);
        Should.NotThrow(() => ReviewService.RequireCredentialAdmin(open, new ReviewViewer("alice", null, [])));
        Should.Throw<ForbiddenException>(() => ReviewService.RequireCredentialAdmin(open, new ReviewViewer("alice", null, []) { ByoaKeyId = Guid.NewGuid() }));

        var editors = new ReviewReadScope(null!, Options.Create(new ReviewSettings { WorkflowEditors = ["alice"] }), null!);
        Should.NotThrow(() => ReviewService.RequireCredentialAdmin(editors, new ReviewViewer("alice", null, [])));
        Should.Throw<ForbiddenException>(() => ReviewService.RequireCredentialAdmin(editors, new ReviewViewer("bob", null, [])));

        var gitHub = new ReviewReadScope(null!, Options.Create(new ReviewSettings { Auth = new ReviewAuthSettings { Mode = ReviewAuthModes.GitHub } }), null!);
        Should.Throw<ForbiddenException>(() => ReviewService.RequireCredentialAdmin(gitHub,
            new ReviewViewer("carol", null, [], new HashSet<string> { "repo-key" })));
    }

    private static ReviewCredentialSettings Settings(ReviewCredentialProfileSettings profile) => new()
    {
        Profiles = { ["ab-tests"] = profile },
        KeyCacheSeconds = 10,
    };

    private static async Task<ReviewCredentialScope> ScopeAsync(Monitor settings, ReviewCredentialKeys keys, TimeProvider clock)
    {
        var resolver = new ReviewCredentialResolver(settings, keys, clock, NullLogger<ReviewCredentialResolver>.Instance);
        var step = await resolver.ForStepAsync(null!, new ReviewRun { Id = Guid.NewGuid(), CredentialProfile = "ab-tests" }, CancellationToken.None);
        return step.Scope.ShouldNotBeNull();
    }

    private static IOptions<ReviewCompletionSettings> Provider(Action<ReviewCompletionProvider>? configure = null)
    {
        var provider = new ReviewCompletionProvider
        {
            Dialect = ReviewCompletionDialects.OpenAiChat, BaseUrl = "https://llm.example", ApiKey = ProviderKey, Model = "luna",
        };
        configure?.Invoke(provider);
        var settings = new ReviewCompletionSettings();
        settings.Providers["litellm-chat"] = provider;
        return Options.Create(settings);
    }

    private sealed class Monitor(ReviewCredentialSettings value) : IOptionsMonitor<ReviewCredentialSettings>
    {
        private readonly List<Action<ReviewCredentialSettings, string?>> _listeners = [];

        public ReviewCredentialSettings CurrentValue { get; private set; } = value;

        public ReviewCredentialSettings Get(string? name) => CurrentValue;

        public void Set(ReviewCredentialSettings next)
        {
            CurrentValue = next;
            foreach (var listener in _listeners.ToList())
                listener(next, null);
        }

        public IDisposable OnChange(Action<ReviewCredentialSettings, string?> listener)
        {
            _listeners.Add(listener);
            return new Unsubscribe(() => _listeners.Remove(listener));
        }

        private sealed class Unsubscribe(Action dispose) : IDisposable
        {
            public void Dispose() => dispose();
        }
    }

    private sealed class TempKeyFile : IDisposable
    {
        public TempKeyFile(string key)
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "antiphon-158-" + Guid.NewGuid().ToString("N") + ".key");
            Write(key);
        }

        public string Path { get; }

        public void Write(string key) => File.WriteAllText(Path, key + "\n");

        public void Dispose() => File.Delete(Path);
    }

    /// <summary>Records each call's Authorization header; with <c>gateFirst</c> the first call waits until released.</summary>
    private sealed class GatedHandler(bool gateFirst = true) : HttpMessageHandler
    {
        private int _calls;

        public List<string> Authorizations { get; } = [];

        public TaskCompletionSource FirstArrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Authorizations)
                Authorizations.Add(request.Headers.Authorization?.ToString() ?? "");
            if (Interlocked.Increment(ref _calls) == 1 && gateFirst)
            {
                FirstArrived.SetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }

            var body = JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = "ok" }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 3, completion_tokens = 1 },
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines)
                Lines.Add(formatter(state, exception));
        }
    }
}
