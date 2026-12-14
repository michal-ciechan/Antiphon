using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2188 S2: the OIDC boundaries a later callback composes while <c>Mode=Oidc</c> still fails startup. No socket,
/// no real DNS, no host: a fake resolver and a recording inner handler are the only I/O.
/// </summary>
[Category("Unit")]
public sealed class OidcActivationBoundaryTests
{
    private const string Authority = "https://idp.example";
    private const string OtherIssuer = "https://other.example";
    private const string ClientId = "review-ui";
    private const string Secret = "test-client-secret";
    private const string PublicOrigin = "https://review.example.com";
    private const string RequestOrigin = "http://localhost:9";
    private const string GitHubStatePurpose = "Antiphon.Review.SignIn.State";
    private const string Verifier = "verifier-sentinel-0123456789-abcdefghijklmnopqrstu";

    private static DirectoryInfo _root = null!;
    private static IDataProtectionProvider _keys = null!;

    [Before(Class)]
    public static void CreateClassDirectory()
    {
        _root = Directory.CreateTempSubdirectory("antiphon-oidc-s2-");
        _keys = DataProtectionProvider.Create(_root.CreateSubdirectory("keys"),
            builder => builder.SetApplicationName(ReviewSignInProtection.ApplicationName));
    }

    [After(Class)]
    public static void DeleteClassDirectory()
    {
        if (_root is { } root && Directory.Exists(root.FullName))
            Directory.Delete(root.FullName, recursive: true);
    }

    [Test]
    public async Task Empty_authority_does_not_start_discovery()
    {
        var resolver = new FakeResolver(IPAddress.Parse("203.0.113.5"));
        var inner = new RecordingHandler();
        var auth = ValidAuth();
        auth.Authority = "";
        using var client = Client(auth, inner, resolver);

        var result = await Begin(client, resolver, auth);

        var resolverCalls = resolver.Calls;
        resolverCalls.ShouldBe(0);
        result.Location.ShouldBeNull();
        result.Attempt.ShouldBeNull();
        inner.Sends.ShouldBe(0);

        foreach (var unusable in new[] { "   ", "http://idp.example", "https://idp.example?tenant=a" })
        {
            auth.Authority = unusable;
            var refused = await Begin(client, resolver, auth);
            refused.Location.ShouldBeNull();
            resolver.Calls.ShouldBe(0, unusable);
        }
        inner.Sends.ShouldBe(0);

        // A usable authority does resolve and reach the provider; the recording provider answers 404.
        var usable = ValidAuth();
        using var usableClient = Client(usable, inner, resolver);
        var reached = await Begin(usableClient, resolver, usable);
        resolver.Hosts.ShouldContain("idp.example");
        inner.Sends.ShouldBe(1);
        reached.Location.ShouldBeNull();
        reached.Reason.ShouldBe("idp-unreachable");
    }

    [Test]
    public void Missing_issuer_claim_is_not_a_session()
    {
        var principal = OidcSessionAdmission.TryCreate(Authority, Success("sub-a", "octocat", issuer: ""), "octocat");
        principal.ShouldBeNull();
        OidcSessionAdmission.TryCreate(Authority, Success("sub-a", "octocat", issuer: null), "octocat").ShouldBeNull();
        OidcSessionAdmission.TryCreate(Authority, Success("sub-a", "octocat", issuer: "  "), "octocat").ShouldBeNull();
        OidcSessionAdmission.TryCreate(Authority, Success("", "octocat"), "octocat").ShouldBeNull();
        OidcSessionAdmission.TryCreate("", Success("sub-a", "octocat", issuer: ""), "octocat").ShouldBeNull();

        AssertSession(OidcSessionAdmission.TryCreate(Authority, Success("sub-a", "octocat"), "octocat"), "sub-a", "octocat");
    }

    [Test]
    public void Audience_mismatch_does_not_create_a_session()
    {
        var failed = Success("sub-a", "octocat") with { Succeeded = false, Reason = "audience-mismatch" };
        var principal = OidcSessionAdmission.TryCreate(Authority, failed, "octocat");
        principal.ShouldBeNull();
        OidcSessionAdmission.TryCreate(Authority, Success("sub-a", "octocat") with { SessionAction = OidcSessionAction.Keep },
            "octocat").ShouldBeNull();
        OidcSessionAdmission.TryCreate(Authority, Success("sub-a", "octocat"), null).ShouldBeNull();

        AssertSession(OidcSessionAdmission.TryCreate(Authority, Success("sub-a", "octocat"), "octocat"), "sub-a", "octocat");
    }

    [Test]
    public void Consumed_state_is_refused_on_replay()
    {
        var store = new OidcConsumedAttemptStore(NewDirectory());
        var attempt = Attempt("replay-state");

        store.TryConsume(attempt).ShouldBeTrue();
        store.TryConsume(attempt).ShouldBeFalse();

        var lines = File.ReadAllLines(store.Path);
        lines.ShouldBe([Hash(attempt.State)]);
        var text = File.ReadAllText(store.Path);
        text.ShouldNotContain(Verifier);
        text.ShouldNotContain(attempt.State);
        text.ShouldNotContain(attempt.Nonce);

        store.TryConsume(Attempt("another-state")).ShouldBeTrue();
        File.ReadAllLines(store.Path).Length.ShouldBe(2);
        store.TryConsume(attempt with { State = "" }).ShouldBeFalse();
    }

    [Test]
    public async Task Only_one_racer_consumes_the_attempt()
    {
        var directory = NewDirectory();
        var attempt = Attempt("race-state");
        var gaps = 0;
        var heldUntilSecond = false;
        var firstInGap = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new OidcConsumedAttemptStore(directory,
            afterAbsent: () =>
            {
                if (Interlocked.Increment(ref gaps) == 1)
                {
                    firstInGap.TrySetResult();
                    // Hold the first caller between its absent-check and its append until the second caller has
                    // either reached the same point or been stopped by the lock.
                    heldUntilSecond = secondArrived.Task.Wait(TimeSpan.FromSeconds(10));
                }
                else
                {
                    secondArrived.TrySetResult();
                }
            },
            onContended: () => secondArrived.TrySetResult());

        var first = Task.Run(() => store.TryConsume(attempt));
        await Task.WhenAny(firstInGap.Task, first);
        var second = Task.Run(() => store.TryConsume(attempt));
        var outcomes = await Task.WhenAll(first, second);

        outcomes.Count(won => won).ShouldBe(1);
        heldUntilSecond.ShouldBeTrue();
        gaps.ShouldBe(1);
        File.ReadAllLines(store.Path).ShouldBe([Hash(attempt.State)]);
    }

    [Test]
    public void Restarted_store_still_refuses_the_attempt()
    {
        var directory = NewDirectory();
        var attempt = Attempt("restart-state");
        new OidcConsumedAttemptStore(directory).TryConsume(attempt).ShouldBeTrue();

        var restarted = new OidcConsumedAttemptStore(directory);
        restarted.TryConsume(attempt).ShouldBeFalse();

        restarted.TryConsume(Attempt("fresh-after-restart")).ShouldBeTrue();
    }

    [Test]
    public void Github_purpose_does_not_open_an_oidc_attempt()
    {
        var protector = new OidcAttemptProtector(_keys, TimeProvider.System);
        var attempt = Attempt("purpose-state");
        var gitHub = _keys.CreateProtector(GitHubStatePurpose).ToTimeLimitedDataProtector();
        var gitHubPayload = gitHub.Protect(Fields(attempt), TimeSpan.FromMinutes(10));
        var consumption = new CountingConsumption(new OidcConsumedAttemptStore(NewDirectory()));

        protector.Unprotect(gitHubPayload).ShouldBeNull();
        OidcActivation.ClaimAttempt(protector, consumption, gitHubPayload).ShouldBeNull();
        consumption.Calls.ShouldBe(0);
        protector.Unprotect(gitHubPayload[..^4] + "AAAA").ShouldBeNull();
        protector.Unprotect("").ShouldBeNull();
        protector.Unprotect(null).ShouldBeNull();
        consumption.Calls.ShouldBe(0);

        var own = protector.Protect(attempt);
        Should.Throw<CryptographicException>(() => gitHub.Unprotect(own));
        protector.Unprotect(own).ShouldBe(attempt);
        OidcActivation.ClaimAttempt(protector, consumption, own).ShouldBe(attempt);
        OidcActivation.ClaimAttempt(protector, consumption, own).ShouldBeNull();
        consumption.Calls.ShouldBe(2);
    }

    [Test]
    public void State_envelope_lifetime_is_ten_minutes()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero));
        var recorder = new RecordingProtectionProvider();
        var protector = new OidcAttemptProtector(recorder, clock);

        protector.Protect(Attempt("lifetime-state"));

        (recorder.Expiration - clock.GetUtcNow()).ShouldBe(TimeSpan.FromMinutes(10));
        recorder.Expiration.ShouldBe(clock.GetUtcNow() + OidcStateCookie.Describe(true, null).MaxAge);
        recorder.Purposes.ShouldBe([OidcStateCookie.Purpose]);
        Should.Throw<ArgumentException>(() => protector.Protect(Attempt("lifetime-state") with { ReturnPath = "/a\nb" }));
        Should.Throw<ArgumentException>(() => protector.Protect(Attempt("line\nbreak")));
    }

    [Test]
    public async Task Private_address_is_not_dialed()
    {
        var (sends, result, resolver) = await Discover(Authority, IPAddress.Parse("10.1.2.3"));
        sends.ShouldBe(0);
        result.Reason.ShouldBe(OidcEgressPolicy.Refused);
        result.Location.ShouldBeNull();
        resolver.Hosts.ShouldBe(["idp.example"]);

        foreach (var refused in new[] { "172.16.0.1", "192.168.1.1", "100.64.0.1", "0.0.0.0", "::", "fd00::1", "ff02::1",
                     "224.0.0.1", "::ffff:10.1.2.3", "::ffff:127.0.0.1" })
            OidcEgressPolicy.Allow("idp.example", [IPAddress.Parse(refused)]).ShouldBeFalse(refused);
        (await Discover(Authority, IPAddress.Parse("::ffff:192.168.1.1"))).Sends.ShouldBe(0);

        (await Discover(Authority, IPAddress.Parse("203.0.113.5"))).Sends.ShouldBe(1);
    }

    [Test]
    public async Task Link_local_address_is_not_dialed()
    {
        var (sends, result, _) = await Discover(Authority, IPAddress.Parse("169.254.169.254"));
        sends.ShouldBe(0);
        result.Reason.ShouldBe(OidcEgressPolicy.Refused);

        (await Discover(Authority, IPAddress.Parse("fe80::1"))).Sends.ShouldBe(0);
        (await Discover(Authority, IPAddress.Parse("::ffff:169.254.169.254"))).Sends.ShouldBe(0);
        OidcEgressPolicy.Allow("localhost", [IPAddress.Parse("169.254.169.254")]).ShouldBeFalse();

        (await Discover(Authority, IPAddress.Parse("2001:db8::5"))).Sends.ShouldBe(1);
    }

    [Test]
    public async Task Private_dns_answer_is_not_dialed()
    {
        var (sends, result, _) = await Discover(Authority, IPAddress.Parse("203.0.113.5"), IPAddress.Parse("10.0.0.1"));
        sends.ShouldBe(0);
        result.Reason.ShouldBe(OidcEgressPolicy.Refused);

        (await Discover(Authority, IPAddress.Parse("10.0.0.1"), IPAddress.Parse("203.0.113.5"))).Sends.ShouldBe(0);
        (await Discover(Authority)).Sends.ShouldBe(0);
        OidcEgressPolicy.Allow("idp.example", []).ShouldBeFalse();
        OidcEgressPolicy.Allow("idp.example", null).ShouldBeFalse();

        (await Discover(Authority, IPAddress.Parse("203.0.113.5"), IPAddress.Parse("198.51.100.7"))).Sends.ShouldBe(1);
    }

    [Test]
    public async Task Loopback_idp_is_dialed()
    {
        (await Discover("http://127.0.0.1:9", IPAddress.Loopback)).Sends.ShouldBe(1);

        var (sends, result, _) = await Discover(Authority, IPAddress.Loopback);
        sends.ShouldBe(0);
        result.Reason.ShouldBe(OidcEgressPolicy.Refused);

        OidcEgressPolicy.Allow("localhost", [IPAddress.Loopback, IPAddress.IPv6Loopback]).ShouldBeTrue();
        OidcEgressPolicy.Allow("idp.example", [IPAddress.IPv6Loopback]).ShouldBeFalse();
    }

    [Test]
    public void Binding_login_is_not_the_raw_claim()
    {
        OidcAccountLink.LoginFor(Bound(), Success("sub-a", "other")).ShouldBe("octocat");

        var trailing = Bound();
        trailing.OidcBindings[0].Issuer = Authority + "/";
        OidcAccountLink.LoginFor(trailing, Success("sub-a", "other")).ShouldBe("octocat");

        var trusting = Bound();
        trusting.TrustLoginClaim = true;
        OidcAccountLink.LoginFor(trusting, Success("sub-a", "other")).ShouldBe("octocat");

        var invalid = Bound();
        invalid.OidcBindings[0].Login = "not a login";
        OidcAccountLink.LoginFor(invalid, Success("sub-a", "other")).ShouldBeNull();
        OidcAccountLink.LoginFor(Bound(), Success("sub-a", "other") with { Succeeded = false, Reason = "lifetime" }).ShouldBeNull();
    }

    [Test]
    public void Second_issuer_does_not_inherit_the_binding()
    {
        OidcAccountLink.LoginFor(Bound(), Success("sub-a", "octocat", issuer: OtherIssuer)).ShouldBeNull();

        var trusting = Bound();
        trusting.TrustLoginClaim = true;
        OidcAccountLink.LoginFor(trusting, Success("sub-a", "octocat", issuer: OtherIssuer)).ShouldBeNull();
        OidcAccountLink.LoginFor(Bound(), Success("sub-a", "octocat", issuer: "")).ShouldBeNull();
        OidcAccountLink.LoginFor(Bound(), Success("sub-a", "octocat", issuer: "https://IDP.example")).ShouldBeNull();
    }

    [Test]
    public void Second_subject_does_not_inherit_the_login()
    {
        OidcAccountLink.LoginFor(Bound(), Success("sub-b", "octocat")).ShouldBeNull();

        var trusting = Bound();
        trusting.TrustLoginClaim = true;
        OidcAccountLink.LoginFor(trusting, Success("sub-b", "octocat")).ShouldBeNull();
        OidcAccountLink.LoginFor(trusting, Success("sub-b", "OctoCat")).ShouldBeNull();
        OidcAccountLink.LoginFor(Bound(), Success("", "octocat")).ShouldBeNull();
    }

    [Test]
    public void Email_does_not_select_a_binding()
    {
        OidcAccountLink.LoginFor(Bound(), Success("sub-b", null, email: "octocat")).ShouldBeNull();

        OidcAccountLink.LoginFor(Bound(), Success("sub-b", "", email: "octocat")).ShouldBeNull();
        var trusting = Bound();
        trusting.TrustLoginClaim = true;
        OidcAccountLink.LoginFor(trusting, Success("sub-b", null, email: "octocat")).ShouldBeNull();
    }

    [Test]
    public void Foreign_issuer_cookie_is_rejected()
    {
        var principal = OidcSessionAdmission.TryCreate(Authority, Success("sub-a", "octocat", issuer: OtherIssuer), "octocat");
        principal.ShouldBeNull();
        OidcSessionAdmission.TryCreate(Authority, Success("sub-a", "octocat", issuer: Authority + "/x"), "octocat").ShouldBeNull();
        OidcSessionAdmission.TryCreate(Authority, Success("sub-a", "octocat", issuer: Authority + "//"), "octocat").ShouldBeNull();

        AssertSession(OidcSessionAdmission.TryCreate(Authority + "/", Success("sub-a", "octocat"), "octocat"), "sub-a", "octocat");
        AssertSession(OidcSessionAdmission.TryCreate(Authority, Success("sub-a", "octocat", issuer: Authority + "/"), "octocat"),
            "sub-a", "octocat", Authority + "/");
    }

    [Test]
    public void Unbound_subject_gets_no_grant_when_trust_is_off()
    {
        var auth = new ReviewAuthSettings { Authority = Authority, ClientId = ClientId };
        auth.TrustLoginClaim.ShouldBeFalse();
        auth.OidcBindings.ShouldBeEmpty();
        OidcAccountLink.LoginFor(auth, Success("sub-a", "octocat")).ShouldBeNull();

        auth.RequiredRepoPermission = "none";
        OidcAccountLink.LoginFor(auth, Success("sub-a", "octocat")).ShouldBeNull();

        auth.TrustLoginClaim = true;
        OidcAccountLink.LoginFor(auth, Success("sub-a", "octocat")).ShouldBe("octocat");
        OidcAccountLink.LoginFor(auth, Success("sub-a", "octocat") with { Succeeded = false, Reason = "audience-mismatch" })
            .ShouldBeNull();
    }

    [Test]
    public void Oidc_mode_without_a_key_ring_fails_startup()
    {
        // CARD-2188 S3 D-5: consumed attempts live beside the sign-in key ring, so OIDC without one refuses to start.
        const string sentence =
            "Review:Auth:Mode is Oidc but Review:Auth:KeyRingPath is not set; consumed sign-in attempts must survive a restart.";
        ReviewAuthSettings Tuple(string mode) => new()
        {
            Mode = mode, Authority = Authority, ClientId = ClientId, ClientSecret = Secret, KeyRingPath = null,
            AllowedLogins = ["octocat"],
        };
        Tuple("Oidc").Problem().ShouldBe(sentence);
        Tuple(" oidc ").Problem().ShouldBe(sentence);
        new ReviewAuthSettings().Mode.ShouldBe(ReviewAuthModes.None);
    }

    private static Task<OidcAuthorizeResult> Begin(IOidcSignIn client, IOidcAddressResolver resolver, ReviewAuthSettings auth) =>
        OidcActivation.BeginAsync(client, resolver, auth, Secret, PublicOrigin, RequestOrigin, "/review", CancellationToken.None);

    private static async Task<(int Sends, OidcAuthorizeResult Result, FakeResolver Resolver)> Discover(string authority,
        params IPAddress[] answers)
    {
        var auth = ValidAuth();
        auth.Authority = authority;
        var inner = new RecordingHandler();
        var resolver = new FakeResolver(answers);
        using var client = Client(auth, inner, resolver);
        var result = await client.BuildAuthorizeAsync(RequestOrigin, "/review", CancellationToken.None);
        return (inner.Sends, result, resolver);
    }

    private static OidcSignInClient Client(ReviewAuthSettings auth, HttpMessageHandler inner, IOidcAddressResolver resolver) =>
        new(auth, Secret, PublicOrigin,
            new ReviewIdentityMapper(new Monitor(new ReviewSettings()), NullLogger<ReviewIdentityMapper>.Instance),
            TimeProvider.System, inner, resolver);

    private static ReviewAuthSettings ValidAuth() => new() { Authority = Authority, ClientId = ClientId };

    private static ReviewAuthSettings Bound()
    {
        var auth = ValidAuth();
        auth.OidcBindings.Add(new OidcBinding { Issuer = Authority, Subject = "sub-a", Login = "octocat" });
        return auth;
    }

    private static OidcSignInResult Success(string? subject, string? login, string? issuer = Authority, string? email = null) =>
        new(true, null, login, "rule", subject, "Octo Cat", email, issuer, OidcSessionAction.Replace);

    private static void AssertSession(ClaimsPrincipal? principal, string subject, string login, string issuer = Authority)
    {
        principal.ShouldNotBeNull();
        var identity = principal.Identity.ShouldBeOfType<ClaimsIdentity>();
        identity.AuthenticationType.ShouldBe(ReviewViewer.AuthScheme);
        identity.IsAuthenticated.ShouldBeTrue();
        identity.Name.ShouldBe(login);
        principal.FindFirstValue(ClaimTypes.NameIdentifier).ShouldBe(subject);
        principal.FindFirstValue(ReviewViewer.IssuerClaim).ShouldBe(issuer);
        principal.Claims.ShouldAllBe(c => !c.Value.Contains(Secret) && !c.Value.Contains(Verifier));
    }

    private static OidcSignInAttempt Attempt(string state) =>
        new(state, "nonce-" + state, Verifier, "challenge-sentinel", PublicOrigin + OidcRoutes.CallbackPath, "/review?q=1");

    private static string Fields(OidcSignInAttempt a) =>
        string.Join('\n', a.State, a.Nonce, a.CodeVerifier, a.CodeChallenge, a.RedirectUri, a.ReturnPath);

    private static string Hash(string state) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(state))).ToLowerInvariant();

    private static string NewDirectory() => Path.Combine(_root.FullName, Guid.NewGuid().ToString("N"));

    private sealed class FakeResolver(params IPAddress[] answers) : IOidcAddressResolver
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public List<string> Hosts { get; } = [];

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            lock (Hosts)
                Hosts.Add(host);
            return Task.FromResult(answers.ToArray());
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private int _sends;
        public int Sends => Volatile.Read(ref _sends);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _sends);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class CountingConsumption(IOidcAttemptConsumption inner) : IOidcAttemptConsumption
    {
        public int Calls { get; private set; }

        public bool TryConsume(OidcSignInAttempt attempt)
        {
            Calls++;
            return inner.TryConsume(attempt);
        }
    }

    private sealed class RecordingProtectionProvider : ITimeLimitedDataProtector
    {
        public List<string> Purposes { get; } = [];
        public DateTimeOffset Expiration { get; private set; }

        public IDataProtector CreateProtector(string purpose)
        {
            Purposes.Add(purpose);
            return this;
        }

        ITimeLimitedDataProtector ITimeLimitedDataProtector.CreateProtector(string purpose) => (ITimeLimitedDataProtector)CreateProtector(purpose);

        public byte[] Protect(byte[] plaintext, DateTimeOffset expiration)
        {
            Expiration = expiration;
            return plaintext;
        }

        public byte[] Unprotect(byte[] protectedData, out DateTimeOffset expiration)
        {
            expiration = Expiration;
            return protectedData;
        }

        public byte[] Protect(byte[] plaintext) => Protect(plaintext, DateTimeOffset.MaxValue);
        public byte[] Unprotect(byte[] protectedData) => Unprotect(protectedData, out _);
    }

    private sealed class Monitor(ReviewSettings value) : IOptionsMonitor<ReviewSettings>
    {
        public ReviewSettings CurrentValue => value;
        public ReviewSettings Get(string? name) => value;
        public IDisposable? OnChange(Action<ReviewSettings, string?> listener) => null;
    }
}
