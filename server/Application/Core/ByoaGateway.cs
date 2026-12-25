using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Core;

/// <summary>
/// GitHub #208: BYOA behind an authenticating gateway. Which set-up applies (A: the gateway passes key requests through,
/// B: agents run a device-flow command, C: the server hands out a short-lived token), which source the drawer's opt-in
/// credential comes from, the Envoy snippet for set-up A, and the parsing of the tokens a token command or an RFC 8693
/// exchange returns. Pure: no I/O, and nothing here ever logs or returns a token except to its caller.
/// </summary>
public static class ByoaGateway
{
    public static class Setups
    {
        /// <summary>The gateway lets a request carrying <c>X-Antiphon-Api-Key</c> through; the app validates the key.</summary>
        public const string KeyPassThrough = "A";

        /// <summary>Agents mint their own identity-provider token with <c>Byoa:Gateway:DeviceFlowCommand</c>.</summary>
        public const string DeviceFlow = "B";

        /// <summary>The server issues a short-lived token: a token command, an RFC 8693 exchange or the forwarded token.</summary>
        public const string Exchange = "C";
    }

    public static class Sources
    {
        /// <summary>A one-off <c>byoa_</c> key (<c>POST /api/byoa/keys</c> with <c>oneOff</c>): direct mode and set-up A.</summary>
        public const string OneOffKey = "one-off-key";

        /// <summary><c>Byoa:Gateway:TokenCommand</c>, run on the server.</summary>
        public const string TokenCommand = "token-command";

        /// <summary>An OAuth 2.0 token exchange (RFC 8693) of the forwarded access token, <c>Byoa:Gateway:TokenExchange</c>.</summary>
        public const string TokenExchange = "token-exchange";

        /// <summary>The browser's forwarded access token, echoed back; only with <c>Byoa:Gateway:AllowForwardedToken</c>.</summary>
        public const string ForwardedToken = "forwarded-token";
    }

    /// <summary>The access a copy asks for: <c>read</c> (the default) or <c>change</c>.</summary>
    public static class Access
    {
        public const string Read = "read";
        public const string Change = "change";

        public static string Normalize(string? access) =>
            string.Equals(access?.Trim(), Change, StringComparison.OrdinalIgnoreCase) ? Change : Read;
    }

    public const string TokenExchangeGrantType = "urn:ietf:params:oauth:grant-type:token-exchange";
    public const string AccessTokenType = "urn:ietf:params:oauth:token-type:access_token";

    /// <summary>
    /// The set-up behind a header-identity gateway, or null in another mode or when nothing is configured (the drawer
    /// then recommends A). A wins over C, C over B: the drawer prefers a scoped key, then a server-issued token, then a
    /// command the agent's person must run.
    /// </summary>
    public static string? Setup(string mode, ByoaGatewaySettings gateway, bool forwardedTokenPresent)
    {
        if (mode != ByoaAuth.Modes.HeaderIdentity)
            return null;
        if (gateway.PassesApiKeyHeader)
            return Setups.KeyPassThrough;
        if (ServerSource(gateway, forwardedTokenPresent) is not null)
            return Setups.Exchange;
        return string.IsNullOrWhiteSpace(gateway.DeviceFlowCommand) ? null : Setups.DeviceFlow;
    }

    /// <summary>
    /// Where the drawer's opt-in credential comes from: a one-off key when keys reach the app, otherwise the server-side
    /// source (<see cref="ServerSource"/>), or null when the drawer cannot offer one.
    /// </summary>
    public static string? CredentialSource(bool keysReachApp, ByoaGatewaySettings gateway, bool forwardedTokenPresent) =>
        keysReachApp ? Sources.OneOffKey : ServerSource(gateway, forwardedTokenPresent);

    /// <summary>
    /// The token command when set; else the exchange when configured and a forwarded token is there to exchange; else
    /// the forwarded token itself when the operator allows echoing it; else null.
    /// </summary>
    public static string? ServerSource(ByoaGatewaySettings gateway, bool forwardedTokenPresent)
    {
        if (!string.IsNullOrWhiteSpace(gateway.TokenCommand))
            return Sources.TokenCommand;
        if (forwardedTokenPresent && gateway.TokenExchange.IsConfigured)
            return Sources.TokenExchange;
        if (forwardedTokenPresent && gateway.AllowForwardedToken)
            return Sources.ForwardedToken;
        return null;
    }

    /// <summary>
    /// The Envoy Gateway resources for set-up A: a second HTTPRoute for the same host that matches requests carrying
    /// <c>x-antiphon-api-key</c>, is not targeted by the OIDC/JWT SecurityPolicy (so neither filter runs), and strips the
    /// identity headers a client could send itself. The more specific header match wins over the signed-in route.
    /// </summary>
    public static string EnvoyKeyPassThroughSnippet(string viewerHeader, string? host)
    {
        var hostname = string.IsNullOrWhiteSpace(host) ? "antiphon.example.com" : host.Trim();
        var viewer = string.IsNullOrWhiteSpace(viewerHeader) ? "X-Review-Viewer" : viewerHeader.Trim();
        return $"""
            # Set-up A: BYOA key requests skip the OIDC and JWT filters. Attach your SecurityPolicy to the
            # signed-in route only (targetRefs by name), never to this one; Antiphon validates the key itself.
            apiVersion: gateway.networking.k8s.io/v1
            kind: HTTPRoute
            metadata:
              name: antiphon-byoa-keys
            spec:
              parentRefs:
                - name: <your-gateway>
              hostnames:
                - {hostname}
              rules:
                - matches:
                    - path:
                        type: PathPrefix
                        value: /
                      headers:
                        - name: x-antiphon-api-key
                          type: RegularExpression
                          value: "^byoa_.+"
                  filters:
                    - type: RequestHeaderModifier
                      requestHeaderModifier:
                        # Identity headers are set by the gateway only: strip what a client sent itself.
                        remove:
                          - {viewer}
                          - Authorization
                  backendRefs:
                    - name: <antiphon-service>
                      port: <antiphon-port>
            # Then set Byoa:Gateway:PassesApiKeyHeader to true.
            """;
    }

    /// <summary>
    /// The <c>exp</c> of a JWT, read without validating it (the gateway already did); null for anything that is not a
    /// JWT with a numeric <c>exp</c>.
    /// </summary>
    public static DateTimeOffset? JwtExpiry(string? token) =>
        JwtPayload(token) is { } payload
        && payload.TryGetProperty("exp", out var exp)
        && exp.ValueKind == JsonValueKind.Number
        && exp.TryGetInt64(out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;

    /// <summary>The <c>scope</c> (or <c>scp</c>) claim of a JWT, space-separated; null when it has none.</summary>
    public static string? JwtScope(string? token)
    {
        if (JwtPayload(token) is not { } payload)
            return null;
        foreach (var name in new[] { "scope", "scp" })
        {
            if (!payload.TryGetProperty(name, out var claim))
                continue;
            if (claim.ValueKind == JsonValueKind.String)
                return claim.GetString();
            if (claim.ValueKind == JsonValueKind.Array)
                return string.Join(' ', claim.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()));
        }

        return null;
    }

    private static JsonElement? JwtPayload(string? token)
    {
        var parts = token?.Split('.');
        if (parts is not { Length: 3 } || parts[1].Length == 0)
            return null;
        try
        {
            var text = parts[1].Replace('-', '+').Replace('_', '/');
            text = text.PadRight(text.Length + (4 - text.Length % 4) % 4, '=');
            using var document = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(text)));
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (Exception e) when (e is FormatException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// A token endpoint's answer (RFC 6749 section 5.1, as RFC 8693 returns it) or a token command's standard output: a
    /// JSON object with <c>access_token</c> and optionally <c>expires_in</c> and <c>scope</c>, or a single line holding
    /// the token alone. Without <c>expires_in</c> the expiry is the JWT's <c>exp</c> when the token is one. Null when no
    /// token can be read. Never puts the token in an error.
    /// </summary>
    public static ByoaIssuedToken? ParseTokenResponse(string? output, DateTimeOffset now)
    {
        var text = output?.Trim();
        if (string.IsNullOrEmpty(text))
            return null;
        if (text.StartsWith('{'))
        {
            try
            {
                using var document = JsonDocument.Parse(text);
                var root = document.RootElement;
                if (!root.TryGetProperty("access_token", out var accessToken) || accessToken.ValueKind != JsonValueKind.String)
                    return null;
                var token = accessToken.GetString()!.Trim();
                if (token.Length == 0)
                    return null;
                DateTimeOffset? expiresAt = root.TryGetProperty("expires_in", out var expiresIn) && expiresIn.ValueKind == JsonValueKind.Number
                                                                                                && expiresIn.TryGetInt64(out var secs) && secs > 0
                    ? now.AddSeconds(secs)
                    : JwtExpiry(token);
                var scope = root.TryGetProperty("scope", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : JwtScope(token);
                return new ByoaIssuedToken(token, expiresAt, string.IsNullOrWhiteSpace(scope) ? null : scope);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        // A bare token: one line, no whitespace inside.
        if (text.Any(char.IsWhiteSpace))
            return null;
        var jwtScope = JwtScope(text);
        return new ByoaIssuedToken(text, JwtExpiry(text), string.IsNullOrWhiteSpace(jwtScope) ? null : jwtScope);
    }
}

/// <summary>GitHub #208: a token a gateway source issued. <see cref="Token"/> goes to the drawer only, never to a log.</summary>
public sealed record ByoaIssuedToken(string Token, DateTimeOffset? ExpiresAt, string? Scope)
{
    /// <summary>Keeps the token out of anything that prints the record.</summary>
    public override string ToString() => $"ByoaIssuedToken {{ ExpiresAt = {ExpiresAt}, Scope = {Scope} }}";
}
