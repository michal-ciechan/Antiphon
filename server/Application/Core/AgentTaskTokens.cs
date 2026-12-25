using System.Security.Cryptography;
using System.Text;

namespace Antiphon.Server.Application.Services;

/// <summary>Task tokens as they are stored: the lowercase hex SHA-256 of the raw token, never the token itself.</summary>
public static class AgentTaskTokens
{
    public static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
}
