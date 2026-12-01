using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Settings;

public sealed class AgentTuiSettings
{
    public const int MaximumProbeTimeoutSeconds = 30;
    public const int MaximumProbeOutputBytes = 1024 * 1024;

    public int ProbeTimeoutSeconds { get; set; } = MaximumProbeTimeoutSeconds;
    public int MaxProbeOutputBytes { get; set; } = 64 * 1024;

    // KeyRingPath and KeyProtection moved to the DataProtection section (DataProtectionSettings) on
    // 2026-12-01; DataProtectionSettingsBinder still reads AgentTui:KeyRingPath and
    // AgentTui:KeyProtection:* as deprecated aliases until the next major.

    /// <summary>
    /// Whether startup imports the configured runner profiles and backfills every agent row that
    /// has no profile yet. True is the installation behaviour. A host that shares its database with
    /// something else - the test assembly's shared schema, where the backfill would stamp
    /// TuiProfileId onto agent rows other tests own - turns it off.
    /// </summary>
    public bool ImportProfilesOnStartup { get; set; } = true;

    public static AgentTuiDirectoryPermissionStrategy GetDirectoryPermissionStrategy(
        AgentTuiPlatform platform) => platform switch
        {
            AgentTuiPlatform.Windows => AgentTuiDirectoryPermissionStrategy.WindowsAccessControl,
            AgentTuiPlatform.Linux or AgentTuiPlatform.MacOS =>
                AgentTuiDirectoryPermissionStrategy.UnixOwnerOnly,
            _ => AgentTuiDirectoryPermissionStrategy.Unsupported
        };

    public static bool RequiresSecretProtection(AgentTuiAuthenticationMode authenticationMode) =>
        authenticationMode switch
        {
            AgentTuiAuthenticationMode.WrapperManaged => false,
            AgentTuiAuthenticationMode.ManagedEnvironment => true,
            _ => throw new ArgumentOutOfRangeException(
                nameof(authenticationMode),
                authenticationMode,
                "Unsupported Agent TUI authentication mode.")
        };
}

public enum AgentTuiPlatform
{
    Windows = 0,
    Linux = 1,
    MacOS = 2,
    Other = 3
}

public enum AgentTuiDirectoryPermissionStrategy
{
    Unsupported = 0,
    WindowsAccessControl = 1,
    UnixOwnerOnly = 2
}

public sealed record AgentTuiPathEnvironment(
    AgentTuiPlatform Platform,
    string? LocalApplicationData,
    string? XdgDataHome,
    string? HomeDirectory);

public sealed class AgentTuiSettingsValidator : IValidateOptions<AgentTuiSettings>
{
    public ValidateOptionsResult Validate(string? name, AgentTuiSettings options)
    {
        var failures = new List<string>();

        if (options.ProbeTimeoutSeconds is <= 0 or > AgentTuiSettings.MaximumProbeTimeoutSeconds)
        {
            failures.Add(
                $"AgentTui:ProbeTimeoutSeconds must be between 1 and "
                + $"{AgentTuiSettings.MaximumProbeTimeoutSeconds}.");
        }

        if (options.MaxProbeOutputBytes is <= 0 or > AgentTuiSettings.MaximumProbeOutputBytes)
        {
            failures.Add(
                $"AgentTui:MaxProbeOutputBytes must be between 1 and "
                + $"{AgentTuiSettings.MaximumProbeOutputBytes}.");
        }

        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }
}
