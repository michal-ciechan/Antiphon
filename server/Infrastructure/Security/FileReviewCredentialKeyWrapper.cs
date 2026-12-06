using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Security;

/// <summary>
/// GitHub #159: wraps stored LLM credentials' data keys with a 256-bit master key read from a mounted file
/// (<c>Review:Credentials:Store:MasterKeyFile</c>, base64; for example a Kubernetes secret), AES-GCM with the record id as
/// associated data. A wrapped key names its master key by a SHA-256 prefix, so after a rotation the old file listed in
/// <c>PreviousMasterKeyFiles</c> still unwraps until <c>POST /api/admin/credentials/rewrap</c> has moved every record to the new one.
/// The files are read on each use (a secret updated in place is picked up); their content is never logged.
/// Format: <c>file:v1:&lt;key id&gt;:&lt;base64 nonce|ciphertext|tag&gt;</c>.
/// </summary>
public sealed class FileReviewCredentialKeyWrapper(IOptionsMonitor<ReviewCredentialSettings> settings) : IReviewCredentialKeyWrapper
{
    private const string Prefix = "file:v1:";

    public string Name => ReviewCredentialStoreSettings.FileWrapper;

    public string Wrap(Guid credentialId, byte[] dataKey)
    {
        var path = settings.CurrentValue.Store.MasterKeyFile;
        if (string.IsNullOrWhiteSpace(path))
            throw new CryptographicException("Review:Credentials:Store:MasterKeyFile is not set.");
        var master = ReadKey(path.Trim());
        try
        {
            var sealedKey = new byte[ReviewCredentialEnvelope.NonceBytes + dataKey.Length + ReviewCredentialEnvelope.TagBytes];
            var nonce = sealedKey.AsSpan(0, ReviewCredentialEnvelope.NonceBytes);
            RandomNumberGenerator.Fill(nonce);
            using var aes = new AesGcm(master, ReviewCredentialEnvelope.TagBytes);
            aes.Encrypt(nonce, dataKey, sealedKey.AsSpan(ReviewCredentialEnvelope.NonceBytes, dataKey.Length),
                sealedKey.AsSpan(ReviewCredentialEnvelope.NonceBytes + dataKey.Length, ReviewCredentialEnvelope.TagBytes), Aad(credentialId));
            return Prefix + KeyId(master) + ":" + Convert.ToBase64String(sealedKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(master);
        }
    }

    public byte[] Unwrap(Guid credentialId, string wrapped)
    {
        var split = wrapped.StartsWith(Prefix, StringComparison.Ordinal) ? wrapped.IndexOf(':', Prefix.Length) : -1;
        if (split < 0)
            throw new CryptographicException("The wrapped data key is not a file master key payload.");
        var keyId = wrapped[Prefix.Length..split];
        var sealedKey = Convert.FromBase64String(wrapped[(split + 1)..]);
        var store = settings.CurrentValue.Store;
        foreach (var path in new[] { store.MasterKeyFile }.Concat(store.PreviousMasterKeyFiles).Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            var master = ReadKey(path!.Trim());
            try
            {
                if (!string.Equals(KeyId(master), keyId, StringComparison.Ordinal))
                    continue;
                var length = sealedKey.Length - ReviewCredentialEnvelope.NonceBytes - ReviewCredentialEnvelope.TagBytes;
                if (length <= 0)
                    throw new CryptographicException("The wrapped data key is truncated.");
                var dataKey = new byte[length];
                using var aes = new AesGcm(master, ReviewCredentialEnvelope.TagBytes);
                aes.Decrypt(sealedKey.AsSpan(0, ReviewCredentialEnvelope.NonceBytes), sealedKey.AsSpan(ReviewCredentialEnvelope.NonceBytes, length),
                    sealedKey.AsSpan(ReviewCredentialEnvelope.NonceBytes + length, ReviewCredentialEnvelope.TagBytes), dataKey, Aad(credentialId));
                return dataKey;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(master);
            }
        }

        throw new CryptographicException($"No configured master key file has key id {keyId} (MasterKeyFile, PreviousMasterKeyFiles).");
    }

    /// <summary>The master key id: the first 16 hex characters of its SHA-256 (never the key).</summary>
    public static string KeyId(byte[] master) => Convert.ToHexString(SHA256.HashData(master))[..16].ToLowerInvariant();

    private static byte[] Aad(Guid credentialId) => Encoding.UTF8.GetBytes($"antiphon-llm-credential-datakey/v1|{credentialId:N}");

    private static byte[] ReadKey(string path)
    {
        string text;
        try
        {
            text = File.ReadAllText(path).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CryptographicException($"The master key file '{path}' could not be read ({ex.GetType().Name}).");
        }

        byte[] key;
        try
        {
            key = Convert.FromBase64String(text);
        }
        catch (FormatException)
        {
            throw new CryptographicException($"The master key file '{path}' is not base64.");
        }

        if (key.Length != 32)
            throw new CryptographicException($"The master key file '{path}' must hold 32 bytes (256 bits) as base64; it holds {key.Length}.");
        return key;
    }
}
