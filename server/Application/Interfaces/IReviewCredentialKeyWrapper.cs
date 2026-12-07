using System.Security.Cryptography;
using System.Text;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #159: the master key that wraps each stored LLM credential's data key. The master key itself is held outside the
/// database: the ASP.NET Data Protection key ring (<c>data-protection</c>, the ring API keys already use) or a mounted key file
/// (<c>file</c>, <c>Review:Credentials:Store:MasterKeyFile</c>). Rotating the master key re-wraps the data keys; the secrets
/// themselves are never re-entered or re-encrypted.
/// </summary>
public interface IReviewCredentialKeyWrapper
{
    /// <summary>The name stored on each record (<c>data-protection</c>, <c>file</c>).</summary>
    string Name { get; }

    /// <summary>Wraps <paramref name="dataKey"/> under the current master key, bound to <paramref name="credentialId"/>.</summary>
    string Wrap(Guid credentialId, byte[] dataKey);

    /// <summary>Unwraps a data key wrapped for <paramref name="credentialId"/> (under the current or an older master key).</summary>
    byte[] Unwrap(Guid credentialId, string wrapped);
}

/// <summary>
/// GitHub #159: AES-GCM over one stored credential's value with its own 256-bit data key; the associated data binds the
/// ciphertext to the record id and owner, so a row copied to another id or owner does not decrypt.
/// Layout: 12-byte nonce, ciphertext, 16-byte tag.
/// </summary>
public static class ReviewCredentialEnvelope
{
    public const int DataKeyBytes = 32;
    public const int NonceBytes = 12;
    public const int TagBytes = 16;

    public static byte[] NewDataKey() => RandomNumberGenerator.GetBytes(DataKeyBytes);

    public static byte[] Seal(byte[] dataKey, Guid id, string ownerKind, string owner, string value)
    {
        var plain = Encoding.UTF8.GetBytes(value);
        try
        {
            var sealedValue = new byte[NonceBytes + plain.Length + TagBytes];
            var nonce = sealedValue.AsSpan(0, NonceBytes);
            RandomNumberGenerator.Fill(nonce);
            using var aes = new AesGcm(dataKey, TagBytes);
            aes.Encrypt(nonce, plain, sealedValue.AsSpan(NonceBytes, plain.Length), sealedValue.AsSpan(NonceBytes + plain.Length, TagBytes),
                AssociatedData(id, ownerKind, owner));
            return sealedValue;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public static string Open(byte[] dataKey, Guid id, string ownerKind, string owner, byte[] sealedValue)
    {
        if (sealedValue.Length < NonceBytes + TagBytes)
            throw new CryptographicException("The stored credential has no ciphertext.");
        var length = sealedValue.Length - NonceBytes - TagBytes;
        var plain = new byte[length];
        try
        {
            using var aes = new AesGcm(dataKey, TagBytes);
            aes.Decrypt(sealedValue.AsSpan(0, NonceBytes), sealedValue.AsSpan(NonceBytes, length), sealedValue.AsSpan(NonceBytes + length, TagBytes),
                plain, AssociatedData(id, ownerKind, owner));
            return Encoding.UTF8.GetString(plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public static byte[] AssociatedData(Guid id, string ownerKind, string owner) =>
        Encoding.UTF8.GetBytes($"antiphon-llm-credential/v1|{id:N}|{ownerKind.Trim().ToLowerInvariant()}:{owner.Trim().ToLowerInvariant()}");
}
