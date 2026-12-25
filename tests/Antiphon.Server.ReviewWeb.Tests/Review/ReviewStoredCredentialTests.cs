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
using Antiphon.Server.Infrastructure.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #159: user-managed LLM credentials. A value is sealed with AES-GCM under its own data key (bound to the record id and
/// owner) and the data key is wrapped by a master key outside the store; master-key rotation re-wraps without the secret; the value
/// is never returned, logged or audited. A stored credential is a credential profile (<c>cred:&lt;id&gt;</c>) read per call, so
/// rotation, revocation and expiry reach the next call; its scope (providers, base URLs, repos, owner's runs, delegation) fails
/// calls clearly; a test call goes through the provider path and is rate-limited; owners manage, administrators see metadata.
/// Fake values, temp master key files, an in-memory store and a fake HTTP handler only.
/// </summary>
[Category("Unit")]
public sealed class ReviewStoredCredentialTests
{
    private const string Value = "fake-stored-llm-key-alpha-0001";
    private const string Rotated = "fake-stored-llm-key-bravo-0002";

    private static readonly CompletionRequest Request = new("Say OK.", [], "text");

    [Test]
    public async Task Create_seals_the_value_under_its_own_data_key_and_only_the_fingerprint_comes_back()
    {
        using var fixture = new Fixture();
        var service = fixture.Service(Alice);

        var created = await service.CreateAsync(new CreateStoredCredentialRequest("alice-anthropic", Value, "anthropic"), CancellationToken.None);

        var record = fixture.Store.Credentials.Single();
        created.Profile.ShouldBe("cred:" + record.Id.ToString("N"));
        created.Owner.ShouldBe("alice");
        created.Fingerprint.ShouldBe(ReviewKeyFingerprint.Of(Value)!.ToString());
        created.KeyWrapper.ShouldBe("file");
        JsonSerializer.Serialize(created).ShouldNotContain(Value);
        Encoding.UTF8.GetString(record.Ciphertext).ShouldNotContain(Value);
        record.WrappedDataKey.ShouldStartWith("file:v1:");
        fixture.Vault.Open(record).ShouldBe(Value);

        // The associated data binds the ciphertext to its id and owner: moved to another owner it no longer decrypts.
        var moved = Copy(record);
        moved.Owner = "mallory";
        Exception? thrown = null;
        try
        {
            fixture.Vault.Open(moved);
        }
        catch (Exception ex)
        {
            thrown = ex;
        }
        thrown.ShouldBeAssignableTo<CryptographicException>("an authentication tag mismatch");

        fixture.Store.Events.Single().Action.ShouldBe(ReviewStoredCredentialActions.Created);
        fixture.Store.Events.ShouldAllBe(e => e.Detail == null || !e.Detail.Contains(Value));
        fixture.Log.Lines.ShouldContain(l => l.Contains(created.Fingerprint));
        fixture.Log.Lines.ShouldAllBe(l => !l.Contains(Value));
        new CreateStoredCredentialRequest("n", Value).ToString().ShouldNotContain(Value);
    }

    [Test]
    public async Task Master_key_rotation_rewraps_every_data_key_without_the_secret()
    {
        using var fixture = new Fixture();
        await fixture.Service(Alice).CreateAsync(new CreateStoredCredentialRequest("k", Value), CancellationToken.None);
        var record = fixture.Store.Credentials.Single();
        var ciphertext = record.Ciphertext.ToArray();
        var oldWrapped = record.WrappedDataKey;

        // Rotate: a new master key file, the old one kept as previous until every record is re-wrapped.
        var next = fixture.NewMasterKeyFile();
        fixture.Settings.Value.Store.PreviousMasterKeyFiles = [fixture.Settings.Value.Store.MasterKeyFile!];
        fixture.Settings.Value.Store.MasterKeyFile = next;
        var result = await fixture.Service(Admin).RewrapAsync(CancellationToken.None);

        (result.KeyWrapper, result.Rewrapped, result.Skipped).ShouldBe(("file", 1, 0), "every active record was re-wrapped");
        result.Problems.ShouldBeEmpty();
        record.WrappedDataKey.ShouldNotBe(oldWrapped);
        record.Ciphertext.ShouldBe(ciphertext, "the secret itself is not re-encrypted");
        fixture.Settings.Value.Store.PreviousMasterKeyFiles = [];
        fixture.Vault.Open(record).ShouldBe(Value, "the old master key is no longer needed");
        fixture.Store.Events.ShouldContain(e => e.Action == ReviewStoredCredentialActions.Rewrapped);
        await Should.ThrowAsync<ForbiddenException>(() => fixture.Service(Alice).RewrapAsync(CancellationToken.None));
    }

    [Test]
    public async Task A_selected_stored_credential_is_read_per_call_so_rotation_and_revocation_reach_the_next_call()
    {
        using var fixture = new Fixture();
        var alice = fixture.Service(Alice);
        var created = await alice.CreateAsync(new CreateStoredCredentialRequest("k", Value), CancellationToken.None);
        var run = new ReviewRun { Id = Guid.NewGuid(), CredentialProfile = created.Profile.ToUpperInvariant(), StartedBy = "alice" };

        var step = await fixture.Resolver().ForStepAsync(null!, run, CancellationToken.None);
        var scope = step.Scope.ShouldNotBeNull();
        scope.Refusal.ShouldBeNull();
        scope.AttributedProfile.ShouldBe(created.Profile, "node executions record the credential, so its usage and cost are theirs");
        fixture.Store.Events.ShouldContain(e => e.Action == ReviewStoredCredentialActions.Used && e.RunId == run.Id && e.Actor == "alice");

        var handler = new RecordingHandler();
        var model = new OpenAiChatCompletionModel(new HttpClient(handler), Provider());
        await Call(model, scope);
        handler.Authorizations.ShouldBe(["Bearer " + Value]);
        scope.Fingerprints.ShouldBe(ReviewKeyFingerprint.Of(Value)!.ToString());

        await alice.UpdateAsync(created.Id, new UpdateStoredCredentialRequest(Value: Rotated), CancellationToken.None);
        await Call(model, scope);
        handler.Authorizations[^1].ShouldBe("Bearer " + Rotated, "a rotated value is used by the next call without a new step");
        fixture.Store.Events.ShouldContain(e => e.Action == ReviewStoredCredentialActions.Rotated && e.Detail!.Contains("0001") && e.Detail.Contains("0002"));

        await alice.RevokeAsync(created.Id, CancellationToken.None);
        var refused = await Should.ThrowAsync<CompletionProviderException>(() => Call(model, scope));
        refused.Message.ShouldContain("was revoked");
        handler.Authorizations.Count.ShouldBe(2, "a revoked credential sends nothing");
        fixture.Store.Credentials.Single().Ciphertext.ShouldBeEmpty("revoking erases the value");
        (await fixture.Resolver().ForStepAsync(null!, run, CancellationToken.None)).Scope!.Refusal!.ShouldContain("was revoked");
        fixture.Log.Lines.ShouldAllBe(l => !l.Contains(Value) && !l.Contains(Rotated));
    }

    [Test]
    public async Task Scope_providers_base_urls_expiry_repos_owner_runs_and_delegation_fail_calls_clearly()
    {
        using var fixture = new Fixture();
        var alice = fixture.Service(Alice);
        var scoped = await alice.CreateAsync(new CreateStoredCredentialRequest("scoped", Value, AllowedProviders: ["other-provider"],
            AllowedRepos: ["acme/*"], ExpiresAt: fixture.Clock.GetUtcNow().AddHours(1), OwnerRunsOnly: true), CancellationToken.None);
        var record = fixture.Store.Credentials.Single();
        var handler = new RecordingHandler();
        var model = new OpenAiChatCompletionModel(new HttpClient(handler), Provider());

        // Kept to its owner's runs: a run bob started, or a trigger started, makes no call under it.
        (await fixture.Resolver().ForStepAsync(null!, new ReviewRun { Id = Guid.NewGuid(), CredentialProfile = scoped.Profile, StartedBy = "bob" },
            CancellationToken.None)).Scope!.Refusal!.ShouldContain("used only for runs its owner 'alice' starts");
        ReviewStoredCredentialRules.IntakeProblem(record, Now(fixture), "acme/api", null, null, false)!.ShouldContain("started by a trigger");
        ReviewStoredCredentialRules.IntakeProblem(record, Now(fixture), "other/repo", "alice", Alice, false)!.ShouldContain("not allowed for repo");
        ReviewStoredCredentialRules.IntakeProblem(record, Now(fixture), "acme/api", "alice", Alice, false).ShouldBeNull();

        var scope = (await fixture.Resolver().ForStepAsync(null!, new ReviewRun { Id = Guid.NewGuid(), CredentialProfile = scoped.Profile, StartedBy = "alice" },
            CancellationToken.None)).Scope!;
        (await Should.ThrowAsync<CompletionProviderException>(() => Call(model, scope))).Message.ShouldContain("not allowed for provider 'litellm-chat'");
        using (ReviewCredentialScope.Enter(scope))
            DelegationReviewAgentRunner.CredentialProblem()!.ShouldContain("cannot be handed to a delegated reviewer");

        // Within its providers but outside its base URLs.
        await alice.UpdateAsync(scoped.Id, new UpdateStoredCredentialRequest(AllowedProviders: ["litellm-chat"], AllowedBaseUrls: ["https://gateway.example/v1"]),
            CancellationToken.None);
        (await Should.ThrowAsync<CompletionProviderException>(() => Call(model, scope))).Message.ShouldContain("not allowed to call https://llm.example");
        await alice.UpdateAsync(scoped.Id, new UpdateStoredCredentialRequest(AllowedBaseUrls: ["https://llm.example"]), CancellationToken.None);
        await Call(model, scope);
        handler.Authorizations.ShouldBe(["Bearer " + Value]);

        // Expired while the run is going: the next call fails.
        fixture.Clock.Advance(TimeSpan.FromHours(2));
        (await Should.ThrowAsync<CompletionProviderException>(() => Call(model, scope))).Message.ShouldContain("expired at");
        handler.Authorizations.Count.ShouldBe(1);
    }

    [Test]
    public async Task A_test_call_goes_through_the_provider_path_is_audited_and_rate_limited()
    {
        using var fixture = new Fixture();
        fixture.Settings.Value.Store.TestCallsPerHour = 1;
        var handler = new RecordingHandler();
        var service = fixture.Service(Alice, [new OpenAiChatCompletionModel(new HttpClient(handler), Provider())]);
        var created = await service.CreateAsync(new CreateStoredCredentialRequest("k", Value), CancellationToken.None);

        var result = await service.TestAsync(created.Id, null, CancellationToken.None);

        result.Ok.ShouldBeTrue(result.Message);
        result.Provider.ShouldBe("litellm-chat");
        handler.Authorizations.ShouldBe(["Bearer " + Value]);
        fixture.Store.Credentials.Single().LastTestedAt.ShouldNotBeNull();
        fixture.Store.Events.ShouldContain(e => e.Action == ReviewStoredCredentialActions.Tested && e.Detail!.StartsWith("ok via litellm-chat"));
        (await Should.ThrowAsync<TooManyRequestsException>(() => service.TestAsync(created.Id, null, CancellationToken.None))).RetryAfterSeconds
            .ShouldBeGreaterThan(0);
        handler.Authorizations.Count.ShouldBe(1);
    }

    [Test]
    public async Task Owners_manage_their_credentials_administrators_see_metadata_and_byoa_keys_are_refused()
    {
        using var fixture = new Fixture();
        var created = await fixture.Service(Alice).CreateAsync(new CreateStoredCredentialRequest("alice-key", Value), CancellationToken.None);
        var teamKey = await fixture.Service(Alice with { Teams = ["platform"] })
            .CreateAsync(new CreateStoredCredentialRequest("team-key", Rotated, OwnerTeam: "platform"), CancellationToken.None);

        var bob = fixture.Service(Bob);
        (await bob.ListAsync(CancellationToken.None)).ShouldBeEmpty();
        await Should.ThrowAsync<NotFoundException>(() => bob.GetAsync(created.Id, CancellationToken.None));
        await Should.ThrowAsync<ForbiddenException>(() => bob.CreateAsync(new CreateStoredCredentialRequest("x", Value, OwnerTeam: "platform"),
            CancellationToken.None));
        (await fixture.Service(Bob with { Teams = ["platform"] }).ListAsync(CancellationToken.None)).Select(c => c.Name).ShouldBe(["team-key"]);

        var admin = fixture.Service(Admin);
        var listed = await admin.ListAsync(CancellationToken.None);
        listed.Select(c => c.Name).ShouldBe(["alice-key", "team-key"], ignoreOrder: true);
        listed.ShouldAllBe(c => !c.CanManage && c.CanRevoke);
        JsonSerializer.Serialize(listed).ShouldNotContain(Value);
        JsonSerializer.Serialize(listed).ShouldNotContain(Rotated);
        await Should.ThrowAsync<ForbiddenException>(() => admin.UpdateAsync(created.Id, new UpdateStoredCredentialRequest(Value: Rotated), CancellationToken.None));
        (await admin.RevokeAsync(teamKey.Id, CancellationToken.None)).Status.ShouldBe("revoked");

        await Should.ThrowAsync<ForbiddenException>(() => fixture.Service(Alice with { ByoaKeyId = Guid.NewGuid() }).ListAsync(CancellationToken.None));
        await Should.ThrowAsync<ValidationException>(() => fixture.Service(Alice).CreateAsync(new CreateStoredCredentialRequest("x", "line\nbreak"),
            CancellationToken.None));
        await Should.ThrowAsync<ValidationException>(() => fixture.Service(Alice with { Teams = ["platform"] })
            .CreateAsync(new CreateStoredCredentialRequest("x", Value, OwnerTeam: "platform", OwnerRunsOnly: true), CancellationToken.None));
    }

    [Test]
    public void Stored_credential_names_are_profiles_triggers_may_name_and_the_store_settings_are_validated()
    {
        var id = Guid.NewGuid();
        var settings = new ReviewCredentialSettings { Triggers = { ["schedule"] = "cred:" + id.ToString("D") } };

        ReviewStoredCredential.TryParseProfile("CRED:" + id.ToString("D"), out var parsed).ShouldBeTrue();
        parsed.ShouldBe(id);
        ReviewStoredCredential.TryParseProfile("cred:nope", out _).ShouldBeFalse();
        settings.Canonical("cred:" + id.ToString("B")).ShouldBe("cred:" + id.ToString("N"));
        settings.Problem("cred:" + id.ToString("N"), "acme/api").ShouldBeNull("the store is checked at intake");
        settings.Problems().ShouldBeEmpty();
        settings.Store.KeyWrapper = "vault";
        settings.Problems().ShouldContain(p => p.Contains("KeyWrapper must be"));
        settings.Store.KeyWrapper = "file";
        settings.Problems().ShouldContain(p => p.Contains("needs Review:Credentials:Store:MasterKeyFile"));
        ReviewCredentialScope.BaseUrlAllowed("https://llm.example/v1", ["https://llm.example"]).ShouldBeTrue();
        ReviewCredentialScope.BaseUrlAllowed("https://llm.example.evil", ["https://llm.example"]).ShouldBeFalse();
        ReviewCredentialScope.BaseUrlAllowed(null, ["https://llm.example"]).ShouldBeTrue("a CLI's own default endpoint");
    }

    private static readonly ReviewViewer Alice = new("alice", null, []);
    private static readonly ReviewViewer Bob = new("bob", null, []);
    private static readonly ReviewViewer Admin = new("root", null, []);

    private static DateTime Now(Fixture fixture) => fixture.Clock.GetUtcNow().UtcDateTime;

    private static async Task Call(ICompletionModel model, ReviewCredentialScope scope)
    {
        Task<CompletionResult> call;
        using (ReviewCredentialScope.Enter(scope))
            call = model.CompleteAsync(Request, new CompletionOptions("litellm-chat"), CancellationToken.None);
        await call;
    }

    private static ReviewStoredCredential Copy(ReviewStoredCredential c) => new()
    {
        Id = c.Id, Name = c.Name, OwnerKind = c.OwnerKind, Owner = c.Owner, Ciphertext = c.Ciphertext, WrappedDataKey = c.WrappedDataKey, KeyWrapper = c.KeyWrapper,
    };

    private static IOptions<ReviewCompletionSettings> Provider()
    {
        var settings = new ReviewCompletionSettings();
        settings.Providers["litellm-chat"] = new ReviewCompletionProvider
        {
            Dialect = ReviewCompletionDialects.OpenAiChat, BaseUrl = "https://llm.example", ApiKey = "fake-provider-own-key", Model = "luna",
        };
        return Options.Create(settings);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly List<string> _files = [];

        public Fixture()
        {
            Settings = new Monitor(new ReviewCredentialSettings
            {
                Store = new ReviewCredentialStoreSettings { KeyWrapper = "file", MasterKeyFile = NewMasterKeyFile() },
            });
            Vault = new ReviewStoredCredentialVault([new FileReviewCredentialKeyWrapper(Settings)], Settings);
            Keys = new ReviewCredentialKeys(Settings, new ConfigurationBuilder().Build(), Clock, Log.For<ReviewCredentialKeys>());
            Limiter = new ReviewCredentialTestLimiter(Clock);
        }

        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
        public Monitor Settings { get; }
        public ReviewStoredCredentialVault Vault { get; }
        public ReviewCredentialKeys Keys { get; }
        public ReviewCredentialTestLimiter Limiter { get; }
        public FakeStore Store { get; } = new();
        public ListLog Log { get; } = new();

        /// <summary>Instance-wide access for everyone; only <c>root</c> is on Review:WorkflowEditors, so only root is an administrator.</summary>
        public ReviewStoredCredentialService Service(ReviewViewer viewer, IEnumerable<ICompletionModel>? models = null) =>
            new(Store, Vault, viewer, new ReviewReadScope(null!, Options.Create(new ReviewSettings { WorkflowEditors = ["root"] }), null!), Settings, Keys,
                Limiter, Clock, Log.For<ReviewStoredCredentialService>(), models, Provider());

        public ReviewCredentialResolver Resolver() =>
            new(Settings, Keys, Clock, NullLogger<ReviewCredentialResolver>.Instance, storedCredentials: Store, vault: Vault);

        /// <summary>A random 256-bit test master key in a temp file (not a secret: it protects fake values only).</summary>
        public string NewMasterKeyFile()
        {
            var path = Path.Combine(Path.GetTempPath(), "antiphon-159-master-" + Guid.NewGuid().ToString("N") + ".key");
            File.WriteAllText(path, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) + "\n");
            _files.Add(path);
            return path;
        }

        public void Dispose()
        {
            Keys.Dispose();
            foreach (var file in _files)
                File.Delete(file);
        }
    }

    private sealed class FakeStore : IReviewStoredCredentialStore
    {
        public List<ReviewStoredCredential> Credentials { get; } = [];
        public List<ReviewStoredCredentialEvent> Events { get; } = [];

        public Task<IReadOnlyList<ReviewStoredCredential>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReviewStoredCredential>>(Credentials.OrderByDescending(c => c.CreatedAt).ToList());

        public Task<ReviewStoredCredential?> FindAsync(Guid id, bool tracked, CancellationToken ct) =>
            Task.FromResult(Credentials.FirstOrDefault(c => c.Id == id));

        public void Add(ReviewStoredCredential credential) => Credentials.Add(credential);

        public void AddEvent(ReviewStoredCredentialEvent entry) => Events.Add(entry);

        public Task SaveAsync(CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<ReviewStoredCredentialEvent>> EventsAsync(Guid id, int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReviewStoredCredentialEvent>>(Events.Where(e => e.CredentialId == id).Reverse().Take(limit).ToList());

        public Task<IReadOnlyDictionary<string, ReviewStoredCredentialUsage>> UsageAsync(IReadOnlyCollection<string> profiles, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, ReviewStoredCredentialUsage>>(new Dictionary<string, ReviewStoredCredentialUsage>());

        public Task<decimal> SpentAsync(string profile, int? days, DateTime now, CancellationToken ct) => Task.FromResult(0m);

        public Task RecordUseAsync(Guid id, Guid runId, string actor, DateTime at, CancellationToken ct)
        {
            Credentials.Single(c => c.Id == id).LastUsedAt = at;
            if (!Events.Any(e => e.CredentialId == id && e.RunId == runId && e.Action == ReviewStoredCredentialActions.Used))
                Events.Add(new ReviewStoredCredentialEvent { Id = Guid.NewGuid(), CredentialId = id, RunId = runId, Action = ReviewStoredCredentialActions.Used, Actor = actor, CreatedAt = at });
            return Task.CompletedTask;
        }
    }

    private sealed class Monitor(ReviewCredentialSettings value) : IOptionsMonitor<ReviewCredentialSettings>
    {
        public ReviewCredentialSettings Value { get; } = value;

        public ReviewCredentialSettings CurrentValue => Value;

        public ReviewCredentialSettings Get(string? name) => Value;

        public IDisposable? OnChange(Action<ReviewCredentialSettings, string?> listener) => null;
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Authorizations { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Authorizations)
                Authorizations.Add(request.Headers.Authorization?.ToString() ?? "");
            var body = JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = "OK" }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 3, completion_tokens = 1 },
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class ListLog
    {
        public List<string> Lines { get; } = [];

        public ILogger<T> For<T>() => new Logger<T>(Lines);

        private sealed class Logger<T>(List<string> lines) : ILogger<T>
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (lines)
                    lines.Add(formatter(state, exception));
            }
        }
    }
}
