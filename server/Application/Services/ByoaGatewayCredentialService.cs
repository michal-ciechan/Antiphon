using System.Net.Http.Headers;
using System.Text;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// GitHub #208: the drawer's opt-in short-lived credential behind a header-identity gateway that does not pass BYOA keys
/// through (set-up C). The source is, in order, <c>Byoa:Gateway:TokenCommand</c>, an RFC 8693 exchange of the forwarded
/// access token (<c>Byoa:Gateway:TokenExchange</c>), or, only with <c>Byoa:Gateway:AllowForwardedToken</c>, the forwarded
/// token itself. The token is returned to the caller and nowhere else: the log line records who, when, the source, the
/// expiry and the scope, never the value. docs/features/014-byoa/reference.md ("Short-lived credential behind a gateway").
/// </summary>
public sealed class ByoaGatewayCredentialService(
    IOptionsMonitor<ByoaSettings> settings,
    IByoaTokenCommandRunner commandRunner,
    IHttpClientFactory httpClients,
    TimeProvider time,
    ILogger<ByoaGatewayCredentialService> logger)
{
    /// <summary>The named <see cref="HttpClient"/> the exchange posts with.</summary>
    public const string ExchangeClientName = "byoa-token-exchange";

    public const string LoginEnvironmentVariable = "ANTIPHON_BYOA_LOGIN";
    public const string AccessEnvironmentVariable = "ANTIPHON_BYOA_ACCESS";

    /// <summary>
    /// Issues a credential for <paramref name="login"/>. <paramref name="keysReachApp"/>: a one-off <c>byoa_</c> key is the
    /// answer there (409 <c>byoa_use_one_off_key</c>). <paramref name="forwardedAccessToken"/> is the browser's bearer the
    /// gateway forwarded, or null.
    /// </summary>
    public async Task<ByoaGatewayCredentialDto> IssueAsync(
        string login,
        string? access,
        bool keysReachApp,
        string tokenHeader,
        string? forwardedAccessToken,
        CancellationToken ct)
    {
        var gateway = settings.CurrentValue.Gateway;
        var level = ByoaGateway.Access.Normalize(access);
        var forwarded = string.IsNullOrWhiteSpace(forwardedAccessToken) ? null : forwardedAccessToken.Trim();
        if (keysReachApp)
            throw new ConflictException(
                "BYOA keys reach the app here: include a short-lived key (POST /api/byoa/keys with oneOff) instead.", "byoa_use_one_off_key");
        var source = ByoaGateway.ServerSource(gateway, forwarded is not null)
                     ?? throw new ConflictException(
                         forwarded is null && (gateway.TokenExchange.IsConfigured || gateway.AllowForwardedToken)
                             ? "This request carried no forwarded access token to exchange: enable the gateway's forward-access-token option."
                             : "No short-lived credential source is configured (Byoa:Gateway:TokenCommand, Byoa:Gateway:TokenExchange or Byoa:Gateway:AllowForwardedToken).",
                         "byoa_no_credential_source");

        var now = time.GetUtcNow();
        var issued = source switch
        {
            ByoaGateway.Sources.TokenCommand => await RunCommandAsync(gateway, login, level, forwarded, now, ct),
            ByoaGateway.Sources.TokenExchange => await ExchangeAsync(gateway.TokenExchange, level, forwarded!, now, ct),
            _ => new ByoaIssuedToken(forwarded!, ByoaGateway.JwtExpiry(forwarded), ByoaGateway.JwtScope(forwarded)),
        };
        if (issued.ExpiresAt is { } expiry && expiry <= now)
            throw new ConflictException("The issued credential has already expired; sign in again and re-copy.", "byoa_credential_expired");

        // The record of the issue: who, when, how, until when and for what. Never the value.
        logger.LogInformation(
            "BYOA gateway credential issued to {Login} at {IssuedAt} by {Source} ({Access}), expires {ExpiresAt}, scope {Scope}",
            login, now, source, level, issued.ExpiresAt?.ToString("O") ?? "unknown", issued.Scope ?? "(none)");

        return new ByoaGatewayCredentialDto(
            source,
            issued.Token,
            string.IsNullOrWhiteSpace(tokenHeader) ? "Authorization" : tokenHeader.Trim(),
            "Bearer",
            ByoaAuth.TokenEnvironmentVariable,
            issued.ExpiresAt?.UtcDateTime,
            issued.Scope,
            level,
            now.UtcDateTime);
    }

    private async Task<ByoaIssuedToken> RunCommandAsync(
        ByoaGatewaySettings gateway, string login, string access, string? forwarded, DateTimeOffset now, CancellationToken ct)
    {
        var environment = new Dictionary<string, string>
        {
            [LoginEnvironmentVariable] = login,
            [AccessEnvironmentVariable] = access,
        };
        var result = await commandRunner.RunAsync(
            gateway.TokenCommand!, environment, forwarded, TimeSpan.FromSeconds(gateway.TokenCommandTimeoutSeconds), ct);
        if (result.TimedOut)
            throw new ServiceUnavailableException(
                $"Byoa:Gateway:TokenCommand did not finish within {gateway.TokenCommandTimeoutSeconds} seconds.", "byoa_token_command_failed");
        if (result.ExitCode != 0)
            throw new ServiceUnavailableException(
                $"Byoa:Gateway:TokenCommand exited with code {result.ExitCode}.", "byoa_token_command_failed");
        return ByoaGateway.ParseTokenResponse(result.StandardOutput, now)
               ?? throw new ServiceUnavailableException(
                   "Byoa:Gateway:TokenCommand printed no token (the token alone, or JSON with access_token).", "byoa_token_command_failed");
    }

    private async Task<ByoaIssuedToken> ExchangeAsync(
        ByoaTokenExchangeSettings exchange, string access, string subjectToken, DateTimeOffset now, CancellationToken ct)
    {
        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", ByoaGateway.TokenExchangeGrantType),
            new("subject_token", subjectToken),
            new("subject_token_type", ByoaGateway.AccessTokenType),
            new("requested_token_type", ByoaGateway.AccessTokenType),
        };
        if (!string.IsNullOrWhiteSpace(exchange.Audience))
            form.Add(new("audience", exchange.Audience.Trim()));
        var scope = access == ByoaGateway.Access.Change ? exchange.ChangeScope ?? exchange.ReadScope : exchange.ReadScope;
        if (!string.IsNullOrWhiteSpace(scope))
            form.Add(new("scope", scope.Trim()));

        using var request = new HttpRequestMessage(HttpMethod.Post, exchange.Endpoint) { Content = new FormUrlEncodedContent(form) };
        // RFC 6749 section 2.3.1: client_id and client_secret, form-encoded, as Basic credentials.
        var clientId = Uri.EscapeDataString(exchange.ClientId ?? string.Empty);
        var clientSecret = Uri.EscapeDataString(exchange.ClientSecret ?? string.Empty);
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var client = httpClients.CreateClient(ExchangeClientName);
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, ct);
        }
        catch (HttpRequestException e)
        {
            throw new ServiceUnavailableException("The token exchange endpoint could not be reached.", "byoa_token_exchange_failed", e);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw new ServiceUnavailableException(
                    $"The token exchange endpoint answered {(int)response.StatusCode}.", "byoa_token_exchange_failed");
            var body = await response.Content.ReadAsStringAsync(ct);
            var issued = ByoaGateway.ParseTokenResponse(body, now);
            if (issued is null || !body.TrimStart().StartsWith('{'))
                throw new ServiceUnavailableException("The token exchange answered without an access_token.", "byoa_token_exchange_failed");
            return issued with { Scope = issued.Scope ?? scope };
        }
    }
}
