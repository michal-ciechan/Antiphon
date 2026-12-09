using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Antiphon.Tests.AgentTui;

// Shared by the tests and the local checkpoint audit (PowerShell Add-Type).
public static class AgentTuiConversionEvidence
{
    private static readonly string[] Roles =
    [
        "legacy", "project-env-name", "project-generated-name", "pending", "repair", "flush",
        "unreadable", "resolver-global", "resolver-project", "artifact", "ordinary-marker", "plaintext-marker", "oversized",
    ];

    public static string Identity(string role) => $"c2243-synthetic-{role}-canary";

    public static bool ContainsCredential(string surface, params string[] ciphertexts)
    {
        foreach (var role in Roles)
        {
            var identity = Identity(role);
            var identities = new[] { identity, "{{key:" + identity + "}}", identity.PadRight(4001, 'q') };
            if (identities.Any(value => surface.Contains(value, StringComparison.Ordinal)
                || surface.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(value)), StringComparison.Ordinal)))
                return true;
        }

        return ciphertexts.Any(value => value.Length > 0 && surface.Contains(value, StringComparison.Ordinal));
    }

    public static bool ArtifactContainsCredential(string content)
    {
        if (ContainsCredential(content) || ContainsCredential(WebUtility.HtmlDecode(content)))
            return true;

        foreach (Match match in Regex.Matches(content, @"""(?:[^""\\\r\n]|\\.)*"""))
        {
            try
            {
                if (ContainsCredential(JsonSerializer.Deserialize<string>(match.Value) ?? string.Empty))
                    return true;
            }
            catch (JsonException)
            {
                // Text logs can contain quoted strings that are not JSON.
            }
        }

        return false;
    }

    public static bool FileContainsCredential(string path)
    {
        var bytes = File.ReadAllBytes(path);
        return ArtifactContainsCredential(Encoding.UTF8.GetString(bytes))
            || ArtifactContainsCredential(Encoding.Unicode.GetString(bytes))
            || ArtifactContainsCredential(Encoding.BigEndianUnicode.GetString(bytes));
    }
}
