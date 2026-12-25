using Antiphon.Server.Application.Services;
using Microsoft.Extensions.Configuration;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// The app-wide ASP.NET DataProtection key ring (section <c>DataProtection</c>). Stored API keys and
/// agent TUI profile secrets are both encrypted with it. Until 2026-12-01 these keys lived under
/// <c>AgentTui</c>; <see cref="DataProtectionSettingsBinder"/> still reads those as deprecated aliases.
/// </summary>
public sealed class DataProtectionSettings
{
    public const string SectionName = "DataProtection";

    /// <summary>
    /// Absolute folder of the key ring. Empty: the platform default, which is unchanged by the rename
    /// (<c>%LOCALAPPDATA%\Antiphon\DataProtection-Keys</c> on Windows,
    /// <c>$XDG_DATA_HOME/antiphon/data-protection-keys</c> or <c>~/.local/share/antiphon/data-protection-keys</c>
    /// on Linux and macOS), so existing keys are found where they already are.
    /// </summary>
    public string KeyRingPath { get; set; } = string.Empty;

    public DataProtectionKeyProtectionSettings KeyProtection { get; set; } = new();

    public string ResolveKeyRingPath(AgentTuiPathEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);

        if (!string.IsNullOrWhiteSpace(KeyRingPath))
        {
            if (!AntiphonDataPaths.IsAbsolutePath(KeyRingPath, environment.Platform))
            {
                throw new InvalidOperationException(
                    "DataProtection:KeyRingPath must be an absolute path.");
            }

            return KeyRingPath;
        }

        return environment.Platform switch
        {
            AgentTuiPlatform.Windows => AntiphonDataPaths.Combine(
                AntiphonDataPaths.RequireAbsolutePath(
                    environment.LocalApplicationData,
                    "LOCALAPPDATA",
                    environment.Platform),
                environment.Platform,
                "Antiphon",
                "DataProtection-Keys"),
            AgentTuiPlatform.Linux or AgentTuiPlatform.MacOS => AntiphonDataPaths.Combine(
                AntiphonDataPaths.ResolveUnixDataRoot(environment),
                environment.Platform,
                "antiphon",
                "data-protection-keys"),
            _ => throw new PlatformNotSupportedException(
                "Data protection key-ring path resolution is not supported on this platform.")
        };
    }
}

public sealed class DataProtectionKeyProtectionSettings
{
    public DataProtectionKeyProtectionMode Mode { get; set; } = DataProtectionKeyProtectionMode.Auto;
    public string CertificatePath { get; set; } = string.Empty;
    public string CertificatePrivateKeyPath { get; set; } = string.Empty;
    public string CertificateThumbprint { get; set; } = string.Empty;
    public string CertificateStoreName { get; set; } = "My";
    public string CertificateStoreLocation { get; set; } = "CurrentUser";
}

public enum DataProtectionKeyProtectionMode
{
    Auto = 0,
    DpapiCurrentUser = 1,
    DpapiLocalMachine = 2,
    X509Certificate = 3
}

/// <summary>A deprecated configuration key and the canonical key that replaces it.</summary>
public sealed record DataProtectionKeyAlias(string OldKey, string NewKey);

/// <summary>What <see cref="DataProtectionSettingsBinder.Resolve"/> found.</summary>
public sealed record DataProtectionSettingsResolution(
    DataProtectionSettings Settings,
    IReadOnlyList<DataProtectionKeyAlias> DeprecatedKeysUsed,
    IReadOnlyList<DataProtectionKeyAlias> Conflicts)
{
    /// <summary>
    /// Why the key ring is refused, when an old and a new key are both set to different values; otherwise null.
    /// </summary>
    public string? ConflictReason => Conflicts.Count == 0
        ? null
        : "conflicting key ring configuration: "
          + string.Join("; ", Conflicts.Select(conflict =>
              $"{conflict.NewKey} and the deprecated {conflict.OldKey} are both set, to different values"))
          + " (keep only the DataProtection key)";
}

/// <summary>
/// The one place the deprecated <c>AgentTui:KeyRingPath</c> and <c>AgentTui:KeyProtection:*</c> keys merge
/// into <c>DataProtection:*</c> (operator steer 2026-12-01). Removed in the next major, with the aliases
/// (docs/release-gates.md, "Removed in the next major"). Per setting: the new key wins when set; otherwise the old key's value is used
/// and reported in <see cref="DataProtectionSettingsResolution.DeprecatedKeysUsed"/>, so startup can warn.
/// Both set to the same value is fine. Both set to different values is a conflict: the key ring is refused,
/// because guessing the wrong ring makes every stored secret unreadable. Empty or whitespace means not set.
/// </summary>
public static class DataProtectionSettingsBinder
{
    public const string DeprecatedSectionName = "AgentTui";

    // Paths compare exactly. Mode and the store names are parsed case-insensitively, and a thumbprint is
    // hex, so those compare without case.
    private static readonly (string Key, StringComparison Comparison)[] Keys =
    [
        ("KeyRingPath", StringComparison.Ordinal),
        ("KeyProtection:Mode", StringComparison.OrdinalIgnoreCase),
        ("KeyProtection:CertificatePath", StringComparison.Ordinal),
        ("KeyProtection:CertificatePrivateKeyPath", StringComparison.Ordinal),
        ("KeyProtection:CertificateThumbprint", StringComparison.OrdinalIgnoreCase),
        ("KeyProtection:CertificateStoreName", StringComparison.OrdinalIgnoreCase),
        ("KeyProtection:CertificateStoreLocation", StringComparison.OrdinalIgnoreCase),
    ];

    /// <summary>Every deprecated key and its replacement, in configuration (colon) form.</summary>
    public static IReadOnlyList<DataProtectionKeyAlias> Aliases { get; } = Keys
        .Select(key => new DataProtectionKeyAlias(
            $"{DeprecatedSectionName}:{key.Key}",
            $"{DataProtectionSettings.SectionName}:{key.Key}"))
        .ToArray();

    public static DataProtectionSettingsResolution Resolve(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var merged = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var deprecated = new List<DataProtectionKeyAlias>();
        var conflicts = new List<DataProtectionKeyAlias>();
        foreach (var (key, comparison) in Keys)
        {
            var newKey = $"{DataProtectionSettings.SectionName}:{key}";
            var oldKey = $"{DeprecatedSectionName}:{key}";
            var newValue = configuration[newKey];
            var oldValue = configuration[oldKey];
            var newSet = !string.IsNullOrWhiteSpace(newValue);
            var oldSet = !string.IsNullOrWhiteSpace(oldValue);

            if (newSet && oldSet && !string.Equals(newValue!.Trim(), oldValue!.Trim(), comparison))
                conflicts.Add(new DataProtectionKeyAlias(oldKey, newKey));

            if (newSet)
            {
                merged[newKey] = newValue;
            }
            else if (oldSet)
            {
                merged[newKey] = oldValue;
                deprecated.Add(new DataProtectionKeyAlias(oldKey, newKey));
            }
        }

        var settings = new ConfigurationBuilder()
            .AddInMemoryCollection(merged)
            .Build()
            .GetSection(DataProtectionSettings.SectionName)
            .Get<DataProtectionSettings>() ?? new DataProtectionSettings();
        return new DataProtectionSettingsResolution(settings, deprecated, conflicts);
    }
}
