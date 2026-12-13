using Antiphon.Server.Application.Review;
using Microsoft.AspNetCore.DataProtection;

namespace Antiphon.Server.Infrastructure.Review;

/// <summary>The OIDC attempt envelope under <see cref="OidcStateCookie.Purpose"/> (CARD-2188 S2, D-4).</summary>
public sealed class OidcAttemptProtector : IOidcAttemptProtector
{
    private readonly ITimeLimitedDataProtector _protector;
    private readonly TimeProvider _time;

    public OidcAttemptProtector(IDataProtectionProvider provider, TimeProvider time)
    {
        _protector = provider.CreateProtector(OidcStateCookie.Purpose).ToTimeLimitedDataProtector();
        _time = time;
    }

    // CARD-2188 S2 red stub.
    public string Protect(OidcSignInAttempt attempt) =>
        _protector.Protect(string.Join('\n', attempt.State, attempt.Nonce, attempt.CodeVerifier, attempt.CodeChallenge,
            attempt.RedirectUri, attempt.ReturnPath), _time.GetUtcNow() + TimeSpan.FromDays(1));

    // CARD-2188 S2 red stub.
    public OidcSignInAttempt? Unprotect(string? payload) =>
        new("stub-state", "stub-nonce", "stub-verifier", "stub-challenge", "https://review.example.com/api/review-auth/callback", "/");
}

/// <summary>Consumed attempt hashes beside the sign-in key ring (CARD-2188 S2, D-3).</summary>
public sealed class OidcConsumedAttemptStore : IOidcAttemptConsumption
{
    public const string FileName = "oidc-consumed-attempts.txt";

    public OidcConsumedAttemptStore(string directory)
        : this(directory, null, null) { }

    /// <param name="afterAbsent">Test hook: called after the hash was found absent and before it is appended.</param>
    /// <param name="onContended">Test hook: called each time the exclusive lock is held by another caller.</param>
    internal OidcConsumedAttemptStore(string directory, Action? afterAbsent, Action? onContended)
    {
        Directory = directory;
    }

    public string Directory { get; }

    public string Path => System.IO.Path.Combine(Directory, FileName);

    // CARD-2188 S2 red stub.
    public bool TryConsume(OidcSignInAttempt attempt) => true;
}
