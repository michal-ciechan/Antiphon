using System.Security.Cryptography;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #159: envelope encryption of stored LLM credentials. <see cref="Seal"/> draws a fresh 256-bit data key, seals the value with
/// AES-GCM (associated data: record id and owner, <see cref="ReviewCredentialEnvelope"/>) and wraps the data key with the current
/// master key (<c>Review:Credentials:Store:KeyWrapper</c>); <see cref="Open"/> unwraps with the record's own wrapper;
/// <see cref="Rewrap"/> moves a record's data key to the current master key without touching the ciphertext (master-key rotation).
/// Every failure is a <see cref="CryptographicException"/> naming no value.
/// </summary>
public sealed class ReviewStoredCredentialVault(IEnumerable<IReviewCredentialKeyWrapper> wrappers, IOptionsMonitor<ReviewCredentialSettings> settings)
{
    private readonly IReadOnlyList<IReviewCredentialKeyWrapper> _wrappers = wrappers.ToList();

    /// <summary>The name of the master key new and re-wrapped data keys use.</summary>
    public string CurrentWrapper => settings.CurrentValue.Store.UsesFile
        ? ReviewCredentialStoreSettings.FileWrapper
        : ReviewCredentialStoreSettings.DataProtectionWrapper;

    /// <summary>Seals <paramref name="value"/> into <paramref name="credential"/> (its id and owner must be set) under a new data key.</summary>
    public void Seal(ReviewStoredCredential credential, string value)
    {
        var wrapper = Wrapper(CurrentWrapper);
        var dataKey = ReviewCredentialEnvelope.NewDataKey();
        try
        {
            credential.Ciphertext = ReviewCredentialEnvelope.Seal(dataKey, credential.Id, credential.OwnerKind, credential.Owner, value);
            credential.WrappedDataKey = wrapper.Wrap(credential.Id, dataKey);
            credential.KeyWrapper = wrapper.Name;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dataKey);
        }

        var fingerprint = ReviewKeyFingerprint.Of(value)!;
        credential.Last4 = fingerprint.Last4;
        credential.Sha256Prefix = fingerprint.Sha256Prefix;
    }

    public string Open(ReviewStoredCredential credential)
    {
        if (credential.Ciphertext.Length == 0 || string.IsNullOrEmpty(credential.WrappedDataKey))
            throw new CryptographicException("The stored credential holds no value (it was revoked).");
        var dataKey = Wrapper(credential.KeyWrapper).Unwrap(credential.Id, credential.WrappedDataKey);
        try
        {
            return ReviewCredentialEnvelope.Open(dataKey, credential.Id, credential.OwnerKind, credential.Owner, credential.Ciphertext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dataKey);
        }
    }

    /// <summary>Re-wraps the record's data key under the current master key; the ciphertext and the secret are unchanged.</summary>
    public void Rewrap(ReviewStoredCredential credential)
    {
        var dataKey = Wrapper(credential.KeyWrapper).Unwrap(credential.Id, credential.WrappedDataKey);
        try
        {
            var current = Wrapper(CurrentWrapper);
            credential.WrappedDataKey = current.Wrap(credential.Id, dataKey);
            credential.KeyWrapper = current.Name;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dataKey);
        }
    }

    private IReviewCredentialKeyWrapper Wrapper(string name) =>
        _wrappers.FirstOrDefault(w => string.Equals(w.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new CryptographicException($"The master key '{name}' is not available on this server.");
}
