#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace Antiphon.Build;

internal static class BuildChildEnvironment
{
    private static readonly HashSet<string> RemovedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "URLS", "HTTP_PORTS", "HTTPS_PORTS",
        "ASPNETCORE_URLS", "ASPNETCORE_HTTP_PORTS", "ASPNETCORE_HTTPS_PORTS",
        "DOTNET_URLS", "DOTNET_HTTP_PORTS", "DOTNET_HTTPS_PORTS",
        "Agents__GrokCredentialProbeEnabled",
        "ANTIPHON_API", "ANTIPHON_TASK_TOKEN", "ANTIPHON_API_KEY", "ANTIPHON_TOKEN",
        "ANTIPHON_OPERATOR_TOKEN_FILE", "ANTIPHON_CAPABILITY",
        "ANTIPHON_PHONE_HOME_SECRET_SOURCE", "ANTIPHON_DEPLOY_KEY_SOURCE", "ANTIPHON_DEPLOY_KEY_FILE",
        "ANTIPHON_PTY_BACKEND", "CLAUDE_CODE_OAUTH_TOKEN",
    };

    private static readonly string[] RemovedPrefixes =
    [
        "SessionRunner__", "PhoneHome__", "PhoneHomeRunner__", "Serilog__", "Kestrel__",
        "ConnectionStrings__", "Messaging__", "SQLCONNSTR_", "SQLAZURECONNSTR_", "MYSQLCONNSTR_", "CUSTOMCONNSTR_",
    ];

    // Apply to the inherited snapshot before the caller's explicit child settings.
    internal static void RemoveProductionSettings(IDictionary<string, string?> environment)
    {
        var inherited = environment.Keys.Where(name => RemovedNames.Contains(name)
            || RemovedPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))).ToArray();
        foreach (var name in inherited)
            environment.Remove(name);
    }
}
