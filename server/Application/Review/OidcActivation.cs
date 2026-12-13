using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

/// <summary>Resolves the addresses an OIDC provider host name answers with. DNS is infrastructure; this is the seam.</summary>
public interface IOidcAddressResolver
{
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct);
}

/// <summary>A purpose-scoped, ten-minute envelope for one OIDC sign-in attempt (CARD-2188 S2, D-4).</summary>
public interface IOidcAttemptProtector
{
    /// <exception cref="ArgumentException">A field is missing or contains a line break.</exception>
    string Protect(OidcSignInAttempt attempt);

    /// <summary>Null for a missing, tampered, expired or foreign-purpose payload. Never consumes.</summary>
    OidcSignInAttempt? Unprotect(string? payload);
}

/// <summary>Restart-stable single use of an attempt's state (CARD-2188 S2, D-3). False means the attempt must stop.</summary>
public interface IOidcAttemptConsumption
{
    bool TryConsume(OidcSignInAttempt attempt);
}

/// <summary>
/// The S2 boundaries a later OIDC callback composes (CARD-2188). S2 has no production caller and registers nothing;
/// S3 wires the callback in this order: <see cref="ClaimAttempt"/> (unprotect, then consume), then
/// <see cref="IOidcSignIn.CompleteAsync"/>, then <see cref="OidcAccountLink.LoginFor"/> and
/// <see cref="OidcSessionAdmission.TryCreate"/>. A null at any step stops the callback; a consumed attempt stays consumed.
/// </summary>
public static class OidcActivation
{
    /// <summary>
    /// Start a sign-in. An empty or unusable authority returns no location and resolves nothing. A usable authority's
    /// host is resolved and checked by <see cref="OidcEgressPolicy"/> before the client is asked for a location.
    /// </summary>
    public static async Task<OidcAuthorizeResult> BeginAsync(IOidcSignIn client, IOidcAddressResolver resolver,
        ReviewAuthSettings auth, string? secret, string? publicBaseUrl, string requestOrigin, string localReturnPath,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(auth.Authority))
            return new(null, null, "configuration");
        var redirect = OidcConfigurationProblem.CallbackUri(publicBaseUrl, requestOrigin);
        if (OidcConfigurationProblem.Check(auth, secret, publicBaseUrl, requestOrigin, redirect) is { } problem)
            return new(null, null, problem);

        var host = new Uri(auth.Authority).DnsSafeHost;
        IPAddress[] answers;
        try
        {
            answers = await resolver.ResolveAsync(host, ct);
        }
        catch (OperationCanceledException)
        {
            return new(null, null, ct.IsCancellationRequested ? "cancelled" : "idp-unreachable");
        }
        catch (Exception ex) when (ex is SocketException or IOException or ArgumentException)
        {
            return new(null, null, "idp-unreachable");
        }
        if (!OidcEgressPolicy.Allow(host, answers))
            return new(null, null, OidcEgressPolicy.Refused);
        return await client.BuildAuthorizeAsync(requestOrigin, localReturnPath, ct);
    }

    /// <summary>Steps 1 and 2 of the callback: unprotect, then consume. Null when either refuses; unprotect failure never consumes.</summary>
    public static OidcSignInAttempt? ClaimAttempt(IOidcAttemptProtector protector, IOidcAttemptConsumption consumption,
        string? payload)
    {
        var attempt = protector.Unprotect(payload);
        return attempt is not null && consumption.TryConsume(attempt) ? attempt : null;
    }
}

/// <summary>
/// Which DNS answers an OIDC request may dial (CARD-2188 S2, D-7). Every answer must be public unicast; one private,
/// shared, link-local, loopback, multicast, reserved or unspecified answer refuses the whole set, IPv4-mapped forms
/// included. An empty set refuses. Loopback is allowed only behind the host <c>localhost</c> or <c>127.0.0.1</c>.
/// </summary>
public static class OidcEgressPolicy
{
    public const string Refused = "egress-refused";

    public static bool Allow(string? host, IReadOnlyCollection<IPAddress>? answers)
    {
        if (string.IsNullOrEmpty(host) || answers is null || answers.Count == 0)
            return false;
        var loopbackHost = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1";
        foreach (var answer in answers)
        {
            if (answer is null)
                return false;
            var address = answer.IsIPv4MappedToIPv6 ? answer.MapToIPv4() : answer;
            if (IsLoopback(address))
            {
                if (!loopbackHost)
                    return false;
                continue;
            }
            if (!IsPublicUnicast(address))
                return false;
        }
        return true;
    }

    private static bool IsLoopback(IPAddress address) => address.AddressFamily switch
    {
        AddressFamily.InterNetwork => address.GetAddressBytes()[0] == 127,
        AddressFamily.InterNetworkV6 => address.Equals(IPAddress.IPv6Loopback),
        _ => false,
    };

    private static bool IsPublicUnicast(IPAddress address)
    {
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return !(b[0] is 0 or 10 or 127 or >= 224 ||                 // this network, private, loopback, multicast and reserved
                (b[0] == 100 && (b[1] & 0xC0) == 64) ||                   // 100.64.0.0/10 shared
                (b[0] == 169 && b[1] == 254) ||                           // 169.254.0.0/16 link-local
                (b[0] == 172 && (b[1] & 0xF0) == 16) ||                   // 172.16.0.0/12 private
                (b[0] == 192 && b[1] == 168) ||                           // 192.168.0.0/16 private
                (b[0] == 192 && b[1] == 0 && b[2] == 0) ||                // 192.0.0.0/24 protocol assignments
                (b[0] == 198 && (b[1] & 0xFE) == 18));                    // 198.18.0.0/15 benchmarking
        if (address.AddressFamily != AddressFamily.InterNetworkV6 || address.ScopeId != 0)
            return false;
        if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6UniqueLocal)
            return false;
        // ::/96 (unspecified, loopback and IPv4-compatible), 64:ff9b::/96 NAT64, 100::/64 discard, 2001::/32 Teredo and
        // 2002::/16 6to4 can all carry an address this policy would refuse.
        if (b.AsSpan(0, 12).IndexOfAnyExcept((byte)0) < 0)
            return false;
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b)
            return false;
        if (b[0] == 0x01 && b[1] == 0x00 && b.AsSpan(2, 6).IndexOfAnyExcept((byte)0) < 0)
            return false;
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00)
            return false;
        return !(b[0] == 0x20 && b[1] == 0x02);
    }
}

/// <summary>
/// Issuer-and-subject account linking (CARD-2188 S2, D-5 and D-6). A binding is an issuer, a subject and a login.
/// Issuers compare ordinally aside from one trailing slash; subjects compare ordinally; email is never read. One login
/// bound to two issuer-and-subject pairs links neither. With <see cref="ReviewAuthSettings.TrustLoginClaim"/> off
/// (default) an unbound subject has no login, whatever <see cref="ReviewAuthSettings.RequiredRepoPermission"/> says.
/// </summary>
public static class OidcAccountLink
{
    public static string? LoginFor(ReviewAuthSettings auth, OidcSignInResult result)
    {
        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.Issuer) || string.IsNullOrWhiteSpace(result.Subject))
            return null;

        var bindings = (auth.OidcBindings ?? [])
            .Where(b => b is not null && !string.IsNullOrWhiteSpace(b.Issuer) && !string.IsNullOrWhiteSpace(b.Subject) &&
                IsLogin(b.Login))
            .ToArray();
        bool Owns(OidcBinding b) => SameIssuer(b.Issuer, result.Issuer) && string.Equals(b.Subject, result.Subject, StringComparison.Ordinal);

        var bound = bindings.Where(Owns).Select(b => b.Login!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (bound.Length > 1)
            return null;
        var login = bound.Length == 1 ? bound[0] : auth.TrustLoginClaim ? result.Login?.Trim() : null;
        if (!IsLogin(login))
            return null;
        // Two subjects do not share a login: a login bound elsewhere is never this subject's, by binding or by claim.
        return bindings.Any(b => string.Equals(b.Login, login, StringComparison.OrdinalIgnoreCase) && !Owns(b)) ? null : login;
    }

    internal static bool SameIssuer(string? configured, string? presented) =>
        !string.IsNullOrWhiteSpace(configured) && !string.IsNullOrWhiteSpace(presented) &&
        string.Equals(OidcConfigurationProblem.WithoutTrailingSlash(configured),
            OidcConfigurationProblem.WithoutTrailingSlash(presented), StringComparison.Ordinal);

    internal static bool IsLogin(string? login)
    {
        if (string.IsNullOrEmpty(login))
            return false;
        try
        {
            var match = ReviewViewerIdentityService.LoginPattern.Match(login);
            return match.Success && match.Length == login.Length;
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}

/// <summary>
/// The session principal for a completed OIDC sign-in (CARD-2188 S2, D-9). A principal only for a succeeded result
/// that asks to replace the session, with a non-empty subject and an issuer equal to the configured authority (one
/// trailing slash aside), and a linked login. The name identifier is the subject. No token, code, verifier or secret.
/// </summary>
public static class OidcSessionAdmission
{
    public static ClaimsPrincipal? TryCreate(string? configuredAuthority, OidcSignInResult result, string? linkedLogin)
    {
        if (!result.Succeeded || result.SessionAction != OidcSessionAction.Replace ||
            string.IsNullOrWhiteSpace(result.Subject) || !OidcAccountLink.SameIssuer(configuredAuthority, result.Issuer) ||
            !OidcAccountLink.IsLogin(linkedLogin))
            return null;

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, result.Subject),
            new(ClaimTypes.Name, linkedLogin!),
            new(ReviewViewer.IssuerClaim, result.Issuer!),
        };
        if (!string.IsNullOrWhiteSpace(result.DisplayName))
            claims.Add(new Claim(ReviewViewer.DisplayNameClaim, result.DisplayName.Trim()));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, ReviewViewer.AuthScheme, ClaimTypes.Name, ClaimTypes.Role));
    }
}
