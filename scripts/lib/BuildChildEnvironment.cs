#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace Antiphon.Build;

internal static class BuildChildEnvironment
{
    internal const string CheckpointWorktree = "ANTIPHON_CHECKPOINT_WORKTREE";
    internal const string CheckpointHold = "ANTIPHON_CHECKPOINT_HOLD_GIB";

    private static readonly HashSet<string> RemovedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "URLS", "HTTP_PORTS", "HTTPS_PORTS",
        "ASPNETCORE_URLS", "ASPNETCORE_HTTP_PORTS", "ASPNETCORE_HTTPS_PORTS",
        "DOTNET_URLS", "DOTNET_HTTP_PORTS", "DOTNET_HTTPS_PORTS",
        "Agents__GrokCredentialProbeEnabled",
        "ANTIPHON_API", "ANTIPHON_TASK_TOKEN", "ANTIPHON_API_KEY", "ANTIPHON_TOKEN",
        "ANTIPHON_OPERATOR_TOKEN_FILE", "ANTIPHON_CAPABILITY",
        "ANTIPHON_PHONE_HOME_SECRET_SOURCE", "ANTIPHON_DEPLOY_KEY_SOURCE", "ANTIPHON_DEPLOY_KEY_FILE",
        "ANTIPHON_PTY_BACKEND", "CLAUDE_CODE_OAUTH_TOKEN", "ANTIPHON_CHECKPOINT_NONCE",
    };

    private static readonly string[] RemovedPrefixes =
    [
        "SessionRunner__", "PhoneHome__", "PhoneHomeRunner__", "Serilog__", "Kestrel__",
        "ConnectionStrings__", "Messaging__", "SQLCONNSTR_", "SQLAZURECONNSTR_", "MYSQLCONNSTR_", "CUSTOMCONNSTR_",
    ];

    internal static bool IsCheckpointBinding(string name) =>
        name.Equals(CheckpointWorktree, StringComparison.OrdinalIgnoreCase)
        || name.Equals(CheckpointHold, StringComparison.OrdinalIgnoreCase)
        || name.Equals("ANTIPHON_TASK_ID", StringComparison.OrdinalIgnoreCase)
        || name.Equals("ANTIPHON_SESSION_ID", StringComparison.OrdinalIgnoreCase);

    // Apply to the inherited snapshot before the caller's explicit child settings.
    internal static IReadOnlyList<string> RemoveProductionSettings(IDictionary<string, string?> environment,
        bool preserveCheckpointBinding = false)
    {
        var inherited = environment.Keys.Where(name => RemovedNames.Contains(name)
            || RemovedPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            || (!preserveCheckpointBinding && IsCheckpointBinding(name))).ToArray();
        foreach (var name in inherited)
            environment.Remove(name);
        return inherited;
    }
}
