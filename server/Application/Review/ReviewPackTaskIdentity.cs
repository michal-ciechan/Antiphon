using System.Security.Cryptography;
using System.Text;

namespace Antiphon.Server.Application.Review;

internal static class ReviewPackTaskIdentity
{
    public static Guid ForAttempt(Guid runId, int iteration, string group, Guid nodeId, int attempt)
    {
        // Reserve an ID from the pack coordinates before task creation. Ordinary delegate
        // creation generates a version 4 ID and has no caller-supplied ID field.
        var identity = FormattableString.Invariant($"antiphon:review-pack:v1:{runId:D}:{iteration}:{nodeId:D}:{attempt}:{group}");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        hash[6] = (byte)((hash[6] & 0x0f) | 0x80);
        hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }
}
