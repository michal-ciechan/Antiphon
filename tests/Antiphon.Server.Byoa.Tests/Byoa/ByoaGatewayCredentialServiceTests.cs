using System.Net;
using System.Text;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Byoa;

/// <summary>
/// GitHub #208: the drawer's opt-in short-lived credential behind a gateway that does not pass keys through. The token
/// command and the RFC 8693 exchange are fakes (no identity provider, no process, no network); every token is a fake made
/// here. The service never logs a token, refuses where a one-off key is the answer, and echoes the forwarded token only
/// when the operator allows it.
/// </summary>
[Category("Unit")]
public sealed class ByoaGatewayCredentialServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
    private const string Forwarded = "fake-forwarded-browser-token";

    [Test]
    public async Task Where_keys_reach_the_app_the_answer_is_a_one_off_key_and_with_no_source_it_says_what_to_configure()
    {
        var (service, _, _, _) = Make(new ByoaGatewaySettings { TokenCommand = "mint" });
        var keys = await Should.ThrowAsync<ConflictException>(() => service.IssueAsync("alice", null, true, "Authorization", Forwarded, CancellationToken.None));
        keys.Code.ShouldBe("byoa_use_one_off_key");

        var (none, _, _, _) = Make(new ByoaGatewaySettings());
        var missing = await Should.ThrowAsync<ConflictException>(() => none.IssueAsync("alice", null, false, "Authorization", Forwarded, CancellationToken.None));
        missing.Code.ShouldBe("byoa_no_credential_source");
        missing.Message.ShouldContain("Byoa:Gateway:TokenCommand");
        missing.Message.ShouldNotContain(Forwarded);
    }

    [Test]
    public async Task The_token_command_gets_the_forwarded_token_on_stdin_and_its_token_is_returned_but_never_logged()
    {
        var (service, runner, _, log) = Make(new ByoaGatewaySettings { TokenCommand = "mint-antiphon-token", TokenCommandTimeoutSeconds = 7 });
        runner.Output = "{\"access_token\":\"fake-minted-token\",\"expires_in\":600,\"scope\":\"antiphon.read\"}";

        var credential = await service.IssueAsync("alice", "read", false, "Authorization", Forwarded, CancellationToken.None);

        credential.Source.ShouldBe(ByoaGateway.Sources.TokenCommand);
        credential.Token.ShouldBe("fake-minted-token");
        credential.Header.ShouldBe("Authorization");
        credential.Scheme.ShouldBe("Bearer");
        credential.EnvironmentVariable.ShouldBe(ByoaAuth.TokenEnvironmentVariable);
        credential.ExpiresAt.ShouldBe(Now.AddMinutes(10).UtcDateTime);
        credential.Scope.ShouldBe("antiphon.read");
        credential.Access.ShouldBe("read");
        credential.IssuedAt.ShouldBe(Now.UtcDateTime);

        runner.Command.ShouldBe("mint-antiphon-token");
        runner.StandardInput.ShouldBe(Forwarded);
        runner.Timeout.ShouldBe(TimeSpan.FromSeconds(7));
        runner.Environment![ByoaGatewayCredentialService.LoginEnvironmentVariable].ShouldBe("alice");
        runner.Environment[ByoaGatewayCredentialService.AccessEnvironmentVariable].ShouldBe("read");

        // The issue is recorded (who, source, expiry, scope), never the value or the forwarded token.
        var record = log.Messages.ShouldHaveSingleItem();
        record.ShouldContain("alice");
        record.ShouldContain(ByoaGateway.Sources.TokenCommand);
        record.ShouldContain("antiphon.read");
        record.ShouldContain(Now.AddMinutes(10).ToString("O"));
        record.ShouldNotContain("fake-minted-token");
        record.ShouldNotContain(Forwarded);
    }

    [Test]
    public async Task A_failing_token_command_is_503_without_its_output()
    {
        var (service, runner, _, log) = Make(new ByoaGatewaySettings { TokenCommand = "mint" });
        runner.ExitCode = 3;
        runner.Output = "fake-partial-token-on-failure";
        var failed = await Should.ThrowAsync<ServiceUnavailableException>(() =>
            service.IssueAsync("alice", null, false, "Authorization", null, CancellationToken.None));
        failed.Code.ShouldBe("byoa_token_command_failed");
        failed.Message.ShouldNotContain("fake-partial-token-on-failure");
        log.Messages.ShouldBeEmpty();
    }

    [Test]
    public async Task The_exchange_posts_an_rfc_8693_request_for_the_instance_audience_with_the_change_scope()
    {
        var exchange = new ByoaTokenExchangeSettings
        {
            Endpoint = "https://idp.example.test/realms/main/token",
            ClientId = "antiphon-exchange",
            ClientSecret = "fake-client-secret",
            Audience = "antiphon-instance",
            ReadScope = "antiphon.read",
            ChangeScope = "antiphon.write",
        };
        var (service, _, http, log) = Make(new ByoaGatewaySettings { TokenExchange = exchange, AllowForwardedToken = true });
        http.Respond = """{"access_token":"fake-exchanged-token","issued_token_type":"urn:ietf:params:oauth:token-type:access_token","token_type":"Bearer","expires_in":300}""";

        var credential = await service.IssueAsync("bob", "change", false, "Authorization", Forwarded, CancellationToken.None);

        credential.Source.ShouldBe(ByoaGateway.Sources.TokenExchange);
        credential.Token.ShouldBe("fake-exchanged-token");
        credential.ExpiresAt.ShouldBe(Now.AddMinutes(5).UtcDateTime);
        credential.Scope.ShouldBe("antiphon.write");
        credential.Access.ShouldBe("change");

        http.Uri.ShouldBe(new Uri("https://idp.example.test/realms/main/token"));
        http.Authorization.ShouldBe("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("antiphon-exchange:fake-client-secret")));
        var form = http.Form!;
        form["grant_type"].ShouldBe("urn:ietf:params:oauth:grant-type:token-exchange");
        form["subject_token"].ShouldBe(Forwarded);
        form["subject_token_type"].ShouldBe("urn:ietf:params:oauth:token-type:access_token");
        form["audience"].ShouldBe("antiphon-instance");
        form["scope"].ShouldBe("antiphon.write");

        log.Messages.ShouldHaveSingleItem().ShouldNotContain("fake-exchanged-token");
    }

    [Test]
    public async Task A_refused_exchange_is_503()
    {
        var exchange = new ByoaTokenExchangeSettings { Endpoint = "https://idp.example.test/token", ClientId = "antiphon" };
        var (service, _, http, _) = Make(new ByoaGatewaySettings { TokenExchange = exchange });
        http.Status = HttpStatusCode.BadRequest;
        http.Respond = """{"error":"invalid_grant"}""";
        (await Should.ThrowAsync<ServiceUnavailableException>(() =>
            service.IssueAsync("bob", null, false, "Authorization", Forwarded, CancellationToken.None))).Code.ShouldBe("byoa_token_exchange_failed");
    }

    [Test]
    public async Task The_forwarded_token_is_echoed_only_when_allowed_with_its_remaining_lifetime()
    {
        var exp = Now.AddMinutes(42).ToUnixTimeSeconds();
        var jwt = FakeJwt($"{{\"exp\":{exp},\"scope\":\"openid antiphon\"}}");
        var (service, _, _, log) = Make(new ByoaGatewaySettings { AllowForwardedToken = true, TokenHeader = "X-Gateway-Token" });

        var credential = await service.IssueAsync("carol", null, false, "X-Gateway-Token", jwt, CancellationToken.None);

        credential.Source.ShouldBe(ByoaGateway.Sources.ForwardedToken);
        credential.Token.ShouldBe(jwt);
        credential.Header.ShouldBe("X-Gateway-Token");
        credential.ExpiresAt.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(exp).UtcDateTime);
        credential.Scope.ShouldBe("openid antiphon");
        log.Messages.ShouldHaveSingleItem().ShouldNotContain(jwt);

        // An already expired forwarded token is refused rather than copied.
        var stale = FakeJwt($"{{\"exp\":{Now.AddMinutes(-1).ToUnixTimeSeconds()}}}");
        (await Should.ThrowAsync<ConflictException>(() =>
            service.IssueAsync("carol", null, false, "Authorization", stale, CancellationToken.None))).Code.ShouldBe("byoa_credential_expired");
    }

    /// <summary>An unsigned, fake JWT built here: header.payload.signature, base64url.</summary>
    private static string FakeJwt(string payloadJson) => $"{B64("{\"alg\":\"none\"}")}.{B64(payloadJson)}.fake-signature";

    private static string B64(string text) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static (ByoaGatewayCredentialService Service, FakeRunner Runner, FakeHttp Http, ListLogger Log) Make(ByoaGatewaySettings gateway)
    {
        var runner = new FakeRunner();
        var http = new FakeHttp();
        var log = new ListLogger();
        var service = new ByoaGatewayCredentialService(
            new Monitor(new ByoaSettings { Gateway = gateway }), runner, new Factory(http), new FixedTime(Now), log);
        return (service, runner, http, log);
    }

    private sealed class FakeRunner : IByoaTokenCommandRunner
    {
        public string Output { get; set; } = "";
        public int ExitCode { get; set; }
        public string? Command { get; private set; }
        public IReadOnlyDictionary<string, string>? Environment { get; private set; }
        public string? StandardInput { get; private set; }
        public TimeSpan Timeout { get; private set; }

        public Task<ByoaTokenCommandResult> RunAsync(string command, IReadOnlyDictionary<string, string> environment, string? standardInput,
            TimeSpan timeout, CancellationToken ct)
        {
            (Command, Environment, StandardInput, Timeout) = (command, environment, standardInput, timeout);
            return Task.FromResult(new ByoaTokenCommandResult(ExitCode, Output));
        }
    }

    private sealed class FakeHttp : HttpMessageHandler
    {
        public string Respond { get; set; } = "{}";
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public Uri? Uri { get; private set; }
        public string? Authorization { get; private set; }
        public Dictionary<string, string>? Form { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri = request.RequestUri;
            Authorization = request.Headers.Authorization?.ToString();
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Form = body.Split('&').Select(p => p.Split('=', 2))
                .ToDictionary(p => WebUtility.UrlDecode(p[0]), p => WebUtility.UrlDecode(p[1]));
            return new HttpResponseMessage(Status) { Content = new StringContent(Respond, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Monitor(ByoaSettings value) : IOptionsMonitor<ByoaSettings>
    {
        public ByoaSettings CurrentValue => value;
        public ByoaSettings Get(string? name) => value;
        public IDisposable? OnChange(Action<ByoaSettings, string?> listener) => null;
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class ListLogger : ILogger<ByoaGatewayCredentialService>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
