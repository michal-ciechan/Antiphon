using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Core;

/// <summary>
/// GitHub #113: names shared by the BYOA key authentication handler, the review viewer and the sign-in gate, and the
/// auth-mode rule the drawer shows (docs/features/014-byoa/reference.md, "Gateway mode").
/// </summary>
public static class ByoaAuth
{
    /// <summary>The authentication scheme (and the principal's authentication type) of a request made with a key.</summary>
    public const string Scheme = "ByoaKey";

    /// <summary>The request header that carries a BYOA key.</summary>
    public const string HeaderName = "X-Antiphon-Api-Key";

    /// <summary>
    /// GitHub #133: the optional request header in which an agent names itself (<c>codex</c>, <c>claude-code</c>). On a
    /// key request it is recorded with the request (<see cref="ByoaKeyRequest.Agent"/>); it is a label and grants nothing.
    /// It is ignored on a request without a key.
    /// </summary>
    public const string AgentHeaderName = "X-Antiphon-Agent";

    /// <summary>
    /// GitHub #133: the <see cref="AgentHeaderName"/> value as recorded: trimmed, at most
    /// <see cref="ByoaKeyRequest.AgentMaxLength"/> characters, printable ASCII only. Anything else (empty, too long, a
    /// control or non-ASCII character, more than one header value) is dropped, never cut or cleaned.
    /// </summary>
    public static string? SanitizeAgent(IReadOnlyList<string?>? values)
    {
        if (values is not { Count: 1 })
            return null;
        var text = values[0]?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > ByoaKeyRequest.AgentMaxLength)
            return null;
        foreach (var c in text)
        {
            if (c is < ' ' or > '~')
                return null;
        }

        return text;
    }

    public const string KeyIdClaim = "antiphon:byoa-key-id";
    public const string KeyNameClaim = "antiphon:byoa-key-name";
    public const string ScopeClaim = "antiphon:byoa-scope";

    /// <summary>The owner's identity before mapping to a code-host login (GitHub #97), as it was when the key was made.</summary>
    public const string IdentityClaim = "antiphon:byoa-identity";

    /// <summary>The <c>loginSource</c> a key-authenticated review viewer reports.</summary>
    public const string LoginSource = "byoa key";

    /// <summary>The environment variable an agent keeps an identity-provider bearer token in (gateway device flow).</summary>
    public const string TokenEnvironmentVariable = "ANTIPHON_TOKEN";

    /// <summary>
    /// GitHub #133: the <c>hint</c> an approving endpoint (a gate decision, a dismissal or a blocker cleared) adds to its
    /// response when a key made the request. It repeats the guides' first rule, so an agent reading only the response
    /// still sees it.
    /// </summary>
    public const string ApprovalHint =
        "Done as the key's owner and recorded via BYOA. Do not approve, decide a gate, dismiss a blocker or merge unless "
        + "the person asked for that action or gave you standing permission for it. When unsure, say what you would approve "
        + "and why, and wait.";

    public static class Modes
    {
        /// <summary>The app is reached directly; requests carrying a key are validated by the app.</summary>
        public const string Direct = "direct";

        /// <summary>Review sign-in with GitHub is on; a key stands in for the session cookie.</summary>
        public const string SignIn = "sign-in";

        /// <summary>An authenticating gateway names the viewer in a header (GitHub #96).</summary>
        public const string HeaderIdentity = "header-identity";

        public const string Auto = "auto";
    }

    /// <summary>
    /// The mode the drawer shows. An explicit <c>Byoa:Gateway:Mode</c> wins. Otherwise GitHub sign-in is
    /// <see cref="Modes.SignIn"/>; a request that arrived with the trusted viewer header while the header is honoured is
    /// <see cref="Modes.HeaderIdentity"/>; anything else is <see cref="Modes.Direct"/>.
    /// </summary>
    public static string ResolveMode(string? configured, bool gitHubSignIn, bool viewerHeaderHonoured, bool viewerHeaderPresent)
    {
        var mode = (configured ?? Modes.Auto).Trim().ToLowerInvariant();
        if (mode is Modes.Direct or Modes.HeaderIdentity or Modes.SignIn)
            return mode;
        if (gitHubSignIn)
            return Modes.SignIn;
        return viewerHeaderHonoured && viewerHeaderPresent ? Modes.HeaderIdentity : Modes.Direct;
    }

    /// <summary>
    /// Whether a request carrying only a key reaches the app. Behind a header-identity gateway that is true only when the
    /// gateway is configured to pass the key header through (<c>Byoa:Gateway:PassesApiKeyHeader</c>).
    /// </summary>
    public static bool KeysReachApp(string mode, bool gatewayPassesKeyHeader) =>
        mode != Modes.HeaderIdentity || gatewayPassesKeyHeader;
}
